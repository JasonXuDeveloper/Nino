using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

// Nino.Immutable uses the same checked wire runs and runtime layout probes as the mutable trees.

namespace Nino.Core.Internal
{
    /// <summary>
    /// <see cref="SortedSet{T}"/> trees built in one pass: the set's constructor sorts the elements (found in order,
    /// as Nino writes them), drops duplicates and builds a balanced tree from the array, where Add would insert and
    /// rebalance per element. Its nodes do not point back to the set, so the tree is moved into the set being read
    /// (<see cref="CollectionFields"/>; also the set under a <see cref="SortedDictionary{TKey,TValue}"/>).
    /// </summary>
    internal static class SortedSetTrees
    {
        /// <summary>
        /// Whether <see cref="Fill{T}"/> applies to <paramref name="set"/>: its layout was checked, and it is not a
        /// view of another set (<see cref="SortedSet{T}.GetViewBetween"/>, a type of the runtime's own).
        /// </summary>
        public static bool CanFill<T>(SortedSet<T> set) =>
            CollectionViews.SortedSet && (set.GetType() == typeof(SortedSet<T>) ||
                                          set.GetType().Assembly != typeof(SortedSet<T>).Assembly);

        /// <summary>
        /// Fills the empty <paramref name="set"/> with <c>items[0..count)</c>; returns how many it holds (fewer when
        /// some were the same under its comparer).
        /// </summary>
        public static int Fill<T>(SortedSet<T> set, T[] items, int count, bool? ordered = null)
        {
            if (SortedSetNodes.Layout != 0 && count != 0)
            {
                var comparer = set.Comparer;
                bool inOrder = ordered ?? new NinoTreeInput<T>(items.AsSpan(0, count)).Increasing(comparer);
                if (!inOrder)
                {
                    // Out of order (another comparer wrote them): sorted here, as the set's constructor would sort a
                    // copy. None is dropped, so a caller that reads the items again still sees every one twice that
                    // was (a dictionary's repeated key is invalid data).
                    Array.Sort(items, 0, count, comparer);
                    inOrder = new NinoTreeInput<T>(items.AsSpan(0, count)).Increasing(comparer);
                }

                if (inOrder)
                {
                    // In order and none twice (as Nino writes them): the tree is built from them as they are.
                    Publish(set, new NinoTreeInput<T>(items.AsSpan(0, count)));
                    return count;
                }
            }

            // Some twice, or nodes of an unknown layout: the set's constructor drops the repeats.
            var built = new SortedSet<T>(new RentedItems<T>(items, count), set.Comparer);
            CollectionFields.Root(set) = CollectionFields.Root(built);
            CollectionFields.Count(set) = built.Count;
            CollectionFields.Version(set)++;
            return built.Count;
        }

        /// <summary>Publishes a complete tree from a validated run in the set's comparer order.</summary>
        public static void Publish<T>(SortedSet<T> set, NinoTreeInput<T> items)
        {
            CollectionFields.Root(set) = SortedSetNodes<T>.Build(items);
            CollectionFields.Count(set) = items.Count;
            CollectionFields.Version(set)++;
        }

        /// <summary>
        /// Whether <paramref name="count"/> keys, <paramref name="stride"/> bytes apart, are strictly ascending. Typed by
        /// the key alone, so that code shared over class values still inlines the default comparison.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool InOrder<TKey, TOrder>(ref TKey first, nint stride, int count, IComparer<TKey> comparer)
            where TOrder : struct
        {
            // By offset, not by cursor: a cursor bumped around the comparer's call was kept on the stack.
            for (nint at = 0, last = (count - 1) * stride; at < last; at += stride)
            {
                TKey previous = Unsafe.AddByteOffset(ref first, at);
                TKey current = Unsafe.AddByteOffset(ref first, at + stride);
                int order = typeof(TOrder) == typeof(DefaultOrder)
                    ? Comparer<TKey>.Default.Compare(previous, current)
                    : comparer.Compare(previous, current);
                if (order >= 0)
                    return false;
            }
            return true;
        }
    }

    // The order a check compares in, as a type argument: the default comparer's, inlined, or the passed comparer's.
    internal readonly struct DefaultOrder { }
    internal readonly struct CustomOrder { }

    /// <summary>
    /// The nodes of <see cref="SortedSet{T}"/> (an internal class) made as <see cref="ObjectTypes"/> makes objects, so a
    /// set of items in order is built as its tree directly: the public constructor copies them, sorts the copy and drops
    /// duplicates first. Used where sets with known contents read, and work once built, as if their nodes were
    /// <see cref="Node{T}"/> (.NET's, Mono's and Unity's), the public API otherwise.
    /// </summary>
    internal static class SortedSetNodes
    {
#pragma warning disable CS0649 // laid out only
        internal sealed class Node<T>
        {
            public T Item;
            public Node<T> Left;
            public Node<T> Right;
            public byte Color; // red: 1
        }
#pragma warning restore CS0649

        /// <summary>1 where the nodes are laid out as <see cref="Node{T}"/>, else 0.</summary>
        public static readonly int Layout =
            ObjectTypes.Usable && CollectionViews.SortedSet && ObjectTypes.Passes(Check) ? 1 : 0;

