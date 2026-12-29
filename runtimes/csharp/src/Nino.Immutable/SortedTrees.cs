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
    /// The lists and sorted collections as their AVL trees, built from their items in order
    /// (<see cref="TreeBuilder{TEntry,TKey,TValue}"/>) and walked through the layouts below
    /// (<see cref="NinoTreeWalk"/>); the public API where <see cref="Usable"/> finds others.
    /// </summary>
    internal static class SortedTrees
    {
        /// <summary>
        /// Whether the layouts below are the ones of this runtime's System.Collections.Immutable: checked against
        /// collections with known contents, built both ways, through the public API.
        /// </summary>
        public static readonly bool Usable = ObjectTypes.Usable && ObjectTypes.Passes(Check);

        /// <summary>
        /// The tree of <paramref name="items"/>, one at least, by increasing keys, over <paramref name="empty"/>:
        /// sorted first where the data holds them in another order (another comparer's).
        /// </summary>
        public static object Build<TItem, TKey, TValue>(NinoTreeInput<TItem> items, object empty)
        {
            TItem[] sorted = null;
            try
            {
                if (!Increasing<TItem, TKey, TValue>(items))
                {
                    sorted = ImmutableCollections.RentAligned(items);
                    items = new NinoTreeInput<TItem>(sorted.AsSpan(0, items.Count));
                    if (typeof(TValue) == typeof(NoValue))
                        TreeItems.Sort(sorted, items.Count);
                    else
                        Array.Sort(sorted, 0, items.Count, Comparer<TItem>.Create((x, y) =>
                            Comparer<TKey>.Default.Compare(TreeItems.KeyOf<TItem, TKey, TValue>(ref x),
                                TreeItems.KeyOf<TItem, TKey, TValue>(ref y))));
                    if (!Increasing<TItem, TKey, TValue>(items))
                        ImmutableCollections.DuplicateKey(Collection<TKey, TValue>());
                }

                return TreeBuilder<TItem, TKey, TValue>.Build(ref TreeItems.First(items), items.Count,
                    new TreeParts<TValue>(empty));
            }
            finally
            {
                if (sorted != null)
                    NinoTreeInput<TItem>.ReturnRented(sorted);
            }
        }

        // Whether each item's key is above the one before it; a dictionary's may not be null.
        private static bool Increasing<TItem, TKey, TValue>(NinoTreeInput<TItem> items)
        {
            if (typeof(TValue) == typeof(NoValue))
                return items.Increasing();

            ref TItem first = ref TreeItems.First(items);
            var comparer = Comparer<TKey>.Default;
            TKey last = default;
            for (int i = 0, count = items.Count; i < count; i++)
            {
                var key = TreeItems.KeyOf<TItem, TKey, TValue>(ref Unsafe.Add(ref first, i));
                if (key == null)
                    throw ImmutableCollections.NullKey(Collection<TKey, TValue>());
                if (i > 0 && comparer.Compare(last, key) >= 0)
                    return false;
                last = key;
            }

            return true;
        }

        private static Type Collection<TKey, TValue>() => typeof(TValue) == typeof(NoValue)
            ? typeof(ImmutableSortedSet<TKey>)
            : typeof(ImmutableSortedDictionary<TKey, TValue>);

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

            return ListNode<string>.Matches<ListTree<string>.Nodes>(ListTree<string>.ViewOf(list)._root, list, list.Count) &&
                   ListTree<string>.ViewOf(list)._root._count == list.Count;
        }

        private static bool CheckDictionary()
        {
            var pairs = ObjectTypes.ProbeEntries("k", 10, 40, invariant: true);
            var built = SortedDictionaryTree<string, int>.Create(new NinoTreeInput<KeyValuePair<string, int>>(pairs));
            if (built.Count != 40 || built.ContainsKey("k50"))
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
            var built = SortedSetTree<string>.Create(new NinoTreeInput<string>(items));
            if (built.Count != 40 || built.Contains("s50") || built.Min != "s10" || built.Max != "s49")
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
            public PairNode<TKey, TValue> _root;
            public int _count;
            public object _keyComparer;
            public object _valueComparer;
        }
