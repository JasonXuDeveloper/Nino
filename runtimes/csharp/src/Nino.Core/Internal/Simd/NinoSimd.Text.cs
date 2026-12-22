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
        internal static bool HasThreeByteUtf8
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Ssse3.IsSupported || AdvSimd.Arm64.IsSupported;
        }

        // The writer reserves three bytes per code unit before calling this. Mixed-group stores stay within
        // that reservation, even when a group emits fewer bytes than its store width.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int EncodeUtf8(ref char source, int length, ref byte destination)
        {
            ref ushort units = ref Unsafe.As<char, ushort>(ref source);
            int written = 0;
            int consumed = 0;
            if (length >= 32 && IsUtf8Triple(units))
            {
                if (AdvSimd.Arm64.IsSupported)
                    consumed = EncodeUtf8TriplesArm64(ref units, length, ref destination);
                else if (Avx512Vbmi.IsSupported)
                    consumed = EncodeUtf8TriplesVbmi(ref units, length, ref destination);
                else if (Avx2.IsSupported)
                    consumed = EncodeUtf8TriplesAvx2(ref units, length, ref destination);
                written = consumed * 3;
            }

            while (consumed <= length - 8)
            {
                ref ushort src = ref Unsafe.Add(ref units, consumed);
                ref byte dst = ref Unsafe.Add(ref destination, written);
                var chars = Vector128.LoadUnsafe(ref src);
                var ascii = Vector128.LessThan(chars, Vector128.Create((ushort)0x80));
                if (ascii == Vector128.Create(ushort.MaxValue))
                {
                    Vector128.Narrow(chars, Vector128<ushort>.Zero).GetLower().StoreUnsafe(ref dst);
                    consumed += 8;
                    written += 8;
                    continue;
                }

                var shortForm = Vector128.LessThan(chars, Vector128.Create((ushort)0x800));
                var next = Utf8Continuation(chars);
                if (shortForm == Vector128.Create(ushort.MaxValue))
                {
                    var pairs = (chars >> 6) | Vector128.Create((ushort)0xC0) | (next << 8);
                    var bytes = Vector128.ConditionalSelect(ascii, chars, pairs).AsByte();
                    var shape = Utf8PairShapes.ByWidths[ascii.ExtractMostSignificantBits()];
                    ShuffleUtf8(bytes, shape.Shuffle).StoreUnsafe(ref dst);
                    consumed += 8;
                    written += shape.Length;
                    continue;
                }

                if (HasUtf8Surrogate(chars))
                {
                    written += EncodeUtf8Scalar(ref units, ref consumed, consumed + 8, length, ref dst);
                    continue;
                }

                var firstTwo = Utf8FirstTwo(chars);
                if (shortForm == Vector128<ushort>.Zero)
                {
                    StoreUtf8Triples(ref dst, firstTwo, next);
                    written += 24;
                }
                else
                {
                    var pairs = (chars >> 6) | Vector128.Create((ushort)0xC0) | (next << 8);
                    firstTwo = Vector128.ConditionalSelect(shortForm, pairs, firstTwo);
                    firstTwo = Vector128.ConditionalSelect(ascii, chars, firstTwo);
                    uint shape = (ascii.AsByte().ExtractMostSignificantBits() & 0x5555) |
                                 (shortForm.AsByte().ExtractMostSignificantBits() & 0xAAAA);
                    var low = Utf8EncodeShapes.ByWidths[(byte)shape];
                    var high = Utf8EncodeShapes.ByWidths[shape >> 8];

                    // Eight source units give at least 24 reserved bytes here. Eight bytes per
                    // half plus the possible 4-byte extension stay within that space.
                    StoreUtf8Group(ref dst, ShuffleUtf8(ZipUtf8Low(firstTwo, next), low.Shuffle), low.Length);
                    StoreUtf8Group(ref Unsafe.Add(ref dst, low.Length),
                        ShuffleUtf8(ZipUtf8High(firstTwo, next), high.Shuffle), high.Length);
                    written += low.Length + high.Length;
                }

                consumed += 8;
            }

            if (consumed != length)
                written += EncodeUtf8Scalar(ref units, ref consumed, length, length,
                    ref Unsafe.Add(ref destination, written));
            return written;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool StartsWithUtf16Ascii(ref char source)
        {
            var first = Vector128.LoadUnsafe(ref Unsafe.As<char, ushort>(ref source));
            return (first & Vector128.Create((ushort)0xFF80)) == Vector128<ushort>.Zero;
        }

        // Stop at the requested boundary unless a valid surrogate pair straddles it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int EncodeUtf8Scalar(ref ushort source, ref int position, int end, int length,
            ref byte destination)
        {
            int at = position;
            int written = 0;
            for (; at < end; at++)
            {
                uint c = Unsafe.Add(ref source, at);
                ref byte dst = ref Unsafe.Add(ref destination, written);
                if (c < 0x80)
                {
                    dst = (byte)c;
                    written++;
                    continue;
                }
                if (c < 0x800)
                {
                    Unsafe.WriteUnaligned(ref dst, (ushort)((c >> 6) | ((c & 0x3F) << 8) | 0x80C0));
                    written += 2;
                    continue;
                }
                if (c - 0xD800 <= 0x7FF)
                {
                    if (c <= 0xDBFF && at + 1 < length)
                    {
                        uint low = (uint)Unsafe.Add(ref source, at + 1) - 0xDC00;
                        if (low <= 0x3FF)
                        {
                            c = ((c - 0xD800) << 10) + low + 0x10000;
                            Unsafe.WriteUnaligned(ref dst, (c >> 18) | ((c & 0x3F000) >> 4) |
                                ((c & 0xFC0) << 10) | ((c & 0x3F) << 24) | 0x808080F0u);
                            at++;
                            written += 4;
                            continue;
                        }
                    }
                    c = 0xFFFD;
                }

                Unsafe.WriteUnaligned(ref dst, (ushort)((c >> 12) | ((c & 0xFC0) << 2) | 0x80E0));
                Unsafe.Add(ref dst, 2) = (byte)((c & 0x3F) | 0x80);
                written += 3;
            }

            position = at;
            return written;
        }

        private static class Utf8PairShapes
        {
            internal static readonly (Vector128<byte> Shuffle, int Length)[] ByWidths = Build();

            private static (Vector128<byte>, int)[] Build()
            {
                var table = new (Vector128<byte>, int)[256];
                for (int shape = 0; shape < table.Length; shape++)
                {
                    var shuffle = Vector128.Create((byte)128);
                    int count = 0;
                    for (int lane = 0; lane < 8; lane++)
                    {
                        shuffle = shuffle.WithElement(count++, (byte)(lane * 2));
                        if ((shape & (1 << lane)) == 0)
                            shuffle = shuffle.WithElement(count++, (byte)(lane * 2 + 1));
                    }
                    table[shape] = (shuffle, count);
                }
                return table;
            }
        }

        private static class Utf8EncodeShapes
        {
            internal static readonly (Vector128<byte> Shuffle, int Length)[] ByWidths = Build();

            private static (Vector128<byte>, int)[] Build()
            {
                var table = new (Vector128<byte>, int)[256];
                for (int shape = 0; shape < table.Length; shape++)
                {
                    var shuffle = Vector128.Create((byte)128);
                    int count = 0;
                    for (int lane = 0; lane < 4; lane++)
                    {
                        int kind = (shape >> (lane * 2)) & 3;
                        int width = kind == 3 ? 1 : kind == 2 ? 2 : 3;
                        for (int b = 0; b < width; b++)
                            shuffle = shuffle.WithElement(count++, (byte)(lane * 4 + b));
                    }
                    table[shape] = (shuffle, count);
                }
                return table;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsUtf8Triple(ushort c) => c >= 0x800 && (c & 0xF800) != 0xD800;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasUtf8Surrogate(Vector128<ushort> chars) =>
            Utf8SurrogateMask(chars) != Vector128<ushort>.Zero;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> Utf8SurrogateMask(Vector128<ushort> chars) =>
            Vector128.Equals(chars & Vector128.Create((ushort)0xF800), Vector128.Create((ushort)0xD800));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> Utf8FirstTwo(Vector128<ushort> chars) =>
            (chars >> 12) | ((chars << 2) & Vector128.Create((ushort)0x3F00)) | Vector128.Create((ushort)0x80E0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> Utf8Continuation(Vector128<ushort> chars) =>
            (chars & Vector128.Create((ushort)0x3F)) | Vector128.Create((ushort)0x80);

        private static Vector128<byte> PackUtf8Triples => Vector128.Create(
            (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 128, 128, 128, 128);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> ShuffleUtf8(Vector128<byte> value, Vector128<byte> indices) =>
            Ssse3.IsSupported ? Ssse3.Shuffle(value, indices) : AdvSimd.Arm64.VectorTableLookup(value, indices);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> ZipUtf8Low(Vector128<ushort> a, Vector128<ushort> b) =>
            (Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.ZipLow(a, b)).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> ZipUtf8High(Vector128<ushort> a, Vector128<ushort> b) =>
            (Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.ZipHigh(a, b)).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreUtf8Group(ref byte destination, Vector128<byte> group, int size)
        {
            group.GetLower().StoreUnsafe(ref destination);
            if (size > 8)
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 8), group.AsUInt32().GetElement(2));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreUtf8Triples(ref byte destination, Vector128<ushort> firstTwo, Vector128<ushort> last)
        {
            ShuffleUtf8(ZipUtf8Low(firstTwo, last), PackUtf8Triples).StoreUnsafe(ref destination);
            StoreUtf8Group(ref Unsafe.Add(ref destination, 12),
                ShuffleUtf8(ZipUtf8High(firstTwo, last), PackUtf8Triples), 12);
        }

        private interface IUtf8TripleEncoder
        {
            static abstract int Width { get; }
            static abstract bool Store(ref ushort source, ref byte destination);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int EncodeUtf8TripleGroups<TEncoder>(ref ushort source, int length, ref byte destination)
            where TEncoder : struct, IUtf8TripleEncoder
        {
            int at = 0;
            for (; at <= length - TEncoder.Width; at += TEncoder.Width)
            {
                if (!TEncoder.Store(ref source, ref destination))
                    break;
                source = ref Unsafe.Add(ref source, TEncoder.Width);
                destination = ref Unsafe.Add(ref destination, TEncoder.Width * 3);
            }
            return at;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe int EncodeUtf8TriplesArm64(ref ushort source, int length, ref byte destination)
        {
#if NET10_0_OR_GREATER
            // StoreVectorAndZip takes a pointer. Pin the destination for the whole traversal.
            fixed (byte* output = &destination)
                return EncodeUtf8TripleGroups<Utf8TripleEncoder128>(ref source, length, ref *output);
#else
            return 0;
#endif
        }

#if NET10_0_OR_GREATER
        private readonly struct Utf8TripleEncoder128 : IUtf8TripleEncoder
        {
            public static int Width => 16;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static unsafe bool Store(ref ushort source, ref byte destination)
            {
                var continuation = Vector128.Create((byte)0x80);
                var payload = Vector128.Create((byte)0x3F);
                var leadBits = Vector128.Create((byte)0xE0);
                var a = Vector128.LoadUnsafe(ref source);
                var b = Vector128.LoadUnsafe(ref source, 8);
                if ((Vector128.LessThan(Vector128.Min(a, b), Vector128.Create((ushort)0x800)) |
                     Utf8SurrogateMask(a) | Utf8SurrogateMask(b)) != Vector128<ushort>.Zero)
                    return false;

                var lead = Vector128.Narrow(a >> 12, b >> 12) | leadBits;
                var mid = AdvSimd.ShiftRightLogicalNarrowingUpper(
                    AdvSimd.ShiftRightLogicalNarrowingLower(a, 6), b, 6);
                var last = Vector128.Narrow(a, b);
                mid = AdvSimd.BitwiseSelect(payload, mid, continuation);
                last = AdvSimd.BitwiseSelect(payload, last, continuation);
                AdvSimd.Arm64.StoreVectorAndZip((byte*)Unsafe.AsPointer(ref destination), (lead, mid, last));
                return true;
            }
        }
#endif

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int EncodeUtf8TriplesAvx2(ref ushort source, int length, ref byte destination) =>
            EncodeUtf8TripleGroups<Utf8TripleEncoder256>(ref source, length, ref destination);

        private readonly struct Utf8TripleEncoder256 : IUtf8TripleEncoder
        {
            public static int Width => 16;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Store(ref ushort source, ref byte destination)
            {
                var chars = Vector256.LoadUnsafe(ref source);
                var invalid = Vector256.LessThan(chars, Vector256.Create((ushort)0x800)) |
                              Vector256.Equals(chars & Vector256.Create((ushort)0xF800), Vector256.Create((ushort)0xD800));
                if (invalid != Vector256<ushort>.Zero)
                    return false;

                var first = (chars >> 12) | ((chars << 2) & Vector256.Create((ushort)0x3F00)) |
                            Vector256.Create((ushort)0x80E0);
                var last = (chars & Vector256.Create((ushort)0x3F)) | Vector256.Create((ushort)0x80);
                var shuffle = Vector256.Create(PackUtf8Triples, PackUtf8Triples);
                var even = Avx2.Shuffle(Avx2.UnpackLow(first, last).AsByte(), shuffle);
                var odd = Avx2.Shuffle(Avx2.UnpackHigh(first, last).AsByte(), shuffle);
                even.GetLower().StoreUnsafe(ref destination);
                odd.GetLower().StoreUnsafe(ref destination, 12);
                even.GetUpper().StoreUnsafe(ref destination, 24);
                StoreUtf8Group(ref Unsafe.Add(ref destination, 36), odd.GetUpper(), 12);
                return true;
            }
        }

        private static class Utf8EncodeVbmi
        {
            internal static readonly Vector512<byte> First = Indices(0);
            internal static readonly Vector512<byte> Last = Indices(64);

            private static Vector512<byte> Indices(int start)
            {
                Span<byte> bytes = stackalloc byte[64];
                for (int i = 0; i < bytes.Length; i++)
                {
                    int pos = (start + i) % 96;
                    int lane = pos / 3;
                    int part = pos % 3;
                    bytes[i] = (byte)(2 * lane + (part == 2 ? 64 : part));
                }
                return Vector512.Create(bytes);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int EncodeUtf8TriplesVbmi(ref ushort source, int length, ref byte destination) =>
            EncodeUtf8TripleGroups<Utf8TripleEncoder512>(ref source, length, ref destination);

        private readonly struct Utf8TripleEncoder512 : IUtf8TripleEncoder
        {
            public static int Width => 32;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Store(ref ushort source, ref byte destination)
            {
                var chars = Vector512.LoadUnsafe(ref source);
                var invalid = Vector512.LessThan(chars, Vector512.Create((ushort)0x800)) |
                              Vector512.Equals(chars & Vector512.Create((ushort)0xF800), Vector512.Create((ushort)0xD800));
                if (invalid != Vector512<ushort>.Zero)
                    return false;

                var first = ((chars >> 12) | ((chars << 2) & Vector512.Create((ushort)0x3F00)) |
                             Vector512.Create((ushort)0x80E0)).AsByte();
                var last = ((chars & Vector512.Create((ushort)0x3F)) | Vector512.Create((ushort)0x80)).AsByte();
                Avx512Vbmi.PermuteVar64x8x2(first, Utf8EncodeVbmi.First, last).StoreUnsafe(ref destination);
                Avx512Vbmi.PermuteVar64x8x2(first, Utf8EncodeVbmi.Last, last).GetLower().StoreUnsafe(ref destination, 64);
                return true;
            }
        }

        // The lookup has a setup and classification cost. Start the mixed kernel on a substantial run
        // of two-byte scalars, where it can validate and widen full vectors before the first lookup.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool StartsWithUtf8Pairs(ref byte source)
        {
            var mask = Vector128.Create((ushort)0xC0E0);
            var pairs = Vector128.Create((ushort)0x80C0);
            return (Vector128.LoadUnsafe(ref source).AsUInt16() & mask) == pairs &&
                   (Vector128.LoadUnsafe(ref source, 16).AsUInt16() & mask) == pairs;
        }

        // Four BMP scalars occupy at most twelve bytes. Include the byte after the fourth scalar in
        // the continuation mask so a four-byte sequence is never mistaken for a three-byte sequence.
        private static class Utf8Shapes
        {
            internal static readonly byte[] ByContinuations = new byte[1 << 12];
            internal static readonly (Vector128<byte> Shuffle, Vector128<uint> Min, Vector128<uint> Max, int Size)[]
                ByIndex = new (Vector128<byte>, Vector128<uint>, Vector128<uint>, int)[81];

            static Utf8Shapes()
            {
                for (int mask = 0; mask < ByContinuations.Length; mask++)
                {
                    int shape = 0;
                    int remaining = mask;
                    for (int lane = 0; lane < 4; lane++)
                    {
                        int width = System.Numerics.BitOperations.TrailingZeroCount((uint)~remaining) + 1;
                        if (width > 3)
                        {
                            shape = -1;
                            break;
                        }

                        shape = shape * 3 + width - 1;
                        remaining >>= width;
                    }

                    ByContinuations[mask] = (byte)(shape + 1);
                }

                for (int shape = 0; shape < ByIndex.Length; shape++)
                {
                    var shuffle = Vector128.Create((byte)128);
                    var min = Vector128<uint>.Zero;
                    var max = Vector128<uint>.Zero;
                    int size = 0;
                    int divisor = 27;
                    for (int lane = 0; lane < 4; lane++, divisor /= 3)
                    {
                        int width = shape / divisor % 3 + 1;
                        for (int b = 0; b < width; b++)
                            shuffle = shuffle.WithElement(4 * lane + b, (byte)(size + width - 1 - b));
                        min = min.WithElement(lane, width == 1 ? 0u : width == 2 ? 0xC280u : 0xE0A080u);
                        max = max.WithElement(lane, width == 1 ? 0x7Fu : width == 2 ? 0xDFBFu : 0xEFBFBFu);
                        size += width;
                    }

                    ByIndex[shape] = (shuffle, min, max, size);
                }
            }
        }

        // Transcode a checked window into a private string. Only complete four-unit groups are stored.
        // A supplementary scalar is handled individually, after which the vector loop can resume.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryDecodeMixedUtf8(ref byte source, int size, ref char destination, int length)
        {
            int read = 0;
            int written = 0;
            bool usedLookup = false;
            ref ushort units = ref Unsafe.As<char, ushort>(ref destination);
            while (size - read >= 16 && length - written >= 4)
            {
                if (Avx2.IsSupported && size - read >= 32 && length - written >= 16)
                {
                    var pairs = Vector256.LoadUnsafe(ref source, (uint)read).AsUInt16();
                    if ((pairs & Vector256.Create((ushort)0xC0E0)) == Vector256.Create((ushort)0x80C0) &&
                        !Vector256.EqualsAny(pairs & Vector256.Create((ushort)0xFE), Vector256.Create((ushort)0xC0)))
                    {
                        (((pairs & Vector256.Create((ushort)31)) << 6) |
                         ((pairs >> 8) & Vector256.Create((ushort)63))).StoreUnsafe(ref units, (uint)written);
                        read += 32;
                        written += 16;
                        usedLookup = false;
                        continue;
                    }
                }

                var bytes = Vector128.LoadUnsafe(ref source, (uint)read);
                var pair = bytes.AsUInt16();
                if (length - written >= 8 &&
                    (pair & Vector128.Create((ushort)0xC0E0)) == Vector128.Create((ushort)0x80C0) &&
                    !Vector128.EqualsAny(pair & Vector128.Create((ushort)0xFE), Vector128.Create((ushort)0xC0)))
                {
                    (((pair & Vector128.Create((ushort)31)) << 6) |
                     ((pair >> 8) & Vector128.Create((ushort)63))).StoreUnsafe(ref units, (uint)written);
                    read += 16;
                    written += 8;
                    usedLookup = false;
                    continue;
                }

                var highBits = bytes.ExtractMostSignificantBits();
                if (highBits == 0 && length - written >= 16)
                {
                    Vector128.WidenLower(bytes).StoreUnsafe(ref units, (uint)written);
                    Vector128.WidenUpper(bytes).StoreUnsafe(ref units, (uint)(written + 8));
                    read += 16;
                    written += 16;
                    usedLookup = false;
                    continue;
                }

                // Irregular runs are faster in the runtime transcoder. Try one mixed group to bridge
                // neighboring uniform blocks before handing a longer irregular run back to it.
                if (usedLookup)
                    break;
                usedLookup = true;

                // The high bit of each byte survives only for 10xxxxxx. Shift in ushort lanes since
                // cross-byte bits cannot reach the high bit being extracted.
                var continuation = bytes & ~(bytes.AsUInt16() << 1).AsByte();
                uint mask = (continuation.ExtractMostSignificantBits() >> 1) & 0xFFF;
                int index = Utf8Shapes.ByContinuations[mask] - 1;
                if (index < 0)
                {
                    var status = System.Text.Rune.DecodeFromUtf8(
                        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref source, read), 4),
                        out var rune, out int consumed);
                    if (status != System.Buffers.OperationStatus.Done)
                        return false;

                    read += consumed;
                    written += rune.EncodeToUtf16(
                        MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, written), 2));
                    continue;
                }

                ref readonly var shape = ref Utf8Shapes.ByIndex[index];
                var packed = (Ssse3.IsSupported
                    ? Ssse3.Shuffle(bytes, shape.Shuffle)
                    : AdvSimd.Arm64.VectorTableLookup(bytes, shape.Shuffle)).AsUInt32();
                // The mask already proves continuation prefixes. The packed ranges validate the lead
                // class and shortest form, with a separate range check for UTF-16 surrogates.
                var decoded = ((packed & Vector128.Create(0x000F0000u)) >> 4) |
                              ((packed & Vector128.Create(0x00003F00u)) >> 2) |
                              (packed & Vector128.Create(0x7Fu));
                var invalid = Vector128.LessThan(packed, shape.Min) |
                              Vector128.GreaterThan(packed, shape.Max) |
                              Vector128.Equals(decoded & Vector128.Create(0xF800u), Vector128.Create(0xD800u));
                if (invalid != Vector128<uint>.Zero)
                    return false;

                Vector128.Narrow(decoded, Vector128<uint>.Zero).GetLower().StoreUnsafe(ref units, (uint)written);
                read += shape.Size;
                written += 4;
            }

            var tailStatus = System.Text.Unicode.Utf8.ToUtf16(
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref source, read), size - read),
                MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, written), length - written),
                out _, out int tail, replaceInvalidSequences: false);
            return tailStatus == System.Buffers.OperationStatus.Done && tail == length - written;
        }

        /// <summary>Decodes a checked window of exactly three bytes per UTF-16 unit. False leaves a private result.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryDecodeThreeByteUtf8(ref byte source, ref ushort destination, int length)
        {
            if (Avx2.IsSupported)
                return DecodeUtf8TriplesAvx2(ref source, ref destination, length);
            if (Ssse3.IsSupported)
                return DecodeUtf8TriplesSsse3(ref source, ref destination, length);
            return AdvSimd.Arm64.IsSupported
                ? DecodeUtf8TriplesArm64(ref source, ref destination, length)
                : DecodeUtf8TriplesTail(ref source, ref destination, 0, length);
        }

        // Each little-endian uint holds a triple in reverse byte order, with the lead byte at bit 16.
        private static Vector128<byte> Utf8Triples012 => Vector128.Create(
            (byte)2, 1, 0, 128, 5, 4, 3, 128, 8, 7, 6, 128, 11, 10, 9, 128);

        private interface IUtf8TripleDecoder<TInvalid> where TInvalid : struct
        {
            static abstract int Width { get; }
            static abstract int Required { get; }
            void Decode(ref byte source, ref ushort destination, int at, ref TInvalid invalid);
            static abstract bool IsValid(TInvalid invalid);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool DecodeUtf8TripleGroups<TDecoder, TInvalid>(
            ref byte source, ref ushort destination, int length, TDecoder decoder = default)
            where TDecoder : struct, IUtf8TripleDecoder<TInvalid>
            where TInvalid : struct
        {
            TInvalid invalid = default;
            int at = 0;
            for (; at <= length - TDecoder.Required; at += TDecoder.Width)
                decoder.Decode(ref source, ref destination, at, ref invalid);

            return TDecoder.IsValid(invalid) &&
                   (at == length || DecodeUtf8TriplesTail(ref source, ref destination, at, length));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool DecodeUtf8TriplesAvx2(ref byte source, ref ushort destination, int length) =>
            DecodeUtf8TripleGroups<Utf8Triples256, Vector256<uint>>(ref source, ref destination, length);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool DecodeUtf8TriplesSsse3(ref byte source, ref ushort destination, int length) =>
            DecodeUtf8TripleGroups<Utf8TriplesSsse3, Vector128<uint>>(ref source, ref destination, length);

        private readonly struct Utf8Triples256 : IUtf8TripleDecoder<Vector256<uint>>
        {
            public static int Width => 8;
            public static int Required => Width;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool IsValid(Vector256<uint> invalid) => invalid == Vector256<uint>.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Decode(ref byte source, ref ushort destination, int at, ref Vector256<uint> invalid)
            {
                // Two overlapping windows cover 24 bytes. The high lane's first triple starts at index four.
                var shuffle = Vector256.Create(Utf8Triples012, Vector128.Create(
                    (byte)6, 5, 4, 128, 9, 8, 7, 128, 12, 11, 10, 128, 15, 14, 13, 128));
                nuint offset = (uint)(at * 3);
                var lanes = Vector256.Create(Vector128.LoadUnsafe(ref source, offset),
                    Vector128.LoadUnsafe(ref source, offset + 8));
                var bytes = Avx2.Shuffle(lanes, shuffle).AsUInt32();
                var units = ((bytes & Vector256.Create(0x000F0000u)) >> 4) |
                            ((bytes & Vector256.Create(0x00003F00u)) >> 2) |
                            (bytes & Vector256.Create(0x3Fu));
                invalid |= ((bytes & Vector256.Create(0x00F0C0C0u)) ^ Vector256.Create(0x00E08080u)) |
                           Vector256.LessThan(units.AsInt32(), Vector256.Create(0x800)).AsUInt32() |
                           Vector256.Equals(units & Vector256.Create(0xF800u), Vector256.Create(0xD800u));
                Vector128.Narrow(units.GetLower(), units.GetUpper()).StoreUnsafe(ref destination, (uint)at);
            }
        }

        private readonly struct Utf8TriplesSsse3 : IUtf8TripleDecoder<Vector128<uint>>
        {
            public static int Width => 4;
            // Six triples make the sixteen-byte load safe.
            public static int Required => 6;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool IsValid(Vector128<uint> invalid) => invalid == Vector128<uint>.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Decode(ref byte source, ref ushort destination, int at, ref Vector128<uint> invalid)
            {
                var bytes = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (uint)(at * 3)), Utf8Triples012).AsUInt32();
                var units = ((bytes & Vector128.Create(0x000F0000u)) >> 4) |
                            ((bytes & Vector128.Create(0x00003F00u)) >> 2) |
                            (bytes & Vector128.Create(0x3Fu));
                invalid |= ((bytes & Vector128.Create(0x00F0C0C0u)) ^ Vector128.Create(0x00E08080u)) |
                           Vector128.LessThan(units.AsInt32(), Vector128.Create(0x800)).AsUInt32() |
                           Vector128.Equals(units & Vector128.Create(0xF800u), Vector128.Create(0xD800u));
                Vector128.Narrow(units, Vector128<uint>.Zero).GetLower().StoreUnsafe(ref destination, (uint)at);
            }
        }

