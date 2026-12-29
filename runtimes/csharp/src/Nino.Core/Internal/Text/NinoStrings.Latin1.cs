#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
#endif
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
using static Nino.Core.Internal.NinoSimd;

namespace Nino.Core.Internal
{
    // Latin-1 chars narrowed, widened, appended and compared; the vector kernels are NinoSimd.Latin1.
    internal static partial class NinoStrings
    {
        /// <summary>The bits a char has only above U+00FF: text without them is written a byte a char.</summary>
        internal const ushort NotLatin1 = 0xFF00;

        /// <summary>The bits a char has only above U+007F: UTF-8 text without them is a byte a char.</summary>
        internal const ushort NotAscii = 0xFF80;

        /// <summary>A mask of one char for four of them in a ulong.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong Four(ushort mask) => mask * 0x0001_0001_0001_0001UL;

        /// <summary>
        /// Narrows the <paramref name="n"/> chars at <paramref name="source"/> (more than <see cref="ShortLength"/>) to
        /// bytes at <paramref name="destination"/>; false (with part of them written) when one is above U+00FF.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Narrow(ref char source, ref byte destination, nuint n)
        {
#if NET8_0_OR_GREATER
            // Text that is not Latin-1 mostly shows it in its first char: no call.
            if (Vector128.IsHardwareAccelerated && n > MediumLength)
                return source <= 0xFF &&
                    NarrowLong(ref Unsafe.As<char, ushort>(ref source), ref destination, n, NotLatin1) == (int)n;
#endif
            return NarrowMedium(ref source, ref destination, n, NotLatin1, mayWiden: true);
        }

        /// <summary>The longest text written inline (most names, ids and keys): two vectors of chars, or two words
        /// where there are none.</summary>
        public static int ShortLength
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
            get => Vector128.IsHardwareAccelerated ? 16 : 7;
#else
            get => 7;
#endif
        }

        /// <summary>
        /// Narrows the <paramref name="n"/> chars at <paramref name="source"/>, a string's or an array's (up to
        /// <see cref="ShortLength"/>), to bytes at <paramref name="destination"/>, which has room for four at least
        /// (for Latin-1 <see cref="MaxSize(int)"/>); false, with nothing written, when one has a bit of
        /// <paramref name="wide"/>.
        /// </summary>
        // Inline, all chars in one test: no loop, whose end no history predicts. The arms are written out here, since
        // the JIT turns a test of a bool from one method inlined into another into a branch only one level deep.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool NarrowShort(ref char source, ref byte destination, nuint n, ushort wide)
        {
#if NET10_0_OR_GREATER
            // One path for every length (a masked load of exactly the chars, a 16-byte store into ShortSlack, which
            // only the default encoding reserves): a class writing four short strings took 1,471 bytes of code, not
            // 2,619.
            if (wide == NotLatin1 && System.Runtime.Intrinsics.X86.Avx512BW.VL.IsSupported)
            {
                var text = LoadMasked16(ref source, n);
                if ((text & Vector256.Create(wide)) != Vector256<ushort>.Zero)
                    return false;
                StoreNarrow16(ref destination, text);
                return true;
            }
#endif
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated && n >= 8)
            {
                // The first eight and the last eight.
                ref ushort chars = ref Unsafe.As<char, ushort>(ref source);
                var head = Vector128.LoadUnsafe(ref chars);
                var tail = Vector128.LoadUnsafe(ref Unsafe.Subtract(ref Unsafe.Add(ref chars, n), 8));
                if (AnyWide(head | tail, wide))
                    return false;
                var bytes = PackNarrow16(head, tail);
                NinoUnsafe.Write(ref destination, bytes.AsDouble().ToScalar());
                NinoUnsafe.Write(ref Unsafe.Subtract(ref Unsafe.Add(ref destination, n), 8),
                    bytes.AsUInt64().GetElement(1));
                return true;
            }
#endif
            // Four chars that end with the text: of fewer the load begins before it, in the length the string holds
            // there.
            ref char last = ref Unsafe.Subtract(ref Unsafe.Add(ref source, n), 4);
            if (n < 4)
            {
                // Two shifts drop what is not text, as for no char it is all 64 bits.
                ulong text = NinoUnsafe.Read<ulong>(ref Unsafe.As<char, byte>(ref last)) >> 16 >> (((int)n ^ 3) << 4);
                if ((text & Four(wide)) != 0)
                    return false;
#if NET8_0_OR_GREATER
                if (Vector128.IsHardwareAccelerated)
                    NinoUnsafe.Write(ref destination, NarrowFour(text).AsSingle().ToScalar());
                else
#endif
                    NinoUnsafe.Write(ref destination, Pack4(text));
                return true;
            }
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated)
            {
                var ends = LoadFours(ref source, ref last);
                if (AnyWide(ends, wide))
                    return false;
                var bytes = PackNarrow16(ends, ends);
                NinoUnsafe.Write(ref destination, bytes.AsSingle().ToScalar());
                NinoUnsafe.Write(ref Unsafe.Subtract(ref Unsafe.Add(ref destination, n), 4),
                    bytes.AsUInt32().GetElement(1));
                return true;
            }
