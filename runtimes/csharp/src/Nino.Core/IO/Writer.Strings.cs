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
        // Inlined, with the encoding out of line taking values (see WriteUtf8).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(string value)
        {
            if (value == null)
            {
                Reserve(1) = NinoStrings.NullHeader;
                return;
            }

            ref byte destination = ref Ensure(NinoStrings.MaxSize(value.Length));
            Skip(NinoStrings.WriteNonNull(ref destination, value, value.Length));
        }

        /// <summary>Longest string encoded before the byte count's header width is known.</summary>
        private const int Utf8WorstCaseMaxChars = 1024;
        private const int Utf8HeaderSlack = 2 * NinoStrings.MaxHeaderSize;

        /// <summary>
        /// The longest text <see cref="NinoUtf8Item"/> writes into the room its element was given, and that room.
        /// </summary>
        internal const int ShortUtf8Length = 16, ShortUtf8Space = Utf8HeaderSlack + 3 * ShortUtf8Length;

        /// <summary>
        /// Writes a string as UTF-8: its UTF-16 length (char count) plus one (0 for null, 1 for empty, with nothing
        /// after either), then the UTF-8 byte count and the bytes, both counts headers (see <see cref="NinoStrings"/>).
        /// Unpaired surrogates are written as U+FFFD, one char each, so the char count is that of the string read back.
        /// </summary>
        // Inlined, with the counting and the encoding out of line taking values: an instance call would take the
        // writer's address, which keeps all its fields in memory in the caller.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteUtf8(string value)
        {
            if (value == null)
            {
                Ensure(1) = NinoStrings.NullHeader;
                Skip(1);
                return;
            }

            int maxBytes = Utf8Capacity(value);
            // Room for the worst case; only the bytes written (counts included) are kept.
            ref byte dst = ref Ensure(Utf8HeaderSlack + maxBytes);
            Skip(EncodeUtf8(value, ref dst, maxBytes));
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

        /// <summary>The most bytes <see cref="WriteUtf8At"/> writes for <paramref name="value"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Utf8MaxSize(string value) =>
            value == null ? 1 : Utf8HeaderSlack + Utf8Capacity(value);

        /// <summary>
        /// The bytes of <see cref="WriteUtf8"/> at <paramref name="destination"/>, which has room for
        /// <see cref="Utf8MaxSize"/> bytes (the cursor form of <c>Utf8StringFormatter</c>). Returns the bytes written.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int WriteUtf8At(ref byte destination, int available, string value)
        {
            if (value == null)
            {
                destination = NinoStrings.NullHeader;
                return 1;
            }

            if (value.Length == 0)
            {
                destination = NinoStrings.EmptyHeader;
                return 1;
            }

            // The reservation already sized this item. Bound the encoder to that space, even when the
            // chain has more room than the item can use.
            if (available < Utf8HeaderSlack || available - Utf8HeaderSlack < value.Length)
                NinoThrow.ModifiedDuringWrite();
            int capacity = (int)Math.Min((long)value.Length * 3, available - Utf8HeaderSlack);
            return EncodeUtf8(value, ref destination, capacity);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Utf8ByteCount(string value)
        {
            int count = Encoding.UTF8.GetByteCount(value);
            // The counts and the bytes must fit in an int (see Grow).
            if (count > int.MaxValue - Utf8HeaderSlack)
                NinoThrow.TooLarge();

            return count;
        }

        /// <summary>
        /// Writes the counts and the UTF-8 bytes of <paramref name="value"/> (at most <paramref name="capacity"/>)
        /// at <paramref name="destination"/> (room for 10 bytes more); returns the bytes written, counts included.
        /// </summary>
#if NET8_0_OR_GREATER
        // Short ASCII text finishes here: both counts take one byte, and the registers and tests other text needs stay
        // behind the calls.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int EncodeUtf8(string value, ref byte destination, int capacity)
        {
            int length = value.Length;
            if ((uint)(length - 1) >= NinoStrings.ShortUtf8Chars)
                return EncodeLongUtf8(value, ref destination, capacity);
            int ascii = NinoStrings.NarrowShortAscii(ref MemoryMarshal.GetReference(value.AsSpan()),
                ref Unsafe.Add(ref destination, 2), (uint)length);
            if (ascii != length)
                return EncodeShortUtf8(value, ref destination, capacity, ascii);

            destination = (byte)(length + 1);
            Unsafe.Add(ref destination, 1) = (byte)length;
            return length + 2;
        }

        /// <summary>
        /// As <see cref="EncodeUtf8"/>, for 1 to <see cref="NinoStrings.ShortUtf8Chars"/> chars whose first
        /// <paramref name="ascii"/> are written.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int EncodeShortUtf8(string value, ref byte destination, int capacity, int ascii)
        {
            int length = value.Length;
            destination = (byte)(length + 1);
            ref byte bytes = ref Unsafe.Add(ref destination, 2);
            // CoreLib is cheaper for 32 chars and more that start with ASCII.
            int written = ascii == 0 && (length < 32 ||
                !NinoSimd.StartsWithUtf16Ascii(ref MemoryMarshal.GetReference(value.AsSpan())))
                    ? EncodeWideUtf8(value, ref bytes, capacity)
                    : EncodeUtf8From(value, ref bytes, capacity, ascii);
            return 1 + WriteUtf8Size(ref Unsafe.Add(ref destination, 1), 1, written);
        }
#else
        // No path of its own for short ASCII text here: four chars at a time it took 0.5 to 0.8 of the time of CoreCLR's
        // encoder, and text with another char at its end 1.1 to 1.3 of it (not measured on Mono and IL2CPP).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int EncodeUtf8(string value, ref byte destination, int capacity) =>
            EncodeLongUtf8(value, ref destination, capacity);
#endif

        /// <summary>
        /// As <see cref="EncodeUtf8"/>, for no char or more than <c>NinoStrings.ShortUtf8Chars</c> (on netstandard2.1
        /// for any text).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int EncodeLongUtf8(string value, ref byte destination, int capacity)
        {
            int length = value.Length;
            if (length == 0)
            {
                destination = NinoStrings.EmptyHeader;
                return 1;
            }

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
