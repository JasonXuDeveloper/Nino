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
        public void Write(string value) => Skip(NinoStrings.Write(ref Ensure(NinoStrings.MaxSize(value)), value));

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
            Skip(EncodeUtf8Value(value, ref dst, maxBytes));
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
            return EncodeUtf8Value(value, ref destination, capacity);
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int EncodeUtf8Value(string value, ref byte destination, int capacity)
        {
#if NET8_0_OR_GREATER
            if ((uint)(value.Length - 1) < NinoStrings.ShortAsciiChars)
                return EncodeShortUtf8(value, ref destination, capacity);
#endif
            return EncodeUtf8(value, ref destination, capacity);
        }

#if NET8_0_OR_GREATER
        // Keep short ASCII away from the runtime's precompiled transcoder and its SSE transition (#436).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int EncodeShortUtf8(string value, ref byte destination, int capacity)
        {
            int length = value.Length;
            ref byte bytes = ref Unsafe.Add(ref destination, 2);
            if (!NinoStrings.NarrowShortAscii(ref MemoryMarshal.GetReference(value.AsSpan()), ref bytes, (uint)length))
                return EncodeUtf8(value, ref destination, capacity);

            NinoStrings.WriteHeader(ref destination, (uint)length + 1);
            NinoStrings.WriteHeader(ref Unsafe.Add(ref destination, 1), (uint)length);
            return length + 2;
        }
#endif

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
            // With replacement disabled an unpaired surrogate stops the transcoder.
            var status = System.Text.Unicode.Utf8.FromUtf16(value.AsSpan(),
                MemoryMarshal.CreateSpan(ref bytes, capacity), out int consumed, out int written,
                replaceInvalidSequences: false);
            if (status != System.Buffers.OperationStatus.Done)
                written = EncodeUtf8Replacing(value, ref bytes, capacity, consumed, written);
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
