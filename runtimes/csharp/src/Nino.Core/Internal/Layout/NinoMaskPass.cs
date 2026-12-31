using System;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// The <see cref="NinoVectorPass"/> elements of a layout are copied or checked with: its step, the tables and the round
    /// these repeat in. <see cref="ForPadding"/> clears the padding. The others give each byte the flag that keeps it (1 or
    /// 0 in every <c>Nullable</c> the runtime makes) and multiply it by that: <see cref="ForAbsent"/> to clear the values
    /// without one, <see cref="ForSlots"/> and <see cref="ForBoolSlots"/> to check what was read. Their steps differ in
    /// where a vector finds the flags. The tables index 16-byte lanes, as every shuffle of bytes does, so one set serves
    /// the vectors of each width.
    /// </summary>
    internal static class NinoMaskPass
    {
        /// <summary>
        /// The pass that clears <paramref name="mask"/>'s zero bytes, in vectors of <paramref name="widest"/> bytes.
        /// </summary>
        public static NinoVectorPass ForPadding(byte[] mask, int widest) =>
            NinoVectorPass.Create(new Padding(mask), widest);

        private readonly struct Padding(byte[] mask) : IPassShape
        {
            public NinoVectorPass Create<TVector, TOps>()
                where TVector : struct
                where TOps : struct, INinoVectors<TVector>
            {
                var round = new NinoRound(mask.Length, Unsafe.SizeOf<TVector>());
                return NinoVectorPass.Create<PaddingCleared<TVector, TOps>, OneTable, Changed, TVector, TOps>(default,
                    round.Repeat(mask), null, round);
            }
        }
#if NET8_0_OR_GREATER

        /// <summary>A byte no flag keeps: padding.</summary>
        private const int Never = -1;

        /// <summary>A byte kept whatever the data.</summary>
        private const int Always = -2;

        /// <summary>
        /// The pass that clears the padding and the <paramref name="absent"/> values (<see cref="NinoLayout.Info.Absent"/>),
        /// or null where only a scan of the flags after the copy does: no shuffle of bytes, a <c>Nullable</c> inside
        /// another's value, flags too far from their values, elements that do not repeat soon enough.
        /// </summary>
        public static NinoVectorPass ForAbsent(byte[] mask, int[] absent, int widest)
        {
            int[] flags = absent == null || !NinoSimd.Shuffles ? null : FlagOfEach(mask, absent);
            return flags == null ? null : NinoVectorPass.Create(new Flagged<Changed>(flags, null), widest);
        }

        /// <summary>
        /// The pass that checks elements for what every writer leaves: each flag of <paramref name="absent"/> 0 or 1, zeros
        /// from it to its value, and all of the value where it is 0. <paramref name="tests"/>: the bits of an element's
        /// other fields that are 0 whatever it holds. Null as for <see cref="ForAbsent"/>, and with such a field in a value.
        /// </summary>
        public static NinoVectorPass ForSlots<TMode>(byte[] tests, int[] absent, int widest) where TMode : struct, IPassMode
        {
            if (!NinoSimd.Shuffles)
                return null;
            // Nothing is kept but by a flag, so what differs from the data is the flags, all other fields, which the tests
            // tell from each other, and the values without a flag.
            var flags = new int[tests.Length];
            Array.Fill(flags, Never);
            tests = (byte[])tests.Clone();
            for (int i = 0; i < absent.Length; i += 3)
            {
                int flag = absent[i], value = absent[i + 1], end = value + absent[i + 2];
                if (value <= flag || flags[flag] != Never || tests[flag] is not (0 or 0xFE))
                    return null;
                tests[flag] = 0xFE;
                for (int at = flag + 1; at < end; at++)
                {
                    if (tests[at] != 0)
                        return null;
                    tests[at] = 0xFF;
                    if (at >= value)
                        flags[at] = flag;
                }
            }

            return NinoVectorPass.Create(new Flagged<TMode>(flags, tests), widest);
        }

        /// <summary>
        /// The pass that checks <c>bool?</c> slots: a flag as it is, a value as its flag leaves it, 0 or 1 both. Null without
        /// a shuffle of bytes.
        /// </summary>
        public static NinoVectorPass ForBoolSlots<TMode>(int widest) where TMode : struct, IPassMode =>
            NinoSimd.Shuffles
                ? NinoVectorPass.Create(new Flagged<TMode>(new[] { Always, 0 }, new byte[] { 0xFE, 0xFE }), widest)
                : null;

        /// <summary>
        /// For each byte of an element the place of the flag that keeps it (a flag keeps itself), <see cref="Always"/> or
        /// <see cref="Never"/>. Null where one flag does not tell: a <c>Nullable</c> inside another's value, or a mask
        /// that keeps some bits of a byte.
        /// </summary>
        private static int[] FlagOfEach(byte[] mask, int[] absent)
        {
            var flags = new int[mask.Length];
            for (int i = 0; i < flags.Length; i++)
            {
                if (mask[i] is not (0 or 0xFF))
                    return null;
                flags[i] = mask[i] == 0 ? Never : Always;
            }

            for (int i = 0; i < absent.Length; i += 3)
            {
                int flag = absent[i];
                if (flags[flag] != Always && flags[flag] != flag)
                    return null;
                flags[flag] = flag;
                for (int at = absent[i + 1]; at < absent[i + 1] + absent[i + 2]; at++)
                {
                    if (flags[at] == Never)
                        continue;
                    if (flags[at] != Always)
                        return null;
                    flags[at] = flag;
                }
            }

            return flags;
        }

        /// <summary>Elements whose bytes each have a flag that keeps them, and the bits a pass that checks tests.</summary>
        private readonly struct Flagged<TMode>(int[] flags, byte[] tests) : IPassShape where TMode : struct, IPassMode
        {
            /// <summary>An index a shuffle answers with 0.</summary>
            private const byte Nothing = 0x80;

            public NinoVectorPass Create<TVector, TOps>()
                where TVector : struct
                where TOps : struct, INinoVectors<TVector>
            {
                int length = flags.Length, width = Unsafe.SizeOf<TVector>();
                var round = new NinoRound(length, width);
                if (!round.IsShort)
                    return null;
                // Whether flags keep every byte (nothing is kept whatever the data), and whether the first byte alone does.
                bool all = Array.IndexOf(flags, Always) < 0, first = all && Array.TrueForAll(flags, flag => flag <= 0);
                // Whole lines stored: a store across two costs about as much as what puts it on their boundary. Elements
                // that tile a lane take it for that alone (NinoLinesPass), the others for every long run (Across).
                bool lines = tests == null && first && width == NinoVectorPass.Line && length is 8 or 12 or 16 or 20 or 24;
                if (all && Vector128<byte>.Count % length == 0)
                    return Within<TVector, TOps>(round, lines);
                bool joins = first && width == Vector256<byte>.Count && length is 12 or 20 or 24;
                if (joins && length == FlagsPermuted.Length && !Avx512F.IsSupported)
                    return Permuted(round);
                // A value that lies its own size behind its flag: found there from every place in a lane that size leads
                // to. Else a flag in its values' lane, for elements of whole lanes.
                foreach (int size in new[] { 1, 2, 4, 8, 0 })
                    if (Before<TVector, TOps>(round, size) is { } before)
                        return before;
                return all ? Across<TVector, TOps>(round, lines, joins) : null;
            }

            /// <summary>
            /// Where the flag of the byte <paramref name="at"/> bytes into a run is in that byte's 16-byte lane, below 0 in
            /// one before it. Lanes start <paramref name="phase"/> bytes into the run.
            /// </summary>
            private int Place(int at, int phase) =>
                flags[at % flags.Length] - at % flags.Length + (at - phase) % 16;

            private NinoVectorPass Within<TVector, TOps>(NinoRound round, bool lines)
                where TVector : struct
                where TOps : struct, INinoVectors<TVector>
            {
                var index = new byte[Vector128<byte>.Count]; // every lane's
                for (int at = 0; at < index.Length; at++)
                    index[at] = flags[at % flags.Length] < 0 ? Nothing : (byte)Place(at, 0);
                byte[] tables = round.Repeat(index);
                if (lines)
                    return new NinoLinesPass<FlagsWithin<Vector512<byte>, NinoVectors512>>(
                        new FlagsWithin<Vector512<byte>, NinoVectors512>(flags.Length), tables, round.Bytes);
                return NinoVectorPass.Create<FlagsWithin<TVector, TOps>, OneTable, TMode, TVector, TOps>(
                    new FlagsWithin<TVector, TOps>(flags.Length), tables, round.Repeat(tests), round);
            }

            private NinoVectorPass Permuted(NinoRound round)
            {
                var index = new byte[round.Row];
                for (int at = 0; at < index.Length; at++)
                {
                    // A vector's flags are looked up in the 32 bytes from its first element on: two elements' flags.
                    int vector = at - at % round.Width, next = vector - vector % flags.Length + flags.Length;
                    index[at] = flags[at % flags.Length] < 0 ? Nothing : at < next ? (byte)0 : (byte)8;
                }

                return Joined<FlagsPermuted, OneTableBehind>(round, default, index, 2 * FlagsPermuted.Length);
            }

            /// <summary>
            /// The pass of <see cref="FlagsJoined"/>, whose indices are the places of a round's flags in the vector that has
            /// them all. <paramref name="few"/> with its tables: for a run that is shorter than a round, or goes by pairs.
            /// </summary>
            private NinoVectorPass Joined<TFew, TFewTraits>(NinoRound round, TFew few, byte[] tablesOfFew, int least = 0)
                where TFew : struct, IVectorStep<Vector256<byte>, TFewTraits>
                where TFewTraits : struct, IStepTraits
            {
                var index = new byte[round.Row];
                for (int at = 0; at < index.Length; at++)
                {
                    int own = at % round.Bytes, flag = (own - own % flags.Length) % round.Width;
                    index[at] = flags[own % flags.Length] < 0 ? Nothing
                        : (byte)(flag % 16 + (flag / 16 == own % round.Width / 16 ? 0 : 2));
                }

                return NinoVectorPass.Create<FlagsJoined, OneTableJoined, TMode, Vector256<byte>, NinoVectors256, TFew,
                    TFewTraits>(new FlagsJoined(flags.Length), index, round.Repeat(tests), round, few, tablesOfFew, least);
            }

            /// <summary>
            /// The pass whose vectors look back <paramref name="size"/> bytes. Null where some flag is not there.
            /// </summary>
            private NinoVectorPass Before<TVector, TOps>(NinoRound round, int size)
                where TVector : struct
                where TOps : struct, INinoVectors<TVector>
            {
                byte[] tables = TablesBefore(size, round.Row);
                if (tables == null)
                    return null;
                int starts = size == 0 ? 16 : size;
                if (Unsafe.SizeOf<TVector>() == Vector128<byte>.Count && Unsafe.SizeOf<TMode>() == PassMode.Stores)
                {
                    int plain = PlainStarts(round, starts);
                    if (AdvSimd.Arm64.IsSupported && size != 0 && LanesBefore(size, round.Row) is { } lanes)
                        return size switch
                        {
                            1 => Lanes<byte>(round, lanes, plain),
                            2 => Lanes<ushort>(round, lanes, plain),
                            4 => Lanes<uint>(round, lanes, plain),
                            _ => Lanes<ulong>(round, lanes, plain),
                        };
                    if (plain != 0)
                        return PlainFirst(round,
                            new FlagsBefore<Vector128<byte>, NinoVectors128, TwoTablesBehindPlainFirst>(size,
                                4 * round.Bytes, plain),
                            new FlagsBefore<Vector128<byte>, NinoVectors128, TwoTablesBehindPlainThird>(size,
                                4 * round.Bytes, plain), TablesBefore(size, 2 * round.Bytes),
                            new FlagsBefore<Vector128<byte>, NinoVectors128, TwoTablesBehind>(size, 2 * round.Row, starts),
                            tables);
                }

                return NinoVectorPass.Create<FlagsBefore<TVector, TOps, TwoTablesBehind>, TwoTablesBehind, TMode, TVector,
                    TOps>(new(size, 2 * round.Row, starts), tables, round.Repeat(tests), round);
            }

            /// <summary>The pass whose values each fill a <typeparamref name="TLane"/>, the flag in the one before.</summary>
            private NinoVectorPass Lanes<TLane>(NinoRound round, byte[] tables, int plain) where TLane : struct
            {
                int size = Unsafe.SizeOf<TLane>();
                var step = new FlagLanesBefore<TLane, TwoTablesBehind>(size);
                return plain == 0
                    ? NinoVectorPass.Create<FlagLanesBefore<TLane, TwoTablesBehind>, TwoTablesBehind, Changed,
                        Vector128<byte>, NinoVectors128>(step, tables, null, round)
                    : PlainFirst(round, new FlagLanesBefore<TLane, TwoTablesBehindPlainFirst>(plain),
                        new FlagLanesBefore<TLane, TwoTablesBehindPlainThird>(plain), LanesBefore(size, 2 * round.Bytes),
                        step, tables);
            }

            /// <summary>
            /// The pass whose rounds start with a vector under no flag. That takes neither a second load nor a lookup, with
            /// which a Neoverse V3 wrote 1,000 structs of an int and two long?, one such vector in five, in 1.21 of the time
            /// (A/B 52979455155). <paramref name="few"/> with its tables is for the runs without a round.
            /// </summary>
            private NinoVectorPass PlainFirst<TFirst, TThird, TFew>(NinoRound round, TFirst first, TThird third,
                byte[] tables, TFew few, byte[] tablesOfFew)
                where TFirst : struct, IVectorStep<Vector128<byte>, TwoTablesBehindPlainFirst>
                where TThird : struct, IVectorStep<Vector128<byte>, TwoTablesBehindPlainThird>
                where TFew : struct, IVectorStep<Vector128<byte>, TwoTablesBehind>
            {
                // An element of two vectors has one: two of the four of a round.
                if (flags.Length == 2 * Vector128<byte>.Count)
                    return new NinoRoundPass<TThird, TwoTablesBehindPlainThird, Changed, Round4, Vector128<byte>,
                        NinoVectors128, TFew, TwoTablesBehind>(third, tables, null, round.Bytes, few, tablesOfFew,
                        NinoVectorPass.Narrowest);
                return NinoVectorPass.Create<TFirst, TwoTablesBehindPlainFirst, Changed, Vector128<byte>, NinoVectors128,
                    TFew, TwoTablesBehind>(first, tables, null, round, few, tablesOfFew);
            }

            /// <summary>
            /// The bytes, a power of 2 from <paramref name="starts"/> on, at every multiple of which rounds can start with a
            /// vector under no flag; 0 for none.
            /// </summary>
            // Not for wider vectors, of which nearly every one holds a value, nor for longer rounds, which go by pairs.
            private int PlainStarts(NinoRound round, int starts)
            {
                if (round.Same || round.Bytes > 6 * Vector128<byte>.Count)
                    return 0;
                while (starts <= 16 && !HavePlain(round.Bytes, starts))
                    starts *= 2;
                return starts <= 16 ? starts : 0;
            }

            /// <summary>
            /// Whether each round of <paramref name="round"/> bytes from a multiple of <paramref name="starts"/> has a
            /// vector under no flag.
            /// </summary>
            private bool HavePlain(int round, int starts)
            {
                for (int start = 0; start < 16; start += starts)
                {
                    int at = start;
                    while (at < start + round && !IsPlain(at))
                        at += 16;
                    if (at == start + round)
                        return false;
                }

                return true;
            }

            /// <summary>Whether the 16 bytes from there on into a run are kept or cleared whatever the data.</summary>
            private bool IsPlain(int at)
            {
                for (int end = at + 16; at < end; at++)
                {
                    int own = at % flags.Length;
                    if (flags[own] >= 0 && flags[own] != own)
                        return false;
                }

                return true;
            }

            /// <summary>
            /// Two rows of tables, of <paramref name="row"/> bytes, for <see cref="FlagLanesBefore{TLane, TTraits}"/> and lanes
            /// of <paramref name="size"/> bytes, wherever a run's vectors start. Null where a flag does not tell for all of a
            /// lane but the bytes that are always kept, or is not in the lane before.
            /// </summary>
            private byte[] LanesBefore(int size, int row)
            {
                var tables = new byte[2 * row];
                for (int lane = 0; lane < row; lane += size)
                {
                    int flag = -1;
                    bool padded = false;
                    for (int at = lane; at < lane + size; at++)
                    {
                        int own = at % flags.Length;
                        if (flags[own] == Always || flags[own] == own)
                            tables[row + at] = 0xFF;
                        else if (flags[own] == Never)
                            padded = true;
                        else if (flag < 0 || flag == at - own + flags[own])
                            flag = at - own + flags[own];
                        else
                            return null;
                    }

                    if (flag < 0)
                        continue;
                    if (padded || flag / size + 1 != lane / size)
                        return null;
                    tables[flag + size] = 0xFF;
                }

                return tables;
            }

            /// <summary>
            /// Two rows of tables, of <paramref name="row"/> bytes, for each place in a lane that vectors which look back
            /// <paramref name="size"/> bytes can start at (the multiples of it; the run's start alone for 0): the indices,
            /// then 1 for each byte kept whatever the data, the flags too. Null where some flag is not there.
            /// </summary>
            private byte[] TablesBefore(int size, int row)
            {
                int places = size == 0 ? 1 : 16 / size;
                var tables = new byte[places * 2 * row];
                for (int k = 0; k < places; k++)
                    for (int at = k * size; at < row; at++)
                    {
                        int own = at % flags.Length, to = k * 2 * row + at, place = Place(at, k * size) + size;
                        bool kept = flags[own] == Always || flags[own] == own;
                        if (!kept && flags[own] >= 0 && place is < 0 or > 15)
                            return null;
                        tables[to] = kept || flags[own] < 0 ? Nothing : (byte)place;
                        tables[to + row] = kept ? (byte)1 : (byte)0;
                    }

                return tables;
            }

            /// <summary>
            /// The pass whose tables are the indices of the flags in a vector's own lanes and, behind them, of those in the
            /// 16 bytes before each; null where some flag is further. Arm64 looks both up at once: its first indices count
            /// from the 16 bytes before, and those behind them are in the vector alone, for a round's first, which starts
            /// with an element. Where no flag of the round's last vector is in that vector, one lookup serves it too, or on
            /// Arm64 none (<see cref="LaneOfLast"/>).
            /// With <paramref name="lines"/> these take every run of more than four vectors, and with
            /// <paramref name="joins"/> rounds that join their flags.
            /// </summary>
            private NinoVectorPass Across<TVector, TOps>(NinoRound round, bool lines, bool joins)
                where TVector : struct
                where TOps : struct, INinoVectors<TVector>
            {
                int row = round.Row;
                bool carries = Unsafe.SizeOf<TVector>() == Vector128<byte>.Count,
                    atOnce = carries && AdvSimd.Arm64.IsSupported, ends = carries;
                var tables = new byte[2 * row];
                for (int at = 0; at < row; at++)
                {
                    bool kept = flags[at % flags.Length] >= 0;
                    int place = Place(at, 0), before = place + 16;
                    if (kept && before < 0)
                        return null;
                    byte own = kept && place >= 0 ? (byte)place : Nothing;
                    tables[at] = kept && atOnce ? (byte)before : own;
                    tables[row + at] = atOnce ? own : kept && place < 0 ? (byte)before : Nothing;
                    if (own != Nothing && at >= round.Bytes - round.Width && at < round.Bytes)
                        ends = false;
                }

                // A mode that compares has what the step took from the vector before, not what it left.
                if (atOnce && ends && (Unsafe.SizeOf<TMode>() & PassMode.Compares) == 0)
                    switch (LaneOfLast(tables, round))
                    {
                        case 2:
                            return Across<TVector, TOps, OneTableCarriedLane2>(tables, round);
                        case 3:
                            return Across<TVector, TOps, OneTableCarriedLane3>(tables, round);
                    }

                if (atOnce)
                    return ends ? Across<TVector, TOps, OneTableCarriedEnds>(tables, round)
                        : Across<TVector, TOps, OneTableCarried>(tables, round);
                if (carries)
                    return ends ? Across<TVector, TOps, TwoTablesCarriedEnds>(tables, round)
                        : Across<TVector, TOps, TwoTablesCarried>(tables, round);
                // This step loads every vector twice, FlagLines and FlagsJoined once, wherever the run lies.
                return lines ? Lines(tables)
                    : joins ? Joined<FlagsAcross<Vector256<byte>, NinoVectors256, TwoTablesBehind>, TwoTablesBehind>(round,
                        default, tables)
                    : Across<TVector, TOps, TwoTablesBehind>(tables, round);
            }

            private NinoVectorPass Across<TVector, TOps, TTraits>(byte[] tables, NinoRound round)
                where TVector : struct
                where TOps : struct, INinoVectors<TVector>
                where TTraits : struct, IStepTraits =>
                NinoVectorPass.Create<FlagsAcross<TVector, TOps, TTraits>, TTraits, TMode, TVector, TOps>(default, tables,
                    round.Repeat(tests), round);

            /// <summary>
            /// The 32-bit lane of the vector before a round's last that is 0 or 1 once cleared, the flag of all of that last
            /// one (<see cref="StepTraits.OneFlag"/>); -1 for none.
            /// </summary>
            private int LaneOfLast(byte[] tables, NinoRound round)
            {
                int last = round.Bytes - round.Width, flag = tables[last];
                if (flag == Nothing || flag % 4 != 0)
                    return -1;
                for (int at = last; at < round.Bytes; at++)
                    if (tables[at] != flag)
                        return -1;
                for (int at = last - round.Width + flag + 1; at % 4 != 0; at++)
                    if (flags[at % flags.Length] != Never)
                        return -1;
                return flag / 4;
            }

            /// <summary>
            /// The pass of <see cref="FlagLines"/>, two rows of tables for each 4-byte place in an element a line can start
            /// at: the indices of the 32-bit lanes that hold each lane's flag (0 to 15 in the line before, 16 to 31 in its
            /// own), then for each byte kept that of its lane's first. A line's flags are looked up in all of it and the one
            /// before, more than a run of up to four vectors may have: these look in the 16 bytes before each lane alone,
            /// with <paramref name="tablesOfFew"/>.
            /// </summary>
            private NinoVectorPass Lines(byte[] tablesOfFew)
            {
                int length = flags.Length;
                var round = new NinoRound(length, NinoVectorPass.Line);
                int row = round.Row;
                var tables = new byte[length / 4 * FlagLines.Rows];
                for (int phase = 0, to = 0; phase < length; phase += 4, to += FlagLines.Rows)
                    for (int at = 0; at < row; at++)
                    {
                        if (at % 4 == 0)
                            BitConverter.TryWriteBytes(tables.AsSpan(to + at),
                                16 + at % round.Width / 4 - (phase + at) % length / 4);
                        tables[to + row + at] = flags[(phase + at) % length] < 0 ? Nothing : (byte)(at & 12);
                    }

                return NinoVectorPass.Create<FlagLines, TwoTablesCarried, Changed, Vector512<byte>, NinoVectors512,
                    FlagsAcross<Vector512<byte>, NinoVectors512, TwoTablesBehind>, TwoTablesBehind>(new FlagLines(length),
                    tables, null, round, default, tablesOfFew);
            }
        }
#endif
    }
}
