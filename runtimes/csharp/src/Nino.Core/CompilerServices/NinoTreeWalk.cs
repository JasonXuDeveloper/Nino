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
                    if (depth == 1 || (end != null && left == null))
                        NinoThrow.ModifiedDuringWrite();

                    // A left leaf needs no frame. Both child loads are safe after the null check, and their
                    // comparisons can share a branch.
                    if ((ObjectFields.At<object>(left, At<TNodes>.Left) == end) &
                        (ObjectFields.At<object>(left, At<TNodes>.Right) == end))
                    {
                        cursor = ref WritePair<TItem, TNodes, TMore>(left, node, ref cursor, ref limit);
                        node = ObjectFields.At<object>(node, At<TNodes>.Right);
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
            Put<TItem, TNodes>(node, ref Unsafe.Add(ref cursor, 1));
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

        // A leaf and its parent, with one check for both where a node holds one element.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte WritePair<TItem, TNodes, TMore>(object leaf, object parent, ref byte cursor, ref byte limit)
            where TItem : struct, INinoFixedItem
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            if (typeof(TMore) != typeof(NoMore))
            {
                cursor = ref WriteNode<TItem, TNodes, TMore>(leaf, ref cursor, ref limit);
                return ref WriteNode<TItem, TNodes, TMore>(parent, ref cursor, ref limit);
            }

            int size = default(TItem).Size;
            if ((long)Unsafe.ByteOffset(ref cursor, ref limit) < (long)size * 2)
                NinoThrow.ModifiedDuringWrite();
            Put<TItem, TNodes>(leaf, ref Unsafe.Add(ref cursor, 1));
            Put<TItem, TNodes>(parent, ref Unsafe.Add(ref cursor, size + 1));
            return ref Unsafe.Add(ref cursor, (nint)size * 2);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Put<TItem, TNodes>(object node, ref byte destination)
            where TItem : struct, INinoFixedItem
            where TNodes : struct, INinoTreeNodes =>
            default(TItem).Write(node, At<TNodes>.Key, At<TNodes>.Value, ref destination);
    }
}
