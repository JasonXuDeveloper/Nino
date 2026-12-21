using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Nino.Core;

using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Immutable
{
    /// <summary>
    /// The AVL trees of <c>ImmutableSortedDictionary&lt;TKey, TValue&gt;</c>, <c>ImmutableSortedSet&lt;T&gt;</c> and
    /// <c>ImmutableList&lt;T&gt;</c>: walked in order for a write by Nino.Core's one walk of every tree
    /// (<see cref="NinoTreeWalk"/>, directly for fixed elements and through the gather otherwise), where their enumerators rent a stack of nodes
    /// and check it per element; and the sorted ones built directly as their tree from items in order, as <see cref="HashTrees"/> builds the hash collections: Nino writes them in order,
    /// so the tree is built in one pass, without a sort (<c>ImmutableSortedSet.CreateRange</c>) or a tree in between
    /// (a <c>SortedDictionary</c>). Built only with the default comparers, when every item is greater than the one
    /// before (otherwise the data is out of order, or holds an item twice) and none is null; the builder handles
    /// everything else, and every collection when <see cref="Usable"/> is not set.
    /// </summary>
    internal static class SortedTrees
    {
        /// <summary>
        /// Whether the layouts below are the ones of this runtime's System.Collections.Immutable: checked against
        /// collections with known contents, built both ways, through the public API.
        /// </summary>
        public static readonly bool Usable = ObjectTypes.Usable && ObjectTypes.Passes(Check);

        private static bool Check()
        {
            // Int fields first (a reference may sit where another layout has an int, never read as one).
            var map = SortedDictionaryTree<int, int>.ViewOf(ImmutableSortedDictionary<int, int>.Empty.Add(7, 70));
            if (map._count != 1 || map._root._key != 7 || map._root._value != 70 || map._root._height != 1 ||
                !map._root._frozen || map._root._left._height != 0)
                return false;
            var set = SortedSetTree<int>.ViewOf(ImmutableSortedSet<int>.Empty.Add(7).Add(9));
            if (set._root._count != 2 || set._root._height != 2 || set._root._key != 7 ||
                set._root._right._key != 9 || set._root._right._count != 1)
                return false;
            var list = ListTree<int>.ViewOf(ImmutableList.Create(7));
            if (list._root._key != 7 || list._root._count != 1 || list._root._height != 1 || !list._root._frozen ||
                list._root._left._height != 0 || ListTree<int>.ViewOf(ImmutableList<int>.Empty)._root._left != null)
                return false;
            return CheckDictionary() && CheckSet() && CheckList();
        }

        private static bool CheckList()
        {
            // Built, then grown at both ends and in the middle: walked through the mirror in the enumerator's order.
            var list = ImmutableList.CreateRange(Enumerable.Range(0, 3).Select(i => "s" + i.ToString(CultureInfo.InvariantCulture))).Insert(0, "z").Add("y").Insert(2, "x");
            for (int i = 0; i < 40; i++)
                list = list.Add("n" + i.ToString(CultureInfo.InvariantCulture));
            var built = ListTree<string>.Create(new NinoTreeInput<string>(list.ToArray()));
            if (!built.SequenceEqual(list) || !built.Add("last").RemoveAt(0).SequenceEqual(list.Skip(1).Append("last")))
                return false;

            return ObjectTypes.MatchesWalk(ListTree<string>.Items(list), list, list.Count, byReference: true) &&
                   ListTree<string>.ViewOf(list)._root._count == list.Count;
        }

        private static bool CheckDictionary()
        {
            var pairs = ObjectTypes.ProbeEntries("k", 10, 40, invariant: true);
            var built = SortedDictionaryTree<string, int>.Create(pairs);
            if (built == null || built.Count != 40 || built.ContainsKey("k50"))
                return false;
            int at = 0;
            foreach (var pair in built)
                if (pair.Value != at++ || built[pair.Key] != pair.Value)
                    return false;
            var changed = built.Add("k50", 50).Remove("k13").SetItem("k15", 50);
            return changed.Count == 40 && changed["k50"] == 50 && !changed.ContainsKey("k13") && changed["k15"] == 50 &&
                   built.Count == 40 && built["k15"] == 5 && built.ContainsKey("k13");
        }

        private static bool CheckSet()
        {
            var items = ObjectTypes.ProbeNames("s", 10, 40, invariant: true);
            var built = SortedSetTree<string>.Create(items);
            if (built == null || built.Count != 40 || built.Contains("s50") || built.Min != "s10" || built.Max != "s49")
                return false;
            for (int i = 0; i < 40; i++)
                if (built[i] != items[i] || built.IndexOf(items[i]) != i)
                    return false;
            var changed = built.Add("s50").Remove("s13");
            return changed.Count == 40 && changed.Contains("s50") && !changed.Contains("s13") && changed[3] == "s14" &&
                   built.Count == 40 && built.Contains("s13") && built.SetEquals(items);
        }
    }

    /// <summary><c>ImmutableSortedDictionary&lt;TKey, TValue&gt;</c> as a tree (<see cref="SortedTrees"/>).</summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal static class SortedDictionaryTree<TKey, TValue>
    {
#pragma warning disable CS0649, CS0169 // laid out only
        internal sealed class View
        {
            public Node _root;
            public int _count;
            public object _keyComparer;
            public object _valueComparer;
        }

        internal sealed class Node
        {
            public TKey _key;
            public TValue _value;
            public bool _frozen;
            public byte _height;
            public Node _left;
            public Node _right;
        }
#pragma warning restore CS0649, CS0169

        public static View ViewOf(ImmutableSortedDictionary<TKey, TValue> dictionary) => Unsafe.As<View>(dictionary);

        /// <summary>The dictionary of <paramref name="pairs"/>, or null to build it the usual way.</summary>
        public static ImmutableSortedDictionary<TKey, TValue> Create(ReadOnlySpan<KeyValuePair<TKey, TValue>> pairs)
        {
            var comparer = Comparer<TKey>.Default;
            ref var first = ref MemoryMarshal.GetReference(pairs);
            for (int i = 0; i < pairs.Length; i++)
            {
                var key = Unsafe.Add(ref first, i).Key;
                if (key == null || i != 0 && comparer.Compare(Unsafe.Add(ref first, i - 1).Key, key) >= 0)
                    return null;
            }

            var empty = ViewOf(ImmutableSortedDictionary<TKey, TValue>.Empty);
            var view = new View();
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(ImmutableSortedDictionary<TKey, TValue>.Empty));
            // Every middle below is in the array: read without a bounds check.
            view._root = Make(ref first, 0, pairs.Length - 1, empty._root,
                ObjectTypes.TypeOf(empty._root));
            view._count = pairs.Length;
            view._keyComparer = empty._keyComparer;
            view._valueComparer = empty._valueComparer;
            return Unsafe.As<ImmutableSortedDictionary<TKey, TValue>>(view);
        }

        private static readonly Node Sample = new();
        private static readonly int LeftAt = NinoTreeWalk.OffsetOf(Sample, ref Sample._left);
        private static readonly int RightAt = NinoTreeWalk.OffsetOf(Sample, ref Sample._right);
        private static readonly Node End = ViewOf(ImmutableSortedDictionary<TKey, TValue>.Empty)._root;

#if NET8_0_OR_GREATER
        internal static NinoNodeTree NodeWalk(ImmutableSortedDictionary<TKey, TValue> dictionary, ref int key)
        {
            int value = NinoTreeWalk.OffsetOf(Sample, ref Sample._value);
            key += (NinoTreeWalk.OffsetOf(Sample, ref Sample._key) - value) << 8;
            return new(ViewOf(dictionary)._root, End, LeftAt, RightAt, value);
        }
#endif

        /// <summary>The pairs of <paramref name="dictionary"/> in order, a chunk at a time (<see cref="NinoTreeWalk"/>).</summary>
        public static Pairs PairsOf(ImmutableSortedDictionary<TKey, TValue> dictionary) =>
            new(ViewOf(dictionary)._root);

        /// <summary>The pairs of its nodes, in order.</summary>
        internal struct Pairs : INinoGatherSource<KeyValuePair<TKey, TValue>>
        {
            private NinoTreeWalk _nodes;
            private readonly Node _root;

            public Pairs(Node root)
            {
                _nodes = new NinoTreeWalk(root, End, LeftAt, RightAt);
                _root = root;
            }

            public void Write<TFormatter>(int count, ref Writer writer)
                where TFormatter : struct, INinoFormatter<KeyValuePair<TKey, TValue>>
            {
                if (!NinoTreeWalk.TryWriteFixedNodes<KeyValuePair<TKey, TValue>, TFormatter, NodePairs>(_root, count, ref writer))
                    NinoGathered.Write<KeyValuePair<TKey, TValue>, TFormatter, Pairs>(this, count, ref writer);
            }

            public int Fill(Span<KeyValuePair<TKey, TValue>> chunk)
            {
                var pairs = new NodePairs();
                return _nodes.Fill(chunk, ref pairs);
            }

            public void Finish() => _nodes.Finish();
        }

        /// <summary>A node's key and value, which it keeps as two fields, made into its pair.</summary>
        private readonly struct NodePairs : INinoTreeNodes<KeyValuePair<TKey, TValue>>,
            INinoFixedTreeNodes<KeyValuePair<TKey, TValue>>
        {
            public object EmptyNode => End;
            public nint LeftOffset => LeftAt;
            public nint RightOffset => RightAt;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Take(object node, ref KeyValuePair<TKey, TValue> item)
            {
                CopyItem(node, ref item);
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void CopyItem(object node, ref KeyValuePair<TKey, TValue> item)
            {
                var pair = Unsafe.As<Node>(node);
                item = new KeyValuePair<TKey, TValue>(pair._key, pair._value);
            }
        }

        private static Node Make(ref KeyValuePair<TKey, TValue> pairs, int low, int high, Node empty, IntPtr type)
        {
            if (low > high)
                return empty;
            int middle = (low + high) >> 1;
            var node = new Node();
            ObjectTypes.Retype(node, type);
            ref var pair = ref Unsafe.Add(ref pairs, middle);
            node._key = pair.Key;
            node._value = pair.Value;
            node._frozen = true;
            node._left = Make(ref pairs, low, middle - 1, empty, type);
            node._right = Make(ref pairs, middle + 1, high, empty, type);
            // Halves that differ by at most one item: heights that differ by at most one, as an AVL tree needs.
            node._height = (byte)(1 + Math.Max(node._left._height, node._right._height));
            return node;
        }
    }

    /// <summary>
    /// The node of <c>ImmutableList&lt;T&gt;</c> and of <c>ImmutableSortedSet&lt;T&gt;</c>, which declare the same fields
    /// in the same order (<c>ImmutableList&lt;T&gt;.Node</c>, <c>ImmutableSortedSet&lt;T&gt;.Node</c>), so one mirror
    /// is laid out as both; also the further items of a hash bucket (<see cref="HashTree{TItem}"/>), an
    /// <c>ImmutableList</c>'s node.
    /// </summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal sealed class ListNode<T>
    {
#pragma warning disable CS0649, CS0169 // laid out only
        public T _key;
        public bool _frozen;
        public byte _height;
        public int _count;
        public ListNode<T> _left;
        public ListNode<T> _right;
#pragma warning restore CS0649, CS0169

        private static readonly ListNode<T> Sample = new();
        public static readonly int KeyAt = NinoTreeWalk.OffsetOf(Sample, ref Sample._key);
        public static readonly int LeftAt = NinoTreeWalk.OffsetOf(Sample, ref Sample._left);
        public static readonly int RightAt = NinoTreeWalk.OffsetOf(Sample, ref Sample._right);

        // A generic type binds the shape once. Reference elements can then recurse without method dictionary lookups.
        internal static class Builder<TShape> where TShape : struct
        {
            private static readonly ListNode<T> Empty =
                typeof(TShape) == typeof(SortedSetNodeShape) ? SortedSetTree<T>.End : ListTree<T>.End;

            internal static ListNode<T> Build(in NinoTreeInput<T> items, IntPtr type)
            {
                var wire = items.GetStorage(out var decoded);
                if (wire.IsEmpty)
                    return Build(ref MemoryMarshal.GetReference(decoded), decoded.Length, Empty, type);

                return Build(ref Unsafe.As<byte, T>(ref MemoryMarshal.GetReference(wire)), items.Count, Empty, type);
            }

            // The input owns the bounds check. Each recursive call receives a disjoint part of that run.
            [MethodImpl(MethodImplOptions.NoInlining)]
            private static ListNode<T> Build(scoped ref T first, int count, ListNode<T> empty, IntPtr type)
            {
                bool sorted = typeof(TShape) == typeof(SortedSetNodeShape);
                if (!sorted && count == 1)
                {
                    T keyAtLeaf = RuntimeHelpers.IsReferenceOrContainsReferences<T>()
                        ? first
                        : NinoUnsafe.Read<T>(ref Unsafe.As<T, byte>(ref first));
                    return CreateNode(keyAtLeaf, empty, empty, 1, 1, type);
                }

                int leftCount = (sorted ? count - 1 : count) >> 1;
                int rightCount = count - leftCount - 1;
                var left = leftCount == 0 ? empty : Build(ref first, leftCount, empty, type);
                ref T middle = ref Unsafe.Add(ref first, leftCount);
                var right = rightCount == 0 ? empty : Build(ref Unsafe.Add(ref middle, 1), rightCount, empty, type);
                T key = RuntimeHelpers.IsReferenceOrContainsReferences<T>()
                    ? middle
                    : NinoUnsafe.Read<T>(ref Unsafe.As<T, byte>(ref middle));
#if NET10_0_OR_GREATER
                if (sorted && SortedSetTree<T>.RuntimeNode.Usable)
                    return Unsafe.As<ListNode<T>>(SortedSetTree<T>.RuntimeNode.Create(key, left, right, true));
#endif
                return CreateNode(key, left, right, count, (byte)(1 + Math.Max(left._height, right._height)), type);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ListNode<T> CreateNode(T key, ListNode<T> left, ListNode<T> right, int count,
                byte height, IntPtr type)
            {
                var node = new ListNode<T>
                {
                    _key = key,
                    _frozen = true,
                    _left = left,
                    _right = right,
                    _height = height,
                    _count = count
                };
                ObjectTypes.Retype(node, type);
                return node;
            }
        }

        /// <summary>
        /// The items under <paramref name="root"/> in order, a chunk at a time (<see cref="NinoTreeItems{T}"/>), its
        /// subtrees ending at <paramref name="end"/>, the collection's empty node.
        /// </summary>
        public static NinoTreeItems<T> Items(ListNode<T> root, ListNode<T> end) =>
            new(root, end, LeftAt, RightAt, KeyAt);

        internal readonly struct FixedNodes<TShape> : INinoFixedTreeNodes<T> where TShape : struct
        {
            public object EmptyNode
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => typeof(TShape) == typeof(ListNodeShape) ? ListTree<T>.End : SortedSetTree<T>.End;
            }
            public nint LeftOffset => LeftAt;
            public nint RightOffset => RightAt;
            public void CopyItem(object node, ref T item) => item = Unsafe.As<ListNode<T>>(node)._key;
        }
    }

    internal struct ListNodeShape { }
    internal struct SortedSetNodeShape { }

    /// <summary><c>ImmutableList&lt;T&gt;</c>: its tree (<see cref="ListNode{T}"/>), walked in order.</summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal static class ListTree<T>
    {
#pragma warning disable CS0649, CS0169 // laid out only
        internal sealed class View
        {
            public ListNode<T> _root;
        }
#pragma warning restore CS0649, CS0169

        public static View ViewOf(ImmutableList<T> list) => Unsafe.As<View>(list);

        /// <summary>The empty node under every leaf.</summary>
        public static readonly ListNode<T> End = ViewOf(ImmutableList<T>.Empty)._root;

        public static void Write<TFormatter>(ImmutableList<T> list, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            var root = ViewOf(list)._root;
            if (!NinoTreeWalk.TryWriteFixedNodes<T, TFormatter, ListNode<T>.FixedNodes<ListNodeShape>>(root, list.Count, ref writer))
                ListNode<T>.Items(root, End).Write<TFormatter>(list.Count, ref writer);
        }

        public static ImmutableList<T> Create(NinoTreeInput<T> items)
        {
            if (items.Count == 0)
                return ImmutableList<T>.Empty;
            var view = new View { _root = ListNode<T>.Builder<ListNodeShape>.Build(in items, ObjectTypes.TypeOf(End)) };
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(ImmutableList<T>.Empty));
            return Unsafe.As<ImmutableList<T>>(view);
        }

        /// <summary>The items of <paramref name="list"/> in order.</summary>
        public static NinoTreeItems<T> Items(ImmutableList<T> list) => ListNode<T>.Items(ViewOf(list)._root, End);
    }

    /// <summary><c>ImmutableSortedSet&lt;T&gt;</c> as a tree (<see cref="SortedTrees"/>).</summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal static class SortedSetTree<T>
    {
#pragma warning disable CS0649, CS0169 // laid out only
        internal sealed class View
        {
            public ListNode<T> _root;
            public object _comparer;
        }
#pragma warning restore CS0649, CS0169

        public static View ViewOf(ImmutableSortedSet<T> set) => Unsafe.As<View>(set);

        /// <summary>The set of <paramref name="items"/>, or null to build it the usual way.</summary>
        public static ImmutableSortedSet<T> Create(ReadOnlySpan<T> items)
        {
            ref T first = ref MemoryMarshal.GetReference(items);
            for (int i = 0; i < items.Length; i++)
                if (Unsafe.Add(ref first, i) == null)
                    return null;
            var input = new NinoTreeInput<T>(items);
            return input.Increasing() ? CreateOrdered(input) : null;
        }

        public static ImmutableSortedSet<T> CreateOrdered(NinoTreeInput<T> items)
        {
            var view = new View
            {
                _root = items.Count == 0 ? End : ListNode<T>.Builder<SortedSetNodeShape>.Build(in items, ObjectTypes.TypeOf(End)),
                _comparer = ViewOf(ImmutableSortedSet<T>.Empty)._comparer
            };
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(ImmutableSortedSet<T>.Empty));
            return Unsafe.As<ImmutableSortedSet<T>>(view);
        }

        internal static readonly ListNode<T> End = ViewOf(ImmutableSortedSet<T>.Empty)._root;

        public static void Write<TFormatter>(ImmutableSortedSet<T> set, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
        {
            var root = ViewOf(set)._root;
            if (!NinoTreeWalk.TryWriteFixedNodes<T, TFormatter, ListNode<T>.FixedNodes<SortedSetNodeShape>>(root, set.Count, ref writer))
                ListNode<T>.Items(root, End).Write<TFormatter>(set.Count, ref writer);
        }

#if NET10_0_OR_GREATER
        // Bind to the real constructor on runtimes that support translated private reference signatures.
        // A changed signature leaves the already checked mirror path available.
        internal static class RuntimeNode
        {
            private const string NodeType =
                "System.Collections.Immutable.ImmutableSortedSet`1+Node[[!0]], System.Collections.Immutable";
            public static readonly bool Usable = ObjectTypes.Passes(Check);

            [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
            [return: UnsafeAccessorType(NodeType)]
            public static extern object Create(T key, [UnsafeAccessorType(NodeType)] object left,
                [UnsafeAccessorType(NodeType)] object right, bool frozen);

            private static bool Check()
            {
                var node = Create(default, End, End, true);
                if (node.GetType() != End.GetType())
                    return false;

                var view = Unsafe.As<ListNode<T>>(node);
                return view._left == End && view._right == End && view._height == 1 && view._count == 1 && view._frozen;
            }
        }
#endif
    }
}