        private static bool Check()
        {
            // Added in this order, the tree is 2 (black) over 1 and 3 (red) on every implementation. Int fields first
            // (a reference may sit where another layout has an int, never read as one).
            var root = Unsafe.As<Node<int>>(CollectionFields.Root(new SortedSet<int> { 1, 2, 3 }));
            if (root.Item != 2 || root.Color != 0)
                return false;
            Node<int> left = root.Left, right = root.Right;
            if (left == null || right == null || left.Item != 1 || left.Color != 1 || right.Item != 3 ||
                right.Color != 1 || left.Left != null)
                return false;
            var strings = Unsafe.As<Node<string>>(
                CollectionFields.Root(new SortedSet<string>(StringComparer.Ordinal) { "a", "b", "c" }));
            return strings.Color == 0 && strings.Left.Color == 1 && strings.Item == "b" && CheckBuilt();
        }

        /// <summary>Built as Nino builds it, a set works through its public API: lookups, order, adds and removes.</summary>
        private static bool CheckBuilt()
        {
            var items = ObjectTypes.ProbeNames("s", 10, 40, invariant: true);
            var set = new SortedSet<string>(StringComparer.Ordinal);
            SortedSetTrees.Publish(set, new NinoTreeInput<string>(items));
            if (!ObjectTypes.MatchesOrder<string>(set, items) || set.Min != "s10" || set.Max != "s49" || !set.Contains("s33") || set.Contains("s50") ||
                set.GetViewBetween("s20", "s29").Count != 10)
                return false;
            for (int i = 0; i < 40; i += 2)
                set.Remove(items[i]);
            for (int i = 50; i < 70; i++)
                set.Add("s" + i.ToString(CultureInfo.InvariantCulture));
            int at = 0;
            string previous = null;
            foreach (var item in set)
            {
                if (previous != null && string.CompareOrdinal(previous, item) >= 0)
                    return false;
                previous = item;
                at++;
            }

            return at == 40 && set.Count == 40 && set.Min == "s11" && set.Max == "s69" && !set.Contains("s10") &&
                   set.Contains("s49");
        }
    }

    /// <summary>The trees of <see cref="SortedSet{T}"/> for one <typeparamref name="T"/>: written by
    /// <see cref="NinoTreeWalk"/> from this description of their nodes, and built. For
    /// <see cref="SortedSetNodes.Layout"/> and its check only.</summary>
    internal readonly struct SortedSetNodes<T> : INinoTreeNodes
    {
        private static readonly SortedSetNodes.Node<T> Sample = new();
        private static readonly NinoTreeOffsets Fields = new(ObjectFields.OffsetOf(Sample, ref Sample.Left),
            ObjectFields.OffsetOf(Sample, ref Sample.Right), ObjectFields.OffsetOf(Sample, ref Sample.Item),
            ObjectFields.OffsetOf(Sample, ref Sample.Item));

        // The nodes' type: that of the root of a set of one item (added without a comparison).
        private static readonly IntPtr Type = CollectionViews.SortedSet
            ? ObjectTypes.TypeOf(CollectionFields.Root(new SortedSet<T> { default }))
            : IntPtr.Zero;

        public object EmptyNode => null;
        public NinoTreeOffsets Offsets => Fields;

        /// <summary>The root of the red-black tree of a nonempty, strictly ordered run.</summary>
        public static object Build(NinoTreeInput<T> items)
        {
            // Only the deepest level is red. Every root-to-leaf path crosses equally many black nodes.
            int red = 0;
            for (int n = items.Count; n > 1; n >>= 1)
                red++;
            var wire = items.GetStorage(out var decoded);
            ref T first = ref (wire.IsEmpty
                ? ref MemoryMarshal.GetReference(decoded)
                : ref Unsafe.As<byte, T>(ref MemoryMarshal.GetReference(wire)));
            return Make(ref first, items.Count, red == 0 ? -1 : red, Type);
        }

        // Each subtree owns exactly count validated items. The pivot and both child ranges stay
        // within that run, so the recursion needs neither a span slice nor a checked byte offset.
        private static SortedSetNodes.Node<T> Make(ref T first, int count, int red, IntPtr type)
        {
            int leftCount = (count - 1) >> 1;
            int rightCount = count - leftCount - 1;
            ref T pivot = ref Unsafe.Add(ref first, leftCount);
            var left = leftCount == 0 ? null : leftCount == 1
                ? NewNode(ref first, null, null, red == 1, type)
                : Make(ref first, leftCount, red - 1, type);
            var right = rightCount == 0 ? null : rightCount == 1
                ? NewNode(ref Unsafe.Add(ref pivot, 1), null, null, red == 1, type)
                : Make(ref Unsafe.Add(ref pivot, 1), rightCount, red - 1, type);
            return NewNode(ref pivot, left, right, red == 0, type);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static SortedSetNodes.Node<T> NewNode(ref T source, SortedSetNodes.Node<T> left,
            SortedSetNodes.Node<T> right, bool red, IntPtr type)
        {
            var node = new SortedSetNodes.Node<T>
            {
                // A wire run may start at an odd offset. Only decoded storage can hold references.
                Item = RuntimeHelpers.IsReferenceOrContainsReferences<T>()
                    ? source
                    : NinoUnsafe.Read<T>(ref Unsafe.As<T, byte>(ref source)),
                Left = left,
                Right = right,
                Color = red ? (byte)1 : (byte)0
            };
            ObjectTypes.Retype(node, type);
            return node;
        }
    }
}
