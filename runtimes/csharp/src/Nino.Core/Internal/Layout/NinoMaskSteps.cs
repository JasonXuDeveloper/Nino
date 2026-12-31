using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.Internal
{
    /// <summary>Padding cleared: each byte ANDed with its mask.</summary>
    internal readonly struct PaddingCleared<TVector, TOps> : IVectorStep<TVector, OneTable>
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        public nuint Reach => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => at;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken, int end) =>
            default(TOps).And(value, table);
    }

#if NET8_0_OR_GREATER
    /// <summary>Elements that tile a 16-byte lane: one shuffle of the vector gives each byte its flag.</summary>
    internal readonly struct FlagsWithin<TVector, TOps> : IVectorStep<TVector, OneTable>
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        private readonly uint _within;

        public FlagsWithin(int length) => _within = (uint)length - 1;

        public nuint Reach => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => ((uint)at & _within) == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken, int end)
        {
            var ops = default(TOps);
            TVector flags = ops.Shuffle(value, table);
            return taken ? ops.LessTimes(value, flags) : ops.Times(value, flags);
        }
    }

    /// <summary>
    /// 24-byte elements in 32-byte vectors, which hold parts of two: the 32 bytes from the first one's start have both
    /// flags, in their first and last 8 bytes. Those permuted into each lane and one shuffle, where flags looked up in two
    /// vectors (<see cref="FlagsAcross{TVector, TOps}"/>) take two and join them.
    /// </summary>
    internal readonly struct FlagsPermuted : IVectorStep<Vector256<byte>, OneTableBehind>
    {
        public const int Length = 24;

        public nuint Reach => 0;

        /// <summary>0, 8 and 16 bytes for the three vectors of a round.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => at / 4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => at % Length == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Apply(Vector256<byte> value, Vector256<byte> before, Vector256<byte> table,
            Vector256<byte> second, bool taken, int end)
        {
            var both = Avx2.IsSupported ? Avx2.Permute4x64(before.AsInt64(), 0b11_00_11_00)
                : Vector256.Shuffle(before.AsInt64(), Vector256.Create(0L, 3, 0, 3));
            var ops = default(NinoVectors256);
            var flags = ops.Shuffle(both.AsByte(), table);
            return taken ? ops.LessTimes(value, flags) : ops.Times(value, flags);
        }
    }

    /// <summary>
    /// Elements of 12, 20 or 24 bytes under one flag, their first byte, in rounds of 32-byte vectors: no two flags of a
    /// round lie as far into their vectors, so one vector has them all where they were, and a shuffle of it gives any of
    /// the round's its own. A flag may be in the vector before: looked up in each vector alone it takes a second load, or a
    /// second table and lookup.
    /// </summary>
    internal readonly struct FlagsJoined : IVectorStep<Vector256<byte>, OneTableJoined>
    {
        // A bit for each place up to a vector where rounds can start: with an element, or a whole vector into the run, which
        // is what a side that lies on a boundary already asks for.
        private readonly ulong _starts;

        public FlagsJoined(int length)
        {
            ulong starts = 1UL << Vector256<byte>.Count;
            for (int at = 0; at < Vector256<byte>.Count; at += length)
                starts |= 1UL << at;
            _starts = starts;
        }

        public nuint Reach => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => (_starts >> (int)at & 1) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => 0;

        /// <param name="before">The round's flags.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<byte> Apply(Vector256<byte> value, Vector256<byte> before, Vector256<byte> table,
            Vector256<byte> second, bool taken, int end)
        {
            var ops = default(NinoVectors256);
            var flags = ops.Shuffle(before, table);
            return taken ? ops.LessTimes(value, flags) : ops.Times(value, flags);
        }
    }

    /// <summary>
    /// A value lies its own size behind its flag, so the vector loaded that much earlier has the flag of each byte in the
    /// byte's own lane, wherever in an element the lane starts.
    /// </summary>
    internal readonly struct FlagsBefore<TVector, TOps> : IVectorStep<TVector, TwoTablesBehind>
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        private readonly uint _reach, _within, _rows;

        /// <param name="rows">Bytes of the two rows of tables for each place in a lane.</param>
        public FlagsBefore(int reach, int rows)
        {
            _reach = (uint)reach;
            _within = reach == 0 ? 15 : _reach - 1;
            _rows = reach == 0 ? 0 : (uint)(rows / reach); // for each multiple of the reach
        }

        public nuint Reach => _reach;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => reach;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => ((uint)at & _within) == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => (at & 15) * _rows + at;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken, int end)
        {
            var ops = default(TOps);
            TVector flags = ops.Or(ops.Shuffle(before, table), second);
            return taken ? ops.LessTimes(value, flags) : ops.Times(value, flags);
        }
    }

    /// <summary>
    /// The flags of the vector's own lanes and of the 16 bytes before each: two lookups joined, or with one table Arm64's
    /// one lookup in two registers. One in one register for a round's first vector and its last where these have all their
    /// flags in themselves and in the vector before (<see cref="StepTraits.First"/>, <see cref="StepTraits.Last"/>), and
    /// none for a last one whose only flag is a whole lane there (<see cref="StepTraits.OneFlag"/>).
    /// </summary>
    internal readonly struct FlagsAcross<TVector, TOps, TTraits> : IVectorStep<TVector, TTraits>
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
        where TTraits : struct, IStepTraits
    {
        public nuint Reach => 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => (at & 15) == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => at;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken, int end)
        {
            var ops = default(TOps);
            if ((end & StepTraits.Last) != 0 && (Unsafe.SizeOf<TTraits>() & StepTraits.OneFlag) != 0)
                return ops.TimesLane(value, before, Unsafe.SizeOf<TTraits>() / StepTraits.Lane);
            TVector flags;
            if ((end & StepTraits.First) != 0)
                flags = ops.Shuffle(value, table);
            else if ((end & StepTraits.Last) != 0 && (Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                flags = ops.Shuffle(before, second);
            else if ((end & StepTraits.Last) != 0)
                flags = ops.Shuffle(before, table);
            else if ((Unsafe.SizeOf<TTraits>() & StepTraits.Second) != 0)
                flags = ops.Or(ops.Shuffle(value, table), ops.Shuffle(before, second));
            else
                flags = ops.ShuffleTwo(before, value, table);
            return taken ? ops.LessTimes(value, flags) : ops.Times(value, flags);
        }
    }

    /// <summary>
    /// Elements of whole 32-bit lanes under one flag, their first byte, from any lane on: each lane given its element's
    /// first one, from its line or the one before (vpermt2d), and each byte of it that one's first (vpshufb), the flag.
    /// </summary>
    internal readonly struct FlagLines : IVectorStep<Vector512<byte>, TwoTablesCarried>
    {
        /// <summary>
        /// Bytes from one place's two rows of tables to the next one's: a shift, with room for rounds of six vectors.
        /// </summary>
        internal const int Rows = 1024;

        // Four bits for each 32-bit lane of a line: its place in an element where a run starts with the line.
        private readonly ulong _phases;

        /// <param name="length">Bytes of an element, 64 at most.</param>
        public FlagLines(int length)
        {
            ulong phases = 0;
            for (int at = 0; at < NinoVectorPass.Line; at += 4)
                phases |= (ulong)(at % length / 4) << at;
            _phases = phases;
        }

        public nuint Reach => 64;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => 64;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => (at & 3) == 0;

        // Looked up, not divided: the loop's first tables wait for it, and 32-bit divisions take 10 to 15 cycles.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => (nuint)((uint)(_phases >> (int)at) & 15) * Rows;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> Apply(Vector512<byte> value, Vector512<byte> before, Vector512<byte> table,
            Vector512<byte> second, bool taken, int end)
        {
            var ops = default(NinoVectors512);
            var flags = ops.Shuffle(NinoVectors512.PermuteTwo(before, value, table, words: true), second);
            return taken ? ops.LessTimes(value, flags) : ops.Times(value, flags);
        }
    }
#endif
}
