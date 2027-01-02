using System;
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    // The loops of a composite of two items where the item loops do not move it: one item's own loop with the other as
    // its key, and pair by pair with each formatter bound once.
    internal static partial class NinoItems
    {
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
        /// <see cref="INinoFormatter.HasRunLoop"/> of a composite of two items, a <c>KeyValuePair</c> or a tuple: the
        /// cursor form, the second item's loop, or <see cref="WriteMixed"/>, which takes the first item's. Before
        /// .NET 10 two values without a reference stay in the common loop, as their reads do everywhere
        /// (<see cref="HasReadRun{TA,TB,TFormatterA,TFormatterB}"/>): .NET 8 wrote 1,000 no faster, and the call of
        /// <see cref="WriteMixed"/>, which takes the writer's address, kept the writer of a top-level write in memory
        /// for a lone one as well (one <c>(int?, int)</c>: 248 to 300 instructions).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasRunLoop<TA, TB, TFormatterA, TFormatterB>(int a, int b)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            Cursor<TA, TB, TFormatterA, TFormatterB>(a, b) || RunLoop<TA, TB, TFormatterA, TFormatterB>(a, b) ||
#if NET10_0_OR_GREATER
            Mixed<TA, TB, TFormatterA, TFormatterB>.Supported
#else
            Mixed<TA, TB, TFormatterA, TFormatterB>.WithReferences
#endif
            && a >= 0 && b >= 0;

        // Stands for both offsets where a run is there to be moved: it came because they are known (HasRunLoop,
        // HasReadRun). In code shared over a class they are no constants, and a test of them there compiled the loops
        // behind the one that runs (4.2 kB instead of 250 bytes for a read of KeyValuePair<int, Base>, x64).
        private const int Known = 0;

        /// <summary>
        /// Writes a run of composites of two items (the count is the caller's) with
        /// <see cref="HasRunLoop{TA,TB,TFormatterA,TFormatterB}"/>, and is the one place that says how: in the cursor form
        /// where they have it, a key in front of each one more item of the chain, or by
        /// <see cref="WriteRunLoop{TA,TFormatterA,TFormatterB}"/>, which has no key of its own; a run shorter than
        /// <see cref="MinLoop{TA,TB,TFormatterA,TFormatterB}"/> in place, each item through its own formatter. False,
        /// nothing written, for a run <see cref="WriteMixed"/> writes: the composite's formatter calls that itself, since
        /// where its code is shared over a class a generic method inlined into it looks up what its own calls need before
        /// it starts, for every run. The run comes in its parts, constants where it is a row (<see cref="Dense"/>): built
        /// for a short row it took a frame of its own. Without keys the cursor form is a method of its own: in one that
        /// takes both, a process that wrote dictionaries first got the other loop compiled as cold code, 40 % more cycles
        /// for an array of 1,000 tuples.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteRun<TA, TB, TFormatterA, TFormatterB, TStorage>(scoped ref byte first, int count,
            int stride, int key, int inUse, int a, int b, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TStorage : struct
        {
            // What stands in front of the last call in these tests repeats a part of its answer, here and in the other
            // methods that point to this one, for .NET 8 alone. It inlines no method that names a class its code is
            // shared over: each such call is a look-up and a call there, a fifth of the instructions of a row of one
            // (base, int). And it folds only what it reads while it imports this, a field but no call's answer, so that
            // the loop of an arm never taken uses up what it inlines here. Of the classes only strings are items of the
            // cursor form or keys.
            if (Formatters<TFormatterA, TFormatterB>.HaveItem &&
                (typeof(TA).IsValueType || NinoKind<TFormatterA>.Strings) &&
                (typeof(TB).IsValueType || NinoKind<TFormatterB>.Strings) &&
                Pair<TA, TB, TFormatterA, TFormatterB>())
            {
                var run = NinoRun.Unscoped(new NinoRun(ref first, count, stride, key, inUse));
                if (typeof(TStorage) == typeof(Dense) || key == NinoRun.NoKey)
                    Write<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref writer);
                else
                    WriteFirst<TA, TB, TFormatterA, TFormatterB>(run, a, b, true, ref writer);
                return true;
            }

            if ((typeof(TB).IsValueType || NinoKind<TFormatterB>.KeyedRuns) &&
                (typeof(TFormatterA) == typeof(StringFormatter) ||
                 !RuntimeHelpers.IsReferenceOrContainsReferences<TA>() &&
                 NinoRuns.Keys<TA, TFormatterA>.Key != NinoRun.NoKey) &&
                RunLoop<TA, TB, TFormatterA, TFormatterB>(Known, Known))
            {
                WriteRunLoop<TA, TFormatterA, TFormatterB>(
                    NinoRun.Unscoped(new NinoRun(ref first, count, stride, key, inUse)), a, b, ref writer);
                return true;
            }

            if (count >= MinItemRun && count >= MinLoop<TA, TB, TFormatterA, TFormatterB>())
                return false;
            WriteValues<TA, TB, TFormatterA, TFormatterB, TStorage>(ref Unsafe.Add(ref first, a), count, stride, b - a,
                typeof(TStorage) == typeof(Dense) ? NinoRun.AllInUse : NinoRun.Rebase(inUse, a), ref writer);
            return true;
        }

        /// <summary>
        /// The composites from which <see cref="WriteMixed"/> pays for the steps to its loops, each a look-up and a call
        /// where code is shared over a class: with all of them one <c>(base, int)</c> took twice the cycles of the
        /// composite's own write, three 1.5 times. <see cref="MinItemRun"/> or more, so a shorter run does not ask.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int MinLoop<TA, TB, TFormatterA, TFormatterB>()
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            Mixed<TA, TB, TFormatterA, TFormatterB>.InlineSealedValue ? MinItemRun : MinShiftedRun;

        /// <summary>
        /// Writes a run of composites of two items that have the <see cref="RunLoop{TA,TB,TFormatterA,TFormatterB}"/>:
        /// the second item's loop over the run of the second items (<see cref="NinoRun.Items"/>), each written after its
        /// first. What a dictionary's entries call, which never have a key of their own in front.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRunLoop<TA, TFormatterA, TFormatterB>(NinoRun run, int a, int b, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter =>
            default(TFormatterB).WriteRun(run.Items(b, NinoRuns.KeyOf<TA, TFormatterA>() + ((a - b) << 8)), ref writer);

        private static class Formatters<TFormatterA, TFormatterB>
            where TFormatterA : struct, INinoFormatter
            where TFormatterB : struct, INinoFormatter
        {
            /// <summary>Whether one of them is a <see cref="NinoCursor.FormatterItem{TFormatter}"/>, as one of every
            /// <see cref="Pair{TA,TB,TFormatterA,TFormatterB}"/> is.</summary>
            public static readonly bool HaveItem =
                NinoCursor.FormatterItem<TFormatterA>() || NinoCursor.FormatterItem<TFormatterB>();
        }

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

            /// <summary><see cref="Supported"/> by a pair of which an item holds a reference.</summary>
            public static bool WithReferences
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => (RuntimeHelpers.IsReferenceOrContainsReferences<TA>() ||
                        RuntimeHelpers.IsReferenceOrContainsReferences<TB>()) && Supported;
            }

            /// <summary>The second item is a class the item loops move as an item, the first an item beside it.</summary>
            public static bool InlineSealedValue
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => !typeof(TB).IsValueType && NinoKind<TFormatterB>.SealedRunItem &&
                       NinoCursor.Item<TA, TFormatterA>();
            }
        }

        /// <summary>
        /// Writes pairs in wire order with each formatter bound once for the run, whose parts come in registers: by its
        /// address a run would stay in the caller's memory.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteMixed<TA, TB, TFormatterA, TFormatterB, TOffsets>(scoped ref byte start, int count,
            int stride, int inUse, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TOffsets : struct, INinoPairOffsets
        {
            int first = default(TOffsets).First, second = default(TOffsets).Second;
            var run = NinoRun.Unscoped(new NinoRun(ref start, count, stride, NinoRun.NoKey, inUse));
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<TA>() &&
                !RuntimeHelpers.IsReferenceOrContainsReferences<TB>() &&
                NinoCursor.Item<TA, TFormatterA>() && NinoCursor.Item<TB, TFormatterB>())
            {
                Write<TA, TB, TFormatterA, TFormatterB>(run, first, second, ref writer);
                return;
            }

            if (Mixed<TA, TB, TFormatterA, TFormatterB>.InlineSealedValue && writer.Depth < NinoDepth.Inline)
            {
                if (NinoCursor.FormatterItem<TFormatterA>())
                    WritePair<TFormatterA, TFormatterB>(run, first, second, false, ref writer);
                else
                    WritePair<NinoScalarCursor<TA, TFormatterA>, TFormatterB>(run, first, second, false, ref writer);
                return;
            }

            // Classes after a key the loop of values can write take that loop, on the caller's writer: a class's body may
            // end in a call that takes the writer's address (a subtype's handler), so one of WriteMixedValues' own would
            // stay in memory and only cost its moves (three under strings: 17 ns for 23, under ints 15 for 21, Apple M4).
            if (!typeof(TB).IsValueType && NinoKind<TFormatterB>.Flat &&
                NinoRuns.KeyOf<TA, TFormatterA>() != NinoRun.NoKey)
                NinoRuns.WriteLoop<TB, TFormatterB>(ref Unsafe.Add(ref run.First, second), run.Count, run.Stride,
                    NinoRuns.KeyOf<TA, TFormatterA>() + ((first - second) << 8), NinoRun.Rebase(run.InUse, second),
                    ref writer);
            else
                WriteEach<TA, TB, TFormatterA, TFormatterB>(run, first, second, ref writer);
        }

        /// <summary>
        /// Writes the pairs of <paramref name="run"/> one by one (<see cref="WriteMixedValues"/>), or by
        /// <see cref="WriteShifted"/> where enough lie in a row for it.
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
            else if (run.Count >= MinShiftedRun && Shifts<TA, TB, TFormatterA, TFormatterB>())
                WriteShifted<TA, TB, TFormatterA, TFormatterB>(ref key, run.Count, run.Stride, b - a, ref writer);
            else
                WriteMixedValues<TA, TB, TFormatterA, TFormatterB, Dense>(ref key, run.Count, run.Stride, b - a,
                    NinoRun.AllInUse, ref writer);
        }

        /// <summary>
        /// The pairs from which <see cref="WriteShifted"/> pays for setting up the run: <c>Tuple&lt;int, string&gt;</c>
        /// keys took 1.1 of the pair loop's cycles for four pairs, 0.9 for eight, 0.7 for 32, polymorphic ones 0.9 to 1.0
        /// for eight, 0.6 to 0.8 for 32 (local Arm64).
        /// </summary>
        private const int MinShiftedRun = 8;

        // The same of the item loops, for classes they move beside a key.
        private const int MinItemRun = 4;

        /// <summary>
        /// Whether the first item's loop writes the second item as the key in front of its values for less than a write
        /// of its own: a <see cref="TakesKeys"/> loop any key, a polymorphic base's one of four or eight bytes (strings
        /// took 1.2 to 1.5 of the pair loop's cycles there, a <see cref="Guid"/> 1.7).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Shifts<TA, TB, TFormatterA, TFormatterB>()
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            TakesKeys<TA, TFormatterA>()
                ? NinoRuns.KeyOf<TB, TFormatterB>() != NinoRun.NoKey
                : !typeof(TA).IsValueType && NinoKind<TFormatterA>.WordKeyRuns &&
                  NinoRun.KeySize(NinoRuns.KeyOf<TB, TFormatterB>()) is sizeof(int) or sizeof(long);

        /// <summary>
        /// The pairs from which <see cref="ReadShifted"/> pays: <c>(int, string)</c> keys took 0.9 of the cycles of a
        /// call per pair for four pairs, 0.8 for eight, <c>Tuple&lt;int, string&gt;</c> keys 1.05 for two, as many for
        /// four (local Arm64).
        /// </summary>
        internal const int MinShiftedRead = 4;

        /// <summary>
        /// Writes two pairs or more, all in use, whose items <see cref="Shifts{TA,TB,TFormatterA,TFormatterB}"/> allows:
        /// on the wire the second item of one pair lies in front of the first item of the next, so the first item's loop
        /// writes everything but the two ends.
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

        /// <summary>A row: every element in use, none with a key of its own in front.</summary>
        internal struct Dense { }

        /// <summary>A run that may have free entries or a key in front of each element.</summary>
        internal struct Sparse { }

        /// <summary>
        /// Writes the pairs one by one, each item through its own formatter, bound here: through the pair's formatter an
        /// entry holding a class was copied and passed down two indirect calls. Where they are
        /// <see cref="Sparse"/> the free entries are skipped.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteValues<TA, TB, TFormatterA, TFormatterB, TStorage>(scoped ref byte key, int count,
            nint stride, nint valueOffset, int inUse, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TStorage : struct
        {
            for (; count != 0; count--, key = ref Unsafe.Add(ref key, stride))
            {
                if (typeof(TStorage) == typeof(Sparse) && NinoRun.Skips(ref key, inUse))
                    continue;

                default(TFormatterA).Serialize(Unsafe.As<byte, TA>(ref key), ref writer);
                if (NinoKind<TFormatterB>.Raw && RawFormatter.Is<TB, TFormatterB>())
                {
                    int size = Unsafe.SizeOf<TB>();
                    // Retain the free-byte count across the raw write so advancing cannot reload it.
                    ref byte destination = ref writer.FreeSpace(out int available);
                    if ((uint)available < (uint)size)
                    {
                        writer.UnsafeGrowAt(available, 0, size);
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

        /// <summary>
        /// <see cref="WriteValues"/> through a writer of its own, whose position stays in registers: the caller's came by
        /// reference and was loaded and stored for every item.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteMixedValues<TA, TB, TFormatterA, TFormatterB, TStorage>(scoped ref byte key,
            int count, nint stride, nint valueOffset, int inUse, ref Writer writer)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
            where TStorage : struct
        {
            Writer local = default;
            writer.CopyTo(ref local);
            WriteValues<TA, TB, TFormatterA, TFormatterB, TStorage>(ref key, count, stride, valueOffset, inUse,
                ref local);
            local.ReturnTo(ref writer);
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
            if (Mixed<TA, TB, TFormatterA, TFormatterB>.InlineSealedValue)
            {
                // Fresh pairs hold no object that a null value could leave for the recycler.
                if (typeof(TOwnership) == typeof(OwnedReader) && reader.Depth < NinoDepth.Inline)
                {
                    reader.UnsafeAdvance(ReadFreshSealedValue<TA, TFormatterA, TFormatterB>(
                        in run, a, b, ref reader.Peek(), reader.Remaining));
                    return;
                }

                var items = run.Items(a);
                var rest = new Pairs<TA, TB, TFormatterA, TFormatterB>(b - a);
                // Too deep for the item loops, which is all that leaves an owned reader here. A call, as rare as it is,
                // with its arguments made behind the loop above: inlined, its locals had every run zero a frame (x64).
                if (typeof(TOwnership) == typeof(OwnedReader) || reader.Depth >= NinoDepth.Inline)
                    rest.Read(ref items.First, items.Count, items.Stride, ref reader);
                // Of the classes only strings are items, by their own formatters.
                else if (NinoCursor.FormatterItem<TFormatterA>())
                    NinoItemRuns.ReadRun(in items, From<TFormatterA, TFormatterB>(b - a), rest, ref reader);
                else
                    NinoItemRuns.ReadRun(in items, From<NinoScalarCursor<TA, TFormatterA>, TFormatterB>(b - a), rest,
                        ref reader);
                return;
            }

            // Through the first item's loop, as WriteEach. A new dictionary asked this before it came here
            // (NinoDictionary.ReadKeyedEntries), for the lookups the entry formatter costs a short one.
            if (NinoKind<TFormatterA>.KeyReads && run.InUse == NinoRun.AllInUse && run.Count >= MinShiftedRead &&
                ReadLoop<TB, TFormatterB, TFormatterA>(Known, Known))
            {
                ReadShifted<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref reader);
                return;
            }

            // Raw values and nullable slots only advance the cursor: the context does not live in their loop.
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<TA>() &&
                !RuntimeHelpers.IsReferenceOrContainsReferences<TB>() &&
                (NinoKind<TA, TFormatterA>.Kind is NinoElementKind.Raw or NinoElementKind.Slot) &&
                (NinoKind<TB, TFormatterB>.Kind is NinoElementKind.Raw or NinoElementKind.Slot))
            {
                if (NinoCursor.Item<TA, TFormatterA>() && NinoCursor.Item<TB, TFormatterB>())
                {
                    reader.UnsafeAdvance(Read<TA, TB, TFormatterA, TFormatterB, NinoItemRuns.InPlace>(
                        in run, a, b, ref reader.Peek(), reader.Remaining, default));
                    return;
                }

                // A slot wider than its value in memory (a double? on x86) is no item.
                Reader cursor = default;
                reader.CopyCursorTo(ref cursor);
                ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref cursor);
                cursor.CopyCursorTo(ref reader);
                return;
            }

            // The table fill already owns a reader that it discards on failure.
            if (typeof(TOwnership) == typeof(OwnedReader))
            {
                ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref reader);
                return;
            }

            Reader local = default;
            reader.CopyTo(ref local);
            ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref local);
            local.CopyTo(ref reader);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadFreshSealedValue<TA, TFormatterA, TFormatterB>(in NinoRun run, int a, int b,
            ref byte data, int end)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter =>
            NinoCursor.FormatterItem<TFormatterA>()
                ? ReadPair<TFormatterA, TFormatterB, NinoItemRuns.FreshEntries>(
                    in run, a, b, ref data, end, default)
                : ReadPair<NinoScalarCursor<TA, TFormatterA>, TFormatterB, NinoItemRuns.FreshEntries>(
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

        // Pairs the item loops do not read, from the first item on: what they had read of one is read again.
        private readonly struct Pairs<TA, TB, TFormatterA, TFormatterB> : INinoRunRest
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            private readonly int _second;

            public Pairs(int second) => _second = second;

            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Read(scoped ref byte first, int count, int stride, ref Reader reader)
            {
                Reader copy = reader;
                ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(
                    NinoRun.Unscoped(new NinoRun(ref first, count, stride, NinoRun.NoKey, NinoRun.AllInUse)), 0, _second,
                    ref copy);
                reader = copy;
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

        /// <summary><see cref="INinoFormatter.HasReadRun"/> of a composite of two items, as
        /// <see cref="HasRunLoop{TA,TB,TFormatterA,TFormatterB}"/>; the cursor form has a read of its own
        /// (<see cref="INinoFormatter.ReadCursorRun"/>). Two values without a reference stay in the common loop, which
        /// reads each by the composite's formatter: the pairs' loop takes as long for many and longer for a few (eight
        /// <c>(int?, int)</c> 1.10 times the instructions on .NET 11).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasReadRun<TA, TB, TFormatterA, TFormatterB>(int a, int b)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB> =>
            ReadLoop<TA, TFormatterA, TFormatterB>(a, b) ||
            Mixed<TA, TB, TFormatterA, TFormatterB>.WithReferences && a >= 0 && b >= 0;

        /// <summary>As <see cref="TryWriteRun{TA,TB,TFormatterA,TFormatterB,TStorage}"/>, the read in place; false,
        /// nothing read, for a run <see cref="ReadMixed"/> reads.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadRun<TA, TB, TFormatterA, TFormatterB>(in NinoRun run, int a, int b,
            ref Reader reader)
            where TFormatterA : struct, INinoFormatter<TA>
            where TFormatterB : struct, INinoFormatter<TB>
        {
            if (Pair<TA, TB, TFormatterA, TFormatterB>())
            {
                reader.UnsafeAdvance(Read<TA, TB, TFormatterA, TFormatterB, NinoItemRuns.InPlace>(
                    run, a, b, ref reader.Peek(), reader.Remaining, default, keyed: true));
                return true;
            }

            if (NinoKind<TFormatterB>.KeyReads && ReadLoop<TA, TFormatterA, TFormatterB>(Known, Known))
            {
                ReadRunLoop<TA, TFormatterA, TFormatterB>(in run, a, b, ref reader);
                return true;
            }

            if (run.Count >= MinShiftedRead)
                return false;
            ReadMixedItems<TA, TB, TFormatterA, TFormatterB>(in run, a, b, ref reader);
            return true;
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
}
