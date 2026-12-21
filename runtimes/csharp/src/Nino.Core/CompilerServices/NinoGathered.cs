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

#if NET8_0_OR_GREATER
    /// <summary>A checked node walk exposing each value slot for the duration of a single write.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoNodeWalk : IDisposable
    {
        /// <summary>Returns a reference into the next node, or a null reference at the end.</summary>
        ref byte TakeValue();

        /// <summary>Returns the key paired with the current value, either in its node or in separate storage.</summary>
        ref byte Key(ref byte value, nint offset);
    }
#endif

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

#if NET8_0_OR_GREATER
        /// <summary>Whether the formatter can dispatch directly from a node's value slot.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WritesNodes<TFormatter>() where TFormatter : struct, INinoFormatter =>
            NinoKind<TFormatter>.NodeWrite;

        /// <summary>Whether either item of a pair has generated node dispatch.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WritesNodes<TFirst, TSecond>()
            where TFirst : struct, INinoFormatter where TSecond : struct, INinoFormatter =>
            WritesNodes<TFirst>() || WritesNodes<TSecond>();

        /// <summary>The descriptor of a supported dictionary key, excluding its displacement from the value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int NodeKey<TKey, TFormatter>() where TFormatter : struct, INinoFormatter<TKey> =>
            NinoRuns.KeyOf<TKey, TFormatter>();

        /// <summary>Encodes a supported key stored beside a value in a checked pair layout.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool NodePair<TKey, TValue, TKeyFormatter>(out int key, out int valueOffset)
            where TKeyFormatter : struct, INinoFormatter<TKey>
        {
            key = NodeKey<TKey, TKeyFormatter>();
            valueOffset = CollectionFields.PairLayout<TKey, TValue>.Value;
            int keyOffset = CollectionFields.PairLayout<TKey, TValue>.Key;
            if (key == NinoRun.NoKey || keyOffset < 0 || valueOffset < 0)
                return false;

            key += (keyOffset - valueOffset) << 8;
            return true;
        }

        /// <summary>Writes a checked walk without gathering its items.</summary>
        public static void WriteNodes<TFormatter, TWalk>(TWalk walk, int count, int key, ref Writer writer)
            where TFormatter : struct, INinoFormatter
            where TWalk : struct, INinoNodeWalk
        {
            try
            {
                int patch = -1;
                if (count < 0)
                    patch = writer.ReserveInt32();
                else
                    writer.WriteLength(count);

                int written = default(TFormatter).WriteNodes(walk, count, key, ref writer);
                if (patch >= 0)
                    writer.PatchInt32(patch, written);
            }
            finally
            {
                walk.Dispose();
            }
        }
