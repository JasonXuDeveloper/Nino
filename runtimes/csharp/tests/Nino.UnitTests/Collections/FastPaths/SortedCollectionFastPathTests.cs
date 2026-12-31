using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nino.Immutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using static Nino.UnitTests.Rt;

#nullable disable
namespace Nino.UnitTests;

public class CaseInsensitiveSortedDictionary : SortedDictionary<string, int>
{
    public CaseInsensitiveSortedDictionary() : base(StringComparer.OrdinalIgnoreCase)
    {
    }
}

public class CaseInsensitiveSortedList : SortedList<string, int>
{
    public CaseInsensitiveSortedList() : base(StringComparer.OrdinalIgnoreCase)
    {
    }
}

public class DescendingSortedSet : SortedSet<int>
{
    public DescendingSortedSet() : base(Comparer<int>.Create((a, b) => b.CompareTo(a)))
    {
    }
}

public class DescendingSortedList : SortedList<int, string>
{
    public DescendingSortedList() : base(Comparer<int>.Create((a, b) => b.CompareTo(a)))
    {
    }
}

public class CaseInsensitiveConcurrentDictionary : ConcurrentDictionary<string, int>
{
    public CaseInsensitiveConcurrentDictionary() : base(StringComparer.OrdinalIgnoreCase)
    {
    }
}

/// <summary>
/// SortedDictionary, SortedList, SortedSet and ConcurrentDictionary through their own calls: the bytes of a dictionary,
/// trees built in one pass, refills of existing instances, pairs out of the reader's order and duplicate keys.
/// </summary>
[TestClass]
public class SortedCollectionFastPathTests
{
    [TestMethod]
    public void SortedAndConcurrentDictionariesKeepTheBytesOfADictionary()
    {
        var pairs = Enumerable.Range(0, 200).Select(i => new KeyValuePair<string, int>("k" + i, i)).ToList();
        var dictionary = new Dictionary<string, int>(pairs);
        var sorted = new SortedDictionary<string, int>(dictionary, StringComparer.Ordinal);
        byte[] ordered = NinoSerializer.Serialize(new Dictionary<string, int>(sorted));
        CollectionAssert.AreEqual(ordered, NinoSerializer.Serialize(sorted));
        CollectionAssert.AreEqual(ordered, NinoSerializer.Serialize(new SortedList<string, int>(sorted, StringComparer.Ordinal)));

        var bytes = NinoSerializer.Serialize(dictionary);
        var readSorted = NinoDeserializer.Deserialize<SortedDictionary<string, int>>(bytes);
        CollectionAssert.AreEquivalent(pairs, readSorted.ToList());
        var readList = NinoDeserializer.Deserialize<SortedList<string, int>>(bytes);
        CollectionAssert.AreEquivalent(pairs, readList.ToList());
        var readConcurrent = NinoDeserializer.Deserialize<ConcurrentDictionary<string, int>>(bytes);
        CollectionAssert.AreEquivalent(pairs, readConcurrent.ToList());

        // Raw pairs, and values that are collections.
        var numbers = new SortedDictionary<int, List<int>> { [3] = new() { 1 }, [1] = null, [2] = new() };
        var back = NinoDeserializer.Deserialize<SortedDictionary<int, List<int>>>(NinoSerializer.Serialize(numbers));
        CollectionAssert.AreEqual(numbers.Keys.ToList(), back.Keys.ToList());
        Assert.IsNull(back[1]);
        CollectionAssert.AreEqual(new[] { 1 }, back[3]);
        Assert.IsNull(NinoDeserializer.Deserialize<SortedDictionary<int, int>>(
            NinoSerializer.Serialize((SortedDictionary<int, int>)null)));
    }

    [TestMethod]
    public void ExistingSortedAndConcurrentDictionariesAreRefilled()
    {
        var bytes = NinoSerializer.Serialize(new Dictionary<int, int> { [5] = 50, [1] = 10 });

        var sorted = new SortedDictionary<int, int> { [9] = 9, [1] = 1 };
        NinoDeserializer.Deserialize(bytes, ref sorted);
        CollectionAssert.AreEqual(new[] { 1, 5 }, sorted.Keys.ToList());
        Assert.AreEqual(10, sorted[1]);

        var list = new SortedList<int, int> { [9] = 9 };
        NinoDeserializer.Deserialize(bytes, ref list);
        CollectionAssert.AreEqual(new[] { 1, 5 }, list.Keys.ToList());

        var concurrent = new ConcurrentDictionary<int, int>();
        concurrent[7] = 7;
        NinoDeserializer.Deserialize(bytes, ref concurrent);
        CollectionAssert.AreEquivalent(new[] { 1, 5 }, concurrent.Keys.ToList());
        Assert.AreEqual(50, concurrent[5]);
    }