#if NET10_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe bool DecodeUtf8TriplesArm64(ref byte source, ref ushort destination, int length)
        {
            // Load3xVector128AndUnzip takes a pointer. Pin once for the entire traversal.
            fixed (byte* bytes = &source)
                return DecodeUtf8TripleGroups<Utf8TriplesArm64, Vector128<byte>>(
                    ref *bytes, ref destination, length, new Utf8TriplesArm64(
                        bytes, Vector128.Create((byte)0xA0), Vector128.Create((byte)0x80), Vector128.Create((byte)0xC0),
                        Vector128.Create((byte)0xF0), Vector128.Create((byte)0xE0), Vector128.Create((byte)0xED)));
        }

        private readonly unsafe struct Utf8TriplesArm64 : IUtf8TripleDecoder<Vector128<byte>>
        {
            private readonly byte* _source;
            private readonly Vector128<byte> _highMiddle, _continuation, _continuationMask;
            private readonly Vector128<byte> _leadMask, _firstLead, _surrogateLead;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Utf8TriplesArm64(byte* source, Vector128<byte> highMiddle, Vector128<byte> continuation,
                Vector128<byte> continuationMask, Vector128<byte> leadMask, Vector128<byte> firstLead,
                Vector128<byte> surrogateLead)
            {
                _source = source;
                _highMiddle = highMiddle;
                _continuation = continuation;
                _continuationMask = continuationMask;
                _leadMask = leadMask;
                _firstLead = firstLead;
                _surrogateLead = surrogateLead;
            }

            public static int Width => 16;
            public static int Required => Width;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool IsValid(Vector128<byte> invalid) => invalid == Vector128<byte>.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public unsafe void Decode(ref byte source, ref ushort destination, int at, ref Vector128<byte> invalid)
            {
                var (lead, middle, last) = AdvSimd.Arm64.Load3xVector128AndUnzip(_source + at * 3);
                // E0 needs a second byte at or above A0. ED needs one below A0.
                var upper = Vector128.GreaterThanOrEqual(middle, _highMiddle);
                invalid |= ((lead & _leadMask) ^ _firstLead) |
                           (((middle ^ _continuation) | (last ^ _continuation)) &
                            _continuationMask) |
                           AdvSimd.BitwiseClear(Vector128.Equals(lead, _firstLead), upper) |
                           (Vector128.Equals(lead, _surrogateLead) & upper);
                // Keep six low bits from the last byte, then twelve from the two continuation bytes.
                var lower = AdvSimd.ShiftLeftAndInsert(Vector128.WidenLower(last), Vector128.WidenLower(middle), 6);
                var higher = AdvSimd.ShiftLeftAndInsert(Vector128.WidenUpper(last), Vector128.WidenUpper(middle), 6);
                AdvSimd.ShiftLeftAndInsert(lower, Vector128.WidenLower(lead), 12).StoreUnsafe(ref destination, (uint)at);
                AdvSimd.ShiftLeftAndInsert(higher, Vector128.WidenUpper(lead), 12).StoreUnsafe(ref destination, (uint)at + 8);
            }
        }
