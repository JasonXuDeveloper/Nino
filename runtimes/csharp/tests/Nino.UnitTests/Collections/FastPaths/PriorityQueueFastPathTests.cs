using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using static Nino.UnitTests.Rt;
using static Nino.UnitTests.CollectionFastPathFixtures;

#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// PriorityQueue written as raw (element, priority) pairs in heap order and read back without changing insertion order.
/// </summary>
[TestClass]
public class PriorityQueueFastPathTests
{
    [TestMethod]
    public void ForcedPublicHeapPreservesNaNAndTiedPriorityOrder()
    {
        var items = new[] { ("one", 1f), ("nan", float.NaN), ("tie", 1f), ("zero", 0f) };
        var comparer = Comparer<float>.Create((a, b) => b.CompareTo(a));
        var expected = new PriorityQueue<string, float>(comparer);
        foreach (var item in items)
            expected.Enqueue(item.Item1, item.Item2);

        var queue = new PriorityQueue<string, float>(comparer);
        var reader = new Reader(NinoSerializer.Serialize(items));
        int count = reader.Read<int>();
        PriorityQueueFormatter<string, float, StringFormatter, UnmanagedFormatter<float>>.ReadPublic(
            queue, count, ref reader);
        CollectionAssert.AreEqual(expected.UnorderedItems.ToArray(), queue.UnorderedItems.ToArray());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RejectedHeapDoesNotPublishMalformedNodes(bool useHeap)
    {
        var pairs = new[] { (1, true), (2, false) };
        var bytes = NinoSerializer.Serialize(pairs);
        bytes[^1] = 2;
        var queue = new PriorityQueue<int, bool>(pairs.Length);

        Assert.ThrowsExactly<NinoDataException>(() =>
        {
            if (useHeap)
            {
                NinoDeserializer.Deserialize(bytes, ref queue);
                return;
            }

            var reader = new Reader(bytes);
            int count = reader.Read<int>();
            PriorityQueueFormatter<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>.ReadPublic(
                queue, count, ref reader);
        });
        Assert.AreEqual(0, queue.Count);
        queue.Enqueue(3, true);
        Assert.AreEqual(3, queue.Dequeue());
    }

    [TestMethod]
    public void PriorityQueueWritesRawPairsInHeapOrder()
    {
        Check(i => i * 7, i => -13 * i, Comparer<int>.Create((a, b) => b.CompareTo(a)));
        Check(i => new Subset.Corner.RawPadded { A = (byte)i, B = -i, C = (short)i, D = 7L * i },
            i => -13 * i, Comparer<int>.Default);
        Check(i => new ReverseIndex(i), i => (ushort)(13 * i),
            Comparer<ushort>.Create((a, b) => b.CompareTo(a)));
        Check(i => (Int8Key)i, i => new ReverseIndex(i * 13), Comparer<ReverseIndex>.Default);

        static void Check<T, TPriority>(Func<int, T> create, Func<int, TPriority> priorityOf,
            IComparer<TPriority> comparer)
        {
            var queue = new PriorityQueue<T, TPriority>(32, comparer);
            for (int i = 0; i < 19; i++)
                queue.Enqueue(create(i), priorityOf(i));

            using var expected = new NinoArrayBufferWriter();
            NinoSerializer.Serialize(queue.Count, expected);
            foreach (var (element, priority) in queue.UnorderedItems)
            {
                NinoSerializer.Serialize(element, expected);
                NinoSerializer.Serialize(priority, expected);
            }

            using var actual = OffsetWriter();
            NinoSerializer.Serialize(queue, actual);
            CollectionAssert.AreEqual(expected.WrittenSpan.ToArray(), actual.WrittenSpan.Slice(1).ToArray());
        }
    }

    [TestMethod]
    [DataRow(19)]
    [DataRow(34)]
    public void PriorityQueueReadsRawHeapWithoutChangingInsertionOrder(int count)
    {
        foreach (int unorderedIndex in new[] { -1, 3, 8, count - 1 })
        foreach (bool customComparer in new[] { false, true })
        foreach (int capacity in new[] { 1, 64 })
        {
            var comparer = customComparer ? Comparer<int>.Create((a, b) => b.CompareTo(a)) : Comparer<int>.Default;
            var expected = new PriorityQueue<int, int>(capacity, comparer);
            var actual = new PriorityQueue<int, int>(capacity, comparer);
            actual.Enqueue(-1, 0);
            using var buffer = OffsetWriter();
            NinoSerializer.Serialize(count, buffer);
            for (int i = 0; i < count; i++)
            {
                int priority = i == unorderedIndex ? int.MinValue : i / 3;
                expected.Enqueue(i, priority);
                NinoSerializer.Serialize(i, buffer);
                NinoSerializer.Serialize(priority, buffer);
            }

            var original = actual;
            NinoDeserializer.Deserialize(buffer.WrittenSpan.Slice(1), ref actual);
            Assert.AreSame(original, actual);
            Assert.AreEqual(expected.EnsureCapacity(0), actual.EnsureCapacity(0));
            CollectionAssert.AreEqual(expected.UnorderedItems.ToList(), actual.UnorderedItems.ToList());
            while (expected.TryDequeue(out int element, out int priority))
            {
                Assert.IsTrue(actual.TryDequeue(out int actualElement, out int actualPriority));
                Assert.AreEqual((element, priority), (actualElement, actualPriority));
            }
        }
    }

    [TestMethod]
    public void PriorityQueueUsesTheCheckedHeapForReferencePairs()
    {
        Assert.IsTrue(PriorityQueueHeap.Plan<string, string>.Usable);
        var queue = new PriorityQueue<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < 17; i++)
            queue.Enqueue(i.ToString(), (16 - i).ToString("D2"));

        var expected = queue.UnorderedItems.ToArray();
        byte[] bytes = NinoSerializer.Serialize(queue);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(expected), bytes);

