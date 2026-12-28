using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

// Members a generated write puts into one window (BodyEmitter.EmitBoundedRun): raw ones on both sides of a raw list or
// array, whose size is known before the stores, and with a string and a T? among them, whose is not. Each has a twin
// whose list and string go through CachedFormatter<T>, which ends a window: the same bytes, member by member.

[NinoType(format: NinoFormat.Positional)]
public abstract class WindowBase
{
    public int Id;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class WindowRow : WindowBase
{
    public long At;
    public List<long> Items;
    public short Small;
    public int Kind;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class WindowText : WindowBase
{
    public string Text;
    public long At;
    public int? Optional;
    public int[] Items;
    public byte Last;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class WindowRowTwin
{
    public int Id;
    public long At;
    [NinoMemberFormatter(typeof(CachedFormatter<List<long>>))] public List<long> Items;
    public short Small;
    public int Kind;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class WindowTextTwin
{
    public int Id;
    [NinoMemberFormatter(typeof(CachedFormatter<string>))] public string Text;
    public long At;
    [NinoMemberFormatter(typeof(CachedFormatter<int?>))] public int? Optional;
    [NinoMemberFormatter(typeof(CachedFormatter<int[]>))] public int[] Items;
    public byte Last;
}

[NinoType(format: NinoFormat.Keyed)]
public sealed class WindowRowKeyed
{
    public long At;
    public List<long> Items;
    public short Small;
    public int Kind;
}

[NinoType(format: NinoFormat.Keyed)]
public sealed class WindowRowKeyedTwin
{
    public long At;
    [NinoMemberFormatter(typeof(CachedFormatter<List<long>>))] public List<long> Items;
    public short Small;
    public int Kind;
}

[NinoType(format: NinoFormat.Keyed)]
public sealed class WindowTextKeyed
{
    public string Text;
    public long At;
    public int? Optional;
    public int[] Items;
    public byte Last;
}

[NinoType(format: NinoFormat.Keyed)]
public sealed class WindowTextKeyedTwin
{
    [NinoMemberFormatter(typeof(CachedFormatter<string>))] public string Text;
    public long At;
    [NinoMemberFormatter(typeof(CachedFormatter<int?>))] public int? Optional;
    [NinoMemberFormatter(typeof(CachedFormatter<int[]>))] public int[] Items;
    public byte Last;
}

/// <summary>
/// The windows of generated writes: every member's store is at a distance from the window's start, from where a member of
/// variable size ended, or back from the window's end. Runs of each type, and of their base, with the sequence null,
/// empty, short and long, in a buffer that is full at every byte in turn (the window, and its slow path).
/// </summary>
[TestClass]
public class WriteWindowTests
{
    private const int Count = 12;

    private static List<long> List(int i) =>
        i % 4 == 0 ? null : Enumerable.Range(0, (i % 4 - 1) * 3).Select(x => (long)x << 33 | (uint)i).ToList();

    private static int[] Array(int i) => i % 4 == 0 ? null : Enumerable.Range(i, (i % 4 - 1) * 5).ToArray();
    private static string Text(int i) => i % 3 == 0 ? null : new string(i % 2 == 0 ? '界' : 'a', i);
    private static int? Optional(int i) => i % 2 == 0 ? ~i : null;
    private static T[] Values<T>(Func<int, T> element) => Enumerable.Range(0, Count).Select(element).ToArray();

    private static WindowRow Row(int i) => new() { Id = i, At = ~(long)i, Items = List(i), Small = (short)-i, Kind = i << 20 };

    private static WindowText Texts(int i) => new()
    {
        Id = i, Text = Text(i), At = ~(long)i, Optional = Optional(i), Items = Array(i), Last = (byte)i
    };

    [TestMethod]
    public void PositionalWindowsWriteTheirTwinsBytes()
    {
        AssertRun(Values(Row), NinoSerializer.Serialize(Values(i => new WindowRowTwin
        {
            Id = i, At = ~(long)i, Items = List(i), Small = (short)-i, Kind = i << 20
        })));
        AssertRun(Values(Texts), NinoSerializer.Serialize(Values(i => new WindowTextTwin
        {
            Id = i, Text = Text(i), At = ~(long)i, Optional = Optional(i), Items = Array(i), Last = (byte)i
        })));
    }

    [TestMethod]
    public void KeyedWindowsWriteTheirTwinsBytes()
    {
        AssertRun(Values(i => new WindowRowKeyed { At = ~(long)i, Items = List(i), Small = (short)-i, Kind = i << 20 }),
            NinoSerializer.Serialize(Values(i => new WindowRowKeyedTwin
            {
                At = ~(long)i, Items = List(i), Small = (short)-i, Kind = i << 20
            })));
        AssertRun(Values(i => new WindowTextKeyed
        {
            Text = Text(i), At = ~(long)i, Optional = Optional(i), Items = Array(i), Last = (byte)i
        }), NinoSerializer.Serialize(Values(i => new WindowTextKeyedTwin
        {
            Text = Text(i), At = ~(long)i, Optional = Optional(i), Items = Array(i), Last = (byte)i
        })));
    }

    [TestMethod]
    public void SubtypeWindowsWriteEachValuesOwnBytes()
    {
        WindowBase[] values = Values(i => i % 3 == 2 ? (WindowBase)Row(i) : Texts(i));
        values[5] = null;
        var expected = new List<byte>(BitConverter.GetBytes(values.Length));
        foreach (WindowBase value in values)
            expected.AddRange(NinoSerializer.Serialize(value));
        AssertRun(values, expected.ToArray());
    }

    private static void AssertRun<T>(T[] values, byte[] expected)
    {
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(NinoDeserializer.Deserialize<T[]>(expected)));
        for (int capacity = 1; capacity <= expected.Length + 1; capacity++)
        {
            using var buffer = new NinoArrayBufferWriter(capacity, new ExactPool());
            NinoSerializer.Serialize(values, buffer);
            Assert.IsTrue(buffer.WrittenCount <= buffer.Capacity, $"{typeof(T).Name}: past the end at {capacity}");
            Assert.IsTrue(buffer.WrittenSpan.SequenceEqual(expected), $"{typeof(T).Name}, capacity {capacity}");
        }
    }

    private sealed class ExactPool : ArrayPool<byte>
    {
        public override byte[] Rent(int minimumLength) => new byte[minimumLength];
        public override void Return(byte[] array, bool clearArray = false) { }
    }
}
