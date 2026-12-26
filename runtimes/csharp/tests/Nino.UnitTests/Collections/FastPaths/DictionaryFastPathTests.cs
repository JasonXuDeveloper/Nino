using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Dictionary and HashSet: small dictionaries refilled through their own comparer, and entries written in enumeration
/// order whether or not some are free.
/// </summary>
[TestClass]
public class DictionaryFastPathTests
{
    [TestMethod]
    public void OrderedStringKeyRefillReusesLargeMapWithoutAllocatingKeys()
    {
        int length = NinoSettings.DefaultMaxHashCollisions + 20;
        var target = Enumerable.Range(0, length).ToDictionary(i => "key" + i, i => i);
        var original = target;
        var source = Enumerable.Range(0, length).ToDictionary(i => "key" + i, i => -i);
        byte[] bytes = NinoSerializer.Serialize(source);

        NinoDeserializer.Deserialize(bytes, ref target);
        long start = GC.GetAllocatedBytesForCurrentThread();
        NinoDeserializer.Deserialize(bytes, ref target);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.AreSame(original, target);
        CollectionAssert.AreEqual(source.ToArray(), target.ToArray());
        if (Core.Internal.CollectionFields.Run(target, length, out var run) && run.InUse == Core.CompilerServices.NinoRun.AllInUse)
            Assert.AreEqual(0L, allocated);

        // A changed last key must still enter the normal merge and remove the old key.
        source.Remove("key" + (length - 1));
        source.Add("last", 42);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(source), ref target);
        CollectionAssert.AreEquivalent(source.ToArray(), target.ToArray());
    }

    [TestMethod]
    public void FailedReadsPreserveEachMapPublicationBoundary()
    {
        var buffer = new NinoArrayBufferWriter();
        var writer = new Writer(buffer);
        writer.WriteLength(2);
        writer.Write(1);
        writer.Write(true);
        writer.Write(2);
        writer.Write((byte)2);
        writer.Flush();

        ConcurrentDictionary<int, bool> freshConcurrent = null;
        Assert.ThrowsExactly<NinoDataException>(() => Read(ref freshConcurrent));
        Assert.IsNull(freshConcurrent);

        var existing = new ConcurrentDictionary<int, bool> { [99] = true };
        var original = existing;
        Assert.ThrowsExactly<NinoDataException>(() => Read(ref existing));
        Assert.AreSame(original, existing);
        Assert.IsFalse(existing.ContainsKey(99));
        Assert.IsFalse(existing.ContainsKey(2));

        SortedDictionary<int, bool> sorted = null;
        Assert.ThrowsExactly<NinoDataException>(() => Read(ref sorted));
        Assert.IsNotNull(sorted);
        Assert.AreEqual(0, sorted.Count);

        SortedList<int, bool> list = null;
        Assert.ThrowsExactly<NinoDataException>(() => Read(ref list));
        Assert.IsNotNull(list);
        Assert.AreEqual(0, list.Count);

        void Read<TMap>(ref TMap map) where TMap : class, IDictionary<int, bool>
        {
            var reader = new Reader(buffer.WrittenSpan);
            default(DictionaryLikeFormatter<TMap, int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>)
                .Deserialize(ref reader, ref map);
        }
    }

    [TestMethod]
    public void FailedInterfaceReadKeepsCompatibleDestination()
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var original = new Dictionary<string, int>(comparer) { ["old"] = 5 };
        IDictionary<string, int> mutable = original;
        IReadOnlyDictionary<string, int> readOnly = original;
        byte[] truncated = { 1, 0, 0, 0 };

        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(truncated, ref mutable));
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(truncated, ref readOnly));
        Assert.AreSame(original, mutable);
        Assert.AreSame(original, readOnly);
        Assert.AreSame(comparer, original.Comparer);
        Assert.AreEqual(5, mutable["OLD"]);
    }

    [TestMethod]
    [DataRow(10)]
    [DataRow(32)]
    public void RejectedFreshDictionaryDoesNotPublishItsTable(int count)
    {
        Check<int, UnmanagedFormatter<int>>(42);
        Check<string, StringFormatter>("a long enough string to reach the pair decoder even when truncated");

        void Check<TValue, TFormatter>(TValue item) where TFormatter : struct, INinoFormatter<TValue>
        {
            Dictionary<int, TValue> result = null;
            byte[] duplicate = WritePairs(duplicate: true);
            var error = Assert.ThrowsExactly<NinoDataException>(() => Read(duplicate));
            StringAssert.Contains(error.Message, "same key");
            Assert.IsNull(result);

            byte[] truncated = WritePairs(duplicate: false)[..^1];
            Assert.ThrowsExactly<NinoDataException>(() => Read(truncated));
            Assert.IsNull(result);

            byte[] WritePairs(bool duplicate)
            {
                var buffer = new NinoArrayBufferWriter();
                var writer = new Writer(buffer);
                writer.WriteLength(count);
                for (int i = 0; i < count; i++)
                {
                    writer.Write(duplicate && i == count / 2 ? 0 : i);
                    default(TFormatter).Serialize(item, ref writer);
                }
                writer.Flush();
                return buffer.ToArray();
            }

            void Read(byte[] data)
            {
                var reader = new Reader(data);
                default(DictionaryFormatter<int, TValue, UnmanagedFormatter<int>, TFormatter>)
                    .Deserialize(ref reader, ref result);
            }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RawDictionaryRefillPreservesIncomingOrder(bool reordered)
    {
        var target = Enumerable.Range(0, 16).ToDictionary(i => i, i => i);
        var original = target;
        var keys = Enumerable.Range(0, 16);
        var source = (reordered ? keys.Reverse() : keys).ToDictionary(i => i, i => i * 3);

        NinoDeserializer.Deserialize(NinoSerializer.Serialize(source), ref target);

        Assert.AreSame(original, target);
        CollectionAssert.AreEqual(source.ToArray(), target.ToArray());
    }

    /// <summary>
    /// A map refilled with its own keys in order has its fixed-size values read into their entries. A key that
    /// differs, wherever it is, sends the read through the ordinary path from the first pair: the pairs are the
    /// data's either way.
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(17)]
    [DataRow(300)]
    [DataRow(1000)]
    public void RefillInOrderReadsTheDataWhereverAKeyDiffers(int count)
    {
        var date = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromMinutes(-210));
        Refills(count, i => i, (i, turn) => i * 31 + turn);
        // Scattered keys: a thousand share buckets too often for a map known to keep to the collision limit.
        Refills(count, i => unchecked(i * 1540483477), (i, turn) => i * 31 + turn);
        Refills(count, i => (long)i << 33, (i, turn) => (i + turn) % 3 == 0);
        Refills(count, i => (short)(i * 3), (i, turn) => (i, (i + turn) % 2 == 0));
        Refills(count, i => (DayOfWeek)i, (i, turn) => (i, date.AddDays(i * 7 + turn)));
        Refills(count, i => i / 4.0, (i, turn) => (i + turn) % 3 == 0 ? (int?)null : i);
        Refills(count, i => i, (i, turn) => (1.5 * i, (long)turn, -2.5 * i, (float)i, (byte)turn));
        Refills(count, i => "key" + i, (i, turn) => (i, date.AddHours(i + turn)));
    }

    private static void Refills<TKey, TValue>(int count, Func<int, TKey> key, Func<int, int, TValue> value)
    {
        string what = $"{typeof(TKey).Name}, {typeof(TValue)} x{count}";
        // -1: the same keys. The keys of odd turns come back in the next one, through the same instance.
        var target = Enumerable.Range(0, count).ToDictionary(key, i => value(i, 0));
        var original = target;
        int turn = 0;
        foreach (int other in new[] { -1, 0, -1, count / 2, -1, count - 1, -1 })
        {
            turn++;
            var input = Enumerable.Range(0, count)
                .ToDictionary(i => key(i == other ? count + i : i), i => value(i, turn));
            byte[] data = NinoSerializer.Serialize(input);
            NinoDeserializer.Deserialize(data, ref target);
            Same(input, $"{what}, key {other}");

            // Data cut short is rejected, and the map is refilled by the next read.
            Assert.ThrowsExactly<NinoDataException>(
                () => NinoDeserializer.Deserialize(data.AsSpan(0, data.Length - 1), ref target), what);
            NinoDeserializer.Deserialize(data, ref target);
            Same(input, $"{what}, key {other} after a cut");
        }

        // An entry freed and taken again: the enumeration order is no longer the order of the keys.
        target.Remove(key(0));
        target.Add(key(2 * count), value(0, 0));
        var reused = target.ToDictionary(p => p.Key, p => value(7, 8));
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(reused), ref target);
        Same(reused, what + ", an entry reused");
        target.Remove(key(2 * count));
        var fewer = target.ToDictionary(p => p.Key, p => value(9, 10));
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(fewer), ref target);
        Same(fewer, what + ", an entry free");

        void Same(Dictionary<TKey, TValue> input, string message)
        {
            Assert.AreSame(original, target, message);
            CollectionAssert.AreEquivalent(input.ToArray(), target.ToArray(), message);
            foreach (var pair in input)
                Assert.IsTrue(target.TryGetValue(pair.Key, out var read) && pair.Value.Equals(read), message);
        }
    }

    [TestMethod]
    public void RefillInOrderComparesTheBitsOfFloatingPointKeys()
    {
        double otherNaN = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(double.NaN) ^ 1);
        foreach (double key in new[] { 0.0, -0.0, double.NaN, otherNaN, 1.0 })
        {
            var target = new Dictionary<double, int> { [-0.0] = 1, [double.NaN] = 2 };
            var input = new Dictionary<double, int> { [0.0] = 3, [key] = 4 };
            NinoDeserializer.Deserialize(NinoSerializer.Serialize(input), ref target);
            CollectionAssert.AreEqual(input.Select(Bits).ToArray(), target.Select(Bits).ToArray(), $"{key}");
        }

        static (long, int) Bits(KeyValuePair<double, int> pair) =>
            (BitConverter.DoubleToInt64Bits(pair.Key), pair.Value);
    }

    /// <summary>What the data does not hold stays in a value its key keeps, whichever path reads it.</summary>
    [TestMethod]
    public void RefillKeepsTheIgnoredMembersOfItsValues()
    {
        foreach (bool reordered in new[] { false, true })
        {
            var keys = Enumerable.Range(0, 40);
            var target = keys.ToDictionary(i => i, i => new NotedValue { Value = i, Flag = 1, Note = 100 + i });
            var input = (reordered ? keys.Reverse() : keys)
                .ToDictionary(i => i, i => new NotedValue { Value = -i, Flag = 2 });
            NinoDeserializer.Deserialize(NinoSerializer.Serialize(input), ref target);
            foreach (var (key, value) in target)
                Assert.AreEqual((-key, (byte)2, 100 + key), (value.Value, value.Flag, value.Note));
        }
    }

    /// <summary>A value rejected in the middle of a refill leaves a map that reads and looks up as before.</summary>
    [TestMethod]
    public void RejectedRefillInOrderLeavesTheMapUsable()
    {
        const int count = 200;
        var date = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromMinutes(90));
        // The bool after a key of 4 bytes, and the offset's minutes after a key, an int and the ticks.
        Rejected(i => i % 2 == 0, 5, 4, 2);
        Rejected(i => (i, i % 2 == 0), 9, 8, 2);
        Rejected(i => (i, date.AddDays(i)), 18, 17, 0x7F);

        static void Rejected<TValue>(Func<int, TValue> value, int stride, int at, byte bad)
        {
            var input = Enumerable.Range(0, count).ToDictionary(i => i, value);
            var target = new Dictionary<int, TValue>(input);
            byte[] data = NinoSerializer.Serialize(input);
            foreach (int item in new[] { 0, count / 2, count - 1 })
            {
                byte[] broken = (byte[])data.Clone();
                broken[4 + item * stride + at] = bad;
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(broken, ref target), $"{item}");
                foreach (int key in target.Keys)
                    Assert.IsTrue(target.ContainsKey(key));
                NinoDeserializer.Deserialize(data, ref target);
                CollectionAssert.AreEquivalent(input.ToArray(), target.ToArray());
            }
        }
    }

    [TestMethod]
    public void StringDictionaryRefillKeepsTheSingleKeyUsingItsComparer()
    {
        var target = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["old"] = "stale",
            ["KEEP"] = "previous",
            ["other"] = "stale",
        };
        var original = target;
        var input = new Dictionary<string, string> { ["keep"] = "updated" };

        NinoDeserializer.Deserialize(NinoSerializer.Serialize(input), ref target);

        Assert.AreSame(original, target);
        Assert.AreEqual("KEEP", target.Keys.Single());
        Assert.AreEqual("updated", target["keep"]);
    }

    [TestMethod]
    public void SmallDictionaryRefillKeepsDistinctKeysWhenInputRepeatsAKey()
    {
        var target = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ONE"] = "old",
            ["two"] = "old",
            ["stale"] = "old",
        };
        var input = new List<KeyValuePair<string, string>>
        {
            new("one", "first"),
            new("One", "last"),
        };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(input), ref target);
        Assert.AreEqual(1, target.Count);
        Assert.AreEqual("last", target["one"]);
        Assert.IsFalse(target.ContainsKey("stale"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SmallDictionaryRefillKeepsThreeKeysInAnyOrder(bool repeated)
    {
        var target = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ONE"] = "old",
            ["TWO"] = "old",
            ["THREE"] = "old",
            ["stale"] = "old",
        };
        var input = new List<KeyValuePair<string, string>>
        {
            new("three", "third"),
            new("one", "first"),
            new("two", "second"),
        };
        if (repeated)
            input.Add(new("One", "last"));

        NinoDeserializer.Deserialize(NinoSerializer.Serialize(input), ref target);
        Assert.AreEqual(3, target.Count);
        Assert.AreEqual(repeated ? "last" : "first", target["one"]);
        Assert.AreEqual("second", target["two"]);
        Assert.AreEqual("third", target["three"]);
        Assert.IsFalse(target.ContainsKey("stale"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SmallDictionaryRefillKeepsFourReorderedKeys(bool collisions)
    {
        IEqualityComparer<string> comparer = collisions
            ? new CollidingStringComparer()
            : StringComparer.OrdinalIgnoreCase;
        var target = new Dictionary<string, string>(comparer)
        {
            ["ONE"] = "old",
            ["TWO"] = "old",
            ["THREE"] = "old",
            ["FOUR"] = "old",
        };
        var input = new Dictionary<string, string>
        {
            ["four"] = "fourth",
            ["three"] = "third",
            ["two"] = "second",
            ["one"] = "first",
        };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(input), ref target);
        Assert.AreEqual(4, target.Count);
        foreach (var pair in input)
            Assert.AreEqual(pair.Value, target[pair.Key]);
    }

    private sealed class CollidingStringComparer : IEqualityComparer<string>
    {
        public bool Equals(string x, string y) => StringComparer.OrdinalIgnoreCase.Equals(x, y);
        public int GetHashCode(string value) => 0;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DenseIntStringRefillCanLeaveTheOrderedPrefix(bool replaceKey)
    {
        var target = new Dictionary<int, string> { [1] = "old", [2] = "old", [3] = "old" };
        var original = target;
        var input = new Dictionary<int, string> { [1] = "first", [replaceKey ? 4 : 2] = "second", [3] = "third" };

        NinoDeserializer.Deserialize(NinoSerializer.Serialize(input), ref target);

        Assert.AreSame(original, target);
        CollectionAssert.AreEquivalent(input.ToArray(), target.ToArray());
    }

    [TestMethod]
    public void SmallDictionaryRefillUsesItsValueTypeKeyComparer()
    {
        var target = new Dictionary<int, string>(new Modulo16Comparer())
        {
            [0] = "old",
            [1] = "old",
            [2] = "old",
            [3] = "stale",
        };
        var input = new Dictionary<int, string>
        {
            [18] = "third",
            [17] = "second",
            [16] = "first",
        };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(input), ref target);
        Assert.AreEqual(3, target.Count);
        Assert.AreEqual("first", target[0]);
        Assert.AreEqual("second", target[1]);
        Assert.AreEqual("third", target[2]);
        Assert.IsFalse(target.ContainsKey(3));
    }

    private sealed class Modulo16Comparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => (x & 15) == (y & 15);
        public int GetHashCode(int value) => value & 15;
    }

    [TestMethod]
    public void SetsAndDictionariesWriteTheirEntriesInOrder()
    {
        // Raw sets and dictionaries are written from their entries when none is free, else through the enumerator:
        // either way the elements in enumeration order, as an array of them is written.
        SetStates(i => (byte)i);
        SetStates(i => (short)i);
        SetStates(i => i * 7L);
        SetStates(i => (i, (byte)i));
        DictionaryStates(i => (byte)i);
        DictionaryStates(i => i * 7L);
        DictionaryStates(i => ((short)i, i));
    }

    private static void SetStates<T>(Func<int, T> make)
    {
        var set = new HashSet<T>();
        Check();
        for (int i = 0; i < 100; i++)
            set.Add(make(i));
        Check();
        for (int i = 0; i < 100; i += 3)
            set.Remove(make(i));
        Check();
        for (int i = 0; i < 100; i += 3)
            set.Add(make(i + 1000));
        Check();
        set.Clear();
        Check();
        set.Add(make(5));
        Check();

        void Check()
        {
            CollectionAssert.AreEqual(NinoSerializer.Serialize(set.ToArray()), NinoSerializer.Serialize(set));
            CollectionAssert.AreEquivalent(set.ToArray(),
                NinoDeserializer.Deserialize<HashSet<T>>(NinoSerializer.Serialize(set)).ToArray());
        }
    }

    [TestMethod]
    public void StringKeyedPairsAreWrittenInEnumerationOrderInEveryState()
    {
        StringKeyedStates(i => (long)i);
        StringKeyedStates(i => "value " + i);
        StringKeyedStates(i => new List<int> { i });
        // Longer than the buffer's free space at first: written through the writer instead.
        StringKeyedStates(i => new string('x', 2000 + i));
    }

    private static void StringKeyedStates<T>(Func<int, T> make)
    {
        var dictionary = new Dictionary<string, T>();
        for (int i = 0; i < 100; i++)
            dictionary.Add("key " + i, make(i));
        Check();
        for (int i = 0; i < 100; i += 3)
            dictionary.Remove("key " + i);
        Check();
        for (int i = 0; i < 100; i += 3)
            dictionary.Add("added " + i, make(i));
        Check();

        void Check()
        {
            CollectionAssert.AreEqual(NinoSerializer.Serialize(dictionary.ToArray()),
                NinoSerializer.Serialize(dictionary));
            var read = NinoDeserializer.Deserialize<Dictionary<string, T>>(NinoSerializer.Serialize(dictionary));
            Assert.AreEqual(dictionary.Count, read.Count);
            foreach (var pair in dictionary)
                Assert.AreEqual(NinoSerializer.Serialize(pair.Value).Length, NinoSerializer.Serialize(read[pair.Key]).Length);
        }
    }

    private static void DictionaryStates<T>(Func<int, T> make)
    {
        var dictionary = new Dictionary<int, T>();
        Check();
        for (int i = 0; i < 100; i++)
            dictionary.Add(i, make(i));
        Check();
        for (int i = 0; i < 100; i += 3)
            dictionary.Remove(i);
        Check();
        for (int i = 0; i < 100; i += 3)
            dictionary.Add(i + 1000, make(i));
        Check();
        dictionary.Clear();
        Check();
        dictionary.Add(5, make(5));
        Check();

        void Check()
        {
            CollectionAssert.AreEqual(NinoSerializer.Serialize(dictionary.ToArray()),
                NinoSerializer.Serialize(dictionary));
            CollectionAssert.AreEquivalent(dictionary.ToArray(),
                NinoDeserializer.Deserialize<Dictionary<int, T>>(NinoSerializer.Serialize(dictionary)).ToArray());
        }
    }
}
