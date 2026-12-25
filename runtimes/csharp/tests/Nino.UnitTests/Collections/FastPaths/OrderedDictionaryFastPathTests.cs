using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using static Nino.UnitTests.CollectionFastPathFixtures;
using static Nino.UnitTests.Rt;

#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Maps inside maps: each level fills its entries while the outer ones fill theirs (a struct, since a class body this
/// deep is read after the outer ones).
/// </summary>
[NinoType]
public struct OrderedLevel
{
    public OrderedDictionary<int, OrderedLevel> Kids;
}

/// <summary>
/// OrderedDictionary read into its entries and then linked (<see cref="OrderedStorage"/>): the map is the one its own
/// Add makes, and a rejected read leaves an empty one.
/// </summary>
[TestClass]
public class OrderedDictionaryFastPathTests
{
    [TestMethod]
    [DataRow(1)]
    [DataRow(4)]
    [DataRow(1000)]
    public void ReadMapChangesAsOneItsOwnAddsMade(int count)
    {
        var random = new Random(count);
        var expected = new OrderedDictionary<string, int>(
            Enumerable.Range(0, count).Select(i => KeyValuePair.Create("k" + i, i)));
        var map = NinoDeserializer.Deserialize<OrderedDictionary<string, int>>(NinoSerializer.Serialize(expected));
        for (int step = 0; step < 3000; step++)
        {
            string key = "k" + random.Next(2 * count);
            if (random.Next(2) == 0)
                Assert.AreEqual(expected.Remove(key), map.Remove(key));
            else if (random.Next(3) != 0 || expected.ContainsKey(key))
                expected[key] = map[key] = step;
            else
            {
                int at = random.Next(expected.Count + 1);
                expected.Insert(at, key, step);
                map.Insert(at, key, step);
            }

            Assert.AreEqual(expected.IndexOf(key), map.IndexOf(key));
        }

        CollectionAssert.AreEqual(expected.ToArray(), map.ToArray());
        CollectionAssert.AreEqual(NinoSerializer.Serialize(expected.ToArray()), NinoSerializer.Serialize(map));
        foreach (var pair in expected)
            Assert.AreEqual(pair.Value, map[pair.Key]);
    }

