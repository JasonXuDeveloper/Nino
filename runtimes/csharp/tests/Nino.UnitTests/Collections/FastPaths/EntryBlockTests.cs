using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using static Nino.UnitTests.Rt;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// The entries of sets and dictionaries are the elements of their runs (storage elements: the value, or the key and
/// value, at their offsets in the entry, the hash code and link skipped), and blocks where their items are: the block
/// kernels pack a run of entries into the wire's bytes and scatter the data into new entries, which are then linked.
/// The bytes are the pairs' and values' as a list writes them, for every count the vector paths split differently;
/// hostile data is rejected, and the collection read into is left empty.
/// </summary>
[TestClass]
public class EntryBlockTests
{
    private static readonly int[] Counts =
        Enumerable.Range(0, 70).Concat(new[] { 127, 128, 129, 255, 256, 1000, 1031 }).ToArray();

    [TestMethod]
    public void EntriesOfValuesAreBlocks()
    {
        Assert.IsTrue(CollectionFields.EntryBlocks.Mapped);
        Assert.AreEqual(NinoElementKind.Block, NinoKind.Of<CollectionFields.SetEntry<int>,
            NinoEntryFormatter<CollectionFields.SetEntry<int>, int, UnmanagedFormatter<int>>>());
        // A block item (a tuple) inside a dictionary's entry: still one block of the entry.
        Assert.AreEqual(NinoElementKind.Block, NinoKind.Of<CollectionFields.MapEntry<int, (int, long)>,
            NinoMapEntryFormatter<int, (int, long), UnmanagedFormatter<int>,
                ValueTupleFormatter<int, long, UnmanagedFormatter<int>, UnmanagedFormatter<long>>>>());
    }

