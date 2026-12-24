#if NET8_0_OR_GREATER
using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics.Wasm;
#endif
using System.Runtime.Intrinsics.X86;

namespace Nino.Core.Internal
{
    /// <summary>
    /// Expands a packed unsigned word and a signed 16-bit field into two memory lanes. A failed
    /// range check asks the scalar reader to handle the edges and report invalid input.
    /// </summary>
    internal sealed class NinoSignedLanePlan
    {
        private readonly Vector128<byte> _first, _last;
        private readonly Vector256<byte> _pair;
        private readonly Vector512<byte> _wide;
        private readonly Vector128<int> _sign;
        private readonly Vector128<ulong> _lower, _range, _keep;

        public NinoSignedLanePlan(int wordAt, int wireWord, int wireSigned, int stride,
            long lower, ulong range, int maxSigned)
        {
            _first = ShuffleMask(wordAt, wireWord, wireSigned, 0);
            _last = ShuffleMask(wordAt, wireWord, wireSigned, 16 - stride);
            _pair = Vector256.Create(_first, _last);
            _wide = WideShuffleMask(wordAt, wireWord, wireSigned, stride);
            bool wordFirst = wordAt == 0;
            _sign = (wordFirst ? Vector128.Create(0UL, (ulong)uint.MaxValue) :
                Vector128.Create((ulong)uint.MaxValue, 0UL)).AsInt32();
            ulong signed = unchecked((ulong)(-(long)maxSigned << 16));
            _lower = wordFirst ? Vector128.Create((ulong)lower, signed) : Vector128.Create(signed, (ulong)lower);
            var signedRange = (ulong)(2 * maxSigned) << 16;
            _range = wordFirst ? Vector128.Create(range, signedRange) : Vector128.Create(signedRange, range);
            _keep = wordFirst ? Vector128.Create(ulong.MaxValue, uint.MaxValue) :
                Vector128.Create((ulong)uint.MaxValue, ulong.MaxValue);
        }

        private static Vector128<byte> ShuffleMask(int wordAt, int wireWord, int wireSigned, int at)
        {
            Span<byte> mask = stackalloc byte[16];
            mask.Fill(0xFF);
            for (int i = 0; i < 8; i++)
                mask[wordAt + i] = (byte)(at + wireWord + i);
            mask[10 - wordAt] = (byte)(at + wireSigned);
            mask[11 - wordAt] = (byte)(at + wireSigned + 1);
            return Vector128.LoadUnsafe(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(mask));
        }

        private static Vector512<byte> WideShuffleMask(int wordAt, int wireWord, int wireSigned, int stride)
        {
            Span<byte> mask = stackalloc byte[64];
            mask.Fill(0xFF);
            int second = 4 * stride - 32;
            byte Index(int at) => (byte)(at < 32 ? at : at + 32 - second);
            for (int lane = 0; lane < 4; lane++)
            {
                int at = lane * stride, to = lane * 16;
                for (int i = 0; i < 8; i++)
                    mask[to + wordAt + i] = Index(at + wireWord + i);
                mask[to + 10 - wordAt] = Index(at + wireSigned);
                mask[to + 11 - wordAt] = Index(at + wireSigned + 1);
            }
            return Vector512.LoadUnsafe(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(mask));
        }

        private readonly struct CheckedCopy;
        private readonly struct CheckOnly;
        private readonly struct UncheckedCopy;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadPrivate(ref byte source, ref byte target, int count, int stride) =>
            Move<CheckedCopy>(ref source, ref target, count, stride);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryValidate(ref byte source, int count, int stride) =>
            count >= 2 && Move<CheckOnly>(ref source, ref source, count, stride);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadValidated(ref byte source, ref byte target, int count, int stride) =>
            Move<UncheckedCopy>(ref source, ref target, count, stride);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Move<TMode>(ref byte source, ref byte target, int count, int stride) where TMode : struct
        {
            if (Avx512Vbmi.IsSupported && NinoSimd.Prefer512 && count >= 4)
                return Move512<TMode>(ref source, ref target, count, stride);
            if (Avx2.IsSupported)
                return Move256<TMode>(ref source, ref target, count, stride);
            return (AdvSimd.Arm64.IsSupported || Ssse3.IsSupported) &&
                   Move128<TMode>(ref source, ref target, count, stride);
        }

        internal bool Read128(ref byte source, ref byte target, int count, int stride) =>
            Move128<CheckedCopy>(ref source, ref target, count, stride);

        internal bool Read256(ref byte source, ref byte target, int count, int stride) =>
            Move256<CheckedCopy>(ref source, ref target, count, stride);

