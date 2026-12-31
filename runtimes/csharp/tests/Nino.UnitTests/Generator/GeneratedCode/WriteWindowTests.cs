using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;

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

// Sealed classes whose body starts with a reservation, which holds their presence byte too (INinoHeadedBody): a window
// of a size known before its stores, one with a string, raw members, and one raw member in a body inlined into the loop
// over its array. A twin's first member ends the reservation, so its presence byte is written alone. HeadedRaw and
// HeadedOpen are raw members alone, behind a presence byte and a type id.

[NinoType(format: NinoFormat.Positional)]
public sealed class HeadedNode
{
    public long At;
    public List<long> Items;
    public short Small;
    public HeadedText Text;
    public HeadedLeaf[] Leaves;
    public HeadedRaw Raw;
    public HeadedOpen Open;
    public HeadedNode Next;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class HeadedText
{
    public string Text;
    public int Id;
    public int? Optional;
    public HeadedBlock Block;
    public HeadedText Next;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class HeadedBlock
{
    public int Id;
    public long At;
    public HeadedBlock Next;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class HeadedLeaf
{
    public byte Kind;
    public Dictionary<int, int> Counts;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class HeadedRaw
{
    public long At;
    public byte Kind;
}

[NinoType(format: NinoFormat.Positional)]
public class HeadedOpen
{
    public byte Kind;
    public int Id;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class HeadedNodeTwin
{
    [NinoMemberFormatter(typeof(CachedFormatter<long>))] public long At;
    public List<long> Items;
    public short Small;
    public HeadedTextTwin Text;
    public HeadedLeafTwin[] Leaves;
    public HeadedRaw Raw;
    public HeadedOpen Open;
    public HeadedNodeTwin Next;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class HeadedTextTwin
{
    [NinoMemberFormatter(typeof(CachedFormatter<string>))] public string Text;
    public int Id;
    public int? Optional;
    public HeadedBlockTwin Block;
    public HeadedTextTwin Next;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class HeadedBlockTwin
{
    [NinoMemberFormatter(typeof(CachedFormatter<int>))] public int Id;
    public long At;
    public HeadedBlockTwin Next;
}

[NinoType(format: NinoFormat.Positional)]
public sealed class HeadedLeafTwin
{
    [NinoMemberFormatter(typeof(CachedFormatter<byte>))] public byte Kind;
    public Dictionary<int, int> Counts;
}

/// <summary>
/// The windows of generated writes: every member's store is at a distance from the window's start, from where a member of
/// variable size ended, or back from the window's end. Runs of each type, and of their base, with the sequence null,
/// empty, short and long, in a buffer that is full at every byte in turn (the window, and its slow path). Of headed
/// bodies the presence byte is in the same reservation.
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

    private static HeadedNode Node(int i, int levels) => levels == 0 ? null : new()
    {
        At = ~(long)i, Items = List(i), Small = (short)-i, Next = Node(i + 1, levels - 1),
        Text = i % 6 == 5 ? null : new HeadedText
        {
            Text = Text(i), Id = i, Optional = Optional(i),
            Block = i % 3 == 1 ? null : new HeadedBlock { Id = ~i, At = i, Next = new HeadedBlock { At = -i } },
            Next = i % 4 == 2 ? null : new HeadedText { Text = Text(i + 1), Optional = Optional(i + 1) },
        },
        Leaves = i % 4 == 3 ? null : Enumerable.Range(0, i % 4 * 2).Select(x => x == 1 ? null : new HeadedLeaf
        {
            Kind = (byte)x, Counts = x == 2 ? null : Enumerable.Range(i, x).ToDictionary(static key => key, static key => -key),
        }).ToArray(),
        Raw = i % 5 == 4 ? null : new HeadedRaw { At = i, Kind = (byte)i },
        Open = i % 5 == 3 ? null : new HeadedOpen { Kind = (byte)i, Id = i },
    };

    private static HeadedNodeTwin Twin(HeadedNode v) => v == null ? null : new()
    {
        At = v.At, Items = v.Items, Small = v.Small, Text = Twin(v.Text), Raw = v.Raw, Open = v.Open, Next = Twin(v.Next),
        Leaves = v.Leaves?.Select(static x => x == null ? null : new HeadedLeafTwin { Kind = x.Kind, Counts = x.Counts }).ToArray(),
    };

    private static HeadedTextTwin Twin(HeadedText v) => v == null ? null : new()
    {
        Text = v.Text, Id = v.Id, Optional = v.Optional, Block = Twin(v.Block), Next = Twin(v.Next),
    };

    private static HeadedBlockTwin Twin(HeadedBlock v) => v == null ? null : new() { Id = v.Id, At = v.At, Next = Twin(v.Next) };

    private static bool IsHeaded<T>() => typeof(INinoHeadedBody<T>).IsAssignableFrom(FlatTests.Formatter<T>());

    [TestMethod]
    public void HeadedBodiesWriteTheirPresenceByteWithTheirFirstMembers()
    {
        Assert.IsTrue(IsHeaded<HeadedNode>() && IsHeaded<HeadedText>() && IsHeaded<HeadedBlock>() && IsHeaded<HeadedLeaf>());
        Assert.IsFalse(IsHeaded<HeadedNodeTwin>() || IsHeaded<HeadedTextTwin>() || IsHeaded<HeadedBlockTwin>() ||
                       IsHeaded<HeadedLeafTwin>());

        var nodes = Values(static i => i % 5 == 2 ? null : Node(i, 1 + i % 3));
        AssertRun(nodes, NinoSerializer.Serialize(nodes.Select(Twin).ToArray()));
        foreach (var node in nodes)
            CollectionAssert.AreEqual(NinoSerializer.Serialize(Twin(node)), NinoSerializer.Serialize(node));
    }

    [TestMethod]
    public void HeadedBodiesPastTheInlineDepthAreDeferredBehindTheirHeaders()
    {
        // NinoDepth.Inline is 128: every body of the levels around it opens at each depth below, at and past it.
        for (int levels = 120; levels <= 136; levels++)
        {
            var node = Node(levels, levels);
            byte[] data = NinoSerializer.Serialize(Twin(node));
            CollectionAssert.AreEqual(data, NinoSerializer.Serialize(node), $"{levels} levels");
            CollectionAssert.AreEqual(data, NinoSerializer.Serialize(NinoDeserializer.Deserialize<HeadedNode>(data)), $"{levels} levels read");
        }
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

    /// <summary>Arrays as long as asked for: a buffer that is full where the test wants it.</summary>
    internal sealed class ExactPool : ArrayPool<byte>
    {
        public override byte[] Rent(int minimumLength) => new byte[minimumLength];
        public override void Return(byte[] array, bool clearArray = false) { }
    }
}
