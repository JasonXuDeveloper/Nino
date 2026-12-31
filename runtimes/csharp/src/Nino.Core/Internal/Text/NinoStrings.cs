#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using static Nino.Core.Internal.NinoSimd;

namespace Nino.Core.Internal
{
    /// <summary>
    /// The string encoding (<see cref="Writer.Write(string)"/>): a header <c>h</c>, then the chars.
    /// <list type="bullet">
    /// <item>A string whose chars are all at most U+00FF (Latin-1, which covers ASCII): <c>2 * length + 1</c> (odd;
    /// <c>1</c> for the empty string), then one byte per char.</item>
    /// <item>Any other string: <c>2 * length</c> (even), then its UTF-16 code units.</item>
    /// <item>Null: <c>0</c>.</item>
    /// </list>
    /// The header's first byte gives its size, as MessagePack's string markers do: <c>h</c> itself up to 0x7F (up to
    /// 63 chars), else 0x80 and <c>h</c> as a <c>ushort</c> (up to 32,767 chars) or 0x81 and <c>h</c> as a
    /// <c>uint</c>, minimal (the shortest form that holds it). One load and a compare read the common header, and a
    /// longer one is a fixed-size load after a marker, never a loop. ASCII text (names, ids, URLs,
    /// JSON) takes half the bytes of UTF-16, and text that is not Latin-1 (CJK, emoji) keeps UTF-16, which is smaller
    /// than UTF-8 for CJK. Both directions are a straight copy that narrows or widens each char, vectorized on .NET 8
    /// and later.
    /// </summary>
    internal static partial class NinoStrings
    {
        /// <summary>The most bytes a string header (a marker and a <c>uint</c>) takes.</summary>
        public const int MaxHeaderSize = 5;

        /// <summary>Header of a null string.</summary>
        public const byte NullHeader = 0;

        /// <summary>Header of the empty string (Latin-1, no chars).</summary>
        public const byte EmptyHeader = 1;

        /// <summary>The longest text whose header takes one byte; so do both counts of its UTF-8.</summary>
        public const int MediumLength = 63;

        /// <summary>The most bytes <paramref name="value"/> takes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int MaxSize(string value) =>
            value == null ? 1 : MaxSize(value.Length);

        /// <summary>The room a text of <paramref name="length"/> chars is written into: the most bytes it
        /// takes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int MaxSize(int length) =>
            // A string has fewer than 2^30 chars, so this does not overflow.
            MaxHeaderSize + length * sizeof(char) + ShortSlack;

        /// <summary>
        /// Bytes reserved past a string's longest form: 12 where a string of up to 16 chars is written as one 16-byte
        /// store after its one-byte header (AVX-512BW+VL, <see cref="NarrowShort"/>), whatever its length.
        /// </summary>
        private static int ShortSlack
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET10_0_OR_GREATER
            get => System.Runtime.Intrinsics.X86.Avx512BW.VL.IsSupported ? 12 : 0;
#else
            get => 0;
#endif
        }

        /// <summary>The first char of <paramref name="value"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref char Chars(string value) =>
#if NET8_0_OR_GREATER
            ref Unsafe.AsRef(in value.GetPinnableReference());
#else
            ref MemoryMarshal.GetReference(value.AsSpan());
#endif

        /// <summary>What a write returns: the free bytes after the first <paramref name="written"/> of the
        /// <paramref name="available"/> at <paramref name="destination"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<byte> Rest(ref byte destination, int available, nuint written) =>
            MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, written), available - (int)written);

        /// <summary>
        /// Writes a text of up to <see cref="ShortLength"/> chars, one of them above U+00FF, at
        /// <paramref name="destination"/> and returns the bytes written. What <see cref="NarrowShort"/> says of the
        /// memory before the text and of the room holds here too: six bytes are stored for any length
        /// (<see cref="MaxSize(int)"/> has them).
        /// </summary>
        // Its own method, which saves no register but the size: text of another script is often this short. The two
        // ends of it, which overlap, and two tests of the length: Copy, whose size may be any, takes four to six.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static nuint WriteShortUtf16(ref byte destination, scoped ref char chars, nuint length)
        {
            nuint size = length * sizeof(char);
            destination = (byte)size;
            ref byte body = ref Unsafe.Add(ref destination, 1);
            ref byte source = ref Unsafe.As<char, byte>(ref chars);
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated && length >= 8)
            {
                nuint tail = size - 16;
                var first = Vector128.LoadUnsafe(ref source);
                var last = Vector128.LoadUnsafe(ref source, tail);
                first.StoreUnsafe(ref body);
                last.StoreUnsafe(ref body, tail);
                return size + 1;
            }