        var target = new PriorityQueue<string, string>(StringComparer.Ordinal);
        NinoDeserializer.Deserialize(bytes, ref target);
        CollectionAssert.AreEqual(expected, target.UnorderedItems.ToArray());
    }

    [TestMethod]
    public void PriorityQueueFallbackEnqueuesInWireOrderAndRejectsTruncation()
    {
        // These pairs violate heap order, so even a queue with a checked layout enqueues them in wire order.
        Check(10, 20, 30, 40, 50);
        Check("ten", "twenty", "thirty", "forty", "fifty");

        static void Check<T>(T first, T second, T third, T fourth, T fifth)
        {
            var pairs = new[] { (first, 2), (second, 1), (third, 3), (fourth, 1), (fifth, 3) };
            byte[] bytes = NinoSerializer.Serialize(pairs);
            var comparer = Comparer<int>.Create((a, b) => b.CompareTo(a));

            var fresh = NinoDeserializer.Deserialize<PriorityQueue<T, int>>(bytes);
            AssertOrder(fresh, Comparer<int>.Default);

            var reused = new PriorityQueue<T, int>(comparer);
            reused.Enqueue(first, 99);
            var original = reused;
            NinoDeserializer.Deserialize(bytes, ref reused);
            Assert.AreSame(original, reused);
            Assert.AreSame(comparer, reused.Comparer);
            AssertOrder(reused, comparer);

            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<PriorityQueue<T, int>>(bytes.AsSpan(0, bytes.Length - 1)));
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref reused));

            void AssertOrder(PriorityQueue<T, int> actual, IComparer<int> priorityComparer)
            {
                var expected = new PriorityQueue<T, int>(priorityComparer);
                foreach (var (element, priority) in pairs)
                    expected.Enqueue(element, priority);
                CollectionAssert.AreEqual(expected.UnorderedItems.ToArray(), actual.UnorderedItems.ToArray());
            }
        }
    }
}
#endif