        internal bool Read512(ref byte source, ref byte target, int count, int stride) =>
            Move512<CheckedCopy>(ref source, ref target, count, stride);

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private bool Move128<TMode>(ref byte source, ref byte target, int count, int stride) where TMode : struct
        {
            var first = _first;
            var last = _last;
            var sign = _sign;
            var lower = _lower;
            var range = _range;
            var keep = _keep;
            var bad = Vector128<ulong>.Zero;
            int step = 2 * stride;
            while (count >= 4)
            {
                var x = Pair128<TMode>(ref source, ref target, step, first, last, sign, lower, range, keep);
                var y = Pair128<TMode>(ref Unsafe.Add(ref source, step), ref Unsafe.Add(ref target, 32),
                    step, first, last, sign, lower, range, keep);
                bad |= x | y;
                source = ref Unsafe.Add(ref source, 2 * step);
                target = ref Unsafe.Add(ref target, 64);
                count -= 4;
            }
            if (count >= 2)
                bad |= Pair128<TMode>(ref source, ref target, step, first, last, sign, lower, range, keep);
            if ((count & 1) != 0)
            {
                // Overlap an adjacent slot when an odd run has a final single slot.
                int tail = count - 2;
                bad |= Pair128<TMode>(ref Unsafe.Add(ref source, tail * stride), ref Unsafe.Add(ref target, tail * 16),
                    step, first, last, sign, lower, range, keep);
            }
            return (bad & Vector128.Create(1UL << 63)) == Vector128<ulong>.Zero;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ulong> Pair128<TMode>(ref byte input, ref byte output, int step, Vector128<byte> first,
            Vector128<byte> last, Vector128<int> sign, Vector128<ulong> lower, Vector128<ulong> range, Vector128<ulong> keep)
            where TMode : struct
        {
            var a = Shuffle128(Vector128.LoadUnsafe(ref input), first);
            var b = Shuffle128(Vector128.LoadUnsafe(ref input, (nuint)(step - 16)), last);
            if (typeof(TMode) != typeof(CheckOnly))
            {
                Vector128.ConditionalSelect(sign, a.AsInt32() >> 16, a.AsInt32()).AsByte().StoreUnsafe(ref output);
                Vector128.ConditionalSelect(sign, b.AsInt32() >> 16, b.AsInt32()).AsByte().StoreUnsafe(ref output, 16);
            }
            if (typeof(TMode) == typeof(UncheckedCopy))
                return default;
            return Check128(a, lower, range, keep) | Check128(b, lower, range, keep);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Shuffle128(Vector128<byte> input, Vector128<byte> mask) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(input, mask)
                : Ssse3.IsSupported ? Ssse3.Shuffle(input, mask) : Vector128.Shuffle(input, mask);

        // Check the signed field while it is still in the high half of its 32-bit lane.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ulong> Check128(Vector128<byte> value, Vector128<ulong> lower,
            Vector128<ulong> range, Vector128<ulong> keep)
        {
            var distance = (value.AsUInt64() - lower) & keep;
            return AdvSimd.Arm64.IsSupported
                ? Vector128.GreaterThan(distance, range)
                : distance | (range - distance);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private bool Move256<TMode>(ref byte source, ref byte target, int count, int stride) where TMode : struct
        {
            var mask = _pair;
            var sign = Vector256.Create(_sign, _sign);
            var lower = Vector256.Create(_lower, _lower);
            var range = Vector256.Create(_range, _range);
            var keep = Vector256.Create(_keep, _keep);
            var bad = Vector256<ulong>.Zero;
            int step = 2 * stride;
            while (count >= 4)
            {
                var x = Pair256<TMode>(ref source, ref target, step, mask, sign, lower, range, keep);
                var y = Pair256<TMode>(ref Unsafe.Add(ref source, step), ref Unsafe.Add(ref target, 32),
                    step, mask, sign, lower, range, keep);
                bad |= x | y;
                source = ref Unsafe.Add(ref source, 2 * step);
                target = ref Unsafe.Add(ref target, 64);
                count -= 4;
            }
            if (count >= 2)
                bad |= Pair256<TMode>(ref source, ref target, step, mask, sign, lower, range, keep);
            if ((count & 1) != 0)
            {
                int tail = count - 2;
                bad |= Pair256<TMode>(ref Unsafe.Add(ref source, tail * stride), ref Unsafe.Add(ref target, tail * 16),
                    step, mask, sign, lower, range, keep);
            }
            return (bad & Vector256.Create(1UL << 63)) == Vector256<ulong>.Zero;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<ulong> Pair256<TMode>(ref byte input, ref byte output, int step,
            Vector256<byte> mask, Vector256<int> sign, Vector256<ulong> lower, Vector256<ulong> range, Vector256<ulong> keep)
            where TMode : struct
        {
            var a = Vector128.LoadUnsafe(ref input);
            var b = Vector128.LoadUnsafe(ref input, (nuint)(step - 16));
            var raw = Avx2.IsSupported ? Avx2.Shuffle(Vector256.Create(a, b), mask)
                : Vector256.Create(Vector128.Shuffle(a, mask.GetLower()), Vector128.Shuffle(b, mask.GetUpper()));
            if (typeof(TMode) != typeof(CheckOnly))
                Vector256.ConditionalSelect(sign, raw.AsInt32() >> 16, raw.AsInt32()).AsByte().StoreUnsafe(ref output);
            if (typeof(TMode) == typeof(UncheckedCopy))
                return default;
            var distance = (raw.AsUInt64() - lower) & keep;
            return distance | (range - distance);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private bool Move512<TMode>(ref byte source, ref byte target, int count, int stride) where TMode : struct
        {
            var mask = _wide;
            var sign = NinoSimd.Broadcast128To512(_sign.AsUInt64()).AsInt32();
            var lower = NinoSimd.Broadcast128To512(_lower);
            var range = NinoSimd.Broadcast128To512(_range);
            var keep = NinoSimd.Broadcast128To512(_keep);
            var bad = Vector512<ulong>.Zero;
            int end = count - 4;
            for (int i = 0;; i = Math.Min(i + 4, end))
            {
                ref byte input = ref Unsafe.Add(ref source, i * stride);
                var raw = Vector512.Shuffle(Vector512.Create(Vector256.LoadUnsafe(ref input),
                    Vector256.LoadUnsafe(ref input, (nuint)(4 * stride - 32))), mask);
                if (typeof(TMode) != typeof(CheckOnly))
                    Vector512.ConditionalSelect(sign, raw.AsInt32() >> 16, raw.AsInt32()).AsByte()
                        .StoreUnsafe(ref target, (nuint)i * 16);
                if (typeof(TMode) != typeof(UncheckedCopy))
                {
                    var distance = (raw.AsUInt64() - lower) & keep;
                    bad |= distance | (range - distance);
                }
                if (i == end)
                    break;
            }
            return (bad & Vector512.Create(1UL << 63)) == Vector512<ulong>.Zero;
        }
    }

    // The lane plan; the plan's static fields stay in NinoBlockPlan.cs, in initialization order.
    internal static partial class NinoBlockPlan<T, TFormatter> where TFormatter : struct, INinoFormatter<T>
    {
        /// <summary>
        /// Values moved a group at a time without AVX-512, in the direction of <typeparamref name="TDirection"/>:
        /// each vector written (32 bytes with AVX2, else 16: SSSE3, Arm64, WebAssembly on .NET 10) is made of 16-byte
        /// lanes, each the bytes of at most two 16-byte windows of the source shuffled within the lane (vpshufb issues
        /// twice a cycle on Zen 3 and Intel since Ice Lake, where cross-lane permutes issue once). The windows are at
        /// fixed offsets from the group's first value, so a load can start before it or reach past it. Stores start
        /// on a vector boundary where values allow it, else are unaligned.
        /// </summary>
        internal static class LanePlan<TDirection> where TDirection : struct, INinoDirection
        {
            // Before the constants read from it (static fields initialize in order).
            private static readonly NinoLanes Plan = Solve();

            /// <summary>Whether values are moved this way.</summary>
            public static readonly bool Enabled = Plan != null;

            /// <summary>The vector width (32 or 16), the values a group, and its vectors (1 to 4).</summary>
            public static readonly int Width = Plan?.Width ?? 0, Group = Plan?.Group ?? 0, Vectors = Plan?.Vectors ?? 0;

            /// <summary>The first value a group may start at: its windows start inside the source.</summary>
            public static readonly int Start = Plan?.Start ?? 0;

            private static readonly int End = Plan?.End ?? 0;

            /// <summary>Six five-byte blocks per 32-byte store, with all loads inside their six values.</summary>
            public static readonly bool SixValuesPerStore =
                Width == 32 && Group == 6 && Vectors == 1 && Start == 0 && End <= 48;

            /// <summary>Arm64: the group's windows load once, on the 16-byte grid (NinoLanes.Gridded).</summary>
            public static readonly bool Gridded = Plan?.Gridded() == true;

            private static readonly int GridLoads = Gridded ? Plan.GridLoads() : 0;

            /// <summary>Whether a <see cref="Gridded"/> group loads bytes 16 <paramref name="k"/> to 16
            /// <paramref name="k"/> + 15.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Loads(int k) => (GridLoads & (1 << k)) != 0;

            // The windows of each vector (Window); NinoLanes.None for a second load not taken.
            private static readonly int W0 = Get(0), W1 = Get(1), W2 = Get(2), W3 = Get(3), W4 = Get(4), W5 = Get(5),
                W6 = Get(6), W7 = Get(7), W8 = Get(8), W9 = Get(9), W10 = Get(10), W11 = Get(11), W12 = Get(12),
                W13 = Get(13), W14 = Get(14), W15 = Get(15);

            /// <summary>The shuffle indices of each vector's first and second load (Arm64: of both, in the
            /// first).</summary>
            public static readonly Vector256<byte>[] Masks32 = Plan?.Masks32() ?? new Vector256<byte>[8];

            /// <inheritdoc cref="Masks32"/>
            public static readonly Vector128<byte>[] Masks16 = Plan?.Masks16() ?? new Vector128<byte>[8];

            /// <summary>
            /// Reads: whether the groups check the bools of the blocks they move (<see cref="Bools"/>) in the same
            /// pass, in place of the strided pass before them (NinoBlockCollections.LanesChecked; AVX-512 CPUs take
            /// <see cref="ReadPlan{TPhase}.Checks"/> instead). 32-byte groups only: on Arm64, Lanes16 is at the edge of
            /// the JIT's inlining budget. Not for values that <see cref="Shuffles"/> moves after the groups without a
            /// look; the others are read one at a time, through ReadBlock, which checks them.
            /// </summary>
            public static readonly bool Checks = Plan is { Width: 32 } && typeof(TDirection) == typeof(NinoReads) &&
                                                 Bools != null && !Shuffles && !ReadPlan<NinoPhase0>.Enabled;

            /// <summary>
            /// For each vector of <see cref="Checks"/>, 0xFE at the bools of the values in it (fields: the JIT reads
            /// each where it is used, vpand's memory operand).
            /// </summary>
            public static readonly Vector256<byte> BoolsA = BoolMask(0), BoolsB = BoolMask(1), BoolsC = BoolMask(2),
                BoolsD = BoolMask(3);

            private static Vector256<byte> BoolMask(int vector) =>
                Checks ? Vector256.Create(Plan.Bools(vector, Bools, NinoBlockCollections.FixedSize<T, TFormatter>())) : default;

            private static int Get(int index) => Plan == null ? 0 : Plan.Windows[index];

            /// <summary>
            /// Where lane <paramref name="lane"/> of load <paramref name="load"/> of vector <paramref name="vector"/>
            /// starts, from the group's first value. Constants in, a constant out.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static int Window(int vector, int load, int lane)
            {
                int index = vector * 4 + load * 2 + lane;
                return index switch
                {
                    0 => W0, 1 => W1, 2 => W2, 3 => W3, 4 => W4, 5 => W5, 6 => W6, 7 => W7, 8 => W8, 9 => W9,
                    10 => W10, 11 => W11, 12 => W12, 13 => W13, 14 => W14, _ => W15
                };
            }

            /// <summary>
            /// Whether <paramref name="count"/> values hold three groups past <see cref="Start"/> (and the values moved
            /// alone to align the stores): fewer are moved one at a time.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Worth(int count) => Enabled && count >= Start + 3 * Group + 2;

            /// <summary>
            /// The last of <paramref name="count"/> values a group may start at: its loads stay inside the source
            /// (<paramref name="from"/> bytes a value) and its stores inside the destination (<paramref name="to"/>
            /// bytes a value).
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static int Last(int count, int from, int to)
            {
                long loads = ((long)count * from - End) / from;
                long stores = ((long)count * to - Vectors * Width) / to;
                return (int)Math.Min(loads, stores);
            }

            private static NinoLanes Solve()
            {
                if (Map == null || IsMemory || NinoBlockCollections.FixedSize<T, TFormatter>() > Unsafe.SizeOf<T>())
                    return null;
                bool shuffles = Ssse3.IsSupported || AdvSimd.Arm64.IsSupported;
#if NET10_0_OR_GREATER
                shuffles |= PackedSimd.IsSupported;
#endif
                int width = Avx2.IsSupported ? 32 : shuffles ? 16 : 0;
                if (width == 0)
                    return null;
                bool writes = typeof(TDirection) == typeof(NinoWrites);
                // Partial groups where nothing else moves several values at a time: without AVX-512 VBMI, and with it
                // for values its group and 64-byte permutes do not take (more than 16 bytes in memory: 1,000 values of
                // 24 bytes, 15-byte blocks, took 1.7 us written one at a time on an AVX-512 Xeon, 0.43 us in groups);
                // on Arm64 for values its 64-byte permutes do not take (more than 8 bytes in memory: the same 1,000
                // values took 1.44 us written one at a time on GitHub's Neoverse-N2 runners, MemoryPack 0.39 us).
                bool others = Permutes || (writes ? Groups || PerPair > 0 : ReadPlan<NinoPhase0>.Enabled);
                var plan = NinoLanes.Solve(width, Bytes, writes, AdvSimd.Arm64.IsSupported,
                    AdvSimd.Arm64.IsSupported ? !others : !Avx512Vbmi.IsSupported || !others);
                // A value a group is what Shuffles does already, without the group loop around it.
                return plan is { Group: 1 } && Shuffles ? null : plan;
            }
        }
    }
}
#endif
