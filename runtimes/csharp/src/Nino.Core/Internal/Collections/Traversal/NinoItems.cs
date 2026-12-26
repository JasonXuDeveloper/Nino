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
    /// <item>the cursor form: every item a string or an item the run kernels move beside one
    /// (<see cref="NinoCursor.Item{T,TFormatter}"/>), a string among them: the composite is the one chain of items every composite
    /// is (<see cref="NinoItemAt{TMember,TItem,TNext}"/>, a generated flat type's too), each item at its offset
    /// (<see cref="NinoOffset"/>, data: an accessor generic over the composite would be code shared over a class item),
    /// moved by the run kernels (<see cref="NinoStringRuns"/>), one call per run. Each item's bottom item is picked once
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
    /// (<see cref="WriteShifted{TA,TB,TFormatterA,TFormatterB}"/>).</item>
    /// </list>
    /// Recycling is composed item by item through <see cref="NinoRecycler"/> by each composite.
    /// </summary>
    internal static class NinoItems
    {
        /// <summary>
        /// Whether pairs of the items are moved by the run kernels: one item a string, the other a string or a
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
                NinoStringRuns.Write(items, pair, ref writer);
            }
        }

        /// <summary>
        /// As <see cref="Write{TA,TB,TFormatterA,TFormatterB}"/>, into the <paramref name="available"/> bytes at
        /// <paramref name="destination"/> alone (<see cref="NinoStringRuns.WriteFree{TItem}"/>): the bytes left (low
        /// half) and the pairs left (high half, 0 when every one fit). For a top layer out of line that takes the free
        /// space and gives back the bytes written in registers, never a writer through memory (a dictionary's entries).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong WriteFree<TA, TB, TFormatterA, TFormatterB>(scoped in NinoRun run, int a, int b,
            ref byte destination, int available)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            if (typeof(TFormatterA) == typeof(StringFormatter) && typeof(TFormatterB) == typeof(StringFormatter))
                return NinoStringRuns.WriteFree(run, default(NinoItemAt<StringMapKey, StringFormatter,
                    NinoItemAt<StringMapValue, StringFormatter>>), ref destination, available,
                    Unsafe.SizeOf<CollectionFields.MapEntry<string, string>>());

            return NinoCursor.FormatterItem<TFormatterA>()
                ? FreeSecond<TFormatterA, TB, TFormatterB>(run, a, b, ref destination, available)
                : FreeSecond<NinoScalarCursor<TA, TFormatterA>, TB, TFormatterB>(
                    run, a, b, ref destination, available);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong FreeSecond<TItemA, TB, TFormatterB>(scoped in NinoRun run, int a, int b,
            ref byte destination, int available)
            where TItemA : struct, INinoItem
            where TFormatterB : struct, INinoFormatter<TB>
        {
            NinoRun items = run.Items(a);
            return NinoCursor.FormatterItem<TFormatterB>()
                ? NinoStringRuns.WriteFree(items, From<TItemA, TFormatterB>(b - a), ref destination, available)
                : NinoStringRuns.WriteFree(items, From<TItemA, NinoScalarCursor<TB, TFormatterB>>(b - a),
                    ref destination, available);
        }

        private readonly struct StringMapKey : INinoMember
        {
            public int Size => IntPtr.Size;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Ref(ref byte item) =>
                ref Unsafe.As<string, byte>(ref Unsafe.As<byte, CollectionFields.MapEntry<string, string>>(ref item).Key);
        }

        private readonly struct StringMapValue : INinoMember
        {
            public int Size => IntPtr.Size;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ref byte Ref(ref byte item) =>
                ref Unsafe.As<string, byte>(ref Unsafe.As<byte, CollectionFields.MapEntry<string, string>>(ref item).Value);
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
            if (typeof(TStore) == typeof(NinoStringRuns.FreshEntries))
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
            return NinoStringRuns.ReadInPlace(items, ref pairItems, ref data, end, store);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadGuardedPairs<TValue, TItem>(Dictionary<string, TValue> dictionary,
            int count, ref byte data, int end) where TItem : struct, INinoItem
        {
            // The cursor loop uses its own typed scratch pair. This run only supplies the count.
            var run = new NinoRun(ref data, count, 0, NinoRun.NoKey, NinoRun.AllInUse);
            var pair = default(NinoItemAt<NinoStringRuns.StringPair<TValue>.KeyMember, StringFormatter,
                NinoItemAt<NinoStringRuns.StringPair<TValue>.ValueMember, TItem>>);
            return NinoStringRuns.Read(run, pair, ref data, end, new NinoStringRuns.GuardedPairAdds<TValue>(dictionary),
                default(NinoStringRuns.StringPair<TValue>));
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
            Read<TA, TB, TFormatterA, TFormatterB, NinoStringRuns.InPlace>(run, a, b, ref data, end, default);

        /// <summary>
        /// Writes the composites of <paramref name="run"/> (not empty; the count is the caller's), each the chain its
        /// <paramref name="plan"/> picks (<see cref="NinoItemPlan{T,TFormatter,TNext}"/>, its last item first):
        /// <see cref="INinoFormatter.WriteCursorRun"/> of a value tuple of three items or more.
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

        /// <summary>
        /// Whether <see cref="INinoFormatter.WriteRun"/> of <typeparamref name="T"/>'s formatter takes a key in front of
        /// each value as one more item of the value's chain: a tuple's (<see cref="INinoKeyedRuns"/>) and that of a
        /// composite in the cursor form. A JIT-time constant, false for a value without references before any field is
        /// read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TakesKeys<T, TFormatter>() where TFormatter : struct, INinoFormatter<T> =>
            typeof(T).IsValueType
                ? RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoKind<TFormatter>.Cursor
                : NinoKind<TFormatter>.KeyItemRuns;

        /// <summary>
        /// Whether a run of composites of two items is written in one loop (<see cref="INinoFormatter.HasRunLoop"/>):
        /// the second item supports a keyed run loop, and the first is written by that loop
        /// (<see cref="NinoRuns.KeyOf{TKey,TKeyFormatter}"/>). A JIT-time constant where the offsets are.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool RunLoop<TA, TB, TFormatterA, TFormatterB>(int a, int b)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            (typeof(TB).IsValueType ? TakesKeys<TB, TFormatterB>() : NinoKind<TFormatterB>.KeyedRuns) &&
            NinoRuns.KeyOf<TA, TFormatterA>() != NinoRun.NoKey && a >= 0 && b >= 0;

        /// <summary>
        /// Writes a run of composites of two items (the count is the caller's): in the cursor form, a run with a key in
        /// front of each, the key one more item of the chain (without keys the form has <see cref="Write{TA,TB,TFormatterA,TFormatterB}"/>,
        /// a method of its own: in one that takes both, a process that wrote dictionaries first got the other loop
        /// compiled as cold code, 40 % more cycles for an array of 1,000 tuples); else by
        /// <see cref="WriteRunLoop{TA,TB,TFormatterA,TFormatterB}"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<TA, TB, TFormatterA, TFormatterB>(NinoRun run, int a, int b, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            if (Cursor<TA, TB, TFormatterA, TFormatterB>(a, b))
                WriteFirst<TA, TB, TFormatterA, TFormatterB>(run, a, b, true, ref writer);
            else
                WriteRunLoop<TA, TB, TFormatterA, TFormatterB>(run, a, b, ref writer);
        }

        /// <summary>
        /// Writes a run of composites of two items that have the <see cref="RunLoop{TA,TB,TFormatterA,TFormatterB}"/>:
        /// the second item's loop over the run of the second items (<see cref="NinoRun.Items"/>), each written after its
        /// first. What a dictionary's entries call, which never have a key of their own in front.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRunLoop<TA, TB, TFormatterA, TFormatterB>(NinoRun run, int a, int b, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            default(TFormatterB).WriteRun(run.Items(b, NinoRuns.KeyOf<TA, TFormatterA>() + ((a - b) << 8)), ref writer);

        private static class Nullables<T>
        {
            public static readonly bool Is = Nullable.GetUnderlyingType(typeof(T)) != null;
        }

        /// <summary>Whether a pair needs the reader or writer while composing its two items.</summary>
        internal static class Mixed<TA, TB, TFormatterA, TFormatterB>
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            public static bool Supported
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => !Pair<TA, TB, TFormatterA, TFormatterB>() &&
                       (NinoKind<TFormatterA>.Flat || NinoKind<TFormatterB>.Flat ||
                        !typeof(TA).IsValueType && (NinoKind<TFormatterA>.ReadRuns || NinoKind<TFormatterA>.Runs) ||
                        typeof(TA).IsValueType && Nullables<TA>.Is || typeof(TB).IsValueType && Nullables<TB>.Is);
            }

            /// <summary>The second item is a class the run kernels move as an item, the first an item beside it.</summary>
            public static bool InlineSealedValue
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => !typeof(TB).IsValueType && NinoKind<TFormatterB>.SealedRunItem &&
                       NinoCursor.Item<TA, TFormatterA>();
            }
        }

        /// <summary>Writes pairs in wire order with each formatter bound once for the run.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteMixed<TA, TB, TFormatterA, TFormatterB, TOffsets>(in NinoRun run, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TOffsets : struct, INinoPairOffsets
        {
            int first = default(TOffsets).First, second = default(TOffsets).Second;
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<TA>() &&
                !RuntimeHelpers.IsReferenceOrContainsReferences<TB>() &&
                NinoCursor.Item<TA, TFormatterA>() && NinoCursor.Item<TB, TFormatterB>())
            {
                Write<TA, TB, TFormatterA, TFormatterB>(run, first, second, ref writer);
                return;
            }

            int valueOffset = second - first;
            if (Mixed<TA, TB, TFormatterA, TFormatterB>.InlineSealedValue && writer.Depth < NinoDepth.Inline)
            {
                var items = run.Items(first);
                if (NinoCursor.FormatterItem<TFormatterA>())
                    NinoStringRuns.Write(items, From<TFormatterA, TFormatterB>(valueOffset), ref writer);
                else
                    NinoStringRuns.Write(items, From<NinoScalarCursor<TA, TFormatterA>, TFormatterB>(valueOffset),
                        ref writer);
                return;
            }

            WriteEach<TA, TB, TFormatterA, TFormatterB>(run, first, second, ref writer);
        }

        /// <summary>
        /// Writes the pairs of <paramref name="run"/> one by one, each item through its own formatter bound in this
        /// loop: through the pair's formatter, an entry holding a class was copied and passed down two indirect calls.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteEach<TA, TB, TFormatterA, TFormatterB>(scoped in NinoRun run, int a, int b,
            ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            ref byte key = ref Unsafe.Add(ref run.First, a);
            if (run.InUse != NinoRun.AllInUse)
                WriteMixedValues<TA, TB, TFormatterA, TFormatterB, Sparse>(ref key, run.Count, run.Stride, b - a,
                    NinoRun.Rebase(run.InUse, a), ref writer);
            else if (run.Count >= MinShiftedRun && TakesKeys<TA, TFormatterA>() &&
                     NinoRuns.KeyOf<TB, TFormatterB>() != NinoRun.NoKey)
                WriteShifted<TA, TB, TFormatterA, TFormatterB>(ref key, run.Count, run.Stride, b - a, ref writer);
            else
                WriteMixedValues<TA, TB, TFormatterA, TFormatterB, Dense>(ref key, run.Count, run.Stride, b - a,
                    NinoRun.AllInUse, ref writer);
        }

        /// <summary>
        /// The pairs from which <see cref="WriteShifted"/> pays for setting up the run: <c>Tuple&lt;int, string&gt;</c>
        /// keys took 1.1 of the pair loop's cycles for four pairs, 0.9 for eight, 0.7 for 32 (local Arm64).
        /// </summary>
        private const int MinShiftedRun = 8;

        /// <summary>
        /// The pairs from which <see cref="ReadShifted"/> pays: <c>(int, string)</c> keys took 0.9 of the cycles of a
        /// call per pair for four pairs, 0.8 for eight, <c>Tuple&lt;int, string&gt;</c> keys 1.05 for two, as many for
        /// four (local Arm64).
        /// </summary>
        internal const int MinShiftedRead = 4;

        /// <summary>
        /// Writes two pairs or more, all in use, whose first item's loop takes a key in front of each value as one more
        /// item (<see cref="TakesKeys"/>) and whose second item can be such a key: on the wire the second item of
        /// one pair lies in front of the first item of the next, so that loop writes everything but the two ends. Not
        /// for a first item whose loop writes the key by itself: lists took 1.1 to 1.2 of the pair loop's cycles.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteShifted<TA, TB, TFormatterA, TFormatterB>(scoped ref byte first, int count,
            int stride, int second, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            default(TFormatterA).Serialize(Unsafe.As<byte, TA>(ref first), ref writer);
            var rest = new NinoRun(ref Unsafe.Add(ref first, stride), count - 1, stride,
                NinoRuns.KeyOf<TB, TFormatterB>() + ((second - stride) << 8), NinoRun.AllInUse);
            default(TFormatterA).WriteRun(NinoRun.Unscoped(rest), ref writer);
            default(TFormatterB).Serialize(
                Unsafe.As<byte, TB>(ref Unsafe.Add(ref first, (nint)stride * (count - 1) + second)), ref writer);
        }

        private struct Dense { }
        private struct Sparse { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMixedValues<TA, TB, TFormatterA, TFormatterB, TStorage>(scoped ref byte key,
            int count, nint stride, nint valueOffset, int inUse, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TStorage : struct
        {
            ref byte limit = ref Unsafe.Add(ref key, stride * count);
            for (; !Unsafe.AreSame(ref key, ref limit); key = ref Unsafe.Add(ref key, stride))
            {
                if (typeof(TStorage) == typeof(Sparse) && NinoRun.Skips(ref key, inUse))
                    continue;

                default(TFormatterA).Serialize(Unsafe.As<byte, TA>(ref key), ref writer);
                if (RawFormatter.Is<TB, TFormatterB>())
                {
                    int size = Unsafe.SizeOf<TB>();
                    // Retain the free-byte count across the raw write so advancing cannot reload it.
                    ref byte destination = ref writer.FreeSpace(out int available);
                    if ((uint)available < (uint)size)
                    {
                        writer.UnsafeGrowAt(ref destination, available, size);
                        destination = ref writer.FreeSpace(out available);
                    }
                    NinoBlocks.WriteItem<TB, TFormatterB>(
                        in Unsafe.As<byte, TB>(ref Unsafe.Add(ref key, valueOffset)), ref destination);
                    writer.UnsafeSetCursor(ref Unsafe.Add(ref destination, size), available - size);
                }
                else
                    default(TFormatterB).Serialize(Unsafe.As<byte, TB>(ref Unsafe.Add(ref key, valueOffset)),
                        ref writer);
            }
        }

        internal readonly struct OwnedReader { }
        internal readonly struct BorrowedReader { }

        /// <summary>Reads pairs directly into fresh or guarded entries in wire order.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ReadMixed<TA, TB, TFormatterA, TFormatterB, TOwnership>(in NinoRun run, int a, int b,
            ref Reader reader)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TOwnership : struct
        {
            bool ownsReader = typeof(TOwnership) == typeof(OwnedReader);
            if (Mixed<TA, TB, TFormatterA, TFormatterB>.InlineSealedValue && reader.Depth < NinoDepth.Inline)
            {
                // Fresh pairs hold no object that a null value could leave for the recycler.
                if (ownsReader)
                {
                    reader.UnsafeAdvance(ReadFreshSealedValue<TA, TFormatterA, TFormatterB>(
                        in run, a, b, ref reader.Peek(), reader.Remaining));
                    return;
                }

                var items = run.Items(a);
                int read = NinoCursor.FormatterItem<TFormatterA>()
                    ? NinoStringRuns.Read(items, From<TFormatterA, TFormatterB>(b - a), ref reader.Peek(),
                        reader.Remaining, default(NinoStringRuns.InPlace))
                    : NinoStringRuns.Read(items, From<NinoScalarCursor<TA, TFormatterA>, TFormatterB>(b - a),
                        ref reader.Peek(), reader.Remaining, default(NinoStringRuns.InPlace));
                reader.UnsafeAdvance(read);
                return;
            }

            // The raw and nullable-slot formatters only advance the cursor. Do not keep the context live in their loop.
            bool cursorOnly = !RuntimeHelpers.IsReferenceOrContainsReferences<TA>() &&
                !RuntimeHelpers.IsReferenceOrContainsReferences<TB>() &&
                (NinoKind<TA, TFormatterA>.Kind is NinoElementKind.Raw or NinoElementKind.Slot) &&
                (NinoKind<TB, TFormatterB>.Kind is NinoElementKind.Raw or NinoElementKind.Slot);
            if (cursorOnly && NinoCursor.Item<TA, TFormatterA>() && NinoCursor.Item<TB, TFormatterB>())
            {
                reader.UnsafeAdvance(Read<TA, TB, TFormatterA, TFormatterB, NinoStringRuns.InPlace>(
                    in run, a, b, ref reader.Peek(), reader.Remaining, default));
                return;
            }

            // The table fill already owns a reader that it discards on failure.
            if (ownsReader && !cursorOnly)
            {
                ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref reader);
                return;
            }

            Reader local = default;
            if (cursorOnly)
                reader.CopyCursorTo(ref local);
            else
                reader.CopyTo(ref local);
            ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref local);
            if (cursorOnly)
                local.CopyCursorTo(ref reader);
            else
                local.CopyTo(ref reader);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadFreshSealedValue<TA, TFormatterA, TFormatterB>(in NinoRun run, int a, int b,
            ref byte data, int end)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter =>
            NinoCursor.FormatterItem<TFormatterA>()
                ? ReadPair<TFormatterA, TFormatterB, NinoStringRuns.FreshEntries>(
                    in run, a, b, ref data, end, default)
                : ReadPair<NinoScalarCursor<TA, TFormatterA>, TFormatterB, NinoStringRuns.FreshEntries>(
                    in run, a, b, ref data, end, default);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in NinoRun run, int a, int b,
            ref Reader reader)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            int stride = run.Stride;
            int valueOffset = b - a;
            ref byte key = ref Unsafe.Add(ref run.First, a);
            for (int left = run.Count; left > 0; left--, key = ref Unsafe.Add(ref key, stride))
            {
                default(TFormatterA).Deserialize(ref reader, ref Unsafe.As<byte, TA>(ref key));
                default(TFormatterB).Deserialize(ref reader, ref Unsafe.As<byte, TB>(ref Unsafe.Add(ref key, valueOffset)));
            }
        }

        /// <summary>
        /// Whether a run of composites of two items is read by the second item's loop, each first item in front of its
        /// second, as <see cref="RunLoop{TA,TB,TFormatterA,TFormatterB}"/> says of the write: the loop of a built-in
        /// formatter (<see cref="INinoKeyedRuns"/>) and of a composite in the cursor form takes any key its write loop
        /// writes but for values a read checks, a generated polymorphic one's a key of one <c>int</c>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ReadLoop<TA, TFormatterA, TFormatterB>(int a, int b)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter =>
            NinoRuns.KeyOf<TA, TFormatterA>() != NinoRun.NoKey && a >= 0 && b >= 0 &&
            (NinoKind<TFormatterA>.IsString || NinoKind<TA, TFormatterA>.Check == NinoReadCheck.None) &&
            (NinoKind<TFormatterB>.Cursor || NinoKind<TFormatterB>.KeyedReadRuns ||
             NinoRuns.KeyOf<TA, TFormatterA>() == NinoRun.KeyAt(0, sizeof(int)) &&
             NinoKind<TFormatterB>.IntKeyedReadRuns);

        /// <summary>As <see cref="WriteRun{TA,TB,TFormatterA,TFormatterB}"/>, the read in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<TA, TB, TFormatterA, TFormatterB>(in NinoRun run, int a, int b, ref Reader reader)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            if (Cursor<TA, TB, TFormatterA, TFormatterB>(a, b))
                reader.UnsafeAdvance(Read<TA, TB, TFormatterA, TFormatterB, NinoStringRuns.InPlace>(
                    run, a, b, ref reader.Peek(), reader.Remaining, default, keyed: true));
            else
                ReadRunLoop<TA, TFormatterA, TFormatterB>(in run, a, b, ref reader);
        }

        /// <summary>Reads a run of composites of two items through the second item's loop
        /// (<see cref="ReadLoop{TA,TFormatterA,TFormatterB}"/>).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRunLoop<TA, TFormatterA, TFormatterB>(in NinoRun run, int a, int b, ref Reader reader)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter =>
            default(TFormatterB).ReadRun(run.Items(b, NinoRuns.KeyOf<TA, TFormatterA>() + ((a - b) << 8)), ref reader);

        /// <summary>As <see cref="WriteShifted"/>, the read in place: everything but the two ends by the first item's
        /// loop, the second item of the pair in front as its key (<see cref="ReadLoop{TA,TFormatterA,TFormatterB}"/>
        /// with the items the other way round).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadShifted<TA, TB, TFormatterA, TFormatterB>(in NinoRun run, int a, int b, ref Reader reader)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            ref byte first = ref Unsafe.Add(ref run.First, a);
            int stride = run.Stride, last = run.Count - 1, second = b - a;
            default(TFormatterA).Deserialize(ref reader, ref Unsafe.As<byte, TA>(ref first));
            default(TFormatterA).ReadRun(new NinoRun(ref Unsafe.Add(ref first, stride), last, stride,
                NinoRuns.KeyOf<TB, TFormatterB>() + ((second - stride) << 8), NinoRun.AllInUse), ref reader);
            default(TFormatterB).Deserialize(ref reader,
                ref Unsafe.As<byte, TB>(ref Unsafe.Add(ref first, (nint)stride * last + second)));
        }

        // NinoRun.KeySize of a string's key.
        internal static int StringKey
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoRun.KeySize(NinoRun.KeyAt(0, -1));
        }

        /// <summary>
        /// Reads what <see cref="NinoRun.WriteKey"/> wrote into the key of <paramref name="value"/>'s entry (an equal
        /// string there is kept), for the loops of <see cref="INinoKeyedRuns"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReadKey(ref byte value, int key, ref Reader reader)
        {
            if (key == NinoRun.NoKey)
                return;
            ref byte source = ref reader.Peek();
            ref byte at = ref NinoRun.KeyAddress(ref value, key);
            int available = reader.Remaining, size = NinoRun.KeySize(key);
            if (size == StringKey)
                size = NinoUtf16Item.ReadAt(ref source, available, ref at, fresh: false, inlineReuse: false);
            else if (available < size)
                NinoThrow.EndOfData();
            else if (size == sizeof(int)) // the common key: a copy of an unknown size takes 15 instructions more
                Unsafe.WriteUnaligned(ref at, Unsafe.ReadUnaligned<int>(ref source));
            else
                NinoUnsafe.Copy(ref at, ref source, (uint)size);
            reader.UnsafeAdvance(size);
        }
    }

    /// <summary>
    /// A formatter, a tuple's, whose loops for runs with a key in front of each value (<see cref="NinoRun.Key"/>) move it
    /// with the value's items: <see cref="INinoFormatter.WriteRun"/> as one more item (<see cref="NinoKeyedItem{TItem}"/>),
    /// <see cref="INinoFormatter.ReadRun"/>, where it has one, through <see cref="NinoItems.ReadKey"/>, in every form
    /// <see cref="NinoRun.WriteKey"/> writes but those a read checks.
    /// </summary>
    internal interface INinoKeyedRuns
    {
    }

    internal interface INinoPairOffsets
    {
        int First { get; }
        int Second { get; }
    }

    /// <summary>
    /// The rest of a composite's plan (<see cref="NinoItems"/>): the items before <c>tail</c> in wire order, each wrapping
    /// the chain after it, the composite's chain handed to the run kernels at the plan's end.
    /// </summary>
    internal interface INinoItemPlan
    {
        /// <summary>Writes the run, each element this plan's items then <paramref name="tail"/>.</summary>
        void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem;

        /// <summary>Reads the run in place, each element this plan's items then <paramref name="tail"/>; returns the
        /// bytes read. Not generic over a store: a second type parameter of a node's method cost an instantiating stub
        /// per node over a class item (asm.py, List&lt;(string, int, string)&gt;).</summary>
        int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end) where TTail : struct, INinoItem;
    }

    /// <summary>
    /// The end of a plan: the chain composed, the run moved by the run kernels. Not generic, so code shared over a class
    /// calls it directly and inlines it.
    /// </summary>
    internal readonly struct NinoItemPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem =>
            NinoStringRuns.Write(run, tail, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem =>
            NinoStringRuns.Read(run, tail, ref data, end, default(NinoStringRuns.InPlace));
    }

    /// <summary>
    /// The end of a plan over a run with a key in front of each element (<see cref="NinoRun.Key"/>): the key one more
    /// item of the chain. A dictionary's or a pair's values that are composites of items are moved by it.
    /// </summary>
    internal readonly struct NinoKeyedPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem
        {
            // The key's kind is asked once per run: as data in the loop it took 16 instructions and 4 stack accesses an
            // entry, and its string encoder beside the items' own used up the JIT's inlining.
            int key = NinoRun.KeySize(run.Key);
            if (key == sizeof(int))
                WriteKeyed<NinoStructItem<int>, TTail>(run, tail, ref writer);
            else if (key == NinoItems.StringKey)
                WriteKeyed<NinoUtf16Item, TTail>(run, tail, ref writer);
            else
                WriteMemoryKeyed(run, tail, ref writer);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteKeyed<TKey, TItem>(NinoRun run, TItem item, ref Writer writer)
            where TKey : struct, INinoItem where TItem : struct, INinoItem =>
            NinoStringRuns.Write(run, new NinoItemAt<NinoOffset, TKey, TItem>(new(run.Key >> 8), item), ref writer);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMemoryKeyed<TItem>(NinoRun run, TItem item, ref Writer writer)
            where TItem : struct, INinoItem =>
            NinoStringRuns.Write(run, new NinoKeyedItem<TItem>(run.Key, item), ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem
        {
            int key = NinoRun.KeySize(run.Key);
            var at = new NinoOffset(run.Key >> 8);
            if (key == sizeof(int))
                return NinoStringRuns.Read(run, new NinoItemAt<NinoOffset, NinoStructItem<int>, TTail>(at, tail),
                    ref data, end, default(NinoStringRuns.InPlace));
            if (key == NinoItems.StringKey)
                return NinoStringRuns.Read(run, new NinoItemAt<NinoOffset, NinoUtf16Item, TTail>(at, tail),
                    ref data, end, default(NinoStringRuns.InPlace));
            return NinoStringRuns.Read(run, new NinoKeyedItem<TTail>(run.Key, tail), ref data, end,
                default(NinoStringRuns.InPlace));
        }
    }

    /// <summary>
    /// The end of the plan of a class whose items lie at known places in its objects (a <c>Tuple</c>,
    /// <see cref="TupleFields{T1,T2}"/>): each element the run's key (<see cref="NinoRun.Key"/>) and the object with its
    /// items, so that a dictionary of tuples is one chain of items moved by the run kernels as every other pair is.
    /// </summary>
    internal readonly struct NinoObjectPlanEnd : INinoItemPlan
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem =>
            default(NinoKeyedPlanEnd).Write(run, new NinoObjectItem<TTail>(tail), ref writer);

        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem
        {
            NinoThrow.MissingCapability(null, nameof(Read)); // the objects have no setters: their formatter makes them
            return 0;
        }

        /// <summary>
        /// Whether <paramref name="sample"/> keeps each of its items (<c>int</c>, <c>long</c>, <c>byte</c> or a
        /// reference) at its place in <paramref name="offsets"/>: the proof of a class that mirrors its fields.
        /// </summary>
        internal static bool Holds(ITuple sample, params int[] offsets)
        {
            bool holds = sample.Length == offsets.Length;
            for (int i = 0; holds && i < offsets.Length; i++)
                holds = sample[i] switch
                {
                    int value => ObjectFields.At<int>(sample, offsets[i]) == value,
                    long value => ObjectFields.At<long>(sample, offsets[i]) == value,
                    byte value => ObjectFields.At<byte>(sample, offsets[i]) == value,
                    var target => ObjectFields.Holds(sample, offsets[i], target),
                };
            return holds;
        }
    }

    /// <summary>The key <see cref="NinoRun.Key"/> describes, its memory, then <typeparamref name="TItem"/> at the
    /// element: what <see cref="NinoRun.WriteKey"/> and a value's formatter write, as one item.</summary>
    internal readonly struct NinoKeyedItem<TItem> : INinoItem where TItem : struct, INinoItem
    {
        private readonly int _key;
        private readonly TItem _item;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoKeyedItem(int key, TItem item)
        {
            _key = key;
            _item = item;
        }

        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => NinoRun.KeySize(_key) + _item.RequiredWriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => NinoRun.KeySize(_key) + _item.MaxSize(ref item);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            ref byte key = ref NinoRun.KeyAddress(ref item, _key);
            int size = NinoRun.KeySize(_key);
            if (size == sizeof(long))
                Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<long>(ref key));
            else
                NinoUnsafe.Copy(ref destination, ref key, (uint)size);
            return size + _item.WriteAt(ref Unsafe.Add(ref destination, (nint)(uint)size), available - size, ref item);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            int size = NinoRun.KeySize(_key);
            if (available < size)
                NinoThrow.EndOfData();
            ref byte key = ref NinoRun.KeyAddress(ref item, _key);
            if (size == sizeof(long))
                Unsafe.WriteUnaligned(ref key, Unsafe.ReadUnaligned<long>(ref source));
            else
                NinoUnsafe.Copy(ref key, ref source, (uint)size);
            return size + _item.ReadAt(ref Unsafe.Add(ref source, (nint)(uint)size), available - size, ref item, fresh);
        }
    }

    /// <summary>
    /// The object an element refers to: null, or its presence byte and <typeparamref name="TItems"/> at their places in
    /// it. The object's type is no type argument: code generic over it would be shared over the class, each item an
    /// indirect call per element. The slot is read twice, to size and to write, and may change in between: an object
    /// written where null was sized is checked for its items' fixed bytes, and each string checks its own. Written only.
    /// </summary>
    internal readonly struct NinoObjectItem<TItems> : INinoItem where TItems : struct, INinoItem
    {
        private readonly TItems _items;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoObjectItem(TItems items) => _items = items;

        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item)
        {
            object value = Unsafe.As<byte, object>(ref item);
            return value == null ? 1 : 1 + _items.MaxSize(ref ObjectFields.At<byte>(value, 0));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item)
        {
            object value = Unsafe.As<byte, object>(ref item);
            if (value == null)
            {
                destination = NinoWire.Null;
                return 1;
            }

            if (available - 1 < _items.RequiredWriteSpace)
                NinoThrow.ModifiedDuringWrite();
            destination = NinoWire.NotNull;
            return 1 + _items.WriteAt(ref Unsafe.Add(ref destination, 1), available - 1,
                ref ObjectFields.At<byte>(value, 0));
        }

        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            NinoThrow.MissingCapability(null, nameof(ReadAt));
            return 0;
        }
    }

    /// <summary>
    /// An item of a plan (<see cref="NinoItems"/>), declared from the composite's last item to its first (that one starts the chain, <see cref="WriteLast"/>):
    /// <typeparamref name="T"/> through <typeparamref name="TFormatter"/> at its offset, its bottom item picked in its
    /// own methods and put in front of the chain it is given, then <typeparamref name="TNext"/>, the items before it.
    /// </summary>
    internal readonly struct NinoItemPlan<T, TFormatter, TNext> : INinoItemPlan
        where TFormatter : struct, INinoFormatter<T>
        where TNext : struct, INinoItemPlan
    {
        private readonly int _at;
        private readonly TNext _next;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoItemPlan(int at, TNext next)
        {
            _at = at;
            _next = next;
        }

        // The pick written out here, as Write's of a pair: in a node over a class item (code shared over it) a call to a
        // static generic method instantiated over that item takes a lookup and is never inlined, which cost a second
        // call per node and run (asm.py: List<(string, int, string)>'s first node 225 to 371 bytes, an instantiating
        // stub).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write<TTail>(scoped in NinoRun run, TTail tail, ref Writer writer) where TTail : struct, INinoItem
        {
            var at = new NinoOffset(_at);
            if (NinoCursor.FormatterItem<TFormatter>())
                _next.Write(run, new NinoItemAt<NinoOffset, TFormatter, TTail>(at, tail), ref writer);
            else
                _next.Write(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>, TTail>(at, tail),
                    ref writer);
        }

        /// <summary>The composite's last item (the plan's first node): the chain's last item, which has no next.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteLast(scoped in NinoRun run, ref Writer writer)
        {
            var at = new NinoOffset(_at);
            if (NinoCursor.FormatterItem<TFormatter>())
                _next.Write(run, new NinoItemAt<NinoOffset, TFormatter>(at), ref writer);
            else
                _next.Write(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>>(at), ref writer);
        }

        /// <summary>As <see cref="WriteLast"/>, the read in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadLast(scoped in NinoRun run, ref byte data, int end)
        {
            var at = new NinoOffset(_at);
            return NinoCursor.FormatterItem<TFormatter>()
                ? _next.Read(run, new NinoItemAt<NinoOffset, TFormatter>(at), ref data, end)
                : _next.Read(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>>(at), ref data, end);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read<TTail>(scoped in NinoRun run, TTail tail, ref byte data, int end)
            where TTail : struct, INinoItem
        {
            var at = new NinoOffset(_at);
            return NinoCursor.FormatterItem<TFormatter>()
                ? _next.Read(run, new NinoItemAt<NinoOffset, TFormatter, TTail>(at, tail), ref data, end)
                : _next.Read(run, new NinoItemAt<NinoOffset, NinoScalarCursor<T, TFormatter>, TTail>(at, tail),
                    ref data, end);
        }
    }
}