#endif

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

            /// <summary>Writes the collection through its public enumerator.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write<TFormatter>(TEnumerator items, int count, ref Writer writer, bool direct = false)
                where TFormatter : struct, INinoFormatter<T>
            {
#if NET8_0_OR_GREATER
                if (direct || WritesNodes<TFormatter>())
                {
                    NinoRuns.WriteEnumerated<T, TFormatter, TEnumerator>(items, count, ref writer);
                    return;
                }
#endif
                NinoGather.Write<T, TFormatter, Enumerated<T, TEnumerator>>(new(items), count, ref writer);
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Fill(Span<T> chunk)
            {
                // By reference: the chunk's length is not known to the JIT to bound what the enumerator gives. The
                // enumerator in a local for the loop, written back once: a field of the source, reached through it,
                // is read and written in memory each step.
                ref T first = ref MemoryMarshal.GetReference(chunk);
                nuint length = (uint)chunk.Length;
                var items = _items;
                // The nonnegative native index lets the store use a scaled address without widening each time.
                nuint filled = 0;
                while (filled < length && items.MoveNext())
                {
                    Unsafe.Add(ref first, (nint)filled) = items.Current;
                    filled++;
                }

                _items = items;
                return (int)filled;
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

    /// <summary>Emits a node of a verified tree into a bounded, fixed-width reservation.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoFixedTreeWriter
    {
        object EmptyNode { get; }
        nint LeftOffset { get; }
        nint RightOffset { get; }

        /// <summary>Emits a node after the last written byte and returns the new position.</summary>
        ref byte Write(object node, ref byte cursor, ref byte limit);

        /// <summary>Emits a left leaf and its parent in order.</summary>
        ref byte WritePair(object leaf, object parent, ref byte cursor, ref byte limit);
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
        internal const int MaxDepth = 128;

        // The subtree walked next, then the nodes on the stack under _depth, each with its right subtree.
        private object _node;
        private int _depth, _deepest;
        private readonly object _end;
        private object[] _stack;
        private readonly int _left, _right;
#if NET8_0_OR_GREATER
        private readonly int _stackStart;
#endif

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
#if NET8_0_OR_GREATER
            _stackStart = 0;
#endif
        }

#if NET8_0_OR_GREATER
        internal NinoTreeWalk(object root, object end, int left, int right, object[] ancestors, int stackStart)
            : this(root, end, left, right)
        {
            _stack = ancestors;
            _stackStart = stackStart;
        }
#endif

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
            if (!Unsafe.AreSame(ref WriteFixedSubtree<T, TFormatter, TNodes>(root, ref cursor, ref end), ref end))
                NinoThrow.ModifiedDuringWrite();
            return true;
        }

        /// <summary>Walks a verified subtree with an already reserved output and its last writable byte.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte WriteFixedTree<TWriter>(object root, ref byte cursor, ref byte limit)
            where TWriter : struct, INinoFixedTreeWriter =>
            ref WriteFixedNodes<TWriter>(root, ref cursor, ref limit, MaxDepth);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte WriteFixedNodes<TWriter>(object node, ref byte cursor, ref byte limit, int depth)
            where TWriter : struct, INinoFixedTreeWriter
        {
            var writer = default(TWriter);
            object end = writer.EmptyNode;
            // Left edges use the depth budget. Right edges consume at least one checked slot.
            if (depth == 0)
                NinoThrow.ModifiedDuringWrite();

            while (node != end)
            {
                if (end != null && node == null)
                    NinoThrow.ModifiedDuringWrite();

                object left = ObjectFields.At<object>(node, writer.LeftOffset);
                if (left != end)
                {
                    if (depth == 1 || (end != null && left == null))
                        NinoThrow.ModifiedDuringWrite();

                    // Both child loads are safe after the null check, and their comparisons can share a branch.
                    if ((ObjectFields.At<object>(left, writer.LeftOffset) == end) &
                        (ObjectFields.At<object>(left, writer.RightOffset) == end))
                    {
                        cursor = ref writer.WritePair(left, node, ref cursor, ref limit);
                        node = ObjectFields.At<object>(node, writer.RightOffset);
                        continue;
                    }

                    cursor = ref WriteFixedNodes<TWriter>(left, ref cursor, ref limit, depth - 1);
                }

                cursor = ref writer.Write(node, ref cursor, ref limit);
                node = ObjectFields.At<object>(node, writer.RightOffset);
            }

            return ref cursor;
        }

        /// <summary>Writes a verified fixed-width subtree into an existing reservation.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte WriteFixedSubtree<T, TFormatter, TNodes>(object root, ref byte cursor, ref byte end)
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoFixedTreeNodes<T>
        {
            if (NinoGather.FixedSize<T, TFormatter>() <= 0)
                NinoThrow.ModifiedDuringWrite();
            return ref WriteFixedTree<FixedItems<T, TFormatter, TNodes>>(root, ref cursor, ref end);
        }

        private readonly struct FixedItems<T, TFormatter, TNodes> : INinoFixedTreeWriter
            where TFormatter : struct, INinoFormatter<T>
            where TNodes : struct, INinoFixedTreeNodes<T>
        {
            public object EmptyNode => default(TNodes).EmptyNode;
            public nint LeftOffset => default(TNodes).LeftOffset;
            public nint RightOffset => default(TNodes).RightOffset;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Write(object node, ref byte cursor, ref byte limit)
            {
                if (Unsafe.AreSame(ref cursor, ref limit))
                    NinoThrow.ModifiedDuringWrite();
                Put(node, ref Unsafe.Add(ref cursor, 1));
                return ref Unsafe.Add(ref cursor, NinoKind.Stride<T, TFormatter>());
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte WritePair(object leaf, object parent, ref byte cursor, ref byte limit)
            {
                int size = NinoKind.Stride<T, TFormatter>();
                if ((long)Unsafe.ByteOffset(ref cursor, ref limit) < (long)size * 2)
                    NinoThrow.ModifiedDuringWrite();
                Put(leaf, ref Unsafe.Add(ref cursor, 1));
                Put(parent, ref Unsafe.Add(ref cursor, size + 1));
                return ref Unsafe.Add(ref cursor, (nint)size * 2);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void Put(object node, ref byte destination)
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

#if NET8_0_OR_GREATER
        /// <summary>Advances the in-order walk by one node without taking its item.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal object NextNode()
        {
            object node = _node;
            object end = _end;
            while (node != end)
            {
                if (node == null)
                    NinoThrow.ModifiedDuringWrite();
                object left = ObjectFields.At<object>(node, _left);
                if (left == end)
                {
                    _node = ObjectFields.At<object>(node, _right);
                    return node;
                }
                if ((uint)_depth >= MaxDepth)
                    NinoThrow.ModifiedDuringWrite();
                StoreAncestor(node);
                node = left;
            }

            int depth = _depth;
            if (depth == 0)
                return null;
            node = _stack[_stackStart + --depth];
            _depth = depth;
            _node = ObjectFields.At<object>(node, _right);
            return node;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void StoreAncestor(object node)
        {
            int depth = _depth++;
            _stack[_stackStart + depth] = node;
        }

#endif

        /// <summary>Gives the stack back and verifies that the tree held exactly the nodes consumed.</summary>
        public void Finish()
        {
            bool more = _node != _end || _depth != 0;
            var stack = _stack;
            if (stack != null)
            {
                _stack = null;
                NinoGather<object>.Return(new NinoGather<object>.Chunk(stack, 0), _deepest);
                _deepest = 0;
            }
            if (more)
                NinoThrow.ModifiedDuringWrite();
        }

#if NET8_0_OR_GREATER
        internal void AttachAncestors(object[] ancestors) => _stack = ancestors;
#endif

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

#if NET8_0_OR_GREATER
    /// <summary>The value slots of a validated binary tree.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public struct NinoNodeTree : INinoNodeWalk
    {
        private NinoTreeWalk _walk;
        private readonly nint _value;
        private readonly object[] _ancestors;

        public NinoNodeTree(object root, object end, int left, int right, nint value)
            : this(new NinoTreeWalk(root, end, left, right), value)
        {
        }

        internal NinoNodeTree(NinoTreeWalk walk, nint value)
        {
            _ancestors = NinoGather<object>.Take().Array;
            _walk = walk;
            _walk.AttachAncestors(_ancestors);
            _value = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte TakeValue()
        {
            var node = _walk.NextNode();
            return ref (node == null ? ref Unsafe.NullRef<byte>() : ref ObjectFields.At<byte>(node, _value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Key(ref byte value, nint offset) => ref Unsafe.AddByteOffset(ref value, offset);

        public void Dispose() => NinoGather<object>.Return(new NinoGather<object>.Chunk(_ancestors, 0), NinoTreeWalk.MaxDepth);
    }
#endif

#if NET8_0_OR_GREATER
    /// <summary>A validated hash tree, including the nodes in collision buckets.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public struct NinoHashNodeTree : INinoNodeWalk
    {
        private NinoTreeWalk _buckets, _more;
        private bool _inBucket;
        private readonly object _end;
        private readonly object[] _ancestors;
        private readonly int _value, _rest, _moreValue, _left, _right;

        public NinoHashNodeTree(object root, object empty, int bucketLeft, int bucketRight,
            object end, int value, int rest, int moreValue, int left, int right)
        {
            _ancestors = NinoGather<object>.Take().Array;
            _buckets = new NinoTreeWalk(root, empty, bucketLeft, bucketRight, _ancestors, 0);
            _more = default;
            _inBucket = false;
            _end = end;
            _value = value;
            _rest = rest;
            _moreValue = moreValue;
            _left = left;
            _right = right;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte TakeValue()
        {
            if (_inBucket)
            {
                var item = _more.NextNode();
                if (item != null)
                    return ref ObjectFields.At<byte>(item, _moreValue);
                _inBucket = false;
            }

            var bucket = _buckets.NextNode();
            if (bucket == null)
                return ref Unsafe.NullRef<byte>();
            object more = ObjectFields.At<object>(bucket, _rest);
            if (more != _end)
            {
                _more = new NinoTreeWalk(more, _end, _left, _right, _ancestors, NinoTreeWalk.MaxDepth);
                _inBucket = true;
            }
            return ref ObjectFields.At<byte>(bucket, _value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte Key(ref byte value, nint offset) => ref Unsafe.AddByteOffset(ref value, offset);

        public void Dispose() =>
            NinoGather<object>.Return(new NinoGather<object>.Chunk(_ancestors, 0), 2 * NinoTreeWalk.MaxDepth);
    }
#endif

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

        /// <summary>Writes the tree's gathered elements after the fixed-width writer has declined.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TFormatter>(int count, ref Writer writer) where TFormatter : struct, INinoFormatter<T>
        {
#if NET8_0_OR_GREATER
            if (NinoGathered.WritesNodes<TFormatter>())
            {
                NinoGathered.WriteNodes<TFormatter, NinoNodeTree>(new(_nodes, _item), count, NinoRun.NoKey, ref writer);
                return;
            }
#endif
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
