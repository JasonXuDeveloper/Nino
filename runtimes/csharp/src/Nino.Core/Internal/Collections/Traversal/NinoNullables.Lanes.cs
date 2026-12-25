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
        /// <summary>
        /// The steps from which <see cref="CopyLanes{TVector, TLanes}"/> aligns its stores: below, the extra step costs
        /// more than the split stores.
        /// </summary>
        private const int AlignFrom = 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyLanes<TVector, TLanes>(ref byte destination, ref byte source, nuint total)
            where TVector : struct
            where TLanes : struct, ILanes
        {
            var lanes = default(TLanes);
            nuint step = (nuint)(LaneStep * Unsafe.SizeOf<TVector>() / 16);
            nuint end = total - step;
            nuint i = 0;
            // Stores at whole vectors of the destination where whole elements lead there (for 24 bytes a step is
            // three vectors, and one or two elements may lead to a line's start): the first step as it lies, then
            // steps from the first aligned element on, which write its overlap again. A store that is not
            // aligned to its width straddles two cache lines, and the stores bound this loop.
            if (total >= AlignFrom * step)
            {
                nuint head = NinoUnsafe.BytesToAligned(ref destination, (nuint)Unsafe.SizeOf<TVector>());
                if (head % (nuint)Stride == 0)
                {
                    lanes.Copy(ref destination, ref source, 0);
                    i = head;
                }
                else if (Unsafe.SizeOf<TVector>() == 64 && Stride != 24 && head % 4 == 0)
                {
                    // No element starts a line (a top-level run, 4 bytes of length into an 8-byte aligned array):
                    // the results moved onto the lines instead.
                    Lanes512.CopyRealigned(ref destination, ref source, total, head);
                    return;
                }
                else if (Unsafe.SizeOf<TVector>() == 64 && Stride == 24 && head % 4 == 0)
                {
                    // The first and the last step as they lie, the lines between them gathered at the
                    // destination's phase.
                    lanes.Copy(ref destination, ref source, 0);
                    Lanes512.CopyGathered24(ref destination, ref source, total, head);
                    lanes.Copy(ref destination, ref source, end);
                    return;
                }
            }

            if (Stride != 24)
                for (; i + 3 * step < end; i += 4 * step)
                    lanes.CopyFour(ref destination, ref source, i);
            for (; i < end; i += step)
                lanes.Copy(ref destination, ref source, i);
            lanes.Copy(ref destination, ref source, end);
        }

        /// <summary>One width of <see cref="CopyLanes"/>: a step (a vector, or the three of a 24-byte period) at a time.</summary>
        private interface ILanes
        {
            void Copy(ref byte destination, ref byte source, nuint offset);

            /// <summary>Four vectors of a stride that tiles one, all loads before the stores.</summary>
            void CopyFour(ref byte destination, ref byte source, nuint offset);
        }

        private readonly struct Lanes512 : ILanes
        {
            /// <summary>One vector of a stride that tiles it (2 to 16 bytes) as the wire holds it.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector512<byte> Cleaned(Vector512<byte> a)
            {
#if NET10_0_OR_GREATER
                if (Multiplies && Gfni.V512.IsSupported)
                    return Kept(a);
#endif
                return Present(a, Tile(a), Keep);
            }

            /// <summary>
            /// The elements of <paramref name="total"/> bytes (a stride that tiles the vector, 8 vectors or more) with
            /// every store but the first and the last two on the destination's 64-byte boundaries, where no element
            /// starts one (<paramref name="head"/>, the bytes to the first, a multiple of 4): each vector cleared
            /// where it lies, as the other loops do, then the bytes of two consecutive results that fall on one line
            /// of the destination joined by a dword permutation across both (vpermt2d, one uop on Ice Lake, Sapphire
            /// Rapids and Zen 4), with an index built once. Four operations a vector for strides up to 8 bytes
            /// (vpshufb, vgf2p8mulb, vpermt2d, the store) where the split store cost more: 1,000 <c>long?</c> 191
            /// ns against 250 unaligned and 164 where elements start a line, <c>Vec3?</c> 208 against 272,
            /// <c>List&lt;long?&gt;</c> 197 against 249, <c>int?</c> 117 against 130 (local, AVX-512 Xeon). Not 24
            /// bytes, whose kernel already spends four or five operations a vector and gained nothing (513 against
            /// 510 to 560). AVX2 has no one-uop dword shift across a 32-byte vector.
            /// </summary>
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void CopyRealigned(ref byte destination, ref byte source, nuint total, nuint head)
            {
                var index = Vector512.Create(0u, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15) +
                            Vector512.Create((uint)head >> 2);
                var previous = Cleaned(Vector512.LoadUnsafe(ref source));
                previous.StoreUnsafe(ref destination);
                nuint i = 0;
                // previous is the vector at i; the store at i + head takes its last bytes and the next one's first.
                for (; i + 256 + 64 <= total; i += 256)
                {
                    var b = Cleaned(Vector512.LoadUnsafe(ref source, i + 64));
                    var c = Cleaned(Vector512.LoadUnsafe(ref source, i + 128));
                    var d = Cleaned(Vector512.LoadUnsafe(ref source, i + 192));
                    var e = Cleaned(Vector512.LoadUnsafe(ref source, i + 256));
                    Avx512F.PermuteVar16x32x2(previous.AsUInt32(), index, b.AsUInt32()).AsByte()
                        .StoreUnsafe(ref destination, i + head);
                    Avx512F.PermuteVar16x32x2(b.AsUInt32(), index, c.AsUInt32()).AsByte()
                        .StoreUnsafe(ref destination, i + 64 + head);
                    Avx512F.PermuteVar16x32x2(c.AsUInt32(), index, d.AsUInt32()).AsByte()
                        .StoreUnsafe(ref destination, i + 128 + head);
                    Avx512F.PermuteVar16x32x2(d.AsUInt32(), index, e.AsUInt32()).AsByte()
                        .StoreUnsafe(ref destination, i + 192 + head);
                    previous = e;
                }

                for (; i + 128 <= total; i += 64)
                {
                    var next = Cleaned(Vector512.LoadUnsafe(ref source, i + 64));
                    Avx512F.PermuteVar16x32x2(previous.AsUInt32(), index, next.AsUInt32()).AsByte()
                        .StoreUnsafe(ref destination, i + head);
                    previous = next;
                }

                // Written up to i + head: the vector at i, and the last one, which ends the run (a whole element
                // from its start, as the stride divides 64), cover the rest.
                previous.StoreUnsafe(ref destination, i);
                Cleaned(Vector512.LoadUnsafe(ref source, total - 64)).StoreUnsafe(ref destination, total - 64);
            }

            /// <summary>
            /// The 64-byte lines of the destination from <c>head + 64</c> to the last whole one, for a 24-byte stride
            /// whose elements never start a line (<paramref name="head"/>, the bytes to the first, a multiple of 4;
            /// the caller writes the first and the last 192 bytes): each line loaded where it lies in the source, each
            /// dword given its element's first dword from the line before and the line (vpermt2d, one uop), the
            /// presence its bit 0 spread over the dword (vpslld 31, vpsrad 31: a flag is 0 or 1 in every
            /// <c>Nullable</c> the runtime makes) and ANDed with the line and the bytes kept (vpternlogd). One port-5
            /// operation a vector where the permutation of the flags (vpermb and two vpermt2b, three uops each on
            /// Intel), the AND, the multiplication and the realignment (vpermt2d) took four or more, and every store
            /// aligned. 1,000 <c>decimal?</c> in the kernel harness 381 ns against 475 for that form (a copy 248);
            /// it needs AVX-512F alone.
            /// </summary>
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void CopyGathered24(ref byte destination, ref byte source, nuint total, nuint head)
            {
                nuint at = head + 64;
                var previous = Vector512.LoadUnsafe(ref source, head);
                int p0 = (int)(at % 24), p1 = (int)((at + 64) % 24), p2 = (int)((at + 128) % 24);
                Vector512<uint> i0 = GatherIndex[p0 / 4], i1 = GatherIndex[p1 / 4], i2 = GatherIndex[p2 / 4];
                Vector512<byte> k0 = GatherKeep[p0 / 4], k1 = GatherKeep[p1 / 4], k2 = GatherKeep[p2 / 4];
                for (; at + 192 <= total; at += 192)
                {
                    var a = Vector512.LoadUnsafe(ref source, at);
                    var b = Vector512.LoadUnsafe(ref source, at + 64);
                    var c = Vector512.LoadUnsafe(ref source, at + 128);
                    Gathered(previous, a, i0, k0).StoreUnsafe(ref destination, at);
                    Gathered(a, b, i1, k1).StoreUnsafe(ref destination, at + 64);
                    Gathered(b, c, i2, k2).StoreUnsafe(ref destination, at + 128);
                    previous = c;
                }

                for (; at + 64 <= total; at += 64)
                {
                    var a = Vector512.LoadUnsafe(ref source, at);
                    Gathered(previous, a, i0, k0).StoreUnsafe(ref destination, at);
                    previous = a;
                    (i0, i1, i2) = (i1, i2, i0);
                    (k0, k1, k2) = (k1, k2, k0);
                }
            }

            /// <summary>One line of <see cref="CopyGathered24"/>.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector512<byte> Gathered(Vector512<byte> previous, Vector512<byte> line,
                Vector512<uint> index, Vector512<byte> keep)
            {
                var first = Avx512F.PermuteVar16x32x2(previous.AsUInt32(), index, line.AsUInt32());
                var present = Avx512F.ShiftRightArithmetic(Avx512F.ShiftLeftLogical(first, 31).AsInt32(), 31);
                return Avx512F.TernaryLogic(line, present.AsByte(), keep, 0x80);
            }


            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Copy(ref byte destination, ref byte source, nuint offset)
            {
                var a = Vector512.LoadUnsafe(ref source, offset);
                if (Stride != 24)
                {
                    Cleaned(a).StoreUnsafe(ref destination, offset);
                    return;
                }

                // Each 8-byte lane takes the first 8 bytes of its element: elements start every third lane, the one a
                // vector starts in up to two lanes before it (in the vector before, within the period).
                var b = Vector512.LoadUnsafe(ref source, offset + 64);
                var c = Vector512.LoadUnsafe(ref source, offset + 128);
#if NET10_0_OR_GREATER
                if (Avx512Vbmi.IsSupported && Gfni.V512.IsSupported && WholeBytes)
                {
                    // Every byte multiplied by its element's flag (vpermb, vpermt2b), the padding by 0 (the flags
                    // ANDed with the bytes kept): the permutation alone on port 5 where the test took it twice.
                    Gfni.V512.GaloisFieldMultiply(a, Avx512Vbmi.PermuteVar64x8(a, FlagBytes0) & Keep)
                        .StoreUnsafe(ref destination, offset);
                    Gfni.V512.GaloisFieldMultiply(b, Avx512Vbmi.PermuteVar64x8x2(a, FlagBytes1, b) & Keep1)
                        .StoreUnsafe(ref destination, offset + 64);
                    Gfni.V512.GaloisFieldMultiply(c, Avx512Vbmi.PermuteVar64x8x2(b, FlagBytes2, c) & Keep2)
                        .StoreUnsafe(ref destination, offset + 128);
                    return;
                }
#endif
                if (Avx512Vbmi.IsSupported)
                {
                    // Every byte of each 8-byte lane takes its element's flag (vpermb, vpermt2b), so the lanes are
                    // tested as they are: one op fewer than moving the lanes and isolating the flag.
                    Present(a, Avx512Vbmi.PermuteVar64x8(a, FlagBytes0), Keep, true)
                        .StoreUnsafe(ref destination, offset);
                    Present(b, Avx512Vbmi.PermuteVar64x8x2(a, FlagBytes1, b), Keep1, true)
                        .StoreUnsafe(ref destination, offset + 64);
                    Present(c, Avx512Vbmi.PermuteVar64x8x2(b, FlagBytes2, c), Keep2, true)
                        .StoreUnsafe(ref destination, offset + 128);
                    return;
                }

                var a8 = a.AsUInt64();
                var b8 = b.AsUInt64();
                Present(a, Avx512F.PermuteVar8x64(a8, Vector512.Create(0UL, 0, 0, 3, 3, 3, 6, 6)).AsByte(), Keep)
                    .StoreUnsafe(ref destination, offset);
                Present(b, Avx512F.PermuteVar8x64x2(a8, Vector512.Create(6UL, 9, 9, 9, 12, 12, 12, 15), b8).AsByte(),
                    Keep1).StoreUnsafe(ref destination, offset + 64);
                Present(c, Avx512F.PermuteVar8x64x2(b8, Vector512.Create(7UL, 7, 10, 10, 10, 13, 13, 13),
                    c.AsUInt64()).AsByte(), Keep2).StoreUnsafe(ref destination, offset + 128);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void CopyFour(ref byte destination, ref byte source, nuint offset)
            {
                var a = Vector512.LoadUnsafe(ref source, offset);
                var b = Vector512.LoadUnsafe(ref source, offset + 64);
                var c = Vector512.LoadUnsafe(ref source, offset + 128);
                var d = Vector512.LoadUnsafe(ref source, offset + 192);
                Cleaned(a).StoreUnsafe(ref destination, offset);
                Cleaned(b).StoreUnsafe(ref destination, offset + 64);
                Cleaned(c).StoreUnsafe(ref destination, offset + 128);
                Cleaned(d).StoreUnsafe(ref destination, offset + 192);
            }

            /// <summary>
            /// For a 16-byte stride, every byte of each element its flag (vpshufb with index 0 in each 16-byte lane),
            /// tested as it is.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector512<byte> Tile(Vector512<byte> value) =>
                Stride != 16 ? value : Avx512BW.Shuffle(value, Vector512<byte>.Zero);

            /// <summary>
            /// <paramref name="value"/> & <paramref name="keep"/> in the lanes whose <paramref name="flags"/> (the
            /// element's flag at <see cref="Flags"/>, or in every byte when <paramref name="spread"/>; for 16 always)
            /// are not zero, zero in the others: a test into a mask register and a masked AND (vptestm, vpand {k}{z}).
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector512<byte> Present(Vector512<byte> value, Vector512<byte> flags, Vector512<byte> keep,
                bool spread = false)
            {
                var kept = value & keep;
                if (!spread && Stride != 16)
                    flags &= Flags;
                return Stride == 2
                    ? Vector512.ConditionalSelect(~Vector512.Equals(flags.AsUInt16(), Vector512<ushort>.Zero),
                        kept.AsUInt16(), Vector512<ushort>.Zero).AsByte()
                    : Stride == 4
                        ? Vector512.ConditionalSelect(~Vector512.Equals(flags.AsUInt32(), Vector512<uint>.Zero),
                            kept.AsUInt32(), Vector512<uint>.Zero).AsByte()
                        : Vector512.ConditionalSelect(~Vector512.Equals(flags.AsUInt64(), Vector512<ulong>.Zero),
                            kept.AsUInt64(), Vector512<ulong>.Zero).AsByte();
            }
        }

        private readonly struct Lanes256 : ILanes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Copy(ref byte destination, ref byte source, nuint offset)
            {
                var a = Vector256.LoadUnsafe(ref source, offset);
                if (Stride != 24)
                {
                    Cleaned(a).StoreUnsafe(ref destination, offset);
                    return;
                }

                var b = Vector256.LoadUnsafe(ref source, offset + 32);
                var c = Vector256.LoadUnsafe(ref source, offset + 64);
                if (Avx2.IsSupported && WholeBytes)
                {
                    if (!Avx512F.IsSupported)
                    {
                        // The first two flags lie in a. The middle vector takes the upper lane of a and b.
                        // The load at byte 48 contains the last two flags and stays within the 96-byte period.
                        var first = Avx2.Permute4x64(a.AsUInt64(), 0b_11_00_00_00).AsByte();
                        var middle = Avx2.Permute2x128(a, b, 0x31);
                        var last = Avx2.Permute4x64(Vector256.LoadUnsafe(ref source, offset + 48).AsUInt64(),
                            0b_11_11_11_00).AsByte();
                        Times(a, Avx2.Shuffle(first, PermutedFlags0)).StoreUnsafe(ref destination, offset);
                        Times(b, Avx2.Shuffle(middle, PermutedFlags1)).StoreUnsafe(ref destination, offset + 32);
                        Times(c, Avx2.Shuffle(last, PermutedFlags2)).StoreUnsafe(ref destination, offset + 64);
                        return;
                    }

                    // Each byte its element's flag from its own 16-byte lane or, through the vector loaded 16 bytes
                    // earlier, the lane before (two pshufb, por), then the multiplication: four operations a vector
                    // within lanes, where moving the lanes took six with a cross-lane permutation in most.
                    var w = offset >= 16
                        ? Vector256.LoadUnsafe(ref source, offset - 16)
                        : Vector256.Create(a.GetLower(), a.GetLower());
                    Times(a, Avx2.Shuffle(a, Own0) | Avx2.Shuffle(w, Before0)).StoreUnsafe(ref destination, offset);
                    w = Vector256.LoadUnsafe(ref source, offset + 16);
                    Times(b, Avx2.Shuffle(b, Own1) | Avx2.Shuffle(w, Before1))
                        .StoreUnsafe(ref destination, offset + 32);
                    w = Vector256.LoadUnsafe(ref source, offset + 48);
                    Times(c, Avx2.Shuffle(c, Own2) | Avx2.Shuffle(w, Before2))
                        .StoreUnsafe(ref destination, offset + 64);
                    return;
                }

                // As Lanes512's: elements start at lanes 0, 3, 6 and 9 of the three vectors (lanes 4 and 5 take lane
                // 3's, lane 8 lane 6's).
                var a8 = a.AsUInt64();
                var b8 = b.AsUInt64();
                var c8 = c.AsUInt64();
                Vector256<ulong> fb, fc;
                if (Avx512F.VL.IsSupported)
                {
                    fb = Avx512F.VL.PermuteVar4x64x2(a8, Vector256.Create(3UL, 3, 6, 6), b8);
                    fc = Avx512F.VL.PermuteVar4x64x2(b8, Vector256.Create(2UL, 5, 5, 5), c8);
                }
                else
                {
                    var b2 = Vector256.Shuffle(b8, Vector256.Create(2UL, 2, 2, 2));
                    fb = Vector256.ConditionalSelect(Vector256.Create(ulong.MaxValue, ulong.MaxValue, 0, 0),
                        Vector256.Shuffle(a8, Vector256.Create(3UL, 3, 3, 3)), b2);
                    fc = Vector256.ConditionalSelect(Vector256.Create(ulong.MaxValue, 0, 0, 0), b2,
                        Vector256.Shuffle(c8, Vector256.Create(1UL, 1, 1, 1)));
                }

                Present(a, Vector256.Shuffle(a8, Vector256.Create(0UL, 0, 0, 3)).AsByte(), Keep.GetLower())
                    .StoreUnsafe(ref destination, offset);
                Present(b, fb.AsByte(), Keep.GetUpper()).StoreUnsafe(ref destination, offset + 32);
                Present(c, fc.AsByte(), Keep1.GetLower()).StoreUnsafe(ref destination, offset + 64);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void CopyFour(ref byte destination, ref byte source, nuint offset)
            {
                var a = Vector256.LoadUnsafe(ref source, offset);
                var b = Vector256.LoadUnsafe(ref source, offset + 32);
                var c = Vector256.LoadUnsafe(ref source, offset + 64);
                var d = Vector256.LoadUnsafe(ref source, offset + 96);
                Cleaned(a).StoreUnsafe(ref destination, offset);
                Cleaned(b).StoreUnsafe(ref destination, offset + 32);
                Cleaned(c).StoreUnsafe(ref destination, offset + 64);
                Cleaned(d).StoreUnsafe(ref destination, offset + 96);
            }

            // Each byte takes its slot's 0/1 flag; a zero index result clears padding as well.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector256<byte> Cleaned(Vector256<byte> a)
            {
#if NET10_0_OR_GREATER
                if (Multiplies && Gfni.V256.IsSupported)
                    return Kept(a);
#endif
                if (Avx2.IsSupported)
                {
                    return Avx2.Sign(a.AsSByte(), Avx2.Shuffle(a, SpreadFlags256).AsSByte()).AsByte();
                }

                return Present(a, Tile(a), Keep.GetLower());
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector256<byte> Tile(Vector256<byte> value) =>
                Stride != 16 ? value : Avx2.Shuffle(value, Vector256<byte>.Zero);

            /// <summary>As Lanes512's: a mask register with AVX-512 (VL), else a compare and an AND NOT.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector256<byte> Present(Vector256<byte> value, Vector256<byte> flags, Vector256<byte> keep)
            {
                var kept = value & keep;
                if (Stride != 16)
                    flags &= Flags.GetLower();
                if (Avx512F.VL.IsSupported)
                    return Stride == 2
                        ? Vector256.ConditionalSelect(~Vector256.Equals(flags.AsUInt16(), Vector256<ushort>.Zero),
                            kept.AsUInt16(), Vector256<ushort>.Zero).AsByte()
                        : Stride == 4
                            ? Vector256.ConditionalSelect(~Vector256.Equals(flags.AsUInt32(), Vector256<uint>.Zero),
                                kept.AsUInt32(), Vector256<uint>.Zero).AsByte()
                            : Vector256.ConditionalSelect(~Vector256.Equals(flags.AsUInt64(), Vector256<ulong>.Zero),
                                kept.AsUInt64(), Vector256<ulong>.Zero).AsByte();
                var absent = Stride == 2 ? Vector256.Equals(flags.AsUInt16(), Vector256<ushort>.Zero).AsByte()
                    : Stride == 4 ? Vector256.Equals(flags.AsUInt32(), Vector256<uint>.Zero).AsByte()
                    : Vector256.Equals(flags.AsUInt64(), Vector256<ulong>.Zero).AsByte();
                return Vector256.AndNot(kept, absent);
            }
        }

        private readonly struct Lanes128 : ILanes
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Copy(ref byte destination, ref byte source, nuint offset)
            {
                var keep = Keep.GetLower().GetLower();
                var a = Vector128.LoadUnsafe(ref source, offset);
                if (Stride != 24)
                {
                    Cleaned(a).StoreUnsafe(ref destination, offset);
                    return;
                }

                var b = Vector128.LoadUnsafe(ref source, offset + 16);
                var c = Vector128.LoadUnsafe(ref source, offset + 32);
                if (Ssse3.IsSupported && WholeBytes)
                {
                    // As Lanes256's: each byte its element's flag from its own vector or the one before.
                    Times(a, Ssse3.Shuffle(a, Own16_0)).StoreUnsafe(ref destination, offset);
                    Times(b, Ssse3.Shuffle(b, Own16_1) | Ssse3.Shuffle(a, Before16_1))
                        .StoreUnsafe(ref destination, offset + 16);
                    Times(c, Ssse3.Shuffle(c, Own16_2) | Ssse3.Shuffle(b, Before16_2))
                        .StoreUnsafe(ref destination, offset + 32);
                    return;
                }

                // Two elements: the first in lanes 0 to 2, the second in lanes 3 to 5 of the three vectors.
                var first = Present(a).AsUInt64();
                var second = Present(b).AsUInt64();
                (a & Vector128.Shuffle(first, Vector128.Create(0UL, 0)).AsByte() & keep)
                    .StoreUnsafe(ref destination, offset);
                (b & Vector128.ConditionalSelect(Vector128.Create(0, ulong.MaxValue), second, first).AsByte() &
                 Keep.GetLower().GetUpper()).StoreUnsafe(ref destination, offset + 16);
                (c & Vector128.Shuffle(second, Vector128.Create(1UL, 1)).AsByte() & Keep.GetUpper().GetLower())
                    .StoreUnsafe(ref destination, offset + 32);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void CopyFour(ref byte destination, ref byte source, nuint offset)
            {
                var a = Vector128.LoadUnsafe(ref source, offset);
                var b = Vector128.LoadUnsafe(ref source, offset + 16);
                var c = Vector128.LoadUnsafe(ref source, offset + 32);
                var d = Vector128.LoadUnsafe(ref source, offset + 48);
                Cleaned(a).StoreUnsafe(ref destination, offset);
                Cleaned(b).StoreUnsafe(ref destination, offset + 16);
                Cleaned(c).StoreUnsafe(ref destination, offset + 32);
                Cleaned(d).StoreUnsafe(ref destination, offset + 48);
            }

            /// <summary>
            /// One vector of a stride that tiles it as the wire holds it: with SSSE3 each byte its element's flag
            /// (pshufb), then the multiplication (GFNI) or a compare and an AND NOT
            /// (<see cref="Spread(Vector128{byte}, Vector128{byte})"/>): two or three operations where the lane test
            /// took five.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector128<byte> Cleaned(Vector128<byte> a) => Ssse3.IsSupported
                ? Spread(a, SpreadFlags)
                : a & Present(Tile(a)) & Keep.GetLower().GetLower();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector128<byte> Tile(Vector128<byte> value) => Stride != 16
                ? value
                : Vector128.Shuffle(value.AsUInt64(), Vector128.Create(0UL, 0)).AsByte();

            /// <summary>
            /// All ones in the lanes (of the stride's width; 8 bytes for 16 and 24) whose <see cref="Flags"/> bytes are
            /// not zero.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static Vector128<byte> Present(Vector128<byte> value)
            {
                value &= Flags.GetLower().GetLower();
                return Stride == 2 ? ~Vector128.Equals(value.AsUInt16(), Vector128<ushort>.Zero).AsByte()
                    : Stride == 4 ? ~Vector128.Equals(value.AsUInt32(), Vector128<uint>.Zero).AsByte()
                    : ~Vector128.Equals(value.AsUInt64(), Vector128<ulong>.Zero).AsByte();
            }
        }
    }
}
#endif
