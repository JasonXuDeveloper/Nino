using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

[assembly: InternalsVisibleTo("Nino.UnitTests")]

namespace Nino.Immutable
{
    /// <summary>
    /// <c>ImmutableDictionary&lt;TKey, TValue&gt;</c> and <c>ImmutableHashSet&lt;T&gt;</c> built directly as their
    /// tree, instead of one builder <c>Add</c> at a time (each a walk down the tree and a rebalance): the classes below
    /// declare the fields of the collection and its nodes in their order, and so are laid out as they are, and are
    /// read and written through <see cref="Unsafe.As{T}(object)"/>. The tree is an AVL tree of hash buckets keyed by
    /// the item's hash. The builder is used where <see cref="HashTrees.Usable"/> finds another layout.
    /// </summary>
    internal static class HashTrees
    {
        /// <summary>
        /// Whether the layouts below are the ones of this runtime's System.Collections.Immutable: checked against
        /// collections with known contents, built both ways, through the public API.
        /// </summary>
        public static readonly bool Usable = ObjectTypes.Usable && ObjectTypes.Passes(Check);

        /// <summary>
        /// Fills <paramref name="order"/>, of <see cref="RoomFor"/> the items, with an entry for each by its key's hash
        /// (the default comparer's, null's 0); whether no two share one. Where two do, the entry after the last has another
        /// hash, which ends <see cref="SharedBy"/>.
        /// </summary>
        public static bool Order<TItem, TKey, TValue>(ref TItem first, int count, ref HashEntry order)
        {
            var comparer = EqualityComparer<TKey>.Default;
            bool increasing = true;
            long last = long.MinValue;
            for (int i = 0; i < count; i++)
            {
                var key = TreeItems.KeyOf<TItem, TKey, TValue>(ref Unsafe.Add(ref first, i));
                if (key == null && typeof(TValue) != typeof(NoValue))
                    throw ImmutableCollections.NullKey(Collection<TKey, TValue>());
                int hash = key == null ? 0 : comparer.GetHashCode(key);
                Unsafe.Add(ref order, i) = new HashEntry(hash, i);
                increasing &= hash > last;
                last = hash;
            }

            if (increasing)
                return true;
            HashEntry.Sort(ref order, count, ref Unsafe.Add(ref order, count + 1));
            Unsafe.Add(ref order, count) = new HashEntry(~Unsafe.Add(ref order, count - 1).Hash, 0);
            int hashes = 0;
            for (int at = 0; at < count; hashes++)
                at += SharedBy<TKey, TValue>(ref Unsafe.Add(ref order, at));
            return hashes == count;
        }

        /// <summary>The entries of <see cref="Order"/>, one after them, and as many to sort with.</summary>
        internal static int RoomFor(int count) => checked(2 * count + 1);

        /// <summary>
        /// How many entries from <paramref name="entry"/> on are of its hash. Throws <see cref="NinoDataException"/>
        /// when it is shared by more than <see cref="NinoSettings.MaxHashCollisions"/> others, as in a Dictionary
        /// bucket: the collections keep the items of one hash in a list, which adding to costs a scan of it, so keys
        /// built to share one (hash flooding) would make the read quadratic.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int SharedBy<TKey, TValue>(ref HashEntry entry)
        {
            int count = 1;
            while (Unsafe.Add(ref entry, count).Hash == entry.Hash)
                count++;
            if (count > 1 && count - 1 > NinoEffectiveSettings.MaxHashCollisions)
                Flooded(Collection<TKey, TValue>());
            return count;
        }

        /// <summary>
        /// Throws as <see cref="SharedBy"/> does, for items that a public builder then takes one by one.
        /// </summary>
        public static void CheckCollisions<TItem, TKey, TValue>(NinoTreeInput<TItem> items) =>
            Order<TItem, TKey, TValue>(ref TreeItems.First(items), items.Count,
                ref NinoUnsafe.GetArrayDataReference(new HashEntry[RoomFor(items.Count)]));

        internal static Type Collection<TKey, TValue>() => typeof(TValue) == typeof(NoValue)
            ? typeof(ImmutableHashSet<TKey>)
            : typeof(ImmutableDictionary<TKey, TValue>);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Flooded(Type collection) =>
            throw new NinoDataException(
                $"Nino: more than {NinoEffectiveSettings.MaxHashCollisions} keys of the data share a hash " +
                $"code in {collection.FullName} (NinoSettings.MaxHashCollisions): keys built to collide, " +
                "or keys whose hash code is poor." + HashFloodAdvice.For(collection));

