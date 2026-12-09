using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

public enum GoldenKind : byte
{
    None,
    First,
    Second
}

[NinoType(format: NinoFormat.VersionTolerant)]
public struct GoldenPoint
{
    public int X;
    public int Y;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public abstract class GoldenShape
{
    public string Name;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class GoldenCircle : GoldenShape
{
    public float Radius;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class GoldenRect : GoldenShape
{
    public GoldenPoint Min;
    public GoldenPoint Max;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class GoldenData
{
    public bool Flag;
    public byte B;
    public short S;
    public int I;
    public long L;
    public double D;
    public decimal M;
    public char C;
    public GoldenKind Kind;
    public int? NullableSet;
    public int? NullableNull;
    public NinoNullable<int> PackedSet;
    public NinoNullable<int> PackedNull;
    public string Ascii;
    public string Latin1;
    public string Utf16;
    [NinoUtf8] public string Utf8;
    public string NullString;
    public int[] Ints;
    public List<string> Strings;
    public Dictionary<int, string> Map;
    public int[,] Grid;
    public (int, string) Tuple;
    public KeyValuePair<string, int> Pair;
    public List<GoldenShape> Shapes;
    public GoldenShape NullShape;
    public object Boxed;
}

/// <summary>
/// Pins the wire format. Every Nino.Core build (netstandard2.1, net8.0, net10.0) must produce and
/// read exactly these bytes; CI runs this suite against each of them.
/// </summary>
[TestClass]
public class GoldenBytesTests
{
    private static GoldenData Create() => new()
    {
        Flag = true,
        B = 0xAB,
        S = -2,
        I = 0x12345678,
        L = long.MinValue,
        D = 1.5,
        M = 12.34m,
        C = '中',
        Kind = GoldenKind.Second,
        NullableSet = 7,
        NullableNull = null,
        PackedSet = 5,
        PackedNull = default,
        Ascii = "Nino",
        Latin1 = "Café",
        Utf16 = "中文",
        Utf8 = "ニノ😀",
        NullString = null,
        Ints = new[] { 1, 2, 3 },
        Strings = new List<string> { "a", null, "" },
        Map = new Dictionary<int, string> { { 1, "x" }, { 2, "y" } },
        Grid = new[,] { { 1, 2, 3 }, { 4, 5, 6 } },
        Tuple = (9, "t"),
        Pair = new KeyValuePair<string, int>("k", 5),
        Shapes = new List<GoldenShape>
        {
            new GoldenCircle { Name = "c", Radius = 2f },
            new GoldenRect { Name = "r", Min = new GoldenPoint { X = 1, Y = 2 }, Max = new GoldenPoint { X = 3, Y = 4 } },
            null
        },
        NullShape = null,
        Boxed = new GoldenPoint { X = 5, Y = 6 },
    };

    // Generated once and checked in; regenerate only for an intentional format change (last: string headers are
    // one byte up to 0x7F, else 0x80 and a ushort or 0x81 and a uint; 0 null, 2 * length + 1 Latin-1, 2 * length
    // UTF-16, and a [NinoUtf8] string's counts too; before
    // that, a string of Latin-1 chars is written one byte per char, under the header ~length; before that, a [NinoUtf8] string carries its
    // byte count after its char count; before that, a version-tolerant object carries one length for its
    // whole body instead of one per inheritance level; GoldenCircle and GoldenRect are
    // tolerant).
    private const string Expected =
        "01F700000001ABFEFF785634120000000000000080000000000000F83F0000020000000000D2040000000000002D4E0201070000000001050000000000000000094E696E6F09436166E9042D4E8765050AE3838BE3838EF09F988000030000000100000002000000030000000300000003610001020000000100000003780200000003790200000003000000010000000200000003000000040000000500000006000000090000000374036B050000000300000099034A68060000000363000000409B0A31BF1A000000037208000000010000000200000008000000030000000400000000000000000000001F0A15F5080000000500000006000000";

#if NET8_0_OR_GREATER
    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes);
#else
    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "");
#endif

    [TestMethod]
    public void SerializedBytesMatchGolden()
    {
        var bytes = NinoSerializer.Serialize(Create());
        Console.WriteLine(Hex(bytes));
        Assert.AreEqual(Expected, Hex(bytes));
    }

    [TestMethod]
    public void GoldenBytesDeserialize()
    {
        var bytes = new byte[Expected.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(Expected.Substring(i * 2, 2), 16);

        var expected = Create();
        var value = NinoDeserializer.Deserialize<GoldenData>(bytes);
        Assert.AreEqual(expected.Flag, value.Flag);
        Assert.AreEqual(expected.B, value.B);
        Assert.AreEqual(expected.S, value.S);
        Assert.AreEqual(expected.I, value.I);
        Assert.AreEqual(expected.L, value.L);
        Assert.AreEqual(expected.D, value.D);
        Assert.AreEqual(expected.M, value.M);
        Assert.AreEqual(expected.C, value.C);
        Assert.AreEqual(expected.Kind, value.Kind);
        Assert.AreEqual(expected.NullableSet, value.NullableSet);
        Assert.IsNull(value.NullableNull);
        Assert.AreEqual(expected.PackedSet, value.PackedSet);
        Assert.AreEqual(expected.PackedNull, value.PackedNull);
        Assert.AreEqual(expected.Ascii, value.Ascii);
        Assert.AreEqual(expected.Latin1, value.Latin1);
        Assert.AreEqual(expected.Utf16, value.Utf16);
        Assert.AreEqual(expected.Utf8, value.Utf8);
        Assert.IsNull(value.NullString);
        CollectionAssert.AreEqual(expected.Ints, value.Ints);
        CollectionAssert.AreEqual(expected.Strings, value.Strings);
        CollectionAssert.AreEquivalent(expected.Map, value.Map);
        CollectionAssert.AreEqual(expected.Grid, value.Grid);
        Assert.AreEqual(expected.Tuple, value.Tuple);
        Assert.AreEqual(expected.Pair, value.Pair);
        Assert.AreEqual(3, value.Shapes.Count);
        Assert.AreEqual(2f, ((GoldenCircle)value.Shapes[0]).Radius);
        Assert.AreEqual("c", value.Shapes[0].Name);
        var rect = (GoldenRect)value.Shapes[1];
        Assert.AreEqual("r", rect.Name);
        Assert.AreEqual(4, rect.Max.Y);
        Assert.IsNull(value.Shapes[2]);
        Assert.IsNull(value.NullShape);
        Assert.AreEqual(expected.Boxed, value.Boxed);
    }
}