    [TestMethod]
    public void NestedPairBlocksRetainTheirPackedBytesAndBoolChecks()
    {
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            Assert.IsTrue(NinoBlockPlan<KeyValuePair<int, (int, bool)>,
                KeyValuePairFormatter<int, (int, bool), UnmanagedFormatter<int>,
                    ValueTupleFormatter<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>>>.Mapped);
#endif
        var pairs = Enumerable.Range(0, 129)
            .Select(i => new KeyValuePair<int, (int, bool)>(i, (-i, (i & 1) != 0))).ToArray();
        byte[] packed = NinoSerializer.Serialize(pairs);
        byte[] expected = BitConverter.GetBytes(pairs.Length).Concat(pairs.SelectMany(pair =>
            BitConverter.GetBytes(pair.Key).Concat(BitConverter.GetBytes(pair.Value.Item1))
                .Append(pair.Value.Item2 ? (byte)1 : (byte)0))).ToArray();
        CollectionAssert.AreEqual(expected, packed);
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(pairs.ToList()));
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(pairs.ToDictionary(p => p.Key, p => p.Value)));
        CollectionAssert.AreEqual(pairs, NinoDeserializer.Deserialize<KeyValuePair<int, (int, bool)>[]>(packed));
        CollectionAssert.AreEqual(pairs, NinoDeserializer.Deserialize<List<KeyValuePair<int, (int, bool)>>>(packed));
        CollectionAssert.AreEqual(pairs, NinoDeserializer.Deserialize<Dictionary<int, (int, bool)>>(packed).ToArray());
        CollectionAssert.AreEqual(pairs, NinoDeserializer.Deserialize<SortedDictionary<int, (int, bool)>>(packed).ToArray());
        var concurrent = NinoDeserializer.Deserialize<System.Collections.Concurrent.ConcurrentDictionary<int, (int, bool)>>(packed);
        CollectionAssert.AreEquivalent(pairs, concurrent.ToArray());

        foreach (int item in new[] { 0, 3, 64, pairs.Length - 1 })
        {
            var bad = With(packed, 4 + item * 9 + 8, 2);
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<KeyValuePair<int, (int, bool)>[]>(bad));
        }

        packed[4 + 64 * 9 + 8] = 2;
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<SortedDictionary<int, (int, bool)>>(packed));
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<System.Collections.Concurrent.ConcurrentDictionary<int, (int, bool)>>(packed));
    }

    [TestMethod]
    public void EntryBlocksWriteTheBytesOfTheirItems()
    {
        foreach (int n in Counts)
        {
            Pairs(n, i => i * 7 - 3, i => -i);
            Pairs(n, i => (long)i << 33, i => (short)i);
            Pairs(n, i => (short)i, i => (long)i * 99);
            if (n <= 256)
                Pairs(n, i => (byte)i, i => (long)i);
            Pairs(n, i => i, i => new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10));
            Pairs(n, i => i, i => (i, (long)-i));
            Pairs(n, i => (long)i, i => i % 3 == 0);
            Pairs(n, i => i, i => (byte)i);
            Pairs(n, i => i, i => ((byte)i, (byte)(i + 1), (byte)(i + 2)));
            Pairs(n, i => i, i => (i * 0.5, (long)-i, i * 0.25, (float)i, (byte)i));
            Pairs(n, i => (i, (byte)i), i => (long)i);
            Pairs(n, i => new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), i => Dates.AddHours(i));
            Pairs(n, i => i, i => (i, Dates.AddHours(-i)));
            Values(n, i => i * 13);
            Values(n, i => Dates.AddMinutes(i));
            Values(n, i => (i, (long)-i));
            Values(n, i => 0x8000_0000u + (uint)i * 13);
            Values(n, i => (long)i << 20);
            Values(n, i => new Guid(i, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0));
            Values(n, i => (i, (short)-i));
        }
    }

    private static readonly DateTimeOffset Dates = new(2024, 5, 6, 7, 8, 9, TimeSpan.FromMinutes(-210));

    [TestMethod]
    public void TripletWordPackingKeepsEveryLaneInOrder()
    {
        CheckTripletWords<byte>(0);
        CheckTripletWords<ushort>(1);
        CheckTripletWords<uint>(2);
    }

    private static void CheckTripletWords<TWord>(int word) where TWord : unmanaged
    {
        Assert.IsTrue(NinoBlockPlan<(uint, uint, uint), TripletFormatter<TWord>>.Mapped);
        foreach (int count in new[] { 23, 24, 25, 31, 32, 33, 1000, 1001 })
        {
            var source = new (uint, uint, uint)[count];
            var expected = new uint[count];
            for (int i = 0; i < count; i++)
            {
                uint value = 0x8000_0000u + (uint)i * 3;
                source[i] = (value, value + 1, value + 2);
                expected[i] = value + (uint)word;
            }

            byte[] output = new byte[count * sizeof(uint) + 2];
            output[0] = output[^1] = 0xCC;
            NinoBlockCollections.WriteAll<(uint, uint, uint), TripletFormatter<TWord>>(ref output[1], ref source[0], count,
                sizeof(uint));
            for (int i = 0; i < count; i++)
                Assert.AreEqual(expected[i], NinoUnsafe.Read<uint>(ref output[1], i * sizeof(uint)), $"offset {word}, item {i}");
            Assert.AreEqual((byte)0xCC, output[0]);
            Assert.AreEqual((byte)0xCC, output[^1]);
        }
    }

    private readonly struct TripletFormatter<TWord> : INinoFormatter<(uint, uint, uint)> where TWord : unmanaged
    {
        private static readonly int Word = Unsafe.SizeOf<TWord>() == 1 ? 0 : Unsafe.SizeOf<TWord>() == 2 ? 1 : 2;
        private static readonly int Offset = NinoBlocks.Find(sizeof(uint), () => Word switch
        {
            0 => (NinoBlocks.Marked<uint>(), 0u, 0u),
            1 => (0u, NinoBlocks.Marked<uint>(), 0u),
            _ => (0u, 0u, NinoBlocks.Marked<uint>()),
        });

        public int FixedSize => sizeof(uint);
        public NinoBlockMap BlockMap() => new NinoBlockMap().Bytes(Offset, 0, sizeof(uint));
        public void Serialize((uint, uint, uint) value, ref Writer writer) => writer.Write(GetWord(value));
        public void WriteFixed(in (uint, uint, uint) value, ref byte destination) => NinoUnsafe.Write(ref destination, GetWord(value));
        public void Deserialize(ref Reader reader, ref (uint, uint, uint) value) => throw new NotSupportedException();

        private static uint GetWord((uint, uint, uint) value) => Word == 0 ? value.Item1 : Word == 1 ? value.Item2 : value.Item3;
    }

    // A dictionary writes what a list of its pairs writes, whole and with entries freed, and reads back the same
    // pairs in the same order.
    private static void Pairs<TKey, TValue>(int n, Func<int, TKey> key, Func<int, TValue> value)
    {
        var pairs = Enumerable.Range(0, n).Select(i => new KeyValuePair<TKey, TValue>(key(i), value(i))).ToList();
        var dictionary = pairs.ToDictionary(p => p.Key, p => p.Value);
        var bytes = NinoSerializer.Serialize(pairs);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(dictionary), $"{typeof(TKey)}, {typeof(TValue)} x{n}");
        CollectionAssert.AreEqual(pairs, NinoDeserializer.Deserialize<Dictionary<TKey, TValue>>(bytes).ToList());
        if (n < 3)
            return;
        dictionary.Remove(pairs[1].Key);
        dictionary.Remove(pairs[n - 1].Key);
        var left = dictionary.ToList();
        CollectionAssert.AreEqual(NinoSerializer.Serialize(left), NinoSerializer.Serialize(dictionary));
    }

    private static void Values<T>(int n, Func<int, T> value)
    {
        var values = Enumerable.Range(0, n).Select(value).ToList();
        var set = new HashSet<T>(values);
        var bytes = NinoSerializer.Serialize(values);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(set), $"{typeof(T)} x{n}");
        CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<HashSet<T>>(bytes).ToList());
        if (n < 3)
            return;
        set.Remove(values[0]);
        set.Remove(values[n / 2]);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(set.ToList()), NinoSerializer.Serialize(set));
    }

    /// <summary>
    /// Counts the data cannot hold, repeated keys and values, and bools other than 0 or 1 in entry blocks are invalid
    /// data, whatever count of entries the kernels split; a dictionary or set read into is left empty and usable.
    /// </summary>
    [TestMethod]
    public void HostileEntryBlocksAreRejected()
    {
        foreach (int n in new[] { 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 31, 32, 33, 64, 100, 257 })
        {
            var map = Enumerable.Range(0, n).ToDictionary(i => (long)i * 3, i => i % 2 == 0);
            var data = NinoSerializer.Serialize(map);
            // A count one more than the data holds, and the data one byte short.
            Rejected<Dictionary<long, bool>>(With(data, 0, BitConverter.GetBytes(n + 1)), "count");
            Rejected<Dictionary<long, bool>>(data.AsSpan(0, data.Length - 1).ToArray(), "short");
            // A bool of 2 in the first, middle and last entry: 4 + 9 * i + 8.
            foreach (int i in new[] { 0, n / 2, n - 1 })
                Rejected<Dictionary<long, bool>>(With(data, 4 + 9 * i + 8, 2), "bool " + i);
            if (n > 1)
            {
                // The last key the same as the first.
                Rejected<Dictionary<long, bool>>(With(data, 4 + 9 * (n - 1), BitConverter.GetBytes(0L)), "key");
                var ints = NinoSerializer.Serialize(new HashSet<int>(Enumerable.Range(0, n)));
                Rejected<HashSet<int>>(With(ints, 4 + 4 * (n - 1), BitConverter.GetBytes(0)), "value");
            }

            var counted = NinoSerializer.Serialize(new HashSet<int>(Enumerable.Range(0, n)));
            Rejected<HashSet<int>>(With(counted, 0, BitConverter.GetBytes(int.MaxValue)), "set count");
        }
    }

    // Rejected as a new collection, and read into an existing one, which is then empty and usable.
    private static void Rejected<TCollection>(byte[] data, string what) where TCollection : class, new()
    {
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<TCollection>(data), what);
        var existing = new TCollection();
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref existing), what);
        Assert.AreEqual(0, Count(existing), what);
    }

    private static int Count(object collection) => ((System.Collections.IEnumerable)collection).Cast<object>().Count();

    private static byte[] With(byte[] data, int at, params byte[] bytes)
    {
        var copy = (byte[])data.Clone();
        bytes.CopyTo(copy, at);
        return copy;
    }

    /// <summary>
    /// A formatter of a user's may write a key's block otherwise than the key lies in memory: the table is linked by the
    /// key read, not by its bytes in the data. A key that is null there is invalid, as in every map.
    /// </summary>
    [TestMethod]
    public void KeysOfOtherBlocksAreLinkedAsRead()
    {
        foreach (int n in new[] { 1, 2, 3, 8, 9, 100 })
        {
            var map = Enumerable.Range(0, n).ToDictionary(i => i * 7 - 20, i => (long)i);
            var data = Write<Dictionary<int, long>,
                DictionaryFormatter<int, long, SwappedFormatter, UnmanagedFormatter<long>>>(map);
            Assert.AreEqual(4 + 12 * n, data.Length);
            var read = Read<Dictionary<int, long>,
                DictionaryFormatter<int, long, SwappedFormatter, UnmanagedFormatter<long>>>(data);
            CollectionAssert.AreEqual(map.ToList(), read.ToList());
            var set = Read<HashSet<int>, HashSetFormatter<HashSet<int>, int, SwappedFormatter>>(
                Write<HashSet<int>, HashSetFormatter<HashSet<int>, int, SwappedFormatter>>(new HashSet<int>(map.Keys)));
            Assert.IsTrue(map.Keys.All(key => read.ContainsKey(key) && set.Contains(key)), $"{n}");

            var optional = map.ToDictionary(p => (int?)p.Key, p => p.Value);
            data = Write<Dictionary<int?, long>,
                DictionaryFormatter<int?, long, FlaggedFormatter, UnmanagedFormatter<long>>>(optional);
            Assert.AreEqual(4 + 16 * n, data.Length);
            CollectionAssert.AreEqual(optional.ToList(), Read<Dictionary<int?, long>,
                DictionaryFormatter<int?, long, FlaggedFormatter, UnmanagedFormatter<long>>>(data).ToList());
            var hostile = With(data, 4 + 16 * (n - 1), 0);
            StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() => Read<Dictionary<int?, long>,
                DictionaryFormatter<int?, long, FlaggedFormatter, UnmanagedFormatter<long>>>(hostile)).Message, "null key");
        }
    }

    // An int with its halves swapped on the wire.
    private struct SwappedFormatter : INinoFormatter<int>
    {
        public int FixedSize => 4;
        public NinoBlockMap BlockMap() => new NinoBlockMap()
            .Item<short, UnmanagedFormatter<short>>(2).Item<short, UnmanagedFormatter<short>>(0);
        public void Serialize(int value, ref Writer writer) => writer.Write(Swap(value));
        public void WriteFixed(in int value, ref byte destination) => NinoUnsafe.Write(ref destination, Swap(value));
        public void Deserialize(ref Reader reader, ref int value) => value = Swap(reader.Read<int>());
        public void ReadBlock(ref int value, ref byte source) => value = Swap(NinoUnsafe.Read<int>(ref source));
        private static int Swap(int value) => value << 16 | (int)((uint)value >> 16);
    }

    // An int? as it lies in memory: a key of a fixed size, which Nino's own formatter does not write.
    private struct FlaggedFormatter : INinoFormatter<int?>
    {
        public int FixedSize => 8;
        public NinoBlockMap BlockMap() => new NinoBlockMap().Item<long, UnmanagedFormatter<long>>(0);
        public void Serialize(int? value, ref Writer writer) => writer.Write(Bits(value));
        public void WriteFixed(in int? value, ref byte destination) => NinoUnsafe.Write(ref destination, Bits(value));
        public void Deserialize(ref Reader reader, ref int? value) => value = Value(reader.Read<long>());
        public void ReadBlock(ref int? value, ref byte source) => value = Value(NinoUnsafe.Read<long>(ref source));
        private static long Bits(int? value) => value.HasValue ? (long)value.Value << 32 | 1 : 0;
        private static int? Value(long bits) => (byte)bits == 0 ? null : (int)(bits >> 32);
    }

    /// <summary>
    /// More keys than <see cref="NinoSettings.MaxHashCollisions"/> in one bucket, filled through the entry block and
    /// linked, are invalid data: longs whose halves cancel all hash to 0.
    /// </summary>
    [TestMethod]
    public void FloodedEntryBlocksAreRejected()
    {
        var keys = Enumerable.Range(1, NinoSettings.DefaultMaxHashCollisions + 2)
            .Select(i => (long)i << 32 | (uint)i).ToArray();
        Rejected<Dictionary<long, bool>>(NinoSerializer.Serialize(keys.ToDictionary(k => k, _ => true)), "map");
        Rejected<HashSet<long>>(NinoSerializer.Serialize(new HashSet<long>(keys)), "set");
    }

