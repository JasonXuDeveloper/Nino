using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;

namespace Nino.UnitTests;

/// <summary>
/// UTF-8 strings are a char (UTF-16 code unit) count plus one (0 = null, 1 = empty, nothing follows either), then a
/// byte count, both as string headers, and exactly that many UTF-8 bytes. Valid counts satisfy
/// <c>chars &lt;= bytes &lt;= 3 * chars</c>. Malformed data throws and is never read past its byte count.
/// </summary>
[TestClass]
public class Utf8WireTests
{
    private static byte[] V(ulong value) => StringEncodingTests.Header(value);

    private static readonly byte[] Null = { 0 }, Empty = { 1 };

    /// <summary>A string with explicit counts: char count (plus one), byte count, then the bytes.</summary>
    private static byte[] Wire(long chars, long bytes, params byte[] payload) =>
        V((ulong)(chars + 1)).Concat(V((ulong)bytes)).Concat(payload).ToArray();

    /// <summary>A string whose byte count is the payload's length.</summary>
    private static byte[] Wire(int chars, byte[] payload) => Wire(chars, payload.Length, payload);

    private static string Read(byte[] data, out int position)
    {
        var reader = new Reader(data);
        var value = reader.ReadUtf8();
        position = reader.Position;
        return value;
    }

    private static void Throws(byte[] data)
    {
        Assert.ThrowsExactly<NinoDataException>(() => Read(data, out _), BitConverter.ToString(data));
    }

    /// <summary>Writes <paramref name="value"/> into <paramref name="room"/> bytes; returns how many it took.</summary>
    private static int WriteAt(ref byte destination, int room, string value) =>
        room - Writer.WriteUtf8(ref destination, room, value, 0, null).Length;

