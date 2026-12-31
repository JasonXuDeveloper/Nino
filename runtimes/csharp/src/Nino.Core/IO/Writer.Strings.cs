using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif
using System.Text;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    // Strings: the default encoding (NinoStrings) and UTF-8.
    public ref partial struct Writer
    {
        /// <summary>
        /// Writes a string: one byte per char when all its chars are Latin-1 (ASCII included), UTF-16 otherwise
        /// (see <see cref="NinoWire"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(string value)
        {
            var cursor = new NinoWriteCursor(ref this);
            cursor.Room(default(NinoUtf16Item).WriteSpace, ref this);
            NinoUtf16Item.WriteText(value, ref cursor, 0, 0, ref this);
            cursor.Back(ref this);
        }

        /// <summary>
        /// Writes a text that is not short and Latin-1 (<see cref="NinoStrings.NarrowShort"/>) at
        /// <paramref name="destination"/>, the first of the <paramref name="available"/> free bytes in the buffer of
        /// <paramref name="owner"/>, and grows that where they do not hold it and <paramref name="space"/> bytes more
        /// (they hold a short text and those). Returns the free bytes after it.
        /// </summary>
        // Values in and out: the address of a writer or a cursor in a call keeps all its fields in memory in the
        // caller. The caller keeps nothing over either call.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Span<byte> WriteText(ref byte destination, int available, scoped ref char chars, nuint length,
            int space, NinoArrayBufferWriter owner) =>
            length <= (uint)NinoStrings.ShortLength
                ? NinoStrings.Rest(ref destination, available,
                    NinoStrings.WriteShortUtf16(ref destination, ref chars, length))
                : WriteMediumText(ref destination, available, ref chars, length, space, owner);

        /// <summary>As <see cref="WriteText"/>, for text of more than <see cref="NinoStrings.ShortLength"/> chars.
        /// </summary>
        // With one test each of the length and the room. What 32-byte vectors take in half the loads and stores is a call
        // further: a method that has one clears their upper halves at every return, which text of 32 chars paid for too
        // (3.4 ns on an EPYC 9V45, 2.9 so).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteMediumText(ref byte destination, int available, scoped ref char chars,
            nuint length, int space, NinoArrayBufferWriter owner)
        {
#if NET8_0_OR_GREATER
            if (Vector256.IsHardwareAccelerated && length > 32)
                return WriteWideText(ref destination, available, ref chars, length, space, owner);
#endif
            return WriteMediumText(ref destination, available, ref chars, length, space, owner, mayWiden: false);
        }

#if NET8_0_OR_GREATER
        /// <summary>As <see cref="WriteMediumText(ref byte, int, ref char, nuint, int, NinoArrayBufferWriter)"/>, by
        /// 32-byte vectors.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteWideText(ref byte destination, int available, scoped ref char chars,
            nuint length, int space, NinoArrayBufferWriter owner) =>
            WriteMediumText(ref destination, available, ref chars, length, space, owner, mayWiden: true);
