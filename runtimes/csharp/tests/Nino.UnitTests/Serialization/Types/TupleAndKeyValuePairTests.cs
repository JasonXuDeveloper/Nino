using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

[TestClass]
public class TupleAndKeyValuePairTests
{
    [TestMethod]
    public void SinglePairsMatchPerItemWrites()
    {
        var data = new Data { En = TestEnum.A, Name = "日本語", X = 1, Y = 2 };
        foreach (string text in new[] { null, "", "a", "héllo", "日本語", new string('字', 1200) })
        {
            CollectionAssert.AreEqual(
                NinoSerializer.Serialize(42).Concat(NinoSerializer.Serialize(text)).ToArray(),
                NinoSerializer.Serialize(new KeyValuePair<int, string>(42, text)));
            CollectionAssert.AreEqual(
                NinoSerializer.Serialize(text).Concat(NinoSerializer.Serialize(data)).ToArray(),
                NinoSerializer.Serialize(new KeyValuePair<string, Data>(text, data)));

            using var expected = new NinoArrayBufferWriter(0);
            var expectedWriter = new Writer(expected);
            default(Utf8StringFormatter).Serialize(text, ref expectedWriter);
            default(UnmanagedFormatter<int>).Serialize(42, ref expectedWriter);
            expectedWriter.Flush();

            using var actual = new NinoArrayBufferWriter(0);
            var actualWriter = new Writer(actual);
            default(KeyValuePairFormatter<string, int, Utf8StringFormatter, UnmanagedFormatter<int>>)
                .Serialize(new(text, 42), ref actualWriter);
            actualWriter.Flush();
            CollectionAssert.AreEqual(expected.ToArray(), actual.ToArray());
        }
    }

    [TestMethod]
    public void SingleValueTuplesMatchPerItemWritesAtEveryArity()
    {
        const string latin1 = "é";
        const string wide = "日本語";
        const int number = 42;
        var data = new Data { En = TestEnum.A, Name = wide, X = 1, Y = 2 };
        byte[] textBytes = NinoSerializer.Serialize(latin1);
        byte[] numberBytes = NinoSerializer.Serialize(number);
        byte[] wideBytes = NinoSerializer.Serialize(wide);
        byte[] flagBytes = NinoSerializer.Serialize(true);
        byte[] nullBytes = NinoSerializer.Serialize((string)null);
        byte[] emptyBytes = NinoSerializer.Serialize("");
        byte[] dataBytes = NinoSerializer.Serialize(data);

        AssertWireBytes(ValueTuple.Create(latin1), textBytes);
        AssertWireBytes((latin1, number), textBytes, numberBytes);
        AssertWireBytes((latin1, number, wide), textBytes, numberBytes, wideBytes);
        AssertWireBytes((latin1, number, wide, true), textBytes, numberBytes, wideBytes, flagBytes);
        AssertWireBytes((latin1, number, wide, true, (string)null),
            textBytes, numberBytes, wideBytes, flagBytes, nullBytes);
        AssertWireBytes((latin1, number, wide, true, (string)null, ""),
            textBytes, numberBytes, wideBytes, flagBytes, nullBytes, emptyBytes);
        AssertWireBytes((latin1, number, wide, true, (string)null, "", number),
            textBytes, numberBytes, wideBytes, flagBytes, nullBytes, emptyBytes, numberBytes);
        AssertWireBytes((latin1, number, wide, true, (string)null, "", number, number),
            textBytes, numberBytes, wideBytes, flagBytes, nullBytes, emptyBytes, numberBytes, numberBytes);

        AssertWireBytes((latin1, number, data), textBytes, numberBytes, dataBytes);
        AssertWireBytes((latin1, number, wide, true, (string)null, "", number, data),
            textBytes, numberBytes, wideBytes, flagBytes, nullBytes, emptyBytes, numberBytes, dataBytes);
    }

    private static void AssertWireBytes<T>(T value, params byte[][] items) =>
        CollectionAssert.AreEqual(items.SelectMany(bytes => bytes).ToArray(), NinoSerializer.Serialize(value));

