#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The constants that check and widen the signed fields (<see cref="NinoSignedField"/>) a vector holds. A shuffle
    /// leaves each short alone in its 32-bit lane, and one bias serves both jobs: added to the 16-bit lanes it moves
    /// every field's valid range down to zero, so that the largest 32-bit lanes of a run tell, after the loop, whether
    /// all were in range; subtracted from the 32-bit lanes it gives the word back and leaves the short sign-extended.
    /// The check costs one operation a vector on top of the widening.
    /// <para>A word is checked by its top 16 bits, which turns away the ends of its range too: a run with one of those
    /// is read again by the exact scalar reader, which accepts it.</para>
    /// </summary>
    internal readonly struct NinoSignedMasks<TVector>(TVector bias, TVector limit) where TVector : struct
    {
        /// <summary>What is added to the 16-bit lanes, and the most the 32-bit lanes may then hold.</summary>
        public readonly TVector Bias = bias, Limit = limit;

        /// <summary>
        /// Those of a vector that starts <paramref name="at"/> bytes into consecutive values of
        /// <paramref name="size"/> bytes.
        /// </summary>
        public static NinoSignedMasks<TVector> Of(IReadOnlyList<NinoSignedField> fields, int at, int size)
        {
            int lanes = Unsafe.SizeOf<TVector>() / sizeof(ulong);
            Span<ulong> bias = stackalloc ulong[lanes];
            Span<ulong> limit = stackalloc ulong[lanes];
            for (int lane = 0; lane < lanes; lane++)
                NinoSignedField.Check(fields, (at + lane * sizeof(ulong)) % size, out bias[lane], out limit[lane]);
            return new(MemoryMarshal.Read<TVector>(MemoryMarshal.AsBytes(bias)),
                MemoryMarshal.Read<TVector>(MemoryMarshal.AsBytes(limit)));
        }
    }

    /// <summary>A signed run checked while it is copied: false, with part of it stored, where a value is out of
    /// range.</summary>
    internal readonly struct NinoCheckedCopy;

    /// <summary>A signed run checked, nothing stored.</summary>
    internal readonly struct NinoCheckOnly;

    /// <summary>A signed run that has been checked, copied.</summary>
    internal readonly struct NinoUncheckedCopy;

    /// <summary>
    /// A vector of a signed value stored with its shorts widened, and its largest lanes kept for the check behind the
    /// loop, as <typeparamref name="TMode"/> says. The biases are fields, which the loop keeps in registers.
    /// </summary>
    internal readonly struct NinoSignedStore<TMode, TVector, TOps> : INinoStore<NinoSignedStore<TMode, TVector, TOps>, TVector>
        where TMode : struct
        where TVector : struct
        where TOps : struct, INinoVectors<TVector>
    {
        private readonly TVector _a, _b, _c, _d;

        // Inlined: a call would leave the biases on the stack.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NinoSignedStore(NinoSignedMasks<TVector>[] signed)
        {
            _a = signed[0].Bias;
            _b = signed[1].Bias;
            _c = signed[2].Bias;
            _d = signed[3].Bias;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NinoSignedStore<TMode, TVector, TOps> Create(NinoSignedMasks<TVector>[] signed) => new(signed);

        public static bool Stores
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => typeof(TMode) != typeof(NinoCheckOnly);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Store(TVector value, int vector, ref byte destination, nuint offset, ref TVector seen)
        {
            var biased = Widen(value, vector == 0 ? _a : vector == 1 ? _b : vector == 2 ? _c : _d, ref destination, offset);
            if (typeof(TMode) != typeof(NinoUncheckedCopy))
                seen = default(TOps).MaxInts(seen, biased);
        }

        /// <summary>Stores a vector whose shorts lie alone in their lanes, and gives it biased, for the check.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TVector Widen(TVector value, TVector bias, ref byte destination, nuint offset)
        {
            var ops = default(TOps);
            var biased = ops.AddShorts(value, bias);
            if (Stores)
                ops.Store(ops.SubtractInts(biased, bias), ref destination, offset);
            return biased;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Valid(in NinoSeen<TVector> seen, NinoSignedMasks<TVector>[] signed, int vectors)
        {
            var ops = default(TOps);
            return typeof(TMode) == typeof(NinoUncheckedCopy) ||
                   ops.Within(seen.A, signed[0].Limit) &&
                   (vectors < 2 || ops.Within(seen.B, signed[1].Limit)) &&
                   (vectors < 3 || ops.Within(seen.C, signed[2].Limit)) &&
                   (vectors < 4 || ops.Within(seen.D, signed[3].Limit));
        }
    }

    /// <summary>
    /// Reads values that fill one 16-byte lane and have one signed field (10-byte blocks): two a group, or four by one
    /// byte permute, from loads that end where the group's blocks do, so that no value of a run is left to read alone.
    /// </summary>
    internal sealed class NinoSignedLane
    {
        private const int WireSize = 10, MemorySize = 16;

        private readonly Tables<Vector128<byte>> _pair;
        private readonly Tables<Vector256<byte>> _wide;
        private readonly Tables<Vector512<byte>> _four;

        private NinoSignedLane(NinoBlockBytes bytes, IReadOnlyList<NinoSignedField> fields)
        {
            var indices = bytes.Indices(4, 64);
            var first = Vector128.Create(indices.AsSpan(0, 16));
            // The two loads of a pair span exactly two blocks: the second starts inside the first's.
            var second = first + Vector128.Create((byte)(16 - WireSize));
            // A permute of 64 bytes reads the low six bits of an index alone: the padding is cleared behind it.
            var kept = new byte[indices.Length];
            for (int i = 0; i < indices.Length; i++)
            {
                kept[i] = indices[i] < 64 ? (byte)0xFF : (byte)0;
                if (indices[i] is >= 32 and < 64)
                    indices[i] += 64 - 4 * WireSize;
            }

            _pair = new(first, second, fields);
            _wide = new(Vector256.Create(first, second), default, fields);
            _four = new(Vector512.Create(indices), Vector512.Create(kept), fields);
        }

        /// <summary>The reader of values like that, else null.</summary>
        public static NinoSignedLane Create(NinoBlockBytes bytes, IReadOnlyList<NinoSignedField> fields) =>
            fields.Count == 1 && bytes.MemorySize == MemorySize && bytes.Size == WireSize ? new(bytes, fields) : null;

        /// <summary>
        /// Reads the <paramref name="count"/> values, 2 or more, or checks them: false where one is out of the range the
        /// vectors know, or without vectors for it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Read<TMode>(ref byte source, ref byte target, int count) where TMode : struct
        {
            if (Avx512Vbmi.IsSupported && NinoSimd.Prefer512 && count >= 4)
                return Read512<TMode>(ref source, ref target, count);
            if (Avx2.IsSupported)
                return Read256<TMode>(ref source, ref target, count);
            return NinoLanes.IsSupported && Read128<TMode>(ref source, ref target, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal bool Read128<TMode>(ref byte source, ref byte target, int count) where TMode : struct =>
            Run<TMode, Vector128<byte>, NinoVectors128>(_pair, ref source, ref target, count);

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal bool Read256<TMode>(ref byte source, ref byte target, int count) where TMode : struct =>
            Run<TMode, Vector256<byte>, NinoVectors256>(_wide, ref source, ref target, count);

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal bool Read512<TMode>(ref byte source, ref byte target, int count) where TMode : struct =>
            Run<TMode, Vector512<byte>, NinoVectors512>(_four, ref source, ref target, count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Run<TMode, TVector, TOps>(Tables<TVector> tables, ref byte source, ref byte target, int count)
            where TMode : struct
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            NinoSeen<TVector> seen = default;
            var group = new Group<TMode, TVector, TOps>(tables);
            if (count < 2 * group.Values)
                NinoGroupPass.Ends(group, ref source, ref target, count - group.Values, ref seen);
            else
                NinoGroupPass.Run(new NinoTwoGroups<Group<TMode, TVector, TOps>, TVector>(group), ref source, ref target,
                    count - 2 * group.Values, ref seen);
            return typeof(TMode) == typeof(NinoUncheckedCopy) || default(TOps).Within(seen.A, tables.Signed.Limit);
        }

        /// <summary>The shuffles of a group's one or two vectors (64 bytes: the one, and the bytes it keeps), and what
        /// checks them.</summary>
        private sealed class Tables<TVector>(TVector first, TVector second, IReadOnlyList<NinoSignedField> fields)
            where TVector : struct
        {
            public readonly TVector First = first, Second = second;
            public readonly NinoSignedMasks<TVector> Signed = NinoSignedMasks<TVector>.Of(fields, 0, MemorySize);
        }

        private readonly struct Group<TMode, TVector, TOps> : INinoGroup<TVector>
            where TMode : struct
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            private readonly TVector _first, _second, _bias;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Group(Tables<TVector> tables)
            {
                _first = tables.First;
                _second = tables.Second;
                _bias = tables.Signed.Bias;
            }

            public int Values => typeof(TVector) == typeof(Vector512<byte>) ? 4 : 2;

            public int From => WireSize;

            public int To => NinoSignedStore<TMode, TVector, TOps>.Stores ? MemorySize : 0;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Move(ref byte source, ref byte destination, int skip, ref NinoSeen<TVector> seen)
            {
                var ops = default(TOps);
                int from = skip * WireSize, to = skip * MemorySize;
                TVector widened;
                if (typeof(TVector) == typeof(Vector512<byte>))
                {
                    // Not Vector512.Create(low, high): it goes through a local that stays on the stack over the loop.
                    var blocks = Vector256.LoadUnsafe(ref source, (nuint)from).ToVector512Unsafe()
                        .WithUpper(Vector256.LoadUnsafe(ref source, (nuint)(from + 4 * WireSize - 32)));
                    blocks = NinoVectors512.Permute(blocks, Unsafe.BitCast<TVector, Vector512<byte>>(_first), words: false) &
                             Unsafe.BitCast<TVector, Vector512<byte>>(_second);
                    widened = Widen(Unsafe.BitCast<Vector512<byte>, TVector>(blocks), ref destination, (nuint)to);
                }
                else if (typeof(TVector) == typeof(Vector256<byte>))
                {
                    var blocks = Vector256.Create(Vector128.LoadUnsafe(ref source, (nuint)from),
                        Vector128.LoadUnsafe(ref source, (nuint)(from + 2 * WireSize - 16)));
                    widened = Widen(ops.Shuffle(Unsafe.BitCast<Vector256<byte>, TVector>(blocks), _first),
                        ref destination, (nuint)to);
                }
                else
                {
                    var first = Widen(ops.Shuffle(ops.Load(ref source, (nuint)from), _first), ref destination, (nuint)to);
                    var second = Widen(ops.Shuffle(ops.Load(ref source, (nuint)(from + 2 * WireSize - 16)), _second),
                        ref destination, (nuint)(to + 16));
                    widened = typeof(TMode) == typeof(NinoUncheckedCopy) ? first : ops.MaxInts(first, second);
                }

                if (typeof(TMode) != typeof(NinoUncheckedCopy))
                    seen.A = ops.MaxInts(seen.A, widened);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private TVector Widen(TVector value, ref byte destination, nuint offset) =>
                NinoSignedStore<TMode, TVector, TOps>.Widen(value, _bias, ref destination, offset);
        }
    }
}
#endif