#endif
            ulong start = NinoUnsafe.Read<ulong>(ref Unsafe.As<char, byte>(ref source));
            ulong rest = NinoUnsafe.Read<ulong>(ref Unsafe.As<char, byte>(ref last));
            if (((start | rest) & Four(wide)) != 0)
                return false;
            NinoUnsafe.Write(ref destination, Pack4(start));
            NinoUnsafe.Write(ref Unsafe.Subtract(ref Unsafe.Add(ref destination, n), 4), Pack4(rest));
            return true;
        }

        /// <summary>As <see cref="NarrowShort"/>, for more than <see cref="ShortLength"/> chars, with vectors up to
        /// <see cref="MediumLength"/>; part of them may be written when it returns false.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool NarrowMedium(ref char source, ref byte destination, nuint n, ushort wide, bool mayWiden)
        {
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated)
                return NinoSimd.NarrowMedium(ref Unsafe.As<char, ushort>(ref source), ref destination, n, wide, mayWiden);
#endif
            return NarrowWords(ref source, ref destination, n, wide);
        }

        // n >= 8 without vectors: four chars at a time, then the rest. Inlined into its callers.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe bool NarrowWords(ref char source, ref byte destination, nuint n, ushort wide)
        {
#if !NET8_0_OR_GREATER
            // The netstandard2.1 build (Unity, Mono): the registered kernels (NinoKernels), for long text; else
            // Vector<T> where it is fast (TextVectors). Both test for Latin-1.
            if (wide == NotLatin1)
            {
                if (n >= (uint)NinoKernelHook.MinNarrow)
                {
                    int narrowed = NinoKernelHook.TryNarrow(ref source, ref destination, (int)n);
                    if (narrowed >= 0)
                        return narrowed != 0;
                }

                if (TextVectors.CanNarrow(n))
                    return TextVectors.Narrow(ref source, ref destination, n);
            }
#endif
            nuint i = 0;
            for (; i + 4 <= n; i += 4)
            {
                ulong four = NinoUnsafe.Read<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref source, (nint)i)));
                if ((four & Four(wide)) != 0)
                    return false;
                NinoUnsafe.Write(ref Unsafe.Add(ref destination, (nint)i), Pack4(four));
            }

            for (; i < n; i++)
            {
                char c = Unsafe.Add(ref source, (nint)i);
                if ((c & wide) != 0)
                    return false;
                Unsafe.Add(ref destination, (nint)i) = (byte)c;
            }

            return true;
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// A new string of the <paramref name="length"/> chars (&gt; 0) of the UTF-8 text at <paramref name="source"/>, a
        /// byte per char: ASCII if it is UTF-8 at all, so read as Latin-1 in one pass that finds any other byte, which is
        /// invalid. Not by the runtime's transcoder, as <see cref="Writer.WriteUtf8(string)"/> says.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string NewAscii(ref byte source, int length)
        {
            if (length == 1 && source < 0x80)
                return OneChar(source);
            string value = Allocate(length);
            ref ushort destination = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value.AsSpan()));
            if (!Widen(ref source, ref destination, (uint)length, ascii: true))
                NinoThrow.InvalidData("invalid UTF-8 string.");
            return value;
        }