    [TestMethod]
    public void TestTuple()
    {
        Tuple<int, string> tuple = new(1, "Test");
        byte[] bytes = NinoSerializer.Serialize(tuple);
        Assert.IsNotNull(bytes);

        Tuple<int, string> result = NinoDeserializer.Deserialize<Tuple<int, string>>(bytes);
        Assert.AreEqual(tuple.Item1, result.Item1);
        Assert.AreEqual(tuple.Item2, result.Item2);

        Tuple<int, int> tuple2 = new(1, 2);
        bytes = NinoSerializer.Serialize(tuple2);
        Assert.IsNotNull(bytes);

        Tuple<int, int> result2 = NinoDeserializer.Deserialize<Tuple<int, int>>(bytes);
        Assert.AreEqual(tuple2.Item1, result2.Item1);
        Assert.AreEqual(tuple2.Item2, result2.Item2);

        Tuple<string, Tuple<int, string>> tuple3 =
            new("Test", new Tuple<int, string>(1, "Test"));
        bytes = NinoSerializer.Serialize(tuple3);
        Assert.IsNotNull(bytes);

        Tuple<string, Tuple<int, string>> result3 =
            NinoDeserializer.Deserialize<Tuple<string, Tuple<int, string>>>(bytes);
        Assert.AreEqual(tuple3.Item1, result3.Item1);
        Assert.AreEqual(tuple3.Item2.Item1, result3.Item2.Item1);
        Assert.AreEqual(tuple3.Item2.Item2, result3.Item2.Item2);

        Tuple<Data, Tuple<int, int>> tuple4 = new(new Data()
        {
            En = TestEnum.A,
            Name = "Test",
            X = 1,
            Y = 2
        }, new Tuple<int, int>(1, 2));
        bytes = NinoSerializer.Serialize(tuple4);
        Assert.IsNotNull(bytes);

        Tuple<Data, Tuple<int, int>> result4 = NinoDeserializer.Deserialize<Tuple<Data, Tuple<int, int>>>(bytes);
        Assert.AreEqual(tuple4.Item1.En, result4.Item1.En);
        Assert.AreEqual(tuple4.Item1.Name, result4.Item1.Name);
        Assert.AreEqual(tuple4.Item1.X, result4.Item1.X);
        Assert.AreEqual(tuple4.Item1.Y, result4.Item1.Y);
        Assert.AreEqual(tuple4.Item2.Item1, result4.Item2.Item1);
        Assert.AreEqual(tuple4.Item2.Item2, result4.Item2.Item2);

        List<(int a, int b)> lst1 = new()
        {
            (1, 2),
            (3, 4)
        };
        bytes = NinoSerializer.Serialize(lst1);
        Assert.IsNotNull(bytes);
        List<(int aa, int bb)> result5 = NinoDeserializer.Deserialize<List<(int aa, int bb)>>(bytes);
        Assert.AreEqual(lst1.Count, result5.Count);
        for (int i = 0; i < lst1.Count; i++)
        {
            Assert.AreEqual(lst1[i].a, result5[i].aa);
            Assert.AreEqual(lst1[i].b, result5[i].bb);
        }
    }

