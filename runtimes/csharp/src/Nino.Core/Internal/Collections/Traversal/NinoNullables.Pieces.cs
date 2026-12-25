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
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static void CopyPieces(ref byte destination, ref byte source, int count)
        {
            if (Grouped20 && count >= 4)
            {
                int grouped = count & ~3;
                CopyPieceGroups(ref destination, ref source, grouped * Stride);
                if (grouped == count)
                    return;
                source = ref Unsafe.Add(ref source, grouped * Stride);
                destination = ref Unsafe.Add(ref destination, grouped * Stride);
                count -= grouped;
            }

            if (HeaderAndPayload)
            {
                CopyHeaderAndPayload(ref destination, ref source, count);
                return;
            }

            // Read each slot from source: an earlier store can overlap the next destination slot.
            // Only earlier stores may overlap, and the final store ends within its slot.
            ref byte keep = ref MemoryMarshal.GetArrayDataReference(PieceKeeps);
            ref byte last = ref Unsafe.Add(ref source, (nuint)(uint)(count - 1) * (nuint)Stride);
            while (Unsafe.IsAddressLessThan(ref source, ref last))
            {
                Piece(ref destination, ref source, ref keep, PieceRunsAhead);
                source = ref Unsafe.Add(ref source, Stride);
                destination = ref Unsafe.Add(ref destination, Stride);
            }

            Piece(ref destination, ref source, ref keep, false);
        }

        // Four slots span five vectors. AVX2 blends the two flags at their own dword positions,
        // SSSE3 shuffles them into dwords 0 and 2, and Arm64 indexes both vectors directly.
        private static readonly Vector128<byte> Group0 = PieceGroupMask(0), Group1 = PieceGroupMask(1),
            Group2 = PieceGroupMask(2), Group3 = PieceGroupMask(3), Group4 = PieceGroupMask(4);

        private static Vector128<byte> PieceGroupMask(int phase)
        {
            if (!Grouped20)
                return default;
            Span<byte> mask = stackalloc byte[16];
            for (int i = 0; i < mask.Length; i++)
            {
                int within = (phase * 16 + i) % Stride;
                int flag = 16 + i - within;
                if (phase is 0 or 4 || Avx2.IsSupported)
                    flag &= 15;
                else if (!AdvSimd.Arm64.IsSupported)
                    flag = flag < 16 ? 0 : 8;
                mask[i] = PieceKeeps[within] == 0 ? (byte)0xFF : (byte)flag;
            }
            return Vector128.Create((ReadOnlySpan<byte>)mask);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> GroupFlags(Vector128<byte> previous, Vector128<byte> current, Vector128<byte> mask,
            [System.Diagnostics.CodeAnalysis.ConstantExpected] byte shuffle,
            [System.Diagnostics.CodeAnalysis.ConstantExpected] byte blend) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup((previous, current), mask)
                : Ssse3.Shuffle(Avx2.IsSupported
                    ? Avx2.Blend(previous.AsInt32(), current.AsInt32(), blend).AsByte()
                    : Sse.Shuffle(previous.AsSingle(), current.AsSingle(), shuffle).AsByte(), mask);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> GroupFlags(Vector128<byte> source, Vector128<byte> mask) =>
            AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(source, mask) : Ssse3.Shuffle(source, mask);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyPieceGroups(ref byte destination, ref byte source, int bytes)
        {
            var vectors = default(NinoVectors128);
            var f0 = Group0;
            var f1 = Group1;
            var f2 = Group2;
            var f3 = Group3;
            var f4 = Group4;
            for (nuint at = 0; at < (nuint)bytes; at += 80)
            {
                var a = vectors.Load(ref source, at);
                var b = vectors.Load(ref source, at + 16);
                var c = vectors.Load(ref source, at + 32);
                var d = vectors.Load(ref source, at + 48);
                var e = vectors.Load(ref source, at + 64);
                vectors.Store(Kept128(a, GroupFlags(a, f0)), ref destination, at);
                vectors.Store(Kept128(b, GroupFlags(a, b, f1, 0x10, 2)), ref destination, at + 16);
                vectors.Store(Kept128(c, GroupFlags(b, c, f2, 0x21, 4)), ref destination, at + 32);
                vectors.Store(Kept128(d, GroupFlags(c, d, f3, 0x32, 8)), ref destination, at + 48);
                vectors.Store(Kept128(e, GroupFlags(d, f4)), ref destination, at + 64);
            }
        }

        // An isolated slot has a four-byte header and a full 16-byte payload. Load a pair before either is stored.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyHeaderAndPayload(ref byte destination, ref byte source, int count)
        {
            for (; count >= 2; count -= 2)
            {
                uint a = source, b = Unsafe.Add(ref source, 20);
                var first = Vector128.LoadUnsafe(ref source, 4);
                var second = Vector128.LoadUnsafe(ref source, 24);
                StorePayload(ref destination, a, first);
                StorePayload(ref Unsafe.Add(ref destination, 20), b, second);
                source = ref Unsafe.Add(ref source, 40);
                destination = ref Unsafe.Add(ref destination, 40);
            }
            if (count != 0)
                StorePayload(ref destination, source, Vector128.LoadUnsafe(ref source, 4));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StorePayload(ref byte destination, uint flag, Vector128<byte> payload)
        {
            Unsafe.WriteUnaligned(ref destination, flag);
            (payload & Vector128.Create(0U - flag).AsByte()).StoreUnsafe(ref destination, 4);
        }

        /// <summary>
        /// One element of <see cref="CopyPieces"/>, its last vector running ahead when <paramref name="ahead"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Piece(ref byte destination, ref byte source, ref byte keep, bool ahead)
        {
            var head = PieceVectors == 0 ? Vector128.LoadUnsafe(ref source) : default;
            Vector256<byte> present32 = default;
            Vector128<byte> present16;
            if (PieceWidth == 64)
            {
                var present64 = Whole512(ref destination, ref source, ref keep, ahead);
                if (ahead)
                    return;
                present32 = present64.GetLower();
                present16 = present32.GetLower();
            }
            else if (PieceWidth == 32)
            {
                present32 = Whole256(ref destination, ref source, ref keep, head, ahead);
                if (ahead)
                    return;
                present16 = present32.GetLower();
            }
            else
            {
                present16 = Whole128(ref destination, ref source, ref keep, ahead);
                if (ahead)
                    return;
            }

            nuint at = (nuint)(PieceWidth * PieceVectors);
            if (PieceWidth == 64 && (PieceTail & 32) != 0)
            {
                Kept256(Vector256.LoadUnsafe(ref source, at), present32 & Vector256.LoadUnsafe(ref keep, at))
                    .StoreUnsafe(ref destination, at);
                at += 32;
            }

            if (PieceWidth >= 32 && (PieceTail & 16) != 0)
            {
                Kept128(Vector128.LoadUnsafe(ref source, at), present16 & Vector128.LoadUnsafe(ref keep, at))
                    .StoreUnsafe(ref destination, at);
                at += 16;
            }

            ulong present = 0UL - source;
            if ((Stride & 8) != 0)
            {
                ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, at)) & present;
                word &= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref keep, at));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at), word);
                at += 8;
            }

            if ((Stride & 4) != 0)
            {
                uint word = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, at)) & (uint)present;
                word &= Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref keep, at));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at), word);
                at += 4;
            }

            if ((Stride & 2) != 0)
            {
                uint word = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref source, at)) & (uint)present;
                word &= Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref keep, at));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, at), (ushort)word);
                at += 2;
            }

            if ((Stride & 1) != 0)
                Unsafe.Add(ref destination, at) =
                    (byte)(Unsafe.Add(ref source, at) & (uint)present & Unsafe.Add(ref keep, at));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<byte> Whole512(ref byte destination, ref byte source, ref byte keep,
            bool ahead)
        {
            int n = PieceVectors + (ahead ? 1 : 0);
            var a = Vector512.LoadUnsafe(ref source);
            Vector512<byte> b = default, c = default, d = default;
            var present = Spread512(a.GetLower().GetLower());
            if (n > 1)
                b = Vector512.LoadUnsafe(ref source, 64);
            if (n > 2)
                c = Vector512.LoadUnsafe(ref source, 128);
            if (n > 3)
                d = Vector512.LoadUnsafe(ref source, 192);
            (PieceKeepEnd > 0 ? Kept512(a, present & PieceKeep0) : Kept512(a, present))
                .StoreUnsafe(ref destination);
            if (n > 1)
                (PieceKeepEnd > 64 ? Kept512(b, present & PieceKeep1) : Kept512(b, present))
                    .StoreUnsafe(ref destination, 64);
            if (n > 2)
                (PieceKeepEnd > 128 ? Kept512(c, present & PieceKeep2) : Kept512(c, present))
                    .StoreUnsafe(ref destination, 128);
            if (n > 3)
                (PieceKeepEnd > 192 ? Kept512(d, present & PieceKeep3) : Kept512(d, present))
                    .StoreUnsafe(ref destination, 192);
            for (nuint at = 256; at < (nuint)(64 * n); at += 64)
                Kept512(Vector512.LoadUnsafe(ref source, at), present & Vector512.LoadUnsafe(ref keep, at))
                    .StoreUnsafe(ref destination, at);
            return present;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Whole256(ref byte destination, ref byte source, ref byte keep,
            Vector128<byte> head, bool ahead)
        {
            int n = PieceVectors + (ahead ? 1 : 0);
            Vector256<byte> a = default, b = default, c = default, d = default;
            if (n > 0)
            {
                a = Vector256.LoadUnsafe(ref source);
                head = a.GetLower();
            }

            var present = Spread256(head);
            if (n > 1)
                b = Vector256.LoadUnsafe(ref source, 32);
            if (n > 2)
                c = Vector256.LoadUnsafe(ref source, 64);
            if (n > 3)
                d = Vector256.LoadUnsafe(ref source, 96);
            if (n > 0)
                (PieceKeepEnd > 0 ? Kept256(a, present & PieceKeep0.GetLower()) : Kept256(a, present))
                    .StoreUnsafe(ref destination);
            if (n > 1)
                (PieceKeepEnd > 32 ? Kept256(b, present & PieceKeep1.GetLower()) : Kept256(b, present))
                    .StoreUnsafe(ref destination, 32);
            if (n > 2)
                (PieceKeepEnd > 64 ? Kept256(c, present & PieceKeep2.GetLower()) : Kept256(c, present))
                    .StoreUnsafe(ref destination, 64);
            if (n > 3)
                (PieceKeepEnd > 96 ? Kept256(d, present & PieceKeep3.GetLower()) : Kept256(d, present))
                    .StoreUnsafe(ref destination, 96);
            for (nuint at = 128; at < (nuint)(32 * n); at += 32)
                Kept256(Vector256.LoadUnsafe(ref source, at), present & Vector256.LoadUnsafe(ref keep, at))
                    .StoreUnsafe(ref destination, at);
            return present;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Whole128(ref byte destination, ref byte source, ref byte keep,
            bool ahead)
        {
            int n = PieceVectors + (ahead ? 1 : 0);
            var a = Vector128.LoadUnsafe(ref source);
            Vector128<byte> b = default, c = default, d = default;
            var present = Spread128(a);
            if (n > 1)
                b = Vector128.LoadUnsafe(ref source, 16);
            if (n > 2)
                c = Vector128.LoadUnsafe(ref source, 32);
            if (n > 3)
                d = Vector128.LoadUnsafe(ref source, 48);
            (PieceKeepEnd > 0 ? Kept128(a, present & PieceKeep0.GetLower().GetLower()) : Kept128(a, present))
                .StoreUnsafe(ref destination);
            if (n > 1)
                (PieceKeepEnd > 16 ? Kept128(b, present & PieceKeep1.GetLower().GetLower()) : Kept128(b, present))
                    .StoreUnsafe(ref destination, 16);
            if (n > 2)
                (PieceKeepEnd > 32 ? Kept128(c, present & PieceKeep2.GetLower().GetLower()) : Kept128(c, present))
                    .StoreUnsafe(ref destination, 32);
            if (n > 3)
                (PieceKeepEnd > 48 ? Kept128(d, present & PieceKeep3.GetLower().GetLower()) : Kept128(d, present))
                    .StoreUnsafe(ref destination, 48);
            for (nuint at = 64; at < (nuint)(16 * n); at += 16)
                Kept128(Vector128.LoadUnsafe(ref source, at), present & Vector128.LoadUnsafe(ref keep, at))
                    .StoreUnsafe(ref destination, at);
            return present;
        }

        /// <summary>
        /// <paramref name="value"/>'s bytes kept where <paramref name="by"/>'s are 1, zero where they are 0: a
        /// multiplication (GFNI), else ANDed with 0 - by.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<byte> Kept512(Vector512<byte> value, Vector512<byte> by)
        {
#if NET10_0_OR_GREATER
            if (Gfni.V512.IsSupported)
                return Gfni.V512.GaloisFieldMultiply(value, by);
#endif
            return value & (Vector512<byte>.Zero - by);
        }

        /// <summary><see cref="Kept512"/> for 32 bytes: vgf2p8mulb, else vpsignb.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Kept256(Vector256<byte> value, Vector256<byte> by) => Times(value, by);

        /// <summary><see cref="Kept512"/> for 16 bytes: mul (Arm64), gf2p8mulb or psignb, else an AND.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Kept128(Vector128<byte> value, Vector128<byte> by)
        {
            if (AdvSimd.Arm64.IsSupported)
                return AdvSimd.Multiply(value, by);
            if (Ssse3.IsSupported)
                return Times(value, by);
            return value & (Vector128<byte>.Zero - by);
        }

        /// <summary>The first byte of <paramref name="head"/> in each of 64 bytes: vpbroadcastb.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<byte> Spread512(Vector128<byte> head) =>
            Avx512BW.IsSupported ? Avx512BW.BroadcastScalarToVector512(head) : default;

        /// <summary>The first byte of <paramref name="head"/> in each of 32 bytes: vpbroadcastb.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Spread256(Vector128<byte> head) =>
            Avx2.IsSupported ? Avx2.BroadcastScalarToVector256(head) : default;

        /// <summary>The first byte of <paramref name="head"/> in each of 16 bytes: dup, vpbroadcastb, pshufb.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Spread128(Vector128<byte> head)
        {
            if (AdvSimd.Arm64.IsSupported)
                return AdvSimd.DuplicateSelectedScalarToVector128(head, 0);
            if (Avx2.IsSupported)
                return Avx2.BroadcastScalarToVector128(head);
            if (Ssse3.IsSupported)
                return Ssse3.Shuffle(head, Vector128<byte>.Zero);
            return Vector128.Create(head.ToScalar());
        }
    }
}
#endif