    [TestMethod]
    public void RefilledMapKeepsItsRoomAndNothingItHeld()
    {
        var map = new OrderedDictionary<int, string>(
            Enumerable.Range(0, 100).Select(i => KeyValuePair.Create(i, "old" + i)));
        var same = map;
        int capacity = map.Capacity;
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new[] { KeyValuePair.Create(5, "new") }), ref map);
        Assert.AreSame(same, map);
        Assert.AreEqual(capacity, map.Capacity);
        Assert.AreEqual(1, map.Count);
        Assert.AreEqual("new", map[5]);
        Assert.IsFalse(map.ContainsKey(6));
        for (int i = 0; i < 200; i++)
            map[i] = "after" + i;
        Assert.AreEqual(KeyValuePair.Create(5, "after5"), map.GetAt(0));
        Assert.AreEqual(200, map.Count);
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(300)]
    public void RejectedReadLeavesAnEmptyMapThatWorks(int count)
    {
        var ints = Enumerable.Range(0, count).Select(i => KeyValuePair.Create(i, "v" + i)).ToArray();
        var strings = ints.Select(pair => KeyValuePair.Create(pair.Value, pair.Key)).ToArray();
        Rejected(ints, NinoSerializer.Serialize(ints)[..^1], "");
        Rejected(strings, NinoSerializer.Serialize(strings)[..^1], "");
        Rejected(ints, NinoSerializer.Serialize(ints[..^1].Append(ints[0]).ToArray()), "twice");
        Rejected(strings, NinoSerializer.Serialize(strings[..^1].Append(strings[0]).ToArray()), "twice");
        Rejected(strings, NinoSerializer.Serialize(strings[..^1].Append(new(null, 1)).ToArray()), "null key");
    }

    private static void Rejected<TKey, TValue>(KeyValuePair<TKey, TValue>[] valid, byte[] invalid, string message)
    {
        var map = new OrderedDictionary<TKey, TValue>(valid);
        var same = map;
        var error = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(invalid, ref map));
        StringAssert.Contains(error.Message, message);
        Assert.AreSame(same, map);
        Assert.AreEqual(0, map.Count);
        foreach (var pair in valid)
        {
            Assert.IsFalse(map.ContainsKey(pair.Key));
            map.Add(pair.Key, pair.Value);
        }

        CollectionAssert.AreEqual(valid, map.ToArray());
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(valid), ref map);
        CollectionAssert.AreEqual(valid, map.ToArray());
    }

    /// <summary>
    /// Any bytes: a map reads what an array of the same pairs reads, unless a key is null or repeated, and is empty
    /// after data it rejects (or as it was, when the count alone is wrong).
    /// </summary>
    [TestMethod]
    public void CorruptedDataReadsAsTheSamePairsDo()
    {
        Corrupted(i => i * 3, i => "v" + i);
        Corrupted(i => "k" + i, i => i);
        Corrupted(i => (short)i, i => (long)i << 33);
        Corrupted(i => (byte)i, i => i % 2 == 0);
    }

    private static void Corrupted<TKey, TValue>(Func<int, TKey> key, Func<int, TValue> value)
    {
        var random = new Random(587);
        var map = new OrderedDictionary<TKey, TValue>();
        int read = 0, rejected = 0;
        for (int round = 0; round < 4000; round++)
        {
            var bytes = NinoSerializer.Serialize(Enumerable.Range(0, random.Next(1, 40))
                .Select(i => new KeyValuePair<TKey, TValue>(key(i), value(i))).ToArray());
            for (int flips = random.Next(1, 4); flips > 0; flips--)
                bytes[random.Next(bytes.Length)] = (byte)random.Next(random.Next(2) == 0 ? 4 : 256);
            if (random.Next(4) == 0)
                bytes = bytes.AsSpan(0, random.Next(bytes.Length)).ToArray();

            KeyValuePair<TKey, TValue>[] pairs = null;
            bool valid = true;
            try
            {
                pairs = NinoDeserializer.Deserialize<KeyValuePair<TKey, TValue>[]>(bytes);
                valid = pairs == null || pairs.All(pair => pair.Key != null) &&
                    pairs.Select(pair => pair.Key).Distinct().Count() == pairs.Length;
            }
            catch (NinoDataException)
            {
                valid = false;
            }

            map ??= new OrderedDictionary<TKey, TValue>();
            string name = $"{typeof(TKey).Name}, {typeof(TValue).Name}: {ToHex(bytes)}";
            if (valid)
            {
                read++;
                NinoDeserializer.Deserialize(bytes, ref map);
                CollectionAssert.AreEqual(pairs, map?.ToArray(), name);
                Assert.IsTrue(pairs == null || pairs.All(pair => map.IndexOf(pair.Key) >= 0), name);
            }
            else
            {
                rejected++;
                var before = map.ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref map), name);
                Assert.IsTrue(map.Count == 0 || map.SequenceEqual(before), name);
                Assert.AreEqual(map.Count != 0 && before.Any(pair => pair.Key.Equals(key(0))), map.ContainsKey(key(0)), name);
            }
        }

        Assert.IsTrue(read > 100 && rejected > 100, $"{read} read, {rejected} rejected");
    }

    [TestMethod]
    public void KeysInOneBucketAreBounded()
    {
        const int max = NinoSettings.DefaultMaxHashCollisions;
        var within = CollidingInts(max + 1);
        CollectionAssert.AreEqual(within, NinoDeserializer
            .Deserialize<OrderedDictionary<int, string>>(NinoSerializer.Serialize(within)).ToArray());
        var flood = NinoSerializer.Serialize(CollidingInts(max + 2));
        var error = Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<OrderedDictionary<int, string>>(flood));
        StringAssert.Contains(error.Message, "MaxHashCollisions");
    }

    private static KeyValuePair<int, string>[] CollidingInts(int count)
    {
        int buckets = new OrderedDictionary<int, string>().EnsureCapacity(count);
        return Enumerable.Range(1, count).Select(i => KeyValuePair.Create(i * buckets, "v" + i)).ToArray();
    }

    /// <summary>
    /// The runtime hashes strings again, randomized, once too many collide (more than 100 others in a bucket): so does a
    /// read of them, and a key it then finds twice leaves the map it reads into empty.
    /// </summary>
    [TestMethod]
    [DataRow(50)]
    [DataRow(101)]
    [DataRow(102)]
    [DataRow(5000)]
    public void CollidingStringsAreHashedAgain(int count)
    {
        var pairs = Enumerable.Range(0, count)
            .Select(i => KeyValuePair.Create(CollidingString(i), "v" + i)).ToArray();
        var bytes = NinoSerializer.Serialize(pairs);
        var map = NinoDeserializer.Deserialize<OrderedDictionary<string, string>>(bytes);
        CollectionAssert.AreEqual(pairs, map.ToArray());
        for (int i = 0; i < count; i++)
            Assert.AreEqual(i, map.IndexOf(pairs[i].Key));

        pairs[^1] = KeyValuePair.Create(pairs[0].Key, "again");
        var twice = NinoSerializer.Serialize(pairs);
        var error = Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<OrderedDictionary<string, string>>(twice));
        StringAssert.Contains(error.Message, "twice");

        var existing = new OrderedDictionary<string, string> { ["old"] = "value" };
        error = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(twice, ref existing));
        StringAssert.Contains(error.Message, "twice");
        Assert.AreEqual(0, existing.Count);
        Assert.IsFalse(existing.ContainsKey(pairs[0].Key));
        NinoDeserializer.Deserialize(bytes, ref existing);
        CollectionAssert.AreEqual(map.ToArray(), existing.ToArray());
    }

    [TestMethod]
    public void ComparerOfItsOwnDecidesWhichKeysAreOne()
    {
        var map = new OrderedDictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["old"] = 1 };
        var twice = NinoSerializer.Serialize(new[] { KeyValuePair.Create("a", 1), KeyValuePair.Create("A", 2) });
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(twice, ref map));
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new[] { KeyValuePair.Create("Key", 3) }), ref map);
        Assert.AreEqual(3, map["kEY"]);
        Assert.AreSame(StringComparer.OrdinalIgnoreCase, map.Comparer);
    }

    /// <summary>A value's formatter that reaches the map: the read or the write it is part of fails.</summary>
    [TestMethod]
    public void MapChangedByAValuesFormatterIsRejected()
    {
        var formatter = default(OrderedDictionaryFormatter<int, int, UnmanagedFormatter<int>, HookedFormatter>);
        var map = new OrderedDictionary<int, int> { [1] = 10, [2] = 20 };
        var bytes = NinoSerializer.Serialize(map);
        HookedFormatter.Hook = () => map.TryAdd(99, 1);
        try
        {
            Assert.ThrowsExactly<NinoDataException>(() =>
            {
                var reader = new Reader(bytes);
                formatter.Deserialize(ref reader, ref map);
            });
            Assert.AreEqual(0, map.Count);
            Assert.IsFalse(map.ContainsKey(99));

            map.Add(1, 10);
            Assert.ThrowsExactly<InvalidOperationException>(() =>
            {
                var writer = new Writer(new NinoArrayBufferWriter());
                formatter.Serialize(map, ref writer);
            });
            Assert.AreEqual(2, map.Count);
        }
        finally
        {
            HookedFormatter.Hook = null;
        }
    }

    /// <summary>
    /// Each level has a map to empty when the data is rejected (a catch that rethrows at each would end the process on
    /// this stack).
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(5)]
    public void NestedMapsThrowPastTheLimit(int count)
    {
        // Each level: its count, then the first key, whose value is the next level.
        var two = NinoSerializer.Serialize(
            new OrderedLevel { Kids = new() { [7] = new() { Kids = new() { [7] = default } } } });
        CollectionAssert.AreEqual(FromHex("0100000007000000" + "0100000007000000" + "FFFFFFFF"), two);
        var hostile = Enumerable.Repeat(new byte[] { (byte)count, 0, 0, 0, 7, 0, 0, 0 }, 100_000)
            .SelectMany(level => level).ToArray();
        OnSmallStack(() =>
        {
            var error = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<OrderedLevel>(hostile));
            StringAssert.Contains(error.Message, "deep");
        });
    }
}
#endif