    [TestMethod]
    public void TestValueTuple()
    {
        ValueTuple<int, string> tuple = new(1, "Test");
        byte[] bytes = NinoSerializer.Serialize(tuple);
        Assert.IsNotNull(bytes);

        ValueTuple<int, string> result = NinoDeserializer.Deserialize<ValueTuple<int, string>>(bytes);
        Assert.AreEqual(tuple.Item1, result.Item1);
        Assert.AreEqual(tuple.Item2, result.Item2);

        ValueTuple<int, int> tuple2 = new(1, 2);
        bytes = NinoSerializer.Serialize(tuple2);
        Assert.IsNotNull(bytes);

        ValueTuple<int, int> result2 = NinoDeserializer.Deserialize<ValueTuple<int, int>>(bytes);
        Assert.AreEqual(tuple2.Item1, result2.Item1);
        Assert.AreEqual(tuple2.Item2, result2.Item2);

        ValueTuple<string, ValueTuple<int, string>> tuple3 =
            new("Test", new ValueTuple<int, string>(1, "Test"));
        bytes = NinoSerializer.Serialize(tuple3);
        Assert.IsNotNull(bytes);

        ValueTuple<string, ValueTuple<int, string>> result3 =
            NinoDeserializer.Deserialize<ValueTuple<string, ValueTuple<int, string>>>(bytes);
        Assert.AreEqual(tuple3.Item1, result3.Item1);
        Assert.AreEqual(tuple3.Item2.Item1, result3.Item2.Item1);
        Assert.AreEqual(tuple3.Item2.Item2, result3.Item2.Item2);

        ValueTuple<Data, ValueTuple<int, int>> tuple4 = new(new Data()
        {
            En = TestEnum.A,
            Name = "Test",
            X = 1,
            Y = 2
        }, new ValueTuple<int, int>(1, 2));
        bytes = NinoSerializer.Serialize(tuple4);
        Assert.IsNotNull(bytes);

        ValueTuple<Data, ValueTuple<int, int>> result4 =
            NinoDeserializer.Deserialize<ValueTuple<Data, ValueTuple<int, int>>>(bytes);
        Assert.AreEqual(tuple4.Item1.En, result4.Item1.En);
        Assert.AreEqual(tuple4.Item1.Name, result4.Item1.Name);
        Assert.AreEqual(tuple4.Item1.X, result4.Item1.X);
        Assert.AreEqual(tuple4.Item1.Y, result4.Item1.Y);
        Assert.AreEqual(tuple4.Item2.Item1, result4.Item2.Item1);
        Assert.AreEqual(tuple4.Item2.Item2, result4.Item2.Item2);

        (bool a, string b) val = (true, "1");
        bytes = NinoSerializer.Serialize(val);
        Assert.IsNotNull(bytes);

        (bool, string) result5 = NinoDeserializer.Deserialize<(bool, string)>(bytes);
        Assert.AreEqual(val.a, result5.Item1);
        Assert.AreEqual(val.b, result5.Item2);

        (bool, string) val2 = (false, "2");
        bytes = NinoSerializer.Serialize(val2);
        Assert.IsNotNull(bytes);

        (bool a, string b) = NinoDeserializer.Deserialize<(bool a, string b)>(bytes);
        Assert.AreEqual(val2.Item1, a);
        Assert.AreEqual(val2.Item2, b);
    }

    [TestMethod]
    public void TestKvp()
    {
        KeyValuePair<int, long> kvp = new(1, 1234567890);
        byte[] bytes = NinoSerializer.Serialize(kvp);
        Assert.IsNotNull(bytes);
        Console.WriteLine(string.Join(", ", bytes));

        KeyValuePair<int, long> result = NinoDeserializer.Deserialize<KeyValuePair<int, long>>(bytes);
        Assert.AreEqual(kvp.Key, result.Key);
        Assert.AreEqual(kvp.Value, result.Value);

        KeyValuePair<int, string> kvp2 = new(1, "Test");
        bytes = NinoSerializer.Serialize(kvp2);
        Assert.IsNotNull(bytes);

        KeyValuePair<int, string> result2 = NinoDeserializer.Deserialize<KeyValuePair<int, string>>(bytes);
        Assert.AreEqual(kvp2.Key, result2.Key);
        Assert.AreEqual(kvp2.Value, result2.Value);

        KeyValuePair<int, KeyValuePair<int, long>> kvp3 =
            new(1, new KeyValuePair<int, long>(2, 1234567890));
        bytes = NinoSerializer.Serialize(kvp3);
        Assert.IsNotNull(bytes);

        KeyValuePair<int, KeyValuePair<int, long>> result3 =
            NinoDeserializer.Deserialize<KeyValuePair<int, KeyValuePair<int, long>>>(bytes);
        Assert.AreEqual(kvp3.Key, result3.Key);
        Assert.AreEqual(kvp3.Value.Key, result3.Value.Key);

        KeyValuePair<string, KeyValuePair<bool, string>> kvp4 =
            new("Test111",
                new KeyValuePair<bool, string>(true, "Test"));
        bytes = NinoSerializer.Serialize(kvp4);
        Assert.IsNotNull(bytes);

        KeyValuePair<string, KeyValuePair<bool, string>> result4 =
            NinoDeserializer.Deserialize<KeyValuePair<string, KeyValuePair<bool, string>>>(bytes);
        Assert.AreEqual(kvp4.Key, result4.Key);
        Assert.AreEqual(kvp4.Value.Key, result4.Value.Key);
    }
}
