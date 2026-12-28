using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using static Nino.UnitTests.Rt;
using static Nino.UnitTests.CollectionFastPathFixtures;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// SortedList of raw keys and values written and read as raw pairs: unaligned writes, in-order and out-of-order reads,
/// duplicates, signed and unsigned keys, and keys split by their own comparer.
/// </summary>
[TestClass]
public class SortedListFastPathTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SplitAndPublicListRejectInvalidValuesBeforePublishing(bool useSplitArrays)
    {
        var list = new SortedList<int, bool>(Comparer<int>.Create((a, b) => b.CompareTo(a))) { [99] = true };
        var bytes = NinoSerializer.Serialize(new Dictionary<int, bool> { [1] = true, [2] = false });
        bytes[^1] = 2;
        Assert.ThrowsExactly<NinoDataException>(() =>
        {
            if (useSplitArrays)
            {
                NinoDeserializer.Deserialize(bytes, ref list);
                return;
            }

            list.Clear();
            var reader = new Reader(bytes);
            int count = reader.Read<int>();
            BclDictionaries<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>.ReadPublicSortedList(
                list, count, ref reader);
        });
        Assert.AreEqual(0, list.Count);
        list.Add(1, true);
        list.Add(2, false);
        CollectionAssert.AreEqual(new[] { 2, 1 }, list.Keys.ToArray());
    }

    [TestMethod]
    public void SortedListWritesRawPairsAtAnUnalignedOffset()
    {
        Check<int>(i => i, i => -13 * i - 1);
        Check<uint>(i => (uint)i, i => unchecked((uint)(-13 * i - 1)));
        Check<short>(i => (short)i, i => (short)(-13 * i - 1));
        Check<long>(i => (long)i << 34, i => -13L * i - 1);

        static void Check<T>(Func<int, T> key, Func<int, T> value)
        {
            for (int count = 0; count <= 65; count++)
            {
                var list = new SortedList<T, T>();
                for (int i = 0; i < count; i++)
                    list.Add(key(i), value(i));

                byte[] expected = NinoSerializer.Serialize(new Dictionary<T, T>(list));
                using var buffer = new NinoArrayBufferWriter();
                buffer.GetSpan(expected.Length + 2).Fill(0xA5);
                buffer.Advance(1);
                NinoSerializer.Serialize(list, buffer);
                CollectionAssert.AreEqual(expected, buffer.WrittenSpan.Slice(1).ToArray(), $"{typeof(T)} count={count}");
                Assert.AreEqual((byte)0xA5, buffer.WrittenSpan[0]);
                Assert.AreEqual((byte)0xA5, buffer.GetSpan(1)[0]);
            }
        }
    }

    [TestMethod]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(35)]
    [DataRow(65)]
    public void SortedListReadsRawPairsInOrderAndOutOfOrder(int count)
    {
        var expected = new SortedList<int, int>();
        for (int i = 0; i < count; i++)
            expected.Add(i * 3 - 5, -i * 13 - 1);

        using var buffer = OffsetWriter();
        NinoSerializer.Serialize(expected, buffer);
        byte[] bytes = buffer.WrittenSpan.Slice(1).ToArray();
        var list = new SortedList<int, int>(48) { [123] = 456 };
        NinoDeserializer.Deserialize(buffer.WrittenSpan.Slice(1), ref list);
        CollectionAssert.AreEqual(expected.ToList(), list.ToList());

        byte[] descending = NinoSerializer.Serialize(expected.Reverse().ToDictionary(p => p.Key, p => p.Value));
        NinoDeserializer.Deserialize(descending, ref list);
        CollectionAssert.AreEqual(expected.ToList(), list.ToList());
        var reverseComparer = new SortedList<int, int>(Comparer<int>.Create((a, b) => b.CompareTo(a)));
        NinoDeserializer.Deserialize(bytes, ref reverseComparer);
        CollectionAssert.AreEqual(expected.Reverse().ToList(), reverseComparer.ToList());
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize<SortedList<int, int>>(bytes.AsSpan(0, bytes.Length - 1)));

        foreach (int index in new[] { 1, 5, 9, count - 2 })
        {
            // Duplicates at the start, between vector groups and in the scalar tail.
            var duplicate = (byte[])bytes.Clone();
            Buffer.BlockCopy(bytes, 4 + (index - 1) * 8, duplicate, 4 + index * 8, 4);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<SortedList<int, int>>(duplicate));
            var reused = new SortedList<int, int>(48) { [123] = 456 };
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(duplicate, ref reused));
            var prefix = expected.Take(index).ToList();
            // The indexer overwrites the repeated key before AddUnique reports it.
            prefix[index - 1] = new KeyValuePair<int, int>(expected.Keys[index - 1], expected.Values[index]);
            CollectionAssert.AreEqual(prefix, reused.ToList());
        }
    }

    private enum UInt16Key : ushort { }
    private enum Int32Key : int { }
    private enum UInt64Key : ulong { }

    [TestMethod]
    public void SortedListReusesSignedAndUnsignedIntegralPairs()
    {
        Check(i => (sbyte)(i - 18), i => (sbyte)(i * 7));
        Check(i => (byte)(112 + i), i => (byte)~i);
        Check(i => (short)((i - 18) * 1_000), i => (short)~i);
        Check(i => (ushort)(0x7FF0 + i * 2), i => (ushort)~i);
        Check(i => 0x7FFF_FFE0u + (uint)i * 2, i => ~(uint)i);
        Check(i => i == 0 ? long.MinValue : ((long)i - 18) << 40, i => -((long)i << 42) - 1);
        Check(i => 0x7FFF_FFFF_FFFF_FFE0ul + (ulong)i * 2, i => ~(ulong)i);

        Check(i => (Int8Key)(i - 18), i => (Int8Key)(i * 7));
        Check(i => (UInt16Key)(0x7FF0 + i * 2), i => (UInt16Key)(ushort)~i);
        Check(i => (Int32Key)(i - 18), i => (Int32Key)~i);
        Check(i => (UInt64Key)(0x7FFF_FFFF_FFFF_FFE0ul + (ulong)i * 2), i => (UInt64Key)~(ulong)i);

        static void Check<T>(Func<int, T> key, Func<int, T> value) where T : unmanaged
        {
            var expected = new SortedList<T, T>();
            for (int i = 0; i < 35; i++)
                expected.Add(key(i), value(i));

            using var buffer = OffsetWriter();
            NinoSerializer.Serialize(expected, buffer);
            byte[] bytes = buffer.WrittenSpan.Slice(1).ToArray();
            var reused = new SortedList<T, T>(48) { [key(0)] = value(1) };
            var original = reused;
            NinoDeserializer.Deserialize(buffer.WrittenSpan.Slice(1), ref reused);
            Assert.AreSame(original, reused);
            Assert.AreSequenceEqual(expected, reused);
            Assert.AreEqual(48, reused.Capacity);

            byte[] descending = NinoSerializer.Serialize(expected.Reverse().ToDictionary(p => p.Key, p => p.Value));
            NinoDeserializer.Deserialize(descending, ref reused);
            Assert.AreSequenceEqual(expected, reused);
            var reverseComparer = new SortedList<T, T>(48, Comparer<T>.Create((a, b) => Comparer<T>.Default.Compare(b, a)));
            NinoDeserializer.Deserialize(bytes, ref reverseComparer);
            Assert.AreSequenceEqual(expected.Reverse(), reverseComparer);

            var truncated = bytes.AsSpan(0, bytes.Length - 1).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(truncated, ref reused));
        }
    }

    [TestMethod]
    public void SortedListSplitsRawPairsUsingTheIndexComparer()
    {
        var expected = new SortedList<ReverseIndex, uint>();
        for (int i = 0; i < 65; i++)
            expected.Add(new ReverseIndex(i), (uint)(i * 13));

        using var buffer = OffsetWriter();
        NinoSerializer.Serialize(expected, buffer);
        var bytes = buffer.WrittenSpan.Slice(1).ToArray();
        var reused = new SortedList<ReverseIndex, uint>(80);
        var original = reused;
        NinoDeserializer.Deserialize(buffer.WrittenSpan.Slice(1), ref reused);
        Assert.AreSame(original, reused);
        Assert.AreEqual(80, reused.Capacity);
        Assert.AreSequenceEqual(expected, reused);
        CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(reused));

        var unordered = expected.Reverse().ToDictionary(pair => pair.Key, pair => pair.Value);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(unordered), ref reused);
        Assert.AreSequenceEqual(expected, reused);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref reused));
    }

    public enum Rank : short
    {
    }

    public struct RawTwelve : IComparable<RawTwelve>
    {
        public int A, B, C;

        public int CompareTo(RawTwelve other) => A.CompareTo(other.A);
    }

    /// <summary>
    /// The one write and read of every raw pair (#350): keys and values of different sizes, with and without padding,
    /// enum and float keys (NaN orders first under the default comparer), at every length around the vector widths,
    /// write what a dictionary of the same pairs writes and read back in order, and out of order (a list keyed in reverse)
    /// through the adds.
    /// </summary>
    [TestMethod]
    public void SortedListMovesEveryRawPairAsItsPairs()
    {
        Check<int, uint>(i => i * 7 - 9, i => (uint)i * 0x9E3779B9u);
        Check<long, int>(i => (long)i << 33, i => -i);
        Check<byte, int>(i => (byte)i, i => i * 3);
        Check<int, long>(i => -i * 5, i => (long)i << 40);
        Check<int, double>(i => i * 7, i => i / 3.0);
        Check<int, Guid>(i => i * 3, i => new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11));
        Check<Guid, int>(i => new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11), i => -i);
        Check<int, RawTwelve>(i => i, i => new RawTwelve { A = i, B = i * 5, C = -i });
        Check<RawTwelve, long>(i => new RawTwelve { A = i, B = -i, C = 5 }, i => (long)i << 32);
        Check<Rank, Rank>(i => (Rank)(i - 20), i => (Rank)i);
        Check<Rank, long>(i => (Rank)(i - 20), i => -(long)i);
        Check<float, double>(i => i == 0 ? float.NaN : i * 0.5f - 3, i => i / 3.0);
        Check<ulong, ulong>(i => ((ulong)(uint)i << 60) + (uint)i, i => ulong.MaxValue - (ulong)i);
