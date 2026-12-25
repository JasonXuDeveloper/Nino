using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif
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
        /// The root of <paramref name="set"/>'s tree, to copy its items out of (<see cref="SortedSetNodes{T}.Items"/>),
        /// or null to copy them with the set's own <c>CopyTo</c> (an unknown layout, or a view of another set). Out of
        /// line, as the copy is: inlined, its checks keep the writer in memory.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object RootOf<T>(SortedSet<T> set) =>
            SortedSetNodes.Layout != 0 && CanFill(set) ? CollectionFields.Root(set) : null;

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
    /// The nodes of <see cref="SortedSet{T}"/> (an internal class) made as <see cref="Nino.Core.Internal.ObjectTypes"/>
    /// makes objects, so a set of items in order is built as its tree directly: the public constructor copies them,
    /// sorts the copy and drops duplicates first. Each layout below declares the node's fields in the order of a known
    /// implementation (.NET, Mono and Unity: Item, Left, Right, a byte color; .NET Framework: IsRed, Item, Left,
    /// Right); the first one a set with known contents reads as built is used, and the public constructor otherwise.
    /// </summary>
    [SuppressMessage("ReSharper", "InconsistentNaming")]
#pragma warning disable CS0649 // laid out only
    internal static class SortedSetNodes
    {
        internal sealed class NodeCore<T>
        {
            public T Item;
            public NodeCore<T> Left;
            public NodeCore<T> Right;
            public byte Color; // red: 1
        }

        internal sealed class NodeFramework<T>
        {
            public bool IsRed;
            public T Item;
            public NodeFramework<T> Left;
            public NodeFramework<T> Right;
        }
#pragma warning restore CS0649

        /// <summary>1 for <see cref="NodeCore{T}"/>, 2 for <see cref="NodeFramework{T}"/>, 0 for neither.</summary>
        public static readonly int Layout = ObjectTypes.Usable && CollectionViews.SortedSet ? Find() : 0;

        /// <summary>
        /// Where the fields of a node are: its item, left and right children, and color (red: 1).
        /// </summary>
        internal sealed class NodeOffsets
        {
            public readonly int Item, Left, Right, Color;

            public NodeOffsets(int item, int left, int right, int color)
            {
                Item = item;
                Left = left;
                Right = right;
                Color = color;
            }
        }

        /// <summary>The offsets of <typeparamref name="T"/>'s node in a layout (1 or 2).</summary>
        public static NodeOffsets Offsets<T>(int layout)
        {
            if (layout == 1)
            {
                var m = new NodeCore<T>();
                return new NodeOffsets(ObjectFields.OffsetOf(m, ref m.Item), ObjectFields.OffsetOf(m, ref m.Left),
                    ObjectFields.OffsetOf(m, ref m.Right), ObjectFields.OffsetOf(m, ref m.Color));
            }

            var f = new NodeFramework<T>();
            return new NodeOffsets(ObjectFields.OffsetOf(f, ref f.Item), ObjectFields.OffsetOf(f, ref f.Left),
                ObjectFields.OffsetOf(f, ref f.Right), ObjectFields.OffsetOf(f, ref f.IsRed));
        }

        private static int Find()
        {
            for (int layout = 1; layout <= 2; layout++)
                if (ObjectTypes.Passes(() => Check(layout)))
                    return layout;
            return 0;
        }

        private static bool Check(int layout)
        {
            // Added in this order, the tree is 2 (black) over 1 and 3 (red) on every implementation. Int fields first
            // (a reference may sit where another layout has an int, never read as one).
            var at = Offsets<int>(layout);
            var root = CollectionFields.Root(new SortedSet<int> { 1, 2, 3 });
            if (ObjectFields.At<int>(root, at.Item) != 2 || ObjectFields.At<byte>(root, at.Color) != 0)
                return false;
            object left = ObjectFields.At<object>(root, at.Left), right = ObjectFields.At<object>(root, at.Right);
            if (left == null || right == null || ObjectFields.At<int>(left, at.Item) != 1 ||
                ObjectFields.At<byte>(left, at.Color) != 1 || ObjectFields.At<int>(right, at.Item) != 3 ||
                ObjectFields.At<byte>(right, at.Color) != 1 || ObjectFields.At<object>(left, at.Left) != null)
                return false;
            var strings = Offsets<string>(layout);
            var stringRoot = CollectionFields.Root(new SortedSet<string>(StringComparer.Ordinal) { "a", "b", "c" });
            if (ObjectFields.At<byte>(stringRoot, strings.Color) != 0 ||
                ObjectFields.At<byte>(ObjectFields.At<object>(stringRoot, strings.Left), strings.Color) != 1 ||
                ObjectFields.At<string>(stringRoot, strings.Item) != "b")
                return false;
            return CheckBuilt(layout);
        }

        /// <summary>The type of <typeparamref name="T"/>'s nodes: the root of a set of one item (added without a comparison).</summary>
        public static IntPtr TypeOfNodes<T>()
        {
            var set = new SortedSet<T>();
            set.Add(default);
            return ObjectTypes.TypeOf(CollectionFields.Root(set));
        }

        /// <summary>
        /// Builds a red-black tree from a nonempty, strictly ordered run.
        /// </summary>
        public static object Build<T>(NinoTreeInput<T> items, int layout, IntPtr type)
        {
            // Only the deepest level is red. Every root-to-leaf path crosses equally many black nodes.
            int red = 0;
            for (int n = items.Count; n > 1; n >>= 1)
                red++;
            var wire = items.GetStorage(out var decoded);
            ref T first = ref (wire.IsEmpty
                ? ref MemoryMarshal.GetReference(decoded)
                : ref Unsafe.As<byte, T>(ref MemoryMarshal.GetReference(wire)));
            return Make(ref first, items.Count, red == 0 ? -1 : red, layout, type);
        }

        // Each subtree owns exactly count validated items. The pivot and both child ranges stay
        // within that run, so the recursion needs neither a span slice nor a checked byte offset.
        private static object Make<T>(ref T first, int count, int red, int layout, IntPtr type)
        {
            int leftCount = (count - 1) >> 1;
            int rightCount = count - leftCount - 1;
            ref T pivot = ref Unsafe.Add(ref first, leftCount);
            object left = leftCount == 0 ? null : leftCount == 1
                ? NewNode(ref first, null, null, red == 1, layout, type)
                : Make(ref first, leftCount, red - 1, layout, type);
            object right = rightCount == 0 ? null : rightCount == 1
                ? NewNode(ref Unsafe.Add(ref pivot, 1), null, null, red == 1, layout, type)
                : Make(ref Unsafe.Add(ref pivot, 1), rightCount, red - 1, layout, type);
            return NewNode(ref pivot, left, right, red == 0, layout, type);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object NewNode<T>(ref T source, object left, object right, bool red, int layout, IntPtr type)
        {
            // A wire run may start at an odd offset. Only decoded storage can hold references.
            T item = RuntimeHelpers.IsReferenceOrContainsReferences<T>()
                ? source
                : NinoUnsafe.Read<T>(ref Unsafe.As<T, byte>(ref source));
            object node = layout == 1
                ? new NodeCore<T>
                {
                    Item = item,
                    Left = Unsafe.As<NodeCore<T>>(left),
                    Right = Unsafe.As<NodeCore<T>>(right),
                    Color = red ? (byte)1 : (byte)0
                }
                : new NodeFramework<T>
                {
                    Item = item,
                    Left = Unsafe.As<NodeFramework<T>>(left),
                    Right = Unsafe.As<NodeFramework<T>>(right),
                    IsRed = red
                };
            ObjectTypes.Retype(node, type);
            return node;
        }

        /// <summary>Built as Nino builds it, a set works through its public API: lookups, order, adds and removes.</summary>
        private static bool CheckBuilt(int layout)
        {
            var items = ObjectTypes.ProbeNames("s", 10, 40, invariant: true);
            var set = new SortedSet<string>(StringComparer.Ordinal);
            CollectionFields.Root(set) = Build(new NinoTreeInput<string>(items), layout,
                TypeOfNodes<string>());
            CollectionFields.Count(set) = items.Length;
            CollectionFields.Version(set)++;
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

    /// <summary>
    /// The nodes of <see cref="SortedSet{T}"/> for one <typeparamref name="T"/> in the layout
    /// <see cref="SortedSetNodes"/> found. Read only once that is known: the check builds sets of its own through
    /// <see cref="SortedSetNodes.Build{T}"/>, which keeps nothing.
    /// </summary>
    internal static class SortedSetNodes<T>
    {
        private static readonly SortedSetNodes.NodeOffsets At =
            SortedSetNodes.Layout != 0 ? SortedSetNodes.Offsets<T>(SortedSetNodes.Layout) : null;
        private static readonly IntPtr Type = SortedSetNodes.Layout != 0 ? SortedSetNodes.TypeOfNodes<T>() : IntPtr.Zero;

        /// <summary>The root of the red-black tree of the ordered items.</summary>
        public static object Build(NinoTreeInput<T> items) =>
            SortedSetNodes.Build(items, SortedSetNodes.Layout, Type);

        /// <summary>
        /// The items under <paramref name="root"/> in order, walked into the chunks of a gather
        /// (<see cref="NinoGather"/>) by the one walk of every tree (<see cref="NinoTreeWalk"/>) through the node
        /// fields, where the set's enumerator keeps a stack of nodes and checks the version per item.
        /// </summary>
        public static NinoTreeItems<T> Items(object root) => new(root, null, At.Left, At.Right, At.Item);
    }
}
