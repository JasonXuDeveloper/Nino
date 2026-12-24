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
    // The same signed byte map supplies both the general lane solver and the short overlapping windows.
    // A whole 16-byte lane needs just one shuffle, and four such lanes fit one VBMI permute.
    internal sealed class NinoSignedLanePlan
    {
        internal readonly NinoBlockBytes Bytes;
        internal readonly bool WholeLane;
        private readonly Vector128<byte> _first, _last;
        private readonly Vector512<byte> _wide;
        private readonly Vector128<int> _sign;
        private readonly Vector128<ulong> _lower, _range, _keep;

        internal NinoSignedLanePlan(NinoBlockBytes bytes, System.Collections.Generic.IReadOnlyList<NinoSignedField> fields)
        {
            Bytes = bytes.ForSignedReads(fields);
            if (Bytes == null || fields.Count != 1 || bytes.MemorySize != 16 || bytes.Size != 10)
                return;

            WholeLane = true;
            var field = fields[0];
            var indices = Bytes.Indices(false, 4, 64);
            _first = Vector128.Create(indices.AsSpan(0, 16));
            // The two loads span exactly two wire values. The second starts inside the first.
            _last = _first + Vector128.Create((byte)(16 - bytes.Size));
            for (int i = 0; i < indices.Length; i++)
                if (indices[i] >= 32 && indices[i] < 64)
                    indices[i] += (byte)(64 - 4 * bytes.Size);
            _wide = Vector512.Create(indices);
            bool wordFirst = field.Word == 0;
            _sign = (wordFirst ? Vector128.Create(0UL, (ulong)uint.MaxValue) :
                Vector128.Create((ulong)uint.MaxValue, 0UL)).AsInt32();
            ulong signed = unchecked((ulong)(-(long)field.Limit << 16));
            _lower = wordFirst ? Vector128.Create((ulong)field.Lower, signed) : Vector128.Create(signed, (ulong)field.Lower);
            var signedRange = (ulong)(2 * field.Limit) << 16;
            _range = wordFirst ? Vector128.Create(field.Range, signedRange) : Vector128.Create(signedRange, field.Range);
            // As uints: .NET 8's unoptimized Arm64 code makes both halves of the ulong constant
            // (uint.MaxValue, ulong.MaxValue) all ones, and every valid offset below zero would be rejected.
            _keep = (wordFirst ? Vector128.Create(uint.MaxValue, uint.MaxValue, uint.MaxValue, 0U) :
                Vector128.Create(uint.MaxValue, 0U, uint.MaxValue, uint.MaxValue)).AsUInt64();
        }

        internal readonly struct CheckedCopy;
        internal readonly struct CheckOnly;
        internal readonly struct UncheckedCopy;

        internal interface IWindow<TVector> where TVector : struct
        {
            TVector Read(ref byte source, ref byte target);
        }

        // Only complete windows enter this loop. The last window may overlap earlier values, but never
        // extends past either run. For mapped groups the caller bounds the last start by the solver.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Move<TWindow, TVector, TOps>(TWindow window, ref byte source, ref byte target,
            int count, int group, int stride, int memory)
            where TWindow : struct, IWindow<TVector>
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            TVector bad = default;
            int step = group * stride, store = group * memory;
            while (count >= 2 * group)
            {
                var a = window.Read(ref source, ref target);
                var b = window.Read(ref Unsafe.Add(ref source, step), ref Unsafe.Add(ref target, store));
                bad = ops.Or(bad, ops.Or(a, b));
                source = ref Unsafe.Add(ref source, 2 * step);
                target = ref Unsafe.Add(ref target, 2 * store);
                count -= 2 * group;
            }
            if (count >= group)
                bad = ops.Or(bad, window.Read(ref source, ref target));
            if (count != 0 && count != group)
            {
                int tail = count - group;
                bad = ops.Or(bad, window.Read(ref Unsafe.Add(ref source, tail * stride),
                    ref Unsafe.Add(ref target, tail * memory)));
            }
            return !ops.HasMaskedBits(bad, Vector128.Create(1UL << 63));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Read<TMode>(ref byte source, ref byte target, int count, int stride) where TMode : struct
        {
            if (Avx512Vbmi.IsSupported && NinoSimd.Prefer512 && count >= 4)
                return Move512<TMode>(ref source, ref target, count, stride);
            if (Avx2.IsSupported)
                return Move256<TMode>(ref source, ref target, count, stride);
            return (AdvSimd.Arm64.IsSupported || Ssse3.IsSupported) &&
                   Move128<TMode>(ref source, ref target, count, stride);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal bool Move128<TMode>(ref byte source, ref byte target, int count, int stride) where TMode : struct =>
            Move<Pair128<TMode>, Vector128<byte>, NinoVectors128>(new(this, stride), ref source, ref target, count, 2, stride, typeof(TMode) == typeof(CheckOnly) ? 0 : 16);

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal bool Move256<TMode>(ref byte source, ref byte target, int count, int stride) where TMode : struct =>
            Move<Pair256<TMode>, Vector256<byte>, NinoVectors256>(new(this, stride), ref source, ref target, count, 2, stride, typeof(TMode) == typeof(CheckOnly) ? 0 : 16);

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal bool Move512<TMode>(ref byte source, ref byte target, int count, int stride) where TMode : struct =>
            Move<Quad512<TMode>, Vector512<byte>, NinoVectors512>(new(this, stride), ref source, ref target, count, 4, stride, typeof(TMode) == typeof(CheckOnly) ? 0 : 16);

        // An outlined constructor clears and reloads the entire window on the stack.
        [method: MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly struct Pair128<TMode>(NinoSignedLanePlan plan, int stride) : IWindow<Vector128<byte>> where TMode : struct
        {
            private readonly Vector128<byte> first = plan._first, last = plan._last;
            private readonly Vector128<int> sign = plan._sign;
            private readonly Vector128<ulong> lower = plan._lower, range = plan._range, keep = plan._keep;
            private readonly nuint offset = (nuint)(2 * stride - 16);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Read(ref byte input, ref byte output)
            {
                var a = Shuffle128(Vector128.LoadUnsafe(ref input), first);
                var b = Shuffle128(Vector128.LoadUnsafe(ref input, offset), last);
                if (typeof(TMode) != typeof(CheckOnly))
                {
                    Vector128.ConditionalSelect(sign, a.AsInt32() >> 16, a.AsInt32()).AsByte().StoreUnsafe(ref output);
                    Vector128.ConditionalSelect(sign, b.AsInt32() >> 16, b.AsInt32()).AsByte().StoreUnsafe(ref output, 16);
                }
                if (typeof(TMode) == typeof(UncheckedCopy))
                    return default;
                return (Check128(a, lower, range, keep) | Check128(b, lower, range, keep)).AsByte();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Shuffle128(Vector128<byte> input, Vector128<byte> mask) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(input, mask)
                : Ssse3.IsSupported ? Ssse3.Shuffle(input, mask) : Vector128.Shuffle(input, mask);

        // Check the signed field while it is still in the high half of its 32-bit lane.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<ulong> Check128(Vector128<byte> value, Vector128<ulong> lower,
            Vector128<ulong> range, Vector128<ulong> keep)
        {
            var distance = (value.AsUInt64() - lower) & keep;
            return AdvSimd.Arm64.IsSupported
                ? Vector128.GreaterThan(distance, range)
                : distance | (range - distance);
        }

        [method: MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly struct Pair256<TMode>(NinoSignedLanePlan plan, int stride) : IWindow<Vector256<byte>> where TMode : struct
        {
            private readonly Vector256<byte> mask = Vector256.Create(plan._first, plan._last);
            private readonly Vector256<int> sign = Vector256.Create(plan._sign, plan._sign);
            private readonly Vector256<ulong> lower = Vector256.Create(plan._lower, plan._lower);
            private readonly Vector256<ulong> range = Vector256.Create(plan._range, plan._range);
            private readonly Vector256<ulong> keep = Vector256.Create(plan._keep, plan._keep);
            private readonly nuint offset = (nuint)(2 * stride - 16);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector256<byte> Read(ref byte input, ref byte output)
            {
                var a = Vector128.LoadUnsafe(ref input);
                var b = Vector128.LoadUnsafe(ref input, offset);
                var raw = Avx2.IsSupported ? Avx2.Shuffle(Vector256.Create(a, b), mask)
                    : Vector256.Create(Vector128.Shuffle(a, mask.GetLower()), Vector128.Shuffle(b, mask.GetUpper()));
                if (typeof(TMode) != typeof(CheckOnly))
                    Vector256.ConditionalSelect(sign, raw.AsInt32() >> 16, raw.AsInt32()).AsByte().StoreUnsafe(ref output);
                if (typeof(TMode) == typeof(UncheckedCopy))
                    return default;
                var distance = (raw.AsUInt64() - lower) & keep;
                return (distance | (range - distance)).AsByte();
            }
        }

        [method: MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly struct Quad512<TMode>(NinoSignedLanePlan plan, int stride) : IWindow<Vector512<byte>> where TMode : struct
        {
            private readonly Vector512<byte> mask = plan._wide;
            private readonly Vector512<int> sign = NinoSimd.Broadcast128To512(plan._sign.AsUInt64()).AsInt32();
            private readonly Vector512<ulong> lower = NinoSimd.Broadcast128To512(plan._lower);
            private readonly Vector512<ulong> range = NinoSimd.Broadcast128To512(plan._range);
            private readonly Vector512<ulong> keep = NinoSimd.Broadcast128To512(plan._keep);
            private readonly nuint offset = (nuint)(4 * stride - 32);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector512<byte> Read(ref byte input, ref byte output)
            {
                var raw = Vector512.Shuffle(Vector512.Create(Vector256.LoadUnsafe(ref input),
                    Vector256.LoadUnsafe(ref input, offset)), mask);
                if (typeof(TMode) != typeof(CheckOnly))
                    Vector512.ConditionalSelect(sign, raw.AsInt32() >> 16, raw.AsInt32()).AsByte().StoreUnsafe(ref output);
                if (typeof(TMode) == typeof(UncheckedCopy))
                    return default;
                var distance = (raw.AsUInt64() - lower) & keep;
                return (distance | (range - distance)).AsByte();
            }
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
            public static readonly int Group = Plan?.Group ?? 0, Vectors = Plan?.Vectors ?? 0;

            /// <summary>The first value a group may start at: its windows start inside the source.</summary>
            public static readonly int Start = Plan?.Start ?? 0;

            private static readonly int End = Plan?.End ?? 0;

            /// <summary>Six five-byte blocks per 32-byte store, with all loads inside their six values.</summary>
            public static readonly bool SixValuesPerStore =
                Plan is { Width: 32 } && Group == 6 && Vectors == 1 && Start == 0 && End <= 48;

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
                long stores = ((long)count * to - Vectors * Plan.Width) / to;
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
                var plan = NinoLanes.Solve(width, !writes && SignedLanes != null ? SignedLanes.Bytes : Bytes, writes, AdvSimd.Arm64.IsSupported,
                    AdvSimd.Arm64.IsSupported ? !others : !Avx512Vbmi.IsSupported || !others);
                // A value a group is what Shuffles does already, without the group loop around it.
                return plan is { Group: 1 } && Shuffles ? null : plan;
            }
        }
    }
}
#endif