#endif
            // Up to seven chars, the most a short text has where there are no vectors.
            ref byte end = ref Unsafe.Subtract(ref Unsafe.Add(ref source, size), sizeof(ulong));
            ulong four = NinoUnsafe.Read<ulong>(ref end);
            if (length >= 4)
            {
                NinoUnsafe.Write(ref body, NinoUnsafe.Read<ulong>(ref source));
                NinoUnsafe.Write(ref Unsafe.Subtract(ref Unsafe.Add(ref body, size), sizeof(ulong)), four);
                return size + 1;
            }

            four = four >> 16 >> (((int)length ^ 3) << 4);
            NinoUnsafe.Write(ref body, (uint)four);
            NinoUnsafe.Write(ref Unsafe.Add(ref body, sizeof(uint)), (ushort)(four >> 32));
            return size + 1;
        }

        /// <summary>As <see cref="WriteShortUtf16"/>, a longer text of up to <see cref="MediumLength"/> chars;
        /// <paramref name="wide"/>: of more than 32.</summary>
        // Inline, behind the text's one call. Up to 32 chars by 16-byte vectors: Writer.WriteMediumText says why.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint WriteMediumUtf16(ref byte destination, scoped ref char chars, nuint length, bool wide)
        {
            nuint size = length * sizeof(char);
            destination = (byte)size;
            ref byte body = ref Unsafe.Add(ref destination, 1);
            ref byte source = ref Unsafe.As<char, byte>(ref chars);
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated)
            {
                if (wide || length > 32)
                {
                    nuint tail = size - 64;
                    Unsafe.CopyBlockUnaligned(ref body, ref source, 64);
                    Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref body, tail), ref Unsafe.Add(ref source, tail), 64);
                }
                else
                {
                    nuint tail = size - 32;
                    var a = Vector128.LoadUnsafe(ref source);
                    var b = Vector128.LoadUnsafe(ref source, 16);
                    var c = Vector128.LoadUnsafe(ref source, tail);
                    var d = Vector128.LoadUnsafe(ref source, tail + 16);
                    a.StoreUnsafe(ref body);
                    b.StoreUnsafe(ref body, 16);
                    c.StoreUnsafe(ref body, tail);
                    d.StoreUnsafe(ref body, tail + 16);
                }

                return size + 1;
            }
