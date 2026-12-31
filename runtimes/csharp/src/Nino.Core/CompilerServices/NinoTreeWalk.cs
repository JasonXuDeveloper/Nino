using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

#pragma warning disable CS8500 // The address of a struct that holds references: of a local on the stack only.

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// For Nino's own collections and packages (Nino.Immutable): the checked layout of a binary tree (a
    /// <c>SortedSet</c>'s red-black tree, the immutable collections' AVL trees) and where its nodes keep their element,
    /// for <see cref="NinoTreeWalk"/>. Implemented by a struct, so every call is direct.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoTreeNodes
    {
        /// <summary>The collection's empty node, or null for a null-terminated layout.</summary>
        object EmptyNode { get; }

        /// <summary>Where a node keeps its fields: one value, since code shared over reference types looks up every
        /// static it reads.</summary>
        NinoTreeOffsets Offsets { get; }
    }

    /// <summary>For <see cref="INinoTreeNodes"/>: where a tree's nodes keep their fields, in bytes from the first.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoTreeOffsets
    {
        internal readonly int Left, Right, Key, Value, More;

        /// <summary>The children, then the element, or a key and the value that goes with it; last the tree of a node's
        /// further elements (a hash bucket's), 0 where a node holds one.</summary>
        public NinoTreeOffsets(int left, int right, int key, int value, int more = 0)
        {
            Left = left;
            Right = right;
            Key = key;
            Value = value;
            More = more;
        }
    }

    /// <summary>
    /// For Nino's own collections and packages (Nino.Immutable): a binary tree written in order, from the description of
    /// its nodes. Elements that always take as many bytes (<see cref="INinoFixedItem"/>) are written into one reservation
    /// by a recursion that keeps nothing but its frames, the others by the one loop of every collection of nodes
    /// (<see cref="NinoNodes"/>) over a walk that keeps its ancestors on the stack. A child that is missing or a tree
    /// deeper than any balanced one changed during the write.
    /// </summary>
    /// <remarks>Callers must verify the layout, give the exact count and check mutable trees' versions.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static unsafe class NinoTreeWalk
    {
        // A red-black tree with at most int.MaxValue nodes is at most 62 levels deep, an AVL tree 45: a hash tree and
        // the list of one of its buckets fit one path.
        internal const int MaxDepth = 128;

        /// <summary>The further elements of nodes that hold one.</summary>
        public readonly struct NoMore : INinoTreeNodes
        {
            object INinoTreeNodes.EmptyNode => null;
            NinoTreeOffsets INinoTreeNodes.Offsets => default;
        }

        /// <summary>Writes the count and the elements of the tree under <paramref name="root"/> (its empty node for an
        /// empty tree); the further elements of a node, where it may hold some, lie in a tree of their own
        /// (<typeparamref name="TMore"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter, TNodes, TMore>(object root, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            NinoNodes.Row<object> path;
            Write<T, TFormatter, TNodes, TMore>(root, count, &path, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Write<T, TFormatter, TNodes, TMore>(object root, int count, NinoNodes.Row<object>* path,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && default(NinoFixedItem<T, TFormatter>).Size > 0)
                WriteAll<NinoFixedItem<T, TFormatter>, TNodes, TMore>(root, count, ref writer);
            else if (typeof(TMore) == typeof(NoMore))
                NinoNodes.Write<T, TFormatter, NinoNodeTree>(NinoNodeTree.Of<TNodes>(root, 0, path), count, ref writer);
            else
                NinoNodes.Write<T, TFormatter, NinoHashNodeTree>(NinoHashNodeTree.Of<TNodes, TMore>(root, 0, path), count,
                    ref writer);
        }

        /// <summary><see cref="Write{T,TFormatter,TNodes,TMore}"/> for pairs that lie whole in their nodes: written whole, or
        /// a key and a value at a time where that is faster (<see cref="SplitsPairs"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WritePairs<TKey, TValue, TKeyFormatter, TValueFormatter, TNodes, TMore>(object root, int count,
            ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            NinoNodes.Row<object> path;
            if (!SplitsPairs<TKey, TValue, TKeyFormatter, TValueFormatter>(out int key, out int value))
                Write<KeyValuePair<TKey, TValue>, KeyValuePairFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>,
                    TNodes, TMore>(root, count, &path, ref writer);
            else if (typeof(TMore) == typeof(NoMore))
                NinoNodes.Write<TKey, TValue, TKeyFormatter, TValueFormatter, NinoNodeTree>(
                    NinoNodeTree.Of<TNodes>(root, value, &path), count, key - value, ref writer);
            else
                NinoNodes.Write<TKey, TValue, TKeyFormatter, TValueFormatter, NinoHashNodeTree>(
                    NinoHashNodeTree.Of<TNodes, TMore>(root, value, &path), count, key - value, ref writer);
        }

        /// <summary><see cref="Write{T,TFormatter,TNodes,TMore}"/> for pairs whose key and value lie apart in their
        /// node.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteSplitPairs<TKey, TValue, TKeyFormatter, TValueFormatter, TNodes>(object root, int count,
            ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
            where TNodes : struct, INinoTreeNodes
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>() &&
                default(NinoFixedPair<TKey, TValue, TKeyFormatter, TValueFormatter>).Size > 0)
            {
                WriteAll<NinoFixedPair<TKey, TValue, TKeyFormatter, TValueFormatter>, TNodes, NoMore>(root, count, ref writer);
                return;
            }

            NinoNodes.Row<object> path;
            NinoNodes.Write<TKey, TValue, TKeyFormatter, TValueFormatter, NinoNodeTree>(
                NinoNodeTree.Of<TNodes>(root, 0, &path), count, KeyFromValue<TNodes>(), ref writer);
        }

        /// <summary>
        /// Whether pairs that lie whole in their nodes are written a key and a value at a time (the pairs'
        /// <c>WriteNodes</c>), and where a pair keeps them: those with references, whose own formatter is shared code, and
        /// those of two items a loop's cursor takes. The others go faster whole (100 <c>(int, int?)</c> values of a
        /// <c>SortedDictionary</c>: 895 cycles whole, 1,208 split). False too where this runtime's pair is not known.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SplitsPairs<TKey, TValue, TKeyFormatter, TValueFormatter>(out int key, out int value)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            key = value = 0;
            if (!CollectionFields.PairLayout<TKey, TValue>.Known ||
                !RuntimeHelpers.IsReferenceOrContainsReferences<KeyValuePair<TKey, TValue>>() &&
                (default(NinoFixedPair<TKey, TValue, TKeyFormatter, TValueFormatter>).Size > 0 ||
                 !NinoCursor.Writes<TKey, TKeyFormatter>() || !NinoCursor.Writes<TValue, TValueFormatter>()))
                return false;
            key = CollectionFields.PairLayout<TKey, TValue>.Key;
            value = CollectionFields.PairLayout<TKey, TValue>.Value;
            return true;
        }

        /// <summary>Whether the walk of the tree under <paramref name="root"/> gives <paramref name="items"/>,
        /// <paramref name="count"/> of them, its elements or its <paramref name="keys"/>: for the startup check of its
        /// layout.</summary>
        public static bool Gives<T, TNodes, TMore>(object root, IEnumerable<T> items, int count, bool byReference = false,
            bool keys = false)
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            NinoNodes.Row<object> path;
            int at = keys ? KeyFromValue<TNodes>() : 0;
            return typeof(TMore) == typeof(NoMore)
                ? NinoNodes.Gives(NinoNodeTree.Of<TNodes>(root, at, &path), items, count, byReference)
                : NinoNodes.Gives(NinoHashNodeTree.Of<TNodes, TMore>(root, at, &path), items, count, byReference);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int KeyFromValue<TNodes>() where TNodes : struct, INinoTreeNodes
        {
            ref readonly var at = ref NinoTreeFields<TNodes, NoMore>.Value.Nodes;
            return at.Key - at.Value;
        }

        // The offsets as the recursion reads them, a field each: the JIT takes those as constants while it still forms
        // the addresses, a struct's only later (100 int pairs of a SortedDictionary: 238 cycles, 222 so).
        private static class At<TNodes> where TNodes : struct, INinoTreeNodes
        {
            public static readonly int Left = default(TNodes).Offsets.Left, Right = default(TNodes).Offsets.Right,
                Key = default(TNodes).Offsets.Key, Value = default(TNodes).Offsets.Value,
                More = default(TNodes).Offsets.More;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteAll<TItem, TNodes, TMore>(object root, int count, ref Writer writer)
            where TItem : struct, INinoFixedItem
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            int size = default(TItem).Size, lead = default(TItem).Lead(count);
            ref byte first = ref NinoGather.Reserve(count, size, lead, ref writer);
            // The last byte written and the last one there is: neither leaves the buffer, even for an empty tree (in
            // front of a reservation lies the count).
            ref byte cursor = ref Unsafe.AddByteOffset(ref first, (nint)lead - 1); // an nint: Mono drops an int's sign
            ref byte limit = ref Unsafe.Add(ref cursor, count * size);
            if (!Unsafe.AreSame(ref WriteSubtree<TItem, TNodes, TMore>(root, ref cursor, ref limit, MaxDepth), ref limit))
                NinoThrow.ModifiedDuringWrite();
            default(TItem).Settle(ref first, lead, count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte WriteSubtree<TItem, TNodes, TMore>(object node, ref byte cursor, ref byte limit, int depth)
            where TItem : struct, INinoFixedItem
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            object end = default(TNodes).EmptyNode;
            // Left edges use the depth budget. Right edges consume at least one checked slot.
            if (depth == 0)
                NinoThrow.ModifiedDuringWrite();

            while (node != end)
            {
                if (end != null && node == null)
                    NinoThrow.ModifiedDuringWrite();

                object left = ObjectFields.At<object>(node, At<TNodes>.Left);
                if (left != end)
                {
                    if (end != null && left == null)
                        NinoThrow.ModifiedDuringWrite();

                    // Leaves need no frame. Three quarters of a full tree's nodes are two of them and their parent.
                    if (IsLeaf<TNodes>(left))
                    {
                        object right = ObjectFields.At<object>(node, At<TNodes>.Right);
                        if (right != end && (end == null || right != null) && IsLeaf<TNodes>(right) &&
                            HoldOne<TNodes, TMore>(left, node, right))
                            return ref WriteLeaves<TItem, TNodes>(left, node, right, ref cursor, ref limit);

                        if (HoldOne<TNodes, TMore>(left, node, null))
                        {
                            cursor = ref WriteLeaves<TItem, TNodes>(left, node, null, ref cursor, ref limit);
                            node = right;
                        }
                        else
                        {
                            cursor = ref WriteBuckets<TItem, TNodes, TMore>(node, ref cursor, ref limit);
                            node = ObjectFields.At<object>(node, At<TNodes>.Right);
                        }

                        continue;
                    }

                    cursor = ref WriteSubtree<TItem, TNodes, TMore>(left, ref cursor, ref limit, depth - 1);
                }

                cursor = ref WriteNode<TItem, TNodes, TMore>(node, ref cursor, ref limit);
                node = ObjectFields.At<object>(node, At<TNodes>.Right);
            }

            return ref cursor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte WriteNode<TItem, TNodes, TMore>(object node, ref byte cursor, ref byte limit)
            where TItem : struct, INinoFixedItem
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            if (Unsafe.AreSame(ref cursor, ref limit))
                NinoThrow.ModifiedDuringWrite();
            Put<TItem, TNodes>(node, ref cursor, 0);
            cursor = ref Unsafe.Add(ref cursor, default(TItem).Size);
            if (typeof(TMore) != typeof(NoMore))
            {
                object more = ObjectFields.At<object>(node, At<TNodes>.More);
                if (more != default(TMore).EmptyNode)
                    cursor = ref WriteMore<TItem, TMore>(more, ref cursor, ref limit);
            }

            return ref cursor;
        }

        // Out of line: few hashes collide, and the walk of the buckets stays small (100 int of an ImmutableHashSet: 731
        // cycles with this inlined, 351 so).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ref byte WriteMore<TItem, TMore>(object more, ref byte cursor, ref byte limit)
            where TItem : struct, INinoFixedItem
            where TMore : struct, INinoTreeNodes =>
            ref WriteSubtree<TItem, TMore, NoMore>(more, ref cursor, ref limit, MaxDepth);

        // Whether a node, neither null nor the empty one, has no children: only then are both the same object. One
        // comparison for the two, and none with the empty node, which would be one more value to keep. Were both
        // missing from a tree that has an empty node, the walk would give too few elements, which its end finds.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsLeaf<TNodes>(object node) where TNodes : struct, INinoTreeNodes =>
            ObjectFields.At<object>(node, At<TNodes>.Left) == ObjectFields.At<object>(node, At<TNodes>.Right);

        // Whether these nodes, the last null where there are two, hold one element each.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HoldOne<TNodes, TMore>(object left, object parent, object right)
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            if (typeof(TMore) == typeof(NoMore))
                return true;
            object none = default(TMore).EmptyNode;
            return ObjectFields.At<object>(left, At<TNodes>.More) == none &&
                   ObjectFields.At<object>(parent, At<TNodes>.More) == none &&
                   (right == null || ObjectFields.At<object>(right, At<TNodes>.More) == none);
        }

        // A node and the leaf on its left, one of which holds more than one element. Out of line as WriteMore is.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ref byte WriteBuckets<TItem, TNodes, TMore>(object node, ref byte cursor, ref byte limit)
            where TItem : struct, INinoFixedItem
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            cursor = ref WriteNode<TItem, TNodes, TMore>(ObjectFields.At<object>(node, At<TNodes>.Left), ref cursor,
                ref limit);
            return ref WriteNode<TItem, TNodes, TMore>(node, ref cursor, ref limit);
        }

        // A left leaf, its parent and the right leaf, null where there is none, an element each: one check for all.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte WriteLeaves<TItem, TNodes>(object left, object parent, object right, ref byte cursor,
            ref byte limit)
            where TItem : struct, INinoFixedItem
            where TNodes : struct, INinoTreeNodes
        {
            int size = default(TItem).Size, nodes = right == null ? 2 : 3;
            if ((long)Unsafe.ByteOffset(ref cursor, ref limit) < (long)size * nodes)
                NinoThrow.ModifiedDuringWrite();
            Put<TItem, TNodes>(left, ref cursor, 0);
            Put<TItem, TNodes>(parent, ref cursor, size);
            if (right != null)
                Put<TItem, TNodes>(right, ref cursor, size * 2);
            return ref Unsafe.Add(ref cursor, (nint)size * nodes);
        }

        // Behind the last byte written, an offset that is part of the store: an address formed first is an instruction.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Put<TItem, TNodes>(object node, ref byte cursor, int offset)
            where TItem : struct, INinoFixedItem
            where TNodes : struct, INinoTreeNodes =>
            default(TItem).Write(node, At<TNodes>.Key, At<TNodes>.Value, ref cursor, offset + 1);
    }
}