#endif

        // Text of up to 63 chars here, longer or without the room for that a call further.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Span<byte> WriteMediumText(ref byte destination, int available, scoped ref char chars,
            nuint length, int space, NinoArrayBufferWriter owner, bool mayWiden)
        {
            if (length > NinoStrings.MediumLength ||
                available - space < NinoStrings.MaxSize(NinoStrings.MediumLength))
                return WriteLongText(ref destination, available, ref chars, (int)length, space, owner);
            if (!NinoStrings.NarrowMedium(ref chars, ref Unsafe.Add(ref destination, 1), length,
                    NinoStrings.NotLatin1, mayWiden))
                return NinoStrings.Rest(ref destination, available,
                    NinoStrings.WriteMediumUtf16(ref destination, ref chars, length, mayWiden));
            destination = (byte)(length * 2 + 1);
            return NinoStrings.Rest(ref destination, available, length + 1);
        }

        /// <summary>As <see cref="WriteText"/>, for text of any length above the short one and any room.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteLongText(ref byte destination, int available, scoped ref char chars, int length,
            int space, NinoArrayBufferWriter owner)
        {
            int size = NinoStrings.MaxSize(length);
            if (size > available - space)
            {
                destination = ref GrowAt(owner, available, 0, size + space);
                available = owner.FreeCapacity;
            }

            // The header's size depends on the length only (2n and 2n + 1 take as many bytes).
            uint header = (uint)length * 2;
            int start = NinoStrings.HeaderSize(header);
            if (NinoStrings.Narrow(ref chars, ref Unsafe.Add(ref destination, start), (uint)length))
            {
                NinoStrings.WriteHeader(ref destination, header + 1);
                return NinoStrings.Rest(ref destination, available, (uint)(start + length));
            }

            // A narrowed prefix is overwritten.
            NinoStrings.WriteHeader(ref destination, header);
            NinoUnsafe.Copy(ref Unsafe.Add(ref destination, start), ref Unsafe.As<char, byte>(ref chars), header);
            return NinoStrings.Rest(ref destination, available, (uint)start + header);
        }

        /// <summary>Longest string encoded before the byte count's header width is known.</summary>
        private const int Utf8WorstCaseMaxChars = 1024;
        private const int Utf8HeaderSlack = 2 * NinoStrings.MaxHeaderSize;

        /// <summary>
        /// Writes a string as UTF-8: its UTF-16 length (char count) plus one (0 for null, 1 for empty, with nothing
        /// after either), then the UTF-8 byte count and the bytes, both counts headers (see <see cref="NinoStrings"/>).
        /// Unpaired surrogates are written as U+FFFD, one char each, so the char count is that of the string read back.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteUtf8(string value) => UnsafeSetFree(WriteUtf8(ref Cur, Avail, value, 0, _owner));

        /// <summary>
        /// The bytes of <see cref="WriteUtf8(string)"/>, written as <see cref="WriteText"/> writes the other encoding.
        /// </summary>
        // Short ASCII text finishes here: both counts take one byte, and the registers and tests other text needs stay
        // behind the call. Not by the runtime's transcoder: its precompiled code pays a vector state transition after
        // Nino's own 256-bit code where tiering has not replaced it (#436).
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static Span<byte> WriteUtf8(ref byte destination, int available, string value, int space,
            NinoArrayBufferWriter owner)
        {
#if NET8_0_OR_GREATER
            const int counts = 2;
            if (value != null && (uint)(value.Length - 1) < NinoStrings.MediumLength &&
                available - space >= Utf8HeaderSlack + NinoStrings.MediumLength * 3)
            {
                nuint n = (uint)value.Length;
                ref byte bytes = ref Unsafe.Add(ref destination, counts);
                if (n <= (uint)NinoStrings.ShortLength
                        ? NinoStrings.NarrowShort(ref NinoStrings.Chars(value), ref bytes, n, NinoStrings.NotAscii)
                        : NinoStrings.NarrowMedium(ref NinoStrings.Chars(value), ref bytes, n, NinoStrings.NotAscii,
                            mayWiden: false))
                {
                    destination = (byte)(n + 1);
                    Unsafe.Add(ref destination, 1) = (byte)n;
                    return NinoStrings.Rest(ref destination, available, counts + n);
                }

                return EncodeShortUtf8(value, ref destination, available);
            }

            return WriteAnyUtf8(ref destination, available, value, space, owner);
        }

        /// <summary>As <see cref="WriteUtf8(ref byte, int, string, int, NinoArrayBufferWriter)"/>, any text.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> WriteAnyUtf8(ref byte destination, int available, string value, int space,
            NinoArrayBufferWriter owner)
        {
#endif
            // Without vectors no path of its own for short ASCII text: four chars at a time it took 0.5 to 0.8 of the
            // time of CoreCLR's encoder, and text with another char at its end 1.1 to 1.3 of it (not measured on Mono
            // and IL2CPP).
            int capacity = value == null ? 0 : Utf8Capacity(value);
            // Room for the worst case; only the bytes written (counts included) are kept.
            int size = Utf8HeaderSlack + capacity;
            if (size > available - space)
            {
                destination = ref GrowAt(owner, available, 0, size + space);
                available = owner.FreeCapacity;
            }

            int written = 1;
            if (value == null)
                destination = NinoStrings.NullHeader;
            else if (value.Length == 0)
                destination = NinoStrings.EmptyHeader;
#if NET8_0_OR_GREATER
            else if (value.Length <= NinoStrings.MediumLength)
                return EncodeShortUtf8(value, ref destination, available);
#endif
            else
                written = EncodeLongUtf8(value, ref destination, capacity);
            return NinoStrings.Rest(ref destination, available, (uint)written);
        }

        /// <summary>
        /// The payload capacity used by both the reservation and the encoder.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Utf8Capacity(string value)
        {
            int length = value.Length;
            if (length <= Utf8WorstCaseMaxChars ||
                length <= (NinoUnsafe.MaxArrayLength - Utf8HeaderSlack) / 3 &&
                NinoStrings.HeaderSize((uint)length) == NinoStrings.HeaderSize((uint)length * 3))
                return length * 3;

            return Utf8ByteCount(value);
        }

        /// <summary>The room <see cref="WriteUtf8(string)"/> asks for, for <paramref name="value"/>.</summary>
        internal static int Utf8MaxSize(string value) =>
            Utf8HeaderSlack + (value == null ? 0 : Utf8Capacity(value));

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Utf8ByteCount(string value)
        {
            int count = Encoding.UTF8.GetByteCount(value);
            // The counts and the bytes must fit in an int (see Grow).
            if (count > int.MaxValue - Utf8HeaderSlack)
                NinoThrow.TooLarge();

            return count;
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// Writes the counts and the UTF-8 bytes of <paramref name="value"/> (1 to
        /// <see cref="NinoStrings.MediumLength"/> chars) at <paramref name="destination"/>, the first of
        /// <paramref name="available"/> free bytes, which hold three a char and 10 more. Returns those after it.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> EncodeShortUtf8(string value, ref byte destination, int available)
        {
            int length = value.Length, capacity = length * 3;
            destination = (byte)(length + 1);
            ref byte bytes = ref Unsafe.Add(ref destination, 2);
            // CoreLib is cheaper for 32 chars and more that start with ASCII.
            int written = length >= 32 && NinoSimd.StartsWithUtf16Ascii(ref NinoStrings.Chars(value))
                ? EncodeUtf8From(value, ref bytes, capacity, 0)
                : EncodeWideUtf8(value, ref bytes, capacity);
            written = 1 + WriteUtf8Size(ref Unsafe.Add(ref destination, 1), 1, written);
            return NinoStrings.Rest(ref destination, available, (uint)written);
        }
#endif

        /// <summary>
        /// As <c>EncodeShortUtf8</c>, for longer text (on netstandard2.1 for any that is not empty). Part of its one
        /// caller: longer ASCII text went through four calls, one of them only passing it on.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int EncodeLongUtf8(string value, ref byte destination, int capacity)
        {
            int length = value.Length;
            int countSize = NinoStrings.WriteHeader(ref destination, (uint)length + 1);
            ref byte sizeAt = ref Unsafe.Add(ref destination, countSize);
            // For long strings, capacity gives the final header width even when it is a worst-case bound.
            // For short ones, start with the smallest possible width and move the bytes up if needed.
            int sizeSize = NinoStrings.HeaderSize((uint)(length <= Utf8WorstCaseMaxChars ? length : capacity));
            ref byte bytes = ref Unsafe.Add(ref sizeAt, sizeSize);
#if NET8_0_OR_GREATER
            ref char source = ref MemoryMarshal.GetReference(value.AsSpan());
            int written = 0;
            if (Vector128.IsHardwareAccelerated && NinoSimd.StartsWithUtf16Ascii(ref source))
            {
                // A byte a char up to the group with the first other one, which the platform's encoder goes on from.
                if (length <= capacity)
                    written = NinoSimd.NarrowLong(ref Unsafe.As<char, ushort>(ref source), ref bytes, (uint)length,
                        NinoStrings.NotAscii);
                if (written != length)
                    written = EncodeUtf8From(value, ref bytes, capacity, written);
            }
            else
                written = EncodeWideUtf8(value, ref bytes, capacity);
#else
            int written = EncodeUtf8Replacing(value, ref bytes, capacity);
#endif
            return countSize + WriteUtf8Size(ref sizeAt, sizeSize, written);
        }

        /// <summary>
        /// Writes the byte count <paramref name="written"/> at <paramref name="sizeAt"/>, before the bytes that were
        /// written <paramref name="reserved"/> bytes after it: moves them when it takes more. Returns the bytes both
        /// take.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WriteUtf8Size(ref byte sizeAt, int reserved, int written)
        {
            if (reserved == 1 && written < 0x80)
            {
                sizeAt = (byte)written;
                return 1 + written;
            }

            int size = NinoStrings.HeaderSize((uint)written);
            if (size != reserved)
                Move(ref Unsafe.Add(ref sizeAt, reserved), ref Unsafe.Add(ref sizeAt, size), written);
            NinoStrings.WriteHeader(ref sizeAt, (uint)written);
            return size + written;
        }

        /// <summary>Moves <paramref name="count"/> bytes up to <paramref name="to"/>, overlapping (rare: out of line).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe void Move(ref byte from, ref byte to, int count)
        {
            fixed (byte* source = &from)
            fixed (byte* destination = &to)
                Buffer.MemoryCopy(source, destination, count, count);
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// The UTF-8 bytes of <paramref name="value"/>, whose first chars are not ASCII, at
        /// <paramref name="destination"/>; returns how many.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int EncodeWideUtf8(string value, ref byte destination, int capacity)
        {
            int length = value.Length;
            // On Arm64, give the encoder room for a full pair of three-byte batches. CoreLib is cheaper
            // for short mixed strings, where extracting a shape and shuffling costs more than the copy saves.
            if (length >= (System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported ? 32 : 8) &&
                NinoSimd.HasThreeByteUtf8 && (uint)length * 3 <= (uint)capacity)
                return NinoSimd.EncodeUtf8(ref MemoryMarshal.GetReference(value.AsSpan()), length, ref destination);
            return EncodeUtf8From(value, ref destination, capacity, 0);
        }

        /// <summary>
        /// The UTF-8 bytes of <paramref name="value"/> at <paramref name="destination"/>, where those of its first
        /// <paramref name="ascii"/> chars already are; returns the bytes of all of it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int EncodeUtf8From(string value, ref byte destination, int capacity, int ascii) =>
            // Writes an unpaired surrogate as U+FFFD.
            ascii + Encoding.UTF8.GetBytes(
                MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.Add(ref MemoryMarshal.GetReference(value.AsSpan()), ascii), value.Length - ascii),
                MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, ascii), capacity - ascii));
#else
        /// <summary>The UTF-8 bytes of <paramref name="value"/>, each unpaired surrogate written as U+FFFD.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe int EncodeUtf8Replacing(string value, ref byte destination, int capacity)
        {
            fixed (char* src = value)
            fixed (byte* dst = &destination)
            {
                int length = value.Length, ascii = 0;
                // The netstandard2.1 build (Unity, Mono): the registered kernel writes the leading ASCII chars
                // (a byte each, their UTF-8), the encoder the rest from the first other char, which is the start of a
                // char's bytes: the same bytes as the encoder's alone.
                if (length >= NinoKernelHook.MinNarrowAscii && capacity >= length)
                {
                    ascii = NinoKernelHook.NarrowAsciiPrefix(src, dst, length);
                    if (ascii == length)
                        return length;
                }
                return ascii + Encoding.UTF8.GetBytes(src + ascii, length - ascii, dst + ascii, capacity - ascii);
            }
        }
#endif
    }
}
