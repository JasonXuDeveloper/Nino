using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// For Nino's own collections and packages (Nino.Immutable): a collection that is not one contiguous run (a tree,
    /// linked nodes, an enumerator), walked a chunk at a time by <see cref="NinoGathered"/>. Implemented by a struct,
    /// so every call is direct.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoGatherSource<T>
    {
        /// <summary>
        /// Copies the next elements into <paramref name="chunk"/>, as many as it holds, fewer only at the end; returns
        /// how many.
        /// </summary>
        int Fill(Span<T> chunk);

        /// <summary>
        /// After the last element the writer takes: throws <see cref="InvalidOperationException"/> where the
        /// collection holds more than it said or changed during the walk, and gives back what the walk took.
        /// </summary>
        void Finish();
    }

    /// <summary>
    /// For Nino's own packages (Nino.Immutable): the one write of a collection that is not one contiguous run, as
    /// Nino.Core's own (a <c>SortedSet</c>, a <c>LinkedList</c>) are written: its elements walked by a
    /// <see cref="INinoGatherSource{T}"/> into a chunk of Nino's per-thread buffer at a time, each chunk written by
    /// the run loops every collection writes through (raw values and blocks as one block, slots, strings, a
    /// polymorphic base's run loop), or, for values whose memory is their wire form, straight into the writer's buffer.
    /// The package says how to walk its collection; Nino.Core decides how each element is written.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoGathered
    {
#if NET10_0_OR_GREATER
        /// <summary>Writes a raw or fixed-width block item into an already reserved slot.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteFixedItem<T, TFormatter>(in T item, ref byte destination)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoGather.WriteFixedItem<T, TFormatter>(in item, ref destination);
#endif

        /// <summary>
        /// Writes the count and the elements of <paramref name="source"/>: <paramref name="count"/> of them, or, for
        /// -1, as many as it gives (the count patched after them).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter, TSource>(TSource source, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T> =>
            NinoGather.Write<T, TFormatter, TSource>(source, count, ref writer);

        /// <summary>
        /// Writes the count and the elements of <paramref name="source"/> in the reverse of the order it gives them
        /// (a stack walked from its top, written bottom to top so that pushing them in order rebuilds it).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteReversed<T, TFormatter, TSource>(TSource source, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TSource : struct, INinoGatherSource<T> =>
            NinoGather.WriteReversed<T, TFormatter, TSource>(source, ref writer);

        /// <summary>
        /// The elements of an enumerator, the collection's own struct one where it has one (direct calls; through
        /// <see cref="IEnumerable{T}"/> each step is two interface calls).
        /// </summary>
        public struct Enumerated<T, TEnumerator> : INinoGatherSource<T> where TEnumerator : IEnumerator<T>
        {
            private TEnumerator _items;

            /// <summary>The elements <paramref name="items"/> has yet to give.</summary>
            public Enumerated(TEnumerator items) => _items = items;

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Fill(Span<T> chunk)
            {
                // By reference: the chunk's length is not known to the JIT to bound what the enumerator gives. The
                // enumerator in a local for the loop, written back once: a field of the source, reached through it,
                // is read and written in memory each step.
                ref T at = ref MemoryMarshal.GetReference(chunk);
                var items = _items;
                int filled = 0;
                while (filled < chunk.Length && items.MoveNext())
                {
                    Unsafe.Add(ref at, filled) = items.Current;
                    filled++;
                }

                _items = items;
                return filled;
            }

            /// <inheritdoc/>
            public void Finish()
            {
                bool more = _items.MoveNext();
                _items.Dispose();
                if (more)
                    NinoThrow.ModifiedDuringWrite();
            }
        }
    }

    /// <summary>
    /// For Nino's own collections and packages (Nino.Immutable): what a tree walked by <see cref="NinoTreeWalk"/> holds
    /// in a node. Implemented by a struct, so the call is direct.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoTreeNodes<T>
    {
        /// <summary>
        /// Writes the element of <paramref name="node"/> to <paramref name="item"/>; false ends the fill after it, for a
        /// node that holds further elements (a hash bucket of keys that share a hash), which the caller adds before
        /// the next fill.
        /// </summary>
        bool Take(object node, ref T item);
    }

    /// <summary>The checked offsets and item accessor of a fixed-width tree's node layout.</summary>
    /// <typeparam name="T">The item stored at each node.</typeparam>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoFixedTreeNodes<T>
    {
        /// <summary>The collection's empty node, or null for a null-terminated layout.</summary>
        object EmptyNode { get; }
        /// <summary>The byte offset of the left child.</summary>
        nint LeftOffset { get; }
        /// <summary>The byte offset of the right child.</summary>
        nint RightOffset { get; }
        /// <summary>Copies the item at a nonempty node to the destination.</summary>
        /// <param name="node">A nonempty node of the verified layout.</param>
        /// <param name="item">The destination for the item.</param>
        void CopyItem(object node, ref T item);
    }

    /// <summary>
    /// For Nino's own collections and packages (Nino.Immutable): a binary tree walked in order (a <c>SortedSet</c>'s
    /// red-black tree, the immutable collections' AVL trees) into a chunk of a gather at a time
    /// (<see cref="NinoGathered"/>), or directly into a fixed-width reservation. A collection supplies where a node's
    /// children are (byte offsets, <see cref="OffsetOf"/>) and what its element is (<see cref="INinoTreeNodes{T}"/>);
    /// a subtree ends at null or at the tree's own empty node. Recursive, so the path to a node lives in the frames:
    /// only when a fill stops inside the tree is it saved, on a stack of nodes (a chunk of the gather's buffer of
    /// objects, taken then), and resumed from there; a tree written in one fill takes none. A path deeper than any
    /// balanced tree, or a null child where subtrees end at an empty node, is a tree changed during the walk.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public struct NinoTreeWalk
    {
        /// <summary>
        /// Deeper than any balanced tree of up to <see cref="int.MaxValue"/> nodes (a red-black tree's height is at
        /// most 62, an AVL tree's 45), and far less than a stack of nodes holds.
        /// </summary>
        private const int MaxDepth = 128;

        // The subtree walked next, then the nodes on the stack under _depth, each with its right subtree.
        private object _node;
        private int _depth, _deepest;
        private readonly object _end;
        private object[] _stack;
        private readonly int _left, _right;

        /// <summary>
        /// The walk of the tree under <paramref name="root"/>, whose subtrees end at <paramref name="end"/> (null, or
        /// its empty node), with each node's children at the offsets <paramref name="left"/> and
        /// <paramref name="right"/>. Give back the stack it may take with <see cref="Finish"/>.
        /// </summary>
        public NinoTreeWalk(object root, object end, int left, int right)
        {
            _node = root;
            _end = end;
            _left = left;
            _right = right;
            _stack = null;
            _depth = _deepest = 0;
        }

        /// <summary>The byte offset of <paramref name="field"/>, a field of <paramref name="node"/>.</summary>
        public static int OffsetOf<TField>(object node, ref TField field) => ObjectFields.OffsetOf(node, ref field);

        /// <summary>Writes the tree in order when its formatter uses a fixed-width raw or block layout.</summary>
        /// <typeparam name="T">The item stored at each node.</typeparam>
        /// <typeparam name="TFormatter">The formatter used for each item.</typeparam>
        /// <typeparam name="TNodes">The verified layout and item accessor for the nodes under <paramref name="root"/>.</typeparam>
        /// <param name="root">The root, or the layout's empty node for an empty tree.</param>
        /// <param name="count">The number of items in the tree.</param>
        /// <param name="writer">The writer that receives the count and items.</param>
        /// <returns>True if the tree was written. False leaves the writer untouched.</returns>
        /// <remarks>Callers must verify that the nodes match the supplied layout and check the version of mutable trees.</remarks>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteFixedNodes<T, TFormatter, TNodes>(object root, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoFixedTreeNodes<T>
        {
            var kind = NinoKind.Of<T, TFormatter>();
            if (kind != NinoElementKind.Raw && kind != NinoElementKind.Block)
                return false;

            int size = NinoKind.Stride<T, TFormatter>();
            ref byte destination = ref writer.ReserveCounted(count, size);
            // Both cursors stay inside the reservation, even for an empty tree. The starting byte is the end
            // of the count header and the limit is the last byte reserved.
            ref byte cursor = ref Unsafe.Subtract(ref destination, 1);
            ref byte end = ref Unsafe.Add(ref cursor, count * size);
            if (!Unsafe.AreSame(ref WriteFixedNodes<T, TFormatter, TNodes>(root, ref cursor, ref end, MaxDepth), ref end))
                NinoThrow.ModifiedDuringWrite();
            return true;
        }

        private static ref byte WriteFixedNodes<T, TFormatter, TNodes>(object node,
            ref byte cursor, ref byte limit, int depth)
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoFixedTreeNodes<T>
        {
            int size = NinoKind.Stride<T, TFormatter>();
            var layout = default(TNodes);
            object end = layout.EmptyNode;
            // Left edges use the depth budget. Right edges consume at least one checked slot.
            if (depth == 0)
                NinoThrow.ModifiedDuringWrite();

            while (node != end)
            {
                if (end != null && node == null)
                    NinoThrow.ModifiedDuringWrite();

                object left = ObjectFields.At<object>(node, layout.LeftOffset);
                if (left != end)
                {
                    if (depth == 1 || (end != null && left == null))
                        NinoThrow.ModifiedDuringWrite();

                    // Both child loads are safe after the null check, and their comparisons can share a branch.
                    if ((ObjectFields.At<object>(left, layout.LeftOffset) == end) &
                        (ObjectFields.At<object>(left, layout.RightOffset) == end))
                    {
                        if ((long)Unsafe.ByteOffset(ref cursor, ref limit) < (long)size * 2)
                            NinoThrow.ModifiedDuringWrite();
                        PutFixedNode<T, TFormatter, TNodes>(left, ref Unsafe.Add(ref cursor, 1));
                        PutFixedNode<T, TFormatter, TNodes>(node, ref Unsafe.Add(ref cursor, size + 1));
                        cursor = ref Unsafe.Add(ref cursor, (nint)size * 2);
                        node = ObjectFields.At<object>(node, layout.RightOffset);
                        continue;
                    }

                    cursor = ref WriteFixedNodes<T, TFormatter, TNodes>(left, ref cursor, ref limit, depth - 1);
                }

                if (Unsafe.AreSame(ref cursor, ref limit))
                    NinoThrow.ModifiedDuringWrite();
                PutFixedNode<T, TFormatter, TNodes>(node, ref Unsafe.Add(ref cursor, 1));
                cursor = ref Unsafe.Add(ref cursor, size);
                node = ObjectFields.At<object>(node, layout.RightOffset);
            }

            return ref cursor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void PutFixedNode<T, TFormatter, TNodes>(object node, ref byte destination)
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoFixedTreeNodes<T>
        {
            if (NinoGather.InPlace<T, TFormatter>())
                default(TNodes).CopyItem(node, ref Unsafe.As<byte, T>(ref destination));
            else
            {
                T item = default;
                default(TNodes).CopyItem(node, ref item);
                NinoBlocks.WriteItem<T, TFormatter>(in item, ref destination);
            }
        }


        /// <summary>Writes a fresh tree walk directly to the writer when each node supplies one fixed-width element.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool TryWriteFixed<T, TFormatter, TNodes>(TNodes nodes, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoTreeNodes<T>
        {
            var kind = NinoKind.Of<T, TFormatter>();
            if (kind != NinoElementKind.Raw && kind != NinoElementKind.Block)
                return false;

            int size = NinoKind.Stride<T, TFormatter>();
            ref byte destination = ref writer.ReserveCounted(count, size);
            int written = _end == null
                ? WriteFixed<T, TFormatter, TNodes, NullLeaf>(_node, MaxDepth, nodes, ref destination, count, 0)
                : WriteFixed<T, TFormatter, TNodes, SentinelLeaf>(_node, MaxDepth, nodes, ref destination, count, 0);
            if (written != count)
                NinoThrow.ModifiedDuringWrite();
            return true;
        }

        private readonly struct NullLeaf { }
        private readonly struct SentinelLeaf { }

        private readonly int WriteFixed<T, TFormatter, TNodes, TLeaf>(object node, int depth, TNodes nodes,
            ref byte destination, int count, int written)
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoTreeNodes<T>
            where TLeaf : struct
        {
            int size = NinoKind.Stride<T, TFormatter>();
            bool hasSentinel = typeof(TLeaf) == typeof(SentinelLeaf);
            object end = hasSentinel ? _end : null;
            nint leftOffset = _left, rightOffset = _right;
            // Only the left edges create frames. The output count also bounds the right-hand loop.
            if (depth == 0)
                NinoThrow.ModifiedDuringWrite();
            while (node != end)
            {
                if (hasSentinel && node == null)
                    NinoThrow.ModifiedDuringWrite();

                object left = ObjectFields.At<object>(node, leftOffset);
                if (left != end)
                {
                    if ((!hasSentinel || left != null) && depth > 1 && ObjectFields.At<object>(left, leftOffset) == end &&
                        ObjectFields.At<object>(left, rightOffset) == end)
                    {
                        // The leaf and its parent are consecutive on the wire. Check the two slots together.
                        if (count - written < 2)
                            NinoThrow.ModifiedDuringWrite();
                        PutNode<T, TFormatter, TNodes>(left, nodes, ref destination, size, written++);
                        goto WriteParent;
                    }

                    written = WriteFixed<T, TFormatter, TNodes, TLeaf>(left, depth - 1, nodes, ref destination, count, written);
                }

                if (written == count)
                    NinoThrow.ModifiedDuringWrite();

            WriteParent:
                PutNode<T, TFormatter, TNodes>(node, nodes, ref destination, size, written++);
                node = ObjectFields.At<object>(node, rightOffset);
            }

            return written;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void PutNode<T, TFormatter, TNodes>(object node, TNodes nodes,
            ref byte destination, int size, int written)
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoTreeNodes<T>
        {
            if (NinoGather.InPlace<T, TFormatter>())
            {
                ref T slot = ref Unsafe.Add(ref Unsafe.As<byte, T>(ref destination), written);
                if (!nodes.Take(node, ref slot))
                    NinoThrow.ModifiedDuringWrite();
            }
            else
            {
                T item = default;
                if (!nodes.Take(node, ref item))
                    NinoThrow.ModifiedDuringWrite();
                NinoBlocks.WriteItem<T, TFormatter>(in item, ref Unsafe.Add(ref destination, (nint)written * size));
            }
        }

        /// <summary>
        /// Fills <paramref name="chunk"/> with the elements of the next nodes in order (<paramref name="nodes"/>' take of
        /// each); returns how many: fewer than it holds only after the last node, or where a node ended the fill.
        /// </summary>
        public int Fill<T, TNodes>(Span<T> chunk, ref TNodes nodes) where TNodes : struct, INinoTreeNodes<T>
        {
            var path = new Path(_end, _stack, _left, _right, chunk.Length);
            ref T at = ref MemoryMarshal.GetReference(chunk);
            object next = _node;
            int depth = _depth;
            int filled = 0;
            while (true)
            {
                if (next != path.End)
                {
                    filled = Walk(next, depth, ref at, filled, ref path, ref nodes);
                    if (filled < 0)
                    {
                        filled = path.Filled;
                        next = path.Next;
                        depth = path.Top;
                        break;
                    }
                }

                next = path.End;
                if (depth == 0 || filled == path.Length)
                    break;
                object top = path.Stack[--depth];
                next = ObjectFields.At<object>(top, _right);
                if (!nodes.Take(top, ref Unsafe.Add(ref at, filled++)))
                    break;
            }

            _node = next;
            _depth = depth;
            _stack = path.Stack;
            if (depth > _deepest)
                _deepest = depth;
            return filled;
        }

        /// <summary>
        /// Gives the stack back; throws <see cref="InvalidOperationException"/> where the tree holds nodes the walk did
        /// not reach (more than the collection's count, or changed during the walk).
        /// </summary>
        public void Finish()
        {
            bool more = _node != _end || _depth != 0;
            if (_stack != null)
                NinoGather<object>.Return(new NinoGather<object>.Chunk(_stack, 0), _deepest);
            if (more)
                NinoThrow.ModifiedDuringWrite();
        }

        /// <summary>
        /// Walks the subtree under <paramref name="node"/> in order. Returns the filled count, or -1 when the walk
        /// suspends and saves the count, next node and ancestors in <paramref name="path"/>.
        /// </summary>
        private static int Walk<T, TNodes>(object node, int depth, ref T at, int filled, ref Path path, ref TNodes nodes)
            where TNodes : struct, INinoTreeNodes<T>
        {
            object end = path.End;
            int leftOffset = path.Left;
            int rightOffset = path.Right;
            int length = path.Length;
            do
            {
                if (node == null || (uint)depth >= MaxDepth)
                    NinoThrow.ModifiedDuringWrite();
                object left = ObjectFields.At<object>(node, leftOffset);
                bool leftSuspended = false;
                if (left != end)
                {
                    // A left leaf can be consumed here without opening a recursive frame.
                    if (left != null && depth < MaxDepth - 1 && filled < length &&
                        ObjectFields.At<object>(left, leftOffset) == end &&
                        ObjectFields.At<object>(left, rightOffset) == end)
                        leftSuspended = !nodes.Take(left, ref Unsafe.Add(ref at, filled++));
                    else
                    {
                        filled = Walk(left, depth + 1, ref at, filled, ref path, ref nodes);
                        if (filled < 0)
                        {
                            path.Stack[depth] = node;
                            return -1;
                        }
                    }
                }

                if (leftSuspended || filled == length)
                {
                    path.Save(depth, node);
                    path.Filled = filled;
                    path.Top = depth + 1;
                    path.Next = end;
                    return -1;
                }

                object right = ObjectFields.At<object>(node, rightOffset);
                if (!nodes.Take(node, ref Unsafe.Add(ref at, filled++)))
                {
                    path.Take();
                    path.Filled = filled;
                    path.Top = depth;
                    path.Next = right;
                    return -1;
                }

                node = right;
            } while (node != end);

            return filled;
        }

        /// <summary>
        /// A reference as the element of a fill (<see cref="NinoTreeItems{T}"/> of a class <c>T</c>): a struct, so that
        /// the walk over it is not code shared over every class.
        /// </summary>
        internal struct Reference
        {
            public object Value;
        }

        /// <summary>The reference at one offset of each node.</summary>
        internal readonly struct ReferenceAt : INinoTreeNodes<Reference>
        {
            private readonly int _offset;

            public ReferenceAt(int offset) => _offset = offset;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Take(object node, ref Reference item)
            {
                item.Value = ObjectFields.At<object>(node, _offset);
                return true;
            }
        }

        /// <summary>A fill's shape, and where it stopped.</summary>
        private struct Path
        {
            public readonly object End;
            public object[] Stack;
            public readonly int Left, Right, Length;
            public int Filled, Top;
            public object Next;

            public Path(object end, object[] stack, int left, int right, int length)
            {
                End = end;
                Stack = stack;
                Left = left;
                Right = right;
                Length = length;
                Filled = Top = 0;
                Next = null;
            }

            /// <summary>The stack the path is saved on, taken by the fill that first stops inside the tree.</summary>
            public void Take()
            {
                if (Stack == null)
                    Stack = NinoGather<object>.Take().Array;
            }

            /// <summary>Where the innermost frame stopped: its node, before its element, saved first.</summary>
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Save(int depth, object node)
            {
                Take();
                Stack[depth] = node;
            }
        }
    }

    /// <summary>
    /// For Nino's own collections and packages (Nino.Immutable): the elements of a tree whose nodes hold their element
    /// whole (a <c>SortedSet</c>'s, an <c>ImmutableList</c>'s, an <c>ImmutableSortedSet</c>'s), the
    /// <typeparamref name="T"/> at one offset of each node, in order (<see cref="NinoTreeWalk"/>).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public struct NinoTreeItems<T> : INinoGatherSource<T>
    {
        private NinoTreeWalk _nodes;
        private readonly int _item;

        /// <summary>
        /// The elements of the tree under <paramref name="root"/> (as <see cref="NinoTreeWalk"/> takes it), each at the
        /// offset <paramref name="item"/> of its node.
        /// </summary>
        public NinoTreeItems(object root, object end, int left, int right, int item)
        {
            _nodes = new NinoTreeWalk(root, end, left, right);
            _item = item;
        }

        /// <summary>Writes a tree directly when the formatter's elements have a fixed width.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TFormatter>(int count, ref Writer writer) where TFormatter : struct, INinoFormatter<T>
        {
            if (!_nodes.TryWriteFixed<T, TFormatter, At>(new At(_item), count, ref writer))
                NinoGather.Write<T, TFormatter, NinoTreeItems<T>>(this, count, ref writer);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Marked to inline: with the class branch the JIT judged it an unprofitable inline into the gather's write
        /// (a call per fill, the caller's registers spent around it), where without it the walk was inlined.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Fill(Span<T> chunk)
        {
            if (!typeof(T).IsValueType)
                return FillReferences(chunk);
            var items = new At(_item);
            return _nodes.Fill(chunk, ref items);
        }

        /// <summary>
        /// Class elements (a polymorphic base's) as references in a struct of one field: code shared over a class T
        /// calls the take of each element through a lookup, an indirect call (the walk is generic over the take, a
        /// struct generic over T), where over a struct the walk is its own instantiation, the take inlined into it. A
        /// method of its own: inline in <see cref="Fill"/>, its IL (though folded away) kept a value element's walk
        /// from inlining there (asm.py: a call per chunk in NinoTreeItems&lt;int&gt;.Fill).
        /// </summary>
        private int FillReferences(Span<T> chunk)
        {
            var references = new NinoTreeWalk.ReferenceAt(_item);
            return _nodes.Fill(MemoryMarshal.CreateSpan(
                ref Unsafe.As<T, NinoTreeWalk.Reference>(ref MemoryMarshal.GetReference(chunk)), chunk.Length),
                ref references);
        }

        /// <inheritdoc/>
        public void Finish() => _nodes.Finish();

        private readonly struct At : INinoTreeNodes<T>
        {
            private readonly nint _offset;

            public At(int offset) => _offset = offset;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Take(object node, ref T item)
            {
                item = ObjectFields.At<T>(node, _offset);
                return true;
            }
        }
    }
}
