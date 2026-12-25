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
    /// the item's hash. A set builds each bucket after validating its keys. A dictionary uses the builder for hash
    /// collisions or null keys. Both use the builder when <see cref="HashTrees.Usable"/> finds another layout.
    /// </summary>
    internal static class HashTrees
    {
        /// <summary>
        /// Whether the layouts below are the ones of this runtime's System.Collections.Immutable: checked against
        /// collections with known contents, built both ways, through the public API.
        /// </summary>
        public static readonly bool Usable = ObjectTypes.Usable && ObjectTypes.Passes(Check);

        /// <summary>
        /// Whether the sorted <paramref name="hashes"/> are all different; throws <see cref="NinoDataException"/> when
        /// one of them is shared by more than <see cref="NinoSettings.MaxHashCollisions"/> others. The collections
        /// keep the items of one hash in a list, which adding to costs a scan of it: keys built to share a hash (hash
        /// flooding) would make the read quadratic.
        /// </summary>
        public static bool CheckSortedCollisions(ReadOnlySpan<int> hashes, Type collection)
        {
            // One pass, as the check for equal hashes was: a run of equal ones is measured where it ends. A key may
            // find MaxHashCollisions others with its hash, as in a Dictionary bucket.
            bool distinct = true;
            int start = 0;
            ref int first = ref MemoryMarshal.GetReference(hashes);
            for (int i = 1; i < hashes.Length; i++)
            {
                if (Unsafe.Add(ref first, i) == Unsafe.Add(ref first, i - 1))
                    continue;
                if (i - start > 1)
                {
                    distinct = false;
                    if (i - start > (long)NinoEffectiveSettings.MaxHashCollisions + 1)
                        Flooded(collection);
                }

                start = i;
            }

            if (hashes.Length - start > 1)
            {
                distinct = false;
                if (hashes.Length - start > (long)NinoEffectiveSettings.MaxHashCollisions + 1)
                    Flooded(collection);
            }

            return distinct;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Flooded(Type collection) =>
            throw new NinoDataException(
                $"Nino: more than {NinoEffectiveSettings.MaxHashCollisions} keys of the data share a hash " +
                $"code in {collection.FullName} (NinoSettings.MaxHashCollisions): keys built to collide, " +
                "or keys whose hash code is poor.");

        /// <summary>
        /// <see cref="CheckSortedCollisions(ReadOnlySpan{int}, Type)"/> for items about to be added to a builder one by one, where they
        /// were not built as a tree (the default comparer's hash codes, null's 0).
        /// </summary>
        public static void CheckCollisions<T>(ReadOnlySpan<T> items, Type collection) =>
            CheckCollisions<T, T, byte, ItemCollisionScan>(items, collection);

        /// <summary>As <see cref="CheckCollisions{T}(ReadOnlySpan{T}, Type)"/>, for the keys of pairs.</summary>
        public static void CheckCollisions<TKey, TValue>(ReadOnlySpan<KeyValuePair<TKey, TValue>> pairs, Type collection) =>
            CheckCollisions<KeyValuePair<TKey, TValue>, TKey, TValue, PairCollisionScan>(pairs, collection);

        private static void CheckCollisions<T, TKey, TValue, TScan>(ReadOnlySpan<T> items, Type collection)
            where TScan : struct
        {
            var hashes = ArrayPool<int>.Shared.Rent(items.Length);
            try
            {
                HashItems<TKey, TValue, TScan>(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(items)), items.Length,
                    hashes);
                Array.Sort(hashes, 0, items.Length);
                CheckSortedCollisions(hashes.AsSpan(0, items.Length), collection);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(hashes);
            }
        }

        internal struct SetOrder { }
        internal struct MapKeys { }
        private struct ItemCollisionScan { }
        private struct PairCollisionScan { }

        [Flags]
        internal enum HashOrder : byte
        {
            Invalid = 0,
            Hashed = 1,
            Ordered = 2,
            Distinct = 4
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static HashOrder HashItems<TKey, TValue, TScan>(ref byte source, int count, int[] hashes)
            where TScan : struct
        {
            bool map = typeof(TScan) == typeof(MapKeys);
            bool pairs = map || typeof(TScan) == typeof(PairCollisionScan);
            int stride = pairs ? Unsafe.SizeOf<KeyValuePair<TKey, TValue>>() : Unsafe.SizeOf<TKey>();
            bool ascending = true, unique = true;
            int previous = 0;
            ref int first = ref NinoUnsafe.GetArrayDataReference(hashes);
            var comparer = EqualityComparer<TKey>.Default;
            for (int i = 0; i < count; i++, source = ref Unsafe.Add(ref source, stride))
            {
                TKey key = pairs
                    ? Unsafe.As<byte, KeyValuePair<TKey, TValue>>(ref source).Key
                    : RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()
                        ? Unsafe.As<byte, TKey>(ref source)
                        : NinoUnsafe.Read<TKey>(ref source);
                if (map && key == null)
                    return HashOrder.Invalid;
                int hash = key == null ? 0 : comparer.GetHashCode(key);
                Unsafe.Add(ref first, i) = hash;
                if (typeof(TScan) == typeof(SetOrder) && i != 0)
                {
                    ascending &= previous <= hash;
                    unique &= previous != hash;
                }
                previous = hash;
            }
            return HashOrder.Hashed | (ascending ? HashOrder.Ordered : 0) | (unique ? HashOrder.Distinct : 0);
        }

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
            return built.SequenceEqual(set) && built.Remove(0).SequenceEqual(set.Remove(0)) &&
                   ObjectTypes.MatchesWalk(SetTree<long>.ItemsOf(SetTree<long>.ViewOf(set)._root), set, set.Count) &&
                   ObjectTypes.MatchesWalk(DictionaryTree<long, int>.PairsOf(
                       DictionaryTree<long, int>.ViewOf(dictionary)._root), dictionary, dictionary.Count);
        }

        private static bool CheckDictionary()
        {
            var pairs = ObjectTypes.ProbeEntries("k", 0, 40);
            var built = DictionaryTree<string, int>.Create(pairs, pairs.Length, out _);
            if (built == null || built.Count != 40 || built.ContainsKey("k40"))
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
            if (built == null || built.Count != 40 || built.Contains("s40"))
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

    /// <summary>The tree both collections keep: <c>SortedInt32KeyNode&lt;HashBucket&gt;</c>.</summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
#pragma warning disable CS0649 // laid out only
    internal static class HashTree<TItem>
    {
        /// <summary><c>SortedInt32KeyNode&lt;HashBucket&gt;</c>.</summary>
        internal sealed class Node
        {
            public int _key;
            public Bucket _value;
            public bool _frozen;
            public byte _height;
            public Node _left;
            public Node _right;
        }

        /// <summary><c>HashBucket</c>: the first item, then an <c>ImmutableList&lt;TItem&gt;.Node</c> of any others.</summary>
        internal struct Bucket
        {
            public TItem _firstValue;
            public object _additionalElements;
        }

#pragma warning restore CS0649

        private static readonly Node Sample = new();
        private static readonly int LeftAt = NinoTreeWalk.OffsetOf(Sample, ref Sample._left);
        private static readonly int RightAt = NinoTreeWalk.OffsetOf(Sample, ref Sample._right);

        /// <summary>The further items of a bucket that holds one: the empty node of an <c>ImmutableList</c>.</summary>
        private static readonly ListNode<TItem> NoMore = ListTree<TItem>.End;

        /// <summary>
        /// The tree of <paramref name="items"/> under <paramref name="empty"/> (the collection's empty node, of the
        /// type of all its nodes), or null when two of their <paramref name="hashes"/> are equal. Sorts both only when needed. More
        /// than <c>NinoSettings.MaxHashCollisions</c> items with one hash are invalid data
        /// (<see cref="HashTrees.CheckCollisions"/>).
        /// </summary>
        public static Node Build(TItem[] items, int[] hashes, int count, Node empty, Type collection)
        {
            var keys = hashes.AsSpan(0, count);
            if (!new NinoTreeInput<int>(keys).Increasing())
            {
                Array.Sort(hashes, items, 0, count);
                if (!HashTrees.CheckSortedCollisions(keys, collection))
                    return null;
            }

            return BuildOrdered(new NinoTreeInput<TItem>(items.AsSpan(0, count)), keys, empty);
        }

        private readonly struct DistinctHashes { }
        private readonly struct GroupedHashes { }

        private readonly ref struct BuildInput
        {
            public readonly ReadOnlySpan<TItem> Items;
            public readonly ReadOnlySpan<int> Hashes, Groups;
            public readonly Node Empty;
            public readonly nint Type;

            public BuildInput(NinoTreeInput<TItem> items, ReadOnlySpan<int> hashes, ReadOnlySpan<int> groups,
                Node empty)
            {
                var wire = items.GetStorage(out var decoded);
                Items = wire.IsEmpty ? decoded : MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<byte, TItem>(ref MemoryMarshal.GetReference(wire)), items.Count);
                Hashes = hashes;
                Groups = groups;
                Empty = empty;
                Type = ObjectTypes.TypeOf(empty);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public TItem Item(int index)
            {
                ref TItem item = ref Unsafe.Add(ref MemoryMarshal.GetReference(Items), index);
                return RuntimeHelpers.IsReferenceOrContainsReferences<TItem>()
                    ? item
                    : NinoUnsafe.Read<TItem>(ref Unsafe.As<TItem, byte>(ref item));
            }
        }

        public static Node BuildOrdered(NinoTreeInput<TItem> items, ReadOnlySpan<int> hashes, Node empty,
            ReadOnlySpan<int> groups = default)
        {
            var input = new BuildInput(items, hashes, groups, empty);
            return groups.IsEmpty
                ? Make<DistinctHashes>(in input, 0, hashes.Length)
                : Make<GroupedHashes>(in input, 0, groups.Length);
        }

        /// <summary>
        /// The items under <paramref name="root"/> (subtrees ending at <paramref name="empty"/>) in the order the
        /// collection's enumerator yields them, a chunk at a time: the buckets in order of their hash
        /// (<see cref="NinoTreeWalk"/>), each bucket's first item, then its further ones (an <c>ImmutableList</c>'s tree,
        /// walked the same way), where the enumerator keeps a pooled stack and checks it per item.
        /// </summary>
        public static Items ItemsOf(Node root, Node empty) => new(new NinoTreeWalk(root, empty, LeftAt, RightAt));

        internal interface IEnd
        {
            Node EmptyNode { get; }
        }

        internal static void Write<TFormatter, TEnd>(Node root, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<TItem>
            where TEnd : struct, IEnd
        {
#if NET8_0_OR_GREATER
            if (NinoGathered.WritesNodes<TFormatter>())
            {
                NinoGathered.WriteNodes<TFormatter, NinoHashNodeTree>(
                    NodeWalk(root, default(TEnd).EmptyNode, 0), count, NinoRun.NoKey, ref writer);
                return;
            }
#endif
#if NET10_0_OR_GREATER
            int size = FixedPlan<TFormatter>.Size;
            if (size > 0)
            {
                ref byte header = ref writer.Reserve(checked(sizeof(int) + count * size));
                NinoUnsafe.Write(ref header, count);
                ref byte start = ref Unsafe.Add(ref header, sizeof(int) - 1);
                ref byte end = ref Unsafe.Add(ref start, count * size);
                ref byte cursor = ref NinoTreeWalk.WriteFixedTree<FixedBuckets<TFormatter, TEnd>>(root, ref start, ref end);
                if (!Unsafe.AreSame(ref cursor, ref end))
                    BadCount();
                return;
            }
#endif
            NinoGathered.Write<TItem, TFormatter, Items>(ItemsOf(root, default(TEnd).EmptyNode), count, ref writer);
        }

#if NET10_0_OR_GREATER
        private static class FixedPlan<TFormatter> where TFormatter : struct, INinoFormatter<TItem>
        {
            public static readonly int Size = NinoBlocks.ItemSize<TItem, TFormatter>();
        }

        private readonly struct FixedBuckets<TFormatter, TEnd> : INinoFixedTreeWriter
            where TFormatter : struct, INinoFormatter<TItem>
            where TEnd : struct, IEnd
        {
            public object EmptyNode => default(TEnd).EmptyNode;
            public nint LeftOffset => LeftAt;
            public nint RightOffset => RightAt;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Write(object node, ref byte cursor, ref byte end)
            {
                if (Unsafe.AreSame(ref cursor, ref end))
                    BadCount();
                ref var bucket = ref Unsafe.As<Node>(node)._value;
                NinoGathered.WriteFixedItem<TItem, TFormatter>(in bucket._firstValue, ref Unsafe.Add(ref cursor, 1));
                cursor = ref Unsafe.Add(ref cursor, FixedPlan<TFormatter>.Size);
                if (bucket._additionalElements != NoMore)
                    return ref NinoTreeWalk.WriteFixedSubtree<TItem, TFormatter, ListNode<TItem>.FixedNodes<ListNodeShape>>(
                        bucket._additionalElements, ref cursor, ref end);
                return ref cursor;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte WritePair(object leaf, object parent, ref byte cursor, ref byte end)
            {
                cursor = ref Write(leaf, ref cursor, ref end);
                return ref Write(parent, ref cursor, ref end);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BadCount() => throw new InvalidOperationException("Nino: invalid immutable hash tree.");
#endif

#if NET8_0_OR_GREATER
        private static class BucketOffsets
        {
            internal static readonly int Item = NinoTreeWalk.OffsetOf(Sample, ref Sample._value._firstValue);
            internal static readonly int Rest = NinoTreeWalk.OffsetOf(Sample, ref Sample._value._additionalElements);
        }

        public static NinoHashNodeTree NodeWalk(Node root, Node end, int value) =>
            new(root, end, LeftAt, RightAt, NoMore, BucketOffsets.Item + value,
                BucketOffsets.Rest, ListNode<TItem>.KeyAt + value, ListNode<TItem>.LeftAt, ListNode<TItem>.RightAt);
#endif

        internal struct Items : INinoGatherSource<TItem>
        {
            private NinoTreeWalk _buckets;
            private NinoTreeItems<TItem> _more;
            private bool _inBucket;

            public Items(NinoTreeWalk buckets)
            {
                _buckets = buckets;
                _more = default;
                _inBucket = false;
            }

            public int Fill(Span<TItem> chunk)
            {
                int filled = 0;
                while (true)
                {
                    if (_inBucket)
                    {
                        // A bucket's further items: keys whose hashes are equal, rare.
                        filled += _more.Fill(chunk.Slice(filled));
                        if (filled == chunk.Length)
                            return filled;
                        _more.Finish();
                        _inBucket = false;
                    }

                    var rest = chunk.Slice(filled);
                    Node held;
                    if (!typeof(TItem).IsValueType)
                        filled += FillReferences(rest, out held);
                    else
                    {
                        var buckets = new Buckets(NoMore);
                        filled += _buckets.Fill(rest, ref buckets);
                        held = buckets.Held;
                    }

                    if (held == null)
                        return filled;
                    _more = ListNode<TItem>.Items(Unsafe.As<ListNode<TItem>>(held._value._additionalElements),
                        NoMore);
                    _inBucket = true;
                }
            }

            /// <summary>
            /// Class items as references in a struct, the walk its own instantiation and the take inlined into it:
            /// over a class TItem it is code shared over every class, which calls the take of each item through a
            /// lookup (as NinoTreeItems). A method of its own, so that its IL does not weigh on a value item's fill.
            /// </summary>
            private int FillReferences(Span<TItem> rest, out Node held)
            {
                var references = new BucketReferences(NoMore);
                int filled = _buckets.Fill(MemoryMarshal.CreateSpan(
                    ref Unsafe.As<TItem, ItemReference>(ref MemoryMarshal.GetReference(rest)), rest.Length),
                    ref references);
                held = Unsafe.As<Node>(references.Held);
                return filled;
            }

            public void Finish()
            {
                if (_inBucket)
                    _more.Finish();
                _buckets.Finish();
            }
        }

        /// <summary>A bucket's first item; one with further items ends the fill, which then walks them.</summary>
        private struct Buckets : INinoTreeNodes<TItem>
        {
            // NoMore read once per fill: in code shared over a class item (a pair holding one) the static field is a
            // lookup each time.
            private readonly ListNode<TItem> _noMore;
            public Node Held;

            public Buckets(ListNode<TItem> noMore)
            {
                _noMore = noMore;
                Held = null;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Take(object node, ref TItem item)
            {
                var bucket = Unsafe.As<Node>(node);
                item = bucket._value._firstValue;
                if (bucket._value._additionalElements == _noMore)
                    return true;
                Held = bucket;
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Node Make<TGrouping>(scoped in BuildInput input, int start, int count)
            where TGrouping : struct
        {
            var empty = input.Empty;
            if (count == 0)
                return empty;

            int leftCount = (count - 1) >> 1;
            int mid = start + leftCount;
            int index = mid;
            var more = NoMore;
            if (typeof(TGrouping) == typeof(GroupedHashes))
            {
                var groups = input.Groups;
                ref int firstGroup = ref MemoryMarshal.GetReference(groups);
                index = Unsafe.Add(ref firstGroup, mid);
                int end = mid + 1 == groups.Length ? input.Hashes.Length : Unsafe.Add(ref firstGroup, mid + 1);
                if (end > index + 1)
                {
                    // Appending in bucket order keeps the runtime's promotion order when the first value is removed.
                    var bucket = ImmutableList.CreateBuilder<TItem>();
                    for (int i = index + 1; i < end; i++)
                        bucket.Add(input.Item(i));
                    more = ListTree<TItem>.ViewOf(bucket.ToImmutable())._root;
                }
            }

            Node left = leftCount == 0 ? empty : Make<TGrouping>(in input, start, leftCount);
            int rightCount = count - leftCount - 1;
            Node right = rightCount == 0 ? empty : Make<TGrouping>(in input, mid + 1, rightCount);
            var node = new Node
            {
                _key = Unsafe.Add(ref MemoryMarshal.GetReference(input.Hashes), index),
                _value = new Bucket { _firstValue = input.Item(index), _additionalElements = more },
                _frozen = true,
                _left = left,
                _right = right,
                _height = (byte)(1 + Math.Max(left._height, right._height))
            };
            ObjectTypes.Retype(node, input.Type);
            return node;
        }

    }

    /// <summary>A class item as the element of a fill (<see cref="HashTree{TItem}.Items"/>): a struct of one reference.</summary>
    internal struct ItemReference
    {
        public object Value;
    }

    /// <summary>
    /// <see cref="HashTree{TItem}"/>'s take of a bucket's first item where the items are classes, not generic over
    /// them: a node of class items read as <c>HashTree&lt;object&gt;</c>'s, whose fields lie where theirs do; one with
    /// further items ends the fill.
    /// </summary>
    internal struct BucketReferences : INinoTreeNodes<ItemReference>
    {
        // The empty list that marks a bucket of one item: the items' own (ListTree<object>'s is another instance).
        private readonly object _noMore;
        public object Held;

        public BucketReferences(object noMore)
        {
            _noMore = noMore;
            Held = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Take(object node, ref ItemReference item)
        {
            var bucket = Unsafe.As<HashTree<object>.Node>(node);
            item.Value = bucket._value._firstValue;
            if (bucket._value._additionalElements == _noMore)
                return true;
            Held = bucket;
            return false;
        }
    }

    /// <summary><c>ImmutableDictionary&lt;TKey, TValue&gt;</c> as a tree (<see cref="HashTrees"/>).</summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    internal static class DictionaryTree<TKey, TValue>
    {
#pragma warning disable CS0649, CS0169 // laid out only
        internal sealed class View
        {
            public int _count;
            public HashTree<KeyValuePair<TKey, TValue>>.Node _root;
            public object _comparers;
        }
#pragma warning restore CS0649, CS0169

        public static View ViewOf(ImmutableDictionary<TKey, TValue> dictionary) => Unsafe.As<View>(dictionary);

        private static readonly HashTree<KeyValuePair<TKey, TValue>>.Node End =
            ViewOf(ImmutableDictionary<TKey, TValue>.Empty)._root;

        /// <summary>The pairs under a dictionary's or its builder's root in the enumerator's order, a chunk at a time.</summary>
        public static HashTree<KeyValuePair<TKey, TValue>>.Items PairsOf(HashTree<KeyValuePair<TKey, TValue>>.Node root) =>
            HashTree<KeyValuePair<TKey, TValue>>.ItemsOf(root, End);

#if NET8_0_OR_GREATER
        internal static NinoHashNodeTree NodeWalk(HashTree<KeyValuePair<TKey, TValue>>.Node root, int value) =>
            HashTree<KeyValuePair<TKey, TValue>>.NodeWalk(root, End, value);
#endif

        internal static void Write<TFormatter>(HashTree<KeyValuePair<TKey, TValue>>.Node root, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<KeyValuePair<TKey, TValue>> =>
            HashTree<KeyValuePair<TKey, TValue>>.Write<TFormatter, BucketEnd>(root, count, ref writer);

        private readonly struct BucketEnd : HashTree<KeyValuePair<TKey, TValue>>.IEnd
        {
            public HashTree<KeyValuePair<TKey, TValue>>.Node EmptyNode => End;
        }

        /// <summary>The dictionary of <paramref name="pairs"/> (sorted by hash), or null to build it the usual way.</summary>
        public static ImmutableDictionary<TKey, TValue> Create(KeyValuePair<TKey, TValue>[] pairs, int count,
            out bool checkedCollisions)
        {
            var empty = ViewOf(ImmutableDictionary<TKey, TValue>.Empty);
            var hashes = ArrayPool<int>.Shared.Rent(count);
            HashTree<KeyValuePair<TKey, TValue>>.Node root;
            try
            {
                var entries = pairs.AsSpan(0, count);
                ref byte source = ref Unsafe.As<KeyValuePair<TKey, TValue>, byte>(ref MemoryMarshal.GetReference(entries));
                checkedCollisions =
                    HashTrees.HashItems<TKey, TValue, HashTrees.MapKeys>(ref source, count, hashes) != HashTrees.HashOrder.Invalid;
                if (!checkedCollisions)
                    return null;
                root = HashTree<KeyValuePair<TKey, TValue>>.Build(pairs, hashes, count, empty._root,
                    typeof(ImmutableDictionary<TKey, TValue>));
            }
            finally
            {
                ArrayPool<int>.Shared.Return(hashes);
            }

            if (root == null)
                return null;
            var view = new View();
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(ImmutableDictionary<TKey, TValue>.Empty));
            view._count = count;
            view._root = root;
            view._comparers = empty._comparers;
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
            public HashTree<T>.Node _root;
            public object _hashBucketEqualityComparer;
        }
#pragma warning restore CS0649, CS0169

        public static View ViewOf(ImmutableHashSet<T> set) => Unsafe.As<View>(set);

        private static readonly HashTree<T>.Node End = ViewOf(ImmutableHashSet<T>.Empty)._root;

        /// <summary>The items under a set's or its builder's root in the enumerator's order, a chunk at a time.</summary>
        public static HashTree<T>.Items ItemsOf(HashTree<T>.Node root) => HashTree<T>.ItemsOf(root, End);

        internal static void Write<TFormatter>(HashTree<T>.Node root, int count, ref Writer writer)
            where TFormatter : struct, INinoFormatter<T> =>
            HashTree<T>.Write<TFormatter, BucketEnd>(root, count, ref writer);

        private readonly struct BucketEnd : HashTree<T>.IEnd
        {
            public HashTree<T>.Node EmptyNode => End;
        }

        /// <summary>Hashes the elements once, then builds a tree from their buckets.</summary>
        public static ImmutableHashSet<T> Create(NinoTreeInput<T> items)
        {
            int count = items.Count;
            int[] hashes = ArrayPool<int>.Shared.Rent(count);
            try
            {
                var wire = items.GetStorage(out var decoded);
                ref byte source = ref (wire.IsEmpty ? ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(decoded))
                    : ref MemoryMarshal.GetReference(wire));
                var order = HashTrees.HashItems<T, byte, HashTrees.SetOrder>(ref source, count, hashes);
                if ((order & HashTrees.HashOrder.Ordered) == 0)
                    return SortAndCreateBuckets(items, hashes);

                ReadOnlySpan<int> keys = new(hashes, 0, count);
                return (order & HashTrees.HashOrder.Distinct) != 0
                    ? CreateOrdered(in items, keys)
                    : CreateBuckets(items, keys);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(hashes);
            }
        }

        // Keep the builder's recursive setup out of the hash scan and pool-management frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableHashSet<T> CreateOrdered(in NinoTreeInput<T> items, ReadOnlySpan<int> hashes) =>
            Publish(HashTree<T>.BuildOrdered(items, hashes, End), hashes.Length);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ImmutableHashSet<T> SortAndCreateBuckets(NinoTreeInput<T> items, int[] hashes)
        {
            int count = items.Count;
            var aligned = ImmutableCollections.RentAligned(items);
            try
            {
                var keys = hashes.AsSpan(0, count);
                if (new NinoTreeInput<int>(keys).Decreasing())
                {
                    // Distinct hashes in reverse order need neither a comparison sort nor a collision scan.
                    keys.Reverse();
                    var values = aligned.AsSpan(0, count);
                    values.Reverse();
                    var ordered = new NinoTreeInput<T>(values);
                    return CreateOrdered(in ordered, keys);
                }

                Array.Sort(hashes, aligned, 0, count);
                return CreateBuckets(new NinoTreeInput<T>(aligned.AsSpan(0, count)), hashes.AsSpan(0, count));
            }
            finally
            {
                NinoTreeInput<T>.ReturnRented(aligned);
            }
        }

        private static ImmutableHashSet<T> CreateBuckets(NinoTreeInput<T> items, ReadOnlySpan<int> hashes)
        {
            if (HashTrees.CheckSortedCollisions(hashes, typeof(ImmutableHashSet<T>)))
                return CreateOrdered(in items, hashes);

            var groups = ArrayPool<int>.Shared.Rent(hashes.Length);
            try
            {
                int groupCount = 0;
                ref int firstHash = ref MemoryMarshal.GetReference(hashes);
                for (int start = 0; start < hashes.Length;)
                {
                    groups[groupCount++] = start;
                    int end = start + 1;
                    while (end < hashes.Length && Unsafe.Add(ref firstHash, end) == Unsafe.Add(ref firstHash, start))
                    {
                        T item = items[end];
                        for (int prior = start; prior < end; prior++)
                            if (EqualityComparer<T>.Default.Equals(items[prior], item))
                                ImmutableCollections.DuplicateKey(typeof(ImmutableHashSet<T>));
                        end++;
                    }
                    start = end;
                }

                var root = HashTree<T>.BuildOrdered(items, hashes, End, groups.AsSpan(0, groupCount));
                return Publish(root, hashes.Length);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(groups);
            }
        }

        private static ImmutableHashSet<T> Publish(HashTree<T>.Node root, int count)
        {
            var empty = ViewOf(ImmutableHashSet<T>.Empty);
            var view = new View();
            ObjectTypes.Retype(view, ObjectTypes.TypeOf(ImmutableHashSet<T>.Empty));
            view._equalityComparer = empty._equalityComparer;
            view._count = count;
            view._root = root;
            view._hashBucketEqualityComparer = empty._hashBucketEqualityComparer;
            return Unsafe.As<ImmutableHashSet<T>>(view);
        }
    }
}