#if NET8_0_OR_GREATER
        Check<Int128, int>(i => ((Int128)(i / 3 - 15) << 68) | (uint)(i % 3), i => i * 7);
        Check<UInt128, long>(i => ((UInt128)(uint)(i / 3) << 96) | (uint)(i % 3), i => -i);
#endif

        // Pairs whose memory is their wire form but hold a bool are checked, never split as they lie.
        var flags = new SortedList<byte, bool>();
        for (int i = 0; i < 40; i++)
            flags.Add((byte)i, i % 3 == 0);
        byte[] bad = NinoSerializer.Serialize(flags);
        bad[4 + 2 * 37 + 1] = 2;
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<SortedList<byte, bool>>(bad));

        static void Check<TKey, TValue>(Func<int, TKey> key, Func<int, TValue> value)
        {
            foreach (int count in new[] { 0, 1, 3, 4, 7, 8, 15, 16, 17, 31, 32, 33, 63, 64, 65, 200 })
            {
                var list = new SortedList<TKey, TValue>();
                for (int i = 0; i < count; i++)
                    list.Add(key(i), value(i));

                string name = $"<{typeof(TKey).Name}, {typeof(TValue).Name}> count={count}";
                byte[] bytes = NinoSerializer.Serialize(list);
                CollectionAssert.AreEqual(NinoSerializer.Serialize(new Dictionary<TKey, TValue>(list)), bytes, name);
                var back = NinoDeserializer.Deserialize<SortedList<TKey, TValue>>(bytes);
                CollectionAssert.AreEqual(list.Keys.ToArray(), back.Keys.ToArray(), name);
                CollectionAssert.AreEqual(list.Values.ToArray(), back.Values.ToArray(), name);

                var reversed = new SortedList<TKey, TValue>(Comparer<TKey>.Create((a, b) => Comparer<TKey>.Default.Compare(b, a)));
                NinoDeserializer.Deserialize(bytes, ref reversed);
                CollectionAssert.AreEqual(list.Keys.Reverse().ToArray(), reversed.Keys.ToArray(), name);
                CollectionAssert.AreEqual(list.Values.Reverse().ToArray(), reversed.Values.ToArray(), name);

                if (count < 2)
                    continue;
                var unsorted = list.Reverse().ToArray();
                CollectionAssert.AreEqual(list.ToArray(),
                    NinoDeserializer.Deserialize<SortedList<TKey, TValue>>(NinoSerializer.Serialize(unsorted)).ToArray(),
                    name);
                unsorted[count / 2] = unsorted[count / 2 - 1];
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<SortedList<TKey, TValue>>(NinoSerializer.Serialize(unsorted)), name);
            }
        }
    }

    [TestMethod]
    public void SortedListUsesFloatingPointComparerOrder()
    {
        Check(float.NaN, float.NegativeInfinity, -0f, +0f, float.PositiveInfinity, i => (float)i);
        Check(double.NaN, double.NegativeInfinity, -0.0, +0.0, double.PositiveInfinity, i => (double)i);

        static void Check<T>(T nan, T min, T negativeZero, T positiveZero, T max, Func<int, T> number)
        {
            var list = new SortedList<T, int> { [nan] = 1, [min] = 2, [negativeZero] = 3, [max] = 4 };
            for (int i = 1; i <= 64; i++)
            {
                list.Add(number(-i), -i);
                list.Add(number(i), i);
            }

            byte[] bytes = NinoSerializer.Serialize(list);
            CollectionAssert.AreEqual(list.ToArray(), NinoDeserializer.Deserialize<SortedList<T, int>>(bytes).ToArray());
            byte[] reverse = NinoSerializer.Serialize(list.Reverse().ToArray());
            CollectionAssert.AreEqual(list.ToArray(), NinoDeserializer.Deserialize<SortedList<T, int>>(reverse).ToArray());

            foreach (T duplicate in new[] { nan, positiveZero })
            {
                var pairs = list.ToList();
                pairs.Insert(list.IndexOfKey(duplicate) + 1, new KeyValuePair<T, int>(duplicate, 5));
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<SortedList<T, int>>(NinoSerializer.Serialize(pairs.ToArray())));
            }
        }
    }

    [TestMethod]
    public void PackedPairsMoveEveryCommonSizeAtUnalignedOffsets()
    {
        CheckKeys<byte>();
        CheckKeys<short>();
        CheckKeys<int>();
        CheckKeys<long>();
        CheckKeys<Guid>();
        CheckKeys<RawTwelve>();

        static void CheckKeys<TKey>() where TKey : unmanaged
        {
            Check<TKey, byte>();
            Check<TKey, short>();
            Check<TKey, int>();
            Check<TKey, long>();
            Check<TKey, Guid>();
            Check<TKey, RawTwelve>();
        }

        static void Check<TKey, TValue>() where TKey : unmanaged where TValue : unmanaged
        {
            foreach (int count in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 15, 16, 17, 31, 32, 33, 63, 64, 65, 100, 127, 128, 129, 257 })
            {
                int a = System.Runtime.CompilerServices.Unsafe.SizeOf<TKey>();
                int b = System.Runtime.CompilerServices.Unsafe.SizeOf<TValue>();
                var keys = new TKey[count];
                var values = new TValue[count];
                var keyBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(keys.AsSpan());
                var valueBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan());
                for (int i = 0; i < keyBytes.Length; i++)
                    keyBytes[i] = (byte)(173 + i * 37);
                for (int i = 0; i < valueBytes.Length; i++)
                    valueBytes[i] = (byte)(239 + i * 41);

                var packed = new byte[2 + count * (a + b)];
                packed.AsSpan().Fill(0xA5);
                var expected = (byte[])packed.Clone();
                for (int i = 0; i < count; i++)
                {
                    int at = 1 + i * (a + b);
                    keyBytes.Slice(i * a, a).CopyTo(expected.AsSpan(at, a));
                    valueBytes.Slice(i * b, b).CopyTo(expected.AsSpan(at + a, b));
                }

                Nino.Core.Internal.NinoSimd.MovePairs<TKey, TValue, Nino.Core.Internal.NinoSimd.PackPairs>(
                    ref keys[0], ref values[0], ref packed[1], count);
                string shape = $"{a}+{b} count={count}";
                CollectionAssert.AreEqual(expected, packed, shape);
                var readKeys = new TKey[count];
                var readValues = new TValue[count];
                Nino.Core.Internal.NinoSimd.MovePairs<TKey, TValue, Nino.Core.Internal.NinoSimd.UnpackPairs>(
                    ref readKeys[0], ref readValues[0], ref packed[1], count);
                CollectionAssert.AreEqual(keyBytes.ToArray(),
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(readKeys.AsSpan()).ToArray(), shape);
                CollectionAssert.AreEqual(valueBytes.ToArray(),
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(readValues.AsSpan()).ToArray(), shape);
            }
        }
    }
}
