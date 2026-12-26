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
    /// The constants that check and widen the signed fields of a value (<see cref="NinoSignedField"/>) in the vector that
    /// holds them. A shuffle leaves each short alone in its 32-bit lane, and one bias serves both jobs: added to the
    /// 16-bit lanes it moves every field's valid range down to zero, so that a group's largest 32-bit lanes tell, after
    /// the loop, whether all were in range; subtracted from the 32-bit lanes it gives the word back and leaves the
    /// short sign-extended. The check costs one operation a vector on top of the widening.
    /// <para>A word is checked by its top 16 bits, which turns away the ends of its range too: a run with one of those
    /// is read again by the exact scalar reader, which accepts it.</para>
    /// </summary>
    internal sealed class NinoSignedLanePlan
    {
        // A whole-lane value's bytes on the wire and in memory: constants, which fold into the loops' addresses.
        private const int WireSize = 10, MemorySize = 16;

        internal readonly bool WholeLane;
        private readonly Vector128<byte> _first, _last, _bias, _limit;
        private readonly Vector256<byte> _pair, _pairBias, _pairLimit;
        private readonly Vector512<byte> _quad, _quadBias, _quadLimit;

        // A value whose block fills one 16-byte lane needs just one shuffle, and four such lanes fit one VBMI permute.
        internal NinoSignedLanePlan(NinoBlockBytes bytes, System.Collections.Generic.IReadOnlyList<NinoSignedField> fields)
        {
            if (fields.Count != 1 || bytes.MemorySize != MemorySize || bytes.Size != WireSize)
                return;

            WholeLane = true;
            var indices = bytes.Indices(false, 4, 64);
            _first = Vector128.Create(indices.AsSpan(0, 16));
            // The two loads span exactly two wire values. The second starts inside the first.
            _last = _first + Vector128.Create((byte)(16 - WireSize));
            _pair = Vector256.Create(_first, _last);
            for (int i = 0; i < indices.Length; i++)
                if (indices[i] >= 32 && indices[i] < 64)
                    indices[i] += (byte)(64 - 4 * WireSize);
            _quad = Vector512.Create(indices);

            NinoSignedField.Check(fields, 0, out ulong lowBias, out ulong lowLimit);
            NinoSignedField.Check(fields, 8, out ulong highBias, out ulong highLimit);
            _bias = Vector128.Create(lowBias, highBias).AsByte();
            _limit = Vector128.Create(lowLimit, highLimit).AsByte();
            _pairBias = Vector256.Create(_bias, _bias);
            _pairLimit = Vector256.Create(_limit, _limit);
            _quadBias = Vector512.Create(_pairBias, _pairBias);
            _quadLimit = Vector512.Create(_pairLimit, _pairLimit);
        }

        internal readonly struct CheckedCopy;
        internal readonly struct CheckOnly;
        internal readonly struct UncheckedCopy;

        /// <summary>The largest 32-bit lanes seen in each vector of a group: a vector's lanes keep their fields from
        /// group to group, but two vectors of a group hold different ones.</summary>
        internal struct Peaks<TVector> where TVector : struct
        {
            public TVector A, B, C, D;
        }

        internal interface IWindow<TVector> where TVector : struct
        {
            /// <summary>The vectors of a group to check, 1 to 4: none in an unchecked copy.</summary>
            int Checked { get; }

            /// <summary>The biased vectors of the group at <paramref name="source"/>, stored widened.</summary>
            Peaks<TVector> Read(ref byte source, ref byte target);

            /// <summary>The most each lane of <see cref="Read"/>'s vectors may hold.</summary>
            Peaks<TVector> Limits { get; }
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
            Peaks<TVector> peaks = default;
            nint step = (nint)group * stride, store = (nint)group * memory;
            uint pairs = (uint)count / (uint)(2 * group);
            count -= (int)pairs * 2 * group;
            for (; pairs != 0; pairs--)
            {
                Raise<TVector, TOps>(ref peaks, window.Read(ref source, ref target), window.Checked);
                Raise<TVector, TOps>(ref peaks, window.Read(ref Unsafe.Add(ref source, step),
                    ref Unsafe.Add(ref target, store)), window.Checked);
                source = ref Unsafe.Add(ref source, 2 * step);
                target = ref Unsafe.Add(ref target, 2 * store);
            }
            if (count >= group)
                Raise<TVector, TOps>(ref peaks, window.Read(ref source, ref target), window.Checked);
            if (count != 0 && count != group)
            {
                int tail = count - group;
                Raise<TVector, TOps>(ref peaks, window.Read(ref Unsafe.Add(ref source, tail * stride),
                    ref Unsafe.Add(ref target, tail * memory)), window.Checked);
            }

            var limits = window.Limits;
            return (window.Checked < 1 || ops.Within(peaks.A, limits.A)) && (window.Checked < 2 || ops.Within(peaks.B, limits.B)) &&
                   (window.Checked < 3 || ops.Within(peaks.C, limits.C)) && (window.Checked < 4 || ops.Within(peaks.D, limits.D));
        }

        // Only the vectors a group has are assigned, and each group is folded in at once: a copy of the whole struct, or
        // two groups held until both are read, put peaks of the 256-bit loops on the stack in every round.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Raise<TVector, TOps>(ref Peaks<TVector> peaks, Peaks<TVector> seen, int vectors)
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            if (vectors > 0)
                peaks.A = ops.MaxInts(peaks.A, seen.A);
            if (vectors > 1)
                peaks.B = ops.MaxInts(peaks.B, seen.B);
            if (vectors > 2)
                peaks.C = ops.MaxInts(peaks.C, seen.C);
            if (vectors > 3)
                peaks.D = ops.MaxInts(peaks.D, seen.D);
        }

        /// <summary>
        /// A vector whose bytes the shuffle has placed: biased, for <see cref="Move"/> to check, and stored with the
        /// bias taken off again, which sign-extends the short.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static TVector Widen<TMode, TVector, TOps>(TVector raw, TVector bias, ref byte output, nuint offset)
            where TMode : struct
            where TVector : struct
            where TOps : struct, INinoVectors<TVector>
        {
            var ops = default(TOps);
            var biased = ops.AddShorts(raw, bias);
            if (typeof(TMode) != typeof(CheckOnly))
                ops.Store(ops.SubtractInts(biased, bias), ref output, offset);
            return biased;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Read<TMode>(ref byte source, ref byte target, int count) where TMode : struct
        {
            if (Avx512Vbmi.IsSupported && NinoSimd.Prefer512 && count >= 4)
                return Move512<TMode>(ref source, ref target, count);
            if (Avx2.IsSupported)
                return Move256<TMode>(ref source, ref target, count);
            return (AdvSimd.Arm64.IsSupported || Ssse3.IsSupported) &&
                   Move128<TMode>(ref source, ref target, count);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal bool Move128<TMode>(ref byte source, ref byte target, int count) where TMode : struct =>
            Move<Pair128<TMode>, Vector128<byte>, NinoVectors128>(new(this), ref source, ref target, count, 2,
                WireSize, typeof(TMode) == typeof(CheckOnly) ? 0 : MemorySize);

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal bool Move256<TMode>(ref byte source, ref byte target, int count) where TMode : struct =>
            Move<Pair256<TMode>, Vector256<byte>, NinoVectors256>(new(this), ref source, ref target, count, 2,
                WireSize, typeof(TMode) == typeof(CheckOnly) ? 0 : MemorySize);

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal bool Move512<TMode>(ref byte source, ref byte target, int count) where TMode : struct =>
            Move<Quad512<TMode>, Vector512<byte>, NinoVectors512>(new(this), ref source, ref target, count, 4,
                WireSize, typeof(TMode) == typeof(CheckOnly) ? 0 : MemorySize);

        // An outlined constructor clears and reloads the entire window on the stack.
        [method: MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly struct Pair128<TMode>(NinoSignedLanePlan plan) : IWindow<Vector128<byte>> where TMode : struct
        {
            private readonly Vector128<byte> first = plan._first, last = plan._last, bias = plan._bias, limit = plan._limit;

            public int Checked => typeof(TMode) == typeof(UncheckedCopy) ? 0 : 1;

            public Peaks<Vector128<byte>> Limits => new() { A = limit };

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Peaks<Vector128<byte>> Read(ref byte input, ref byte output)
            {
                var a = Shuffle128(Vector128.LoadUnsafe(ref input), first);
                var b = Shuffle128(Vector128.LoadUnsafe(ref input, 2 * WireSize - 16), last);
                a = Widen<TMode, Vector128<byte>, NinoVectors128>(a, bias, ref output, 0);
                b = Widen<TMode, Vector128<byte>, NinoVectors128>(b, bias, ref output, 16);
                return new() { A = Checked == 0 ? default : default(NinoVectors128).MaxInts(a, b) };
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Shuffle128(Vector128<byte> input, Vector128<byte> mask) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(input, mask)
                : Ssse3.IsSupported ? Ssse3.Shuffle(input, mask) : Vector128.Shuffle(input, mask);

        [method: MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly struct Pair256<TMode>(NinoSignedLanePlan plan) : IWindow<Vector256<byte>> where TMode : struct
        {
            private readonly Vector256<byte> mask = plan._pair, bias = plan._pairBias, limit = plan._pairLimit;

            public int Checked => typeof(TMode) == typeof(UncheckedCopy) ? 0 : 1;

            public Peaks<Vector256<byte>> Limits => new() { A = limit };

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Peaks<Vector256<byte>> Read(ref byte input, ref byte output)
            {
                var a = Vector128.LoadUnsafe(ref input);
                var b = Vector128.LoadUnsafe(ref input, 2 * WireSize - 16);
                var raw = Avx2.IsSupported ? Avx2.Shuffle(Vector256.Create(a, b), mask)
                    : Vector256.Create(Vector128.Shuffle(a, mask.GetLower()), Vector128.Shuffle(b, mask.GetUpper()));
                return new() { A = Widen<TMode, Vector256<byte>, NinoVectors256>(raw, bias, ref output, 0) };
            }
        }

        [method: MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly struct Quad512<TMode>(NinoSignedLanePlan plan) : IWindow<Vector512<byte>> where TMode : struct
        {
            private readonly Vector512<byte> mask = plan._quad, bias = plan._quadBias, limit = plan._quadLimit;

            public int Checked => typeof(TMode) == typeof(UncheckedCopy) ? 0 : 1;

            public Peaks<Vector512<byte>> Limits => new() { A = limit };

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Peaks<Vector512<byte>> Read(ref byte input, ref byte output)
            {
                var raw = Vector512.Shuffle(Vector512.Create(Vector256.LoadUnsafe(ref input),
                    Vector256.LoadUnsafe(ref input, 4 * WireSize - 32)), mask);
                return new() { A = Widen<TMode, Vector512<byte>, NinoVectors512>(raw, bias, ref output, 0) };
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

            // The values from a group's first one to the end of its loads or of its stores (Last). Worked out once:
            // where the sizes are no constants to the JIT, Last took two divisions a call.
            private static readonly int Reach = Plan == null ? 0 : typeof(TDirection) == typeof(NinoWrites)
                ? Values(Unsafe.SizeOf<T>(), NinoBlockCollections.FixedSize<T, TFormatter>())
                : Values(NinoBlockCollections.FixedSize<T, TFormatter>(), Unsafe.SizeOf<T>());

            private static int Values(int from, int to) =>
                Math.Max((End + from - 1) / from, (Vectors * Plan.Width + to - 1) / to);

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
            public static int Last(int count, int from, int to) => count - Reach;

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
