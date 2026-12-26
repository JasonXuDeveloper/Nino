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
            // A rest behind a whole group is in the last group once more, ending with the text, where a group reads no
            // byte but its own.
            if (at != 0 && at != length && TDecoder.Required == TDecoder.Width)
            {
                decoder.Decode(ref source, ref destination, length - TDecoder.Width, ref invalid);
                at = length;
            }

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
        private static Vector128<ushort> WidenEight(ref byte source) =>
            Vector128.WidenLower(Vector128.CreateScalarUnsafe(NinoUnsafe.Read<ulong>(ref source)).AsByte());

        // 8 to 16 chars (most names and ids), inline: the first eight and the last eight. A method of its own, so that
        // no part of Narrow is large for the JIT's inlining budget (see NinoUnsafe.Copy).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Narrow8To16(ref ushort chars, ref byte destination, nuint n, ushort wide)
        {
            var first = Vector128.LoadUnsafe(ref chars);
            var last = Vector128.LoadUnsafe(ref chars, n - 8);
            if (((first | last) & Vector128.Create(wide)) != Vector128<ushort>.Zero)
                return false;
            var bytes = PackNarrow16(first, last).AsUInt64();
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

        /// <summary>As <see cref="NarrowLong"/>, for 17 to 63 chars: inline.</summary>
        // Two overlapping groups at most, so the length decides one branch, not how often a loop turns.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int NarrowMedium(ref ushort source, ref byte destination, nuint n, ushort wide)
        {
            if (n <= 32)
                return TryNarrowPairs(ref source, ref destination, 0, n - 16, wide) ? (int)n : 0;
            if (!TryNarrowPairs(ref source, ref destination, 0, 16, wide))
                return 0;
            return TryNarrowPairs(ref source, ref destination, n - 32, n - 16, wide) ? (int)n : 32;
        }

        /// <summary>Narrows the 16 chars at <paramref name="first"/> and the 16 at <paramref name="second"/>, or writes
        /// nothing and returns false.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryNarrowPairs(ref ushort source, ref byte destination, nuint first, nuint second,
            ushort wide)
        {
            var a = Vector128.LoadUnsafe(ref source, first);
            var b = Vector128.LoadUnsafe(ref source, first + 8);
            var c = Vector128.LoadUnsafe(ref source, second);
            var d = Vector128.LoadUnsafe(ref source, second + 8);
            if (((a | b | (c | d)) & Vector128.Create(wide)) != Vector128<ushort>.Zero)
                return false;
            PackNarrow16(a, b).StoreUnsafe(ref destination, first);
            PackNarrow16(c, d).StoreUnsafe(ref destination, second);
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
                if (!TWidth.TryStore(ref source, ref destination, at, wide))
                    return (int)at;
            return TWidth.TryStore(ref source, ref destination, last, wide) ? (int)n : (int)last;
        }

        internal interface INarrowWidth
        {
            /// <summary>The boundary the second group's stores start at: a store's width.</summary>
            static abstract nuint Alignment { get; }

            /// <summary>The chars one test covers.</summary>
            static abstract nuint Group { get; }

            /// <summary>Narrows the group at <paramref name="offset"/>, or writes nothing and returns false.</summary>
            static abstract bool TryStore(ref ushort source, ref byte destination, nuint offset, ushort wide);
        }

        internal readonly struct NarrowWidth128 : INarrowWidth
        {
            public static nuint Alignment => 16;
            public static nuint Group => 64;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool TryStore(ref ushort source, ref byte destination, nuint offset, ushort wide)
            {
                ref ushort from = ref Unsafe.Add(ref source, offset);
                var a = Vector128.LoadUnsafe(ref from);
                var b = Vector128.LoadUnsafe(ref from, 8);
                var c = Vector128.LoadUnsafe(ref from, 16);
                var d = Vector128.LoadUnsafe(ref from, 24);
                var e = Vector128.LoadUnsafe(ref from, 32);
                var f = Vector128.LoadUnsafe(ref from, 40);
                var g = Vector128.LoadUnsafe(ref from, 48);
                var h = Vector128.LoadUnsafe(ref from, 56);
                var all = (a | b) | (c | d) | ((e | f) | (g | h));
                if ((all & Vector128.Create(wide)) != Vector128<ushort>.Zero)
                    return false;
                ref byte to = ref Unsafe.Add(ref destination, offset);
                PackNarrow16(a, b).StoreUnsafe(ref to);
                PackNarrow16(c, d).StoreUnsafe(ref to, 16);
                PackNarrow16(e, f).StoreUnsafe(ref to, 32);
                PackNarrow16(g, h).StoreUnsafe(ref to, 48);
                return true;
            }
        }

        internal readonly struct NarrowWidth256 : INarrowWidth
        {
            public static nuint Alignment => 32;
            public static nuint Group => 64;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool TryStore(ref ushort source, ref byte destination, nuint offset, ushort wide)
            {
                ref ushort from = ref Unsafe.Add(ref source, offset);
                var a = Vector256.LoadUnsafe(ref from);
                var b = Vector256.LoadUnsafe(ref from, 16);
                var c = Vector256.LoadUnsafe(ref from, 32);
                var d = Vector256.LoadUnsafe(ref from, 48);
                if ((((a | b) | (c | d)) & Vector256.Create(wide)) != Vector256<ushort>.Zero)
                    return false;
                ref byte to = ref Unsafe.Add(ref destination, offset);
                PackNarrow32(a, b).StoreUnsafe(ref to);
                PackNarrow32(c, d).StoreUnsafe(ref to, 32);
                return true;
            }
        }

        internal readonly struct NarrowWidth512 : INarrowWidth
        {
            public static nuint Alignment => 64;
            public static nuint Group => 128;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool TryStore(ref ushort source, ref byte destination, nuint offset, ushort wide)
            {
                ref ushort from = ref Unsafe.Add(ref source, offset);
                var a = Vector512.LoadUnsafe(ref from);
                var b = Vector512.LoadUnsafe(ref from, 32);
                var c = Vector512.LoadUnsafe(ref from, 64);
                var d = Vector512.LoadUnsafe(ref from, 96);
                if ((((a | b) | (c | d)) & Vector512.Create(wide)) != Vector512<ushort>.Zero)
                    return false;
                ref byte to = ref Unsafe.Add(ref destination, offset);
                PackNarrow64(a, b).StoreUnsafe(ref to);
                PackNarrow64(c, d).StoreUnsafe(ref to, 64);
                return true;
            }
        }

        // Two vectors of chars that all fit in a byte as one of bytes, in order. A saturating pack needs no mask first,
        // but packs each 128-bit lane on its own: the wider ones put the lanes in order after it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> PackNarrow16(Vector128<ushort> a, Vector128<ushort> b)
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryNarrow32(ref ushort source, ref byte destination, nuint offset)
        {
            var a = Vector256.LoadUnsafe(ref source, offset);
            var b = Vector256.LoadUnsafe(ref source, offset + 16);
            if (((a | b) & Vector256.Create(NinoStrings.NotLatin1)) != Vector256<ushort>.Zero)
                return false;
            PackNarrow32(a, b).StoreUnsafe(ref destination, offset);
            return true;
        }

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
        /// As <see cref="WidenVector"/> for bytes that must be ASCII (UTF-8 of a byte per char), in the same pass: false,
        /// the chars then meaningless, where one is not.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool WidenAsciiVector(ref byte source, ref ushort destination, nuint n) =>
            WidenText(ref source, ref destination, n, ascii: true);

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
