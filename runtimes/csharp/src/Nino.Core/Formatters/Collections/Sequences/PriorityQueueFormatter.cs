#if NET8_0_OR_GREATER
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>PriorityQueue&lt;TElement, TPriority&gt;</c>: count (-1 = null), then (element, priority) pairs in the
    /// queue's unordered (heap) order, each as a <c>(TElement, TPriority)</c> tuple is written. An existing queue is
    /// cleared and refilled. Only on .NET 8+ builds of Nino.Core (the netstandard2.1 build, used by Unity, has no
    /// <c>PriorityQueue</c>).
    /// </summary>
    public struct PriorityQueueFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>
        : INinoFormatter<PriorityQueue<TElement, TPriority>>
        where TElementFormatter : struct, INinoFormatter<TElement>
        where TPriorityFormatter : struct, INinoFormatter<TPriority>
    {
        public void Serialize(PriorityQueue<TElement, TPriority> value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            // As HashSetFormatter's: an empty queue skips the call.
            if (value.Count == 0)
            {
                writer.WriteLength(0);
                return;
            }

            Write(value, ref writer);
        }

        /// <summary>
        /// Its heap as one run of pairs (<see cref="PriorityQueueHeap"/>, where its layout was checked), else
        /// its unordered items gathered a chunk at a time; either way through the run loops, whatever the elements and
        /// priorities are (#350).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Write(PriorityQueue<TElement, TPriority> value, ref Writer writer)
        {
            if (PriorityQueueHeap.Plan<TElement, TPriority>.Usable)
            {
                PriorityQueueHeap.Write<TElement, TPriority, ValueTupleFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>>(value, ref writer);
                return;
            }
            PriorityQueueItemsFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>
                .WriteItems(value.UnorderedItems, ref writer);
        }

        /// <summary>The fewest bytes a pair takes, which bounds what a queue allocates ahead of them.</summary>
        internal static int MinPairSize =>
            NinoElements.MinSingleSize<TElement, TElementFormatter>() +
            NinoElements.MinSingleSize<TPriority, TPriorityFormatter>();

        public void Deserialize(ref Reader reader, ref PriorityQueue<TElement, TPriority> value)
        {
            if (!reader.TryReadLengthOrDiscard(ref value, MinPairSize, out int length))
                return;

            var queue = value;
            bool fresh = queue == null;
            if (fresh)
            {
                value = queue = Create(length, reader.Remaining);
            }
            else
            {
                NinoRecycler.DiscardAll<(TElement, TPriority),
                    ValueTupleFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>>(queue.UnorderedItems);
                queue.Clear();
            }

            Read(queue, length, ref reader, fresh);
        }

        /// <summary>
        /// A queue sized for the pairs, unless they would take far more memory than the data (large elements or
        /// priorities): then it grows as they are added.
        /// </summary>
        internal static PriorityQueue<TElement, TPriority> Create(int length, int remaining) =>
            new(Unsafe.SizeOf<(TElement, TPriority)>() > 2 * NinoElements.Amplification &&
                NinoElements.Heavy(Unsafe.SizeOf<(TElement, TPriority)>(), MinPairSize)
                    ? NinoElements.Capacity(length, Unsafe.SizeOf<(TElement, TPriority)>(), remaining)
                    : length);

        /// <summary>
        /// Read into its heap and published where the pairs are in heap order under its comparer, as Nino writes them
        /// (<see cref="PriorityQueueHeap.Adopt"/>), else enqueued as they are read. Either way a read rejected half way
        /// leaves the queue empty.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Read(PriorityQueue<TElement, TPriority> queue, int length, ref Reader reader, bool fresh)
        {
            if (length == 0)
                return;

            if (PriorityQueueHeap.Plan<TElement, TPriority>.Usable)
            {
                // An existing queue's heap grown for them as enqueuing them would grow it (step by step, to the same
                // capacity), unless it would take far more memory than the data.
                if (!fresh && NinoElements.Fits(length, Unsafe.SizeOf<(TElement, TPriority)>(), reader.Remaining))
                {
                    for (int capacity = queue.EnsureCapacity(0); capacity < length;)
                        capacity = queue.EnsureCapacity(capacity + 1);
                }
                PriorityQueueHeap.Adopt<TElement, TPriority, ValueTupleFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>>(queue, length, ref reader, fresh, out bool adopted);
                if (adopted)
                {
                    return;
                }
            }
            ReadPublic(queue, length, ref reader);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadPublic(PriorityQueue<TElement, TPriority> queue, int length, ref Reader reader)
        {
            bool read = false;
            try
            {
                var pairs = new NinoReads<(TElement, TPriority),
                    ValueTupleFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>>(length, ref reader);
                for (int i = 0; i < length; i++)
                {
                    var (element, priority) = pairs.Next(i);
                    queue.Enqueue(element, priority);
                }
                pairs.Close(ref reader);
                read = true;
            }
            finally
            {
                if (!read)
                    queue.Clear();
            }
        }
    }

    /// <summary>A priority queue's unordered items as a sequence of (element, priority) pairs.</summary>
    public struct PriorityQueueItemsFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>
        : INinoFormatter<PriorityQueue<TElement, TPriority>.UnorderedItemsCollection>
        where TElementFormatter : struct, INinoFormatter<TElement>
        where TPriorityFormatter : struct, INinoFormatter<TPriority>
    {
        public void Serialize(PriorityQueue<TElement, TPriority>.UnorderedItemsCollection value, ref Writer writer)
        {
            if (!writer.TryWriteNullLength(value))
            {
                if (PriorityQueueHeap.Items<TElement, TPriority>.Usable)
                    PriorityQueueHeap.Write<TElement, TPriority, ValueTupleFormatter<TElement, TPriority,
                        TElementFormatter, TPriorityFormatter>>(PriorityQueueHeap.Items<TElement, TPriority>.Owner(value),
                        ref writer);
                else
                    WriteItems(value, ref writer);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteItems(PriorityQueue<TElement, TPriority>.UnorderedItemsCollection value,
            ref Writer writer) =>
            NinoGather.Write<(TElement, TPriority),
                ValueTupleFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>,
                NinoGathered.Enumerated<(TElement, TPriority),
                    PriorityQueue<TElement, TPriority>.UnorderedItemsCollection.Enumerator>>(
                new(value.GetEnumerator()), value.Count, ref writer);

        public void Deserialize(ref Reader reader,
            ref PriorityQueue<TElement, TPriority>.UnorderedItemsCollection value)
        {
            int minPair = PriorityQueueFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>.MinPairSize;
            if (!reader.TryReadLengthOrDiscard(ref value, minPair, out int length))
                return;

            var queue = PriorityQueueFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>
                .Create(length, reader.Remaining);
            PriorityQueueFormatter<TElement, TPriority, TElementFormatter, TPriorityFormatter>
                .Read(queue, length, ref reader, fresh: true);
            NinoRecycler.Replace(ref value, queue.UnorderedItems);
        }
    }
}
#endif
