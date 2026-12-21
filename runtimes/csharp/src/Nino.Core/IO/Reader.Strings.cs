using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif
using System.Text;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    public ref partial struct Reader
    {
        /// <summary>Reads a string written by <see cref="Writer.Write(string)"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Read(out string value) => value = ReadString();

        /// <summary>Reads a UTF-8 string written by <see cref="Writer.WriteUtf8(string)"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReadUtf8(out string value) => value = ReadUtf8();

        /// <summary>Reads a string written by <see cref="Writer.Write(string)"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string ReadString()
        {
            SizedString read = NinoStrings.Read(ref Cur, Avail, null);
            Skip(read.Size);
            return read.Value;
        }

        /// <summary>Generated code: decodes the next string and returns its value and consumed bytes.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static (string Value, int Size) ReadCursorString(ref byte source, int available, string current)
        {
            SizedString read = current == null
                ? NinoStrings.Read(ref source, available, null)
                : ReadStringOver(ref source, available, current);
            return (read.Value, read.Size);
        }

        /// <summary>Generated code: decodes the next UTF-8 string and returns its value and consumed bytes.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static (string Value, int Size) ReadCursorUtf8(ref byte source, int available, string current)
        {
            SizedString read = ReadUtf8At(ref source, available, current);
            return (read.Value, read.Size);
        }

        /// <summary>
        /// <see cref="ReadString()"/> without the shared strings of one char: for a formatter that never reads one, so
        /// its inlined read has no branch for them.
        /// </summary>
        internal string ReadStringUnshared()
        {
            SizedString read = NinoStrings.Read(ref Cur, Avail, null, share: false);
            Skip(read.Size);
            return read.Value;
        }

        /// <summary>
        /// <see cref="ReadStringUnshared()"/> with the string decoded out of line, for one that is rarely there or
        /// rarely short: only the call and the position's update inline. The data, not the reader, goes to the call, so the
        /// reader stays in registers.
        /// </summary>
        // Null, the usual case of such a string, inline: a call for it made TimeZoneInfo reads 1.09-1.17 times as long
        // as rc.7's, which read it inline.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal string ReadStringOutOfLine()
        {
            if (Avail > 0 && Cur == NinoStrings.NullHeader)
            {
                Skip(1);
                return null;
            }

            SizedString read = ReadStringAt(ref Cur, Avail);
            Skip(read.Size);
            return read.Value;
        }

        // Returned in registers: an out size kept a stack slot in the caller.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SizedString ReadStringAt(ref byte source, int available) =>
            NinoStrings.Read(ref source, available, null, share: false);

        /// <summary>Reads a UTF-8 string written by <see cref="Writer.WriteUtf8(string)"/>.</summary>
        // Inlined for a string of 1 to 126 chars and up to 127 bytes (both counts one byte), with the transcoding
        // out of line taking values: an instance call would take the reader's address, which keeps all its fields in
        // memory in the caller. Anything else (null, empty, longer counts) is read out of line too.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string ReadUtf8()
        {
            int remaining = Avail;
            ref byte start = ref Cur;
            if (remaining >= 2)
            {
                // The header is the char count plus one; 2 to 127: one byte, at least one char.
                uint header = start;
                uint size = Unsafe.Add(ref start, 1);
                if (header - 2 < 0x7E && size < 0x80)
                {
                    if (size > (uint)(remaining - 2))
                        NinoThrow.EndOfData();
                    // Moved past the string before decoding it, so nothing is kept across the call (a throw ends
                    // the read).
                    Skip(2 + (int)size);
                    return DecodeUtf8(ref Unsafe.Add(ref start, 2), (int)size, (int)header - 1);
                }
            }

            SizedString read = ReadUtf8At(ref start, remaining);
            Skip(read.Size);
            return read.Value;
        }

        /// <summary>
        /// The UTF-8 string at <paramref name="source"/> (<paramref name="available"/> bytes) and the bytes it takes,
        /// as <see cref="ReadUtf8(string)"/> reads it: <paramref name="current"/> when it holds the same text (the
        /// cursor form of <c>Utf8StringFormatter</c>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static SizedString ReadUtf8At(ref byte source, int available, string current) =>
            current == null ? ReadUtf8At(ref source, available) : ReadUtf8Over(ref source, available, current);

        /// <summary>
        /// A UTF-8 string at <paramref name="source"/> (<paramref name="available"/> bytes) of any size, null or
        /// empty: its char count plus one (0 null, 1 empty), then for a string of chars its byte count and the bytes,
        /// both counts headers (see <see cref="NinoStrings.ReadHeader"/>), each at most 2^31 - 1, and the bytes it
        /// takes.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SizedString ReadUtf8At(ref byte source, int available)
        {
            if (available <= 0)
                NinoThrow.EndOfData();
            if (available >= 2)
            {
                uint shortHeader = source;
                uint shortSize = Unsafe.Add(ref source, 1);
                if (shortHeader - 2 < 0x7E && shortSize < 0x80)
                {
                    if (shortSize > (uint)(available - 2))
                        NinoThrow.EndOfData();
                    return new SizedString(
                        Decode(ref Unsafe.Add(ref source, 2), (int)shortSize, (int)shortHeader - 1),
                        (int)shortSize + 2);
                }
            }

            uint header, bytes;
            int at;
            // Both counts of three bytes (64 to 32,766 chars of up to 65,535 bytes: descriptions, paragraphs) read
            // here at constant offsets, with no call before the decoding (which is inlined here too).
            if (source == NinoStrings.Header16 && available >= 6 && Unsafe.Add(ref source, 3) == NinoStrings.Header16)
            {
                header = NinoUnsafe.Read<ushort>(ref Unsafe.Add(ref source, 1));
                bytes = NinoUnsafe.Read<ushort>(ref Unsafe.Add(ref source, 4));
                if (header < 0x80 || bytes < 0x80)
                    NinoThrow.InvalidData("string header not minimal.");
                at = 6;
            }
            else
            {
                ulong read = NinoStrings.ReadHeader(ref source, available);
                header = (uint)read;
                at = (int)(read >> 32);
                if (header < 2)
                    return new SizedString(header == 0 ? null : string.Empty, at);

                if (header > (uint)int.MaxValue + 1)
                    NinoThrow.InvalidData("invalid UTF-8 string.");
                if (at >= available)
                    NinoThrow.EndOfData();
                read = NinoStrings.ReadHeader(ref Unsafe.Add(ref source, at), available - at);
                bytes = (uint)read;
                at += (int)(read >> 32);
                if (bytes > int.MaxValue)
                    NinoThrow.InvalidData("invalid UTF-8 string.");
            }

            if (bytes > (uint)(available - at))
                NinoThrow.EndOfData();
            return new SizedString(Decode(ref Unsafe.Add(ref source, at), (int)bytes, (int)(header - 1)),
                at + (int)bytes);
        }

        /// <summary>
        /// Reads a string like <see cref="ReadString()"/>, but returns <paramref name="current"/> when it holds the
        /// same chars: reading into an existing object keeps an unchanged string instead of allocating a copy.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string ReadString(string current)
        {
            if (current == null)
                return ReadString();
            // Out of line taking the data, not the reader: an instance call would take the reader's address, which
            // keeps all its fields in memory in the caller (every generated body reading a string member).
            SizedString read = ReadStringOver(ref Cur, Avail, current);
            Skip(read.Size);
            return read.Value;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static SizedString ReadStringOver(ref byte source, int available, string current) =>
            ReadStringOverCore(ref source, available, current);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int ReadStringInto(ref byte source, int available, string current, ref string slot)
        {
            SizedString read = ReadStringOverCore(ref source, available, current);
            if (!ReferenceEquals(read.Value, current))
                slot = read.Value;
            return read.Size;
        }

        // Inline the short Latin-1 comparison here to avoid a second call on reuse, without growing the caller.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static SizedString ReadStringOverCore(ref byte source, int available, string current) =>
            NinoStrings.TryReuseShortLatin1(ref source, available, ref current, out int same)
                ? new SizedString(current, same)
                : NinoStrings.Read(ref source, available, current);

        /// <summary>
        /// Reads a UTF-8 string like <see cref="ReadUtf8()"/>, but returns <paramref name="current"/> when it holds
        /// the same text (checked for ASCII text on .NET 8 and later): reading into an existing object keeps an
        /// unchanged string instead of allocating a copy.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string ReadUtf8(string current)
        {
            if (current == null)
                return ReadUtf8();
            // Out of line taking the data, as ReadString(string).
            SizedString read = ReadUtf8Over(ref Cur, Avail, current);
            Skip(read.Size);
            return read.Value;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SizedString ReadUtf8Over(ref byte source, int available, string current)
        {
            int length = current.Length;
            // ASCII text, as many bytes as chars, compared without decoding: up to 126 chars both counts one byte,
            // 128 to 65,534 both three bytes (Header16, then the count).
            if ((uint)(length - 1) < 0x7E)
            {
                if (available >= 2 + length && source == length + 1 && Unsafe.Add(ref source, 1) == length &&
                    NinoStrings.SameAscii(ref Unsafe.Add(ref source, 2), current))
                    return new SizedString(current, 2 + length);
            }
            else if ((uint)(length - 0x80) < 0xFFFF - 0x80 && available - 6 >= length &&
                     source == NinoStrings.Header16 && Unsafe.Add(ref source, 3) == NinoStrings.Header16 &&
                     NinoUnsafe.Read<ushort>(ref Unsafe.Add(ref source, 1)) == length + 1 &&
                     NinoUnsafe.Read<ushort>(ref Unsafe.Add(ref source, 4)) == length &&
                     NinoStrings.SameAscii(ref Unsafe.Add(ref source, 6), current))
            {
                return new SizedString(current, 6 + length);
            }

            return ReadUtf8At(ref source, available);
        }

        /// <summary>
        /// Decodes exactly the <paramref name="size"/> bytes at <paramref name="src"/> into a string of
        /// <paramref name="length"/> (&gt; 0) chars, in one pass. Bytes that are not UTF-8, or that decode to another
        /// number of chars, throw; a char count above the byte count throws before the string is allocated.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string DecodeUtf8(ref byte src, int size, int length)
        {
#if NET8_0_OR_GREATER
            if (Avx2.IsSupported && length == 32 && size == 32)
                return DecodeAvx2Ascii32(ref src);
#endif
            return Decode(ref src, size, length);
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string DecodeShortAscii(ref byte source, int length)
        {
            if (Avx2.IsSupported && length >= Vector128<byte>.Count)
                return length == 32 ? DecodeAvx2Ascii32(ref source) : DecodeAvx2Ascii(ref source, length);

            if (!NinoStrings.IsShortAscii(ref source, (uint)length))
                NinoThrow.InvalidData("invalid UTF-8 string.");
            return NinoStrings.NewLatin1(ref source, length);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string DecodeAvx2Ascii32(ref byte source)
        {
            string value = NinoStrings.Allocate(32);
            ref ushort destination = ref Unsafe.As<char, ushort>(ref Unsafe.AsRef(in value.GetPinnableReference()));
            DecodeAsciiBlock32(ref source, ref destination, 0);
            return value;
        }

        // Equal UTF-8 byte and UTF-16 character counts require ASCII. The final load and store overlap the
        // previous block when needed, and both stay within the already validated payload and the private string.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string DecodeAvx2Ascii(ref byte source, int length)
        {
            string value = NinoStrings.Allocate(length);
            ref ushort destination = ref Unsafe.As<char, ushort>(ref Unsafe.AsRef(in value.GetPinnableReference()));
            if (length >= Vector256<byte>.Count)
            {
                nuint last = (uint)(length - Vector256<byte>.Count);
                for (nuint offset = 0; offset < last; offset += (uint)Vector256<byte>.Count)
                    DecodeAsciiBlock32(ref source, ref destination, offset);
                DecodeAsciiBlock32(ref source, ref destination, last);
            }
            else
            {
                DecodeAsciiBlock16(ref source, ref destination, 0);
                if (length != Vector128<byte>.Count)
                    DecodeAsciiBlock16(ref source, ref destination, (uint)(length - Vector128<byte>.Count));
            }
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void DecodeAsciiBlock16(ref byte source, ref ushort destination, nuint offset)
        {
            var bytes = Vector128.LoadUnsafe(ref source, offset);
            if (Sse2.MoveMask(bytes) != 0)
                NinoThrow.InvalidData("invalid UTF-8 string.");
            Avx2.ConvertToVector256Int16(bytes).AsUInt16().StoreUnsafe(ref destination, offset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void DecodeAsciiBlock32(ref byte source, ref ushort destination, nuint offset)
        {
            var bytes = Vector256.LoadUnsafe(ref source, offset);
            if (Avx2.MoveMask(bytes) != 0)
                NinoThrow.InvalidData("invalid UTF-8 string.");
            Avx2.ConvertToVector256Int16(bytes.GetLower()).AsUInt16().StoreUnsafe(ref destination, offset);
            Avx2.ConvertToVector256Int16(bytes.GetUpper()).AsUInt16()
                .StoreUnsafe(ref destination, offset + (uint)Vector128<byte>.Count);
        }
#endif

        /// <summary><see cref="DecodeUtf8"/> inline, for <see cref="ReadUtf8At"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe string Decode(ref byte src, int size, int length)
        {
            // Every char (UTF-16 code unit) takes 1 to 3 bytes (a surrogate pair 4 for 2): size >= length bounds the
            // allocation by the data. size > 3 * length decodes to more chars than the string holds, which the
            // transcoder reports (DestinationTooSmall).
            if (size < length)
                NinoThrow.InvalidData("invalid UTF-8 string.");
#if NET8_0_OR_GREATER
            // A short string of a byte per char is ASCII if it is UTF-8 at all: read as Latin-1, not by the runtime's
            // transcoder, whose precompiled code pays a vector state transition after Nino's own vector code where
            // tiering has not replaced it (NinoStrings.NarrowShortAscii; #436). Any other byte is invalid, as the
            // transcoder says.
            if (size == length && (uint)(length - 1) < NinoStrings.ShortAsciiChars)
                return DecodeShortAscii(ref src, length);
            // Only three-byte BMP scalars can reach three bytes per UTF-16 unit. The size guard also
            // keeps short mixed text on the ordinary transcoder.
            if (size >= 96 && (uint)(size - length) == 2u * (uint)length && NinoSimd.HasThreeByteUtf8)
                return DecodeThreeByteUtf8(ref src, length);
#endif
            return DecodeLongOrNonAscii(ref src, size, length);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe string DecodeLongOrNonAscii(ref byte src, int size, int length)
        {
#if NET8_0_OR_GREATER
            if (Avx2.IsSupported && size == length && length >= 128)
                return DecodeAvx2Ascii(ref src, length);
#endif
            var value = NinoStrings.Allocate(length);
#if NET8_0_OR_GREATER
            // Done means every byte was decoded; the chars must then fill the string exactly.
            var source = MemoryMarshal.CreateReadOnlySpan(ref src, size);
            ref char chars = ref Unsafe.AsRef(in value.GetPinnableReference());
            if (size >= 64 && length >= 32 && size != length && NinoSimd.HasThreeByteUtf8 &&
                NinoSimd.StartsWithUtf8Pairs(ref src))
            {
                if (!NinoSimd.TryDecodeMixedUtf8(ref src, size, ref chars, length))
                    NinoThrow.InvalidData("invalid UTF-8 string.");
                return value;
            }

            var destination = MemoryMarshal.CreateSpan(ref chars, length);
            // Equal counts can only describe ASCII. For a longer payload, validate and widen it in one pass.
            int written;
            var status = size == length && length >= 128
                ? System.Text.Ascii.ToUtf16(source, destination, out written)
                : System.Text.Unicode.Utf8.ToUtf16(source, destination, out _, out written, replaceInvalidSequences: false);
            if (status != System.Buffers.OperationStatus.Done || written != length)
                NinoThrow.InvalidData("invalid UTF-8 string.");
#else
            fixed (byte* p = &src)
            fixed (char* d = value)
            {
                // The registered kernel widens the leading ASCII bytes (each its own char, always valid), the strict
                // decoder the rest from the first other byte, which a valid string starts a char with: what the
                // decoder accepts and rejects is what it does alone. At most length bytes are widened (size >= length).
                int ascii = length >= NinoKernelHook.MinWidenAscii ? NinoKernelHook.WidenAsciiPrefix(p, d, length) : 0;

                int written;
                if (ascii == length)
                {
                    // Every char written: any byte left over decodes to more chars than the string holds.
                    written = size == length ? length : -1;
                }
                else
                {
                    try
                    {
                        // Strict: invalid bytes, or more chars than the string holds, throw ArgumentException.
                        written = ascii + StrictUtf8.GetChars(p + ascii, size - ascii, d + ascii, length - ascii);
                    }
                    catch (ArgumentException)
                    {
                        written = -1;
                    }
                }

                if (written != length)
                    NinoThrow.InvalidData("invalid UTF-8 string.");
            }
#endif
            return value;
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string DecodeThreeByteUtf8(ref byte source, int length)
        {
            string value = NinoStrings.Allocate(length);
            ref ushort destination = ref Unsafe.As<char, ushort>(ref Unsafe.AsRef(in value.GetPinnableReference()));
            if (!NinoSimd.TryDecodeThreeByteUtf8(ref source, ref destination, length))
                NinoThrow.InvalidData("invalid UTF-8 string.");
            return value;
        }
#endif

#if !NET8_0_OR_GREATER
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
#endif
    }
}
