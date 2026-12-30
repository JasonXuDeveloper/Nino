using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;

#nullable disable
namespace Nino.UnitTests;

#if NET8_0_OR_GREATER
public static partial class SettingsProbes
{
    public static string StringSetCollisionLimit(byte[] _)
    {
        NinoSettings.MaxHashCollisions = 1;
        var target = new HashSet<string>(3);
        if (!HashTables.CanFillStringSet(target, 3))
            return "the checked fill should remain available under a lower collision limit";
        if (!HashTables.Plan<long>.Inserts || !HashTables.Plan<object>.Inserts ||
            !HashTables.Plan<long, int>.Inserts || !HashTables.Plan<object, string>.Inserts)
            return "the keys of the startup checks should not count against the limit";

        var layout = CollectionViews.HashSetOffsets.Value;
        int capacity = target.EnsureCapacity(3);
        var comparer = ObjectFields.At<IEqualityComparer<string>>(target, layout.Comparer) ??
                       EqualityComparer<string>.Default;
        var keys = Enumerable.Range(0, 2 * capacity + 1).Select(i => "member " + i)
            .GroupBy(key => (uint)comparer.GetHashCode(key) % (uint)capacity)
            .First(group => group.Count() >= 3).Take(3).ToArray();
        var bytes = NinoSerializer.Serialize(keys);
        var error = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref target));
        StringAssert.Contains(error.Message, "MaxHashCollisions");
        return target.Count == 0 && target.Add("again") ? "ok" : "the rejected fill left live entries";
    }
}
#endif

/// <summary>
/// New sets and dictionaries of raw elements are filled through their entries and buckets (HashTables): the same
/// contents, order and behavior as the public API gives, and a repeated element still throws.
/// </summary>
[TestClass]
public class HashTableFillTests
{
    internal static Guid[] CollidingGuids(int n) =>
        Enumerable.Range(0, n).Select(i => new Guid(i, (short)i, 7, 1, 2, 3, 4, 5, 6, 7, 8)).ToArray();