#endif

        /// <summary>
        /// A new string of the <paramref name="length"/> Latin-1 chars (&gt; 0) <paramref name="start"/> bytes behind
        /// <paramref name="source"/>.
        /// </summary>
        // Few values live across the allocation, for the five registers x64 keeps across a call: the address of the
        // chars is taken behind it, and longer text is allocated where it is widened, by a call that would otherwise
        // follow the allocation and keep the string on the stack for every length.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static string NewLatin1(ref byte source, int start, int length, bool share = true)
        {
            // A string of one char (a digit, a letter, a separator) is shared, as char.ToString shares those of
            // ASCII chars on .NET 8 and later: no allocation. A constant share: false leaves the branch out.
            if (share && length == 1)
                return OneChar(Unsafe.Add(ref source, start));
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated && length >= 16)
                return NewLongLatin1(ref Unsafe.Add(ref source, start), length);
#endif
            string value = Allocate(length);
            ref ushort destination = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value.AsSpan()));
            Widen(ref Unsafe.Add(ref source, start), ref destination, (uint)length);
            return value;
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string NewLongLatin1(ref byte source, int length)
        {
            string value = Allocate(length);
            WidenText(ref source, ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(value.AsSpan())),
                (uint)length, ascii: false);
            return value;
        }
#endif

        /// <summary>
        /// Fills the empty <paramref name="builder"/> with the <paramref name="length"/> Latin-1 chars at
        /// <paramref name="source"/>.
        /// </summary>
        public static unsafe void AppendLatin1(System.Text.StringBuilder builder, ref byte source, int length)
        {
            if (length == 1)
            {
                builder.Append((char)source);
                return;
            }

#if NET8_0_OR_GREATER
            if (length <= 16)
            {
                AppendShortLatin1(builder, ref source, length);
                return;
            }

            if (length <= 256)
            {
                AppendMediumLatin1(builder, ref source, length);
                return;
            }

            AppendLatin1Chunks(builder, ref source, length);
#else
            const int bufferChars = 256;
            char* buffer = stackalloc char[bufferChars];
            for (int start = 0; start < length; start += bufferChars)
            {
                int count = Math.Min(bufferChars, length - start);
                Widen(ref Unsafe.Add(ref source, start), ref *(ushort*)buffer, (uint)count);
                builder.Append(buffer, count);
            }
#endif
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AppendLatin1Chunks(System.Text.StringBuilder builder, ref byte source, int length)
        {
            // Widened straight into the builder's chunks, which Append sized (and zeroed): one pass, no copy.
            builder.Append('\0', length);
            int done = 0;
            foreach (var chunk in builder.GetChunks())
            {
                ref char destination = ref MemoryMarshal.GetReference(chunk.Span);
                Widen(ref Unsafe.Add(ref source, done), ref Unsafe.As<char, ushort>(ref destination), (uint)chunk.Length);
                done += chunk.Length;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe void AppendMediumLatin1(System.Text.StringBuilder builder, ref byte source, int length)
        {
            char* buffer = stackalloc char[length];
            Widen(ref source, ref *(ushort*)buffer, (uint)length);
            builder.Append(buffer, length);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe void AppendShortLatin1(System.Text.StringBuilder builder, ref byte source, int length)
        {
            char* buffer = stackalloc char[16];
            Widen(ref source, ref *(ushort*)buffer, (uint)length);
            builder.Append(buffer, length);
        }
#endif

        /// <summary>The string of the one Latin-1 char <paramref name="c"/>, shared.</summary>
        // Inline: out of line (a call per one-char string) SimpleClass reads were 3% slower on Neoverse-N2 (run
        // 40591340557), and TimeZoneInfo reads, which never take this branch, no faster.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string OneChar(byte c)
        {
#if NET8_0_OR_GREATER
            return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(OneChars.Table), c);
#else
            return OneChars.Table[c];
#endif
        }

        /// <summary>
        /// The strings of one Latin-1 char, indexed by the char (a class of its own, so NinoStrings has no static
        /// constructor).
        /// </summary>
        private static class OneChars
        {
            public static readonly string[] Table = Make();

            private static string[] Make()
            {
                var strings = new string[256];
                for (int c = 0; c < strings.Length; c++)
                    strings[c] = ((char)c).ToString();
                return strings;
            }
        }

        /// <summary>The low bytes of four UTF-16 chars, packed into four bytes (without vectors).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Pack4(ulong chars)
        {
            chars &= 0x00FF00FF00FF00FF;
            chars = (chars | (chars >> 8)) & 0x0000FFFF0000FFFF;
            return (uint)(chars | (chars >> 16));
        }

        /// <summary>Four bytes as four UTF-16 chars.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong Spread4(uint bytes)
        {
#if NET8_0_OR_GREATER
            // x64: one widening in place of two shifts, two masks and their 64-bit constants. On Arm64 the vector form
            // read whole objects no faster.
            if (System.Runtime.Intrinsics.X86.Sse2.IsSupported)
                return Vector128.WidenLower(Vector128.CreateScalarUnsafe(bytes).AsByte()).AsUInt64().ToScalar();
#endif
            ulong chars = bytes;
            chars = (chars | (chars << 16)) & 0x0000FFFF0000FFFF;
            return (chars | (chars << 8)) & 0x00FF00FF00FF00FF;
        }

        /// <summary>
        /// Widens the <paramref name="n"/> Latin-1 chars at <paramref name="source"/> to UTF-16 at
        /// <paramref name="destination"/>; with <paramref name="ascii"/> (a constant) false where one is not ASCII.
        /// Inline up to 15 chars (most names, ids and keys), as <see cref="Narrow"/>; longer text in
        /// <see cref="NinoSimd.WidenVector"/> or <see cref="WidenWords"/>, out of line: the loops inlined into every
        /// string read (the JIT inlines this method on its profile data even without the attribute) took the inlining
        /// budget of large generated bodies, which then left helpers such as Reader.Skip as calls.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Widen(ref byte source, ref ushort destination, nuint n, bool ascii = false)
        {
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated && n >= 8)
            {
                if (n < 16)
                    return NinoSimd.Widen8To15(ref source, ref destination, n, ascii);
                // Inline: NewAscii, its one caller, is out of line already, and a second call cost 32 chars a tenth.
                if (ascii)
                    return WidenText(ref source, ref destination, n, ascii: true);
                WidenVector(ref source, ref destination, n);
                return true;
            }
#endif
            if (n - 4 < 4)
            {
                // 4 to 7 chars: the first four and the last four.
                uint first = NinoUnsafe.Read<uint>(ref source);
                uint last = NinoUnsafe.Read<uint>(ref Unsafe.Add(ref source, (nint)(n - 4)));
                NinoUnsafe.Write(ref Unsafe.As<ushort, byte>(ref destination), Spread4(first));
                NinoUnsafe.Write(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref destination, (nint)(n - 4))),
                    Spread4(last));
                return !ascii || ((first | last) & 0x8080_8080) == 0;
            }

            // Without vectors.
            uint seen = n >= 8
                ? WidenWords(ref source, ref destination, n)
                : WidenTail(ref source, ref destination, 0, n);
            return !ascii || (seen & 0x8080_8080) == 0;
        }

        // n >= 8 without vectors: four chars at a time, then the rest. Returns their bytes or'ed (the kernels of
        // netstandard2.1, which widen no text that must be ASCII, return 0).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe uint WidenWords(ref byte source, ref ushort destination, nuint n)
        {
#if !NET8_0_OR_GREATER
            // As in NarrowWords.
            if (n >= (uint)NinoKernelHook.MinWiden && NinoKernelHook.TryWiden(ref source, ref destination, (int)n))
                return 0;

            if (TextVectors.CanWiden(n))
            {
                TextVectors.Widen(ref source, ref destination, n);
                return 0;
            }
#endif
            uint seen = 0;
            nuint i = 0;
            for (; i + 4 <= n; i += 4)
            {
                uint bytes = NinoUnsafe.Read<uint>(ref Unsafe.Add(ref source, (nint)i));
                NinoUnsafe.Write(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref destination, (nint)i)), Spread4(bytes));
                seen |= bytes;
            }

            return seen | WidenTail(ref source, ref destination, i, n);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint WidenTail(ref byte source, ref ushort destination, nuint i, nuint n)
        {
            uint seen = 0;
            for (; i < n; i++)
            {
                byte value = Unsafe.Add(ref source, (nint)i);
                Unsafe.Add(ref destination, (nint)i) = value;
                seen |= value;
            }

            return seen;
        }

        /// <summary>Whether the Latin-1 chars at <paramref name="source"/> are those of <paramref name="value"/> (as long).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool SameLatin1(ref byte source, string value)
        {
            return SameBytes(ref source, value, 0);
        }

