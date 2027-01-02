using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// What a composite of items (a <c>KeyValuePair</c>, a value tuple of two to seven items, a dictionary's entry) does
    /// on a run, composed from its items at their offsets in it (-1: not known on this runtime, and the composite goes
    /// value by value), never by a rule of the composite's own (#355):
    /// <list type="bullet">
    /// <item>the cursor form: every item a string or an item the item loops move beside one
    /// (<see cref="NinoCursor.Item{T,TFormatter}"/>), a string among them: the composite is the one chain of items every composite
    /// is (<see cref="NinoItemAt{TMember,TItem,TNext}"/>, a generated flat type's too), each item at its offset
    /// (<see cref="NinoOffset"/>, data: an accessor generic over the composite would be code shared over a class item),
    /// moved by the item loops (<see cref="NinoItemRuns"/>), one call per run. Each item's bottom item is picked once
    /// per run by JIT-time constants (a string by its formatter's type, a slot's value, a value read as one), outside the
    /// loop: a pair in static methods (<see cref="Write{TA,TB,TFormatterA,TFormatterB}"/>), which code shared over a
    /// class inlines whole, a composite of three items or more through a plan of its items
    /// (<see cref="NinoItemPlan{T,TFormatter,TNext}"/> ... <see cref="NinoItemPlanEnd"/>, <see cref="Write{T,TFormatter,TNext}(NinoRun, NinoItemPlan{T,TFormatter,TNext}, ref Writer)"/>),
    /// one call per node and run where code is shared over a class: the one place items are picked twice;</item>
    /// <item>the run loop of one item, the other its key (<see cref="NinoRun.Key"/>): a composite of two items whose
    /// second has a loop that takes keys (a polymorphic base, a <c>Tuple</c>, a composite in the cursor form), the first
    /// moved by that loop (<see cref="RunLoop{TA,TB,TFormatterA,TFormatterB}"/>,
    /// <see cref="ReadLoop{TA,TFormatterA,TFormatterB}"/>); where only the first has one, a run read or written from its
    /// second pair on is that loop's with the second item of the pair in front as the key
    /// (<see cref="WriteShifted{TA,TB,TFormatterA,TFormatterB}"/>);</item>
    /// <item>pair by pair, each item through its own formatter, both bound once for the run
    /// (<see cref="WriteMixed{TA,TB,TFormatterA,TFormatterB,TOffsets}"/>): any other composite of two items with a flat
    /// class, a nullable value or a first item that has a loop (<see cref="Mixed{TA,TB,TFormatterA,TFormatterB}"/>). The
    /// form above with the items the other way round is taken from here, as whether it pays depends on the run's
    /// length; a run too short for any loop is moved where it stands
    /// (<see cref="TryWriteRun{TA,TB,TFormatterA,TFormatterB,TStorage}"/>).</item>
    /// </list>
    /// Recycling is composed item by item through <see cref="NinoRecycler"/> by each composite.
    /// </summary>
    internal static partial class NinoItems
    {
        /// <summary>
        /// Whether pairs of the items are moved by the item loops: one item a string, the other a string or a
        /// <see cref="NinoCursor.Item{T,TFormatter}"/> (pairs of raw values and blocks are blocks). A JIT-time
        /// constant, each item asked once on the path a constant takes: every inlinee counts against the budget of the
        /// generated body a dictionary's write is inlined into. Of the classes only strings are items: said by the
        /// item's type, so that code shared over a class compiles none of the pair kernels for a list or a tuple.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Pair<TA, TB, TFormatterA, TFormatterB>()
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            NinoCursor.FormatterItem<TA, TFormatterA>()
                ? NinoCursor.Item<TB, TFormatterB>()
                : NinoCursor.FormatterItem<TB, TFormatterB>() && NinoCursor.Item<TA, TFormatterA>();

        /// <summary><see cref="Pair{TA,TB,TFormatterA,TFormatterB}"/> of items whose offsets are known: a pair's
        /// <see cref="INinoFormatter.HasCursorRun"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Cursor<TA, TB, TFormatterA, TFormatterB>(int a, int b)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            Pair<TA, TB, TFormatterA, TFormatterB>() && a >= 0 && b >= 0;

        /// <summary>
        /// Writes the pairs of <paramref name="run"/> (not empty; the count is the caller's), <typeparamref name="TA"/>
        /// at <paramref name="a"/> bytes into each element and <typeparamref name="TB"/> at <paramref name="b"/>
        /// (<see cref="Pair{TA,TB,TFormatterA,TFormatterB}"/>): the chain of the two items, each picked here by JIT-time
        /// constants in static methods, which code shared over a class item inlines whole.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<TA, TB, TFormatterA, TFormatterB>(scoped in NinoRun run, int a, int b, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            WriteFirst<TA, TB, TFormatterA, TFormatterB>(run, a, b, false, ref writer);

        // keyed, a constant: the run has a key in front of each pair.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteFirst<TA, TB, TFormatterA, TFormatterB>(scoped in NinoRun run, int a, int b, bool keyed,
            ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            if (NinoCursor.FormatterItem<TFormatterA>())
                WriteSecond<TFormatterA, TB, TFormatterB>(run, a, b, keyed, ref writer);
            else
                WriteSecond<NinoScalarCursor<TA, TFormatterA>, TB, TFormatterB>(run, a, b, keyed, ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteSecond<TItemA, TB, TFormatterB>(scoped in NinoRun run, int a, int b, bool keyed,
            ref Writer writer)
            where TItemA : struct, INinoItem
            where TFormatterB : struct, INinoFormatter<TB>
        {
            if (NinoCursor.FormatterItem<TFormatterB>())
                WritePair<TItemA, TFormatterB>(run, a, b, keyed, ref writer);
            else
                WritePair<TItemA, NinoScalarCursor<TB, TFormatterB>>(run, a, b, keyed, ref writer);
        }

        /// <summary>Writes a pair's chain over the run rebased to its first item. The run kernel is called from here
        /// without keys, not through <see cref="NinoItemPlanEnd"/>: one level further down the rebased run went through
        /// the stack, 2 to 9 cycles for an array of one to four pairs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WritePair<TItemA, TItemB>(scoped in NinoRun run, int a, int b, bool keyed, ref Writer writer)
            where TItemA : struct, INinoItem
            where TItemB : struct, INinoItem
        {
            var pair = From<TItemA, TItemB>(b - a);
            if (keyed)
                default(NinoKeyedPlanEnd).Write(run.Items(a, run.Key - (a << 8)), pair, ref writer);
            else
            {
                NinoRun items = run.Items(a);
                NinoItemRuns.Write(items, pair, ref writer);
            }
        }

        /// <summary>As <see cref="Write{TA,TB,TFormatterA,TFormatterB}"/>, the entries of a dictionary (some may be
        /// free), into <paramref name="free"/>; returns what is left of it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<byte> WriteEntries<TA, TB, TFormatterA, TFormatterB>(scoped in NinoRun run, int a, int b,
            Span<byte> free, NinoArrayBufferWriter owner, bool inline)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            if (NinoCursor.FormatterItem<TFormatterA>())
                return EntriesSecond<TFormatterA, TB, TFormatterB>(run, a, b, free, owner, inline);
            return EntriesSecond<NinoScalarCursor<TA, TFormatterA>, TB, TFormatterB>(run, a, b, free, owner, inline);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Span<byte> EntriesSecond<TItemA, TB, TFormatterB>(scoped in NinoRun run, int a, int b,
            Span<byte> free, NinoArrayBufferWriter owner, bool inline)
            where TItemA : struct, INinoItem
            where TFormatterB : struct, INinoFormatter<TB>
        {
            NinoRun items = run.Items(a);
            if (NinoCursor.FormatterItem<TFormatterB>())
                return NinoItemRuns.Write(items, From<TItemA, TFormatterB>(b - a), free, owner, inline);
            return NinoItemRuns.Write(items, From<TItemA, NinoScalarCursor<TB, TFormatterB>>(b - a), free, owner, inline);
        }

        /// <summary>
        /// As <see cref="Write{TA,TB,TFormatterA,TFormatterB}"/>, the read: the pairs of <paramref name="run"/> from
        /// the data at <paramref name="data"/> (<paramref name="end"/> bytes), each handed to <paramref name="store"/>
        /// (in place or into fresh dictionary entries), after its key where the run is <paramref name="keyed"/> (a
        /// constant; in place only); returns the bytes read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read<TA, TB, TFormatterA, TFormatterB, TStore>(scoped in NinoRun run, int a, int b,
            ref byte data, int end, TStore store, bool keyed = false)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TStore : struct, INinoRunStore
        {
            if (NinoCursor.FormatterItem<TFormatterA>())
                return ReadSecond<TFormatterA, TB, TFormatterB, TStore>(run, a, b, ref data, end, store, keyed);

            // A fresh dictionary has already passed Pair: a scalar key implies a formatter value.
            // A mixed in-place run can instead have two scalars.
            if (typeof(TStore) == typeof(NinoItemRuns.FreshEntries))
                return ReadPair<NinoScalarCursor<TA, TFormatterA>, TFormatterB, TStore>(
                    run, a, b, ref data, end, store);
            return ReadSecond<NinoScalarCursor<TA, TFormatterA>, TB, TFormatterB, TStore>(
                run, a, b, ref data, end, store, keyed);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadSecond<TItemA, TB, TFormatterB, TStore>(scoped in NinoRun run, int a, int b, ref byte data,
            int end, TStore store, bool keyed)
            where TItemA : struct, INinoItem
            where TFormatterB : struct, INinoFormatter<TB>
            where TStore : struct, INinoRunStore
        {
            return NinoCursor.FormatterItem<TFormatterB>()
                ? ReadPair<TItemA, TFormatterB, TStore>(run, a, b, ref data, end, store, keyed)
                : ReadPair<TItemA, NinoScalarCursor<TB, TFormatterB>, TStore>(run, a, b, ref data, end, store, keyed);
        }

        /// <summary>Reads a pair's chain over the run rebased to its first item.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadPair<TItemA, TItemB, TStore>(scoped in NinoRun run, int a, int b, ref byte data, int end,
            TStore store, bool keyed = false)
            where TItemA : struct, INinoItem
            where TItemB : struct, INinoItem
            where TStore : struct, INinoRunStore
        {
            var pairItems = From<TItemA, TItemB>(b - a);
            if (keyed)
                return default(NinoKeyedPlanEnd).Read(run.Items(a, run.Key - (a << 8)), pairItems, ref data, end);
            var items = run.Items(a);
            return NinoItemRuns.ReadInPlace(items, ref pairItems, ref data, end, store);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadGuardedPairs<TValue, TItem>(Dictionary<string, TValue> dictionary,
            int count, ref byte data, int end) where TItem : struct, INinoItem
        {
            var pair = default(NinoItemAt<NinoStringTables.StringPair<TValue>.KeyMember, StringFormatter,
                NinoItemAt<NinoStringTables.StringPair<TValue>.ValueMember, TItem>>);
            return NinoItemRuns.ReadEach(pair, count, ref data, end,
                new NinoStringTables.GuardedPairAdds<TValue>(dictionary), default(NinoStringTables.StringPair<TValue>));
        }

        /// <summary>The chain of a pair over a run rebased to its first item: <typeparamref name="TItemA"/> at the
        /// element's start, then <typeparamref name="TItemB"/> <paramref name="b"/> bytes from it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static NinoItemFirst<TItemA, NinoItemAt<NinoOffset, TItemB>> From<TItemA, TItemB>(int b)
            where TItemA : struct, INinoItem
            where TItemB : struct, INinoItem =>
            new(new(new NinoOffset(b)));

        /// <summary>As <see cref="Read{TA,TB,TFormatterA,TFormatterB,TStore}"/>, each pair read in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read<TA, TB, TFormatterA, TFormatterB>(scoped in NinoRun run, int a, int b, ref byte data,
            int end)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            Read<TA, TB, TFormatterA, TFormatterB, NinoItemRuns.InPlace>(run, a, b, ref data, end, default);

        /// <summary>
        /// Writes the composites of <paramref name="run"/> (not empty; the count is the caller's), each the chain its
        /// <paramref name="plan"/> picks (<see cref="NinoItemPlan{T,TFormatter,TNext}"/>, its last item first):
        /// <see cref="INinoFormatter.WriteRun"/> of a value tuple of three items or more.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write<T, TFormatter, TNext>(scoped in NinoRun run, NinoItemPlan<T, TFormatter, TNext> plan,
            ref Writer writer)
            where TFormatter : struct, INinoFormatter<T>
            where TNext : struct, INinoItemPlan =>
            plan.WriteLast(run, ref writer);

        /// <summary>As <see cref="Write{T,TFormatter,TNext}(NinoRun, NinoItemPlan{T,TFormatter,TNext}, ref Writer)"/>, the read in place: <see cref="INinoFormatter.ReadCursorRun"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Read<T, TFormatter, TNext>(scoped in NinoRun run, NinoItemPlan<T, TFormatter, TNext> plan,
            ref byte data, int end)
            where TFormatter : struct, INinoFormatter<T>
            where TNext : struct, INinoItemPlan =>
            plan.ReadLast(run, ref data, end);
    }
}
