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
    /// <summary>
    /// <c>ConcurrentQueue&lt;T&gt;</c>, <c>ConcurrentStack&lt;T&gt;</c>, <c>ConcurrentBag&lt;T&gt;</c> and other
    /// <c>IProducerConsumerCollection&lt;T&gt;</c>s: count (-1 = null), then the elements in the order they have to
    /// be added back (stacks bottom to top).
    /// </summary>
    public struct ProducerConsumerFormatter<[NinoCreated] TCollection, T, TFormatter> : INinoFormatter<TCollection>
        where TCollection : class, IProducerConsumerCollection<T>
        where TFormatter : struct, INinoFormatter<T>
    {
        public void Serialize(TCollection value, ref Writer writer)
        {
            if (writer.TryWriteNullLength(value))
                return;

            // Its enumerator's snapshot (Count could describe a different one; ToArray walks it into a new array besides).
            if (value.GetType() == typeof(ConcurrentQueue<T>))
            {
                WriteQueue(Unsafe.As<ConcurrentQueue<T>>(value), ref writer);
                return;
            }

#if NET8_0_OR_GREATER
            if (value.GetType() == typeof(ConcurrentStack<T>) &&
                ConcurrentStackNodes<T>.TryWrite<TFormatter>(Unsafe.As<ConcurrentStack<T>>(value), ref writer))
                return;
#endif
#if NET10_0_OR_GREATER
            if (value.GetType() == typeof(ConcurrentBag<T>) &&
                ConcurrentBagQueues<T>.TryWrite<TFormatter>(Unsafe.As<ConcurrentBag<T>>(value), ref writer))
                return;
#endif
            WriteOtherSnapshot(value, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteQueue(ConcurrentQueue<T> value, ref Writer writer)
        {
#if NET10_0_OR_GREATER
            if (ConcurrentQueueSegments<T>.TryWrite<TFormatter>(value, ref writer))
                return;
#endif
            NinoGather.Write<T, TFormatter, NinoGathered.Enumerated<T, IEnumerator<T>>>(new(value.GetEnumerator()), -1,
                ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteOtherSnapshot(TCollection value, ref Writer writer)
        {
            var items = value.ToArray(); // snapshot, safe against concurrent modification
            // ToArray() of a stack or bag is in pop order, and adding reverses it: written from its end.
            if (value is ConcurrentStack<T> || value is ConcurrentBag<T>)
            {
                if (NinoKind.Stride<T, TFormatter>() <= 0 && items.Length != 0)
                {
                    ref T last = ref Unsafe.Add(ref NinoUnsafe.GetArrayDataReference(items), items.Length - 1);
                    NinoRuns.Write<T, TFormatter>(new NinoRun(ref Unsafe.As<T, byte>(ref last), items.Length,
                        -Unsafe.SizeOf<T>(), NinoRun.NoKey, NinoRun.AllInUse), items.Length, ref writer);
                    return;
                }
                Array.Reverse(items); // a block copies a row
            }
            NinoCollections.WriteSpan<T, TFormatter>(items, ref writer);
        }

        public void Deserialize(ref Reader reader, ref TCollection value)
        {
            // Each element takes at least its fewest bytes (NinoElements.MinWireSize), which bounds what the
            // collection allocates ahead of them (NinoElements.Heavy).
            if (!reader.TryReadLengthOrDiscard(ref value, NinoElements.MinWireSize<T, TFormatter>(), out int length))
                return;

            if (value == null)
            {
                value = BclCollections<T, TFormatter>.TryCreate<TCollection>(length, ref reader);
                if (value != null)
                    return;
            }

            // Existing contents, also of a created instance (a factory may hand out a pooled one that is not empty).
            var collection = value ??= NinoActivator<TCollection>.Create();
            NinoRecycler.DrainAndDiscard<T, TFormatter>(collection);

            NinoCollections.AddAll<TCollection, T, TFormatter, Adder>(collection, length, ref reader);
        }

        private struct Adder : INinoAdder<TCollection, T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(TCollection target, T item) => target.TryAdd(item);
        }
    }
}
