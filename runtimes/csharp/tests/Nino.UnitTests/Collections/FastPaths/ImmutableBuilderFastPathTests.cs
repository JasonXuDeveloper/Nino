using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Immutable;
using static Nino.UnitTests.CollectionFastPathFixtures;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Immutable builders written from the array or the tree they hold (BuilderFields) and read as their collections are
/// built: a write leaves the builder as it was, a read keeps the old builder's comparers.
/// </summary>
[TestClass]
public class ImmutableBuilderFastPathTests
{
    [TestMethod]
    public void WriteLeavesTheBuilderAsItWas()
    {
        var array = ImmutableArray.CreateBuilder<string>(16);
        array.AddRange(new[] { "first", "second", "unused" });
        array.RemoveAt(2);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(new[] { "first", "second" }), NinoSerializer.Serialize(array));
        Assert.AreEqual(16, array.Capacity);

        // An enumerator opened before the write goes on: no version moved, no node was replaced.
        var list = ImmutableList.CreateRange(array).ToBuilder();
        list.Add("third");
        using var iterator = list.GetEnumerator();
        Assert.IsTrue(iterator.MoveNext());
        CollectionAssert.AreEqual(NinoSerializer.Serialize(list.ToArray()), NinoSerializer.Serialize(list));
        Assert.IsTrue(iterator.MoveNext());
        list.Add("fourth");
        Assert.AreEqual(4, list.Count);
    }

    [TestMethod]
    public void ReadBuilderChangesWithoutChangingWhatItMade()
    {
        var items = Enumerable.Range(0, 1000).Select(i => "s" + i.ToString("D4")).ToArray();
        var list = Read(ImmutableList.CreateRange(items).ToBuilder());
        var set = Read(ImmutableSortedSet.CreateRange(items).ToBuilder());
        var array = Read(ImmutableArray.CreateRange(items).ToBuilder());
        var (frozenList, frozenSet, frozenArray) = (list.ToImmutable(), set.ToImmutable(), array.ToImmutable());
        for (int i = 0; i < 500; i++)
        {
            list.RemoveAt(i);
            Assert.IsTrue(set.Remove(items[2 * i]));
            array[i] = "changed";
        }

        array.Add("last");
        CollectionAssert.AreEqual(items.Where((_, i) => i % 2 == 1).ToArray(), list.ToArray());
        CollectionAssert.AreEqual(list.ToArray(), set.ToArray());
        Assert.AreEqual(1001, array.Count);
        CollectionAssert.AreEqual(items, frozenList.ToArray());
        CollectionAssert.AreEqual(items, frozenSet.ToArray());
        CollectionAssert.AreEqual(items, frozenArray.ToArray());
    }

    private static T Read<T>(T value) => NinoDeserializer.Deserialize<T>(NinoSerializer.Serialize(value));

    [TestMethod]
    public void ReadKeepsTheComparersOfTheBuilderItReplaces()
    {
        var ignoreCase = StringComparer.OrdinalIgnoreCase;
        var twice = NinoSerializer.Serialize(new[] { "a", "b", "A" });
        var once = NinoSerializer.Serialize(new[] { "b", "a" });

        var hashed = ImmutableHashSet.CreateRange(ignoreCase, new[] { "old" }).ToBuilder();
        Rejected(twice, ref hashed, set => set.Contains("OLD"));
        NinoDeserializer.Deserialize(once, ref hashed);
        Assert.AreSame(ignoreCase, hashed.KeyComparer);
        Assert.IsTrue(hashed.Count == 2 && hashed.Contains("A"));

        var sorted = ImmutableSortedSet.CreateRange(ignoreCase, new[] { "old" }).ToBuilder();
        Rejected(twice, ref sorted, set => set.Contains("OLD"));
        NinoDeserializer.Deserialize(once, ref sorted);
        Assert.AreSame(ignoreCase, sorted.KeyComparer);
        CollectionAssert.AreEqual(new[] { "a", "b" }, sorted.ToArray());

        var pairsTwice = NinoSerializer.Serialize(new[] { KeyValuePair.Create("a", "x"), KeyValuePair.Create("A", "x") });
        var pairsOnce = NinoSerializer.Serialize(new[] { KeyValuePair.Create("b", "y"), KeyValuePair.Create("a", "x") });

        var map = ImmutableDictionary.Create<string, string>(ignoreCase, ignoreCase).Add("old", "value").ToBuilder();
        Rejected(pairsTwice, ref map, builder => builder["OLD"] == "value");
        NinoDeserializer.Deserialize(pairsOnce, ref map);
        Assert.AreSame(ignoreCase, map.KeyComparer);
        Assert.AreSame(ignoreCase, map.ValueComparer);
        Assert.AreEqual("x", map["A"]);

        var sortedMap = ImmutableSortedDictionary.Create<string, string>(ignoreCase, ignoreCase).Add("old", "value")
            .ToBuilder();
        Rejected(pairsTwice, ref sortedMap, builder => builder["OLD"] == "value");
        NinoDeserializer.Deserialize(pairsOnce, ref sortedMap);
        Assert.AreSame(ignoreCase, sortedMap.KeyComparer);
        Assert.AreSame(ignoreCase, sortedMap.ValueComparer);
        Assert.AreEqual("a", sortedMap.First().Key);
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(300)]
    public void RepeatedKeysAndTruncatedDataKeepTheOldBuilder(int count)
    {
        var ints = Enumerable.Range(0, count).ToArray();
        var pairs = ints.Select(i => KeyValuePair.Create(i, "v" + i)).ToArray();
        foreach (var bytes in new[] { ints[..^1].Append(0).ToArray(), ints }
                     .Select((items, i) => NinoSerializer.Serialize(items)[..^i]))
        {
            var hashed = ImmutableHashSet.Create(-1).ToBuilder();
            Rejected(bytes, ref hashed, set => set.Contains(-1));
            var sorted = ImmutableSortedSet.Create(-1).ToBuilder();
            Rejected(bytes, ref sorted, set => set.Contains(-1));
        }

        foreach (var bytes in new[] { pairs[..^1].Append(pairs[0]).ToArray(), pairs }
                     .Select((items, i) => NinoSerializer.Serialize(items)[..^i]))
        {
            var map = ImmutableDictionary<int, string>.Empty.Add(-1, "old").ToBuilder();
            Rejected(bytes, ref map, builder => builder[-1] == "old");
            var sortedMap = ImmutableSortedDictionary<int, string>.Empty.Add(-1, "old").ToBuilder();
            Rejected(bytes, ref sortedMap, builder => builder[-1] == "old");
        }

        var list = ImmutableList.Create(-1).ToBuilder();
        Rejected(NinoSerializer.Serialize(ints)[..^1], ref list, builder => builder[0] == -1);
        var array = ImmutableArray.Create(-1).ToBuilder();
        Rejected(NinoSerializer.Serialize(ints)[..^1], ref array, builder => builder[0] == -1);
    }

    private static void Rejected<TBuilder>(byte[] bytes, ref TBuilder builder, Func<TBuilder, bool> keeps)
        where TBuilder : class
    {
        var read = builder;
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref read), typeof(TBuilder).ToString());
        Assert.AreSame(builder, read, typeof(TBuilder).ToString());
        Assert.IsTrue(keeps(read), typeof(TBuilder).ToString());
    }

    /// <summary>An element's formatter that reaches the builder: its write fails, as its enumerator would.</summary>
    [TestMethod]
    [DataRow(2)]
    [DataRow(2000)]
    public void BuilderChangedByAnElementsFormatterIsRejected(int count)
    {
        var items = Enumerable.Range(0, count).ToArray();
        var pairs = items.Select(i => KeyValuePair.Create(i, i)).ToArray();
        var array = ImmutableArray.CreateRange(items).ToBuilder();
        Changed(array, default(ImmutableSequenceBuilderFormatter<ImmutableArray<int>.Builder, int, HookedFormatter>),
            () => array.Add(-1));
        var list = ImmutableList.CreateRange(items).ToBuilder();
        Changed(list, default(ImmutableSequenceBuilderFormatter<ImmutableList<int>.Builder, int, HookedFormatter>),
            () => list.Add(-1));
        var set = ImmutableHashSet.CreateRange(items).ToBuilder();
        Changed(set, default(ImmutableSequenceBuilderFormatter<ImmutableHashSet<int>.Builder, int, HookedFormatter>),
            () => set.Remove(1));
        var sorted = ImmutableSortedSet.CreateRange(items).ToBuilder();
        Changed(sorted,
            default(ImmutableSequenceBuilderFormatter<ImmutableSortedSet<int>.Builder, int, HookedFormatter>),
            () => sorted.Remove(1));
        var map = ImmutableDictionary.CreateRange(pairs).ToBuilder();
        Changed(map, default(ImmutableMapBuilderFormatter<ImmutableDictionary<int, int>.Builder, int, int,
            UnmanagedFormatter<int>, HookedFormatter>), () => map[-1] = 1);
        var sortedMap = ImmutableSortedDictionary.CreateRange(pairs).ToBuilder();
        Changed(sortedMap, default(ImmutableMapBuilderFormatter<ImmutableSortedDictionary<int, int>.Builder, int, int,
            UnmanagedFormatter<int>, HookedFormatter>), () => sortedMap[-1] = 1);
    }

    private static void Changed<TBuilder, TFormatter>(TBuilder builder, TFormatter formatter, Action change)
        where TFormatter : struct, INinoFormatter<TBuilder>
    {
        HookedFormatter.Hook = change;
        try
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
            {
                var writer = new Writer(new NinoArrayBufferWriter());
                formatter.Serialize(builder, ref writer);
            }, typeof(TBuilder).ToString());
        }
        finally
        {
            HookedFormatter.Hook = null;
        }
    }
}
