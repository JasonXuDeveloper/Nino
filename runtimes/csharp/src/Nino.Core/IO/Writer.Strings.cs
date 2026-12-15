using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

            int length = value.Length;
            ref byte destination = ref Ensure(NinoStrings.MaxSize(length));
            Skip(NinoStrings.WriteNonNull(ref destination, value, length));
        }

        /// <summary>Longest string encoded before the byte count's header width is known.</summary>
        private const int Utf8WorstCaseMaxChars = 1024;
        private const int Utf8HeaderSlack = 2 * NinoStrings.MaxHeaderSize;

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
            Skip(EncodeReservedUtf8(value, ref dst, maxBytes));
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
            return EncodeReservedUtf8(value, ref destination, capacity);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int EncodeReservedUtf8(string value, ref byte destination, int capacity)
        {
#if NET8_0_OR_GREATER
            // Capacity is at most three bytes per UTF-16 unit, so this also proves the wide char count.
            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported && capacity > 3 * ushort.MaxValue)
                return EncodeUtf8WithWideHeaders(value, ref destination, capacity);
#endif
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
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe int EncodeUtf8(string value, ref byte destination, int capacity)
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
            // Finish short ASCII strings here, before entering the precompiled transcoder (#436).
            int written;
            if (length <= NinoStrings.ShortAsciiChars &&
                NinoStrings.NarrowShortAscii(ref MemoryMarshal.GetReference(value.AsSpan()), ref bytes, (uint)length))
                written = length;
            else
                written = EncodeUtf8Payload(value, ref bytes, capacity, 0);
#else
            int written = EncodeUtf8Replacing(value, ref bytes, capacity);
#endif
            int actual = NinoStrings.HeaderSize((uint)written);
            if (actual != sizeSize)
            {
                Move(ref bytes, ref Unsafe.Add(ref sizeAt, actual), written);
                sizeSize = actual;
            }

            NinoStrings.WriteHeader(ref sizeAt, (uint)written);
            return countSize + sizeSize + written;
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
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe int EncodeUtf8WithWideHeaders(string value, ref byte destination, int capacity)
        {
            // A UTF-8 payload is at least as long as its UTF-16 code unit count. Both headers are five bytes.
            var source = value.AsSpan();
            ref byte payload = ref Unsafe.Add(ref destination, Utf8HeaderSlack);
            int written = 0;
            if (value[0] < 0x80)
            {
                int length = Math.Min(source.Length, capacity);
                // Align the stores of the 64-byte groups. The address only chooses the head length, so a GC
                // move cannot affect correctness.
                nuint misalignment = (nuint)Unsafe.AsPointer(ref payload) & 63;
                int head = Math.Min((int)((64 - misalignment) & 63), length);
                if (head == 0 || Ascii.FromUtf16(source.Slice(0, head),
                        MemoryMarshal.CreateSpan(ref payload, head), out written) == System.Buffers.OperationStatus.Done)
                {
                    ref ushort chars = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(source));
                    written += NinoSimd.NarrowAscii64Groups(ref Unsafe.Add(ref chars, written),
                        ref Unsafe.Add(ref payload, written), length - written);
                }
            }
            if (written != source.Length)
                written = EncodeUtf8Payload(value, ref payload, capacity, written);

            NinoStrings.WriteHeader(ref destination, (uint)source.Length + 1);
            NinoStrings.WriteHeader(ref Unsafe.Add(ref destination, NinoStrings.MaxHeaderSize), (uint)written);
            return Utf8HeaderSlack + written;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int EncodeUtf8Payload(string value, ref byte destination, int capacity, int ascii)
        {
            int remaining = value.Length - ascii;
            // On Arm64, give the encoder room for a full pair of three-byte batches. CoreLib is cheaper
            // for short mixed strings, where extracting a shape and shuffling costs more than the copy saves.
            int vectorThreshold = System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported ? 32 : 8;
            if (remaining >= vectorThreshold && NinoSimd.HasThreeByteUtf8 && remaining <= (capacity - ascii) / 3)
            {
                // Leave long ASCII prefixes to the wider narrowing in the platform encoder.
                ref char source = ref Unsafe.Add(ref MemoryMarshal.GetReference(value.AsSpan()), ascii);
                if (remaining < 32 || !NinoSimd.StartsWithUtf16Ascii(ref source))
                    return ascii + NinoSimd.EncodeUtf8(ref source, remaining, ref Unsafe.Add(ref destination, ascii));

                if (NinoSimd.HasMediumAsciiKernel(remaining))
                {
                    int prefix = NinoSimd.NarrowMediumAscii(ref Unsafe.As<char, ushort>(ref source),
                        ref Unsafe.Add(ref destination, ascii), remaining);
                    if (prefix == remaining)
                        return ascii + prefix;
                    ascii += prefix;
                }
            }

            var status = System.Text.Unicode.Utf8.FromUtf16(value.AsSpan(ascii),
                MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, ascii), capacity - ascii),
                out int tailUnits, out int tailBytes, replaceInvalidSequences: false);
            int written = ascii + tailBytes;
            return status == System.Buffers.OperationStatus.Done
                ? written
                : EncodeUtf8Replacing(value, ref destination, capacity, ascii + tailUnits, written);
        }

        /// <summary>Finishes the UTF-8 suffix after strict encoding stops at an unpaired surrogate.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int EncodeUtf8Replacing(string value, ref byte destination, int capacity, int consumed, int written) =>
            written + Encoding.UTF8.GetBytes(value.AsSpan(consumed),
                MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, written), capacity - written));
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