#else
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool DecodeUtf8TriplesArm64(ref byte source, ref ushort destination, int length) =>
            DecodeUtf8TripleGroups<Utf8TriplesArm64, Vector128<ushort>>(ref source, ref destination, length);

        private readonly struct Utf8TriplesArm64 : IUtf8TripleDecoder<Vector128<ushort>>
        {
            public static int Width => 8;
            public static int Required => Width;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool IsValid(Vector128<ushort> invalid) => invalid == Vector128<ushort>.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Decode(ref byte source, ref ushort destination, int at, ref Vector128<ushort> invalid)
            {
                // Index the first sixteen bytes in the low table and bytes 16 to 23 in the overlapping high table.
                var tails = Vector128.Create((byte)2, 1, 5, 4, 8, 7, 11, 10, 14, 13, 25, 24, 28, 27, 31, 30);
                var leads = Vector128.Create((byte)128, 0, 128, 3, 128, 6, 128, 9, 128, 12, 128, 15, 128, 26, 128, 29);
                nuint offset = (uint)(at * 3);
                var table = (Vector128.LoadUnsafe(ref source, offset), Vector128.LoadUnsafe(ref source, offset + 8));
                var tail = AdvSimd.Arm64.VectorTableLookup(table, tails).AsUInt16();
                var lead = AdvSimd.Arm64.VectorTableLookup(table, leads).AsUInt16();
                var units = (lead << 4) | ((tail & Vector128.Create((ushort)0x3F00)) >> 2) |
                            (tail & Vector128.Create((ushort)0x003F));
                invalid |= ((tail & Vector128.Create((ushort)0xC0C0)) ^ Vector128.Create((ushort)0x8080)) |
                           ((lead & Vector128.Create((ushort)0xF000)) ^ Vector128.Create((ushort)0xE000)) |
                           Vector128.LessThan(units, Vector128.Create((ushort)0x800)) |
                           Vector128.Equals(units & Vector128.Create((ushort)0xF800), Vector128.Create((ushort)0xD800));
                units.StoreUnsafe(ref destination, (uint)at);
            }
        }