#if NET8_0_OR_GREATER
    /// <summary>
    /// Entry blocks that end the data right before an inaccessible page: the kernels' vectors stay inside the data for
    /// every count, and data cut short anywhere (in a key, a flag or a value) is invalid, read as a new collection and
    /// over one with the same keys.
    /// </summary>
    [TestMethod, DoNotParallelize]
    public void EntryBlocksAreReadWithinTheData()
    {
        foreach (int n in Counts)
        {
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => i, i => -i));
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => (long)i, i => (short)i));
            if (n <= 256)
                AtEnd(Enumerable.Range(0, n).ToDictionary(i => (byte)i, i => (long)i));
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => i, i => (i, (long)i)));
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => i, i => ((byte)i, (byte)i, (byte)i)));
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => i, i => (i * 0.5, (long)i, i * 0.5, (float)i, (byte)i)));
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => i, i => (i, Dates.AddDays(i))));
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => i, i => i % 3 == 0 ? (int?)null : i));
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => (long)i, i => i % 3 == 0 ? (byte?)null : (byte)i));
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => "key" + i, i => i % 3 == 0 ? (int?)null : i));
            AtEnd(Enumerable.Range(0, n).ToDictionary(i => "key" + i, i => (i, Dates.AddDays(i))));
            AtEnd(new HashSet<int>(Enumerable.Range(0, n)));
            AtEnd(new HashSet<long>(Enumerable.Range(0, n).Select(i => (long)i)));
        }

        static void AtEnd<TCollection>(TCollection value) where TCollection : class, System.Collections.IEnumerable
        {
            var data = NinoSerializer.Serialize(value);
            int count = Count(value);
            foreach (var target in new[] { null, value })
            {
                var at = GuardedMemory.AtEnd(data);
                if (at.IsEmpty)
                    return;
                var read = target;
                NinoDeserializer.Deserialize(at, ref read);
                Assert.AreEqual(count, Count(read));
                // Every cut of a small collection; of a larger one those within its last pair.
                for (int length = data.Length - 1; length >= 0 && (count < 10 || length > data.Length - 40); length--)
                {
                    var cut = GuardedMemory.AtEnd(data.AsSpan(0, length));
                    read = target == null ? null : NinoDeserializer.Deserialize<TCollection>(data);
                    try
                    {
                        NinoDeserializer.Deserialize(cut, ref read);
                        Assert.Fail($"{typeof(TCollection)} of {count}, {length} of {data.Length} bytes");
                    }
                    catch (NinoDataException)
                    {
                    }
                }
            }
        }
    }
#endif
}