    internal static void CheckSet<T>(T[] items, T missing)
    {
        var source = new HashSet<T>(items);
        var back = NinoDeserializer.Deserialize<HashSet<T>>(NinoSerializer.Serialize(source));
        Assert.AreEqual(source.Count, back.Count);
        CollectionAssert.AreEqual(source.ToArray(), back.ToArray());
        foreach (var item in source)
            Assert.IsTrue(back.Contains(item));
        Assert.IsFalse(back.Contains(missing));
        Assert.IsTrue(back.Add(missing));
        Assert.IsTrue(back.Remove(items[0]));
        Assert.IsFalse(back.Contains(items[0]));
        Assert.AreEqual(source.Count, back.Count);

        var repeated = items.Concat(new[] { items[items.Length / 2] }).ToArray();
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<HashSet<T>>(NinoSerializer.Serialize(repeated)));
    }

    private static void CheckDictionary<TKey, TValue>(TKey[] keys, Func<TKey, TValue> value, TKey missing)
    {
        var source = keys.ToDictionary(k => k, value);
        var back = NinoDeserializer.Deserialize<Dictionary<TKey, TValue>>(NinoSerializer.Serialize(source));
        CollectionAssert.AreEqual(source.ToArray(), back.ToArray());
        foreach (var pair in source)
            Assert.AreEqual(pair.Value, back[pair.Key]);
        Assert.IsFalse(back.ContainsKey(missing));
        back[missing] = value(missing);
        Assert.IsTrue(back.Remove(keys[0]));
        Assert.AreEqual(source.Count, back.Count);

        var repeated = source.Concat(new[] { source.First() }).ToArray();
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<Dictionary<TKey, TValue>>(NinoSerializer.Serialize(repeated)));
    }

    /// <summary>
    /// Integers are linked two at a time, floats and struct values one at a time: odd and even counts, values of one
    /// bucket and of one hash, and a value repeated right after its first copy and at the end.
    /// </summary>
    [TestMethod]
    public void RawSetsOfEveryCountLinkEveryValue()
    {
        for (int n = 1; n <= 9; n++)
            CheckKinds(n, new HashSet<int>().EnsureCapacity(n)); // multiples of the table's size: one bucket
        CheckKinds(256, 3);
        CheckKinds(257, 3);

        static void CheckKinds(int n, int step)
        {
            var values = Enumerable.Range(0, n).Select(i => i * step).ToArray();
            Check(values, -1);
            Check(values.Select(v => (DayOfWeek)v).ToArray(), (DayOfWeek)(-1));
            Check(values.Select(v => v * 0.5).ToArray(), -1d);
            // Null and 0 have one hash.
            Check(values.Select((v, i) => i == n / 2 ? null : (int?)v).ToArray(), -1);
            Check(values.Select((v, i) => i == n / 2 ? default : (NinoNullable<int>)v).ToArray(), -1);
            Check(values.Select(v => new Guid(v, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1)).ToArray(), Guid.Empty);
            Check(values.Select((v, i) => new PaddedItem { Id = v / 2, Count = (short)i, Bound = i % 2 == 0 }).ToArray(),
                new PaddedItem { Id = -1 });
        }

        static void Check<T>(T[] items, T missing)
        {
            CheckSet(items, missing);
            foreach (int from in new[] { 0, items.Length / 2, items.Length - 1 })
            foreach (int to in new[] { from + 1, items.Length })
            {
                byte[] repeated = NinoSerializer.Serialize(
                    items.Take(to).Append(items[from]).Concat(items.Skip(to)).ToArray());
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<HashSet<T>>(repeated),
                    $"{typeof(T)}: value {from} of {items.Length} again at {to}");
            }
        }
    }

    /// <summary>What a set holds twice is told by equality, not by the bytes: the two zeros, and every NaN.</summary>
    [TestMethod]
    public void RawSetsRejectEqualFloatsOfOtherBits()
    {
        double otherNaN = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(double.NaN) ^ long.MinValue);
        CheckSet(new[] { double.NaN, 1.5, -0.0 }, 2.5);
        CheckSet(new[] { float.NaN, 1.5f, -0f }, 2.5f);
        foreach (double[] equal in new[] { new[] { 0.0, 1.5, -0.0 }, new[] { double.NaN, 1.5, otherNaN } })
        {
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<HashSet<double>>(NinoSerializer.Serialize(equal)));
            float[] floats = equal.Select(value => (float)value).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<HashSet<float>>(NinoSerializer.Serialize(floats)));
        }
    }

    [TestMethod]
    public void RawSetsRoundTrip()
    {
        CheckSet(Enumerable.Range(0, 1000).Select(i => i * 3 - 1500).ToArray(), 1);
        CheckSet(Enumerable.Range(0, 300).Select(i => (long)i << 33 ^ -i).Concat(new[] { long.MinValue, long.MaxValue })
            .ToArray(), 42L);
        // Guids of one hash code (the halves of their first eight bytes cancel out): up to
        // NinoSettings.MaxHashCollisions here, and 200 rejected; read in full under a raised limit by
        // SettingsTests.CollidingRawSetUnderARaisedLimit.
        CheckSet(CollidingGuids(NinoSettings.DefaultMaxHashCollisions), Guid.Empty);
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<HashSet<Guid>>(NinoSerializer.Serialize(new HashSet<Guid>(CollidingGuids(200)))));
        CheckSet(new[] { 0.5, -0.0, double.MaxValue, double.Epsilon }, 1.5);
        CheckSet(Enumerable.Range(0, 100).Select(i => new PaddedItem { Id = i % 10, Count = (short)i }).ToArray(),
            new PaddedItem { Id = -1 });
    }

    [TestMethod]
    public void RawDictionariesRoundTrip()
    {
        CheckDictionary(Enumerable.Range(0, 2000).Select(i => i * 11 - 300).ToArray(), i => i * 2L, 7);
        CheckDictionary(Enumerable.Range(0, 64).Select(i => (long)i << 32 | (uint)i).ToArray(), k => (byte)k, 3L);
        CheckDictionary(Enumerable.Range(0, 100).Select(i => new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)).ToArray(),
            g => (double)g.GetHashCode(), Guid.Empty);
    }

    [TestMethod]
    public void RejectedShortRawRefillLeavesNoLinkedEntries()
    {
        var map = new Dictionary<int, int>(4) { [100] = 200 };
        var pairs = new[]
        {
            new KeyValuePair<int, int>(1, 10),
            new KeyValuePair<int, int>(2, 20),
            new KeyValuePair<int, int>(1, 30),
        };
        byte[] repeated = NinoSerializer.Serialize(pairs);

        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(repeated, ref map));
        if (HashTables.CanInsert(new Dictionary<int, int>(4), pairs.Length))
            Assert.AreEqual(0, map.Count);

        var source = new Dictionary<int, int> { [2] = 40, [3] = 50 };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(source), ref map);
        CollectionAssert.AreEqual(source.ToArray(), map.ToArray());
        Assert.IsTrue(map.TryAdd(1, 60));
    }

    [TestMethod]
    public void RejectedRawIntegerSetRefillLeavesNoLinkedEntries()
    {
        var values = Enumerable.Range(0, 64).Select(i => uint.MaxValue - (uint)i).Append(uint.MaxValue).ToArray();
        var set = new HashSet<uint>(values.Length);
        bool linksDirectly = HashTables.CanInsert(set, values.Length);
        byte[] data = NinoSerializer.Serialize(values);

        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref set));
        if (linksDirectly)
        {
            Assert.AreEqual(0, set.Count);
            Assert.IsTrue(set.Add(uint.MaxValue));
        }
    }

    [TestMethod]
    public void ExistingSetIsRefilledThroughItsComparer()
    {
        // Not new: read element by element, keeping its comparer.
        var set = new HashSet<int>(new ModuloComparer()) { 1 };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new HashSet<int> { 3, 4 }), ref set);
        Assert.IsTrue(set.Contains(13));
        Assert.AreEqual(2, set.Count);
    }

    private sealed class ModuloComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => x % 10 == y % 10;
        public int GetHashCode(int value) => value % 10;
    }

    /// <summary>
    /// A new dictionary fills and links its entries from the first pair, including non-raw keys and values.
    /// The result matches the public API's contents and order. Repeated and null keys are rejected.
    /// A failed read leaves the dictionary it filled empty.
    /// </summary>
    [TestMethod]
    public void EntriesFillOfDictionariesWithObjects()
    {
        for (int n = 1; n <= 9; n++)
        {
            var ints = Enumerable.Range(0, n).ToDictionary(i => i * 7 - 20, i => Enumerable.Range(0, i).ToList());
            var intsBack = NinoDeserializer.Deserialize<Dictionary<int, List<int>>>(NinoSerializer.Serialize(ints));
            CollectionAssert.AreEqual(ints.Keys.ToArray(), intsBack.Keys.ToArray(), $"n = {n}");
            foreach (var pair in ints)
                CollectionAssert.AreEqual(pair.Value, intsBack[pair.Key]);
            Assert.IsFalse(intsBack.ContainsKey(1000));
            intsBack[1000] = null;
            Assert.IsTrue(intsBack.Remove(-20));
            Assert.AreEqual(n, intsBack.Count);

            var strings = Enumerable.Range(0, n).ToDictionary(i => "k" + i, i => new[] { i, -i });
            var stringsBack = NinoDeserializer.Deserialize<Dictionary<string, int[]>>(NinoSerializer.Serialize(strings));
            CollectionAssert.AreEqual(strings.Keys.ToArray(), stringsBack.Keys.ToArray(), $"n = {n}");
            Assert.AreEqual(n - 1, stringsBack["k" + (n - 1)][0]);

            var repeated = ints.Concat(new[] { ints.Last() }).ToList();
            StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<Dictionary<int, List<int>>>(NinoSerializer.Serialize(repeated))).Message,
                "twice");
            var nullKey = strings.Select(p => new KeyValuePair<string, int[]>(p.Key, p.Value))
                .Append(new KeyValuePair<string, int[]>(null, new int[0])).ToList();
            StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<Dictionary<string, int[]>>(NinoSerializer.Serialize(nullKey))).Message,
                "null key");
        }

        // Cut inside its last value: the existing empty dictionary read into is empty again afterwards.
        var bytes = NinoSerializer.Serialize(Enumerable.Range(0, 8).ToDictionary(i => i, i => new List<int> { i, i }));
        var target = new Dictionary<int, List<int>>();
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 2).ToArray(), ref target));
        Assert.AreEqual(0, target.Count);
        Assert.IsFalse(target.ContainsKey(0));
        NinoDeserializer.Deserialize(bytes, ref target);
        Assert.AreEqual(8, target.Count);
        CollectionAssert.AreEqual(new List<int> { 7, 7 }, target[7]);
    }

    /// <summary>
    /// Per-value reads and blocks both fill the set from the first entry. The result matches the
    /// public API's contents and order. Repeated values are rejected and a failed fill leaves the set empty.
    /// </summary>
    [TestMethod]
    public void EntriesFillOfSets()
    {
        for (int n = 1; n <= 9; n++)
        {
            CheckSet(Enumerable.Range(0, n).Select(i => (i * 7 - 20, "s" + i)).ToArray(), (1000, "x"));
            CheckSet(Enumerable.Range(0, n).Select(i => (i * 7 - 20, (long)i << 40)).ToArray(), (1000, 1L));
            CheckSet(Enumerable.Range(0, n).Select(i => new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.FromHours(i % 5))
                .AddDays(i)).ToArray(), DateTimeOffset.MinValue);
        }

        // Cut inside its last value: the existing empty set read into is empty again, and usable.
        var bytes = NinoSerializer.Serialize(new HashSet<(int, string)>(Enumerable.Range(0, 8).Select(i => (i, "v" + i))));
        var target = new HashSet<(int, string)>();
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 2).ToArray(), ref target));
        Assert.AreEqual(0, target.Count);
        Assert.IsTrue(target.Add((1, "v1")));
        NinoDeserializer.Deserialize(bytes, ref target);
        Assert.AreEqual(8, target.Count);
        Assert.IsTrue(target.Contains((7, "v7")));
    }

    [TestMethod]
    public void StringSetFillLeavesTheAddedPrefixOnDuplicate()
    {
        var target = new HashSet<string>(16);
        if (!HashTables.CanFillStringSet(target, 8))
            Assert.Inconclusive("This runtime does not expose the default string comparer in a checked set layout.");

        var items = new[] { "a", null, "", "b", null, "unread", "later", "last" };
        var bytes = NinoSerializer.Serialize(items);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref target));
        CollectionAssert.AreEqual(new[] { "a", null, "", "b" }, target.ToArray());
        Assert.IsFalse(target.Contains("unread"));
        Assert.IsTrue(target.Remove(null));
        Assert.IsTrue(target.Add("unread"));

        items[4] = "unique";
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(items), ref target);
        CollectionAssert.AreEqual(items, target.ToArray());
        foreach (var item in items)
            Assert.IsTrue(target.Contains(item));

        var truncated = NinoSerializer.Serialize(items);
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(truncated.AsSpan(0, truncated.Length - 1).ToArray(), ref target));
        Assert.AreEqual(0, target.Count);
        Assert.IsTrue(target.Add("again"));
    }