#endif

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool DecodeUtf8TriplesTail(ref byte source, ref ushort destination, int at, int length)
        {
            ref byte bytes = ref Unsafe.Add(ref source, (nint)(uint)(at * 3));
            for (; at < length; at++, bytes = ref Unsafe.Add(ref bytes, 3))
            {
                uint a = bytes, b = Unsafe.Add(ref bytes, 1), c = Unsafe.Add(ref bytes, 2);
                if ((a & 0xF0) != 0xE0 || (b & 0xC0) != 0x80 || (c & 0xC0) != 0x80)
                    return false;
                uint unit = ((a & 15) << 12) | ((b & 63) << 6) | (c & 63);
                if (unit < 0x800 || (unit & 0xF800) == 0xD800)
                    return false;
                Unsafe.Add(ref destination, at) = (ushort)unit;
            }

            return true;
        }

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
            var first = WidenFour(NinoUnsafe.Read<uint>(ref source)) ^ NinoUnsafe.Read<ulong>(ref head);
            var end = WidenFour(NinoUnsafe.Read<uint>(ref Unsafe.Add(ref source, last))) ^ NinoUnsafe.Read<ulong>(ref tail);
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
        private static Vector128<ushort> WidenEight(ref byte source) =>
            Vector128.WidenLower(Vector128.CreateScalarUnsafe(NinoUnsafe.Read<ulong>(ref source)).AsByte());

        /// <summary>Four bytes as the four chars they are in Latin-1 (little-endian).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong WidenFour(uint bytes)
        {
            ulong x = bytes;
            x = (x | x << 16) & 0x0000_FFFF_0000_FFFF;
            return (x | x << 8) & 0x00FF_00FF_00FF_00FF;
        }

        // 8 to 16 chars (most names and ids), inline: the first eight and the last eight. A method of its own, so that
        // no part of Narrow is large for the JIT's inlining budget (see NinoUnsafe.Copy).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Narrow8To16(ref ushort chars, ref byte destination, nuint n)
        {
            var first = Vector128.LoadUnsafe(ref chars);
            var last = Vector128.LoadUnsafe(ref chars, n - 8);
            if (((first | last) & Vector128.Create((ushort)0xFF00)) != Vector128<ushort>.Zero)
                return false;
            var bytes = (Sse2.IsSupported
                ? Sse2.PackUnsignedSaturate(first.AsInt16(), last.AsInt16())
                : Vector128.Narrow(first, last)).AsUInt64();
            NinoUnsafe.Write(ref destination, bytes.ToScalar());
            NinoUnsafe.Write(ref Unsafe.Add(ref destination, (nint)(n - 8)), bytes.GetElement(1));
            return true;
        }

