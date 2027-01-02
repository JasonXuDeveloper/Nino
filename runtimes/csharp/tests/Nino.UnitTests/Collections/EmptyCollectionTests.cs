using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.UnitTests.UserCollections;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Empty collections skip the out-of-line element loops (NinoRuns.Read, the dictionary, set and enumerable writes)
/// and build no immutable builder: the same bytes as before, and the same values back.
/// </summary>
[TestClass]
public class EmptyCollectionTests
{
    private static readonly byte[] EmptyBytes = NinoSerializer.Serialize(Array.Empty<int>());

    private static T Check<T>(T value) where T : class
    {
        var bytes = NinoSerializer.Serialize(value);
        CollectionAssert.AreEqual(EmptyBytes, bytes, typeof(T).Name);
        var back = NinoDeserializer.Deserialize<T>(bytes);
        Assert.IsNotNull(back, typeof(T).Name);
        CollectionAssert.AreEqual(EmptyBytes, NinoSerializer.Serialize(back), typeof(T).Name);
        return back;
    }

    [TestMethod]
    public void EmptyCollectionsRoundTrip()
    {
        Assert.AreEqual(0, Check(new List<InlineNote>()).Count);
        Assert.AreEqual(0, Check(new InlineNote[0]).Length);
        Assert.AreEqual(0, Check(new HashSet<string>()).Count);
        Assert.AreEqual(0, Check(new Dictionary<string, InlineNote>()).Count);
        Assert.AreEqual(0, Check(new Dictionary<int, int>()).Count);
#if NET6_0_OR_GREATER && !NINO_CORE_NETSTANDARD // PriorityQueue: .NET 6+ builds of Nino.Core only
        Assert.AreEqual(0, Check(new PriorityQueue<string, int>()).Count);
#endif
        Assert.AreEqual(0, Check<IList<InlineNote>>(new List<InlineNote>()).Count);
        Assert.AreEqual(0, Check<IReadOnlyCollection<string>>(new HashSet<string>()).Count);
        Assert.AreSame(ImmutableHashSet<string>.Empty, Check(ImmutableHashSet<string>.Empty));
        Assert.AreSame(ImmutableSortedSet<string>.Empty, Check(ImmutableSortedSet<string>.Empty));
        Assert.AreSame(ImmutableDictionary<string, InlineNote>.Empty, Check(ImmutableDictionary<string, InlineNote>.Empty));
        Assert.AreSame(ImmutableSortedDictionary<string, InlineNote>.Empty,
            Check(ImmutableSortedDictionary<string, InlineNote>.Empty));
    }

    /// <summary>Maps of strings are made by the call that fills them, except for an empty one.</summary>
    [TestMethod]
    public void EmptyStringMapsTakePairs()
    {
        CheckMap(new Dictionary<string, int>(), "key", 1);
        CheckMap(new Dictionary<string, string>(), "key", "value");
        CheckMap(new Dictionary<int, string>(), 1, "value");
    }

    private static void CheckMap<TKey, TValue>(Dictionary<TKey, TValue> empty, TKey key, TValue value)
    {
        var back = Check(empty);
        Assert.AreEqual(0, back.Count);
        Assert.AreSame(EqualityComparer<TKey>.Default, back.Comparer);
        back.Add(key, value);
        Assert.AreEqual(value, back[key]);

        var refilled = NinoDeserializer.Deserialize<Dictionary<TKey, TValue>>(EmptyBytes);
        var same = refilled;
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(back), ref refilled);
        Assert.AreSame(same, refilled);
        CollectionAssert.AreEqual(back.ToArray(), refilled.ToArray());
    }

    /// <summary>A map reaches the caller's slot once it is complete, whichever call made it.</summary>
    [TestMethod]
    public void RejectedMapsLeaveTheSlotNull()
    {
        CheckRejected(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 });
        CheckRejected(new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        CheckRejected(new Dictionary<int, string> { [1] = "1", [2] = "2" });
        CheckRejected(new Dictionary<int, int> { [1] = 1, [2] = 2 });
        CheckRejected(new CaseInsensitiveDictionary { ["a"] = 1, ["b"] = 2 });
    }

    private static void CheckRejected<T>(T map) where T : class
    {
        var bytes = NinoSerializer.Serialize(map);
        T slot = null;
        for (int length = 0; length < bytes.Length; length++)
        {
            var cut = bytes.AsSpan(0, length).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(cut, ref slot));
            Assert.IsNull(slot, $"{typeof(T).Name} cut at {length}");
        }

        NinoDeserializer.Deserialize(bytes, ref slot);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(slot));
    }

    [TestMethod]
    public void EmptyReadIntoExistingClearsIt()
    {
        var list = new List<InlineNote> { new() { Id = 1 } };
        NinoDeserializer.Deserialize(EmptyBytes, ref list);
        Assert.AreEqual(0, list.Count);
        var set = new HashSet<string> { "a" };
        NinoDeserializer.Deserialize(EmptyBytes, ref set);
        Assert.AreEqual(0, set.Count);
        var dictionary = new Dictionary<string, InlineNote> { ["a"] = new() };
        NinoDeserializer.Deserialize(EmptyBytes, ref dictionary);
        Assert.AreEqual(0, dictionary.Count);
    }
}
