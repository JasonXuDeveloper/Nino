using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

[NinoType(format: NinoFormat.VersionTolerant)]
public class ReuseHolder
{
    public Dictionary<int, string> Names;
    public Dictionary<string, ReuseItem> Items;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public class ReuseItem
{
    public int Value;
    public List<int> Data;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class ReuseRow
{
    public int Value;
    public List<int> Data;
}

/// <summary><see cref="ReuseRow"/> as an older version wrote it.</summary>
[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class ReuseRowV1
{
    public int Value;
}

/// <summary>As <see cref="ReuseRow"/>, without a reference.</summary>
[NinoType(format: NinoFormat.VersionTolerant)]
public struct ReusePoint
{
    public int Value;
    public long Extra;
}

/// <summary><see cref="ReusePoint"/> as an older version wrote it.</summary>
[NinoType(format: NinoFormat.VersionTolerant)]
public struct ReusePointV1
{
    public int Value;
}

public class ReuseItemList : List<ReuseItem>
{
}

/// <summary>Reuse deserialization reuses dictionaries in place, merging by key.</summary>
[TestClass]
public class RefReuseTests
{
    [TestMethod]
    public void RawDictionaryReuseHandlesOrderedAndReorderedKeys()
    {
        var target = new Dictionary<int, int>();
        var incoming = new Dictionary<int, int>();
        for (int i = 0; i < 100; i++)
        {
            target.Add(i, i);
            incoming.Add(i, -i);
        }

        var original = target;
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(incoming), ref target);
        Assert.AreSame(original, target);
        for (int i = 0; i < 100; i++)
            Assert.AreEqual(-i, target[i]);

        incoming.Clear();
        for (int i = 100; i > 0; i--)
            incoming.Add(i, i + 1);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(incoming), ref target);
        Assert.AreSame(original, target);
        Assert.IsFalse(target.ContainsKey(0));
        Assert.AreEqual(100, target.Count);
        foreach (var item in incoming)
            Assert.AreEqual(item.Value, target[item.Key]);
    }

    [TestMethod]
    public void StringKeyReuseCanFallBackAfterAnOrderedPrefix()
    {
        var first = new string('a', 8);
        var target = new Dictionary<string, long> { [first] = 1, ["beta"] = 2, ["gamma"] = 3 };
        var original = target;
        var matching = new Dictionary<string, long> { ["aaaaaaaa"] = 4, ["beta"] = 5, ["gamma"] = 6 };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(matching), ref target);
        Assert.AreSame(original, target);
        Assert.AreEqual(4L, target[first]);
        Assert.AreSame(first, new List<string>(target.Keys)[0]);

        var changed = new Dictionary<string, long> { ["aaaaaaaa"] = 7, ["gamma"] = 8, ["delta"] = 9 };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(changed), ref target);
        Assert.AreSame(original, target);
        Assert.AreEqual(3, target.Count);
        Assert.IsFalse(target.ContainsKey("beta"));
        foreach (var item in changed)
            Assert.AreEqual(item.Value, target[item.Key]);
    }

    [TestMethod]
    public void DictionariesMergeByKey()
    {
        var keptItem = new ReuseItem { Value = 1, Data = new List<int> { 1 } };
        var keptList = keptItem.Data;
        var dropped = new ReuseItem { Value = 2 };
        var target = new ReuseHolder
        {
            Names = new Dictionary<int, string> { [1] = "one", [2] = "two", [3] = "three" },
            Items = new Dictionary<string, ReuseItem> { ["a"] = keptItem, ["b"] = dropped },
        };
        var names = target.Names;

        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new ReuseHolder
        {
            Names = new Dictionary<int, string> { [1] = "one", [4] = "four" },
            Items = new Dictionary<string, ReuseItem>
                { ["a"] = new() { Value = 10, Data = new List<int> { 7, 8 } }, ["c"] = new() { Value = 3 } },
        }), ref target);

        Assert.AreSame(names, target.Names);
        CollectionAssert.AreEquivalent(new[] { 1, 4 }, new List<int>(target.Names.Keys));
        Assert.AreEqual("one", target.Names[1]);
        Assert.AreEqual("four", target.Names[4]);

        Assert.AreEqual(2, target.Items.Count);
        Assert.AreSame(keptItem, target.Items["a"]);
        Assert.AreSame(keptList, keptItem.Data);
        Assert.AreEqual(10, keptItem.Value);
        CollectionAssert.AreEqual(new[] { 7, 8 }, keptItem.Data);
        Assert.AreEqual(3, target.Items["c"].Value);
        Assert.IsFalse(target.Items.ContainsKey("b"));
    }

    [TestMethod]
    public void StringValuesMergeByKey()
    {
        // Raw keys and strings (their own merge loop): unchanged strings kept, changed ones replaced, missing keys
        // removed, new ones added, in any order; data cut short is invalid.
        var one = new string('o', 1) + "ne";
        var target = new Dictionary<int, string> { [1] = one, [2] = "two", [3] = "three", [5] = "five" };
        var data = NinoSerializer.Serialize(new Dictionary<int, string> { [5] = "five!", [1] = "one", [4] = null, [3] = "3" });
        var dictionary = target;
        NinoDeserializer.Deserialize(data, ref target);
        Assert.AreSame(dictionary, target);
        Assert.AreSame(one, target[1]);
        CollectionAssert.AreEquivalent(new[] { 1, 3, 4, 5 }, new List<int>(target.Keys));
        Assert.AreEqual("five!", target[5]);
        Assert.AreEqual("3", target[3]);
        Assert.IsNull(target[4]);

        var same = new Dictionary<int, string> { [5] = "five!", [1] = "one", [4] = null, [3] = "3" };
        NinoDeserializer.Deserialize(data, ref same);
        CollectionAssert.AreEqual(new[] { 5, 1, 4, 3 }, new List<int>(same.Keys));
        for (int cut = 1; cut < data.Length; cut++)
        {
            var existing = new Dictionary<int, string> { [1] = "one" };
            Assert.ThrowsExactly<NinoDataException>(
                () => NinoDeserializer.Deserialize(new System.ReadOnlySpan<byte>(data, 0, cut), ref existing), $"{cut}");
        }
    }

    [TestMethod]
    public void RemovedDictionaryValuesAreRecycled()
    {
        var recycled = new List<ReuseItem>();
        NinoSettings.SetRecycler<ReuseItem>(recycled.Add);
        try
        {
            var dropped = new ReuseItem();
            var target = new ReuseHolder { Items = new Dictionary<string, ReuseItem> { ["a"] = new(), ["b"] = dropped } };
            NinoDeserializer.Deserialize(NinoSerializer.Serialize(new ReuseHolder
                { Items = new Dictionary<string, ReuseItem> { ["a"] = new() } }), ref target);
            CollectionAssert.AreEqual(new[] { dropped }, recycled);

            var items = target.Items;
            var first = items["a"];
            var second = new ReuseItem();
            items.Add("c", second);
            recycled.Clear();
            NinoDeserializer.Deserialize(NinoSerializer.Serialize(new ReuseHolder
                { Items = new Dictionary<string, ReuseItem>() }), ref target);
            Assert.AreSame(items, target.Items);
            Assert.AreEqual(0, items.Count);
            CollectionAssert.AreEqual(new[] { first, second }, recycled);
        }
        finally
        {
            NinoSettings.SetRecycler<ReuseItem>(null);
        }
    }

    [TestMethod]
    public void EmptyDataClearsTheDictionary()
    {
        var target = new ReuseHolder { Names = new Dictionary<int, string> { [1] = "a" } };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new ReuseHolder { Names = new Dictionary<int, string>() }), ref target);
        Assert.AreEqual(0, target.Names.Count);
    }

    [TestMethod]
    public void RepeatedKeyDoesNotKeepStaleEntries()
    {
        // The data repeats key 1 (as a dictionary written under another comparer can): the pair count matches the
        // dictionary's, but key 2 is gone, and the last value of key 1 wins.
        var bytes = NinoSerializer.Serialize(new List<KeyValuePair<int, string>>
            { new(1, "x"), new(1, "y") });
        var target = new Dictionary<int, string> { [1] = "a", [2] = "b" };
        NinoDeserializer.Deserialize(bytes, ref target);
        Assert.AreEqual(1, target.Count);
        Assert.AreEqual("y", target[1]);

        // The same keys in another order are merged in place without dropping anything.
        target = new Dictionary<int, string> { [2] = "b", [1] = "a" };
        var same = target;
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new Dictionary<int, string> { [1] = "c", [2] = "d" }),
            ref target);
        Assert.AreSame(same, target);
        Assert.AreEqual(2, target.Count);
        Assert.AreEqual("c", target[1]);
        Assert.AreEqual("d", target[2]);
    }

    [TestMethod]
    public void GrownListGetsNewElements()
    {
        // Slots past a list's count are never stale: grown elements are new instances, not ones dropped earlier.
        var list = new List<ReuseItem> { new() { Value = 1 }, new() { Value = 2 }, new() { Value = 3 } };
        var dropped = list[2];
        list.RemoveAt(2);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new List<ReuseItem>
            { new() { Value = 4 }, new() { Value = 5 }, new() { Value = 6 } }), ref list);
        Assert.AreEqual(3, list.Count);
        Assert.AreNotSame(dropped, list[2]);
        Assert.AreEqual(6, list[2].Value);
        Assert.AreEqual(3, dropped.Value);
    }

    [TestMethod]
    public void ReferenceRunsOfEveryShortLengthKeepTheirObjects()
    {
        static ReuseItem[] Items(int count, int seed) =>
            Enumerable.Range(0, count).Select(i => i % 5 == 3 ? null : new ReuseItem { Value = seed + i }).ToArray();

        static void Check(ReuseItem[] expected, IReadOnlyList<ReuseItem> before, IReadOnlyList<ReuseItem> read, string message)
        {
            Assert.AreEqual(expected.Length, read.Count, message);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual(expected[i]?.Value, read[i]?.Value, $"{message} [{i}]");
                if (expected[i] != null && i < before.Count && before[i] != null)
                    Assert.AreSame(before[i], read[i], $"{message} [{i}]");
            }
        }

        int[] lengths = { 0, 1, 2, 4, 9 };
        foreach (int length in lengths)
        {
            var expected = Items(length, 100);
            byte[] bytes = NinoSerializer.Serialize(expected);
            var none = new List<ReuseItem>();
            Check(expected, none, NinoDeserializer.Deserialize<ReuseItem[]>(bytes), $"new array of {length}");
            var fresh = NinoDeserializer.Deserialize<List<ReuseItem>>(bytes);
            Check(expected, none, fresh, $"new list of {length}");
            fresh.Add(new ReuseItem());
            Assert.AreEqual(length + 1, fresh.Count);
            Check(expected, none, NinoDeserializer.Deserialize<ReuseItemList>(bytes), $"new derived list of {length}");

            foreach (int existing in lengths)
            {
                string message = $"{length} into {existing}";
                var before = Items(existing, 1);
                var array = (ReuseItem[])before.Clone();
                NinoDeserializer.Deserialize(bytes, ref array);
                Check(expected, before, array, $"array: {message}");
                var list = before.ToList();
                var sameList = list;
                NinoDeserializer.Deserialize(bytes, ref list);
                Assert.AreSame(sameList, list, message);
                Check(expected, before, list, $"list: {message}");
                var derived = new ReuseItemList();
                derived.AddRange(before);
                var sameDerived = derived;
                NinoDeserializer.Deserialize(bytes, ref derived);
                Assert.AreSame(sameDerived, derived, message);
                Check(expected, before, derived, $"derived list: {message}");
            }
        }
    }

    [TestMethod]
    public void ARejectedReadLeavesNothingToTheNextOne()
    {
        // Elements are read into the collection's own slots, where those of a rejected read stay past its count: a
        // member the next data does not have is at its default, not what the rejected data gave it.
        CheckAll(i => new ReuseRow { Value = i, Data = new List<int> { i } }, i => new ReuseRowV1 { Value = i },
            row => row.Data == null ? row.Value : -1);
        CheckAll(i => new ReusePoint { Value = i, Extra = i }, i => new ReusePointV1 { Value = i },
            point => point.Extra == 0 ? point.Value : -1);

        static void CheckAll<TRow, TOlder>(Func<int, TRow> row, Func<int, TOlder> older, Func<TRow, int> read)
        {
            int[] numbers = { 1, 2, 3, 4 };
            TRow[] rows = numbers.Select(row).ToArray();
            TOlder[] olderRows = numbers.Select(older).ToArray();
            Check(new Stack<TRow>(8), rows, olderRows, stack => stack.Select(read));
            Check(new Queue<TRow>(8), rows, olderRows, queue => queue.Select(read));
            Check(new ReadOnlyCollectionBuilder<TRow>(8), rows, olderRows, builder => builder.Select(read));
            Check(new SortedList<int, TRow>(8), numbers.ToDictionary(i => i, row), numbers.ToDictionary(i => i, older),
                list => list.Values.Select(read));
            Check(new Dictionary<int, TRow>(8), numbers.ToDictionary(i => i, row), numbers.ToDictionary(i => i, older),
                map => map.Values.Select(read));
        }

        static void Check<T, TRows, TOlder>(T target, TRows rows, TOlder older, Func<T, IEnumerable<int>> read)
        {
            byte[] data = NinoSerializer.Serialize(rows);
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize(data.AsSpan(0, data.Length - 1), ref target));
            Assert.AreEqual(0, read(target).Count(), typeof(T).ToString());
            NinoDeserializer.Deserialize(NinoSerializer.Serialize(older), ref target);
            CollectionAssert.AreEquivalent(new[] { 1, 2, 3, 4 }, read(target).ToArray(), typeof(T).ToString());
        }
    }

    [TestMethod]
    public void SetReadIntoIsRefilledAndStaysUsableWhenTheDataIsRejected()
    {
        // A plain set read into is cleared and filled through its entries, then linked (HashTables.Link), keeping its arrays.
        var set = new HashSet<int> { -1, -2, -3 };
        for (int i = 0; i < 1000; i++)
            set.Add(i + 10);
        var expected = new HashSet<int>();
        for (int i = 0; i < 500; i++)
            expected.Add(i * 7);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(expected), ref set);
        Assert.IsTrue(set.SetEquals(expected));
        Assert.IsFalse(set.Contains(-1));
        Assert.IsTrue(set.Add(-1) && set.Remove(-1));

        // A value twice, past the middle of the run: rejected part way, the set is left empty and consistent.
        var bytes = NinoSerializer.Serialize(new[] { 1, 2, 3, 4, 5, 6, 7, 3 });
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref set));
        Assert.AreEqual(0, set.Count);
        foreach (int value in new[] { 1, 2, 3 })
            Assert.IsTrue(set.Add(value));
        Assert.IsTrue(set.SetEquals(new[] { 1, 2, 3 }));
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3 }, new List<int>(set));
    }

    [TestMethod]
    public void SetOfNullablesReadIntoIsRefilledAndStaysUsableWhenTheDataIsRejected()
    {
        // Slots (raw int?) read into a plain set: cleared and filled directly where slots are memory, as raw values.
        var set = new HashSet<int?> { -1, null, -3 };
        for (int i = 0; i < 1000; i++)
            set.Add(i + 10);
        var expected = new HashSet<int?> { null };
        for (int i = 0; i < 500; i++)
            expected.Add(i * 7);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(expected), ref set);
        Assert.IsTrue(set.SetEquals(expected));
        Assert.IsFalse(set.Contains(-1));
        Assert.IsTrue(set.Add(-1) && set.Remove(-1));

        var bytes = NinoSerializer.Serialize(new int?[] { 1, 2, null, 4, 5, 6, 7, null });
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref set));
        Assert.AreEqual(0, set.Count);
        foreach (int? value in new int?[] { 1, null, 3 })
            Assert.IsTrue(set.Add(value));
        Assert.IsTrue(set.SetEquals(new int?[] { 1, null, 3 }));
        CollectionAssert.AreEquivalent(new int?[] { 1, null, 3 }, new List<int?>(set));
    }
}