        private static bool Check()
        {
            // Int fields first (a reference may sit where another layout has an int, never read as one).
            var one = ImmutableDictionary<int, string>.Empty.Add(7, "seven");
            var view = DictionaryTree<int, string>.ViewOf(one);
            if (DictionaryTree<int, string>.ViewOf(ImmutableDictionary<int, string>.Empty)._count != 0 ||
                view._count != 1 || view._root._key != 7 || view._root._height != 1 || !view._root._frozen ||
                view._root._left._height != 0 || view._root._value._firstValue.Key != 7)
                return false;
            var set = SetTree<int>.ViewOf(ImmutableHashSet<int>.Empty.Add(7));
            if (set._count != 1 || set._root._key != 7 || set._root._height != 1 || set._root._value._firstValue != 7)
                return false;
            return CheckDictionary() && CheckSet() && CheckBuckets();
        }

        private static bool CheckBuckets()
        {
            // Hashes that collide (a long's is its halves XORed): buckets with further items, walked in the
            // enumerator's order.
            // Built from an enumerable, never a params call: the compiler binds those to the ReadOnlySpan overloads of
            // newer versions, which older ones (Mono's) lack.
            var set = ImmutableHashSet.CreateRange(Enumerable.Range(0, 4).Select(i => (long)i | (long)i << 32).Append(5L).Append(7L));
            var dictionary = ImmutableDictionary<long, int>.Empty.AddRange(set.Select(item => new KeyValuePair<long, int>(item, (int)item + 1)));
            var built = SetTree<long>.Create(new NinoTreeInput<long>(set.ToArray()));
            var map = DictionaryTree<long, int>.Create(new NinoTreeInput<KeyValuePair<long, int>>(dictionary.ToArray()));
            return built.SequenceEqual(set) && built.Remove(0).SequenceEqual(set.Remove(0)) &&
                   map.SequenceEqual(dictionary) && map.Remove(0).SequenceEqual(dictionary.Remove(0)) &&
                   HashTree<long>.Matches<SetTree<long>.Nodes>(SetTree<long>.ViewOf(set)._root, set, set.Count) &&
                   HashTree<KeyValuePair<long, int>>.Matches<DictionaryTree<long, int>.Nodes>(
                       DictionaryTree<long, int>.ViewOf(dictionary)._root, dictionary, dictionary.Count);
        }

        private static bool CheckDictionary()
        {
            var pairs = ObjectTypes.ProbeEntries("k", 0, 40);
            var built = DictionaryTree<string, int>.Create(new NinoTreeInput<KeyValuePair<string, int>>(pairs));
            if (built.Count != 40 || built.ContainsKey("k40"))
                return false;
            for (int i = 0; i < 40; i++)
                if (!built.TryGetValue("k" + i, out int value) || value != i)
                    return false;
            int seen = 0;
            foreach (var pair in built)
                seen += pair.Key == "k" + pair.Value ? 1 : 0;
            var changed = built.Add("k40", 40).Remove("k3").SetItem("k5", 50);
            return seen == 40 && changed.Count == 40 && changed["k40"] == 40 && !changed.ContainsKey("k3") &&
                   changed["k5"] == 50 && built.Count == 40 && built["k5"] == 5 && built.ContainsKey("k3");
        }

        private static bool CheckSet()
        {
            var items = ObjectTypes.ProbeNames("s", 0, 40);
            var built = SetTree<string>.Create(new NinoTreeInput<string>(items));
            if (built.Count != 40 || built.Contains("s40"))
                return false;
            for (int i = 0; i < 40; i++)
                if (!built.Contains("s" + i))
                    return false;
            int seen = 0;
            foreach (var item in built)
                seen += item[0] == 's' ? 1 : 0;
            var changed = built.Add("s40").Remove("s3");
            return seen == 40 && changed.Count == 40 && changed.Contains("s40") && !changed.Contains("s3") &&
                   built.Count == 40 && built.Contains("s3") && built.SetEquals(items);
        }
    }

    /// <summary>
    /// <c>HashBucket</c>, a node's value: the first item of a hash, then an <c>ImmutableList&lt;TItem&gt;.Node</c> of
    /// any others.
    /// </summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal struct HashBucket<TItem>
    {
        public TItem _firstValue;
        public object _additionalElements;
    }

