#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
#if !NET8_0_OR_GREATER
using System.Numerics;
#endif
using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Nino.Core.Internal
{
    internal sealed partial class NinoMask
    {
        /// <summary>
        /// The distance from each absent value to its flag where it equals the value's size for every value, a
        /// power of two up to 8 (a <c>Nullable</c> of a primitive: its flag, padding up to the value's alignment, the
        /// value), every value at a multiple of it in an element of <paramref name="size"/> bytes, a multiple too (so
        /// lanes of that width from a run's start are the values' lanes in every element: not a packed struct), and
        /// no value holds another's flag; 0 otherwise.
        /// </summary>
        private static int LaneDistance(int[] absent, int size)
        {
            if (absent == null)
                return 0;
            int distance = absent[2];
            if (distance is not (1 or 2 or 4 or 8) || size % distance != 0)
                return 0;
            for (int i = 0; i < absent.Length; i += 3)
            {
                if (absent[i + 2] != distance || absent[i + 1] - absent[i] != distance || absent[i + 1] % distance != 0)
                    return 0;
                for (int j = 0; j < absent.Length; j += 3)
                    if (absent[j] >= absent[i + 1] && absent[j] < absent[i + 1] + distance)
                        return 0;
            }

            return distance;
        }

        /// <summary>
        /// The masked copy (<see cref="CopyRounds{TVector, TOps, TRound}"/>, aligned to the source) with the absent values
        /// cleared in the same pass, for elements whose values are lanes of <see cref="_laneDistance"/> bytes each with its
        /// flag at the start of the lane before: each vector is also loaded that many bytes earlier, where every
        /// value lane finds its flag lane, tested by one compare of lanes of that width. Without it the values were
        /// cleared element by element after the copy: 1,000 structs of an int, a long? and a double? took 3.3 us on
        /// EPYC 7763 (AVX2) and 3.1 on Neoverse-N2, against 0.8 and 0.6 for MemoryPack's plain copy (run
        /// 43714421476). The first vector is stored without the clear (its flags may lie before the run): the
        /// caller clears its elements after.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private unsafe void CopyLanes<TLanes>(ref byte destination, ref byte source, int total)
            where TLanes : struct, ILaneWidth
        {
            if (Vector256.IsHardwareAccelerated)
                CopyLanes<Vector256<byte>, TLanes>(ref destination, ref source, total);
            else
                CopyLanes<Vector128<byte>, TLanes>(ref destination, ref source, total);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe void CopyLanes<TVector, TLanes>(ref byte destination, ref byte source, int total)
            where TVector : struct
            where TLanes : struct, ILaneWidth
        {
            nuint width = (nuint)Unsafe.SizeOf<TVector>();
            nuint period = (nuint)_lanePeriod;
            nuint d = (nuint)default(TLanes).Distance;
            ref byte mask = ref NinoUnsafe.GetArrayDataReference(_laneMask);
            ref byte values = ref NinoUnsafe.GetArrayDataReference(_laneValues);
            And<TVector>(ref destination, ref source, 0, ref mask, 0);

            nuint end = (nuint)total - width;
            // Every vector at a multiple of d into the run, so its lanes are the values' lanes: aligned to the source
            // (whose values are aligned to d, so aligned loads keep that), not the destination, which follows a
            // 4-byte length and would put the lanes 4 bytes off; rounded down for a source that is not.
            nuint i = width - ((nuint)Unsafe.AsPointer(ref source) & (width - 1));
            i -= i & (d - 1);
            if (i < d)
            {
                // The first vector's flags would lie before the run: one vector from d first.
                Lane<TVector, TLanes>(ref destination, ref source, d, ref mask, ref values, d);
                i += width;
            }

            nuint m = i >= period ? i - period : i; // i % period (i < 2 * width <= 2 * period)
            if (_laneIndex != null)
            {
                // x64 with SSSE3: three operations a vector (pshufb, por, psignb) where the compare took five.
                CopyTabled<TVector, TLanes, Signs>(ref destination, ref source, i, end, period, m,
                    ref NinoUnsafe.GetArrayDataReference(_laneIndex[(int)(i & 15) / (int)d]),
                    ref NinoUnsafe.GetArrayDataReference(_laneIndex[(int)(end & 15) / (int)d]),
                    ref NinoUnsafe.GetArrayDataReference(_laneOnes));
                return;
            }

            if (_laneFlags != null)
            {
                // Arm64: three operations a vector (cmtst, orr, and) where the compare took five.
                ref byte flags = ref NinoUnsafe.GetArrayDataReference(_laneFlags);
                CopyTabled<TVector, TLanes, Tests>(ref destination, ref source, i, end, period, m, ref flags,
                    ref flags, ref NinoUnsafe.GetArrayDataReference(_laneOthers));
                return;
            }

            for (; i <= end; i += width)
            {
                Lane<TVector, TLanes>(ref destination, ref source, i, ref mask, ref values, m);
                m += width;
                if (m >= period)
                    m -= period;
            }

            Lane<TVector, TLanes>(ref destination, ref source, end, ref mask, ref values, TailOffset(m, i, end, period));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void And<TVector>(ref byte destination, ref byte source, nuint offset, ref byte mask, nuint m)
            where TVector : struct
        {
            if (Unsafe.SizeOf<TVector>() == 32)
                (Vector256.LoadUnsafe(ref source, offset) & Vector256.LoadUnsafe(ref mask, m))
                    .StoreUnsafe(ref destination, offset);
            else
                (Vector128.LoadUnsafe(ref source, offset) & Vector128.LoadUnsafe(ref mask, m))
                    .StoreUnsafe(ref destination, offset);
        }

        /// <summary>One vector of <see cref="CopyLanes{TLanes}"/> at <paramref name="offset"/>, its tables at <paramref name="m"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Lane<TVector, TLanes>(ref byte destination, ref byte source, nuint offset, ref byte mask,
            ref byte values, nuint m) where TVector : struct where TLanes : struct, ILaneWidth
        {
            var lanes = default(TLanes);
            nuint d = (nuint)lanes.Distance;
            if (Unsafe.SizeOf<TVector>() == 32)
            {
                var absent = lanes.Absent(Vector256.LoadUnsafe(ref source, offset - d));
                var kept = Vector256.LoadUnsafe(ref source, offset) & Vector256.LoadUnsafe(ref mask, m);
                Vector256.AndNot(kept, absent & Vector256.LoadUnsafe(ref values, m)).StoreUnsafe(ref destination, offset);
            }
            else
            {
                var absent = lanes.Absent(Vector128.LoadUnsafe(ref source, offset - d));
                var kept = Vector128.LoadUnsafe(ref source, offset) & Vector128.LoadUnsafe(ref mask, m);
                Vector128.AndNot(kept, absent & Vector128.LoadUnsafe(ref values, m)).StoreUnsafe(ref destination, offset);
            }
        }

        /// <summary>
        /// The loop of <see cref="CopyLanes{TLanes}"/> through the shorter kernels (<typeparamref name="TOp"/>), each
        /// vector with two tables at its place in the period: from <paramref name="i"/> (<paramref name="m"/> its
        /// place) to the vector at <paramref name="end"/> (<paramref name="first"/> the first table there, for x64's
        /// rows by phase). A period of up to five vectors keeps its tables in registers, whole periods a step: with
        /// the tables loaded per vector, 300 structs of an int, a long? and a double? took 500 ns against 310 (local,
        /// DOTNET_EnableAVX512=0).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyTabled<TVector, TLanes, TOp>(ref byte destination, ref byte source, nuint i, nuint end,
            nuint period, nuint m, ref byte first, ref byte firstAtEnd, ref byte second)
            where TVector : struct where TLanes : struct, ILaneWidth where TOp : struct, ILaneOp
        {
            nuint width = (nuint)Unsafe.SizeOf<TVector>();
            // A period can contain some vectors with padding but no nullable value lanes. On Arm64, start
            // the unrolled loop there so this vector is a masked copy without a second source load.
            bool plainFirst = false;
            if (typeof(TOp) == typeof(Tests) && Unsafe.SizeOf<TVector>() == 16 && period <= 5 * 16 &&
                i + 2 * period <= end)
            {
                nuint next = m;
                for (nuint skip = 0; skip < period; skip += width)
                {
                    if (Vector128.LoadUnsafe(ref first, next) == Vector128<byte>.Zero)
                    {
                        for (; m != next; i += width, m = Wrap(m + width, period))
                            Step<TVector, TLanes, TOp>(ref destination, ref source, i,
                                Load<TVector>(ref first, m), Load<TVector>(ref second, m));
                        plainFirst = true;
                        break;
                    }
                    next = Wrap(next + width, period);
                }
            }

            i = plainFirst
                ? CopyWholePeriods<TVector, TLanes, TOp, PlainFirst>(ref destination, ref source, i, end, period, m,
                    ref first, ref second)
                : CopyWholePeriods<TVector, TLanes, TOp, TestFirst>(ref destination, ref source, i, end, period, m,
                    ref first, ref second);

            for (; i <= end; i += width)
            {
                Step<TVector, TLanes, TOp>(ref destination, ref source, i, Load<TVector>(ref first, m),
                    Load<TVector>(ref second, m));
                m += width;
                if (m >= period)
                    m -= period;
            }

            nuint last = TailOffset(m, i, end, period);
            Step<TVector, TLanes, TOp>(ref destination, ref source, end, Load<TVector>(ref firstAtEnd, last),
                Load<TVector>(ref second, last));
        }

        private readonly struct PlainFirst { }
        private readonly struct TestFirst { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nuint CopyWholePeriods<TVector, TLanes, TOp, TFirst>(ref byte destination, ref byte source,
            nuint i, nuint end, nuint period, nuint m, ref byte first, ref byte second)
            where TVector : struct where TLanes : struct, ILaneWidth where TOp : struct, ILaneOp
            where TFirst : struct =>
            (period / (nuint)Unsafe.SizeOf<TVector>()) switch
            {
                1 => CopyPeriods<TVector, TLanes, TOp, LanePeriod1, TFirst>(ref destination, ref source, i, end, period,
                    m, ref first, ref second),
                2 => CopyPeriods<TVector, TLanes, TOp, LanePeriod2, TFirst>(ref destination, ref source, i, end, period,
                    m, ref first, ref second),
                3 => CopyPeriods<TVector, TLanes, TOp, LanePeriod3, TFirst>(ref destination, ref source, i, end, period,
                    m, ref first, ref second),
                4 => CopyPeriods<TVector, TLanes, TOp, LanePeriod4, TFirst>(ref destination, ref source, i, end, period,
                    m, ref first, ref second),
                5 => CopyPeriods<TVector, TLanes, TOp, LanePeriod5, TFirst>(ref destination, ref source, i, end, period,
                    m, ref first, ref second),
                _ => i
            };

        /// <summary>Whole periods of <typeparamref name="TPeriod"/> vectors, their tables in registers; returns where it stopped.</summary>
        // Out of line and fully optimized from the first call: five of them inlined into CopyLanes ran out of its
        // inlining budget and left some as calls anyway.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static nuint CopyPeriods<TVector, TLanes, TOp, TPeriod, TFirst>(ref byte destination, ref byte source,
            nuint i, nuint end, nuint period, nuint m, ref byte first, ref byte second)
            where TVector : struct where TLanes : struct, ILaneWidth where TOp : struct, ILaneOp
            where TPeriod : struct, ILanePeriod where TFirst : struct
        {
            nuint width = (nuint)Unsafe.SizeOf<TVector>();
            int vectors = TPeriod.Vectors;
            nuint m1 = Wrap(m + width, period), m2 = Wrap(m1 + width, period), m3 = Wrap(m2 + width, period),
                m4 = Wrap(m3 + width, period);
            TVector a0 = Load<TVector>(ref first, m), b0 = Load<TVector>(ref second, m);
            TVector a1 = vectors > 1 ? Load<TVector>(ref first, m1) : default,
                b1 = vectors > 1 ? Load<TVector>(ref second, m1) : default;
            TVector a2 = vectors > 2 ? Load<TVector>(ref first, m2) : default,
                b2 = vectors > 2 ? Load<TVector>(ref second, m2) : default;
            TVector a3 = vectors > 3 ? Load<TVector>(ref first, m3) : default,
                b3 = vectors > 3 ? Load<TVector>(ref second, m3) : default;
            TVector a4 = vectors > 4 ? Load<TVector>(ref first, m4) : default,
                b4 = vectors > 4 ? Load<TVector>(ref second, m4) : default;
            if (AdvSimd.Arm64.IsSupported && typeof(TFirst) == typeof(PlainFirst) &&
                typeof(TLanes) == typeof(Lanes64) && vectors == 5)
            {
                return CopyPairedPeriod(ref destination, ref source, i, end, b0, a1, b1, a2, b2, a3, b3, a4, b4);
            }

            nuint span = (nuint)vectors * width;
            for (; i + span - width <= end; i += span)
            {
                if (typeof(TFirst) == typeof(PlainFirst))
                    (Vector128.LoadUnsafe(ref source, i) & Unsafe.As<TVector, Vector128<byte>>(ref b0))
                        .StoreUnsafe(ref destination, i);
                else
                    Step<TVector, TLanes, TOp>(ref destination, ref source, i, a0, b0);
                if (vectors > 1)
                    Step<TVector, TLanes, TOp>(ref destination, ref source, i + width, a1, b1);
                if (vectors > 2)
                    Step<TVector, TLanes, TOp>(ref destination, ref source, i + 2 * width, a2, b2);
                if (vectors > 3)
                    Step<TVector, TLanes, TOp>(ref destination, ref source, i + 3 * width, a3, b3);
                if (vectors > 4)
                    Step<TVector, TLanes, TOp>(ref destination, ref source, i + 4 * width, a4, b4);
            }

            return i;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe nuint CopyPairedPeriod<TVector>(ref byte destination, ref byte source, nuint i,
            nuint end, TVector b0, TVector a1, TVector b1, TVector a2, TVector b2, TVector a3, TVector b3,
            TVector a4, TVector b4) where TVector : struct
        {
            var mask = Unsafe.As<TVector, Vector128<byte>>(ref b0);
            var test1 = Unsafe.As<TVector, Vector128<byte>>(ref a1);
            var keep1 = Unsafe.As<TVector, Vector128<byte>>(ref b1);
            var test2 = Unsafe.As<TVector, Vector128<byte>>(ref a2);
            var keep2 = Unsafe.As<TVector, Vector128<byte>>(ref b2);
            var test3 = Unsafe.As<TVector, Vector128<byte>>(ref a3);
            var keep3 = Unsafe.As<TVector, Vector128<byte>>(ref b3);
            var test4 = Unsafe.As<TVector, Vector128<byte>>(ref a4);
            var keep4 = Unsafe.As<TVector, Vector128<byte>>(ref b4);
            var op = default(Tests);

            // The first vector has no nullable payload. The remaining four can load their flags in pairs
            // eight bytes before the payload without reading outside this same period.
            fixed (byte* output = &destination, input = &source)
            {
                byte* src = input + i;
                byte* dst = output + i;
                byte* last = input + end - 64;
                for (; src <= last; src += 80, dst += 80)
                {
                    var (v0, v1) = AdvSimd.Arm64.LoadPairVector128(src);
                    var (v2, v3) = AdvSimd.Arm64.LoadPairVector128(src + 32);
                    var v4 = AdvSimd.LoadVector128(src + 64);
                    var (f1, f2) = AdvSimd.Arm64.LoadPairVector128(src + 8);
                    var (f3, f4) = AdvSimd.Arm64.LoadPairVector128(src + 40);
                    AdvSimd.Arm64.StorePair(dst, v0 & mask, op.Apply<Lanes64>(v1, f1, test1, keep1));
                    AdvSimd.Arm64.StorePair(dst + 32, op.Apply<Lanes64>(v2, f2, test2, keep2),
                        op.Apply<Lanes64>(v3, f3, test3, keep3));
                    AdvSimd.Store(dst + 64, op.Apply<Lanes64>(v4, f4, test4, keep4));
                }

                return (nuint)(src - input);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nuint Wrap(nuint m, nuint period) => m >= period ? m - period : m;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TVector Load<TVector>(ref byte table, nuint m) where TVector : struct
        {
            if (Unsafe.SizeOf<TVector>() == 32)
            {
                var v = Vector256.LoadUnsafe(ref table, m);
                return Unsafe.As<Vector256<byte>, TVector>(ref v);
            }

            var w = Vector128.LoadUnsafe(ref table, m);
            return Unsafe.As<Vector128<byte>, TVector>(ref w);
        }

        /// <summary>One vector at <paramref name="offset"/> through <typeparamref name="TOp"/> with its tables.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Step<TVector, TLanes, TOp>(ref byte destination, ref byte source, nuint offset, TVector a,
            TVector b) where TVector : struct where TLanes : struct, ILaneWidth where TOp : struct, ILaneOp
        {
            nuint d = (nuint)default(TLanes).Distance;
            if (Unsafe.SizeOf<TVector>() == 32)
                default(TOp).Apply<TLanes>(Vector256.LoadUnsafe(ref source, offset),
                        Vector256.LoadUnsafe(ref source, offset - d), Unsafe.As<TVector, Vector256<byte>>(ref a),
                        Unsafe.As<TVector, Vector256<byte>>(ref b))
                    .StoreUnsafe(ref destination, offset);
            else
                default(TOp).Apply<TLanes>(Vector128.LoadUnsafe(ref source, offset),
                        Vector128.LoadUnsafe(ref source, offset - d), Unsafe.As<TVector, Vector128<byte>>(ref a),
                        Unsafe.As<TVector, Vector128<byte>>(ref b))
                    .StoreUnsafe(ref destination, offset);
        }

        /// <summary>The vectors of a period whose tables <see cref="CopyPeriods{TVector, TLanes, TOp, TPeriod, TFirst}"/> keeps in registers.</summary>
        private interface ILanePeriod
        {
            static abstract int Vectors { get; }
        }

        private readonly struct LanePeriod1 : ILanePeriod
        {
            public static int Vectors => 1;
        }

        private readonly struct LanePeriod2 : ILanePeriod
        {
            public static int Vectors => 2;
        }

        private readonly struct LanePeriod3 : ILanePeriod
        {
            public static int Vectors => 3;
        }

        private readonly struct LanePeriod4 : ILanePeriod
        {
            public static int Vectors => 4;
        }

        private readonly struct LanePeriod5 : ILanePeriod
        {
            public static int Vectors => 5;
        }

        /// <summary>
        /// A vector of <paramref name="value"/> as the wire holds it, from <paramref name="flags"/> (the vector one
        /// lane earlier, where each value lane finds its flag) and the two tables at its place.
        /// </summary>
        private interface ILaneOp
        {
            Vector256<byte> Apply<TLanes>(Vector256<byte> value, Vector256<byte> flags, Vector256<byte> a,
                Vector256<byte> b) where TLanes : struct, ILaneWidth;

            Vector128<byte> Apply<TLanes>(Vector128<byte> value, Vector128<byte> flags, Vector128<byte> a,
                Vector128<byte> b) where TLanes : struct, ILaneWidth;
        }

        /// <summary>
        /// x64 with SSSE3: each value byte takes its flag (pshufb with the indices <c>a</c>, 0 elsewhere), every other
        /// kept byte 1 (por <c>b</c>), and the bytes keep their sign by it (psignb: kept where 1, cleared where 0; a
        /// flag is 0 or 1 in every <c>Nullable</c> the runtime makes).
        /// </summary>
        private readonly struct Signs : ILaneOp
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector256<byte> Apply<TLanes>(Vector256<byte> value, Vector256<byte> flags, Vector256<byte> a,
                Vector256<byte> b) where TLanes : struct, ILaneWidth =>
                Avx2.Sign(value.AsSByte(), (Avx2.Shuffle(flags, a) | b).AsSByte()).AsByte();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Apply<TLanes>(Vector128<byte> value, Vector128<byte> flags, Vector128<byte> a,
                Vector128<byte> b) where TLanes : struct, ILaneWidth =>
                Ssse3.Sign(value.AsSByte(), (Ssse3.Shuffle(flags, a) | b).AsSByte()).AsByte();
        }

        /// <summary>
        /// Arm64: the value lanes whose flag is set (cmtst with <c>a</c>, a flag byte in each value lane), with the
        /// mask of the other bytes (orr <c>b</c>), keep their bytes (and).
        /// </summary>
        private readonly struct Tests : ILaneOp
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector256<byte> Apply<TLanes>(Vector256<byte> value, Vector256<byte> flags, Vector256<byte> a,
                Vector256<byte> b) where TLanes : struct, ILaneWidth =>
                Vector256.Create(Apply<TLanes>(value.GetLower(), flags.GetLower(), a.GetLower(), b.GetLower()),
                    Apply<TLanes>(value.GetUpper(), flags.GetUpper(), a.GetUpper(), b.GetUpper()));

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Apply<TLanes>(Vector128<byte> value, Vector128<byte> flags, Vector128<byte> a,
                Vector128<byte> b) where TLanes : struct, ILaneWidth =>
                value & (default(TLanes).Present(flags, a) | b);
        }

        /// <summary>
        /// The lanes of <see cref="CopyLanes{TLanes}"/>: their width (the distance from a value to its flag) and the
        /// lanes whose first byte is 0 (all ones), from the vector loaded that far before.
        /// </summary>
        private interface ILaneWidth
        {
            int Distance { get; }
            Vector256<byte> Absent(Vector256<byte> flags);
            Vector128<byte> Absent(Vector128<byte> flags);

            /// <summary>All ones in the lanes where <paramref name="flags"/> and <paramref name="test"/> share a bit (cmtst).</summary>
            Vector128<byte> Present(Vector128<byte> flags, Vector128<byte> test);
        }

        private readonly struct Lanes64 : ILaneWidth
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Present(Vector128<byte> flags, Vector128<byte> test) =>
                (AdvSimd.Arm64.IsSupported
                    ? AdvSimd.Arm64.CompareTest(flags.AsUInt64(), test.AsUInt64())
                    : ~Vector128.Equals(flags.AsUInt64() & test.AsUInt64(), Vector128<ulong>.Zero)).AsByte();

            public int Distance => 8;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector256<byte> Absent(Vector256<byte> flags) =>
                Vector256.Equals(flags.AsUInt64() & Vector256.Create(0xFFUL), Vector256<ulong>.Zero).AsByte();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Absent(Vector128<byte> flags) =>
                Vector128.Equals(flags.AsUInt64() & Vector128.Create(0xFFUL), Vector128<ulong>.Zero).AsByte();
        }

        private readonly struct Lanes32 : ILaneWidth
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Present(Vector128<byte> flags, Vector128<byte> test) =>
                (AdvSimd.Arm64.IsSupported
                    ? AdvSimd.CompareTest(flags.AsUInt32(), test.AsUInt32())
                    : ~Vector128.Equals(flags.AsUInt32() & test.AsUInt32(), Vector128<uint>.Zero)).AsByte();

            public int Distance => 4;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector256<byte> Absent(Vector256<byte> flags) =>
                Vector256.Equals(flags.AsUInt32() & Vector256.Create(0xFFu), Vector256<uint>.Zero).AsByte();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Absent(Vector128<byte> flags) =>
                Vector128.Equals(flags.AsUInt32() & Vector128.Create(0xFFu), Vector128<uint>.Zero).AsByte();
        }

        private readonly struct Lanes16 : ILaneWidth
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Present(Vector128<byte> flags, Vector128<byte> test) =>
                (AdvSimd.Arm64.IsSupported
                    ? AdvSimd.CompareTest(flags.AsUInt16(), test.AsUInt16())
                    : ~Vector128.Equals(flags.AsUInt16() & test.AsUInt16(), Vector128<ushort>.Zero)).AsByte();

            public int Distance => 2;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector256<byte> Absent(Vector256<byte> flags) =>
                Vector256.Equals(flags.AsUInt16() & Vector256.Create((ushort)0xFF), Vector256<ushort>.Zero).AsByte();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Absent(Vector128<byte> flags) =>
                Vector128.Equals(flags.AsUInt16() & Vector128.Create((ushort)0xFF), Vector128<ushort>.Zero).AsByte();
        }

        private readonly struct Lanes8 : ILaneWidth
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Present(Vector128<byte> flags, Vector128<byte> test) =>
                (AdvSimd.Arm64.IsSupported
                    ? AdvSimd.CompareTest(flags, test)
                    : ~Vector128.Equals(flags & test, Vector128<byte>.Zero)).AsByte();

            public int Distance => 1;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector256<byte> Absent(Vector256<byte> flags) => Vector256.Equals(flags, Vector256<byte>.Zero);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<byte> Absent(Vector128<byte> flags) => Vector128.Equals(flags, Vector128<byte>.Zero);
        }

        /// <summary>
        /// <c>end % period</c> from the loop's state, without a division (an <c>idiv</c> of about 12 cycles, 5% of
        /// copying 1,000 8-byte structs): <paramref name="m"/> is <paramref name="i"/> % <paramref name="period"/>,
        /// and the last vector at <paramref name="end"/> starts less than a vector before <paramref name="i"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nuint TailOffset(nuint m, nuint i, nuint end, nuint period)
        {
            nuint back = i - end;
            return m >= back ? m - back : m + period - back;
        }
    }
}
#endif
