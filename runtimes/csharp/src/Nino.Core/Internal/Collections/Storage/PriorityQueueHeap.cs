#if NET8_0_OR_GREATER
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Reflection;

namespace Nino.Core.Internal
{
    internal static class PriorityQueueHeap
    {
        internal static readonly bool Usable = ObjectTypes.Passes(Check);

        internal static class Items<TElement, TPriority>
        {
            internal static readonly bool Usable = Plan<TElement, TPriority>.Usable && ObjectTypes.Passes(Check);

            private static bool Check()
            {
                var queue = new PriorityQueue<TElement, TPriority>();
#if !NET10_0_OR_GREATER
                var items = queue.UnorderedItems;
                var field = typeof(PriorityQueue<TElement, TPriority>.UnorderedItemsCollection)
                    .GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic);
                _offset = ObjectFields.OffsetOfField<PriorityQueue<TElement, TPriority>>(items, field);
                if (!ObjectFields.Holds(items, _offset, queue))
                    return false;
#endif
                return ReferenceEquals(Owner(queue.UnorderedItems), queue);
            }

#if NET10_0_OR_GREATER
            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_queue")]
            internal static extern ref PriorityQueue<TElement, TPriority> Owner(
                PriorityQueue<TElement, TPriority>.UnorderedItemsCollection items);
#else
            private static int _offset;

            internal static PriorityQueue<TElement, TPriority> Owner(
                PriorityQueue<TElement, TPriority>.UnorderedItemsCollection items) =>
                ObjectFields.At<PriorityQueue<TElement, TPriority>>(items, _offset);
#endif
        }

        internal static class Plan<TElement, TPriority>
        {
            internal static readonly bool Usable = PriorityQueueHeap.Usable && ObjectTypes.Passes(CheckFields);

            private static bool CheckFields()
            {
                var queue = new PriorityQueue<TElement, TPriority>(2);
                // The first enqueue touches the closed type's fields without invoking a priority comparer.
                queue.Enqueue(default, default);
                return Fields<TElement, TPriority>.Size(queue) == queue.Count &&
                       Fields<TElement, TPriority>.Version(queue) == 1 &&
                       Fields<TElement, TPriority>.Nodes(queue).Length == queue.EnsureCapacity(0);
            }
        }