#if NET10_0_OR_GREATER
        // Up to 16 chars with AVX-512BW+VL (NinoStrings.WriteChars): a fault-suppressing masked load of exactly the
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

        // n > 16. Narrow the ASCII prefix, then finish with the widest suitable Latin-1 kernel.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool NarrowVector(ref ushort source, ref byte destination, nuint n)
        {
            // ASCII through the runtime's own narrowing (512-bit and unrolled where it can be): 1,000 chars in 22 ns
            // against 40 for the loop below. Continue the Latin-1 pass from where the ASCII pass stopped, keeping
            // at least one vector of input for the overlapping tail.
            if (n >= 32)
            {
                if (System.Text.Ascii.FromUtf16(
                        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<ushort, char>(ref source), (int)n),
                        MemoryMarshal.CreateSpan(ref destination, (int)n), out int written) ==
                    System.Buffers.OperationStatus.Done)
                    return true;

                return NarrowAfterAscii(ref source, ref destination, n, written);
            }
            return NarrowRemainder(ref source, ref destination, n);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool NarrowAfterAscii(ref ushort source, ref byte destination, nuint n, int written)
        {
            if (Unsafe.Add(ref source, written) > 0xFF)
                return false;
            nuint start = Math.Min((nuint)written, n - 16);
            return NarrowRemainder(ref Unsafe.Add(ref source, (nint)start),
                ref Unsafe.Add(ref destination, (nint)start), n - start);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe bool NarrowRemainder(ref ushort source, ref byte destination, nuint n)
        {
            // Test the exact ISA so Tier 0 can discard the wide dispatch on narrower CPUs.
            if (Avx512BW.IsSupported && n >= 128)
            {
                var result = TryNarrow512(ref source, ref destination, n);
                if (result != WideNarrowResult.Unsupported)
                    return result == WideNarrowResult.Written;
            }
            if (Vector256.IsHardwareAccelerated && n >= 32)
            {
                nuint i = 0;
                while (true)
                {
                    if (!TryNarrow32(ref source, ref destination, i))
                        return false;
                    if (i + 32 == n)
                        return true;
                    // After the first vector, on to the destination's next 32-byte boundary (overlapping it): the
                    // bytes follow a 4-byte length, and a store across two cache lines costs two.
                    nuint next = i == 0 ? 32 - ((nuint)Unsafe.AsPointer(ref destination) & 31) : i + 32;
                    i = next + 32 <= n ? next : n - 32;
                }
            }

            // No 256-bit vectors.
            if (n >= 128)
                return NarrowLong16s(ref source, ref destination, n);
            return Narrow16s(ref source, ref destination, n);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static bool NarrowLong16s(ref ushort source, ref byte destination, nuint n)
        {
            // Preserve early rejection before looking for a non-Latin-1 suffix.
            if (!TryNarrow16(ref source, ref destination, 0) ||
                Unsafe.Add(ref source, (nint)n - 1) > 0xFF)
                return false;
            return Narrow16s(ref Unsafe.Add(ref source, 16), ref Unsafe.Add(ref destination, 16), n - 16);
        }

        private enum WideNarrowResult
        {
            Unsupported,
            Written,
            OutsideLatin1
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WideNarrowResult TryNarrow512(ref ushort source, ref byte destination, nuint n)
        {
            if (!Prefer512)
                return WideNarrowResult.Unsupported;
            return Narrow512(ref source, ref destination, n)
                ? WideNarrowResult.Written
                : WideNarrowResult.OutsideLatin1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe bool Narrow512(ref ushort source, ref byte destination, nuint n)
        {
            nuint i = 0;
            while (true)
            {
                var a = Vector512.LoadUnsafe(ref source, i);
                var b = Vector512.LoadUnsafe(ref source, i + 32);
                if (((a | b) & Vector512.Create((ushort)0xFF00)) != Vector512<ushort>.Zero)
                    return false;
                Vector512.Narrow(a, b).StoreUnsafe(ref destination, i);
                if (i + 64 == n)
                    return true;
                nuint next = i == 0 ? 64 - ((nuint)Unsafe.AsPointer(ref destination) & 63) : i + 64;
                i = next + 64 <= n ? next : n - 64;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryNarrow32(ref ushort source, ref byte destination, nuint offset)
        {
            var a = Vector256.LoadUnsafe(ref source, offset);
            var b = Vector256.LoadUnsafe(ref source, offset + 16);
            if (((a | b) & Vector256.Create((ushort)0xFF00)) != Vector256<ushort>.Zero)
                return false;
            // Every lane fits in a byte. Saturating pack avoids masking before the pack.
            PackNarrow32(a, b).StoreUnsafe(ref destination, offset);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> PackNarrow32(Vector256<ushort> a, Vector256<ushort> b) => Avx2.IsSupported
            ? Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a.AsInt16(), b.AsInt16()).AsInt64(), 0xD8).AsByte()
            : Vector256.Narrow(a, b);

        // The prefix ends at the first unchecked group. An overlapping tail can move that boundary back,
        // but never past an unchecked character. The caller supplies n >= 64 and checks the ISA.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int NarrowAsciiAvx2(ref ushort source, ref byte destination, int n) =>
            NarrowAscii<AsciiNarrow256>(ref source, ref destination, n);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryStoreAscii32(ref ushort source, ref byte destination, nuint i)
        {
            var a = Vector256.LoadUnsafe(ref source, i);
            var b = Vector256.LoadUnsafe(ref source, i + 16);
            if (((a | b) & Vector256.Create((ushort)0xFF80)) != Vector256<ushort>.Zero)
                return false;
            PackNarrow32(a, b).StoreUnsafe(ref destination, i);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int NarrowAsciiAvx512(ref ushort source, ref byte destination, int n) =>
            NarrowAscii<AsciiNarrow512>(ref source, ref destination, n);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryStoreAscii64(ref ushort source, ref byte destination, nuint i)
        {
            var a = Vector512.LoadUnsafe(ref source, i);
            var b = Vector512.LoadUnsafe(ref source, i + 32);
            if (((a | b) & Vector512.Create((ushort)0xFF80)) != Vector512<ushort>.Zero)
                return false;
            PackAscii64(a, b).StoreUnsafe(ref destination, i);
            return true;
        }

        private interface IAsciiNarrowWidth
        {
            static abstract int Width { get; }
            static abstract bool Store(ref ushort source, ref byte destination, nuint offset);
        }

        private readonly struct AsciiNarrow256 : IAsciiNarrowWidth
        {
            public static int Width => 32;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Store(ref ushort source, ref byte destination, nuint offset) =>
                TryStoreAscii32(ref source, ref destination, offset);
        }

        private readonly struct AsciiNarrow512 : IAsciiNarrowWidth
        {
            public static int Width => 64;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Store(ref ushort source, ref byte destination, nuint offset) =>
                TryStoreAscii64(ref source, ref destination, offset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int NarrowAscii<TWidth>(ref ushort source, ref byte destination, int n)
            where TWidth : struct, IAsciiNarrowWidth
        {
            int i = 0, last = n - TWidth.Width;
            for (; i < last; i += TWidth.Width)
                if (!TWidth.Store(ref source, ref destination, (uint)i))
                    return i;
            return TWidth.Store(ref source, ref destination, (uint)last) ? n : last;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<byte> PackAscii64(Vector512<ushort> first, Vector512<ushort> second)
        {
            var packed = Avx512BW.PackUnsignedSaturate(first.AsInt16(), second.AsInt16());
            return Avx512F.PermuteVar8x64(packed.AsUInt64(), Vector512.Create(0UL, 2, 4, 6, 1, 3, 5, 7)).AsByte();
        }

        // Medium ASCII payloads fit enough full batches to amortize the aligned head and overlapping tail.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool HasMediumAsciiKernel(int length) =>
            Avx512BW.IsSupported && Vector512.IsHardwareAccelerated && (uint)(length - 512) < 1536;

        /// <summary>Narrows an ASCII prefix. The caller checks <see cref="HasMediumAsciiKernel"/>.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int NarrowMediumAscii(ref ushort source, ref byte destination, int length)
        {
            if (!TryStoreAscii64(ref source, ref destination, 0))
                return 0;

            nuint count = (uint)length;
            nuint offset = NinoUnsafe.BytesToAligned(ref destination, 64);
            var mask = Vector512.Create((ushort)0xFF80);
            for (; offset <= count - 128; offset += 128)
            {
                var first = Vector512.LoadUnsafe(ref source, offset);
                var second = Vector512.LoadUnsafe(ref source, offset + 32);
                var third = Vector512.LoadUnsafe(ref source, offset + 64);
                var fourth = Vector512.LoadUnsafe(ref source, offset + 96);
                var combined = Avx512F.TernaryLogic((first | second).AsUInt32(), third.AsUInt32(),
                    fourth.AsUInt32(), 0xFE).AsUInt16();
                if ((combined & mask) != Vector512<ushort>.Zero)
                    return (int)offset;

                PackAscii64(first, second).StoreUnsafe(ref destination, offset);
                PackAscii64(third, fourth).StoreUnsafe(ref destination, offset + 64);
            }

            nuint tail = count - 64;
            if (offset < tail && !TryStoreAscii64(ref source, ref destination, offset))
                return (int)offset;
            return TryStoreAscii64(ref source, ref destination, tail) ? length : (int)tail;
        }

        /// <summary>Writes complete 64-character ASCII groups. The first other group goes through the transcoder.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int NarrowAscii64Groups(ref ushort source, ref byte destination, int length)
        {
            if (Avx512BW.IsSupported && Prefer512)
                return NarrowAscii64Groups<AsciiNarrow512>(ref source, ref destination, length);
            return Avx2.IsSupported
                ? NarrowAscii64Groups<AsciiNarrow256>(ref source, ref destination, length)
                : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int NarrowAscii64Groups<TWidth>(ref ushort source, ref byte destination, int length)
            where TWidth : struct
        {
            int remaining = length;
            while (remaining >= 64)
            {
                if (typeof(TWidth) == typeof(AsciiNarrow512))
                {
                    var a = Vector512.LoadUnsafe(ref source);
                    var b = Vector512.LoadUnsafe(ref source, 32);
                    if (((a | b) & Vector512.Create((ushort)0xFF80)) != Vector512<ushort>.Zero)
                        break;
                    Avx512BW.ConvertToVector256Byte(a).StoreUnsafe(ref destination);
                    Avx512BW.ConvertToVector256Byte(b).StoreUnsafe(ref destination, 32);
                }
                else
                {
                    var a = Vector256.LoadUnsafe(ref source);
                    var b = Vector256.LoadUnsafe(ref source, 16);
                    var c = Vector256.LoadUnsafe(ref source, 32);
                    var d = Vector256.LoadUnsafe(ref source, 48);
                    if ((((a | b) | (c | d)) & Vector256.Create((ushort)0xFF80)) != Vector256<ushort>.Zero)
                        break;
                    PackNarrow32(a, b).StoreUnsafe(ref destination);
                    PackNarrow32(c, d).StoreUnsafe(ref destination, 32);
                }

                source = ref Unsafe.Add(ref source, 64);
                destination = ref Unsafe.Add(ref destination, 64);
                remaining -= 64;
            }
            return length - remaining;
        }

        // n >= 16, sixteen chars at a time, then the last sixteen again overlapping the previous.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Narrow16s(ref ushort source, ref byte destination, nuint n)
        {
            nuint last = n - 16;
            for (nuint i = 0; i < last; i += 16)
                if (!TryNarrow16(ref source, ref destination, i))
                    return false;
            return TryNarrow16(ref source, ref destination, last);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryNarrow16(ref ushort source, ref byte destination, nuint offset)
        {
            var a = Vector128.LoadUnsafe(ref source, offset);
            var b = Vector128.LoadUnsafe(ref source, offset + 8);
            if (((a | b) & Vector128.Create((ushort)0xFF00)) != Vector128<ushort>.Zero)
                return false;
            Vector128.Narrow(a, b).StoreUnsafe(ref destination, offset);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Widen8To15(ref byte source, ref ushort destination, nuint n)
        {
            // 8 to 15 bytes: the first eight and the last eight.
            Vector128.WidenLower(Vector128.CreateScalarUnsafe(NinoUnsafe.Read<ulong>(ref source)).AsByte())
                .StoreUnsafe(ref destination);
            Vector128.WidenLower(Vector128.CreateScalarUnsafe(
                    NinoUnsafe.Read<ulong>(ref Unsafe.Add(ref source, (nint)(n - 8)))).AsByte())
                .StoreUnsafe(ref destination, n - 8);
        }

        // n >= 16, 16-byte vectors accelerated. Whole vectors, then the last one again overlapping the previous.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static unsafe void WidenVector(ref byte source, ref ushort destination, nuint n)
        {
            // Test the exact ISA here so even Tier 0 can eliminate the wide dispatch on other CPUs.
            if (Avx512BW.IsSupported && n >= 128 && TryWiden512(ref source, ref destination, n))
                return;

            if (Vector256.IsHardwareAccelerated && n >= 32)
                WidenAligned<WidenWidth256>(ref source, ref destination, n, AlignedWidenStart(ref destination, 32));
            else
                WidenGroups<WidenWidth128>(ref source, ref destination, n, 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe bool TryWidenAligned128(ref byte source, ref ushort destination, nuint n)
        {
            if (!HasArm64 || n < 512)
                return false;

            nuint misalignment = (nuint)Unsafe.AsPointer(ref destination) & 31;
            if ((misalignment & 15) == 0)
                return false;

            // The head covers the prefix to the next 32-byte boundary, at most sixteen UTF-16 characters.
            WidenAligned128(ref source, ref destination, n, (32 - misalignment) / 2);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WidenAligned128(ref byte source, ref ushort destination, nuint n, nuint start) =>
            WidenAligned<WidenWidth128>(ref source, ref destination, n, start);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryWiden512(ref byte source, ref ushort destination, nuint n)
        {
            if (!Prefer512)
                return false;
            Widen512(ref source, ref destination, n);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe void Widen512(ref byte source, ref ushort destination, nuint n) =>
            WidenAligned<WidenWidth512>(ref source, ref destination, n, AlignedWidenStart(ref destination, 64));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe nuint AlignedWidenStart(ref ushort destination, nuint alignment) =>
            (alignment - ((nuint)Unsafe.AsPointer(ref destination) & (alignment - 1))) / 2;

        private interface IWidenWidth
        {
            static abstract nuint Width { get; }
            static abstract void Store(ref byte source, ref ushort destination, nuint offset);
        }

        private readonly struct WidenWidth128 : IWidenWidth
        {
            public static nuint Width => 16;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Store(ref byte source, ref ushort destination, nuint offset)
            {
                var (lower, upper) = Vector128.Widen(Vector128.LoadUnsafe(ref source, offset));
                ref ushort at = ref Unsafe.Add(ref destination, offset);
                lower.StoreUnsafe(ref at);
                upper.StoreUnsafe(ref at, 8);
            }
        }

        private readonly struct WidenWidth256 : IWidenWidth
        {
            public static nuint Width => 32;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Store(ref byte source, ref ushort destination, nuint offset)
            {
                LoadWiden16To256(ref source, offset).StoreUnsafe(ref destination, offset);
                LoadWiden16To256(ref source, offset + 16).StoreUnsafe(ref destination, offset + 16);
            }
        }

        private readonly struct WidenWidth512 : IWidenWidth
        {
            public static nuint Width => 64;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Store(ref byte source, ref ushort destination, nuint offset)
            {
                LoadWiden32To512(ref source, offset).StoreUnsafe(ref destination, offset);
                LoadWiden32To512(ref source, offset + 32).StoreUnsafe(ref destination, offset + 32);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WidenAligned<TWidth>(ref byte source, ref ushort destination, nuint n, nuint start)
            where TWidth : struct, IWidenWidth
        {
            if (n != TWidth.Width)
                TWidth.Store(ref source, ref destination, 0);
            WidenGroups<TWidth>(ref source, ref destination, n, start);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WidenGroups<TWidth>(ref byte source, ref ushort destination, nuint n, nuint start)
            where TWidth : struct, IWidenWidth
        {
            nuint last = n - TWidth.Width;
            for (nuint at = start; at < last; at += TWidth.Width)
                TWidth.Store(ref source, ref destination, at);
            TWidth.Store(ref source, ref destination, last);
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