#if !NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SameLongLatin1(ref byte source, string value) => SameLatin1(ref source, value);
#endif

        /// <summary>
        /// Whether the bytes at <paramref name="source"/> are the chars of <paramref name="value"/> (as long), all
        /// ASCII.
        /// </summary>
        public static bool SameAscii(ref byte source, string value)
        {
#if NET8_0_OR_GREATER
            return System.Text.Ascii.Equals(MemoryMarshal.CreateReadOnlySpan(ref source, value.Length), value.AsSpan());
#else
            return SameBytes(ref source, value, 0x8080_8080_8080_8080);
#endif
        }

        /// <summary>
        /// Whether the bytes at <paramref name="source"/> are the chars of <paramref name="value"/> (as long), none
        /// with a bit of <paramref name="high"/> set (0x80 in each byte: ASCII only; 0: any Latin-1). Eight at a time
        /// (SWAR): each half of eight bytes widened to four chars in a ulong by two shifts and masks, compared with
        /// the chars as two ulongs; the last eight again, overlapping, rather than one at a time. Byte by byte on a
        /// big-endian CPU and for strings under eight chars.
        /// </summary>
        internal static bool SameBytes(ref byte source, string value, ulong high)
        {
            int length = value.Length;
            ref byte chars = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(value.AsSpan()));
            if (BitConverter.IsLittleEndian && length >= 8)
            {
                int i = 0;
                while (true)
                {
                    ulong bytes = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, i));
                    ref byte at = ref Unsafe.Add(ref chars, i * 2);
                    if (((bytes & high) | (Spread4((uint)bytes) ^ Unsafe.ReadUnaligned<ulong>(ref at)) |
                         (Spread4((uint)(bytes >> 32)) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref at, 8)))) != 0)
                        return false;
                    if (i == length - 8)
                        return true;
                    i = i + 16 <= length ? i + 8 : length - 8;
                }
            }

            for (int i = 0; i < length; i++)
            {
                byte b = Unsafe.Add(ref source, i);
                if ((b & (byte)high) != 0 || b != value[i])
                    return false;
            }

            return true;
        }

        /// <summary>Whether the UTF-16 chars at <paramref name="source"/> are those of <paramref name="value"/> (as long).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe bool SameChars(ref byte source, string value)
        {
            fixed (byte* p = &source)
            {
                return new ReadOnlySpan<char>(p, value.Length).SequenceEqual(value.AsSpan());
            }
        }
    }
}