    private static byte[] Write(string value)
    {
        using var buffer = new NinoArrayBufferWriter();
        var writer = new Writer(buffer);
        writer.WriteUtf8(value);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    [TestMethod]
    public void Layout()
    {
        // ASCII (bytes == chars), 2-byte, 3-byte (bytes == 3 * chars), surrogate pairs (4 bytes for 2 chars), mixed,
        // and strings past the short-string cutoff.
        foreach (var s in new[] { "a", "héllo", "ニノ", "😀", "a😀b", new string('x', 5000) + "é", new string('ニ', 2000) })
            CollectionAssert.AreEqual(Wire(s.Length, Encoding.UTF8.GetBytes(s)), Write(s), s);

        // The documented example.
        CollectionAssert.AreEqual(
            new byte[] { 4, 6, 0xC3, 0xA9, 0xF0, 0x9F, 0x98, 0x80 }, Write("é😀"));

        // Null and empty: the char count alone.
        CollectionAssert.AreEqual(Null, Write(null));
        CollectionAssert.AreEqual(Empty, Write(""));

        // Around the counts' byte widths: the byte count a byte longer than the char count's (the bytes moved up)
        // and as long.
        foreach (int length in new[] { 42, 43, 63, 64, 126, 127, 128, 10922, 10923, 21845, 21846, 32767, 32768, 65535, 65536 })
        {
            foreach (var s in new[] { new string('a', length), new string('ニ', length), new string('é', length),
                         "😀" + new string('a', length) })
                CollectionAssert.AreEqual(Wire(s.Length, Encoding.UTF8.GetBytes(s)), Write(s), s);
        }

        // An unpaired surrogate is U+FFFD: one char, three bytes.
        CollectionAssert.AreEqual(Wire(3, 5, 0x61, 0xEF, 0xBF, 0xBD, 0x62), Write("a\ud800b"));
        Assert.AreEqual("a�b", Read(Write("a\ud800b"), out _));

        // Both the consumed char count and the written byte count matter when replacing after a non-ASCII prefix.
        string malformed = new string('é', 3000) + "\ud800😀\udc00x";
        CollectionAssert.AreEqual(Wire(malformed.Length, Encoding.UTF8.GetBytes(malformed)), Write(malformed));
    }

    [TestMethod]
    public void WritesMixedVectorShapesAndSurrogateBoundaries()
    {
        var digits = new[] { 'x', '\u07ff', '\u0800' };
        for (int pattern = 0; pattern < 81; pattern++)
        {
            var chars = new char[19];
            int shape = pattern;
            for (int i = 0; i < 4; i++, shape /= 3)
                chars[i] = digits[shape % 3];
            chars.AsSpan(0, 4).CopyTo(chars.AsSpan(4));
            chars.AsSpan(4, 4).Reverse();
            chars.AsSpan(0, 8).CopyTo(chars.AsSpan(8));
            chars[16] = '\ud800';
            chars[17] = '\ud800';
            chars[18] = '\udc00';
            string shortValue = new(chars);
            foreach (string value in new[] { shortValue, new string('界', 8) + shortValue + new string('é', 12) })
                CollectionAssert.AreEqual(Wire(value.Length, Encoding.UTF8.GetBytes(value)), Write(value));
        }

        foreach (int offset in new[] { 0, 7, 8, 15, 16, 31, 32 })
        foreach (string surrogate in new[] { "\ud800", "\udc00", "\ud800\udc00", "\ud800\ud800\udc00" })
        {
            string value = new string('界', offset) + surrogate + new string('界', 79);
            CollectionAssert.AreEqual(Wire(value.Length, Encoding.UTF8.GetBytes(value)), Write(value));
        }
    }

#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
    [TestMethod]
    [DoNotParallelize]
    public void EncoderReadsAndWritesAtThePageEnd()
    {
        if (!NinoSimd.HasThreeByteUtf8)
            return;

        foreach (int length in new[] { 8, 15, 16, 31, 32, 39, 64, 127, 128 })
        foreach (string value in new[] { new string('界', length), "é界" + new string('界', length - 2) })
        {
            var output = new byte[3 * value.Length];
            var bytes = MemoryMarshal.AsBytes(value.AsSpan());
            var guarded = GuardedMemory.AtEnd(bytes);
            if (guarded.IsEmpty)
                return;
            var chars = MemoryMarshal.Cast<byte, char>(guarded);
            CheckEncoder(chars, output, value);
            output.AsSpan().Fill(0xCC);
            CheckEncoder(value.AsSpan(), GuardedMemory.AtEnd(output), value);
        }
    }

    private static void CheckEncoder(ReadOnlySpan<char> input, Span<byte> output, string value)
    {
        int written = NinoSimd.EncodeUtf8(ref MemoryMarshal.GetReference(input), input.Length,
            ref MemoryMarshal.GetReference(output));
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(value), output.Slice(0, written).ToArray());
    }
#endif

    [TestMethod]
    public void WritesMatchCountFirstBytesAtHeaderBoundaries()
    {
        int[] lengths =
        {
            42, 43, 44, 126, 127, 128, 511, 512, 513, 1000, 1024, 1025, 2047, 2048,
            21845, 21846, 32768, 32769, 65534, 65535, 65536, 100000
        };
        foreach (int length in lengths)
        foreach (char character in new[] { 'a', 'é', 'ニ', '\ud800' })
        {
            string value = new string(character, length - 1) + 'a';
            byte[] payload = Encoding.UTF8.GetBytes(value);
            byte[] expected = Wire(length, Encoding.UTF8.GetByteCount(value), payload);
            string testCase = $"length {length}, U+{(int)character:X4}";
            CollectionAssert.AreEqual(expected, Write(value), testCase);

            var buffer = new byte[Writer.Utf8MaxSize(value)];
            int written = WriteAt(ref buffer[0], buffer.Length, value);
            CollectionAssert.AreEqual(expected, buffer.AsSpan(0, written).ToArray(), testCase);
        }
    }