#endif
            NinoUnsafe.Copy(ref body, ref source, (uint)size);
            return size + 1;
        }

        /// <summary>Marker of a header of three bytes: a <c>ushort</c> from 0x80 to 0xFFFF follows.</summary>
        public const byte Header16 = 0x80;

        /// <summary>Marker of a header of five bytes: a <c>uint</c> from 0x10000 up follows.</summary>
        public const byte Header32 = 0x81;

        /// <summary>The bytes the header <paramref name="value"/> takes: 1, 3 or 5.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int HeaderSize(uint value) => value < 0x80 ? 1 : value <= ushort.MaxValue ? 3 : 5;

        /// <summary>
        /// Writes <paramref name="value"/> as a header at <paramref name="destination"/> (room for 5 bytes) and
        /// returns the bytes it took: the value itself below 0x80, else a marker and the value as a <c>ushort</c> or
        /// a <c>uint</c>, the shortest that holds it.
        /// </summary>
        public static int WriteHeader(ref byte destination, uint value)
        {
            if (value < 0x80)
            {
                destination = (byte)value;
                return 1;
            }

            if (value <= ushort.MaxValue)
            {
                destination = Header16;
                NinoUnsafe.Write(ref Unsafe.Add(ref destination, 1), (ushort)value);
                return 3;
            }

            destination = Header32;
            NinoUnsafe.Write(ref Unsafe.Add(ref destination, 1), value);
            return 5;
        }

        /// <summary>
        /// Reads the string header at <paramref name="source"/> (<paramref name="available"/> bytes, at least one):
        /// returns the header in the low 32 bits and the bytes it takes in the high ones. Inline for a header of one
        /// byte (strings of up to 63 chars); the others out of line.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong ReadHeader(ref byte source, int available)
        {
            uint first = source;
            return first < 0x80 ? first | (1ul << 32) : ReadLongHeader(ref source, available);
        }

        /// <summary>
        /// <see cref="ReadHeader"/> with a header of three bytes (strings of up to 32,767 chars) inline too, for a
        /// reader of long text that is not itself inlined into a larger read (<c>StringBuilder</c>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong ReadHeaderWide(ref byte source, int available)
        {
            uint first = source;
            if (first < 0x80)
                return first | (1ul << 32);
            if (first == Header16 && available >= 3)
            {
                uint value = NinoUnsafe.Read<ushort>(ref Unsafe.Add(ref source, 1));
                if (value >= 0x80)
                    return value | (3ul << 32);
            }

            return ReadLongHeader(ref source, available);
        }

        /// <summary>
        /// <see cref="WriteHeader"/> out of line, for a header of five bytes (strings of 32,768 chars or more, whose
        /// copy takes far longer than the call).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteLongHeader(ref byte destination, uint value) => WriteHeader(ref destination, value);

        /// <summary>
        /// A header of three or five bytes (a first byte of 0x80 or above): as <see cref="ReadHeader"/>. Rejects
        /// another first byte, a header cut by the end of the data and one that a shorter form holds (not minimal).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ulong ReadLongHeader(ref byte source, int available)
        {
            uint first = source;
            if (first == Header16)
            {
                if (available < 3)
                    NinoThrow.EndOfData();
                uint value = NinoUnsafe.Read<ushort>(ref Unsafe.Add(ref source, 1));
                if (value < 0x80)
                    NinoThrow.InvalidData("string header not minimal.");
                return value | (3ul << 32);
            }

            if (first != Header32)
                NinoThrow.InvalidData("string header out of range.");
            if (available < 5)
                NinoThrow.EndOfData();
            uint wide = NinoUnsafe.Read<uint>(ref Unsafe.Add(ref source, 1));
            if (wide <= ushort.MaxValue)
                NinoThrow.InvalidData("string header not minimal.");
            return wide | (5ul << 32);
        }

        /// <summary>
        /// Reads the string at <paramref name="source"/> (<paramref name="available"/> bytes) and returns it with
        /// the bytes it takes. Keeps <paramref name="current"/> when it holds the same chars.
        /// </summary>
        // The cursor kernels consume the result without passing the address of a size local down to the decoder.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static SizedString Read(ref byte source, int available, string current, bool share = true)
        {
            if (available <= 0)
                NinoThrow.EndOfData();
            uint header = source;
            // A one-byte header (up to 63 chars) inline, with the chars at a constant offset; longer out of line.
            // Latin-1 (an odd header of 3 to 127) is one test, as it was with the int32 header: (header - 3) rotated
            // right by one is below 63 exactly then (an even difference below 125; an odd one sets the top bit).
            uint latin1 = Half(header - 3);
            if (latin1 < 63)
            {
                uint length = latin1 + 1;
                // One bounds check: the string is only allocated after it.
                if (length >= (uint)available)
                    NinoThrow.EndOfData();
                string value = current != null && current.Length == (int)length &&
                               SameLatin1(ref Unsafe.Add(ref source, 1), current)
                    ? current
                    : NewLatin1(ref source, 1, (int)length, share);
                return new SizedString(value, 1 + (int)length);
            }

            // UTF-16: an even header of 2 to 126, the same test.
            uint units = Half(header - 2);
            if (units < 63)
            {
                uint length = units + 1;
                uint bytes = length * sizeof(char);
                if (bytes >= (uint)available)
                    NinoThrow.EndOfData();
                string value = current != null && current.Length == (int)length &&
                               SameChars(ref Unsafe.Add(ref source, 1), current)
                    ? current
                    : New(ref Unsafe.Add(ref source, 1), (int)length);
                return new SizedString(value, 1 + (int)bytes);
            }

            return ReadRest(ref source, available, current);
        }

        /// <summary>
        /// Whether the string at <paramref name="source"/> (<paramref name="available"/> bytes) is a Latin-1 string of
        /// up to 63 chars holding the chars of <paramref name="current"/> (not null), setting <paramref name="size"/>
        /// to the bytes it takes. Clears the caller's local value only after a complete, same-length short Latin-1
        /// comparison fails, so the fallback need not compare it again. Other header forms retain the value.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReuseShortLatin1(ref byte source, int available, ref string current, out int size)
        {
            uint length = (uint)current.Length;
            size = 1 + (int)length;
            // The one-byte header of a Latin-1 string of this length (odd), with its chars in the data.
            if (length - 1 < 63 && length < (uint)available && source == (byte)(length * 2 + 1))
            {
                if (SameShortLatin1(ref Unsafe.Add(ref source, 1), current))
                    return true;
                current = null;
            }
            return false;
        }

