using System;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.UnitTests.Subset.Blocks;

namespace Nino.UnitTests;

/// <summary>
/// A composite writes and reads each item through its formatter's own members and asks no formatter whether its values
/// are raw, so every raw formatter has them.
/// </summary>
[TestClass]
public class RawFormatterTests
{
    [TestMethod]
    [DataRow("Nino.Core")]
    [DataRow("Generated, Subset")]
    [DataRow("Generated, Nino.UnitTests")]
    public void RawFormattersWriteAndReadTheirValues(string code)
    {
        Type of = code switch
        {
            "Nino.Core" => typeof(NinoSerializer),
            "Generated, Subset" => typeof(BlockTuple),
            _ => typeof(RawFormatterTests),
        };
        bool own = of.Assembly == typeof(RawFormatterTests).Assembly;
        var raw = of.Assembly.GetTypes()
            .Where(t => t.IsValueType && (!own || t.Namespace == "NinoGen") &&
                        t.GetInterfaces().Any(i => i.Name == "INinoRawFormatter"))
            .ToList();
        Assert.AreNotEqual(0, raw.Count, "no raw formatters");

        foreach (var formatter in raw)
        {
            string[] members = formatter
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                            BindingFlags.DeclaredOnly)
                .Where(m => (m.GetMethodImplementationFlags() & MethodImplAttributes.AggressiveInlining) != 0)
                .Select(m => m.Name.Split('.').Last())
                .ToArray();
            CollectionAssert.IsSubsetOf(new[] { "WriteFixed", "ReadBlock" }, members, formatter.ToString());
        }
    }

    // What 4.0.0-rc.10 generated for a raw struct: an assembly of it that loads here has the marker and not the members.
    [TestMethod]
    public void AnEarlierRawFormatterIsAnItemOfAComposite()
    {
        var value = (new Point { X = 1, Y = 2 }, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1)));
        byte[] expected = Bytes<ValueTupleFormatter<Point, DateTimeOffset, UnmanagedFormatter<Point>, DateTimeOffsetFormatter>>();
        byte[] bytes = Bytes<ValueTupleFormatter<Point, DateTimeOffset, Marked, DateTimeOffsetFormatter>>();
        CollectionAssert.AreEqual(expected, bytes);

        var read = default((Point, DateTimeOffset));
        var reader = new Reader(bytes);
        default(ValueTupleFormatter<Point, DateTimeOffset, Marked, DateTimeOffsetFormatter>).Deserialize(ref reader, ref read);
        Assert.AreEqual(value, read);

        byte[] Bytes<TFormatter>() where TFormatter : struct, INinoFormatter<(Point, DateTimeOffset)>
        {
            using var buffer = new NinoArrayBufferWriter(64);
            var writer = new Writer(buffer);
            default(TFormatter).Serialize(value, ref writer);
            writer.Flush();
            return buffer.ToArray();
        }
    }

    private struct Point
    {
        public int X, Y;
    }

    private struct Marked : INinoFormatter<Point>, INinoRawFormatter
    {
        public void Serialize(Point value, ref Writer writer) => writer.WriteValue(value);
        public void Deserialize(ref Reader reader, ref Point value) => value = reader.ReadValue<Point>();
    }
}