    /// <summary>
    /// The tree both collections keep, of <c>SortedInt32KeyNode&lt;HashBucket&gt;</c>
    /// (<see cref="PairNode{TKey,TValue}"/>).
    /// </summary>
    internal static class HashTree<TItem>
    {
        private static readonly PairNode<int, HashBucket<TItem>> Sample = new();
        internal static readonly NinoTreeOffsets Fields = new(NinoGathered.OffsetOf(Sample, ref Sample._left),
            NinoGathered.OffsetOf(Sample, ref Sample._right), NinoGathered.OffsetOf(Sample, ref Sample._value._firstValue),
            NinoGathered.OffsetOf(Sample, ref Sample._value._firstValue),
            NinoGathered.OffsetOf(Sample, ref Sample._value._additionalElements));

        /// <summary>The further items of a bucket that holds one: the empty node of an <c>ImmutableList</c>.</summary>
        private static readonly object NoMore = ListTree<TItem>.End;

        /// <summary>
        /// The tree of <paramref name="items"/>, one at least, over <paramref name="empty"/>, the collection's empty
        /// node: a bucket for each hash of their keys, in the hashes' order.
        /// </summary>
        public static object Build<TKey, TValue>(NinoTreeInput<TItem> items, object empty)
        {
            const int few = 31;
            int count = items.Count;
            HashEntry[] rented = null;
            Span<HashEntry> entries = count <= few
                ? stackalloc HashEntry[2 * few + 1]
                : rented = ArrayPool<HashEntry>.Shared.Rent(HashTrees.RoomFor(count));
            try
            {
                ref TItem first = ref TreeItems.First(items);
                ref HashEntry order = ref MemoryMarshal.GetReference(entries);
                var parts = new TreeParts<TItem>(empty, MemoryMarshal.CreateReadOnlySpan(ref first, count), NoMore);
                return HashTrees.Order<TItem, TKey, TValue>(ref first, count, ref order)
                    ? TreeBuilder<HashEntry, int, TItem>.Build(ref order, count, in parts)
                    : BuildShared<TKey, TValue>(ref order, count, in parts);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<HashEntry>.Shared.Return(rented);
            }
        }

        // The tree of the first item of each hash, then the further ones of the hashes that have some.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object BuildShared<TKey, TValue>(ref HashEntry order, int count, in TreeParts<TItem> parts)
        {
            ref HashEntry firsts = ref Unsafe.Add(ref order, count + 1);
            int hashes = 0;
            for (int at = 0; at < count; at += HashTrees.SharedBy<TKey, TValue>(ref Unsafe.Add(ref order, at)))
                Unsafe.Add(ref firsts, hashes++) = Unsafe.Add(ref order, at);

            var root = TreeBuilder<HashEntry, int, TItem>.Build(ref firsts, hashes, in parts);
            for (int at = 0, shared; at < count; at += shared)
            {
                ref HashEntry entry = ref Unsafe.Add(ref order, at);
                shared = HashTrees.SharedBy<TKey, TValue>(ref entry);
                if (shared == 1)
                    continue;
                var node = Unsafe.As<PairNode<int, HashBucket<TItem>>>(root);
                while (node._key != entry.Hash)
                    node = entry.Hash < node._key ? node._left : node._right;
                node._value._additionalElements =
                    More<TKey, TValue>(ref MemoryMarshal.GetReference(parts.Items), ref entry, shared);
            }

            return root;
        }

        // The further items of a hash, added in their order as the collection does: the same list, so removing the
        // first item promotes the same one.
        private static ListNode<TItem> More<TKey, TValue>(ref TItem first, ref HashEntry entry, int count)
        {
            var more = ImmutableList.CreateBuilder<TItem>();
            for (int i = 1; i < count; i++)
            {
                ref TItem item = ref Unsafe.Add(ref first, Unsafe.Add(ref entry, i).Index);
                var key = TreeItems.KeyOf<TItem, TKey, TValue>(ref item);
                for (int prior = 0; prior < i; prior++)
                    if (EqualityComparer<TKey>.Default.Equals(key, TreeItems.KeyOf<TItem, TKey, TValue>(
                            ref Unsafe.Add(ref first, Unsafe.Add(ref entry, prior).Index))))
                        ImmutableCollections.DuplicateKey(HashTrees.Collection<TKey, TValue>());
                more.Add(TreeItems.Load(ref item));
            }

            return ListTree<TItem>.ViewOf(more.ToImmutable())._root;
        }

