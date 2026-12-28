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
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken) =>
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
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken)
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
            Vector256<byte> second, bool taken)
        {
            var both = Avx2.IsSupported ? Avx2.Permute4x64(before.AsInt64(), 0b11_00_11_00)
                : Vector256.Shuffle(before.AsInt64(), Vector256.Create(0L, 3, 0, 3));
            var ops = default(NinoVectors256);
            var flags = ops.Shuffle(both.AsByte(), table);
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
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken)
        {
            var ops = default(TOps);
            TVector flags = ops.Or(ops.Shuffle(before, table), second);
            return taken ? ops.LessTimes(value, flags) : ops.Times(value, flags);
        }
    }

    /// <summary>
    /// The flags of the vector's own lanes and of the 16 bytes before each: two lookups joined, or with one table Arm64's
    /// one lookup in two registers.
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
        public TVector Apply(TVector value, TVector before, TVector table, TVector second, bool taken)
        {
            var ops = default(TOps);
            TVector flags = (Unsafe.SizeOf<TTraits>() & StepTraits.Second) == 0 ? ops.ShuffleTwo(before, value, table)
                : ops.Or(ops.Shuffle(value, table), ops.Shuffle(before, second));
            return taken ? ops.LessTimes(value, flags) : ops.Times(value, flags);
        }
    }

    /// <summary>
    /// Elements of whole 32-bit lanes under one flag, their first byte, from any lane on: each lane given its element's
    /// first one, from its line or the one before (vpermt2d), whose lowest bit is the flag; that bit spread over the lane
    /// keeps it. AVX-512F alone, one operation of a line's four on port 5.
    /// </summary>
    internal readonly struct FlagLines : IVectorStep<Vector512<byte>, TwoTablesCarried>
    {
        private readonly uint _length, _rows;

        /// <param name="rows">Bytes of the two rows of tables for each place in an element.</param>
        public FlagLines(int length, int rows)
        {
            _length = (uint)length;
            _rows = (uint)rows;
        }

        public nuint Reach => 64;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint ReachAt(nuint at, nuint reach) => 64;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool StartsAt(nuint at) => (at & 3) == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public nuint Phase(nuint at) => (uint)at % _length / 4 * _rows;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector512<byte> Apply(Vector512<byte> value, Vector512<byte> before, Vector512<byte> table,
            Vector512<byte> second, bool taken)
        {
            Vector512<uint> line = value.AsUInt32(), last = before.AsUInt32(), index = table.AsUInt32(),
                kept = second.AsUInt32();
            var flags = Avx512F.IsSupported ? Avx512F.PermuteVar16x32x2(last, index, line)
                : Vector512.Shuffle(last, index) | Vector512.Shuffle(line, index - Vector512.Create(16u));
            var present = Vector512.ShiftRightArithmetic(Vector512.ShiftLeft(flags, 31).AsInt32(), 31).AsUInt32();
            if (taken)
                return (line & ~(present & kept)).AsByte();
            return (Avx512F.IsSupported ? Avx512F.TernaryLogic(line, present, kept, 0x80)
                : line & present & kept).AsByte();
        }
    }
#endif
}
