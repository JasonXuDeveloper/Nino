using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using static Nino.UnitTests.Rt;

namespace Nino.UnitTests;

/// <summary>A key whose hash code is one of 7: many keys share one, as keys built to collide do.</summary>
[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class FloodKey : IEquatable<FloodKey>
{
    public int Id;

    public bool Equals(FloodKey other) => other != null && other.Id == Id;

    public override bool Equals(object obj) => Equals(obj as FloodKey);

    public override int GetHashCode() => Id % 7;
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class FloodHolder
{
    public Dictionary<long, int> Map;
    public HashSet<long> Set;
    public Dictionary<long, string> Names;
    public Dictionary<FloodKey, int> Keyed;
    public HashSet<FloodKey> KeySet;
}

/// <summary>
/// A key without a hash code of its own: .NET hashes <see cref="A"/> alone, because of the padding after it.
/// </summary>
public struct PaddedKey
{
    public byte A;
    public int B;
}

public record struct PaddedRecord(byte A, int B);

/// <summary>A dictionary whose own type argument is not its key.</summary>
public class PaddedMap<TTag> : Dictionary<PaddedKey, int>
{
}

public sealed class PaddedKeyComparer : IEqualityComparer<PaddedKey>
{
    public static readonly PaddedKeyComparer Instance = new PaddedKeyComparer();

    public bool Equals(PaddedKey x, PaddedKey y) => x.A == y.A && x.B == y.B;

    public int GetHashCode(PaddedKey key) => key.A ^ key.B;
}

/// <summary>Members that start with a table of their own comparer.</summary>
[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class ComparedHolder
{
    public HashSet<PaddedKey> Set = new HashSet<PaddedKey>(PaddedKeyComparer.Instance);
    public Dictionary<PaddedKey, int> Map = new Dictionary<PaddedKey, int>(PaddedKeyComparer.Instance);
    public ConcurrentDictionary<PaddedKey, int> Concurrent { get; set; } =
        new ConcurrentDictionary<PaddedKey, int>(PaddedKeyComparer.Instance);
}

/// <summary>
/// Keys built so that they share a hash bucket (hash flooding) would make reading a hash table quadratic: more than
/// NinoSettings.MaxHashCollisions (100) of them in one bucket is invalid data, wherever the table is filled.
/// </summary>
[TestClass]
public class HashFloodingTests
{
    private const int Max = NinoSettings.DefaultMaxHashCollisions;

    /// <summary><paramref name="count"/> longs that all hash to <paramref name="hash"/> (long's hash: low ^ high).</summary>
    private static IEnumerable<long> Colliding(int count, int hash = 0) =>
        Enumerable.Range(1, count).Select(i => (long)i << 32 | (uint)(i ^ hash));

    // CoreCLR's ordinal string hash mixes alternating UTF-16 word pairs into two accumulators.
    // Vary the first word and cancel its effect on the third. The second accumulator stays fixed.
    private static string CollidingString(int index)
    {
        static uint Mix(uint value) => unchecked(((value << 5) | (value >> 27)) + value);
        const uint seed = (5381u << 16) + 5381u;
        uint first = (uint)index;
        uint third = Mix(Mix(seed) ^ first) ^ Mix(Mix(seed));
        return new string(MemoryMarshal.Cast<uint, char>(new uint[] { first, 0, third, 0 }));
    }

    private static IEqualityComparer<string> StoredComparer<T>(Dictionary<string, T> map) =>
        ObjectFields.At<IEqualityComparer<string>>(map, CollectionViews.DictionaryOffsets.Value.Comparer);

    [TestMethod]
    [DataRow(50)]
    [DataRow(101)]
    [DataRow(102)]
    [DataRow(500)]
    [DataRow(5000)]
    public void StringMapsSwitchToRuntimeInsertionOnCollisions(int count)
    {
        CheckStringMap(count, i => i);
        CheckStringMap(count, i => "value" + i);
    }

    private static void CheckStringMap<T>(int count, Func<int, T> value)
    {
        var expected = new Dictionary<string, T>(count);
        if (!HashTables.CanFillStringMap(expected, count))
            Assert.Inconclusive("This runtime uses guarded insertion from the first key.");
        var comparer = StoredComparer(expected);
        var keys = Enumerable.Range(0, count).Select(CollidingString).ToArray();
        int hash = comparer.GetHashCode(keys[0]);
        Assert.IsTrue(keys.All(k => comparer.GetHashCode(k) == hash));
        for (int i = 0; i < count; i++)
            expected.Add(keys[i], value(i));

        var data = NinoSerializer.Serialize(expected);
        var watch = Stopwatch.StartNew();
        var actual = NinoDeserializer.Deserialize<Dictionary<string, T>>(data);
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(2), $"{count} keys in {watch.Elapsed}");
        Assert.AreEqual(expected.Comparer.GetType(), actual.Comparer.GetType());
        Assert.AreEqual(StoredComparer(expected).GetType(), StoredComparer(actual).GetType());
        CollectionAssert.AreEqual(expected.ToArray(), actual.ToArray());
        for (int i = count; i < count + 128; i++)
        {
            string key = CollidingString(i);
            expected.Add(key, value(i));
            actual.Add(key, value(i));
        }
        Assert.AreEqual(StoredComparer(expected).GetType(), StoredComparer(actual).GetType());
        CollectionAssert.AreEqual(expected.ToArray(), actual.ToArray());
        foreach (var pair in expected)
            Assert.AreEqual(pair.Value, actual[pair.Key]);
    }

    [TestMethod]
    [DataRow(50)]
    [DataRow(500)]
    public void StringMapErrorsNeverPublishTheStagedEntries(int count)
    {
        var pairs = Enumerable.Range(0, count)
            .Select(i => new KeyValuePair<string, int>(CollidingString(i), i)).ToArray();
        foreach (string key in new[] { pairs[0].Key, null })
        {
            pairs[count - 1] = new KeyValuePair<string, int>(key, -1);
            var bytes = NinoSerializer.Serialize(pairs);
            Dictionary<string, int> result = null;
            var error = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref result));
            StringAssert.Contains(error.Message, key == null ? "null key" : "twice");
            Assert.IsNull(result);
            var previous = new System.Collections.ObjectModel.ReadOnlyDictionary<string, int>(
                new Dictionary<string, int> { ["old"] = 1 });
            var wrapper = previous;
            var wrappedError = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref wrapper));
            Assert.AreEqual(error.Message, wrappedError.Message);
            Assert.AreSame(previous, wrapper);
        }
    }

    internal static HashSet<int> CollidingInts(int count)
    {
        int capacity = new HashSet<int>().EnsureCapacity(count);
        return Enumerable.Range(1, count).Select(i => i * capacity).ToHashSet();
    }

    [TestMethod]
    public void RawSetsRejectDuplicatesAndEnforceTheBucketLimit()
    {
        CheckRawBuckets(count => Colliding(count).ToArray());
        CheckRawBuckets(count => CollidingInts(count).Select(value => (RawEnum)value).ToArray());
        CheckRawBuckets(count => Enumerable.Range(1, count).Select(value => new RawKey(value)).ToArray());
    }

    private static void CheckRawBuckets<T>(Func<int, T[]> colliding) where T : unmanaged
    {
        var within = colliding(Max + 1);
        var set = new HashSet<T>(within.Length);
        if (!HashTables.CanInsert(set, within.Length))
            Assert.Inconclusive("This runtime adds these keys through the public HashSet API.");
        ReadRawSet(RawBlock(within), ref set);
        CollectionAssert.AreEqual(within, set.ToArray());

        byte[] overLimit = RawBlock(colliding(Max + 2));
        var flood = Assert.ThrowsExactly<NinoDataException>(() => ReadRawSet(overLimit, ref set));
        StringAssert.Contains(flood.Message, "MaxHashCollisions");
        Assert.AreEqual(0, set.Count);

        byte[] duplicate = RawBlock(within.Take(4).Append(within[0]).ToArray());
        var repeated = Assert.ThrowsExactly<NinoDataException>(() => ReadRawSet(duplicate, ref set));
        StringAssert.Contains(repeated.Message, "twice");
        Assert.AreEqual(0, set.Count);
        Assert.IsTrue(set.Add(within[0]));
    }

    private static byte[] RawBlock<T>(T[] items) where T : unmanaged
    {
        using var buffer = new NinoArrayBufferWriter();
        var writer = new Writer(buffer);
        writer.Write<T>(items);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void ReadRawSet<T>(byte[] bytes, ref HashSet<T> set) where T : unmanaged
    {
        var reader = new Reader(bytes);
        default(HashSetFormatter<HashSet<T>, T, UnmanagedFormatter<T>>).Deserialize(ref reader, ref set);
    }

    private enum RawEnum { Zero }

    private readonly struct RawKey : IEquatable<RawKey>
    {
        private readonly int _value;

        public RawKey(int value) => _value = value;
        public bool Equals(RawKey other) => _value == other._value;
        public override bool Equals(object obj) => obj is RawKey other && Equals(other);
        public override int GetHashCode() => 0;
    }

    /// <summary>Checks that the data of <paramref name="value"/> is refused; the message.</summary>
    private static string Rejected<T>(T value)
    {
        var data = NinoSerializer.Serialize(value);
        var e = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<T>(data), typeof(T).Name);
        StringAssert.Contains(e.Message, "MaxHashCollisions");
        return e.Message;
    }

    [TestMethod]
    public void UpToTheLimitInOneBucketIsRead()
    {
        // The last key finds Max others in its bucket.
        var keys = Colliding(Max + 1).ToArray();
        Assert.AreEqual(Max + 1, RoundTrip(keys.ToDictionary(k => k, k => (int)k)).Count);
        Assert.AreEqual(Max + 1, RoundTrip(keys.ToHashSet()).Count);
        Assert.AreEqual(Max + 1, RoundTrip(CollidingInts(Max + 1)).Count);
        Assert.AreEqual(Max + 1, RoundTrip(keys.ToDictionary(k => k, k => k.ToString())).Count);
        var flood = Enumerable.Range(0, Max + 1).Select(i => new FloodKey { Id = i * 7 }).ToArray();
        var back = RoundTrip(flood.ToDictionary(k => k, k => k.Id));
        Assert.AreEqual(Max + 1, back.Count);
        Assert.AreEqual(14, back[new FloodKey { Id = 14 }]);
        Assert.AreEqual(Max + 1, RoundTrip(flood.ToHashSet()).Count);
        Assert.AreEqual(Max + 1, RoundTrip(keys.ToImmutableHashSet()).Count);
        Assert.AreEqual(Max + 1, RoundTrip(keys.ToImmutableDictionary(k => k, k => 1)).Count);
    }

    [TestMethod]
    public void MoreThanTheLimitInOneBucketIsInvalidData()
    {
        var keys = Colliding(Max + 2).ToArray();
        // Raw pairs and elements (filled directly), pairs read one by one, keys that are objects.
        Rejected(keys.ToDictionary(k => k, k => (int)k));
        Rejected(keys.ToHashSet());
        Rejected(CollidingInts(Max + 2));
        Rejected(keys.ToDictionary(k => k, k => k.ToString()));
        var flood = Enumerable.Range(0, Max + 2).Select(i => new FloodKey { Id = i * 7 }).ToArray();
        Rejected(flood.ToDictionary(k => k, k => k.Id));
        Rejected(flood.ToHashSet());
        Rejected(new FloodHolder { Keyed = flood.ToDictionary(k => k, k => 0) });
        Rejected(keys.ToLookup(k => k, k => 1));
        Rejected(keys.ToImmutableHashSet());
        Rejected(keys.ToImmutableDictionary(k => k, k => 1));
        Rejected<IDictionary<long, int>>(keys.ToDictionary(k => k, k => 0));
        // Pairs read into a new dictionary's entries, the buckets built after them (HashTables.Link).
        Rejected(keys.ToDictionary(k => k, k => (DispatchRoot)new DispatchSibling { A = (int)k }));
        Assert.AreEqual(Max + 1, RoundTrip(keys.Take(Max + 1).ToDictionary(k => k,
            k => (DispatchRoot)new DispatchMid { B = k.ToString() })).Count);
        Rejected<ISet<long>>(keys.ToHashSet());
    }

    /// <summary>1,000 keys of a program's own, whose first field takes two values: two hash codes (#644).</summary>
    private static PaddedKey[] PaddedKeys()
    {
        if (Type.GetType("Mono.Runtime") != null)
            Assert.Inconclusive("Mono hashes every field of a struct.");
        return Enumerable.Range(0, 1000).Select(i => new PaddedKey { A = (byte)(i % 2), B = i }).ToArray();
    }

    [TestMethod]
    public void TheMessageNamesAKeyThatInheritsItsHashCode()
    {
        var keys = PaddedKeys();
        var map = keys.ToDictionary(k => k, k => k.B);
        var derived = new PaddedMap<string>();
        foreach (var key in keys)
            derived.Add(key, key.B);
        foreach (string message in new[]
                 {
                     Rejected(keys.ToHashSet()),
                     Rejected(keys.Select(k => (PaddedKey?)k).ToHashSet()),
                     Rejected(map),
                     Rejected(keys.ToDictionary(k => k, k => k.B.ToString())),
                     Rejected(derived),
                     Rejected(new ConcurrentDictionary<PaddedKey, int>(map)),
                     Rejected(keys.ToLookup(k => k, k => k.B)),
                     Rejected(keys.ToImmutableHashSet()),
                     Rejected(keys.ToImmutableDictionary(k => k, k => k.B)),
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
                     Rejected(System.Collections.Frozen.FrozenSet.ToFrozenSet(keys)),
                     Rejected(System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(map)),
#endif
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
                     Rejected(new OrderedDictionary<PaddedKey, int>(map)),
#endif
                 })
            StringAssert.EndsWith(message, "keys whose hash code is poor. Nino.UnitTests.PaddedKey inherits " +
                "ValueType.GetHashCode, which may hash only its first field (NINO048): override GetHashCode and " +
                "Equals in it, or use a record struct.");
    }

    [TestMethod]
    public void TheMessageNamesNoKeyWithAHashCodeOfItsOwn()
    {
        var keys = Colliding(Max + 2).ToArray();
        foreach (string message in new[]
                 {
                     Rejected(keys.ToHashSet()),
                     Rejected(keys.ToImmutableHashSet()),
                     Rejected(CollidingInts(Max + 2).Select(value => (DayOfWeek)value).ToHashSet()),
                     Rejected(Enumerable.Range(0, Max + 2).Select(i => new FloodKey { Id = i * 7 }).ToHashSet()),
                     Rejected(Enumerable.Range(0, Max + 2).Select(i => new RawKey(i)).ToHashSet()),
                     Rejected(Enumerable.Range(0, Max + 2).Select(i => new RawKey(i)).ToImmutableHashSet()),
                     // A tuple hashes its items, whatever their hash codes are worth.
                     Rejected(PaddedKeys().Select(k => (k, 1)).ToHashSet()),
                 })
            StringAssert.EndsWith(message, "keys whose hash code is poor.");
    }

    [TestMethod]
    public void ARecordStructOrAComparerReadsTheSameKeysBack()
    {
        var keys = PaddedKeys();
        var records = keys.Select(k => new PaddedRecord(k.A, k.B)).ToHashSet();
        Assert.IsTrue(records.SetEquals(RoundTrip(records)));

        // The data of the plain struct, refused above, is as good: a hash code changes no byte.
        var data = NinoSerializer.Serialize(keys.ToHashSet());
        Assert.IsTrue(records.SetEquals(NinoDeserializer.Deserialize<HashSet<PaddedRecord>>(data)));
        var compared = new HashSet<PaddedKey>(PaddedKeyComparer.Instance);
        NinoDeserializer.Deserialize(data, ref compared);
        Assert.AreSame(PaddedKeyComparer.Instance, compared.Comparer);
        Assert.IsTrue(compared.SetEquals(keys));

        // A read into a new instance fills the tables its members start with, comparer and all.
        var holder = new ComparedHolder();
        foreach (var key in keys)
        {
            holder.Set.Add(key);
            holder.Map.Add(key, key.B);
            holder.Concurrent.TryAdd(key, key.B);
        }

        var back = RoundTrip(holder);
        Assert.AreSame(PaddedKeyComparer.Instance, back.Set.Comparer);
        Assert.AreSame(PaddedKeyComparer.Instance, back.Map.Comparer);
        Assert.IsTrue(back.Set.SetEquals(keys));
        Assert.AreEqual(keys.Length, back.Map.Count);
        Assert.AreEqual(keys.Length, back.Concurrent.Count);
        foreach (var key in keys)
            Assert.IsTrue(back.Map[key] == key.B && back.Concurrent[key] == key.B);
    }

    [TestMethod]
    public void ExistingTablesAreCheckedToo()
    {
        var data = NinoSerializer.Serialize(Colliding(Max + 2).ToDictionary(k => k, k => 1));
        // Refilled through its own comparer (by the dictionary itself): its buckets are walked afterwards.
        var existing = new Dictionary<long, int>(new LongComparer()) { [5] = 5 };
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref existing));
        var set = new HashSet<long>(new LongComparer()) { 5 };
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(NinoSerializer.Serialize(Colliding(Max + 2).ToHashSet()), ref set));
        // Raw keys and strings, merged by their own loop.
        var strings = new Dictionary<long, string> { [5] = "5" };
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(
            NinoSerializer.Serialize(Colliding(Max + 2).ToDictionary(k => k, k => "v")), ref strings));
        var holder = new FloodHolder { Map = new Dictionary<long, int> { [1] = 1 } };
        var flooded = NinoSerializer.Serialize(new FloodHolder { Map = Colliding(Max + 2).ToDictionary(k => k, k => 1) });
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(flooded, ref holder));
    }

    [TestMethod]
    public void ExistingDictionaryIsRefilledThroughItsComparer()
    {
        // Raw pairs read into a dictionary with its own comparer are hashed by that comparer, not filled as a new one.
        var dictionary = new Dictionary<int, int>(new ModuloComparer()) { [1] = 1 };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new Dictionary<int, int> { [3] = 30, [4] = 40 }),
            ref dictionary);
        Assert.AreEqual(2, dictionary.Count);
        Assert.AreEqual(30, dictionary[13]);
        Assert.AreEqual(40, dictionary[24]);
    }

    [TestMethod]
    public void ManyKeysInFullBucketsReadInLinearTime()
    {
        // 50,000 keys, Max + 1 per hash code: every bucket as full as the limit allows. Each key walks at most Max
        // others, so the read takes about Max times as long as with spread keys, not quadratic time (with 50,000 in
        // one bucket: about 25 times longer again). Generous bounds, for slow CI machines.
        const int perHash = Max + 1, hashes = 495;
        // Hash codes 0 to 494: each its own bucket in a table of 50,000.
        var keys = Enumerable.Range(0, hashes).SelectMany(h => Colliding(perHash, h)).ToArray();
        Assert.AreEqual(hashes * perHash, keys.Distinct().Count());
        var map = NinoSerializer.Serialize(keys.ToDictionary(k => k, k => 1));
        var set = NinoSerializer.Serialize(keys.ToHashSet());
        NinoDeserializer.Deserialize<Dictionary<long, int>>(map);
        var watch = Stopwatch.StartNew();
        Assert.AreEqual(keys.Length, NinoDeserializer.Deserialize<Dictionary<long, int>>(map).Count);
        Assert.AreEqual(keys.Length, NinoDeserializer.Deserialize<HashSet<long>>(set).Count);
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");

        // All in one bucket: rejected after Max + 2 keys, at once.
        var flood = NinoSerializer.Serialize(Colliding(50_000).ToDictionary(k => k, k => 1));
        watch.Restart();
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<long, int>>(flood));
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}");
    }

    [TestMethod]
    public void ConcurrentDictionariesAreCheckedToo()
    {
        // Its buckets are walked through its private table, where this runtime's layout was found (.NET 8+ here).
        Assert.IsTrue(ConcurrentTables.Plan<long, int>.Walks);
        Assert.IsTrue(ConcurrentTables.Plan<FloodKey, int>.Walks);
        // String keys are left to the runtime, which switches to a randomized comparer itself.
        Assert.IsFalse(ConcurrentTables.Plan<string, int>.Walks);
        // A new one is built here, its buckets counted as they fill.
        Assert.IsTrue(ConcurrentTables.Plan<long, int>.Builds);
        Assert.IsTrue(ConcurrentTables.Plan<long, string>.Builds);
        Assert.IsTrue(ConcurrentTables.Plan<FloodKey, int>.Builds);
        Assert.IsFalse(ConcurrentTables.Plan<string, int>.Builds);

        var keys = Colliding(Max + 1).ToArray();
        var back = RoundTrip(new ConcurrentDictionary<long, int>(keys.ToDictionary(k => k, k => (int)k)));
        Assert.AreEqual(Max + 1, back.Count);
        foreach (long key in keys)
            Assert.AreEqual((int)key, back[key]);
        var flood = Enumerable.Range(0, Max + 1).Select(i => new FloodKey { Id = i * 7 }).ToArray();
        var keyed = RoundTrip(new ConcurrentDictionary<FloodKey, int>(flood.ToDictionary(k => k, k => k.Id)));
        Assert.AreEqual(Max + 1, keyed.Count);
        Assert.AreEqual(14, keyed[new FloodKey { Id = 14 }]);
        // Still a dictionary that grows and takes concurrent writers as one built by its constructor does.
        for (int i = 0; i < 1000; i++)
            back.TryAdd(-i - 1, i);
        Assert.AreEqual(Max + 1001, back.Count);

        keys = Colliding(Max + 2).ToArray();
        Rejected(new ConcurrentDictionary<long, int>(keys.ToDictionary(k => k, k => 0)));
        Rejected(new ConcurrentDictionary<long, string>(keys.ToDictionary(k => k, k => k.ToString())));
        flood = Enumerable.Range(0, Max + 2).Select(i => new FloodKey { Id = i * 7 }).ToArray();
        Rejected(new ConcurrentDictionary<FloodKey, int>(flood.ToDictionary(k => k, k => 0)));

        // Read into an existing one (through its TryAdd), also with its own comparer.
        var data = NinoSerializer.Serialize(new ConcurrentDictionary<long, int>(keys.ToDictionary(k => k, k => 1)));
        var existing = new ConcurrentDictionary<long, int>(new LongComparer()) { [5] = 5 };
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref existing));
        Assert.IsTrue(existing.IsEmpty);
        var plain = new ConcurrentDictionary<long, int> { [5] = 5 };
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref plain));
        Assert.IsTrue(plain.IsEmpty);
        // The interface formatter drops a non-Dictionary instance before trying to read its replacement.
        IDictionary<long, int> asInterface = new ConcurrentDictionary<long, int>();
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref asInterface));
        Assert.IsNull(asInterface);
    }

    [TestMethod]
    public void ConcurrentDictionariesCountBucketsNotOnlyEqualHashCodes()
    {
        // Distinct hash codes, one bucket: multiples of the bucket count the dictionary is made with for that many.
        int buckets = ConcurrentTables.BucketsOf(ConcurrentTables.Create<int, int>(Max + 1)).Length;
        var keys = Enumerable.Range(0, Max + 1).Select(i => i * buckets).ToArray();
        Assert.AreEqual(Max + 1, RoundTrip(new ConcurrentDictionary<int, int>(keys.ToDictionary(k => k, k => k))).Count);
        buckets = ConcurrentTables.BucketsOf(ConcurrentTables.Create<int, int>(Max + 2)).Length;
        keys = Enumerable.Range(0, Max + 2).Select(i => i * buckets).ToArray();
        Rejected(new ConcurrentDictionary<int, int>(keys.ToDictionary(k => k, k => k)));
    }

    [TestMethod]
    public void ConcurrentDictionariesBuiltHereWorkAsBuiltByTheirConstructor()
    {
        // A key repeated far into the data, with references in the nodes.
        var pairs = Enumerable.Range(0, 60).Select(i => new KeyValuePair<long, string>(i, "v" + i)).ToList();
        pairs.Add(new KeyValuePair<long, string>(37, "again"));
        var e = Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<ConcurrentDictionary<long, string>>(NinoSerializer.Serialize(pairs.ToArray())));
        StringAssert.Contains(e.Message, "twice");

        const int count = 5000;
        var source = new ConcurrentDictionary<long, string>(
            Enumerable.Range(0, count).ToDictionary(i => (long)i * 31, i => "v" + i));
        var data = NinoSerializer.Serialize(source);
        var built = new List<ConcurrentDictionary<long, string>>();
        for (int i = 0; i < 20; i++)
        {
            built.Add(NinoDeserializer.Deserialize<ConcurrentDictionary<long, string>>(data));
            GC.Collect(2, GCCollectionMode.Forced, true, true);
        }

        foreach (var dictionary in built)
        {
            Assert.AreEqual(count, dictionary.Count);
            CollectionAssert.AreEquivalent(source.ToList(), dictionary.ToList());
        }

        // Removes, updates and concurrent adds that grow the table.
        var read = built[0];
        for (long i = 0; i < count; i += 2)
            Assert.IsTrue(read.TryRemove(i * 31, out var removed) && removed == "v" + i);
        read.AddOrUpdate(31, "new", (_, _) => "updated");
        Assert.AreEqual("updated", read[31]);
        System.Threading.Tasks.Parallel.For(0, 40_000, i => Assert.IsTrue(read.TryAdd(-i - 1, "n" + i)));
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        Assert.AreEqual(count / 2 + 40_000, read.Count);
        for (long i = 0; i < count; i++)
            Assert.AreEqual(i % 2 == 1, read.ContainsKey(i * 31));
        for (int i = 0; i < 40_000; i++)
            Assert.AreEqual("n" + i, read[-i - 1]);
    }

    [TestMethod]
    public void ConcurrentDictionaryInFullBucketsReadsInLinearTime()
    {
        const int perHash = Max + 1, hashes = 495;
        var keys = Enumerable.Range(0, hashes).SelectMany(h => Colliding(perHash, h)).ToArray();
        var map = NinoSerializer.Serialize(new ConcurrentDictionary<long, int>(keys.ToDictionary(k => k, k => 1)));
        NinoDeserializer.Deserialize<ConcurrentDictionary<long, int>>(map);
        var watch = Stopwatch.StartNew();
        Assert.AreEqual(keys.Length, NinoDeserializer.Deserialize<ConcurrentDictionary<long, int>>(map).Count);
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");

        // All in one bucket: rejected after Max + 2 keys, at once (not after 50,000 keys walked 25,000 each). A
        // dictionary's bytes are a concurrent one's.
        var flood = NinoSerializer.Serialize(Colliding(50_000).ToDictionary(k => k, k => 1));
        watch.Restart();
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<ConcurrentDictionary<long, int>>(flood));
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}");
    }

    private sealed class LongComparer : IEqualityComparer<long>
    {
        public bool Equals(long x, long y) => x == y;
        public int GetHashCode(long value) => value.GetHashCode();
    }

    private sealed class ModuloComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => x % 10 == y % 10;
        public int GetHashCode(int value) => value % 10;
    }
}
