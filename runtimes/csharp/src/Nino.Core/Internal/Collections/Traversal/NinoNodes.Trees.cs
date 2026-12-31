using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

#pragma warning disable CS8500 // The address of a struct that holds references: of a local on the stack only.

namespace Nino.Core.Internal
{
    /// <summary>The nodes a walk went left from and has yet to give, the deepest last: on the stack, those of a tree
    /// deeper than that in an array.</summary>
    internal unsafe struct NinoAncestors
    {
        private readonly NinoNodes.Row<object>.Slot* _near;
        private object[] _far;

        public NinoAncestors(NinoNodes.Row<object>* path)
        {
            _near = (NinoNodes.Row<object>.Slot*)path;
            _far = null;
            Depth = 0;
        }

        public int Depth { get; private set; }

        /// <summary>
        /// The next node of a tree in order, false after the last: <paramref name="next"/> is the subtree walked next
        /// (<paramref name="end"/> for none), <paramref name="floor"/> the depth the tree began at.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryTake(ref object next, object end, nint left, nint right, int floor, out object node)
        {
            node = next;
            while (node != end)
            {
                if (node == null)
                    NinoThrow.ModifiedDuringWrite();
                object below = ObjectFields.At<object>(node, left);
                if (below == end)
                {
                    next = ObjectFields.At<object>(node, right);
                    return true;
                }

                int depth = Depth;
                if ((uint)depth < NinoNodes.Row<object>.Length)
                    _near[depth].Value = node;
                else
                    _far = Keep(_far, depth, node);
                Depth = depth + 1;
                node = below;
            }

            int top = Depth;
            if (top == floor)
                return false;
            Depth = --top;
            node = (uint)top < NinoNodes.Row<object>.Length ? _near[top].Value : _far[top - NinoNodes.Row<object>.Length];
            next = ObjectFields.At<object>(node, right);
            return true;
        }

        // Values only: the walk's address, taken for a call, would keep it in memory over the whole loop.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object[] Keep(object[] far, int depth, object node)
        {
            if (depth >= NinoTreeWalk.MaxDepth)
                NinoThrow.ModifiedDuringWrite();
            far ??= new object[NinoTreeWalk.MaxDepth - NinoNodes.Row<object>.Length];
            far[depth - NinoNodes.Row<object>.Length] = node;
            return far;
        }
    }

    /// <summary>
    /// What the description of a tree and that of its nodes' further elements say, read with one lookup: in code shared
    /// over reference types each member of a generic description is a call through the generic dictionary.
    /// </summary>
    internal sealed class NinoTreeFields<TNodes, TMore>
        where TNodes : struct, INinoTreeNodes
        where TMore : struct, INinoTreeNodes
    {
        public static readonly NinoTreeFields<TNodes, TMore> Value = new();

        public readonly object End = default(TNodes).EmptyNode, NoMore = default(TMore).EmptyNode;
        public readonly NinoTreeOffsets Nodes = default(TNodes).Offsets, More = default(TMore).Offsets;
    }

    /// <summary>The values of a binary tree in order.</summary>
    internal unsafe struct NinoNodeTree : INinoNodeWalk
    {
        private NinoAncestors _ancestors;
        private object _next;
        private readonly object _end;
        private readonly nint _left, _right, _value;

        private NinoNodeTree(object root, object end, nint left, nint right, nint value, NinoNodes.Row<object>* path)
        {
            _ancestors = new NinoAncestors(path);
            _next = root;
            _end = end;
            _left = left;
            _right = right;
            _value = value;
        }

        /// <summary>The tree under <paramref name="root"/>: what lies <paramref name="at"/> bytes into each value.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NinoNodeTree Of<TNodes>(object root, int at, NinoNodes.Row<object>* path)
            where TNodes : struct, INinoTreeNodes
        {
            var tree = NinoTreeFields<TNodes, NinoTreeWalk.NoMore>.Value;
            return new(root, tree.End, tree.Nodes.Left, tree.Nodes.Right, tree.Nodes.Value + at, path);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryTake(out object node) => _ancestors.TryTake(ref _next, _end, _left, _right, 0, out node);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ref byte Value(object node) => ref ObjectFields.At<byte>(node, _value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ref byte Key(object node, nint offset) => ref ObjectFields.At<byte>(node, _value + offset);
    }

    /// <summary>The values of a hash tree: each bucket's first element, then the tree of its further ones (keys that share
    /// a hash, rare).</summary>
    internal unsafe struct NinoHashNodeTree : INinoNodeWalk
    {
        private NinoAncestors _ancestors;
        private object _next, _more;
        private int _floor; // The depth a bucket's further elements began at, -1 outside of them.
        private int _at; // Where the node taken last keeps its value.
        private readonly object _end, _noMore;
        private readonly int _left, _right, _value, _rest, _moreLeft, _moreRight, _moreValue;

        private NinoHashNodeTree(object root, object end, int left, int right, int value, int rest,
            object noMore, int moreLeft, int moreRight, int moreValue, NinoNodes.Row<object>* path)
        {
            _ancestors = new NinoAncestors(path);
            _next = root;
            _more = null;
            _floor = -1;
            _at = value;
            _end = end;
            _left = left;
            _right = right;
            _value = value;
            _rest = rest;
            _noMore = noMore;
            _moreLeft = moreLeft;
            _moreRight = moreRight;
            _moreValue = moreValue;
        }

        /// <summary>As <see cref="NinoNodeTree.Of"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NinoHashNodeTree Of<TNodes, TMore>(object root, int at, NinoNodes.Row<object>* path)
            where TNodes : struct, INinoTreeNodes
            where TMore : struct, INinoTreeNodes
        {
            var tree = NinoTreeFields<TNodes, TMore>.Value;
            return new(root, tree.End, tree.Nodes.Left, tree.Nodes.Right, tree.Nodes.Value + at, tree.Nodes.More,
                tree.NoMore, tree.More.Left, tree.More.Right, tree.More.Value + at, path);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryTake(out object node)
        {
            if (_floor >= 0)
            {
                if (_ancestors.TryTake(ref _more, _noMore, _moreLeft, _moreRight, _floor, out node))
                {
                    _at = _moreValue;
                    return true;
                }

                _floor = -1;
                _at = _value;
            }

            if (!_ancestors.TryTake(ref _next, _end, _left, _right, 0, out node))
                return false;
            object more = ObjectFields.At<object>(node, _rest);
            if (more != _noMore)
            {
                _more = more;
                _floor = _ancestors.Depth;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ref byte Value(object node) => ref ObjectFields.At<byte>(node, _at);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ref byte Key(object node, nint offset) => ref ObjectFields.At<byte>(node, _at + (int)offset);
    }
}