#if !NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SameShortLatin1(ref byte source, string value) => SameLatin1(ref source, value);
#endif

        /// <summary><paramref name="value"/> rotated right by one bit: its half, its low bit moved to the top.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Half(uint value) => (value >> 1) | (value << 31);

        /// <summary>Reads null, the empty string or a header of three or five bytes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static SizedString ReadRest(ref byte source, int available, string current)
        {
            uint header = source;
            if (header < 2)
                return new SizedString(header == NullHeader ? null : string.Empty, 1);

            // Returned in registers (no out: its address would keep a local in memory in the caller).
            return ReadLong(ref source, available, current);
        }

        /// <summary>Reads a string with a header of three or five bytes.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SizedString ReadLong(ref byte source, int available, string current)
        {
            // Three bytes (64 to 32,767 chars: descriptions, paths, short documents) here, without a second call.
            if (source == Header16 && available >= 3)
            {
                uint wide = NinoUnsafe.Read<ushort>(ref Unsafe.Add(ref source, 1));
                if (wide < 0x80)
                    NinoThrow.InvalidData("string header not minimal.");
                string three = Body(ref Unsafe.Add(ref source, 3), available - 3, wide, 3, current,
                    out int threeSize);
                return new SizedString(three, threeSize);
            }

            ulong read = ReadLongHeader(ref source, available);
            int start = (int)(read >> 32);
            string value = Body(ref Unsafe.Add(ref source, start), available - start, (uint)read, start, current,
                out int size);
            return new SizedString(value, size);
        }

        /// <summary>
        /// The string whose <paramref name="header"/> takes <paramref name="start"/> bytes, its chars at
        /// <paramref name="chars"/> (<paramref name="available"/> bytes).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string Body(ref byte chars, int available, uint header, int start, string current,
            out int size)
        {
            if (header >= 2)
            {
                uint length = header >> 1;
                if ((header & 1) != 0)
                {
                    // One bounds check: the string is only allocated after it.
                    if (length > (uint)available)
                        NinoThrow.EndOfData();
                    size = start + (int)length;
                    return current != null && current.Length == (int)length && SameLongLatin1(ref chars, current)
                        ? current
                        : NewLatin1(ref chars, 0, (int)length);
                }

                ulong bytes = (ulong)length * sizeof(char);
                if (bytes > (uint)available)
                    NinoThrow.EndOfData();
                size = start + (int)bytes;
                return current != null && current.Length == (int)length && SameChars(ref chars, current)
                    ? current
                    : New(ref chars, (int)length);
            }

            size = start;
            return header == NullHeader ? null : string.Empty;
        }

        /// <summary>
        /// A new string of <paramref name="length"/> chars to fill in (length &gt; 0): freshly allocated and not yet
        /// published, so it is written in place.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static string Allocate(int length)
        {
#if NET8_0_OR_GREATER
            if (Allocator.Kind != 0)
                return Allocator.Kind == 2 ? Allocator.Alloc(null, length) : Allocator.AllocInt(null, length);
#endif
            return new string('\0', length);
        }

        /// <summary>
        /// A new string of the <paramref name="length"/> UTF-16 chars at <paramref name="chars"/> (length &gt; 0). Out
        /// of line, as when it was too large to inline: inlined into the decoder, this rare path used up the
        /// inlining budget of the method reading a Latin-1 string, which then called the reader's own helpers
        /// (Reader.Skip) instead of inlining them.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static unsafe string New(ref byte chars, int length)
        {
#if NET8_0_OR_GREATER
            // The string constructor allocates and then calls Memmove, which is most of the time of a short string.
            // Allocated by the runtime's own FastAllocateString and filled with an inline copy: a string of 3 to 12
            // chars 25% faster (12 to 14 ns against 16 to 19).
            if (Allocator.Kind != 0)
            {
                string value = Allocate(length);
                ref byte destination = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(value.AsSpan()));
                uint size = (uint)length * sizeof(char);
                NinoUnsafe.Copy(ref destination, ref chars, size);
                return value;
            }
#endif
            return new string(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<byte, char>(ref chars), length));
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// <c>string.FastAllocateString</c>, which takes an <c>nint</c> on .NET 10 and an <c>int</c> on .NET 8 (this
        /// build runs on both). Each is tried once; the string constructor is used when neither is found.
        /// </summary>
        private static class Allocator
        {
            /// <summary>2: the nint overload, 1: the int one, 0: none. Read-only after startup, a constant to Tier1.</summary>
            public static readonly int Kind = Probe();

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "FastAllocateString")]
            public static extern string Alloc(string type, nint length);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "FastAllocateString")]
            public static extern string AllocInt(string type, int length);

            private static int Probe()
            {
                try
                {
                    if (Alloc(null, 1)?.Length == 1)
                        return 2;
                }
                catch (MissingMethodException)
                {
                }

                try
                {
                    if (AllocInt(null, 1)?.Length == 1)
                        return 1;
                }
                catch (MissingMethodException)
                {
                }

                return 0;
            }
        }
#endif
    }

    /// <summary>A string read out of line and the bytes it took: returned in registers, where an out parameter would
    /// keep the caller's local in memory.</summary>
    internal readonly struct SizedString
    {
        public readonly string Value;
        public readonly int Size;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public SizedString(string value, int size)
        {
            Value = value;
            Size = size;
        }
    }
}
