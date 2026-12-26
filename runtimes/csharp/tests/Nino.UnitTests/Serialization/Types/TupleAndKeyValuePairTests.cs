using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

[NinoType]
public class TupleHolder
{
    public Tuple<int, string> Text;
    public Tuple<int, long> Fixed;
    public Tuple<string, Guid> Missing;
    public List<Tuple<int, string>> Listed;
    public Dictionary<int, Tuple<string, Guid>> Mapped;
    public KeyValuePair<string, Tuple<int, long>> Paired;
    public (string, Tuple<int, string>) Nested;
}

[TestClass]
public class TupleAndKeyValuePairTests
{
    /// <summary>Tuples of strings and fixed items as members, elements, values and items, null ones among them.</summary>
    [TestMethod]
    public void TupleObjectsInAClass()
    {
        var id = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
        var value = new TupleHolder
        {
            Text = Tuple.Create(1, "one"), Fixed = Tuple.Create(2, 3L),
            Listed = new List<Tuple<int, string>> { Tuple.Create(4, "\u4e2d"), null, Tuple.Create(5, (string)null) },
            Mapped = new Dictionary<int, Tuple<string, Guid>> { [6] = Tuple.Create("six", id), [7] = null },
            Paired = new KeyValuePair<string, Tuple<int, long>>("p", Tuple.Create(8, 9L)),
            Nested = ("n", Tuple.Create(10, "ten")),
        };
        byte[] bytes = NinoSerializer.Serialize(value);
        var read = NinoDeserializer.Deserialize<TupleHolder>(bytes);
        for (int i = 0; i < 2; i++)
        {
            Assert.AreEqual(value.Text, read.Text);
            Assert.AreEqual(value.Fixed, read.Fixed);
            Assert.IsNull(read.Missing);
            CollectionAssert.AreEqual(value.Listed, read.Listed);
            CollectionAssert.AreEqual(value.Mapped, read.Mapped);
            Assert.AreEqual(value.Paired, read.Paired);
            Assert.AreEqual(value.Nested, read.Nested);
            // Over the instance just read.
            NinoDeserializer.Deserialize(bytes, ref read);
        }
    }

    /// <summary>
    /// Pairs with a tuple, a value tuple or a pair as the value, the key or both, in a map, a map with freed entries, an
    /// array and the collections that keep them elsewhere: a run of them is one loop over all their items, and writes
    /// what the items write one by one, null tuples among them.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(300)]
    public void PairsOfTuplesWriteTheBytesOfTheirItems(int count) => PairsOfTuples(count, cut: false);

#if NET8_0_OR_GREATER
    /// <summary>
    /// The same pairs cut after every byte, against an inaccessible page: rejected, and nothing past the cut is read.
    /// </summary>
    [TestMethod, DoNotParallelize]
    [DataRow(1)]
    [DataRow(4)]
    [DataRow(8)]
    public void PairsOfTuplesReadNothingPastTheirData(int count) => PairsOfTuples(count, cut: true);
#endif

    private static void PairsOfTuples(int count, bool cut)
    {
        void PairsOf<TKey, TValue>(Func<int, TKey> key, Func<int, TValue> value, bool linked = false)
        {
            string shape = $"{typeof(TKey)}, {typeof(TValue)}";
            var pairs = Enumerable.Range(0, count).Select(i => new KeyValuePair<TKey, TValue>(key(i), value(i))).ToArray();
#if NET8_0_OR_GREATER
            if (cut)
            {
                RejectsCuts(pairs, shape);
                return;
            }
#endif
            RoundTripsInCollections(pairs, linked, shape);
        }

        Guid Id(int i) => new(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10);
        string Text(int i) => i % 7 == 3 ? null : new string((char)('a' + i % 26), i % 40) + (i % 5 == 0 ? "\u4e2d" : "");

        Tuple<int, string> Mixed(int i) => i % 5 == 4 ? null : Tuple.Create(-i, Text(i));
        PairsOf(i => i, Mixed, linked: true);
        PairsOf(i => (long)i << 33, Mixed);
        PairsOf(i => "key " + i, Mixed);
        PairsOf(Id, Mixed);
        PairsOf(i => (i, (byte)i), Mixed);
        PairsOf(i => (i, i % 2 == 0), Mixed);
        PairsOf(i => i, i => i % 5 == 4 ? null : Tuple.Create(i, (long)-i));
        PairsOf(i => i, i => i % 5 == 4 ? null : Tuple.Create(Text(i)));
        PairsOf(i => i, i => Tuple.Create(Text(i), i % 2 == 0, Id(i)));
        PairsOf(i => i, i => Tuple.Create((byte)i, Text(i), (int?)i, i * 0.5));
        PairsOf(i => i, i => Tuple.Create((short)i, Text(i), Id(i), Text(i + 1), (long)i, (byte)i, Text(i + 2)));
        PairsOf(i => i, i => Tuple.Create(i, Text(i), i, i, Text(i + 1), i, i, Text(i + 2)));

        (int, string) Exact(int i) => (-i, Text(i));
        PairsOf(i => i, Exact, linked: true);
        PairsOf(i => (long)i << 33, Exact);
        PairsOf(i => "key " + i, Exact, linked: true);
        PairsOf(Id, Exact);
        PairsOf(i => (i, (byte)i), Exact);
        PairsOf(i => (i, i % 2 == 0), Exact);
        PairsOf(i => i, i => ValueTuple.Create(Text(i)));
        PairsOf(i => i, i => (Text(i), Text(i + 1)));
        PairsOf(i => i, i => (Text(i), i % 2 == 0));
        PairsOf(i => i, i => (Text(i), Id(i), Text(i + 1)));
        PairsOf(i => i, i => (i, Exact(i)));
        PairsOf(i => i, i => (i, Text(i), i, i, Text(i + 1), i, i, Text(i + 2)));
        PairsOf(i => i, i => new KeyValuePair<int, string>(-i, Text(i)));
        PairsOf(i => "key " + i, i => new KeyValuePair<string, Guid>(Text(i), Id(i)));

        Tuple<int, string> Key(int i) => Tuple.Create(i, Text(i));
        PairsOf(Key, i => -i);
        PairsOf(Key, i => (long)i << 33);
        PairsOf(Key, Id);
        PairsOf(Key, Text);
        PairsOf(Key, i => i % 2 == 0);
        PairsOf(Key, i => i % 3 == 0 ? (int?)null : i);
        PairsOf(Key, Mixed);
        PairsOf(i => Tuple.Create(i, (long)-i), i => -i);
        PairsOf(i => Tuple.Create(Text(i), i, Text(i + 1)), Text);

        (int, string) ExactKey(int i) => (i, Text(i));
        PairsOf(ExactKey, i => -i);
        PairsOf(ExactKey, i => (long)i << 33);
        PairsOf(ExactKey, Id);
        PairsOf(ExactKey, Text);
        PairsOf(ExactKey, i => i % 2 == 0);
        PairsOf(ExactKey, i => i % 3 == 0 ? (int?)null : i);
        PairsOf(ExactKey, Exact);
        PairsOf(i => (Text(i), i, Text(i + 1)), Text);
        PairsOf(i => (i, Text(i), i, i, Text(i + 1), i, i, Text(i + 2)), i => -i);
        PairsOf(i => new KeyValuePair<int, string>(i, Text(i)), i => -i);
    }