#if NET8_0_OR_GREATER
    [TestMethod]
    public void StringSetFillChecksTheConfiguredCollisionLimit() =>
        SettingsTests.RunProbe(nameof(SettingsProbes.StringSetCollisionLimit));
#endif

    /// <summary>
    /// Dictionaries whose keys and values are raw or blocks are read as one block scattered into the new entries
    /// (NinoRuns.ScatterSet over the pairs), then linked: the same contents and order, a repeated key rejected.
    /// </summary>
    [TestMethod]
    public void BlockDictionariesRoundTrip()
    {
        for (int n = 1; n <= 9; n++)
        {
            CheckDictionary(Enumerable.Range(0, n).Select(i => i * 13 - 50).ToArray(), i => (i, (long)i * 3), -1);
            CheckDictionary(Enumerable.Range(0, n).Select(i => (i, -i)).ToArray(),
                k => new DateTimeOffset(2021, 3, 4, 5, 6, 7, TimeSpan.FromMinutes(k.Item1 * 15)), (-1, -1));
            CheckDictionary(Enumerable.Range(0, n).Select(i => (i, (long)i << 35)).ToArray(), k => k.Item1 % 2 == 0,
                (-1, 0L));
        }
    }

    /// <summary>
    /// A bool other than 0 or 1 inside a value scattered into a set's or a dictionary's entries is invalid data, and
    /// the collection read into is left empty.
    /// </summary>
    [TestMethod]
    public void ScatteredBlocksRejectBadBools()
    {
        var setBytes = NinoSerializer.Serialize(new HashSet<(int, bool)>(Enumerable.Range(0, 6).Select(i => (i, true))));
        // count, then (int, bool) blocks of 5 bytes: the bool of the fourth set to 2.
        setBytes[4 + 3 * 5 + 4] = 2;
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<HashSet<(int, bool)>>(setBytes));
        var set = new HashSet<(int, bool)>();
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(setBytes, ref set));
        Assert.AreEqual(0, set.Count);
        Assert.IsTrue(set.Add((1, true)));

        var mapBytes = NinoSerializer.Serialize(Enumerable.Range(0, 6).ToDictionary(i => i, i => (true, i)));
        // count, then pairs of 4 + 5 bytes: the bool of the third value set to 7.
        mapBytes[4 + 2 * 9 + 4] = 7;
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<Dictionary<int, (bool, int)>>(mapBytes));
        var map = new Dictionary<int, (bool, int)>();
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(mapBytes, ref map));
        Assert.AreEqual(0, map.Count);
        map[1] = (true, 1);
        Assert.AreEqual(1, map.Count);
    }
}