        /// <summary>Whether the walk of <paramref name="root"/>, its buckets in the order of their hashes, each with the
        /// tree of its further items, gives <paramref name="items"/>.</summary>
        public static bool Matches<TNodes>(object root, IEnumerable<TItem> items, int count, bool byReference = false)
            where TNodes : struct, INinoTreeNodes =>
            NinoTreeWalk.Gives<TItem, TNodes, ListTree<TItem>.Nodes>(root, items, count, byReference);
    }

    /// <summary><c>ImmutableDictionary&lt;TKey, TValue&gt;</c> as a tree (<see cref="HashTrees"/>).</summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal static class DictionaryTree<TKey, TValue>
    {
#pragma warning disable CS0649, CS0169 // laid out only
        internal sealed class View
        {
            public int _count;
            public PairNode<int, HashBucket<KeyValuePair<TKey, TValue>>> _root;
            public object _comparers;
        }
#pragma warning restore CS0649, CS0169

        public static View ViewOf(ImmutableDictionary<TKey, TValue> dictionary) => Unsafe.As<View>(dictionary);

        private static readonly object End = ViewOf(ImmutableDictionary<TKey, TValue>.Empty)._root;

        /// <summary>Writes the <paramref name="count"/> pairs under a dictionary's or its builder's root.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Write<TKeyFormatter, TValueFormatter>(object root, int count, ref Writer writer)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue> =>
            NinoTreeWalk.WritePairs<TKey, TValue, TKeyFormatter, TValueFormatter, Nodes,
                ListTree<KeyValuePair<TKey, TValue>>.Nodes>(root, count, ref writer);

        internal readonly struct Nodes : INinoTreeNodes
        {
            public object EmptyNode => End;
            public NinoTreeOffsets Offsets => HashTree<KeyValuePair<TKey, TValue>>.Fields;
        }

        /// <summary>The dictionary of <paramref name="pairs"/>, one at least.</summary>
        public static ImmutableDictionary<TKey, TValue> Create(NinoTreeInput<KeyValuePair<TKey, TValue>> pairs)
        {
            var empty = ImmutableDictionary<TKey, TValue>.Empty;
            var view = new View
            {
                _count = pairs.Count,
                _root = Unsafe.As<PairNode<int, HashBucket<KeyValuePair<TKey, TValue>>>>(
                    HashTree<KeyValuePair<TKey, TValue>>.Build<TKey, TValue>(pairs, End)),
                _comparers = ViewOf(empty)._comparers
            };
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(empty));
            return Unsafe.As<ImmutableDictionary<TKey, TValue>>(view);
        }
    }

    /// <summary><c>ImmutableHashSet&lt;T&gt;</c> as a tree (<see cref="HashTrees"/>).</summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal static class SetTree<T>
    {
#pragma warning disable CS0649, CS0169 // laid out only
        internal sealed class View
        {
            public object _equalityComparer;
            public int _count;
            public PairNode<int, HashBucket<T>> _root;
            public object _hashBucketEqualityComparer;
        }
#pragma warning restore CS0649, CS0169

        public static View ViewOf(ImmutableHashSet<T> set) => Unsafe.As<View>(set);

        private static readonly object End = ViewOf(ImmutableHashSet<T>.Empty)._root;

        /// <summary>Writes the <paramref name="count"/> items under a set's or its builder's root.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Write<TFormatter>(object root, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            NinoTreeWalk.Write<T, TFormatter, Nodes, ListTree<T>.Nodes>(root, count, ref writer);

        internal readonly struct Nodes : INinoTreeNodes
        {
            public object EmptyNode => End;
            public NinoTreeOffsets Offsets => HashTree<T>.Fields;
        }

        /// <summary>The set of <paramref name="items"/>, one at least.</summary>
        public static ImmutableHashSet<T> Create(NinoTreeInput<T> items)
        {
            var empty = ImmutableHashSet<T>.Empty;
            var view = new View
            {
                _equalityComparer = ViewOf(empty)._equalityComparer,
                _count = items.Count,
                _root = Unsafe.As<PairNode<int, HashBucket<T>>>(HashTree<T>.Build<T, NoValue>(items, End)),
                _hashBucketEqualityComparer = ViewOf(empty)._hashBucketEqualityComparer
            };
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(empty));
            return Unsafe.As<ImmutableHashSet<T>>(view);
        }
    }
}
