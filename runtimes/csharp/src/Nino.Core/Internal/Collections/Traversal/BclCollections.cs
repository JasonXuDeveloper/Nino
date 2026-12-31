using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>A <see cref="LinkedList{T}"/>'s ring of nodes from its head. The item's place is a scalar, no type
    /// argument: a walk over a class's nodes would be shared code, a lookup and a call per node in the loop.</summary>
    internal struct LinkedNodeWalk : INinoNodeWalk
    {
        private readonly object _head;
        private readonly nint _item;
        private object _node;

        private LinkedNodeWalk(object head, nint item)
        {
            _head = _node = head;
            _item = item;
        }

        public static LinkedNodeWalk Of<T>(LinkedListNode<T> head) =>
            new(head, head == null ? 0 : ObjectFields.OffsetOf(head, ref Unsafe.As<CollectionFields.LinkedNode<T>>(head).item));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryTake(out object node)
        {
            node = _node;
            if (node == null)
                return false;
            // The references lie in front of the item, whatever its type.
            object next = Unsafe.As<CollectionFields.LinkedNode<object>>(node).next;
            if (next == _head)
                next = null;
            _node = next;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Value(object node) => ref ObjectFields.At<byte>(node, _item);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Key(object node, nint offset) => ref ObjectFields.At<byte>(node, _item + offset);
    }

    /// <summary>
    /// <see cref="CollectionFormatter{TCollection,T,TFormatter}"/> for the runtime's own collections (and types derived
    /// from them): each one through its own methods, or its fields where <see cref="CollectionViews"/> checked their
    /// layout, rather than through <see cref="ICollection{T}"/>. The bytes are those of the general path.
    /// </summary>
    internal static class BclCollections<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
    {
        /// <summary>Writes <paramref name="value"/> (not null) if it is one of these collections.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWrite(ICollection<T> value, ref Writer writer)
        {
            switch (value)
            {
                case SortedSet<T> sorted:
                    WriteSorted(sorted, ref writer);
                    return true;
                case LinkedList<T> linked:
                    WriteLinked(linked, ref writer);
                    return true;
                case System.Collections.ObjectModel.Collection<T> wrapper:
                    // A subclass too: reading its items runs none of its code.
                    return CollectionViews.Collection &&
                           NinoCollections.TryWriteWrapped<T, TFormatter>(CollectionFields.Wrapped(wrapper), ref writer);
                default:
                    return false;
            }
        }

        /// <summary>
        /// Walked along its tree where the set's own fields hold it and the nodes' layout is known, else through its
        /// enumerator. Out of line: inlined, the walk took registers and stack from every caller (SortedSet&lt;int&gt;'s
        /// write 55 to 76 stack accesses).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSorted(SortedSet<T> sorted, ref Writer writer)
        {
            int count = sorted.Count;
            if (SortedSetNodes.Layout == 0 || !SortedSetTrees.CanFill(sorted))
            {
                NinoGathered.Enumerated<T, SortedSet<T>.Enumerator>.Write<TFormatter>(
                    sorted.GetEnumerator(), count, ref writer);
                return;
            }

            ref int version = ref CollectionFields.Version(sorted);
            int before = Volatile.Read(ref version);
            NinoTreeWalk.Write<T, TFormatter, SortedSetNodes<T>, NinoTreeWalk.NoMore>(CollectionFields.Root(sorted), count,
                ref writer);
            if (Volatile.Read(ref version) != before)
                NinoThrow.ModifiedDuringWrite();
        }

        /// <summary>Walked along its ring of nodes where its layout was checked (<see cref="NinoNodes"/>; values of a
        /// fixed size from both its ends, <see cref="WriteRing"/>), else its enumerator. Out of line as
        /// <see cref="WriteSorted"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteLinked(LinkedList<T> linked, ref Writer writer)
        {
            if (CollectionViews.LinkedList)
            {
                ref int version = ref CollectionFields.Version(linked);
                int before = Volatile.Read(ref version);
                int count = linked.Count;
                var head = CollectionFields.Head(linked);
                if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoGather.FixedSize<T, TFormatter>() > 0)
                    WriteRing(head, count, ref writer);
                else
                    NinoNodes.Write<T, TFormatter, LinkedNodeWalk>(LinkedNodeWalk.Of(head), count, ref writer);
                if (Volatile.Read(ref version) != before)
                    NinoThrow.ModifiedDuringWrite();
            }
            else
            {
                NinoGathered.Enumerated<T, LinkedList<T>.Enumerator>.Write<TFormatter>(
                    linked.GetEnumerator(), linked.Count, ref writer);
            }
        }

        /// <summary>
        /// Reads <paramref name="length"/> elements into <paramref name="collection"/> (empty) if it is one of these
        /// collections.
        /// </summary>
        public static bool TryRead(ICollection<T> collection, int length, ref Reader reader)
        {
            switch (collection)
            {
                case SortedSet<T> sorted:
                    ReadSorted(sorted, length, ref reader);
                    return true;
                case LinkedList<T> linked:
                    ReadLinked(linked, length, ref reader);
                    return true;
                case ReadOnlyCollectionBuilder<T> builder when CollectionViews.ReadOnlyCollectionBuilder &&
                    builder.Count == 0 && (length <= builder.Capacity ||
                        !NinoKind<T, TFormatter>.Heavy || NinoElements.Fits(length, Unsafe.SizeOf<T>(), reader.Remaining)):
                    ReadBuilder(builder, length, ref reader);
                    return true;
                default:
                    return false;
            }
        }

        private static void ReadBuilder(ReadOnlyCollectionBuilder<T> builder, int length, ref Reader reader)
        {
            if (length == 0)
                return;
            if (builder.Capacity < length)
                builder.Capacity = length;

            var items = ObjectFields.At<T[]>(builder, CollectionViews.BuilderItems);
            // The next read into these slots finds nothing of a rejected one. A finally, not a catch that rethrows: see
            // NinoFill.
            bool read = false;
            try
            {
                NinoRuns.Read<T, TFormatter>(items.AsSpan(0, length), ref reader, prechecked: true);
                read = true;
            }
            finally
            {
                if (!read)
                    Array.Clear(items, 0, length);
            }

            ObjectFields.At<int>(builder, CollectionViews.BuilderSize) = length;
            ObjectFields.At<int>(builder, CollectionViews.BuilderVersion)++;
        }

        /// <summary>
        /// A new <typeparamref name="TCollection"/> of the <paramref name="length"/> elements that follow, if it is a
        /// concurrent stack, queue or bag: read straight into its storage where the runtime keeps it as checked, else
        /// from a rented array through its constructor. Null, and nothing read, for other collection types.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static TCollection TryCreate<TCollection>(int length, ref Reader reader) where TCollection : class
        {
            object built = null;
            if (typeof(TCollection) == typeof(ConcurrentStack<T>))
            {
#if NET8_0_OR_GREATER
                built = ConcurrentStackNodes<T>.TryRead<TFormatter>(length, ref reader);
#endif
            }
            else if (typeof(TCollection) == typeof(ConcurrentQueue<T>))
            {
#if NET10_0_OR_GREATER
                built = ConcurrentQueueSegments<T>.TryRead<TFormatter>(length, ref reader);
#endif
            }
            else if (typeof(TCollection) == typeof(ConcurrentBag<T>))
            {
#if NET10_0_OR_GREATER
                built = ConcurrentBagQueues<T>.TryRead<TFormatter>(length, ref reader);
#endif
            }
            else
                return null;

            return Unsafe.As<TCollection>(built ??
                NinoGather.ReadStaged<T, TFormatter, Constructed<TCollection>, object>(default, length, ref reader));
        }

        // Each constructor adds the items in their order.
        private readonly struct Constructed<TCollection> : INinoStagedTarget<T, object>
        {
            public object Commit(T[] items, int count)
            {
                var rented = new RentedItems<T>(items, count);
                if (typeof(TCollection) == typeof(ConcurrentStack<T>))
                    return new ConcurrentStack<T>(rented);
                if (typeof(TCollection) == typeof(ConcurrentQueue<T>))
                    return new ConcurrentQueue<T>(rented);
                return new ConcurrentBag<T>(rented);
            }
        }

        // From both ends of the ring at once: each node waits for the load of the one before it, so two walks take half
        // as long as one. They meet, or the list changed.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteRing(LinkedListNode<T> head, int count, ref Writer writer)
        {
            int size = NinoGather.FixedSize<T, TFormatter>(), lead = NinoGather.Lead<T, TFormatter>(count);
            ref byte first = ref NinoGather.Reserve(count, size, lead, ref writer);
            ref byte at = ref Unsafe.Add(ref first, lead);
            ref byte end = ref Unsafe.Add(ref at, (nint)count * size);
            LinkedListNode<T> next = head, last = head;
            for (int pairs = count >> 1; pairs != 0; pairs--)
            {
                next = Put(next, ref at).next;
                at = ref Unsafe.Add(ref at, size);
                last = Unsafe.As<CollectionFields.LinkedNode<T>>(last).prev;
                end = ref Unsafe.Subtract(ref end, size);
                Put(last, ref end);
            }

            if ((count & 1) != 0)
                next = Put(next, ref at).next;
            if (next != last)
                NinoThrow.ModifiedDuringWrite();
            NinoGather.Settle<T, TFormatter>(ref first, lead, count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static CollectionFields.LinkedNode<T> Put(LinkedListNode<T> node, ref byte destination)
        {
            // A node taken out of its list has no links.
            if (node == null)
                NinoThrow.ModifiedDuringWrite();
            var fields = Unsafe.As<CollectionFields.LinkedNode<T>>(node);
            NinoGather.WriteFixedItem<T, TFormatter>(in fields.item, ref destination);
            return fields;
        }

        private struct AddLast : INinoAdder<LinkedList<T>, T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(LinkedList<T> target, T item) => target.AddLast(item);
        }

        /// <summary>
        /// Each element linked as a new node, and the list's fields set once at the end, where its layout was checked and
        /// it is empty: AddLast checks the node, links it in and bumps the count and the version per element (a third of
        /// the time a list of ints takes to build). Until then the list is empty: a read rejected half way leaves no node
        /// in it.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadLinked(LinkedList<T> linked, int length, ref Reader reader)
        {
            if (!CollectionViews.LinkedList || linked.Count != 0)
            {
                NinoCollections.AddAll<LinkedList<T>, T, TFormatter, AddLast>(linked, length, ref reader);
                return;
            }
            if (length == 0)
                return;

            var items = new NinoReads<T, TFormatter>(length, ref reader);
            T item = default;
            var first = ReadNode(linked, 0, ref items, ref item);
            CollectionFields.Link(length == 1 ? first : ReadRest(linked, first, ref items), first);
            items.Close(ref reader);
            CollectionFields.Head(linked) = first;
            CollectionFields.Count(linked) = length;
            CollectionFields.Version(linked)++;
        }

        // The nodes behind the first; gives the last. Out of line, as x64 has registers for what this loop keeps over
        // an allocation (the list, the last node, the new one, the source and the index) and for nothing more.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static LinkedListNode<T> ReadRest(LinkedList<T> linked, LinkedListNode<T> last,
            ref NinoReads<T, TFormatter> items)
        {
            T item = default;
            for (int i = 1; i < items.Length; i++)
            {
                var node = ReadNode(linked, i, ref items, ref item);
                CollectionFields.Link(last, node);
                last = node;
            }
            return last;
        }

        // An object goes through item, a local of the loop's own method: one in here would be copied out and cleared
        // for each element.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static LinkedListNode<T> ReadNode(LinkedList<T> linked, int i, ref NinoReads<T, TFormatter> items,
            ref T item)
        {
            LinkedListNode<T> node;
            // Loaded once the node is allocated: nothing but what the loop keeps anyway lives over that.
            if (NinoReads<T, TFormatter>.Loads)
                node = new LinkedListNode<T>(items.Load(i));
            else
            {
                node = new LinkedListNode<T>(default(T));
#if NET8_0_OR_GREATER
                // Straight into its place, not copied there (100 (int, string): 5,313 cycles, 5,795 copied).
                if (typeof(T).IsValueType)
                    items.Next(i, ref node.ValueRef);
                else
#endif
                {
                    // By way of the local: a reference to the place would be one more value to keep over an object's
                    // allocations, and a store through it takes the checked write barrier.
                    item = default;
                    items.Next(i, ref item);
                    node.Value = item;
                }
            }
            CollectionFields.List(node) = linked;
            return node;
        }

        /// <summary>
        /// Read as an array, then built in one pass where the tree can be moved in (<see cref="SortedSetTrees.Fill{T}"/>),
        /// otherwise added one by one. Duplicates are dropped, as Add drops them.
        /// </summary>
        private static void ReadSorted(SortedSet<T> set, int length, ref Reader reader)
        {
            bool canFill = SortedSetTrees.CanFill(set);
            if (length > 0 && canFill && SortedSetNodes.Layout != 0 &&
                NinoTreeInput<T>.ReadsRaw<TFormatter>())
            {
                int stride = Unsafe.SizeOf<T>();
                ref byte payload = ref reader.ReadElements(length, stride);
                var input = NinoTreeInput<T>.FromWire<TFormatter>(
                    System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref payload, length * stride));
                if (input.Increasing(set.Comparer))
                {
                    SortedSetTrees.Publish(set, input);
                    return;
                }

                var unordered = ArrayPool<T>.Shared.Rent(length);
                try
                {
                    input.CopyTo(unordered.AsSpan(0, length));
                    SortedSetTrees.Fill(set, unordered, length);
                }
                finally
                {
                    NinoCollections.ReturnRented(unordered);
                }
                return;
            }

            ReadSortedStaged(set, length, ref reader, canFill);
        }

        // Comparers and duplicate checks see elements only after the whole input has been decoded.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadSortedStaged(SortedSet<T> set, int length, ref Reader reader, bool canFill) =>
            NinoGather.ReadStaged<T, TFormatter, SortedSetTarget, SortedSet<T>>(new(set, canFill), length, ref reader);

        private readonly struct SortedSetTarget : INinoStagedTarget<T, SortedSet<T>>
        {
            private readonly SortedSet<T> _set;
            private readonly bool _canFill;

            public SortedSetTarget(SortedSet<T> set, bool canFill)
            {
                _set = set;
                _canFill = canFill;
            }

            public SortedSet<T> Commit(T[] items, int count)
            {
                if (_canFill)
                    SortedSetTrees.Fill(_set, items, count);
                else
                    foreach (var item in items.AsSpan(0, count))
                        _set.Add(item);
                return _set;
            }
        }
    }
}
