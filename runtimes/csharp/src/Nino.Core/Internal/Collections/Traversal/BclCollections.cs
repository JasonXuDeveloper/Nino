using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>The verified node offsets exposed as scalars for the JIT's fixed-width writer.</summary>
    internal static class SortedSetWriteOffsets<T>
    {
        private static readonly SortedSetNodes.NodeOffsets Offsets = SortedSetNodes.Offsets<T>(SortedSetNodes.Layout);
        public static readonly nint Left = Offsets.Left;
        public static readonly nint Right = Offsets.Right;
        public static readonly nint Item = Offsets.Item;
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
                    // The list it wraps, written as a list is (a subclass too: reading its items runs none of its
                    // code). Through ICollection it was enumerated or copied out, an element at a time.
                    if (!CollectionViews.Collection || CollectionFields.List(wrapper) is not { } wrapped)
                        return false;
                    NinoCollections.WriteSpan<T, TFormatter>(ListAccess.AsSpan<T>(wrapped), ref writer);
                    return true;
                default:
                    return false;
            }
        }


        /// <summary>
        /// Walked out of its tree where the layout is known, else through its enumerator. Out of line: inlined, the walk's setup took
        /// registers and stack from every caller (asm.py: SortedSet&lt;int&gt;'s write 55 to 76 stack accesses).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteSorted(SortedSet<T> sorted, ref Writer writer)
        {
            if (SortedSetNodes.Layout != 0 && SortedSetTrees.CanFill(sorted))
            {
                WriteTree(sorted, ref writer);
            }
            else
            {
                NinoGather.Write<T, TFormatter, NinoGathered.Enumerated<T, SortedSet<T>.Enumerator>>(
                    new(sorted.GetEnumerator()), sorted.Count, ref writer);
            }
        }

        /// <summary>Writes a verified red-black tree and checks its version around the complete walk.</summary>
        internal static void WriteTree(SortedSet<T> tree, ref Writer writer)
        {
            ref int version = ref CollectionFields.Version(tree);
            int before = Volatile.Read(ref version);
            object root = CollectionFields.Root(tree);
            int count = tree.Count;
            if (!NinoTreeWalk.TryWriteFixedNodes<T, TFormatter, FixedNodes>(root, count, ref writer))
                SortedSetNodes<T>.Items(root).Write<TFormatter>(count, ref writer);
            if (Volatile.Read(ref version) != before)
                NinoThrow.ModifiedDuringWrite();
        }

        private readonly struct FixedNodes : INinoFixedTreeNodes<T>
        {
            public object EmptyNode => null;
            public nint LeftOffset => SortedSetWriteOffsets<T>.Left;
            public nint RightOffset => SortedSetWriteOffsets<T>.Right;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void CopyItem(object node, ref T item) =>
                item = ObjectFields.At<T>(node, SortedSetWriteOffsets<T>.Item);
        }

        /// <summary>Walked along its ring of nodes a chunk at a time where its layout was checked, else its enumerator.
        /// Out of line as <see cref="WriteSorted"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteLinked(LinkedList<T> linked, ref Writer writer)
        {
            if (CollectionViews.LinkedList)
            {
                ref int version = ref CollectionFields.Version(linked);
                int before = Volatile.Read(ref version);
                int count = linked.Count;
                var head = CollectionFields.Head(linked);
                int size = NinoGather.FixedSize<T, TFormatter>();
                if (size == 0)
                {
                    NinoGather.Write<T, TFormatter, Ring>(new Ring(linked), count, ref writer);
                    return;
                }

                ref byte destination = ref writer.ReserveCounted(count, size);
                var node = head;
                for (int i = 0; i < count; i++)
                {
                    if (node == null)
                        NinoThrow.ModifiedDuringWrite();
                    var fields = Unsafe.As<CollectionFields.LinkedNode<T>>(node);
                    destination = ref NinoGather.WriteFixedNext<T, TFormatter>(in fields.item, ref destination, size);
                    node = fields.next;
                }
                if (node != head || Volatile.Read(ref version) != before)
                    NinoThrow.ModifiedDuringWrite();
            }
            else
            {
                NinoGather.Write<T, TFormatter, NinoGathered.Enumerated<T, LinkedList<T>.Enumerator>>(
                    new(linked.GetEnumerator()), linked.Count, ref writer);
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
            try
            {
                NinoRuns.Read<T, TFormatter>(items.AsSpan(0, length), ref reader, prechecked: true);
            }
            catch
            {
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                    Array.Clear(items, 0, length);
                throw;
            }

            ObjectFields.At<int>(builder, CollectionViews.BuilderSize) = length;
            ObjectFields.At<int>(builder, CollectionViews.BuilderVersion)++;
        }

        /// <summary>
        /// A new <typeparamref name="TCollection"/> of the <paramref name="length"/> elements that follow, if it is a
        /// concurrent stack, queue or bag, which the runtime builds faster from an array than element by element;
        /// otherwise null, and nothing is read.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static TCollection TryCreate<TCollection>(int length, ref Reader reader) where TCollection : class
        {
            bool bag = typeof(TCollection) == typeof(ConcurrentBag<T>);
            bool queue = typeof(TCollection) == typeof(ConcurrentQueue<T>);
            if (!bag && !queue && typeof(TCollection) != typeof(ConcurrentStack<T>))
                return null;

            // PushRange and the bag's constructor amortize node publication and queue lookup.
            // Keep direct delivery for short queues and stacks, and for long Arm64 bags.
            bool direct = !bag && length <= 32;
#if NET8_0_OR_GREATER
            direct |= bag && length > 32 && NinoSimd.HasArm64;
#endif
            if (direct && NinoTreeInput<T>.ReadsRaw<TFormatter>())
                return CreateFromNative<TCollection>(length, ref reader);

            // Keep each constructor in its own staged target. A shared generic Commit can
            // inline three unrelated constructors into the same Tier1 body.
            if (bag)
                return (TCollection)(object)NinoGather.ReadStaged<T, TFormatter, StagedBag, ConcurrentBag<T>>(
                    default, length, ref reader);
            if (queue)
                return (TCollection)(object)NinoGather.ReadStaged<T, TFormatter, StagedQueue, ConcurrentQueue<T>>(
                    default, length, ref reader);
            return (TCollection)(object)NinoGather.ReadStaged<T, TFormatter, StagedStack, ConcurrentStack<T>>(
                default, length, ref reader);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static TCollection CreateFromNative<TCollection>(int length, ref Reader reader)
            where TCollection : class
        {
            if (typeof(TCollection) == typeof(ConcurrentQueue<T>))
                return (TCollection)(object)FillNative<ConcurrentQueue<T>, Enqueue>(
                    new ConcurrentQueue<T>(), length, ref reader);
            if (typeof(TCollection) == typeof(ConcurrentBag<T>))
                return (TCollection)(object)FillNative<ConcurrentBag<T>, AddToBag>(
                    new ConcurrentBag<T>(), length, ref reader);
#if NET8_0_OR_GREATER
            var stack = ConcurrentStackNodes<T>.TryReadNative(length, ref reader);
            if (stack != null)
                return (TCollection)(object)stack;
#endif
            return (TCollection)(object)FillNative<ConcurrentStack<T>, ConcurrentStackFormatter<T, TFormatter>.Adder>(
                new ConcurrentStack<T>(), length, ref reader);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TCollection FillNative<TCollection, TAdder>(TCollection collection, int length, ref Reader reader)
            where TAdder : struct, INinoAdder<TCollection, T>
        {
            var adds = new NinoGather.Adds<TCollection, T, TAdder>(collection);
            NinoGather.ReadNative<T, NinoGather.Adds<TCollection, T, TAdder>>(ref adds, length, ref reader);
            return collection;
        }

        private readonly struct Enqueue : INinoAdder<ConcurrentQueue<T>, T>
        {
            public void Add(ConcurrentQueue<T> target, T item) => target.Enqueue(item);
        }

        private readonly struct AddToBag : INinoAdder<ConcurrentBag<T>, T>
        {
            public void Add(ConcurrentBag<T> target, T item) => target.Add(item);
        }

        private readonly struct StagedQueue : INinoStagedTarget<T, ConcurrentQueue<T>>
        {
            public ConcurrentQueue<T> Commit(T[] items, int count) =>
                new(new RentedItems<T>(items, count));
        }

        private readonly struct StagedBag : INinoStagedTarget<T, ConcurrentBag<T>>
        {
            public ConcurrentBag<T> Commit(T[] items, int count) =>
                new(new RentedItems<T>(items, count));
        }

        private readonly struct StagedStack : INinoStagedTarget<T, ConcurrentStack<T>>
        {
            public ConcurrentStack<T> Commit(T[] items, int count)
            {
                var stack = new ConcurrentStack<T>();
                if (count != 0)
                    stack.PushRange(items, 0, count);
                return stack;
            }
        }

        /// <summary>
        /// The items of a <see cref="LinkedList{T}"/> along its ring of nodes (<see cref="CollectionFields.LinkedNode{T}"/>),
        /// a chunk at a time: the list's count of them, then back at its head with its version unchanged, or it changed
        /// during the walk.
        /// </summary>
        private struct Ring : INinoGatherSource<T>
        {
            private readonly LinkedList<T> _list;
            private readonly LinkedListNode<T> _head;
            private LinkedListNode<T> _node;
            private int _left;
            private readonly int _version;

            public Ring(LinkedList<T> list)
            {
                _list = list;
                _head = _node = CollectionFields.Head(list);
                _left = list.Count;
                _version = CollectionFields.Version(list);
            }

            public int Fill(Span<T> chunk)
            {
                int filled = Math.Min(_left, chunk.Length);
                var node = _node;
                ref T at = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(chunk);
                for (int i = 0; i < filled; i++)
                {
                    if (node == null)
                        NinoThrow.ModifiedDuringWrite();
                    var fields = Unsafe.As<CollectionFields.LinkedNode<T>>(node);
                    Unsafe.Add(ref at, i) = fields.item;
                    node = fields.next;
                }

                _node = node;
                _left -= filled;
                return filled;
            }

            public void Finish()
            {
                if (_node != _head || CollectionFields.Version(_list) != _version)
                    NinoThrow.ModifiedDuringWrite();
            }
        }

        /// <summary>
        /// Each chunk's items linked as new nodes, and the list's fields set once at the end (<see cref="Close"/>), where
        /// its layout was checked: AddLast checks the node, links it in and bumps the count and the version per element
        /// (a third of the time a list of ints takes to build). Until then the list is empty: a read rejected half way
        /// leaves no node in it.
        /// </summary>
        private struct Links : INinoGatherTarget<T>
        {
            private readonly LinkedList<T> _list;
            private LinkedListNode<T> _first, _last;
            private int _count;

            public Links(LinkedList<T> list)
            {
                _list = list;
                _first = _last = null;
                _count = 0;
            }

            public void Add(Span<T> chunk)
            {
                var last = _last;
                foreach (var item in chunk)
                {
                    var node = new LinkedListNode<T>(item);
                    CollectionFields.Append(_list, node, last);
                    _first ??= node;
                    last = node;
                }

                _last = last;
                _count += chunk.Length;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private LinkedListNode<T> Append(T item, LinkedListNode<T> last)
            {
                var node = new LinkedListNode<T>(item);
                CollectionFields.Append(_list, node, last);
                return node;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public void ReadNative(int length, ref Reader reader)
            {
                if (length == 0)
                    return;

                int size = Unsafe.SizeOf<T>();
                ref byte source = ref reader.ReadElements(length, size);
                var first = Append(NinoUnsafe.Read<T>(ref source), null);
                var last = first;
                for (int i = 1; i < length; i++)
                {
                    source = ref Unsafe.Add(ref source, size);
                    last = Append(NinoUnsafe.Read<T>(ref source), last);
                }

                _first = first;
                _last = last;
                _count = length;
            }

            public void Close()
            {
                if (_last == null)
                    return;
                CollectionFields.Close(_first, _last);
                CollectionFields.Head(_list) = _first;
                CollectionFields.Count(_list) = _count;
                CollectionFields.Version(_list)++;
            }
        }

        private struct AddLast : INinoAdder<LinkedList<T>, T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(LinkedList<T> target, T item) => target.AddLast(item);
        }

        /// <summary>
        /// Read a chunk at a time and linked (<see cref="Links"/>), or added through AddLast where the list's layout
        /// is not known or it is not empty. Out of line: the target's fields and both calls
        /// inlined into every read of a list took stack there (asm.py).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadLinked(LinkedList<T> linked, int length, ref Reader reader)
        {
            if (!CollectionViews.LinkedList || linked.Count != 0)
            {
                var adds = new NinoGather.Adds<LinkedList<T>, T, AddLast>(linked);
                NinoGather.ReadAll<T, TFormatter, NinoGather.Adds<LinkedList<T>, T, AddLast>>(ref adds, length,
                    ref reader);
                return;
            }

            var links = new Links(linked);
            if (NinoTreeInput<T>.ReadsRaw<TFormatter>())
                links.ReadNative(length, ref reader);
            else
                NinoGather.ReadAll<T, TFormatter, Links>(ref links, length, ref reader);
            links.Close();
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
                    new NinoGather.Adds<SortedSet<T>, T, SortedAdds>(_set).Add(items.AsSpan(0, count));
                return _set;
            }
        }

        private readonly struct SortedAdds : INinoAdder<SortedSet<T>, T>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(SortedSet<T> target, T item) => target.Add(item);
        }
    }
}