    [TestMethod]
    public void WideAsciiGroupsPreserveSuffixesAndReservationBounds()
    {
        const byte sentinel = 0xCC;
        foreach (var (at, total) in new[] { (63, 1000), (128, 1000), (999, 1000), (63, 65610), (64, 65610),
                     (65599, 65610), (65600, 65610) })
        foreach (string suffix in new[] { "é", "😀", "é\ud800x\udc00" })
        {
            string value = new string('x', at) + suffix + new string('y', total - at);
            byte[] expected = Wire(value.Length, Encoding.UTF8.GetBytes(value));
            CollectionAssert.AreEqual(expected, Write(value));

            int capacity = Writer.Utf8MaxSize(value);
            byte[] storage = new byte[capacity + 2];
            storage[0] = storage[^1] = sentinel;
            int written = WriteAt(ref storage[1], capacity, value);
            CollectionAssert.AreEqual(expected, storage.AsSpan(1, written).ToArray());
            Assert.AreEqual(sentinel, storage[0]);
            Assert.AreEqual(sentinel, storage[^1]);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void EqualCountsValidateEveryByteAtVectorBoundaries()
    {
        foreach (int length in Enumerable.Range(1, 145).Concat(new[] { 255, 256, 257, 511, 512, 513 }))
        {
            string expected = new string(Enumerable.Range(0, length).Select(i => (char)(i % 95 + 32)).ToArray());
            byte[] data = Wire(length, Encoding.ASCII.GetBytes(expected));
            ReadOnlySpan<byte> input = data;
#if NET8_0_OR_GREATER
            var guarded = GuardedMemory.AtEnd(data);
            if (!guarded.IsEmpty)
                input = guarded;
#endif
            var reader = new Reader(input);
            Assert.AreEqual(expected, reader.ReadUtf8());
            Assert.AreEqual(data.Length, reader.Position);

            int start = data.Length - length;
            for (int i = start; i < data.Length; i++)
            {
                byte ascii = data[i];
                data[i] = 0x80;
                Throws(data);
                data[i] = ascii;
            }
        }
    }

    [TestMethod]
    public void RoundTripsAtTheCountBounds()
    {
        foreach (var s in new[] { "a", "é", "ニ", "😀", "ニノ😀", "\0", "a\0b", new string('a', 1024), new string('ニ', 1025) })
        {
            var data = Write(s);
            StringEncodingTests.Header(data, 0, out int at);
            int bytes = (int)StringEncodingTests.Header(data, at, out _);
            Assert.IsTrue(s.Length <= bytes && bytes <= 3 * s.Length, s);
            Assert.AreEqual(s, Read(data, out int position));
            Assert.AreEqual(data.Length, position);
        }
    }

    [TestMethod]
    public void NullAndEmptyAtTheEndOfTheData()
    {
        // The char count alone, whatever follows.
        Assert.IsNull(Read(Null, out int position));
        Assert.AreEqual(1, position);
        Assert.AreEqual("", Read(Empty, out position));
        Assert.AreEqual(1, position);
        foreach (int extra in new[] { 1, 2, 3, 4 })
        {
            Assert.IsNull(Read(Null.Concat(new byte[extra]).ToArray(), out position));
            Assert.AreEqual(1, position);
            Assert.AreEqual("", Read(Empty.Concat(Enumerable.Repeat((byte)0xFF, extra)).ToArray(), out position));
            Assert.AreEqual(1, position);
        }
    }

    [TestMethod]
    public void EndsAtItsByteCountWhateverFollows()
    {
        // The bytes after the string (an int -1, an invalid UTF-8 byte, continuation bytes, a lead byte, ASCII) are
        // not decoded.
        foreach (var tail in new[]
                 {
                     new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, new byte[] { 0x80 }, new byte[] { 0xA9 }, new byte[] { 0xE3 },
                     new byte[] { 0x41 }, new byte[] { 0x9F, 0x98, 0x80 },
                 })
        foreach (var s in new[] { "a", "é", "ニノ😀", "😀", "abcdefghijklmnopqrstuvwxyz0123456789" })
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            var data = Wire(s.Length, bytes.Length, bytes.Concat(tail).ToArray());
            Assert.AreEqual(s, Read(data, out int position));
            Assert.AreEqual(2 + bytes.Length, position);
        }
    }

    [TestMethod]
    public void ShortAsciiTakesItsOwnPathWithTheSameBytes()
    {
        // ASCII is narrowed (up to 63 chars by code of its own, both counts one byte) and widened by Nino's own code, not
        // by the runtime's transcoder: the bytes and the checks are the transcoder's, at every length around the bounds
        // and with a non-ASCII char anywhere.
        for (int length = 1; length <= 70; length++)
        {
            string ascii = new string(Enumerable.Range(0, length).Select(i => (char)('!' + i % 90)).ToArray());
            CollectionAssert.AreEqual(Wire(length, Encoding.UTF8.GetBytes(ascii)), Write(ascii), ascii);
            Assert.AreEqual(ascii, Read(Write(ascii), out _));
            for (int at = 0; at < length; at += 7)
            {
                string other = ascii.Substring(0, at) + "\u00e9" + ascii.Substring(at + 1);
                CollectionAssert.AreEqual(Wire(length, Encoding.UTF8.GetBytes(other)), Write(other), other);
                Assert.AreEqual(other, Read(Write(other), out _));
                // A byte per char claimed, a byte that is not ASCII among them: invalid.
                byte[] bad = Encoding.UTF8.GetBytes(ascii);
                bad[at] = 0xC3;
                Throws(Wire(length, bad));
                bad[at] = 0x80;
                Throws(Wire(length, bad));
            }
        }

        static byte[] Write(string value)
        {
            var buffer = new NinoArrayBufferWriter();
            var writer = new Writer(buffer);
            writer.WriteUtf8(value);
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
    }

    [TestMethod]
    [DataRow("é")]
    [DataRow("ニ")]
    [DataRow("😀")]
    [DataRow("\ud800")]
    public void TheEncoderGoesOnFromTheAsciiBeforeAnotherChar(string other)
    {
        // The first groups of ASCII chars are narrowed, the rest is the encoder's: the other char at every position of
        // every length around the groups (8, 16, 32, 64 and 128 chars), alone or up to the end, where the byte count
        // takes three bytes from 128 on (43 chars can), written into exactly the space reserved, and into more, where
        // short text is narrowed first.
        const byte sentinel = 0xCC;
        for (int length = 1; length <= 140; length++)
        {
            string ascii = new string(Enumerable.Range(0, length).Select(i => (char)('!' + i % 90)).ToArray());
            for (int at = 0; at < length; at++)
            foreach (int count in new[] { 1, length - at })
            foreach (int spare in new[] { 0, 64 })
            {
                string value = ascii.Substring(0, at) + string.Concat(Enumerable.Repeat(other, count)) +
                               ascii.Substring(at + count);
                byte[] expected = Wire(value.Length, Encoding.UTF8.GetBytes(value));
                byte[] storage = new byte[Writer.Utf8MaxSize(value) + spare + 2];
                storage.AsSpan().Fill(sentinel);
                int written = WriteAt(ref storage[1], storage.Length - 2, value);
                if (!expected.AsSpan().SequenceEqual(storage.AsSpan(1, written)) || storage[0] != sentinel ||
                    storage[^1] != sentinel)
                    Assert.Fail($"{length} chars, {count} not ASCII at {at}: {BitConverter.ToString(storage)}");
            }
        }
    }

    [TestMethod]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(360)]
    public void EqualCountsRequireAscii(int length)
    {
        string ascii = new string('a', length);
        byte[] wire = Write(ascii);
        Assert.AreEqual(ascii, Read(wire, out int position));
        Assert.AreEqual(wire.Length, position);

        byte[] payload = Encoding.UTF8.GetBytes(ascii);
        payload[^2] = 0xC3;
        payload[^1] = 0xA9;
        Throws(Wire(length, payload));
        Assert.AreEqual(ascii.Substring(0, length - 2) + "é", Read(Wire(length - 1, payload), out _));
    }

    [TestMethod]
    public void ThreeByteRunsReadEveryBmpValue()
    {
        string expected = new string(Enumerable.Range(0x800, 0x10000 - 0x800)
            .Where(i => i is < 0xD800 or >= 0xE000).Select(i => (char)i).ToArray());
        byte[] wire = Wire(expected.Length, Encoding.UTF8.GetBytes(expected));
        Assert.AreEqual(expected, Read(wire, out int position));
        Assert.AreEqual(wire.Length, position);
    }

    [TestMethod]
    [DoNotParallelize]
    public void ThreeByteRunsEndAtTheCheckedPayload()
    {
        for (int length = 1; length <= 70; length++)
        {
            string expected = new string(Enumerable.Range(0, length).Select(i => (char)(0x800 + i * 443)).ToArray());
            byte[] data = Wire(length, Encoding.UTF8.GetBytes(expected));
            ReadOnlySpan<byte> input = data;
#if NET8_0_OR_GREATER
            var guarded = GuardedMemory.AtEnd(data);
            if (!guarded.IsEmpty)
                input = guarded;
#endif
            var reader = new Reader(input);
            Assert.AreEqual(expected, reader.ReadUtf8());
            Assert.AreEqual(input.Length, reader.Position);

            // Truncation leaves the original declared count intact whenever the header is present.
            for (int available = 0; available < data.Length; available++)
                Throws(data.AsSpan(0, available).ToArray());
        }
    }

    [TestMethod]
    public void ThreeByteRunsOfEveryLengthFindAnInvalidCharAnywhere()
    {
        // A lead byte of two bytes, a missing continuation, an overlong form and a surrogate, each three bytes.
        byte[][] invalid =
        {
            new byte[] { 0xC7, 0x95, 0x8C }, new byte[] { 0xE7, 0x95, 0x0C }, new byte[] { 0xE0, 0x95, 0x8C },
            new byte[] { 0xED, 0xA5, 0x8C },
        };
        for (int length = 1; length <= 70; length++)
        {
            byte[] payload = Encoding.UTF8.GetBytes(new string('界', length));
            byte[] data = Wire(length, payload);
            int start = data.Length - payload.Length;
            for (int at = start; at < data.Length; at += 3)
            {
                foreach (byte[] bytes in invalid)
                {
                    bytes.CopyTo(data, at);
                    Throws(data);
                }

                Array.Copy(payload, 0, data, at, 3);
            }

            Assert.AreEqual(new string('界', length), Read(data, out _));
        }
    }

    [TestMethod]
    public void ThreeByteRunsRejectInvalidLeadsAndContinuationsInEveryLaneAndTail()
    {
        const int length = 33;
        byte[] data = Wire(length, Encoding.UTF8.GetBytes(new string('界', length)));
        int start = data.Length - length * 3;
        for (int offset = 0; offset < length * 3; offset++)
        {
            byte original = data[start + offset];
            for (int b = 0; b <= byte.MaxValue; b++)
            {
                if (offset % 3 == 0 ? (b & 0xF0) == 0xE0 : (b & 0xC0) == 0x80)
                    continue;
                data[start + offset] = (byte)b;
                Assert.ThrowsExactly<NinoDataException>(() => Read(data, out _));
            }
            data[start + offset] = original;
        }
    }

    [TestMethod]
    public void ThreeByteRunsRejectEveryOverlongAndSurrogateTriple()
    {
        const int length = 33;
        byte[] payload = Encoding.UTF8.GetBytes(new string('界', length));
        byte[] data = Wire(length, payload);
        int start = data.Length - payload.Length;
        foreach (var (lead, middleStart) in new[] { (0xE0, 0x80), (0xED, 0xA0) })
        for (int middle = middleStart; middle < middleStart + 32; middle++)
        for (int tail = 0x80; tail <= 0xBF; tail++)
        {
            int offset = ((middle * 64 + tail) % length) * 3;
            data[start + offset] = (byte)lead;
            data[start + offset + 1] = (byte)middle;
            data[start + offset + 2] = (byte)tail;
            Assert.ThrowsExactly<NinoDataException>(() => Read(data, out _));
            Array.Copy(payload, offset, data, start + offset, 3);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void MixedRunsReadAcrossVectorBoundaries()
    {
        string[] scalars = { "z", "é", "界", "😀" };
        foreach (string a in scalars)
        foreach (string b in scalars)
        foreach (string c in scalars)
        foreach (string d in scalars)
        {
            string group = a + b + c + d;
            for (int prefix = 0; prefix < 16; prefix++)
            {
                string expected = new string('ж', 40) + new string('x', prefix) +
                                  group + group + "éz界😀" + new string('a', 24);
                byte[] data = Wire(expected.Length, Encoding.UTF8.GetBytes(expected));
                ReadOnlySpan<byte> input = data;
#if NET8_0_OR_GREATER
                var guarded = GuardedMemory.AtEnd(data);
                if (!guarded.IsEmpty)
                    input = guarded;
#endif
                var reader = new Reader(input);
                Assert.AreEqual(expected, reader.ReadUtf8());
                Assert.AreEqual(input.Length, reader.Position);
            }
        }
    }

    [TestMethod]
    public void MixedRunsMatchStrictUtf8ForEveryByteMutation()
    {
        string text = new string('ж', 34) +
                      "zé界😀\u007f\u0080\u07ff\u0800\ud7ff\ue000\uffff\U0010ffffz界é" + new string('x', 16);
        var strict = new UTF8Encoding(false, true);
        byte[] payload = strict.GetBytes(text);
        for (int at = 0; at < payload.Length; at++)
        {
            byte original = payload[at];
            for (int value = 0; value <= byte.MaxValue; value++)
            {
                payload[at] = (byte)value;
                byte[] wire = Wire(text.Length, payload);
                string decoded;
                try
                {
                    decoded = strict.GetString(payload);
                }
                catch (DecoderFallbackException)
                {
                    Throws(wire);
                    continue;
                }

                if (decoded.Length == text.Length)
                {
                    Assert.AreEqual(decoded, Read(wire, out int position));
                    Assert.AreEqual(wire.Length, position);
                }
                else
                {
                    Throws(wire);
                }
            }

            payload[at] = original;
        }
    }

    [TestMethod]
    public void MalformedDataThrows()
    {
        // Truncated counts.
        Throws(new byte[0]);
        Throws(new byte[] { 2 }); // a char count with no byte count
        Throws(new byte[] { 0x80, 0x82 }); // a char count cut
        Throws(new byte[] { 2, 0x80, 0x81 }); // a byte count cut
        Throws(new byte[] { 2, 0x81, 0x00, 0x00, 0x01 }); // a byte count cut
        Throws(Wire(1, 1)); // no bytes

        // Counts that are not minimal, start with no header's first byte, or are past their range (chars 2^31 - 1,
        // bytes 2^31 - 1).
        Throws(new byte[] { 0x80, 0x02, 0x00, 1, 0x61 });
        Throws(new byte[] { 2, 0x80, 0x01, 0x00, 0x61 });
        Throws(new byte[] { 2, 0x81, 0x01, 0x00, 0x00, 0x00, 0x61 });
        Throws(new byte[] { 0x80, 0x00, 0x00 }); // null, not minimal
        Throws(new byte[] { 0x81, 0x01, 0x00, 0x00, 0x00 }); // empty, not minimal
        Throws(new byte[] { 0x82, 0x02, 0x00, 0x00, 0x00, 1, 0x61 });
        Throws(new byte[] { 2, 0xFF, 0x01, 0x00, 0x00, 0x00, 0x61 });
        Throws(V((1ul << 31) + 1).Concat(V(1)).Concat(new byte[] { 0x61 }).ToArray());
        Throws(V(0xFFFFFFFF).Concat(V(1)).Concat(new byte[] { 0x61 }).ToArray());
        Throws(Wire(1, 1L << 31, 0x61));
        Throws(Wire(1, uint.MaxValue, 0x61));

        // Byte count out of the data.
        Throws(Wire(1, 2, 0x61));
        Throws(Wire(3, 4, 0x61, 0x62, 0x63));
        Throws(Wire(1, int.MaxValue, 0x61));

        // Counts no UTF-8 string has: chars > bytes (rejected before allocating), bytes > 3 * chars.
        Throws(Wire(2, 1, 0x61, 0x62));
        Throws(Wire(int.MaxValue, 1, 0x61));
        Throws(Wire(int.MaxValue, 8, Encoding.UTF8.GetBytes("abcdefgh")));
        Throws(Wire(1_431_655_766, 2, 0x61, 0x62)); // 3 * chars is 2 in 32 bits: not a run of three-byte chars
        Throws(Wire(1, 0));
        Throws(Wire(1, 4, 0x61, 0x61, 0x61, 0x61));
        Throws(Wire(2, 7, 0xE3, 0x83, 0x8B, 0xE3, 0x83, 0x8E, 0x61));

        // Counts in range that do not match the bytes.
        Throws(Wire(2, Encoding.UTF8.GetBytes("é"))); // fewer chars than counted
        Throws(Wire(3, Encoding.UTF8.GetBytes("ニノ"))); // fewer chars than counted
        Throws(Wire(1, Encoding.UTF8.GetBytes("ab"))); // more chars than counted
        Throws(Wire(2, Encoding.UTF8.GetBytes("abc"))); // more chars than counted
        Throws(Wire(1, 0xF0, 0x9F, 0x98, 0x80)); // a surrogate pair where one char is left (and bytes > 3 * chars)
        Throws(Wire(3, 0xF0, 0x9F, 0x98, 0x80)); // a surrogate pair is two chars, not three
        Throws(Wire(9, Encoding.UTF8.GetBytes("abcdefgh")).Concat(Encoding.UTF8.GetBytes("i")).ToArray()); // a char past the byte count

        // A sequence cut by the end of the byte count, even when the bytes after it would complete it.
        Throws(Wire(1, 1, 0xC3, 0xA9));
        Throws(Wire(1, 2, 0xE3, 0x83, 0x8B));
        Throws(Wire(2, 3, 0xF0, 0x9F, 0x98, 0x80));
        Throws(Wire(2, 2, 0x61, 0xC3, 0xA9));

        // Not UTF-8.
        Throws(Wire(1, 0xC3)); // truncated sequence
        Throws(Wire(1, 0xE3, 0x83)); // truncated sequence
        Throws(Wire(2, 0xF0, 0x9F, 0x98)); // truncated surrogate pair
        Throws(Wire(2, 0x80, 0x61)); // continuation byte first
        Throws(Wire(2, 0xFF, 0x61)); // not UTF-8
        Throws(Wire(1, 0xC0, 0x80)); // overlong
        Throws(Wire(1, 0xE0, 0x80, 0x80)); // overlong
        Throws(Wire(1, 0xED, 0xA0, 0x80)); // encoded surrogate
        Throws(Wire(2, 0xF4, 0x90, 0x80, 0x80)); // above U+10FFFF
        Throws(Wire(2, 0xC3, 0x41, 0x41)); // lead byte without its continuation
    }
}