        /// <summary>
        /// Writes the count and the queue's heap, its nodes as one run of pairs through the run loops (raw pairs and
        /// blocks as one block, others pair by pair through the pair's formatter <typeparamref name="TFormatter"/>),
        /// whatever the element and the priority are (#350).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Write<TElement, TPriority, TFormatter>(PriorityQueue<TElement, TPriority> queue,
            ref Writer writer) where TFormatter : struct, INinoFormatter<(TElement, TPriority)>
        {
            int version = Fields<TElement, TPriority>.Version(queue);
            var nodes = Fields<TElement, TPriority>.Nodes(queue);
            int count = Fields<TElement, TPriority>.Size(queue);
            if ((uint)count > (uint)nodes.Length)
                NinoThrow.ModifiedDuringWrite();
            NinoCollections.WriteSpan<(TElement, TPriority), TFormatter>(
                new System.ReadOnlySpan<(TElement, TPriority)>(nodes, 0, count), ref writer);
            if (Fields<TElement, TPriority>.Version(queue) != version)
                NinoThrow.ModifiedDuringWrite();
        }

        /// <summary>
        /// Reads <paramref name="count"/> pairs straight into the empty queue's heap through the run's read loop, then
        /// publishes them when they are in heap order under its comparer (each priority at least its parent's, as a
        /// heap Nino wrote is): enqueued in that order, the queue would hold the same heap. Out of order under this
        /// comparer, they are enqueued one by one. Nothing is read (<paramref name="adopted"/> false) where the queue
        /// is not empty or its heap has no room for them. The queue stays empty until published: a read rejected half
        /// way leaves it empty.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Adopt<TElement, TPriority, TFormatter>(PriorityQueue<TElement, TPriority> queue,
            int count, ref Reader reader, bool fresh, out bool adopted) where TFormatter : struct, INinoFormatter<(TElement, TPriority)>
        {
            var nodes = Fields<TElement, TPriority>.Nodes(queue);
            adopted = queue.Count == 0 && nodes.Length >= count;
            if (!adopted)
            {
                return;
            }
            var heap = new System.Span<(TElement, TPriority)>(nodes, 0, count);
            // A previous failed adoption can leave references in an existing queue's unpublished slots.
            if (!fresh && !NinoElements.ReadOverwrites<(TElement, TPriority), TFormatter>())
                heap.Clear();
            NinoRuns.Read<(TElement, TPriority), TFormatter>(heap, ref reader);
            if (InHeapOrder(heap, queue.Comparer))
            {
                Fields<TElement, TPriority>.Size(queue) = count;
                Fields<TElement, TPriority>.Version(queue) += count;
                return;
            }

            // Not a heap under this comparer: enqueued one by one from a copy.
            var pairs = heap.ToArray();
            heap.Clear();
            new NinoGather.Adds<PriorityQueue<TElement, TPriority>, (TElement, TPriority), Enqueue<TElement, TPriority>>(
                queue).Add(pairs);
        }

        internal readonly struct Enqueue<TElement, TPriority> :
            INinoAdder<PriorityQueue<TElement, TPriority>, (TElement, TPriority)>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(PriorityQueue<TElement, TPriority> target, (TElement, TPriority) item) =>
                target.Enqueue(item.Item1, item.Item2);
        }

        /// <summary>Whether every priority is at least its parent's (a 4-ary heap: the parent of i is (i - 1) / 4).</summary>
        private static bool InHeapOrder<TElement, TPriority>(System.ReadOnlySpan<(TElement, TPriority)> heap,
            IComparer<TPriority> comparer)
        {
            return typeof(TPriority).IsValueType && ReferenceEquals(comparer, Comparer<TPriority>.Default)
                ? InHeapOrder<TElement, TPriority, DefaultOrder>(heap, comparer)
                : InHeapOrder<TElement, TPriority, CustomOrder>(heap, comparer);
        }

        private struct DefaultOrder { }
        private struct CustomOrder { }

        private static bool InHeapOrder<TElement, TPriority, TOrder>(System.ReadOnlySpan<(TElement, TPriority)> heap,
            IComparer<TPriority> comparer) where TOrder : struct
        {
            for (int i = 1; i < heap.Length; i++)
            {
                TPriority item = heap[i].Item2, parent = heap[(i - 1) >> 2].Item2;
                int order = typeof(TOrder) == typeof(DefaultOrder)
                    ? Comparer<TPriority>.Default.Compare(item, parent)
                    : comparer.Compare(item, parent);
                if (order < 0)
                    return false;
            }
            return true;
        }

        private static bool Check()
        {
            var queue = new PriorityQueue<int, int>(8);
            for (int i = 0; i < 8; i++)
                queue.Enqueue(20 + i, i);
            var nodes = Fields<int, int>.Nodes(queue);
            if (nodes.Length != 8 || Fields<int, int>.Size(queue) != 8 || Fields<int, int>.Version(queue) != 8 ||
                nodes[0] != (20, 0))
                return false;

            queue.Enqueue(99, -1);
            nodes = Fields<int, int>.Nodes(queue);
            return queue.Count == 9 && Fields<int, int>.Version(queue) == 9 &&
                   nodes[0] == (99, -1) && nodes[8] == (21, 1);
        }

        private static class Fields<TElement, TPriority>
        {
#if NET10_0_OR_GREATER
            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_nodes")]
            internal static extern ref (TElement, TPriority)[] Nodes(PriorityQueue<TElement, TPriority> queue);
            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_size")]
            internal static extern ref int Size(PriorityQueue<TElement, TPriority> queue);
            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_version")]
            internal static extern ref int Version(PriorityQueue<TElement, TPriority> queue);
#else
            private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            private static readonly int NodesOffset;
            private static readonly int SizeOffset;
            private static readonly int VersionOffset;

            // .NET 8/9 lack generic UnsafeAccessor. Prove the offsets on the closed queue before using them.
            static Fields()
            {
                var queue = new PriorityQueue<TElement, TPriority>();
                var type = typeof(PriorityQueue<TElement, TPriority>);
                NodesOffset = ObjectFields.OffsetOfField<(TElement, TPriority)[]>(queue, type.GetField("_nodes", Flags));
                SizeOffset = ObjectFields.OffsetOfField<int>(queue, type.GetField("_size", Flags));
                VersionOffset = ObjectFields.OffsetOfField<int>(queue, type.GetField("_version", Flags));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static ref (TElement, TPriority)[] Nodes(PriorityQueue<TElement, TPriority> queue) =>
                ref ObjectFields.At<(TElement, TPriority)[]>(queue, NodesOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static ref int Size(PriorityQueue<TElement, TPriority> queue) =>
                ref ObjectFields.At<int>(queue, SizeOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static ref int Version(PriorityQueue<TElement, TPriority> queue) =>
                ref ObjectFields.At<int>(queue, VersionOffset);
#endif
        }
    }
}
#endif
