#if NET8_0_OR_GREATER
using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    internal static partial class NinoNullables<T> where T : unmanaged
    {
        // Clear the padding and absent bytes together, using the preferred width for this stride.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CopyLanes(ref byte destination, ref byte source, int total)
        {
            nuint length = (nuint)total;
            if (AdvSimd.Arm64.IsSupported)
            {
                if (Stride <= 16)
                    CopySpread(ref destination, ref source, length);
                // Below 32 pairs the scalar loop avoids the vector tables' setup.
                else if (length >= 32 * 48 && WholeBytes)
                    CopyPairs24(ref destination, ref source, length);
                else
                    CopyArm24(ref destination, ref source, length);
                return;
            }

            if (NinoSimd.Prefer512 && length >= 4 * (nuint)LaneStep)
                CopyLanes<Vector512<byte>, Lanes512>(ref destination, ref source, length);
            else if (Vector256.IsHardwareAccelerated && length >= 2 * (nuint)LaneStep)
                CopyLanes<Vector256<byte>, Lanes256>(ref destination, ref source, length);
            else
                CopyLanes<Vector128<byte>, Lanes128>(ref destination, ref source, length);
        }

        private static Vector128<byte> BuildArm24Mask(int vector)
        {
            if (Stride != 24 || !AdvSimd.Arm64.IsSupported)
                return default;
            var keep = Keeps();
            Span<byte> indices = stackalloc byte[16];
            for (int i = 0; i < 16; i++)
            {
                int at = 16 * vector + i;
                indices[i] = keep[at % 24] != 0
                    ? (byte)(at - at % 24 - (vector == 2 ? 16 : 0))
                    : (byte)0xFF;
            }
            return Vector128.Create(indices);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static void CopyArm24(ref byte destination, ref byte source, nuint total)
        {
            var m0 = Arm24Mask0;
            var m1 = Arm24Mask1;
            var m2 = Arm24Mask2;
            nuint end = total - 48;
            for (nuint i = 0; i < end; i += 48)
                Arm24Pair(ref Unsafe.Add(ref destination, i), ref Unsafe.Add(ref source, i), m0, m1, m2);
            Arm24Pair(ref Unsafe.Add(ref destination, end), ref Unsafe.Add(ref source, end), m0, m1, m2);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Arm24Pair(ref byte destination, ref byte source, Vector128<byte> m0, Vector128<byte> m1,
            Vector128<byte> m2)
        {
            var a = Vector128.LoadUnsafe(ref source);
            var b = Vector128.LoadUnsafe(ref source, 16);
            var c = Vector128.LoadUnsafe(ref source, 32);
            AdvSimd.Multiply(a, AdvSimd.Arm64.VectorTableLookup(a, m0)).StoreUnsafe(ref destination);
            AdvSimd.Multiply(b, AdvSimd.Arm64.VectorTableLookup((a, b), m1)).StoreUnsafe(ref destination, 16);
            AdvSimd.Multiply(c, AdvSimd.Arm64.VectorTableLookup(b, m2)).StoreUnsafe(ref destination, 32);
        }

        /// <summary>
        /// Copies the elements of <paramref name="total"/> bytes (16 or more) that 16-byte vectors hold whole, for
        /// strides up to 16 bytes, and returns the bytes it wrote: each byte takes its element's flag (tbl, pshufb)
        /// and is multiplied by it (<see cref="Spread(Vector128{byte}, Vector128{byte})"/>). Strides that tile the
        /// vector (Arm64's <see cref="CopyLanes"/>): every element, vectors loaded and stored in pairs (ldp, stp),
        /// the last one overlapping the one before it. Other strides: a store writes zeros past its whole elements,
        /// which the next step writes again, and the caller copies the elements after the last whole vector.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nuint CopySpread(ref byte destination, ref byte source, nuint total)
        {
            var spread = SpreadFlags;
            if (SpreadStep != 16)
            {
                nuint step = (nuint)SpreadStep, i = 0;
                for (; i + 16 <= total; i += step)
                    Spread(Vector128.LoadUnsafe(ref source, i), spread).StoreUnsafe(ref destination, i);
                return i;
            }

            nuint left = total;
            if (AdvSimd.Arm64.IsSupported && Stride is 8 or 16)
            {
                // Use four independent vectors and store at the slot phase to avoid the two EXT instructions
                // and the carried vector in each realigned pair. The stores may cross cache lines.
                for (; left >= 64; left -= 64)
                {
                    var a = Spread(Vector128.LoadUnsafe(ref source), spread);
                    var b = Spread(Vector128.LoadUnsafe(ref source, 16), spread);
                    var c = Spread(Vector128.LoadUnsafe(ref source, 32), spread);
                    var d = Spread(Vector128.LoadUnsafe(ref source, 48), spread);
                    a.StoreUnsafe(ref destination);
                    b.StoreUnsafe(ref destination, 16);
                    c.StoreUnsafe(ref destination, 32);
                    d.StoreUnsafe(ref destination, 48);
                    source = ref Unsafe.Add(ref source, 64);
                    destination = ref Unsafe.Add(ref destination, 64);
                }
            }
            // A destination off its 16-byte grid (a run after a 4-byte count: 4 or 12 bytes off) has the elements'
            // results moved onto it (CopySpreadRealigned): a quarter of the stores would split a cache line.
            else if (AdvSimd.Arm64.IsSupported && total >= 64)
            {
                switch (NinoUnsafe.BytesToAligned(ref destination, 16))
                {
                    case 4:
                        CopySpreadRealigned(ref destination, ref source, total, 4);
                        return total;
                    case 8:
                        CopySpreadRealigned(ref destination, ref source, total, 8);
                        return total;
                    case 12:
                        CopySpreadRealigned(ref destination, ref source, total, 12);
                        return total;
                }
            }

            // Cursors bumped, so the two vectors of a step are at constant offsets (ldp, stp).
            for (; left >= 32; left -= 32)
            {
                var a = Spread(Vector128.LoadUnsafe(ref source), spread);
                var b = Spread(Vector128.LoadUnsafe(ref source, 16), spread);
                a.StoreUnsafe(ref destination);
                b.StoreUnsafe(ref destination, 16);
                source = ref Unsafe.Add(ref source, 32);
                destination = ref Unsafe.Add(ref destination, 32);
            }

            if (left >= 16)
            {
                Spread(Vector128.LoadUnsafe(ref source), spread).StoreUnsafe(ref destination);
                source = ref Unsafe.Add(ref source, 16);
                destination = ref Unsafe.Add(ref destination, 16);
                left -= 16;
            }

            if (left != 0)
                Spread(Vector128.LoadUnsafe(ref source, left - 16), spread).StoreUnsafe(ref destination, left - 16);
            return total;
        }

        /// <summary>
        /// <see cref="CopySpread"/> of a stride that tiles the vector (64 bytes or more) into a destination
        /// <paramref name="head"/> bytes short of its 16-byte grid (4, 8 or 12, a constant once inlined): each
        /// vector cleared where its elements start, as the other loops do, then two consecutive results joined onto
        /// the grid (ext, one operation on either vector pipe), so every store but the first and the last two is
        /// aligned and none crosses a cache line. A hypothesis for Neoverse-N2, where a raw <c>long?</c> run wrote 2.8
        /// times as slowly as MemoryPack's copy whatever the arithmetic (structure loads and tbl alike, #270): the
        /// runs Nino writes after a count are 4 bytes off the grid, and a quarter of their 16-byte stores split a line.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopySpreadRealigned(ref byte destination, ref byte source, nuint total,
            [System.Diagnostics.CodeAnalysis.ConstantExpected(Min = 1, Max = 15)] byte head)
        {
            var spread = SpreadFlags;
            ref byte start = ref destination;
            ref byte from = ref source;
            var previous = Spread(Vector128.LoadUnsafe(ref source), spread);
            previous.StoreUnsafe(ref destination);
            // previous holds the elements at source; the store at destination + head takes its last bytes and the
            // next result's first.
            ref byte last = ref Unsafe.Add(ref source, total - 48);
            ref byte target = ref Unsafe.Add(ref destination, head);
            while (!Unsafe.IsAddressGreaterThan(ref source, ref last))
            {
                var a = Spread(Vector128.LoadUnsafe(ref source, 16), spread);
                var b = Spread(Vector128.LoadUnsafe(ref source, 32), spread);
                AdvSimd.ExtractVector128(previous, a, head).StoreUnsafe(ref target);
                AdvSimd.ExtractVector128(a, b, head).StoreUnsafe(ref target, 16);
                previous = b;
                source = ref Unsafe.Add(ref source, 32);
                target = ref Unsafe.Add(ref target, 32);
            }

            if (!Unsafe.IsAddressGreaterThan(ref source, ref Unsafe.Add(ref last, 16)))
                AdvSimd.ExtractVector128(previous, Spread(Vector128.LoadUnsafe(ref source, 16), spread), head)
                    .StoreUnsafe(ref target);
            // The aligned stores reach past total - 32: the last two vectors as they lie (whole elements).
            Spread(Vector128.LoadUnsafe(ref from, total - 32), spread).StoreUnsafe(ref start, total - 32);
            Spread(Vector128.LoadUnsafe(ref from, total - 16), spread).StoreUnsafe(ref start, total - 16);
        }

        /// <summary><see cref="CopySpread"/> out of line, for <see cref="WriteSlots(ref byte, ReadOnlySpan{T?})"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int CopySpreads(ref byte destination, ref byte source, int total) =>
            (int)CopySpread(ref destination, ref source, (nuint)total);

        // Every Nullable flag the runtime produces is 0 or 1, so multiplication clears absent bytes.
        // The shuffle also supplies 0 at padding positions.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Spread(Vector128<byte> value, Vector128<byte> spread)
        {
            if (AdvSimd.Arm64.IsSupported)
                return AdvSimd.Multiply(value, AdvSimd.Arm64.VectorTableLookup(value, spread));
            if (Ssse3.IsSupported)
                return Times(value, Ssse3.Shuffle(value, spread));
            return value;
        }

        /// <summary><paramref name="value"/>'s bytes times <paramref name="by"/>'s, each 0 or 1: gf2p8mulb, else psignb.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Times(Vector128<byte> value, Vector128<byte> by)
        {
#if NET10_0_OR_GREATER
            if (Gfni.IsSupported)
                return Gfni.GaloisFieldMultiply(value, by);
#endif
            return Ssse3.Sign(value.AsSByte(), by.AsSByte()).AsByte();
        }

        /// <summary><see cref="Times(Vector128{byte}, Vector128{byte})"/> for 32-byte vectors: vgf2p8mulb, else vpsignb.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Times(Vector256<byte> value, Vector256<byte> by)
        {
#if NET10_0_OR_GREATER
            if (Gfni.V256.IsSupported)
                return Gfni.V256.GaloisFieldMultiply(value, by);
#endif
            return Avx2.Sign(value.AsSByte(), by.AsSByte()).AsByte();
        }

        private static ulong Word(byte[] keep, int offset) => BitConverter.ToUInt64(keep, offset);

        /// <summary>
        /// Writes a layout-matched slot without SIMD. Its flag is 0 or 1, so negating it gives the
        /// value mask. Mask the padding at the same time to avoid a second pass over the slots.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyWords(ref byte destination, ref byte source, nuint total)
        {
            // Cursors bumped by the stride, so each element's words are at constant offsets, read before any is written
            // (ldp, stp); a ternary on the flag compiled to a branch per element.
            ref byte end = ref Unsafe.Add(ref source, total);
            while (Unsafe.IsAddressLessThan(ref source, ref end))
            {
                ulong w0 = Unsafe.ReadUnaligned<ulong>(ref source);
                ulong w1 = Stride >= 16 ? Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, 8)) : 0;
                ulong w2 = Stride == 24 ? Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, 16)) : 0;
                ulong flag = w0 & 0xFF;
                ulong present = 0UL - flag;
                Unsafe.WriteUnaligned(ref destination, FlagWordOnly ? flag : w0 & KeepWord0 & present);
                if (Stride >= 16)
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 8), w1 & KeepWord1 & present);
                if (Stride == 24)
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 16), w2 & KeepWord2 & present);
                source = ref Unsafe.Add(ref source, Stride);
                destination = ref Unsafe.Add(ref destination, Stride);
            }
        }

        /// <summary>
        /// Indices that spread the two flags across a 48-byte period. The second vector spans both slots,
        /// so its table must include the first and second vectors. Padding indices clear their bytes.
        /// </summary>
        private static class PairFlags
        {
            internal static readonly Vector128<byte> First = ForVector(0, 0);
            internal static readonly Vector128<byte> Middle = ForVector(16, 0);
            internal static readonly Vector128<byte> Last = ForVector(32, 16);

            private static Vector128<byte> ForVector(int start, int tableStart)
            {
                var keep = Keeps();
                var mask = new byte[16];
                for (int i = 0; i < mask.Length; i++)
                {
                    int offset = start + i;
                    mask[i] = keep[offset % 24] == 0 ? byte.MaxValue : (byte)(offset / 24 * 24 - tableStart);
                }
                return Vector128.LoadUnsafe(ref MemoryMarshal.GetArrayDataReference(mask));
            }
        }

        /// <summary>Clear padding and absent values in whole pairs, ending on the last two slots.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void CopyPairs24(ref byte destination, ref byte source, nuint total)
        {
            var first = PairFlags.First;
            var middle = PairFlags.Middle;
            var last = PairFlags.Last;
            nuint end = total - 48;
            nuint i = 0;
            for (; i < end; i += 48)
                CopyPair(ref destination, ref source, i, first, middle, last);
            CopyPair(ref destination, ref source, end, first, middle, last);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyPair(ref byte destination, ref byte source, nuint offset,
            Vector128<byte> first, Vector128<byte> middle, Vector128<byte> last)
        {
            var a = Vector128.LoadUnsafe(ref source, offset);
            var b = Vector128.LoadUnsafe(ref source, offset + 16);
            var c = Vector128.LoadUnsafe(ref source, offset + 32);
            AdvSimd.Multiply(a, AdvSimd.Arm64.VectorTableLookup(a, first)).StoreUnsafe(ref destination, offset);
            AdvSimd.Multiply(b, AdvSimd.Arm64.VectorTableLookup((a, b), middle)).StoreUnsafe(ref destination, offset + 16);
            AdvSimd.Multiply(c, AdvSimd.Arm64.VectorTableLookup(b, last)).StoreUnsafe(ref destination, offset + 32);
        }

        /// <summary>
        /// For a 24-byte stride with a shuffle within 16-byte lanes (pshufb), the indices that give each byte an element
        /// keeps its element's flag, for the three vectors of a period (<paramref name="k"/>) of
        /// <paramref name="width"/> bytes: from the vector itself (the flag in the byte's own 16-byte lane) or, with
        /// <paramref name="previous"/>, from the vector loaded 16 bytes earlier (the flag in the lane before); zero
        /// (an index with the top bit) elsewhere.
        /// </summary>
        private static Vector256<byte> Spread24(int width, int k, bool previous)
        {
            var bytes = new byte[32];
            bytes.AsSpan().Fill(0x80);
            if (Stride != 24)
                return Vector256.Create(bytes);
            var keep = Keeps();
            for (int p = 0; p < width; p++)
            {
                int at = k * width + p, flag = at - at % 24, lane = k * width + (p & ~15);
                if (keep[at % 24] == 0)
                    continue;
                if (flag >= lane)
                {
                    if (!previous)
                        bytes[p] = (byte)(flag - lane);
                }
                else if (previous)
                {
                    bytes[p] = (byte)(flag - (lane - 16));
                }
            }

            return Vector256.Create(bytes);
        }
    }
}
#endif