    private static void RoundTripsInCollections<TKey, TValue>(KeyValuePair<TKey, TValue>[] pairs, bool linked,
        string shape)
    {
        byte[] bytes = OneByOne(pairs);
        RoundTrips(pairs, bytes, shape);
        if (linked)
        {
            RoundTrips(new Queue<KeyValuePair<TKey, TValue>>(pairs), bytes, shape);
            RoundTrips(new LinkedList<KeyValuePair<TKey, TValue>>(pairs), bytes, shape);
        }

        var map = new Dictionary<TKey, TValue>(pairs);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(map), shape);
        var read = NinoDeserializer.Deserialize<Dictionary<TKey, TValue>>(bytes);
        CollectionAssert.AreEqual(pairs, read.ToArray(), shape);
        for (int i = 1; i < pairs.Length; i += 3)
            map.Remove(pairs[i].Key);
        bytes = OneByOne(map.ToArray());
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(map), shape);
        NinoDeserializer.Deserialize(bytes, ref read);
        CollectionAssert.AreEquivalent(map.ToArray(), read.ToArray(), shape);

        if (typeof(TKey).IsValueType)
            return;
        for (int i = 0; i < pairs.Length; i += 4) // null keys, which no map has
            pairs[i] = new KeyValuePair<TKey, TValue>(default, pairs[i].Value);
        RoundTrips(pairs, OneByOne(pairs), shape);
    }

    private static void RoundTrips<T>(T value, byte[] bytes, string shape) where T : IEnumerable
    {
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(value), shape);
        CollectionAssert.AreEqual(value.Cast<object>().ToArray(),
            NinoDeserializer.Deserialize<T>(bytes).Cast<object>().ToArray(), shape);
    }

#if NET8_0_OR_GREATER
    private static void RejectsCuts<TKey, TValue>(KeyValuePair<TKey, TValue>[] pairs, string shape)
    {
        byte[] bytes = OneByOne(pairs);
        for (int length = 0; length < bytes.Length; length++)
        {
            var cut = GuardedMemory.AtEnd(bytes.AsSpan(0, length));
            if (cut.Length != length)
                Assert.Inconclusive("Guard pages are unavailable.");
            Rejects(cut, (KeyValuePair<TKey, TValue>[])null, shape);
            Rejects(cut, (Dictionary<TKey, TValue>)null, shape);
            Rejects(cut, new Dictionary<TKey, TValue>(pairs), shape);
        }
    }

    private static void Rejects<T>(ReadOnlySpan<byte> data, T into, string shape)
    {
        try
        {
            NinoDeserializer.Deserialize(data, ref into);
        }
        catch (NinoDataException)
        {
            return;
        }

        Assert.Fail($"{shape}, {typeof(T)}, {data.Length} bytes");
    }
#endif

    private static byte[] OneByOne<TKey, TValue>(KeyValuePair<TKey, TValue>[] pairs) =>
        BitConverter.GetBytes(pairs.Length).Concat(pairs.SelectMany(pair =>
            NinoSerializer.Serialize(pair.Key).Concat(NinoSerializer.Serialize(pair.Value)))).ToArray();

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
