using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;

namespace Nino.UnitTests;

[TestClass]
public class StringCacheTests
{
    [TestMethod]
    public void RepeatedStringsShareWithinEachRead()
    {
        const string value = "Café crème";
        var data = NinoSerializer.Serialize(new[] { value, value });
        var first = NinoDeserializer.Deserialize<string[]>(data);
        var second = NinoDeserializer.Deserialize<string[]>(data);
        string[] reused = new string[2];
        NinoDeserializer.Deserialize(data, ref reused);

        Assert.AreEqual(value, first[0]);
        Assert.AreSame(first[0], first[1]);
        Assert.AreSame(second[0], second[1]);
        Assert.AreSame(reused[0], reused[1]);
        Assert.AreNotSame(first[0], second[0]);
        Assert.AreNotSame(second[0], reused[0]);
    }

    [TestMethod]
    public void EqualHashChecksTheMiddleAndLength()
    {
        const string first = "abcdefgh-first--ijklmnop";
        const string second = "abcdefgh-second-ijklmnop";
        Assert.AreEqual(first.Length, second.Length);
        int slot = Hash(first);
        Assert.AreEqual(slot, Hash(second));

        string longer = Enumerable.Range(0, 100_000)
            .Select(i => i.ToString("D5", CultureInfo.InvariantCulture) + " with a different length")
            .First(s => Hash(s) == slot);
        var values = new[] { first, second, second, longer, longer, first, first };
        var read = NinoDeserializer.Deserialize<string[]>(NinoSerializer.Serialize(values));

        CollectionAssert.AreEqual(values, read);
        Assert.AreSame(read[1], read[2]);
        Assert.AreSame(read[3], read[4]);
        Assert.AreSame(read[5], read[6]);
        Assert.AreNotSame(read[0], read[5]);
    }

    [TestMethod]
    public void UniqueStringsDisableTheCacheForTheRestOfTheRead()
    {
        var unique = Enumerable.Range(0, 128)
            .Select(i => "unique-" + i.ToString("D3", CultureInfo.InvariantCulture)).ToArray();
        CollectionAssert.AreEqual(unique, NinoDeserializer.Deserialize<string[]>(NinoSerializer.Serialize(unique)));

        var values = unique.Take(64).Concat(new[] { "repeat-after-sample", "repeat-after-sample" }).ToArray();
        var read = NinoDeserializer.Deserialize<string[]>(NinoSerializer.Serialize(values));
        CollectionAssert.AreEqual(values, read);
        Assert.AreNotSame(read[64], read[65]);
    }

    [TestMethod]
    public void RepeatedStringsKeepTheCacheEnabledBeyondTheSample()
    {
        const string value = "repeated string";
        // The first 17 equal inputs produce 16 hits, exactly one quarter of the 64-lookups sample.
        var input = Enumerable.Repeat(value, 17)
            .Concat(Enumerable.Range(0, 47).Select(i => "unique-" + i.ToString("D3", CultureInfo.InvariantCulture)))
            .Concat(new[] { "repeat-after-sample", "repeat-after-sample" }).ToArray();
        var read = NinoDeserializer.Deserialize<string[]>(NinoSerializer.Serialize(input));

        CollectionAssert.AreEqual(input, read);
        Assert.AreSame(read[64], read[65]);
    }

    [TestMethod]
    public void NestedReadStartsANewCacheGeneration()
    {
        const string value = "nested repeated string";
        var payload = (value, new StringCacheNestedRead { Input = value }, value, value);
        var read = NinoDeserializer.Deserialize<(string, StringCacheNestedRead, string, string)>(
            NinoSerializer.Serialize(payload));

        Assert.AreSame(read.Item2.Nested[0], read.Item2.Nested[1]);
        Assert.AreNotSame(read.Item1, read.Item2.Nested[0]);
        Assert.AreNotSame(read.Item1, read.Item3);
        Assert.AreSame(read.Item3, read.Item4);
    }

    [DataRow(2)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(48)]
    [DataRow(49)]
    [TestMethod]
    public void ValidUtf8AsciiAndLatin1UseTheSameCache(int length)
    {
        var ascii = new string('a', length);
        var latin1 = new string('é', length);
        var value = new StringCacheEncodings { Latin1 = new[] { ascii, latin1 }, Utf8 = new[] { ascii, latin1 } };
        var data = NinoSerializer.Serialize(value);
        var read = NinoDeserializer.Deserialize<StringCacheEncodings>(data);

        CollectionAssert.AreEqual(value.Latin1, read.Latin1);
        CollectionAssert.AreEqual(value.Utf8, read.Utf8);
        Assert.AreEqual(length <= NinoStringCache.MaxLength, ReferenceEquals(read.Latin1[0], read.Utf8[0]));
        Assert.AreNotSame(read.Latin1[1], read.Utf8[1]);
    }

    [TestMethod]
    public void InvalidUtf8CannotHitACachedLatin1String()
    {
        const string ascii = "012345678901234567890123456789012345678901234567";
        string latin1 = ascii.Remove(23, 1).Insert(23, "é");
        var value = new StringCacheEncodings { Latin1 = new[] { latin1 }, Utf8 = new[] { ascii } };
        var data = NinoSerializer.Serialize(value);
        int body = data.AsSpan().IndexOf(Encoding.ASCII.GetBytes(ascii));
        Assert.IsTrue(body >= 0);
        data[body + 23] = 0xE9;

        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<StringCacheEncodings>(data));
    }

    private static int Hash(string value)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        return NinoStringCache.Slot(ref bytes[0], bytes.Length);
    }
}

[NinoType(format: NinoFormat.VersionTolerant)]
public partial class StringCacheEncodings
{
    public string[] Latin1;
    [NinoUtf8] public string[] Utf8;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public partial class StringCacheNestedRead
{
    public string Input;
    [NinoIgnore] public string[] Nested;

    [NinoOnDeserialized]
    internal void ReadNested() =>
        Nested = NinoDeserializer.Deserialize<string[]>(NinoSerializer.Serialize(new[] { Input, Input }));
}
