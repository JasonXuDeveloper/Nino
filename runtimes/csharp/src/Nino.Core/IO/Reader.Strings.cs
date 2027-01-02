using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
            SizedString read = current == null
                ? ReadUtf8At(ref source, available)
                : ReadUtf8Over(ref source, available, current);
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
        // A short string's counts inline, with the transcoding out of line taking values: an instance call would take
        // the reader's address, which keeps all its fields in memory in the caller. Anything else (null, empty, longer
        // counts) is read out of line too.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string ReadUtf8()
        {
            ref byte start = ref Cur;
            int remaining = Avail;
            if (IsShortUtf8(ref start, remaining, out int size, out int length))
            {
                Skip(ShortUtf8Counts + size);
                return DecodeUtf8(ref Unsafe.Add(ref start, ShortUtf8Counts), size, length);
            }

            SizedString read = ReadUtf8At(ref start, remaining);
            Skip(read.Size);
            return read.Value;
        }

        /// <summary>The bytes of the two counts of a UTF-8 string <see cref="IsShortUtf8"/> takes.</summary>
        internal const int ShortUtf8Counts = 2;

        /// <summary>
        /// Whether the UTF-8 string at <paramref name="source"/> (<paramref name="available"/> bytes) has 1 to 126
        /// chars in up to 127 bytes, so that both counts take one byte each: <paramref name="length"/> chars in the
        /// <paramref name="size"/> bytes after them, which are all there. A reader or a cursor moves past the string
        /// before it decodes it (<see cref="DecodeUtf8"/>; a throw ends the read), so that the size is not kept across
        /// the call.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsShortUtf8(ref byte source, int available, out int size, out int length)
        {
            size = length = 0;
            if (available < ShortUtf8Counts)
                return false;
            // The header is the char count plus one; 2 to 127: one byte, at least one char.
            uint header = source;
            uint bytes = Unsafe.Add(ref source, 1);
            if (header - 2 >= 0x7E || bytes >= 0x80)
                return false;
            if (bytes > (uint)(available - ShortUtf8Counts))
                NinoThrow.EndOfData();
            size = (int)bytes;
            length = (int)header - 1;
            return true;
        }

        /// <summary>
        /// A UTF-8 string at <paramref name="source"/> (<paramref name="available"/> bytes) of any size, null or
        /// empty: its char count plus one (0 null, 1 empty), then for a string of chars its byte count and the bytes,
        /// both counts headers (see <see cref="NinoStrings.ReadHeader"/>), each at most 2^31 - 1, and the bytes it
        /// takes.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static SizedString ReadUtf8At(ref byte source, int available)
        {
            if (available <= 0)
                NinoThrow.EndOfData();
            if (IsShortUtf8(ref source, available, out int size, out int length))
                return new SizedString(DecodeUtf8(ref Unsafe.Add(ref source, ShortUtf8Counts), size, length),
                    ShortUtf8Counts + size);

            uint header, bytes;
            int at;
            // Both counts of three bytes (127 to 65,534 chars of up to 65,535 bytes: descriptions, paragraphs) read
            // here at constant offsets, with no call before the decoding.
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
            return new SizedString(DecodeUtf8(ref Unsafe.Add(ref source, at), (int)bytes, (int)(header - 1)),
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
            current != null && NinoStrings.TryReuseShortLatin1(ref source, available, ref current, out int same)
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
        internal static SizedString ReadUtf8Over(ref byte source, int available, string current)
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
        // A byte a char is ASCII text, and the caller knows both counts: chosen there, each text is one call away (behind
        // one more, short ASCII read 4 % slower and short text of mixed chars 3 to 6 %).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static string DecodeUtf8(ref byte src, int size, int length) =>
#if NET8_0_OR_GREATER
            size == length ? NinoStrings.NewAscii(ref src, length) :
#endif
            DecodeWideUtf8(ref src, size, length);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe string DecodeWideUtf8(ref byte src, int size, int length)
        {
#if NET8_0_OR_GREATER
            // Three bytes a char: all of them chars of three bytes (one of four is two UTF-16 units).
            if ((uint)size == 3ul * (uint)length && NinoSimd.HasThreeByteUtf8)
                return DecodeThreeByteUtf8(ref src, length);
#endif
            // Every char (UTF-16 code unit) takes 1 to 3 bytes (a surrogate pair 4 for 2): size >= length bounds the
            // allocation by the data. size > 3 * length decodes to more chars than the string holds, which the
            // transcoder reports (DestinationTooSmall).
            if (size < length)
                NinoThrow.InvalidData("invalid UTF-8 string.");
            var value = NinoStrings.Allocate(length);
#if NET8_0_OR_GREATER
            // Done means every byte was decoded; the chars must then fill the string exactly.
            var source = MemoryMarshal.CreateReadOnlySpan(ref src, size);
            ref char chars = ref Unsafe.AsRef(in value.GetPinnableReference());
            if (size >= 64 && length >= 32 && NinoSimd.HasThreeByteUtf8 &&
                NinoSimd.StartsWithUtf8Pairs(ref src))
            {
                if (!NinoSimd.TryDecodeMixedUtf8(ref src, size, ref chars, length))
                    NinoThrow.InvalidData("invalid UTF-8 string.");
                return value;
            }

            var destination = MemoryMarshal.CreateSpan(ref chars, length);
            var status = System.Text.Unicode.Utf8.ToUtf16(source, destination, out _, out int written,
                replaceInvalidSequences: false);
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
