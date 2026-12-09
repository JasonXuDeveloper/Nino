using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary><c>Queue&lt;T&gt;</c>: count (-1 = null), then the elements from head to tail.</summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 2, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct QueueFormatter<T, TFormatter> : INinoFormatter<Queue<T>>
        where TFormatter : struct, INinoFormatter<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(Queue<T> value, ref Writer writer) =>
            default(QueueFormatter<Queue<T>, T, TFormatter>).Serialize(value, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref Queue<T> value) =>
            default(QueueFormatter<Queue<T>, T, TFormatter>).Deserialize(ref reader, ref value);
    }

    /// <summary>
    /// A type derived from <c>Queue&lt;T&gt;</c> (and <c>Queue&lt;T&gt;</c> itself): count (-1 = null), then the
    /// elements from head to tail. An existing queue is cleared and refilled.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext,
        argumentCount: 3, last: FormatterTraits.Raw | FormatterTraits.PreservesReadContext)]
    public struct QueueFormatter<[NinoCreated] TQueue, T, TFormatter> : INinoFormatter<TQueue>
        where TQueue : Queue<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TQueue value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            if (CollectionViews.Queue)
            {
                // Head to tail: the backing ring as at most two runs, the second from the array's start.
                var ring = CollectionFields.Array<T>(value);
                int count = CollectionFields.Size<T>(value);
                int head = CollectionFields.Head<T>(value);
                int first = Math.Min(count, ring.Length - head);
                // The ring bounds both runs (its layout checked at startup), so neither is checked again.
                ref T start = ref NinoUnsafe.GetArrayDataReference(ring);
                NinoRuns.Write<T, TFormatter>(ref Unsafe.Add(ref start, head), first, ref start, count - first,
                    ref writer);
                return;
            }

            WriteEnumerated(value, ref writer);
        }

        /// <summary>
        /// The count and the elements through its (struct) enumerator, gathered a chunk at a time, where the queue's
        /// fields are not known: out of line, using a local writer.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEnumerated(TQueue value, ref Writer targetWriter)         {
            Writer writer = default;
            targetWriter.CopyTo(ref writer);
            NinoGather.Write<T, TFormatter, NinoGathered.Enumerated<T, Queue<T>.Enumerator>>(
                new(((Queue<T>)value).GetEnumerator()), value.Count, ref writer);
            writer.CopyTo(ref targetWriter);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TQueue value) =>
            Read(ref reader, ref value, CollectionViews.Queue);

        internal static void Read(ref Reader reader, ref TQueue value, bool useBackingArray)
        {
            // Each element takes at least its fewest bytes (NinoElements.MinWireSize), which bounds what the
            // collection allocates ahead of them (NinoElements.Heavy).
            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

            var queue = value ??= typeof(TQueue) == typeof(Queue<T>)
                ? (TQueue)new Queue<T>(Unsafe.SizeOf<T>() > NinoElements.Amplification &&
                    NinoKind<T, TFormatter>.Heavy
                    ? NinoElements.Capacity(length, Unsafe.SizeOf<T>(), reader.Remaining)
                    : length)
                : NinoActivator<TQueue>.Create();
            if (NinoRecycler.DiscardAll<T, TFormatter>(queue, queue.Count))
                queue.Clear();

            if (useBackingArray)
            {
                // Read in place from the start of the backing array (a block for raw elements), then the ring set
                // around them: no capacity check and version bump per element.
                var ring = NinoCollectionViews.ReadInto<T, TFormatter>(ref CollectionFields.Array<T>(queue), length,
                    ref reader);
                CollectionFields.Head<T>(queue) = 0;
                CollectionFields.Tail<T>(queue) = length == ring.Length ? 0 : length;
                CollectionFields.Size<T>(queue) = length;
                CollectionFields.Version<T>(queue)++;
                return;
            }

            NinoCollections.AddAllWithSlots<TQueue, T, TFormatter, Adder>(queue, length, ref reader);
        }

        private struct Adder : INinoAdder<TQueue, T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(TQueue target, T item) => target.Enqueue(item);
        }
    }
}