    [TestMethod]
    public void SortedListRefillWithMatchingKeysKeepsEqualStrings()
    {
        var unchanged = new string('x', 7);
        var target = new SortedList<int, string> { [1] = unchanged, [2] = "old", [3] = "gone" };
        var original = target;
        var iterator = target.GetEnumerator();
        var bytes = NinoSerializer.Serialize(new SortedList<int, string>
        {
            [1] = new string('x', 7), [2] = "new", [3] = null
        });

        NinoDeserializer.Deserialize(bytes, ref target);
        Assert.AreSame(original, target);
        if (Core.Internal.CollectionViews.CanUseSortedList<int, string>())
            Assert.AreSame(unchanged, target[1]);
        CollectionAssert.AreEqual(new[] { unchanged, "new", null }, target.Values.ToArray());
        Assert.ThrowsExactly<InvalidOperationException>(() => iterator.MoveNext());

        // A late mismatch still validates incoming order and uses the list's normal insertion fallback.
        var changedKeys = NinoSerializer.Serialize(new Dictionary<int, string> { [1] = "first", [2] = "second", [0] = "last" });
        NinoDeserializer.Deserialize(changedKeys, ref target);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, target.Keys.ToArray());
        CollectionAssert.AreEqual(new[] { "last", "first", "second" }, target.Values.ToArray());

        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(changedKeys.AsSpan(0, changedKeys.Length - 1), ref target));
        Assert.AreEqual(0, target.Count);

        NinoDeserializer.Deserialize(bytes, ref target);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new SortedList<int, string> { [2] = "shorter" }), ref target);
        Assert.AreSame(original, target);
        CollectionAssert.AreEqual(new[] { 2 }, target.Keys.ToArray());
        NinoDeserializer.Deserialize(NinoSerializer.Serialize((SortedList<int, string>)null), ref target);
        Assert.IsNull(target);
    }

    [TestMethod]
    public void DuplicateKeysAreAClearError()
    {
        // Distinct under the writer's comparer, the same under the reader's.
        var bytes = NinoSerializer.Serialize(new Dictionary<string, int> { ["a"] = 1, ["A"] = 2 });
        var e = Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<CaseInsensitiveSortedDictionary>(bytes));
        StringAssert.Contains(e.Message, "twice");
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<CaseInsensitiveSortedList>(bytes));
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<CaseInsensitiveConcurrentDictionary>(bytes));

        // A ConcurrentDictionary itself is built by its constructor from the pairs read.
        var pairs = NinoSerializer.Serialize(new[] { new KeyValuePair<int, int>(1, 1), new KeyValuePair<int, int>(1, 2) });
        e = Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<ConcurrentDictionary<int, int>>(pairs));
        StringAssert.Contains(e.Message, "twice");

        // The AVL path declines duplicates, so the builder handles them without publishing a replacement.
        var oldImmutable = ImmutableSortedDictionary<int, int>.Empty.Add(-1, 1);
        var immutable = oldImmutable;
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(pairs, ref immutable));
        Assert.AreSame(oldImmutable, immutable);

        var nullKey = NinoSerializer.Serialize(new[] { new KeyValuePair<string, int>(null, 1) });
        e = Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<ConcurrentDictionary<string, int>>(nullKey));
        StringAssert.Contains(e.Message, "null key");

        // Derived types read the rest normally.
        var fine = NinoSerializer.Serialize(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 });
        var derived = NinoDeserializer.Deserialize<CaseInsensitiveSortedDictionary>(fine);
        Assert.AreEqual(2, derived["B"]);
        Assert.AreEqual(1, NinoDeserializer.Deserialize<CaseInsensitiveSortedList>(fine)["A"]);
        Assert.AreEqual(2, NinoDeserializer.Deserialize<CaseInsensitiveConcurrentDictionary>(fine)["B"]);
    }

    [TestMethod]
    public void SortedCollectionsAreBuiltInOnePass()
    {
        foreach (int n in Enumerable.Range(0, 70).Concat(new[] { 100, 1000 }))
        {
            var keys = Enumerable.Range(0, n).Select(i => i * 7 - 300).ToList();
            var set = new SortedSet<int>(keys);
            var readSet = NinoDeserializer.Deserialize<SortedSet<int>>(NinoSerializer.Serialize(set));
            CollectionAssert.AreEqual(keys, readSet.ToList());
            Assert.AreEqual(n, readSet.Count);
            if (n > 0)
            {
                Assert.AreEqual(keys[0], readSet.Min);
                Assert.AreEqual(keys[n - 1], readSet.Max);
                Assert.IsTrue(readSet.Contains(keys[n / 2]));
                Assert.IsFalse(readSet.Contains(keys[n / 2] + 1));
            }

            // The tree it holds is its own: it takes inserts and removals.
            readSet.Add(-1000);
            readSet.Remove(keys.FirstOrDefault());
            Assert.AreEqual(n == 0 ? 1 : n, readSet.Count);

            var strings = new SortedSet<string>(keys.Select(k => "s" + k), StringComparer.Ordinal);
            var readStrings = NinoDeserializer.Deserialize<SortedSet<string>>(NinoSerializer.Serialize(strings));
            CollectionAssert.AreEqual(strings.OrderBy(x => x, StringComparer.Ordinal).ToList(), readStrings.ToList());

            var dictionary = new SortedDictionary<int, string>(keys.ToDictionary(k => k, k => k % 3 == 0 ? null : "v" + k));
            var readDictionary =
                NinoDeserializer.Deserialize<SortedDictionary<int, string>>(NinoSerializer.Serialize(dictionary));
            CollectionAssert.AreEqual(dictionary.ToList(), readDictionary.ToList());
            readDictionary[-1000] = "x";
            Assert.AreEqual("x", readDictionary.First().Value);

            var pairs = new SortedDictionary<int, long>(keys.ToDictionary(k => k, k => (long)k << 33));
            CollectionAssert.AreEqual(pairs.ToList(),
                NinoDeserializer.Deserialize<SortedDictionary<int, long>>(NinoSerializer.Serialize(pairs)).ToList());

            var list = new SortedList<int, string>(dictionary);
            var listBytes = NinoSerializer.Serialize(list);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(dictionary), listBytes);
            var readList = NinoDeserializer.Deserialize<SortedList<int, string>>(listBytes);
            CollectionAssert.AreEqual(list.ToList(), readList.ToList());
            readList.Add(-1000, "x");
            Assert.AreEqual(0, readList.IndexOfKey(-1000));
        }
    }

    [TestMethod]
    public void SortedDictionaryChecksTheDefaultKeyOrderBeforeBuilding()
    {
        var wires = new[] { new KeyValuePair<ulong, long>(ulong.MaxValue, 3), new(0, 1), new(1, 2) };
        var read = NinoDeserializer.Deserialize<SortedDictionary<ulong, long>>(NinoSerializer.Serialize(wires));
        CollectionAssert.AreEqual(wires.OrderBy(pair => pair.Key).ToArray(), read.ToArray());

        wires[1] = new(ulong.MaxValue, 4);
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<SortedDictionary<ulong, long>>(NinoSerializer.Serialize(wires)));
    }

    [TestMethod]
    public void SortedSetWritesPackedItemsAtAnUnalignedOffset()
    {
        var set = new SortedSet<int>(Enumerable.Range(0, 257), Comparer<int>.Create((a, b) => b.CompareTo(a)));
        using var buffer = OffsetWriter();
        NinoSerializer.Serialize(set, buffer);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(set.ToArray()), buffer.WrittenSpan.Slice(1).ToArray());
    }

    private enum SampleEnum : short { Low = -12, High = 23 }

    private readonly record struct TwelveBytes(int A, int B, int C) : IComparable<TwelveBytes>
    {
        public int CompareTo(TwelveBytes other)
        {
            int first = A.CompareTo(other.A);
            if (first != 0)
                return first;
            int second = B.CompareTo(other.B);
            return second == 0 ? C.CompareTo(other.C) : second;
        }
    }

    [TestMethod]
    public void RawSetAndListTreesReadDifferentLayoutsAtAnOddOffset()
    {
        CheckRaw(Enumerable.Range(96, 65).Select(i => (byte)i).ToArray());
        CheckRaw(Enumerable.Range(-32, 65).Select(i => (short)i).ToArray());
        CheckRaw(Enumerable.Range(-32, 65).Select(i => (long)i << 33).ToArray());
        CheckRaw(Enumerable.Range(-32, 65).Select(i => (SampleEnum)i).ToArray());
        CheckRaw(new[] { Guid.Empty, new Guid(12, 0, 0, new byte[8]), new Guid(22, 0, 0, new byte[8]) });
        CheckRaw(new[] { new TwelveBytes(-1, 0, 4), new TwelveBytes(0, 3, 0), new TwelveBytes(0, 3, 4) });
        CheckRaw(new[] { float.NaN, -1f, -0f, 1f, float.PositiveInfinity });
        CheckRaw(new[] { double.NaN, -1d, +0d, 1d, double.PositiveInfinity });

        CheckDuplicateRaw(new[] { float.NaN, float.NaN });
        CheckDuplicateRaw(new[] { -0d, +0d });
    }

    private static void CheckRaw<T>(T[] ordered) where T : unmanaged
    {
        foreach (T[] values in new[] { ordered, ordered.Reverse().ToArray() })
        {
            using var buffer = OffsetWriter();
            var writer = new Writer(buffer);
            default(ArrayFormatter<T, UnmanagedFormatter<T>>).Serialize(values, ref writer);
            writer.Flush();
            var payload = buffer.WrittenSpan.Slice(1);

            var list = Read<ImmutableList<T>, ImmutableListFormatter<T, UnmanagedFormatter<T>>>(payload);
            CollectionAssert.AreEqual(values, list.ToArray());
            Assert.AreSame(list, Read<ImmutableList<T>, ImmutableListFormatter<T, UnmanagedFormatter<T>>>(payload));

            var sorted = Read<ImmutableSortedSet<T>, ImmutableSortedSetFormatter<T, UnmanagedFormatter<T>>>(payload);
            CollectionAssert.AreEqual(ordered, sorted.ToArray());
            Assert.AreSame(sorted, Read<ImmutableSortedSet<T>, ImmutableSortedSetFormatter<T, UnmanagedFormatter<T>>>(payload));

            var hashed = Read<ImmutableHashSet<T>, ImmutableHashSetFormatter<T, UnmanagedFormatter<T>>>(payload);
            Assert.IsTrue(hashed.SetEquals(values));
            Assert.AreSame(hashed, Read<ImmutableHashSet<T>, ImmutableHashSetFormatter<T, UnmanagedFormatter<T>>>(payload));

            var mutable = Read<SortedSet<T>, CollectionFormatter<SortedSet<T>, T, UnmanagedFormatter<T>>>(payload);
            CollectionAssert.AreEqual(ordered, mutable.ToArray());
        }
    }

    private static void CheckDuplicateRaw<T>(T[] values) where T : unmanaged
    {
        using var buffer = new NinoArrayBufferWriter(64);
        var writer = new Writer(buffer);
        default(ArrayFormatter<T, UnmanagedFormatter<T>>).Serialize(values, ref writer);
        writer.Flush();
        var payload = buffer.WrittenSpan.ToArray();
        Assert.ThrowsExactly<NinoDataException>(() =>
            Read<ImmutableHashSet<T>, ImmutableHashSetFormatter<T, UnmanagedFormatter<T>>>(payload));
        Assert.ThrowsExactly<NinoDataException>(() =>
            Read<ImmutableSortedSet<T>, ImmutableSortedSetFormatter<T, UnmanagedFormatter<T>>>(payload));
        Assert.AreEqual(1, Read<SortedSet<T>, CollectionFormatter<SortedSet<T>, T, UnmanagedFormatter<T>>>(payload).Count);
    }

    private static T Read<T, TFormatter>(ReadOnlySpan<byte> bytes) where TFormatter : struct, INinoFormatter<T>
    {
        var reader = new Reader(bytes);
        T result = default;
        default(TFormatter).Deserialize(ref reader, ref result);
        Assert.AreEqual(0, reader.Remaining);
        return result;
    }

    [TestMethod]
    public void ImmutableRawCachesMissOnDifferentBytesAndSkipLargePayloads()
    {
        // Both keys produce the same hash. The cache compares bytes, and the builder retains both elements.
        var setBytes = NinoSerializer.Serialize(new[] { 0L, (1L << 32) | 1L, 2L });
        var oldSet = NinoDeserializer.Deserialize<ImmutableHashSet<long>>(setBytes);
        Assert.IsTrue(oldSet.SetEquals(new[] { 0L, (1L << 32) | 1L, 2L }));
        Assert.AreSame(oldSet, NinoDeserializer.Deserialize<ImmutableHashSet<long>>(setBytes));
        var otherSet = NinoDeserializer.Deserialize<ImmutableHashSet<long>>(NinoSerializer.Serialize(new[] { 0L, 1L, 2L }));
        Assert.AreNotSame(oldSet, otherSet);
        Assert.AreNotSame(oldSet, NinoDeserializer.Deserialize<ImmutableHashSet<long>>(setBytes));

        var large = NinoSerializer.Serialize(new int[17_000]);
        Assert.AreNotSame(NinoDeserializer.Deserialize<ImmutableList<int>>(large),
            NinoDeserializer.Deserialize<ImmutableList<int>>(large));

        // The payload's sign bit is significant even though the values compare equal.
        var negativeZero = NinoSerializer.Serialize(new[] { BitConverter.Int64BitsToDouble(long.MinValue) });
        var positiveZero = NinoSerializer.Serialize(new[] { 0d });
        var minus = NinoDeserializer.Deserialize<ImmutableSortedSet<double>>(negativeZero);
        var plus = NinoDeserializer.Deserialize<ImmutableSortedSet<double>>(positiveZero);
        Assert.AreNotSame(minus, plus);
        Assert.AreEqual(long.MinValue, BitConverter.DoubleToInt64Bits(minus.Single()));
        Assert.AreEqual(0L, BitConverter.DoubleToInt64Bits(plus.Single()));
    }

    [TestMethod]
    public void ImmutableRawCacheHitsEndWhereTheirPayloadDoes()
    {
        byte[] data = NinoSerializer.Serialize(new[] { 3, 1, 2 }), other = NinoSerializer.Serialize(new[] { 5, 4 });
        var reader = new Reader(data.Concat(data).Concat(other).ToArray());
        ImmutableList<int> first = null, second = null, third = null;
        var formatter = default(ImmutableListFormatter<int, UnmanagedFormatter<int>>);
        formatter.Deserialize(ref reader, ref first);
        formatter.Deserialize(ref reader, ref second);
        formatter.Deserialize(ref reader, ref third);
        Assert.AreEqual(0, reader.Remaining);
        CollectionAssert.AreEqual(new[] { 3, 1, 2 }, first);
        Assert.AreSame(first, second);
        CollectionAssert.AreEqual(new[] { 5, 4 }, third);

        // The count of the one it knows, without all of its bytes.
        var known = Read<ImmutableList<int>, ImmutableListFormatter<int, UnmanagedFormatter<int>>>(data);
        for (int length = 0; length < data.Length; length++)
        {
            var cut = data.AsSpan(0, length).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() =>
                Read<ImmutableList<int>, ImmutableListFormatter<int, UnmanagedFormatter<int>>>(cut), $"{length} bytes");
        }
        Assert.AreSame(known, Read<ImmutableList<int>, ImmutableListFormatter<int, UnmanagedFormatter<int>>>(data));
    }

    [TestMethod]
    public void ImmutableRawListAdmitsLargeSnapshotsAfterARepeat()
    {
        var items = new int[2048];
        items[1] = 42;
        var bytes = NinoSerializer.Serialize(items);
        var first = NinoDeserializer.Deserialize<ImmutableList<int>>(bytes);
        var admitted = NinoDeserializer.Deserialize<ImmutableList<int>>(bytes);
        Assert.AreNotSame(first, admitted);
        Assert.AreSame(admitted, NinoDeserializer.Deserialize<ImmutableList<int>>(bytes));

        // The sample still matches, but a change outside it must miss.
        bytes.AsSpan(sizeof(int) * 501, sizeof(int)).Fill(1);
        var different = NinoDeserializer.Deserialize<ImmutableList<int>>(bytes);
        Assert.AreEqual(0x01010101, different[500]);
        Assert.AreEqual(0, admitted[500]);
    }

    [TestMethod]
    public void ImmutableRawDictionaryCachesAreThreadLocal()
    {
        using var barrier = new Barrier(2);
        Task ReadPairs(long key) => Task.Factory.StartNew(() =>
        {
            var payload = NinoSerializer.Serialize(new[] { new KeyValuePair<long, byte>(key, 7) });
            var hashed = NinoDeserializer.Deserialize<ImmutableDictionary<long, byte>>(payload);
            var ordered = NinoDeserializer.Deserialize<ImmutableSortedDictionary<long, byte>>(payload);
            Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
            Assert.AreEqual((byte)7, hashed[key]);
            Assert.AreEqual((byte)7, ordered[key]);
            Assert.AreSame(hashed, NinoDeserializer.Deserialize<ImmutableDictionary<long, byte>>(payload));
            Assert.AreSame(ordered, NinoDeserializer.Deserialize<ImmutableSortedDictionary<long, byte>>(payload));
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Task.WaitAll(ReadPairs(10), ReadPairs(20));
    }

    [TestMethod]
    public void Int32SetsReadOrderedAndUnorderedAtAnUnalignedOffset()
    {
        int[] expected = { int.MinValue, -7, 0, 6, int.MaxValue };
        foreach (int[] items in new[] { expected, expected.Reverse().ToArray() })
        {
            using var buffer = OffsetWriter();
            NinoSerializer.Serialize(items, buffer);
            var bytes = buffer.WrittenSpan.Slice(1);

            CollectionAssert.AreEqual(expected, NinoDeserializer.Deserialize<SortedSet<int>>(bytes).ToArray());
            CollectionAssert.AreEqual(expected, NinoDeserializer.Deserialize<ImmutableSortedSet<int>>(bytes).ToArray());
            CollectionAssert.AreEqual(expected, NinoDeserializer.Deserialize<ImmutableHashSet<int>>(bytes).ToArray());
        }
    }

    // The entries of a hash tree are sorted in one of several ways, by how many there are and where their hashes differ:
    // the items come out as the BCL's own tree gives them, those of one hash in the order they came in.
    [TestMethod]
    public void HashTreesKeepTheOrderOfTheirHashesWhateverOrderTheItemsHave()
    {
        // The hash of a long is its two halves combined: one hash, two keys.
        static long Key(int hash, int other) => (long)other << 32 | (uint)(hash ^ other);
        var random = new Random(29);
        var shapes = new (string Name, Func<int, int, int> Hash)[]
        {
            ("random", (_, _) => random.Next(int.MinValue, int.MaxValue)),
            ("close", (_, count) => random.Next(count)),
            ("around zero", (_, count) => random.Next(-count, count)),
            ("clusters", (_, count) => random.Next(-2, 2) << 30 | random.Next(count)),
            ("falling", (i, count) => (count / 2 - i) << 4),
            ("falling, one shared", (i, count) => (count / 2 - Math.Min(i, count - 2)) << 4),
            ("rising, the first one last", (i, count) => i == count - 1 ? -1 : i),
            ("the same bytes but one", (_, _) => random.Next(-128, 128) << 8 | 0x55),
            ("one", (_, _) => -5),
        };
        foreach (var (name, hash) in shapes)
        foreach (int count in new[] { 2, 3, 31, 32, 33, 100, 192, 193, 1000 })
        {
            if (name == "one" && count > 100)
                continue;
            var shared = new Dictionary<int, int>();
            var keys = new long[count];
            for (int i = 0; i < count; i++)
            {
                int hashOfKey = hash(i, count);
                shared.TryGetValue(hashOfKey, out int other);
                shared[hashOfKey] = other + 1;
                keys[i] = Key(hashOfKey, other);
            }

            string text = $"{name}, {count}";
            var pairs = keys.Select(key => KeyValuePair.Create(key, key.ToString())).ToArray();
            var set = NinoDeserializer.Deserialize<ImmutableHashSet<long>>(NinoSerializer.Serialize(keys));
            var map = NinoDeserializer.Deserialize<ImmutableDictionary<long, string>>(NinoSerializer.Serialize(pairs));
            CollectionAssert.AreEqual(ImmutableHashSet.CreateRange(keys).ToArray(), set.ToArray(), text);
            CollectionAssert.AreEqual(ImmutableDictionary.CreateRange(pairs).ToArray(), map.ToArray(), text);
            foreach (long key in keys)
            {
                Assert.IsTrue(set.Contains(key), text);
                Assert.AreEqual(key.ToString(), map[key], text);
            }

            Assert.AreEqual(count - 1, set.Remove(keys[count / 2]).Count, text);
            Assert.AreEqual(count - 1, map.Remove(keys[count / 2]).Count, text);
        }
    }

    // The JIT sees a mirror node's declared class, not its real one, so a direct build can be right in Tier0 and wrong
    // once optimized (ImmutableSortedSet<int> trapped in Tier1). The sleeps let the tier-up timer run between bursts,
    // and every payload differs, so the last-instance cache never answers.
    [TestMethod]
    [Timeout(60000)]
    public void ImmutableTreesBuildTheSameOnceTheirBuildersAreOptimized()
    {
        int seed = 0;
        for (int burst = 0; burst < 10; burst++)
        {
            for (int i = 0; i < 200; i++, seed++)
            {
                int first = seed;
                var numbers = Enumerable.Range(first, 1 + i % 40).ToArray();
                var names = numbers.Select(n => "n" + (n + 100000)).ToArray();
                var raw = NinoSerializer.Serialize(numbers);
                var text = NinoSerializer.Serialize(names);
                CollectionAssert.AreEqual(numbers, NinoDeserializer.Deserialize<ImmutableSortedSet<int>>(raw).ToArray());
                CollectionAssert.AreEqual(numbers, NinoDeserializer.Deserialize<ImmutableList<int>>(raw).ToArray());
                CollectionAssert.AreEquivalent(numbers, NinoDeserializer.Deserialize<ImmutableHashSet<int>>(raw).ToArray());
                CollectionAssert.AreEqual(names, NinoDeserializer.Deserialize<ImmutableSortedSet<string>>(text).ToArray());
                CollectionAssert.AreEqual(names, NinoDeserializer.Deserialize<ImmutableList<string>>(text).ToArray());
                CollectionAssert.AreEquivalent(names, NinoDeserializer.Deserialize<ImmutableHashSet<string>>(text).ToArray());

                var pairs = NinoSerializer.Serialize(numbers.ToDictionary(n => n, n => -n));
                CollectionAssert.AreEqual(numbers, NinoDeserializer.Deserialize<ImmutableSortedDictionary<int, int>>(pairs).Keys.ToArray());
                CollectionAssert.AreEquivalent(numbers, NinoDeserializer.Deserialize<ImmutableDictionary<int, int>>(pairs).Keys.ToArray());

                // The public API walks and rebalances the nodes that Nino built.
                var set = NinoDeserializer.Deserialize<ImmutableSortedSet<int>>(raw).Add(first - 1).Remove(first);
                CollectionAssert.AreEqual(numbers.Skip(1).Prepend(first - 1).ToArray(), set.ToArray());
            }
            Thread.Sleep(120);
        }
    }

    [TestMethod]
    public void Int32SetReadsKeepDuplicateAndTruncationRules()
    {
        var repeated = NinoSerializer.Serialize(new[] { -1, 0, 0, 1 });
        CollectionAssert.AreEqual(new[] { -1, 0, 1 }, NinoDeserializer.Deserialize<SortedSet<int>>(repeated).ToArray());
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ImmutableSortedSet<int>>(repeated));
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ImmutableHashSet<int>>(repeated));

        byte[] truncated = NinoSerializer.Serialize(new[] { -1, 0, 1 })[..^1];
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<SortedSet<int>>(truncated));
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ImmutableSortedSet<int>>(truncated));
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ImmutableHashSet<int>>(truncated));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(257)]
    public void SortedDictionaryWritesPackedPairsAtAnUnalignedOffset(int count)
    {
        var values = Enumerable.Range(0, count).ToDictionary(i => i, i => -i);
        var dictionary = new SortedDictionary<int, int>(values, Comparer<int>.Create((a, b) => b.CompareTo(a)));
        using var buffer = OffsetWriter();
        NinoSerializer.Serialize(dictionary, buffer);
        byte[] expected = NinoSerializer.Serialize(dictionary.ToArray());
        CollectionAssert.AreEqual(expected, buffer.WrittenSpan.Slice(1).ToArray());

        using var immutableBuffer = OffsetWriter();
        NinoSerializer.Serialize(ImmutableSortedDictionary.CreateRange(dictionary.Comparer, dictionary), immutableBuffer);
        CollectionAssert.AreEqual(expected, immutableBuffer.WrittenSpan.Slice(1).ToArray());
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(4)]
    public void DirectSortedSetWriteRejectsACountDifferentFromItsTree(int count)
    {
        if (SortedSetNodes.Layout == 0 || !CollectionViews.SortedSet)
            Assert.Inconclusive("This runtime uses the enumerator for sorted sets.");

        var set = new SortedSet<int> { 1, 2, 3 };
        CollectionFields.Count(set) = count;
        using var buffer = new NinoArrayBufferWriter(32);
        const byte sentinel = 0xCC;
        int end = (count + 1) * sizeof(int);
        buffer.Buffer[end] = sentinel;
        try
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => NinoSerializer.Serialize(set, buffer));
            Assert.AreEqual(sentinel, buffer.Buffer[end]);
        }
        finally
        {
            CollectionFields.Count(set) = 3;
        }
    }

    /// <summary>
    /// The one order check, over a sorted list's keys and over a sorted dictionary's pairs, compares every two
    /// neighbors: a single swap is sorted and a single repeat rejected, wherever it is.
    /// </summary>
    [TestMethod]
    public void OneKeyOutOfOrderIsFoundAnywhere()
    {
        Check(i => i * 3, i => (byte)i);
        Check(i => i * 3, i => "v" + i);
        Check(i => new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11), i => "v" + i);
        Check(i => "k" + i, i => i);

        static void Check<TKey, TValue>(Func<int, TKey> key, Func<int, TValue> value)
        {
            var ordered = Enumerable.Range(0, 6)
                .Select(i => new KeyValuePair<TKey, TValue>(key(i), value(i))).ToArray();
            for (int i = 1; i < ordered.Length; i++)
            {
                var pairs = ordered.ToArray();
                (pairs[i - 1], pairs[i]) = (pairs[i], pairs[i - 1]);
                byte[] swapped = NinoSerializer.Serialize(pairs);
                string name = $"<{typeof(TKey).Name}, {typeof(TValue).Name}> at {i}";
                CollectionAssert.AreEqual(ordered,
                    NinoDeserializer.Deserialize<SortedDictionary<TKey, TValue>>(swapped).ToArray(), name);
                CollectionAssert.AreEqual(ordered,
                    NinoDeserializer.Deserialize<SortedList<TKey, TValue>>(swapped).ToArray(), name);

                pairs = ordered.ToArray();
                pairs[i] = pairs[i - 1];
                byte[] twice = NinoSerializer.Serialize(pairs);
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<SortedDictionary<TKey, TValue>>(twice), name);
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<SortedList<TKey, TValue>>(twice), name);
            }
        }
    }

    [TestMethod]
    public void SortedCollectionsReadPairsOutOfOrder()
    {
        // A SortedList, SortedSet or SortedDictionary with another comparer than the writer's: the pairs come out of
        // order, and are sorted by the reader's.
        var keys = Enumerable.Range(0, 50).ToList();
        var ascending = NinoSerializer.Serialize(new SortedSet<int>(keys));
        var descendingSet = NinoDeserializer.Deserialize<DescendingSortedSet>(ascending);
        CollectionAssert.AreEqual(Enumerable.Reverse(keys).ToList(), descendingSet.ToList());
        Assert.AreEqual(49, descendingSet.Min);

        var pairs = NinoSerializer.Serialize(new SortedList<int, string>(keys.ToDictionary(k => k, k => "v" + k)));
        var descendingList = NinoDeserializer.Deserialize<DescendingSortedList>(pairs);
        CollectionAssert.AreEqual(Enumerable.Reverse(keys).ToList(), descendingList.Keys.ToList());
        Assert.AreEqual("v49", descendingList.Values[0]);

        // An existing list with larger arrays, read into from unsorted pairs.
        var existing = new SortedList<int, string>(100) { [1] = "old" };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new Dictionary<int, string> { [9] = "a", [3] = "b" }),
            ref existing);
        CollectionAssert.AreEqual(new[] { 3, 9 }, existing.Keys.ToList());
        CollectionAssert.AreEqual(new[] { "b", "a" }, existing.Values.ToList());

        // Duplicates in a set are dropped, as Add drops them.
        var sets = NinoSerializer.Serialize(new List<string> { "a", "B", "A", "b" });
        var caseless = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        NinoDeserializer.Deserialize(sets, ref caseless);
        Assert.AreEqual(2, caseless.Count);

        // A SortedDictionary read from pairs out of its order is sorted in place (no set built aside); a key twice under
        // its comparer stays invalid data when the pairs come out of order too.
        var descendingMap = new SortedDictionary<int, int>(Comparer<int>.Create((a, b) => b.CompareTo(a)));
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new SortedDictionary<int, int>(
            keys.ToDictionary(k => k, k => -k))), ref descendingMap);
        CollectionAssert.AreEqual(Enumerable.Reverse(keys).ToList(), descendingMap.Keys.ToList());
        Assert.AreEqual(-49, descendingMap[49]);
        var caseTwice = NinoSerializer.Serialize(new List<KeyValuePair<string, int>> { new("b", 1), new("a", 2), new("B", 3) });
        var caselessMap = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(caseTwice, ref caselessMap));

        // A null key is invalid data, as for every dictionary that takes none.
        var nullKey = NinoSerializer.Serialize(new List<KeyValuePair<string, int>> { new("a", 1), new(null, 2) });
        StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<SortedList<string, int>>(nullKey)).Message, "null key");
        StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<SortedDictionary<string, int>>(nullKey)).Message, "null key");
        StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<Dictionary<string, int>>(nullKey)).Message, "null key");

        // Strings for both keys and values take a loop of their own: the same checks.
        var stringNullKey =
            NinoSerializer.Serialize(new List<KeyValuePair<string, string>> { new("a", "1"), new(null, "2") });
        StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<Dictionary<string, string>>(stringNullKey)).Message, "null key");
        var twice = NinoSerializer.Serialize(new List<KeyValuePair<string, string>> { new("a", "1"), new("a", "2") });
        StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<Dictionary<string, string>>(twice)).Message, "twice");
        var caselessStrings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var differentCase = NinoSerializer.Serialize(new Dictionary<string, string> { ["a"] = "1", ["A"] = "2" });
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(differentCase, ref caselessStrings));
        var strings = new Dictionary<string, string> { ["k"] = "v", ["\u00e9"] = "\u4e2d", [""] = null };
        var back = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(strings), ref back);
        Assert.AreEqual(3, back.Count);
        Assert.AreEqual("v", back["K"]);
        Assert.AreEqual("\u4e2d", back["\u00e9"]);
        Assert.IsNull(back[""]);
    }
}
