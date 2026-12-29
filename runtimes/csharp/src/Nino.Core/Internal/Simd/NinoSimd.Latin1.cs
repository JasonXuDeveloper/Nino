#if NET8_0_OR_GREATER
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    internal static partial class NinoSimd
    {
        /// <summary>
        /// <see cref="NinoStrings.SameLatin1"/> for 1 to 63 chars, using hardware-appropriate widening blocks and
        /// overlapping tails within the checked input. Fewer than eight chars use scalar widening.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool SameShortLatin1(ref byte source, string value)
        {
            // Widened as little-endian words: big-endian machines compare through SameLatin1.
            if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                nuint n = (uint)value.Length;
                ref ushort chars = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value.AsSpan()));
                if (n >= 8)
                {
                    if (n < 16)
                        return SameLatin1Ends(ref source, ref chars, n);
                    if (n >= 16 && (Avx512BW.IsSupported || Avx2.IsSupported))
                        return SameWideShortLatin1(ref source, ref chars, n);

                    // ReadyToRun folds the x64 baseline ISA even when it leaves the Arm64 test as a call.
                    if (n >= 24 && HasArm64)
                        return SameMediumLatin1(ref source, ref chars, n);

                    var diff = Vector128<ushort>.Zero;
                    for (nuint i = 0; i < n - 8; i += 8)
                        diff |= WidenEight(ref Unsafe.Add(ref source, (nint)i)) ^ Vector128.LoadUnsafe(ref chars, i);
                    diff |= WidenEight(ref Unsafe.Add(ref source, (nint)(n - 8))) ^ Vector128.LoadUnsafe(ref chars, n - 8);
                    return diff == Vector128<ushort>.Zero;
                }

                if (n >= 4)
                    return SameLatin1FourEnds(ref source, ref chars, n);
                for (nuint i = 0; i < n; i++)
                {
                    if (Unsafe.Add(ref source, (nint)i) != Unsafe.Add(ref chars, (nint)i))
                        return false;
                }

                return true;
            }
            return NinoStrings.SameLatin1(ref source, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryReuseLatin1Block(ref byte source, int available, string value, out int size)
        {
            uint length = (uint)value.Length;
            size = (int)length + 1;
            if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian ||
                length - 4 >= 12 || length >= (uint)available || source != (byte)(2 * length + 1))
                return false;

            ref byte charsOnWire = ref Unsafe.Add(ref source, 1);
            ref ushort chars = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value.AsSpan()));
            return length < 8 ? SameLatin1FourEnds(ref charsOnWire, ref chars, length)
                : SameLatin1Ends(ref charsOnWire, ref chars, length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SameLatin1FourEnds(ref byte source, ref ushort chars, nuint length)
        {
            nint last = (nint)(length - 4);
            ref byte head = ref Unsafe.As<ushort, byte>(ref chars);
            ref byte tail = ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref chars, last));
            var first = NinoStrings.Spread4(NinoUnsafe.Read<uint>(ref source)) ^ NinoUnsafe.Read<ulong>(ref head);
            var end = NinoStrings.Spread4(NinoUnsafe.Read<uint>(ref Unsafe.Add(ref source, last))) ^ NinoUnsafe.Read<ulong>(ref tail);
            return (first | end) == 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SameLatin1Ends(ref byte source, ref ushort chars, nuint length)
        {
            nuint last = length - 8;
            var first = WidenEight(ref source) ^ Vector128.LoadUnsafe(ref chars);
            var tail = WidenEight(ref Unsafe.Add(ref source, (nint)last)) ^ Vector128.LoadUnsafe(ref chars, last);
            return (first | tail) == Vector128<ushort>.Zero;
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static bool SameMediumLatin1(ref byte source, ref ushort chars, nuint count)
        {
            nuint last = count - 16;
            var diff = CompareLatin1_128.Difference(ref source, ref chars, last);
            for (nuint offset = 0; offset < last; offset += 16)
                diff |= CompareLatin1_128.Difference(ref source, ref chars, offset);
            return diff == Vector128<ushort>.Zero;
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static bool SameWideShortLatin1(ref byte source, ref ushort chars, nuint count)
        {
            if (count >= 32 && Prefer512)
                return SameLatin1Blocks<CompareShortLatin1_512>(ref source, ref chars, count);
            if (Avx2.IsSupported)
                return SameLatin1Blocks<CompareShortLatin1_256>(ref source, ref chars, count);
            return SameLatin1Blocks<CompareLatin1_128>(ref source, ref chars, count);
        }

        /// <summary>The eight bytes at <paramref name="source"/> as the eight chars they are in Latin-1.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> WidenEight(ref byte source) => Vector128.WidenLower(LoadLower(ref source));

        // As a double, loaded into the vector register, not by way of a general one: Arm64 inserts that into a register
        // whose other half stays, so each string of a run waited for the one before it (4 to 7 chars: six cycles each).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> LoadLower(ref byte source) =>
            Vector128.CreateScalarUnsafe(NinoUnsafe.Read<double>(ref source)).AsByte();

        /// <summary>The four chars at <paramref name="first"/> and the four at <paramref name="second"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<ushort> LoadFours(ref char first, ref char second) => Vector128.Create(
            NinoUnsafe.Read<double>(ref Unsafe.As<char, byte>(ref first)),
            NinoUnsafe.Read<double>(ref Unsafe.As<char, byte>(ref second))).AsUInt16();

        /// <summary>The low bytes of the four chars in <paramref name="chars"/>, all below U+0100.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<byte> NarrowFour(ulong chars)
        {
            var words = Vector128.CreateScalarUnsafe(BitConverter.UInt64BitsToDouble(chars)).AsUInt16(); // as LoadLower
            return PackNarrow16(words, words);
        }

        /// <summary>Whether a char has one of the bits of <paramref name="wide"/>, <see cref="NinoStrings.NotLatin1"/>
        /// or <see cref="NinoStrings.NotAscii"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool AnyWide(Vector128<ushort> chars, ushort wide)
        {
            // Arm64 has no test of a vector: a mask, the pairs' maximum and a compare take six instructions, a shift
            // that drops the other bits three (saturating, or a char of U+8000 lost its only bit).
            bool any;
            if (!AdvSimd.IsSupported)
                any = (chars & Vector128.Create(wide)) != Vector128<ushort>.Zero;
            else if (wide == NinoStrings.NotLatin1)
                any = AdvSimd.ShiftRightLogicalNarrowingLower(chars, 8).AsUInt64().ToScalar() != 0;
            else
                any = AdvSimd.ShiftRightLogicalNarrowingSaturateLower(chars, 7).AsUInt64().ToScalar() != 0;
            return any;
        }

#if NET10_0_OR_GREATER
        // Up to 16 chars with AVX-512BW+VL (NinoStrings.NarrowShort): a fault-suppressing masked load of exactly the
        // string's n chars, a test of their high bytes, and one 16-byte store into the space MaxSize reserves; one
        // short path for every length up to 16, where the shared form has three (a loop, words, two overlapping
        // vectors). Each helper returns once, so the caller's test is a branch on the vector, not on a bool kept in a
        // register. The load takes a pointer: fixed, as a string can move between taking its address and the load (a
        // pinned slot is two stores to the stack); a masked store as well cost 0.3 ns more per string (str9 writes 3.6
        // against 3.35 us), so the store is a plain one.

        /// <summary>The <paramref name="n"/> chars at <paramref name="chars"/> (at most 16), zeros after.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe Vector256<ushort> LoadMasked16(ref char chars, nuint n)
        {
            fixed (char* source = &chars)
                return Avx512BW.VL.MaskLoad((ushort*)source,
                    Vector256.LessThan(Vector256<ushort>.Indices, Vector256.Create((ushort)n)), Vector256<ushort>.Zero);
        }

        /// <summary>The low bytes of the 16 chars of <paramref name="chars"/> at <paramref name="destination"/>,
        /// which has room for 16 bytes (<see cref="NinoStrings.MaxSize"/> reserves them).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void StoreNarrow16(ref byte destination, Vector256<ushort> chars) =>
            Avx512BW.VL.ConvertToVector128Byte(chars).StoreUnsafe(ref destination);
#endif

        /// <summary>
        /// Narrows the <paramref name="n"/> chars at <paramref name="source"/> (64 or more) to bytes at
        /// <paramref name="destination"/>, up to the group with the first char that has one of the bits
        /// <paramref name="wide"/>: <see cref="NinoStrings.NotLatin1"/> or <see cref="NinoStrings.NotAscii"/>. Returns
        /// the chars narrowed, all of them before that char; <paramref name="n"/> when there is none.
        /// </summary>
        // The one narrowing of long text, for the default encoding and for UTF-8. One test a group, where CoreLib's
        // Ascii.FromUtf16 takes one for every vector it stores: 1,000 chars on an M4 in 62 cycles and 482 instructions
        // against 112 and 1,099.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int NarrowLong(ref ushort source, ref byte destination, nuint n, ushort wide)
        {
            // The exact ISA first, so that Tier 0 too discards the wide loop on other CPUs.
            if (Avx512BW.IsSupported && n >= 128 && Prefer512)
                return NarrowGroups<NarrowWidth512>(ref source, ref destination, n, wide);
            return Vector256.IsHardwareAccelerated
                ? NarrowGroups<NarrowWidth256>(ref source, ref destination, n, wide)
                : NarrowGroups<NarrowWidth128>(ref source, ref destination, n, wide);
        }

        /// <summary>As <see cref="NarrowLong"/>, for 17 to 63 chars, which it may write all: false when one has a bit of
        /// <paramref name="wide"/>.</summary>
        // Two halves that overlap, one test of both: the length decides one branch, not how often a loop turns. Above 32
        // chars by 32-byte vectors for a caller that writes nothing shorter (mayWiden, a constant): half the loads and
        // stores (a Uri 4.5 ns on an EPYC 9V74, 5.4 by 16-byte ones), but every return of the method then clears their
        // upper halves, which a write of a few chars pays for too.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool NarrowMedium(ref ushort source, ref byte destination, nuint n, ushort wide, bool mayWiden)
        {
            if (n > 32)
            {
                // Not returned as it is: the JIT turns only a constant into the caller's branch.
                if (mayWiden && Vector256.IsHardwareAccelerated)
                {
                    if (!NarrowWidth256.TryStore(ref source, ref destination, 0, n - 32, wide))
                        return false;
                }
                else if (!NarrowWidth128.TryStore(ref source, ref destination, 0, n - 32, wide, storesFirst: true))
                    return false;
                return true;
            }

            ref ushort end = ref Unsafe.Add(ref source, n);
            var a = Vector128.LoadUnsafe(ref source);
            var b = Vector128.LoadUnsafe(ref source, 8);
            var c = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref end, 16));
            var d = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref end, 8));
            PackNarrow16(a, b).StoreUnsafe(ref destination);
            PackNarrow16(c, d).StoreUnsafe(ref Unsafe.Subtract(ref Unsafe.Add(ref destination, n), 16));
            if (AnyWide(a | b | (c | d), wide))
                return false;
            return true;
        }

        // The first group where the text starts, the next ones from where their stores are aligned (the text follows a
        // header of 1, 3 or 5 bytes, and a store across two cache lines costs two), and the last one up to the end:
        // both overlap the group before them, so no shorter vectors are needed. The address only decides how far the
        // first two overlap: a move by the garbage collector costs the alignment, not a char.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe int NarrowGroups<TWidth>(ref ushort source, ref byte destination, nuint n, ushort wide)
            where TWidth : struct, INarrowWidth
        {
            nuint last = n - TWidth.Group;
            nuint step = TWidth.Group - ((nuint)Unsafe.AsPointer(ref destination) & (TWidth.Alignment - 1));
            for (nuint at = 0; at < last; at += step, step = TWidth.Group)
                if (!TWidth.TryStore(ref source, ref destination, at, at + TWidth.Group / 2, wide))
                    return (int)at;
            return TWidth.TryStore(ref source, ref destination, last, last + TWidth.Group / 2, wide)
                ? (int)n
                : (int)last;
        }

        internal interface INarrowWidth
        {
            /// <summary>The boundary the second group's stores start at: a store's width.</summary>
            static abstract nuint Alignment { get; }

            /// <summary>The chars one test covers.</summary>
            static abstract nuint Group { get; }

            /// <summary>Narrows the half of a group at <paramref name="first"/> and the one at
            /// <paramref name="second"/>, or writes nothing and returns false.</summary>
            static abstract bool TryStore(ref ushort source, ref byte destination, nuint first, nuint second,
                ushort wide);
        }

        internal readonly struct NarrowWidth128 : INarrowWidth
        {
            public static nuint Alignment => 16;
            public static nuint Group => 64;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool TryStore(ref ushort source, ref byte destination, nuint first, nuint second,
                ushort wide) => TryStore(ref source, ref destination, first, second, wide, storesFirst: false);

            /// <summary>With <paramref name="storesFirst"/> (a constant) the group is written whatever it holds, for a
            /// caller that calls another write where it returns false: tested first, the vectors are live over the
            /// branch to that call, and Arm64 saved eight of its registers for every text.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool TryStore(ref ushort source, ref byte destination, nuint first, nuint second, ushort wide,
                bool storesFirst)
            {
                ref ushort head = ref Unsafe.Add(ref source, first);
                ref ushort tail = ref Unsafe.Add(ref source, second);
                var a = Vector128.LoadUnsafe(ref head);
                var b = Vector128.LoadUnsafe(ref head, 8);
                var c = Vector128.LoadUnsafe(ref head, 16);
                var d = Vector128.LoadUnsafe(ref head, 24);
                var e = Vector128.LoadUnsafe(ref tail);
                var f = Vector128.LoadUnsafe(ref tail, 8);
                var g = Vector128.LoadUnsafe(ref tail, 16);
                var h = Vector128.LoadUnsafe(ref tail, 24);
                var all = (a | b) | (c | d) | ((e | f) | (g | h));
                if (!storesFirst && AnyWide(all, wide))
                    return false;
                PackNarrow16(a, b).StoreUnsafe(ref destination, first);
                PackNarrow16(c, d).StoreUnsafe(ref destination, first + 16);
                PackNarrow16(e, f).StoreUnsafe(ref destination, second);
                PackNarrow16(g, h).StoreUnsafe(ref destination, second + 16);
                if (storesFirst && AnyWide(all, wide))
                    return false;
                return true;
            }
        }

        internal readonly struct NarrowWidth256 : INarrowWidth
        {
            public static nuint Alignment => 32;
            public static nuint Group => 64;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool TryStore(ref ushort source, ref byte destination, nuint first, nuint second, ushort wide)
            {
                ref ushort head = ref Unsafe.Add(ref source, first);
                ref ushort tail = ref Unsafe.Add(ref source, second);
                var a = Vector256.LoadUnsafe(ref head);
                var b = Vector256.LoadUnsafe(ref head, 16);
                var c = Vector256.LoadUnsafe(ref tail);
                var d = Vector256.LoadUnsafe(ref tail, 16);
                if ((((a | b) | (c | d)) & Vector256.Create(wide)) != Vector256<ushort>.Zero)
                    return false;
                PackNarrow32(a, b).StoreUnsafe(ref destination, first);
                PackNarrow32(c, d).StoreUnsafe(ref destination, second);
                return true;
            }
        }

        internal readonly struct NarrowWidth512 : INarrowWidth
        {
            public static nuint Alignment => 64;
            public static nuint Group => 128;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool TryStore(ref ushort source, ref byte destination, nuint first, nuint second, ushort wide)
            {
                ref ushort head = ref Unsafe.Add(ref source, first);
                ref ushort tail = ref Unsafe.Add(ref source, second);
                var a = Vector512.LoadUnsafe(ref head);
                var b = Vector512.LoadUnsafe(ref head, 32);
                var c = Vector512.LoadUnsafe(ref tail);
                var d = Vector512.LoadUnsafe(ref tail, 32);
                if ((((a | b) | (c | d)) & Vector512.Create(wide)) != Vector512<ushort>.Zero)
                    return false;
                PackNarrow64(a, b).StoreUnsafe(ref destination, first);
                PackNarrow64(c, d).StoreUnsafe(ref destination, second);
                return true;
            }
        }

        // Two vectors of chars that all fit in a byte as one of bytes, in order. A saturating pack needs no mask first,
        // but packs each 128-bit lane on its own: the wider ones put the lanes in order after it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector128<byte> PackNarrow16(Vector128<ushort> a, Vector128<ushort> b)
        {
            if (Sse2.IsSupported)
                return Sse2.PackUnsignedSaturate(a.AsInt16(), b.AsInt16());
            return AdvSimd.Arm64.IsSupported
                ? AdvSimd.Arm64.UnzipEven(a.AsByte(), b.AsByte())
                : Vector128.Narrow(a, b);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> PackNarrow32(Vector256<ushort> a, Vector256<ushort> b) => Avx2.IsSupported
            ? Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a.AsInt16(), b.AsInt16()).AsInt64(), 0xD8).AsByte()
            : Vector256.Narrow(a, b);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<byte> PackNarrow64(Vector512<ushort> a, Vector512<ushort> b) => Avx512BW.IsSupported
            ? Avx512F.PermuteVar8x64(Avx512BW.PackUnsignedSaturate(a.AsInt16(), b.AsInt16()).AsUInt64(),
                Vector512.Create(0UL, 2, 4, 6, 1, 3, 5, 7)).AsByte()
            : Vector512.Narrow(a, b);

        /// <summary>Widens 8 to 15 chars, the first eight and the last eight: <see cref="WidenGroups"/> for them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Widen8To15(ref byte source, ref ushort destination, nuint n, bool ascii)
        {
            ref byte tail = ref Unsafe.Add(ref source, (nint)(n - 8));
            WidenEight(ref source).StoreUnsafe(ref destination);
            WidenEight(ref tail).StoreUnsafe(ref destination, n - 8);
            return !ascii ||
                   ((NinoUnsafe.Read<ulong>(ref source) | NinoUnsafe.Read<ulong>(ref tail)) & 0x8080_8080_8080_8080) == 0;
        }

        /// <summary>
        /// Widens the <paramref name="n"/> Latin-1 chars at <paramref name="source"/> (16 or more, 16-byte vectors
        /// accelerated) to UTF-16 at <paramref name="destination"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void WidenVector(ref byte source, ref ushort destination, nuint n) =>
            WidenText(ref source, ref destination, n, ascii: false);

        /// <summary>
        /// As <see cref="WidenVector"/>, inline; with <paramref name="ascii"/> (a constant) false, the chars then
        /// meaningless, where a byte is not ASCII (UTF-8 of a byte per char), found in the same pass.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool WidenText(ref byte source, ref ushort destination, nuint n, bool ascii)
        {
            // Test the exact ISA here so even Tier 0 can eliminate the wide dispatch on other CPUs.
            if (Avx512BW.IsSupported && n >= 128 && Prefer512)
                return WidenGroups<WidenWidth512, Vector512<byte>>(ref source, ref destination, n, ascii);
            return Vector256.IsHardwareAccelerated && n >= 32
                ? WidenGroups<WidenWidth256, Vector256<byte>>(ref source, ref destination, n, ascii)
                : WidenGroups<WidenWidth128, Vector128<byte>>(ref source, ref destination, n, ascii);
        }

        /// <summary>
        /// The first group, the others from where the stores are aligned, and the last one ending with the text. With
        /// <paramref name="ascii"/> (a constant) every byte read is or'ed into one vector, tested once behind the loop:
        /// any other byte makes the text invalid wherever it is, so nothing is gained by stopping at it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe bool WidenGroups<TWidth, TBytes>(ref byte source, ref ushort destination, nuint n,
            bool ascii)
            where TWidth : struct, IWidenWidth<TBytes>
            where TBytes : struct
        {
            TBytes seen = default;
            nuint last = n - TWidth.Group;
            if (last != 0)
            {
                seen = TWidth.Store(ref source, ref destination, 0, seen, ascii);
                nuint at = n < TWidth.MinAligned
                    ? TWidth.Group
                    : (TWidth.Alignment - ((nuint)Unsafe.AsPointer(ref destination) & (TWidth.Alignment - 1))) / sizeof(char);
                for (; at < last; at += TWidth.Group)
                    seen = TWidth.Store(ref source, ref destination, at, seen, ascii);
            }

            seen = TWidth.Store(ref source, ref destination, last, seen, ascii);
            return !ascii || TWidth.IsAscii(seen);
        }

        internal interface IWidenWidth<TBytes> where TBytes : struct
        {
            /// <summary>The chars of a group.</summary>
            static abstract nuint Group { get; }

            /// <summary>The boundary the second group's stores start at, for text of <see cref="MinAligned"/> chars.</summary>
            static abstract nuint Alignment { get; }

            static abstract nuint MinAligned { get; }

            /// <summary>Widens the group at <paramref name="offset"/>; with <paramref name="ascii"/> returns its bytes
            /// or'ed to <paramref name="seen"/>.</summary>
            static abstract TBytes Store(ref byte source, ref ushort destination, nuint offset, TBytes seen, bool ascii);

            static abstract bool IsAscii(TBytes seen);
        }

        internal readonly struct WidenWidth128 : IWidenWidth<Vector128<byte>>
        {
            public static nuint Group => 16;
            public static nuint Alignment => 32;
            public static nuint MinAligned => 512;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector128<byte> Store(ref byte source, ref ushort destination, nuint offset,
                Vector128<byte> seen, bool ascii)
            {
                var bytes = Vector128.LoadUnsafe(ref source, offset);
                ref ushort at = ref Unsafe.Add(ref destination, offset);
                Vector128.WidenLower(bytes).StoreUnsafe(ref at);
                Vector128.WidenUpper(bytes).StoreUnsafe(ref at, 8);
                return ascii ? seen | bytes : seen;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool IsAscii(Vector128<byte> seen) => (seen & Vector128.Create((byte)0x80)) == Vector128<byte>.Zero;
        }

        internal readonly struct WidenWidth256 : IWidenWidth<Vector256<byte>>
        {
            public static nuint Group => 32;
            public static nuint Alignment => 32;
            public static nuint MinAligned => 0;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector256<byte> Store(ref byte source, ref ushort destination, nuint offset,
                Vector256<byte> seen, bool ascii)
            {
                LoadWiden16To256(ref source, offset).StoreUnsafe(ref destination, offset);
                LoadWiden16To256(ref source, offset + 16).StoreUnsafe(ref destination, offset + 16);
                return ascii ? seen | Vector256.LoadUnsafe(ref source, offset) : seen;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool IsAscii(Vector256<byte> seen) => (seen & Vector256.Create((byte)0x80)) == Vector256<byte>.Zero;
        }

        internal readonly struct WidenWidth512 : IWidenWidth<Vector512<byte>>
        {
            public static nuint Group => 64;
            public static nuint Alignment => 64;
            public static nuint MinAligned => 0;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector512<byte> Store(ref byte source, ref ushort destination, nuint offset,
                Vector512<byte> seen, bool ascii)
            {
                LoadWiden32To512(ref source, offset).StoreUnsafe(ref destination, offset);
                LoadWiden32To512(ref source, offset + 32).StoreUnsafe(ref destination, offset + 32);
                return ascii ? seen | Vector512.LoadUnsafe(ref source, offset) : seen;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool IsAscii(Vector512<byte> seen) => (seen & Vector512.Create((byte)0x80)) == Vector512<byte>.Zero;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<ushort> LoadWiden16To256(ref byte source, nuint offset)
        {
            var bytes = Vector128.LoadUnsafe(ref source, offset);
            return Avx2.IsSupported
                ? Avx2.ConvertToVector256Int16(bytes).AsUInt16()
                : Vector256.WidenLower(bytes.ToVector256Unsafe()); // Only the initialized lower half is read.
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<ushort> LoadWiden32To512(ref byte source, nuint offset)
        {
            var bytes = Vector256.LoadUnsafe(ref source, offset);
            return Avx512BW.IsSupported
                ? Avx512BW.ConvertToVector512UInt16(bytes)
                : Vector512.WidenLower(bytes.ToVector512Unsafe()); // Only the initialized lower half is read.
        }

        /// <summary>Compares Latin-1 text with a long header, whose length is at least 64.</summary>
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        internal static bool SameLongLatin1(ref byte source, string value)
        {
            // Compare the tail first: a same-length edit at the end need not scan the whole prefix.
            nuint n = (uint)value.Length;
            ref ushort chars = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value.AsSpan()));
            if (Prefer512)
                return SameLatin1Blocks<CompareLatin1_512>(ref source, ref chars, n);
            if (Vector256.IsHardwareAccelerated)
                return SameLatin1Blocks<CompareLatin1_256>(ref source, ref chars, n);
            if (HasArm64)
                return SameLatin1Arm64(ref source, ref chars, n);
            if (Vector128.IsHardwareAccelerated)
                return SameLatin1Blocks<CompareLatin1_128>(ref source, ref chars, n);
            return NinoStrings.SameBytes(ref source, value, 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SameLatin1Arm64(ref byte source, ref ushort chars, nuint count)
        {
            nuint last = count - 16;
            if (!CompareLatin1_128.Same(ref source, ref chars, last))
                return false;

            nuint i = 0;
            if (count >= 128)
            {
                // Check two widened blocks with one horizontal reduction.
                nuint pairedEnd = last - 16;
                for (; i < pairedEnd; i += 32)
                {
                    var first = CompareLatin1_128.Difference(ref source, ref chars, i);
                    var second = CompareLatin1_128.Difference(ref source, ref chars, i + 16);
                    if ((first | second) != Vector128<ushort>.Zero)
                        return false;
                }
            }

            for (; i < last; i += 16)
            {
                if (!CompareLatin1_128.Same(ref source, ref chars, i))
                    return false;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool SameLatin1Blocks<TCompare>(ref byte source, ref ushort chars, nuint count)
            where TCompare : struct, ICompareLatin1
        {
            nuint width = TCompare.Width;
            nuint last = count - width;
            if (!TCompare.Same(ref source, ref chars, last))
                return false;
            for (nuint i = 0; i < last; i += width)
            {
                if (!TCompare.Same(ref source, ref chars, i))
                    return false;
            }

            return true;
        }

        internal interface ICompareLatin1
        {
            static abstract nuint Width { get; }
            static abstract bool Same(ref byte source, ref ushort chars, nuint offset);
        }

        internal readonly struct CompareShortLatin1_256 : ICompareLatin1
        {
            public static nuint Width => 16;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Same(ref byte source, ref ushort chars, nuint offset) =>
                LoadWiden16To256(ref source, offset) == Vector256.LoadUnsafe(ref chars, offset);
        }

        internal readonly struct CompareShortLatin1_512 : ICompareLatin1
        {
            public static nuint Width => 32;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Same(ref byte source, ref ushort chars, nuint offset) =>
                LoadWiden32To512(ref source, offset) == Vector512.LoadUnsafe(ref chars, offset);
        }

        private readonly struct CompareLatin1_128 : ICompareLatin1
        {
            public static nuint Width => 16;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Same(ref byte source, ref ushort chars, nuint offset) =>
                Difference(ref source, ref chars, offset) == Vector128<ushort>.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Vector128<ushort> Difference(ref byte source, ref ushort chars, nuint offset)
            {
                var (lower, upper) = Vector128.Widen(Vector128.LoadUnsafe(ref source, offset));
                var first = lower ^ Vector128.LoadUnsafe(ref chars, offset);
                var second = upper ^ Vector128.LoadUnsafe(ref chars, offset + 8);
                return first | second;
            }
        }

        private readonly struct CompareLatin1_256 : ICompareLatin1
        {
            public static nuint Width => 32;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Same(ref byte source, ref ushort chars, nuint offset)
            {
                var first = LoadWiden16To256(ref source, offset) ^ Vector256.LoadUnsafe(ref chars, offset);
                var second = LoadWiden16To256(ref source, offset + 16) ^ Vector256.LoadUnsafe(ref chars, offset + 16);
                return (first | second) == Vector256<ushort>.Zero;
            }
        }

        internal readonly struct CompareLatin1_512 : ICompareLatin1
        {
            public static nuint Width => 64;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Same(ref byte source, ref ushort chars, nuint offset)
            {
                var first = LoadWiden32To512(ref source, offset) ^ Vector512.LoadUnsafe(ref chars, offset);
                var second = LoadWiden32To512(ref source, offset + 32) ^ Vector512.LoadUnsafe(ref chars, offset + 32);
                return (first | second) == Vector512<ushort>.Zero;
            }
        }
    }
}
#endif
