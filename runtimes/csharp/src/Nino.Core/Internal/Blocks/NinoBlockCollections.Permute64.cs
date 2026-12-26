#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Nino.Core.Internal
{
    // Values moved by one 64-byte permute a step (AVX-512 VBMI, Arm64 table lookups).
    internal static partial class NinoBlockCollections
    {
        // Eight five-byte blocks per permute. Unroll the overlapping stores and finish with a
        // bounded 40-byte store, so a whole final group does not fall through to a narrower kernel.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteCompactPermutes<T, TFormatter>(ref byte source, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
        {
            var indices = NinoBlockPlan<T, TFormatter>.ToWire64;
            while (count >= 21)
            {
                var first = Avx512Vbmi.PermuteVar64x8(Vector512.LoadUnsafe(ref source), indices);
                var second = Avx512Vbmi.PermuteVar64x8(Vector512.LoadUnsafe(ref source, 64), indices);
                first.StoreUnsafe(ref destination);
                second.StoreUnsafe(ref destination, 40);
                source = ref Unsafe.Add(ref source, 128);
                destination = ref Unsafe.Add(ref destination, 80);
                count -= 16;
            }

            if (count >= 13)
            {
                Avx512Vbmi.PermuteVar64x8(Vector512.LoadUnsafe(ref source), indices).StoreUnsafe(ref destination);
                source = ref Unsafe.Add(ref source, 64);
                destination = ref Unsafe.Add(ref destination, 40);
                count -= 8;
            }
            if (count >= 8)
            {
                var last = Avx512Vbmi.PermuteVar64x8(Vector512.LoadUnsafe(ref source), indices);
                last.GetLower().StoreUnsafe(ref destination);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 32), last.GetUpper().AsUInt64().ToScalar());
                source = ref Unsafe.Add(ref source, 64);
                destination = ref Unsafe.Add(ref destination, 40);
                count -= 8;
            }

            for (; count > 0; count--)
            {
                default(TFormatter).WriteFixed(in Unsafe.As<byte, T>(ref source), ref destination);
                source = ref Unsafe.Add(ref source, 8);
                destination = ref Unsafe.Add(ref destination, 5);
            }
        }

        /// <summary>A short run on Arm64: 64-byte rounds of table lookups from its first value on, without aligning the
        /// destination or a second vector kernel for the tail; too short for one, 16-byte lookups
        /// (<see cref="NinoBlockPlan{T, TFormatter}.ShortPlan{TDirection}"/>); only the few values that do not fill 16
        /// bytes are moved alone.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PermuteShort<T, TFormatter, TDirection>(ref byte source, ref byte destination, int count)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            int size = NinoBlockPlan<T, TFormatter>.Size;
            int from = typeof(TDirection) == typeof(NinoWrites) ? Unsafe.SizeOf<T>() : size;
            int to = typeof(TDirection) == typeof(NinoWrites) ? size : Unsafe.SizeOf<T>();
            int last = count - NinoBlockPlan<T, TFormatter>.ShortPlan<TDirection>.Reach;
            if (last >= 0)
            {
                int moved = PermuteRun<T, TFormatter, TDirection>(ref source, ref destination, last);
                // The values the last round's loads or stores only reach over.
                int rest = count - moved;
                if (rest == 0)
                    return;
                if (rest * to <= 16 && NinoBlockPlan<T, TFormatter>.ShortPlan<TDirection>.Fits)
                {
                    LookupLast<T, TFormatter, TDirection>(ref source, ref destination, count, from, to);
                    return;
                }

                source = ref Unsafe.Add(ref source, (nint)moved * from);
                destination = ref Unsafe.Add(ref destination, (nint)moved * to);
                count = rest;
            }
            else if (count >= NinoBlockPlan<T, TFormatter>.ShortPlan<TDirection>.Least)
            {
                int values = NinoBlockPlan<T, TFormatter>.ShortPlan<TDirection>.Step;
                ref byte at = ref source;
                ref byte into = ref destination;
                ref byte end = ref Unsafe.Add(ref destination, (nint)count * to - 16);
                Lookup(ref at, values * from, NinoBlockPlan<T, TFormatter>.ShortPlan<TDirection>.First, first: true)
                    .StoreUnsafe(ref into);
                while (true)
                {
                    into = ref Unsafe.Add(ref into, values * to);
                    if (!Unsafe.IsAddressLessThan(ref into, ref end))
                        break;
                    at = ref Unsafe.Add(ref at, values * from);
                    Lookup(ref at, values * from, NinoBlockPlan<T, TFormatter>.ShortPlan<TDirection>.Next)
                        .StoreUnsafe(ref into);
                }

                LookupLast<T, TFormatter, TDirection>(ref source, ref destination, count, from, to);
                return;
            }

            do
            {
                Move<T, TFormatter, TDirection>(ref source, ref destination);
                source = ref Unsafe.Add(ref source, from);
                destination = ref Unsafe.Add(ref destination, to);
            } while (--count != 0);
        }

        /// <summary>The last 16 bytes that <paramref name="count"/> values write, by one lookup.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void LookupLast<T, TFormatter, TDirection>(ref byte source, ref byte destination, int count,
            int from, int to)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            int values = NinoBlockPlan<T, TFormatter>.ShortPlan<TDirection>.Ends;
            Lookup(ref Unsafe.Add(ref source, (nint)(count - values) * from), values * from,
                    NinoBlockPlan<T, TFormatter>.ShortPlan<TDirection>.Last)
                .StoreUnsafe(ref destination, (nuint)(count * to - 16));
        }

        /// <summary>
        /// One 16-byte lookup in <paramref name="bytes"/> bytes (at most 32) from <paramref name="source"/> on: up to 16
        /// by one load that ends with them (that starts with them for the <paramref name="first"/> of a run), more by
        /// two.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Lookup(ref byte source, int bytes, Vector128<byte> indices, bool first = false)
        {
            ref byte end = ref Unsafe.Add(ref source, bytes - 16);
            return bytes <= 16
                ? AdvSimd.Arm64.VectorTableLookup(Vector128.LoadUnsafe(ref first ? ref source : ref end), indices)
                : AdvSimd.Arm64.VectorTableLookup((Vector128.LoadUnsafe(ref source), Vector128.LoadUnsafe(ref end)),
                    indices);
        }

        /// <summary>
        /// A run moved <see cref="NinoBlockPlan{T, TFormatter}.PerVector"/> values at a time by 64-byte permutes, the
        /// last of which may start at value <paramref name="last"/>: one from there moves the values left (over values
        /// already moved, the same bytes). Returns the number of values moved, 0 with a negative
        /// <paramref name="last"/>. With <paramref name="align"/>, the first permute of a long run is followed by those
        /// whose stores start on a boundary (64 bytes with AVX-512, 16 for the four Arm64 stores), as in
        /// <see cref="Lanes{T, TFormatter, TDirection, TMask}"/>. On Arm64 the quarters of the indices are taken out
        /// once: a 64-byte vector is a struct of four there, and a round at a time it was copied through the stack and
        /// its quarters loaded from it again.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int PermuteRun<T, TFormatter, TDirection>(ref byte source, ref byte destination, int last,
            bool align = false)
            where TFormatter : struct, INinoFormatter<T>
            where TDirection : struct, INinoDirection
        {
            if (last < 0)
                return 0;
            int from = typeof(TDirection) == typeof(NinoWrites) ? Unsafe.SizeOf<T>() : NinoBlockPlan<T, TFormatter>.Size;
            int to = typeof(TDirection) == typeof(NinoWrites) ? NinoBlockPlan<T, TFormatter>.Size : Unsafe.SizeOf<T>();
            int tables = typeof(TDirection) == typeof(NinoWrites)
                ? NinoBlockPlan<T, TFormatter>.WireTables64
                : NinoBlockPlan<T, TFormatter>.MemoryTables64;
            var indices = typeof(TDirection) == typeof(NinoWrites)
                ? NinoBlockPlan<T, TFormatter>.ToWire64
                : NinoBlockPlan<T, TFormatter>.ToMemory64;
            bool pads = typeof(TDirection) != typeof(NinoWrites) && NinoBlockPlan<T, TFormatter>.PermutePads;
            var keep = pads ? NinoBlockPlan<T, TFormatter>.KeepMemory64 : default;
            int step = NinoBlockPlan<T, TFormatter>.PerVector;
            Vector128<byte> q0 = default, q1 = default, q2 = default, q3 = default;
            if (AdvSimd.Arm64.IsSupported)
            {
                q0 = indices.GetLower().GetLower();
                q1 = indices.GetLower().GetUpper();
                q2 = indices.GetUpper().GetLower();
                q3 = indices.GetUpper().GetUpper();
            }

            ref byte lastSource = ref Unsafe.Add(ref source, (nint)last * from);
            ref byte end = ref Unsafe.Add(ref destination, (nint)last * to);
            int width = Avx512Vbmi.IsSupported ? 64 : 16;
            bool aligns = align && Aligns(step, to, width);
            ref byte stop = ref aligns && last >= AlignedRun / to ? ref destination : ref end;
            while (true)
            {
                do
                {
                    Permute64(ref source, ref destination, indices, tables, q0, q1, q2, q3, keep, pads);
                    source = ref Unsafe.Add(ref source, step * from);
                    destination = ref Unsafe.Add(ref destination, step * to);
                } while (!Unsafe.IsAddressGreaterThan(ref destination, ref stop));

                if (!aligns || Unsafe.AreSame(ref stop, ref end))
                    break;
                stop = ref end;
                nint back = PastBoundary(ref destination, to, width);
                source = ref Unsafe.Subtract(ref source, back * from);
                destination = ref Unsafe.Subtract(ref destination, back * to);
            }

            if (Unsafe.IsAddressLessThan(ref destination, ref Unsafe.Add(ref end, step * to)))
                Permute64(ref lastSource, ref end, indices, tables, q0, q1, q2, q3, keep, pads);
            return last + step;
        }

        /// <summary>
        /// One 64-byte byte permute: each byte written is the source byte its index names. AVX-512 VBMI's permute,
        /// which reads only an index's low six bits (so a padding byte, index 0x80, takes some byte, cleared by
        /// <paramref name="keep"/> where <paramref name="pads"/>), or on Arm64 table lookups, 0 at index 0x80: each 16
        /// bytes written by one in the quarters <paramref name="tables"/> names
        /// (<see cref="NinoBlockPlan{T, TFormatter}.WireTables64"/>), each quarter loaded once.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Permute64(ref byte source, ref byte destination, Vector512<byte> indices, int tables,
            Vector128<byte> q0, Vector128<byte> q1, Vector128<byte> q2, Vector128<byte> q3, Vector512<byte> keep,
            bool pads)
        {
            if (Avx512Vbmi.IsSupported)
            {
                var vector = Avx512Vbmi.PermuteVar64x8(Vector512.LoadUnsafe(ref source), indices);
                (pads ? vector & keep : vector).StoreUnsafe(ref destination);
                return;
            }

            Vector128<byte> t0 = default, t1 = default, t2 = default, t3 = default;
            if ((tables & 1 << Loaded) != 0)
                t0 = Vector128.LoadUnsafe(ref source);
            if ((tables & 1 << Loaded + 1) != 0)
                t1 = Vector128.LoadUnsafe(ref source, 16);
            if ((tables & 1 << Loaded + 2) != 0)
                t2 = Vector128.LoadUnsafe(ref source, 32);
            if ((tables & 1 << Loaded + 3) != 0)
                t3 = Vector128.LoadUnsafe(ref source, 48);
            // All lookups before the stores, so the JIT pairs them (stp).
            var r0 = Table64(t0, t1, t2, t3, tables, q0);
            var r1 = Table64(t0, t1, t2, t3, tables >> TableBits, q1);
            var r2 = Table64(t0, t1, t2, t3, tables >> 2 * TableBits, q2);
            var r3 = Table64(t0, t1, t2, t3, tables >> 3 * TableBits, q3);
            if ((tables & 1 << Written) != 0)
                r0.StoreUnsafe(ref destination);
            if ((tables & 1 << Written + 1) != 0)
                r1.StoreUnsafe(ref destination, 16);
            if ((tables & 1 << Written + 2) != 0)
                r2.StoreUnsafe(ref destination, 32);
            if ((tables & 1 << Written + 3) != 0)
                r3.StoreUnsafe(ref destination, 48);
        }

        /// <summary>
        /// A lookup of <paramref name="index"/> in the consecutive quarters <paramref name="table"/> names (its low two
        /// bits the first, the next two their count less one), whose indices count from the first. Three and four are put
        /// into their tuple by field, once all are chosen: its constructor is too large for the JIT to inline at every
        /// call site, and a call there moved the registers around it to the stack, in whichever type's loop was compiled
        /// first; with a choice between two of the fields' stores .NET 10 wrote the tuple to the stack each round.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Table64(Vector128<byte> t0, Vector128<byte> t1, Vector128<byte> t2,
            Vector128<byte> t3, int table, Vector128<byte> index)
        {
            int first = table & 3;
            switch (table >> 2 & 3)
            {
                case 0:
                    return AdvSimd.Arm64.VectorTableLookup(first == 0 ? t0 : first == 1 ? t1 : first == 2 ? t2 : t3,
                        index);
                case 1:
                    return first == 0 ? AdvSimd.Arm64.VectorTableLookup((t0, t1), index)
                        : first == 1 ? AdvSimd.Arm64.VectorTableLookup((t1, t2), index)
                        : AdvSimd.Arm64.VectorTableLookup((t2, t3), index);
                case 2:
                    var a = first == 0 ? t0 : t1;
                    var b = first == 0 ? t1 : t2;
                    var c = first == 0 ? t2 : t3;
                    (Vector128<byte>, Vector128<byte>, Vector128<byte>) three;
                    three.Item1 = a;
                    three.Item2 = b;
                    three.Item3 = c;
                    return AdvSimd.Arm64.VectorTableLookup(three, index);
                default:
                    (Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>) four;
                    four.Item1 = t0;
                    four.Item2 = t1;
                    four.Item3 = t2;
                    four.Item4 = t3;
                    return AdvSimd.Arm64.VectorTableLookup(four, index);
            }
        }
    }
}
#endif