#pragma warning restore CS0649, CS0169

        public static View ViewOf(ImmutableSortedDictionary<TKey, TValue> dictionary) => Unsafe.As<View>(dictionary);

        /// <summary>The dictionary of <paramref name="pairs"/>, one at least.</summary>
        public static ImmutableSortedDictionary<TKey, TValue> Create(NinoTreeInput<KeyValuePair<TKey, TValue>> pairs)
        {
            var empty = ImmutableSortedDictionary<TKey, TValue>.Empty;
            var view = new View
            {
                _root = Unsafe.As<PairNode<TKey, TValue>>(
                    SortedTrees.Build<KeyValuePair<TKey, TValue>, TKey, TValue>(pairs, End)),
                _count = pairs.Count,
                _keyComparer = ViewOf(empty)._keyComparer,
                _valueComparer = ViewOf(empty)._valueComparer
            };
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(empty));
            return Unsafe.As<ImmutableSortedDictionary<TKey, TValue>>(view);
        }

        private static readonly PairNode<TKey, TValue> Sample = new();
        private static readonly NinoTreeOffsets Fields = new(NinoGathered.OffsetOf(Sample, ref Sample._left),
            NinoGathered.OffsetOf(Sample, ref Sample._right), NinoGathered.OffsetOf(Sample, ref Sample._key),
            NinoGathered.OffsetOf(Sample, ref Sample._value));
        private static readonly object End = ViewOf(ImmutableSortedDictionary<TKey, TValue>.Empty)._root;

        /// <summary>Writes the <paramref name="count"/> pairs under a dictionary's or its builder's root.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TKeyFormatter, TValueFormatter>(object root, int count, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue> =>
            NinoTreeWalk.WriteSplitPairs<TKey, TValue, TKeyFormatter, TValueFormatter, Nodes>(root, count, ref writer);

        /// <summary>Whether the walk of <paramref name="root"/> gives these keys and these values.</summary>
        public static bool Matches(object root, IEnumerable<TKey> keys, IEnumerable<TValue> values, int count) =>
            NinoTreeWalk.Gives<TKey, Nodes, NinoTreeWalk.NoMore>(root, keys, count, keys: true) &&
            NinoTreeWalk.Gives<TValue, Nodes, NinoTreeWalk.NoMore>(root, values, count);

        private readonly struct Nodes : INinoTreeNodes
        {
            public object EmptyNode => End;
            public NinoTreeOffsets Offsets => Fields;
        }
    }

    /// <summary>
    /// The node of <c>ImmutableSortedDictionary&lt;TKey, TValue&gt;</c> and of the hash trees
    /// (<see cref="HashTree{TItem}"/>: <c>SortedInt32KeyNode&lt;TValue&gt;</c>, a hash for the key), which declare the
    /// same fields in the same order, so one mirror is laid out as both.
    /// </summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal sealed class PairNode<TKey, TValue>
    {
#pragma warning disable CS0649 // laid out only
        public TKey _key;
        public TValue _value;
        public bool _frozen;
        public byte _height;
        public PairNode<TKey, TValue> _left;
        public PairNode<TKey, TValue> _right;
#pragma warning restore CS0649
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
        internal static readonly NinoTreeOffsets Fields = new(NinoGathered.OffsetOf(Sample, ref Sample._left),
            NinoGathered.OffsetOf(Sample, ref Sample._right), NinoGathered.OffsetOf(Sample, ref Sample._key),
            NinoGathered.OffsetOf(Sample, ref Sample._key));

        /// <summary>Whether the walk of <paramref name="root"/> gives these items.</summary>
        public static bool Matches<TNodes>(object root, IEnumerable<T> items, int count)
            where TNodes : struct, INinoTreeNodes =>
            NinoTreeWalk.Gives<T, TNodes, NinoTreeWalk.NoMore>(root, items, count, byReference: true);
    }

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

        public static readonly object End = ViewOf(ImmutableList<T>.Empty)._root;

        internal readonly struct Nodes : INinoTreeNodes
        {
            public object EmptyNode => End;
            public NinoTreeOffsets Offsets => ListNode<T>.Fields;
        }

        /// <summary>Writes the <paramref name="count"/> items under a list's or its builder's root.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TFormatter>(object root, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoTreeWalk.Write<T, TFormatter, Nodes, NinoTreeWalk.NoMore>(root, count, ref writer);

        /// <summary>The list of <paramref name="items"/>, one at least.</summary>
        public static ImmutableList<T> Create(NinoTreeInput<T> items)
        {
            var view = new View
            {
                _root = Unsafe.As<ListNode<T>>(
                    TreeBuilder<T, T, NoValue>.Build(ref TreeItems.First(items), items.Count,
                        new TreeParts<NoValue>(End)))
            };
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(ImmutableList<T>.Empty));
            return Unsafe.As<ImmutableList<T>>(view);
        }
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

        /// <summary>The set of <paramref name="items"/>, one at least.</summary>
        public static ImmutableSortedSet<T> Create(NinoTreeInput<T> items)
        {
            var empty = ImmutableSortedSet<T>.Empty;
            var view = new View
            {
                _root = Unsafe.As<ListNode<T>>(SortedTrees.Build<T, T, NoValue>(items, End)),
                _comparer = ViewOf(empty)._comparer
            };
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(empty));
            return Unsafe.As<ImmutableSortedSet<T>>(view);
        }

        internal static readonly object End = ViewOf(ImmutableSortedSet<T>.Empty)._root;

        internal readonly struct Nodes : INinoTreeNodes
        {
            public object EmptyNode => End;
            public NinoTreeOffsets Offsets => ListNode<T>.Fields;
        }

        /// <summary>Writes the <paramref name="count"/> items under a set's or its builder's root.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TFormatter>(object root, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoTreeWalk.Write<T, TFormatter, Nodes, NinoTreeWalk.NoMore>(root, count, ref writer);
    }
}
