using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using Nino.Immutable;
using Nino.UnitTests.Subset.Blocks;

#nullable disable
namespace Nino.UnitTests
{
    /// <summary>
    /// Collections that are not one contiguous run (trees, linked lists, enumerators) gathered a chunk at a time
    /// through the run loops (<see cref="NinoGather"/>, #355 step 6): at counts on each side of a chunk's length, every
    /// element kind writes what an array of the elements in the collection's order writes and reads back to the same
    /// bytes; SortedList and PriorityQueue read straight into their storage for any pair (#350), and a read rejected
    /// half way leaves the collection empty.
    /// </summary>
    [TestClass]
    public class GatherTests
    {
        [TestMethod]
        public void StoragePublicFallbackStagesSortedSetBeforeCallingItsComparer()
        {
            int comparisons = 0;
            var set = new SortedSet<bool>(Comparer<bool>.Create((a, b) =>
            {
                comparisons++;
                return a.CompareTo(b);
            }));
            Assert.ThrowsExactly<NinoDataException>(() =>
            {
                var reader = new Reader(new byte[] { 0, 1, 2 });
                BclCollections<bool, UnmanagedFormatter<bool>>.ReadSortedStaged(set, 3, ref reader, canFill: false);
            });
            Assert.AreEqual(0, set.Count);
            Assert.AreEqual(0, comparisons);
        }

        [TestMethod]
        public void SortedDictionaryDecodesAllPairsBeforeCallingItsComparer()
        {
            int comparisons = 0;
            var map = new SortedDictionary<int, bool>(Comparer<int>.Create((a, b) =>
            {
                comparisons++;
                return a.CompareTo(b);
            }));
            var pairs = Enumerable.Range(0, 8).Select(i => new KeyValuePair<int, bool>(i, true)).ToArray();
            byte[] bytes = NinoSerializer.Serialize(pairs);
            bytes[^1] = 2;

            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref map));
            Assert.AreEqual(0, map.Count);
            Assert.AreEqual(0, comparisons);
        }

        [TestMethod]
        public void ConcurrentDictionaryDecodesTheRunBeforeHashingAndClearsAFailedCommit()
        {
            var comparer = new CountingComparer();
            var map = new ConcurrentDictionary<int, string>(comparer);
            var pairs = Enumerable.Range(0, 3000).Select(i => new KeyValuePair<int, string>(i, "v" + i)).ToArray();
            byte[] data = NinoSerializer.Serialize(pairs);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data.AsSpan(0, data.Length - 1), ref map));
            Assert.IsTrue(map.IsEmpty);
            Assert.AreEqual(0, comparer.Hashes);

            pairs[^1] = pairs[0];
            byte[] duplicate = NinoSerializer.Serialize(pairs);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(duplicate, ref map));
            Assert.IsTrue(map.IsEmpty);
            Assert.IsTrue(comparer.Hashes > 0);
            NinoDeserializer.Deserialize(data, ref map);
            Assert.AreEqual(pairs.Length, map.Count);
            Assert.AreEqual("v2999", map[2999]);
        }

        private sealed class CountingComparer : IEqualityComparer<int>
        {
            public int Hashes;
            public bool Equals(int x, int y) => x == y;
            public int GetHashCode(int obj)
            {
                Hashes++;
                return obj;
            }
        }

        [TestMethod]
        public void PolymorphicPairsStayUnpublishedOnTruncation()
        {
            var pairs = Enumerable.Range(0, 8).Select(i => new KeyValuePair<int, DispatchRoot>(i, Root(i))).ToArray();
            byte[] bytes = NinoSerializer.Serialize(pairs);
            int comparisons = 0;
            var sorted = new SortedDictionary<int, DispatchRoot>(Comparer<int>.Create((a, b) =>
            {
                comparisons++;
                return a.CompareTo(b);
            }));
            ConcurrentDictionary<int, DispatchRoot> concurrent = null;
            var previous = ImmutableDictionary<int, DispatchRoot>.Empty.Add(-1, Root(0));
            var immutable = previous;

            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref sorted));
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref concurrent));
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref immutable));
            Assert.AreEqual(0, sorted.Count);
            Assert.AreEqual(0, comparisons);
            Assert.IsNull(concurrent);
            Assert.AreSame(previous, immutable);
        }

        /// <summary>
        /// Values the keys' loop writes in front of the next key and values it does not, in runs on each side of the
        /// length from which it does, without and with free entries. The calls are made where the types are known: a
        /// type parameter's keys go through <see cref="CachedFormatter{T}"/>, which writes them pair by pair.
        /// </summary>
        [TestMethod]
        public void PolymorphicKeysAndTheirValuesKeepTheirWireOrder()
        {
            Check(i => -i, pairs => NinoSerializer.Serialize(pairs), map => NinoSerializer.Serialize(map));
            Check(i => (long)i << 33, pairs => NinoSerializer.Serialize(pairs), map => NinoSerializer.Serialize(map));
            Check(i => new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), pairs => NinoSerializer.Serialize(pairs),
                map => NinoSerializer.Serialize(map));
            Check(i => i % 3 == 0 ? null : new string('v', i), pairs => NinoSerializer.Serialize(pairs),
                map => NinoSerializer.Serialize(map));

            static void Check<TValue>(Func<int, TValue> value, Func<KeyValuePair<DispatchRoot, TValue>[], byte[]> writePairs,
                Func<Dictionary<DispatchRoot, TValue>, byte[]> writeMap)
            {
                foreach (int count in new[] { 1, 7, 8, 9, 10, 11, 40 })
                {
                    var pairs = Enumerable.Range(0, count)
                        .Select(i => new KeyValuePair<DispatchRoot, TValue>(Root(i), value(i))).ToArray();
                    CheckBytes(pairs, writePairs(pairs));

                    var keyed = pairs.Where(pair => pair.Key != null).ToArray();
                    var map = keyed.ToDictionary(pair => pair.Key, pair => pair.Value);
                    CheckBytes(map, writeMap(map));
                    if (keyed.Length < 4)
                        continue;
                    Assert.IsTrue(map.Remove(keyed[1].Key));
                    Assert.IsTrue(map.Remove(keyed[^2].Key));
                    CheckBytes(map, writeMap(map));
                }
            }

            static void CheckBytes<TValue>(ICollection<KeyValuePair<DispatchRoot, TValue>> pairs, byte[] bytes)
            {
                using var buffer = new NinoArrayBufferWriter();
                var writer = new Writer(buffer);
                writer.WriteLength(pairs.Count);
                foreach (var pair in pairs)
                {
                    NinoSerializer.Serialize(pair.Key, ref writer);
                    NinoSerializer.Serialize(pair.Value, ref writer);
                }
                writer.Flush();
                CollectionAssert.AreEqual(buffer.ToArray(), bytes, $"{typeof(TValue)}, {pairs.Count} pairs");
            }
        }

        [TestMethod]
        public void MixedPairsAndSparseFlatEntriesMatchStandaloneElements()
        {
            var map = new Dictionary<string, ForwardB>();
            var set = new HashSet<ForwardB>();
            var values = Enumerable.Range(0, 20).Select(i => new ForwardB { A = i, B = i + 1, D = $"value-{i}" }).ToArray();
            foreach (var value in values)
            {
                map.Add($"key-{value.A:D2}", value.A % 3 == 0 ? null : value);
                set.Add(value);
            }
            map.Remove("key-07");
            set.Remove(values[7]);
            set.Add(null);

            var buffer = new NinoArrayBufferWriter();
            var writer = new Writer(buffer);
            writer.WriteLength(map.Count);
            foreach (var pair in map)
            {
                writer.Write(pair.Key);
                NinoSerializer.Serialize(pair.Value, ref writer);
            }
            writer.Flush();
            byte[] bytes = buffer.ToArray();
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(map));
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(
                NinoDeserializer.Deserialize<Dictionary<string, ForwardB>>(bytes)));

            byte[] setBytes = NinoSerializer.Serialize(set.ToArray());
            CollectionAssert.AreEqual(setBytes, NinoSerializer.Serialize(set));
            CollectionAssert.AreEqual(setBytes, NinoSerializer.Serialize(
                NinoDeserializer.Deserialize<HashSet<ForwardB>>(setBytes)));

            Dictionary<string, ForwardB> fresh = null;
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref fresh));
            Assert.IsNull(fresh);
        }

        [NinoType]
        public struct ManagedSlot
        {
            public int Number;
            public string Name;
        }

        [TestMethod]
        public void ManagedNullableRunsKeepWireAndReuseExistingBodies()
        {
            var name = new string('n', 23);
            var item = new ManagedSlot { Number = 7, Name = name };
            ManagedSlot?[] source = { item, null, item, item, null, item, item, item };
            var buffer = new NinoArrayBufferWriter();
            var writer = new Writer(buffer);
            writer.WriteLength(source.Length);
            foreach (var value in source)
                NinoSerializer.Serialize(value, ref writer);
            writer.Flush();

            byte[] bytes = NinoSerializer.Serialize(source);
            CollectionAssert.AreEqual(buffer.ToArray(), bytes);
            var array = (ManagedSlot?[])source.Clone();
            var list = new List<ManagedSlot?>(source);
            var map = Enumerable.Range(0, source.Length).ToDictionary(i => i, i => source[i]);
            var existingMap = map;
            byte[] mapBytes = NinoSerializer.Serialize(map);
            array[1] = item;
            list[1] = item;
            map[1] = item;

            NinoDeserializer.Deserialize(bytes, ref array);
            NinoDeserializer.Deserialize(bytes, ref list);
            NinoDeserializer.Deserialize(mapBytes, ref map);
            Assert.AreSame(name, array[0].Value.Name);
            Assert.AreSame(name, list[0].Value.Name);
            Assert.AreSame(existingMap, map);
            CollectionAssert.AreEqual(mapBytes, NinoSerializer.Serialize(map));
            Assert.IsNull(array[1]);
            Assert.IsNull(list[1]);
            Assert.IsNull(map[1]);

            bytes[sizeof(int)] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ManagedSlot?[]>(bytes));
        }

        [TestMethod]
        [DoNotParallelize]
        public void NativeConcurrentStackReadBuildsNodesThatSurviveCompaction()
        {
            var values = Enumerable.Range(0, 29).ToArray();
            byte[] bytes = NinoSerializer.Serialize(new ConcurrentStack<int>(values));
            var unaligned = new byte[bytes.Length + 1];
            bytes.CopyTo(unaligned, 1);
            var stack = NinoDeserializer.Deserialize<ConcurrentStack<int>>(unaligned.AsSpan(1));
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

            stack.Push(-1);
            Assert.IsTrue(stack.TryPop(out int top));
            Assert.AreEqual(-1, top);
            var popped = new int[values.Length];
            Assert.AreEqual(values.Length, stack.TryPopRange(popped));
            CollectionAssert.AreEqual(values.Reverse().ToArray(), popped);
            Assert.IsTrue(stack.IsEmpty);
        }

        [TestMethod]
        public void StoragePublicFallbackWritesReservedSetInEnumerationOrder()
        {
            var set = new HashSet<int> { 9, 2, 7 };
            var bytes = new byte[set.Count * sizeof(int)];
            HashSetFormatter<HashSet<int>, int, UnmanagedFormatter<int>>.WriteRawEnumerated(set, set.Count,
                ref bytes[0], sizeof(int));
            CollectionAssert.AreEqual(set.SelectMany(BitConverter.GetBytes).ToArray(), bytes);

            var reserved = new byte[sizeof(int)];
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                HashSetFormatter<HashSet<int>, int, UnmanagedFormatter<int>>.WriteRawEnumerated(set, 1,
                    ref reserved[0], sizeof(int)));
            Assert.AreEqual(set.First(), BitConverter.ToInt32(reserved, 0));
        }

        [TestMethod]
        [DoNotParallelize]
        public void StoragePublicFallbackWritesDictionaryPairBeforeAdvancingItsEnumerator()
        {
            var map = new Dictionary<int, int> { [1] = 11, [2] = 22 };
            var buffer = new NinoArrayBufferWriter();
            int writes = 0;
            MutatingValueFormatter.OnWrite = () =>
            {
                writes++;
                map.Add(3, 33);
            };
            try
            {
                Assert.ThrowsExactly<InvalidOperationException>(() =>
                {
                    var writer = new Writer(buffer);
                    try
                    {
                        NinoDictionary<int, int, UnmanagedFormatter<int>, MutatingValueFormatter>.WriteEnumerated(
                            map, 2, ref writer);
                    }
                    finally
                    {
                        writer.Flush();
                    }
                });
            }
            finally
            {
                MutatingValueFormatter.OnWrite = null;
            }

            Assert.AreEqual(1, writes);
            CollectionAssert.AreEqual(new[] { 2, 1, 11 }.SelectMany(BitConverter.GetBytes).ToArray(), buffer.ToArray());
        }

        private struct MutatingValueFormatter : INinoFormatter<int>
        {
            internal static Action OnWrite;

            public void Serialize(int value, ref Writer writer)
            {
                writer.Write(value);
                OnWrite();
            }

            public void Deserialize(ref Reader reader, ref int value) => value = reader.Read<int>();
        }
        private static DispatchRoot Root(int i) => (i % 5) switch
        {
            0 => new DispatchSibling { A = i, D = i * 0.5 },
            1 => new DispatchLeaf { A = i, B = "leaf" + i, C = -i },
            2 => null,
            3 => new DispatchMid { A = i, B = "mid" + i },
            _ => new DispatchHolder { A = i, Kids = new List<DispatchRoot> { null, new DispatchSibling { A = -i } } },
        };

        [TestMethod]
        public void SequencesWriteTheirElementsAsAnArrayAcrossChunks()
        {
            Each(i => i * 7 - 3, sorted: true);                                       // raw
            Each(i => new PaddedItem { Id = i, Count = (short)i, Bound = i % 2 == 0 }, sorted: false); // raw, padded
            Each(i => (i, (long)i << 33), sorted: true);                              // a block
            Each(i => i % 3 == 0 ? null : (int?)i, sorted: true);                     // slots
            Each(i => new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.FromMinutes(i % 60)).AddTicks(i), sorted: true);
            Each(i => new GenericBlock<long> { A = i, Item = -i, B = i % 2 == 0 }, sorted: false);
            Each(i => i % 7 == 0 ? null : "s" + i, sorted: true);                     // strings
            Each(i => (i, i % 7 == 0 ? null : "s" + i), sorted: true);                // pairs and tuples with strings
            Each(i => ("s" + i % 100, i % 7 == 0 ? null : "t" + i), sorted: false);
            Each(i => new KeyValuePair<int, string>(i, "v" + i), sorted: false);
            Each(Root, sorted: false);                                                // a polymorphic base
        }

        [TestMethod]
        public void ConcurrentStackReferencePairsWriteBottomToTopAcrossChunks()
        {
            foreach (int count in Counts<(string, int)>())
            {
                var items = Enumerable.Range(0, count)
                    .Select(i => (i % 7 == 0 ? null : "s" + i, i))
                    .ToArray();
                Same(NinoSerializer.Serialize(items), new ConcurrentStack<(string, int)>(items), $"reference pairs x{count}");
            }
        }

        [TestMethod]
        public void DictionariesWriteTheirPairsAcrossChunks()
        {
            Pairs(i => i * 3L);
            Pairs(i => "v" + i);
            Pairs(i => i % 3 == 0 ? null : (int?)i);
            Pairs(Root);
        }

        [TestMethod]
        public void ImmutableSequencesOwnTheItemsOfAnUnalignedRunAndRejectInvalidValues()
        {
            long[] items = { long.MinValue, 42, long.MaxValue };
            byte[] bytes = new byte[] { 0 }.Concat(NinoSerializer.Serialize(items)).ToArray();
            var stack = NinoDeserializer.Deserialize<ImmutableStack<long>>(bytes.AsSpan(1));
            var queue = NinoDeserializer.Deserialize<IImmutableQueue<long>>(bytes.AsSpan(1));
            Array.Clear(bytes, 0, bytes.Length);
            CollectionAssert.AreEqual(items.Reverse().ToArray(), stack.ToArray());
            CollectionAssert.AreEqual(items, queue.ToArray());

            var invalid = NinoSerializer.Serialize(new[] { true, false, true });
            invalid[^1] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<IImmutableStack<bool>>(invalid));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ImmutableQueue<bool>>(invalid));
        }

        [TestMethod]
        public void ImmutableStackEnumeratorWritesBottomToTopAcrossChunks()
        {
            StackEnumerated<int, UnmanagedFormatter<int>>(i => i * 7 - 3);
            StackEnumerated<DispatchRoot, CachedFormatter<DispatchRoot>>(Root);
        }

        private static void StackEnumerated<T, TFormatter>(Func<int, T> make)
            where TFormatter : struct, INinoFormatter<T>
        {
            foreach (int count in Counts<T>())
            {
                var items = Enumerable.Range(0, count).Select(make).ToArray();
                var stack = ImmutableStack.CreateRange(items);
                using var buffer = new NinoArrayBufferWriter();
                var writer = new Writer(buffer);
                ImmutableStackFormatter<T, TFormatter>.WriteEnumerated(stack, ref writer);
                writer.Flush();
                CollectionAssert.AreEqual(NinoSerializer.Serialize(items), buffer.WrittenSpan.ToArray(),
                    $"{typeof(T).Name} x{count}");
            }
        }

        private static int[] Counts<T>()
        {
            int length = NinoGather<T>.Length;
            return new[] { 0, 1, 5, 8, 9, 31, 32, length - 1, length, length + 1, 2 * length + 3 };
        }

        private static IEnumerable<T> Yield<T>(IEnumerable<T> items)
        {
            foreach (var item in items)
                yield return item;
        }

        private static void Each<T>(Func<int, T> make, bool sorted)
        {
            foreach (int count in Counts<T>())
            {
                var items = Enumerable.Range(0, count).Select(make).ToArray();
                string name = $"{typeof(T).Name} x{count}";
                byte[] expected = NinoSerializer.Serialize(items);
                Same(expected, new LinkedList<T>(items), name);
                Same(expected, new ConcurrentQueue<T>(items), name);
                Same(expected, new ReadOnlyCollection<T>(items), name);
                Same(expected, new List<T>(items).AsReadOnly(), name + " list-backed read-only");
                Same(expected, (ICollection<T>)new ObservableCollection<T>(items), name);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(Yield(items)), name + " enumerated");
                Same(expected, new ConcurrentStack<T>(items), name);
                if (sorted)
                {
                    var set = new SortedSet<T>(items);
                    Same(NinoSerializer.Serialize(set.ToArray()), set, name);
                }

                Immutables(items, sorted, name);

#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
                var queue = new PriorityQueue<T, int>(items.Select((item, i) => (item, i % 17)));
                Same(NinoSerializer.Serialize(queue.UnorderedItems.ToArray()), queue, name);
                if (queue.TryDequeue(out _, out _))
                    queue.TryDequeue(out _, out _); // Fewer nodes than its array holds.
                Same(NinoSerializer.Serialize(queue.UnorderedItems.ToArray()), queue.UnorderedItems, name);
                if (sorted)
                {
                    var byItem = new PriorityQueue<int, T>(items.Select((item, i) => (i, item)));
                    Same(NinoSerializer.Serialize(byItem.UnorderedItems.ToArray()), byItem, name + " as priorities");
                }
#endif
            }
        }

        /// <summary>
        /// The immutable collections of <paramref name="items"/> walk their trees and nodes through the gather
        /// (<see cref="Nino.Core.CompilerServices.NinoTreeWalk"/>): each writes what an array of its elements in its
        /// enumerator's order writes (a stack's reversed, bottom to top).
        /// </summary>
        private static void Immutables<T>(T[] items, bool sorted, string name)
        {
            // A set of objects hashed by reference reads back in another order.
            bool hashedAlike = typeof(T).IsValueType || typeof(T) == typeof(string);
            Same(NinoSerializer.Serialize(items), ImmutableList.CreateRange(items), name);
            Same(NinoSerializer.Serialize(items), ImmutableQueue.CreateRange(items), name);
            // Grown at its back: its back stack not reversed yet (its enumerator), then reversed by that enumerator
            // and kept (its nodes), then dequeued past its front.
            var grown = items.Aggregate(ImmutableQueue<T>.Empty, (queue, item) => queue.Enqueue(item));
            if (items.Length > 1)
                Assert.IsFalse(QueueView<T>.TryChains(grown, out _, out _), name);
            Same(NinoSerializer.Serialize(items), grown, name + " grown", reads: false);
            Same(NinoSerializer.Serialize(items), grown, name + " grown, reversed", reads: false);
            if (items.Length > 1)
                Same(NinoSerializer.Serialize(items.Skip(1).ToArray()), grown.Dequeue(), name + " dequeued", reads: false);
            var stack = ImmutableStack.CreateRange(items);
            Same(NinoSerializer.Serialize(stack.Reverse().ToArray()), stack, name);
            var hashed = ImmutableHashSet.CreateRange(items.Where(item => item != null));
            Same(NinoSerializer.Serialize(hashed.ToArray()), hashed, name, reads: hashedAlike);
            var keyed = ImmutableDictionary.CreateRange(items.Where(item => item != null).Distinct()
                .Select((item, i) => new KeyValuePair<T, int>(item, i)));
            Same(NinoSerializer.Serialize(keyed.ToArray()), keyed, name, reads: hashedAlike);
            var byIndex = ImmutableDictionary.CreateRange(items.Select((item, i) => new KeyValuePair<int, T>(i * 3, item)));
            Same(NinoSerializer.Serialize(byIndex.ToArray()), byIndex, name);
            var array = ImmutableArray.CreateBuilder<T>(items.Length + 7); // Room past its count.
            array.AddRange(items);
            Same(NinoSerializer.Serialize(items), array, name);
            // Builders whose trees are half their collection's frozen nodes, half nodes of their own.
            var list = ImmutableList.CreateRange(items).ToBuilder();
            list.AddRange(items.Take(3));
            if (items.Length > 4)
                list.RemoveAt(items.Length / 2);
            Same(NinoSerializer.Serialize(list.ToArray()), list, name);
            var set = hashed.ToBuilder();
            if (items.Length > 4)
                set.Remove(items.First(item => item != null));
            Same(NinoSerializer.Serialize(set.ToArray()), set, name, reads: hashedAlike);
            var map = byIndex.ToBuilder();
            map.Remove(3);
            map.Add(-1, items.FirstOrDefault());
            Same(NinoSerializer.Serialize(map.ToArray()), map, name);
            if (!sorted)
                return;
            var ordered = ImmutableSortedSet.CreateRange(items);
            Same(NinoSerializer.Serialize(ordered.ToArray()), ordered, name);
            var sortedPairs = ImmutableSortedDictionary.CreateRange(items.Distinct().Where(item => item != null)
                .Select((item, i) => new KeyValuePair<T, string>(item, "v" + i)));
            Same(NinoSerializer.Serialize(sortedPairs.ToArray()), sortedPairs, name);
            var orderedBuilder = ordered.ToBuilder();
            var pairsBuilder = sortedPairs.ToBuilder();
            if (items.Length > 4)
            {
                orderedBuilder.Remove(items[items.Length / 2]);
                pairsBuilder.Remove(items.First(item => item != null));
            }
            Same(NinoSerializer.Serialize(orderedBuilder.ToArray()), orderedBuilder, name);
            Same(NinoSerializer.Serialize(pairsBuilder.ToArray()), pairsBuilder, name);
        }

        [TestMethod]
        public void ImmutableUnorderedRawSetsReadAcrossAlignmentChunks()
        {
            var items = Enumerable.Range(0, NinoGather<int>.Length + 3).Reverse().ToArray();
            var bytes = NinoSerializer.Serialize(items);
            Assert.IsTrue(NinoDeserializer.Deserialize<ImmutableHashSet<int>>(bytes).SetEquals(items));
            Assert.IsTrue(NinoDeserializer.Deserialize<ImmutableSortedSet<int>>(bytes).SetEquals(items));

            items[^1] = items[0];
            bytes = NinoSerializer.Serialize(items);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ImmutableHashSet<int>>(bytes));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ImmutableSortedSet<int>>(bytes));
        }

        [TestMethod]
        public void ImmutableHashBucketsOfEqualHashesAreWalkedInTheirOrder()
        {
            // A long's hash is its halves XORed: every i | (i << 32) hashes to 0, one bucket of them all.
            foreach (int count in new[] { 3, 40, 2 * NinoGather<long>.Length + 3 })
            {
                var colliding = Enumerable.Range(0, count).Select(i => (long)i | ((long)i << 32)).Concat(Enumerable.Range(1, 50).Select(i => (long)i * 7919));
                var set = ImmutableHashSet.CreateRange(colliding);
                var dictionary = ImmutableDictionary.CreateRange(set.Select(item => new KeyValuePair<long, string>(item, "v" + item)));
                // Not read back for the bytes: a bucket keeps its items in the order they were added, which a read
                // through the builder does not repeat.
                Same(NinoSerializer.Serialize(set.ToArray()), set, $"{count} colliding", reads: false);
                Same(NinoSerializer.Serialize(dictionary.ToArray()), dictionary, $"{count} colliding", reads: false);
            }

            var strings = new ConcurrentDictionary<string, DispatchRoot>(Enumerable.Range(0, 3000)
                .Select(i => new KeyValuePair<string, DispatchRoot>("k" + i, Root(i))));
            Same(NinoSerializer.Serialize(strings.ToArray()), strings, "string keys", reads: false);
        }

        [TestMethod]
        public void ImmutablePolymorphicValuesWriteCollisionBucketsInEnumerationOrder()
        {
            var colliding = Enumerable.Range(0, 135).Select(i => (long)i | ((long)i << 32));
            var other = Enumerable.Range(1, 35).Select(i => 7919L * i);
            var entries = colliding.Concat(other)
                .Select((key, i) => new KeyValuePair<long, DispatchRoot>(key, Root(i)));
            var map = ImmutableDictionary.CreateRange(entries);

            CollectionAssert.AreEqual(NinoSerializer.Serialize(map.ToArray()), NinoSerializer.Serialize(map));
        }

        /// <summary>A grouping that only enumerates: its count patched after its elements, which follow its key.</summary>
        private sealed class Enumerated<TKey, T> : IGrouping<TKey, T>
        {
            private readonly T[] _items;

            public Enumerated(TKey key, T[] items)
            {
                Key = key;
                _items = items;
            }

            public TKey Key { get; }
            public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        [TestMethod]
        public void GroupingsGatherTheirElementsAfterTheirKey()
        {
            foreach (int count in Counts<string>())
            {
                var items = Enumerable.Range(0, count).Select(i => i % 7 == 0 ? null : "g" + i).ToArray();
                var listed = items.GroupBy(_ => 5).SingleOrDefault() ?? new Enumerated<int, string>(5, items);
                byte[] expected = NinoSerializer.Serialize(listed);
                CollectionAssert.AreEqual(expected,
                    NinoSerializer.Serialize<IGrouping<int, string>>(new Enumerated<int, string>(5, items)), $"x{count}");
                var ints = Enumerable.Range(0, count).ToArray();
                CollectionAssert.AreEqual(
                    NinoSerializer.Serialize<IGrouping<int, int>>(new Enumerated<int, int>(5, ints)),
                    NinoSerializer.Serialize(ints.GroupBy(_ => 5).SingleOrDefault() ?? new Enumerated<int, int>(5, ints)),
                    $"ints x{count}");
            }
        }

        private static void Pairs<T>(Func<int, T> make)
        {
            foreach (int count in Counts<KeyValuePair<int, T>>())
            {
                var pairs = Enumerable.Range(0, count).Select(i => new KeyValuePair<int, T>(i * 5 - 7, make(i))).ToArray();
                string name = $"{typeof(T).Name} x{count}";
                byte[] expected = NinoSerializer.Serialize(pairs);
                Same(expected, new SortedDictionary<int, T>(pairs.ToDictionary(p => p.Key, p => p.Value)), name);
                Same(expected, new SortedList<int, T>(pairs.ToDictionary(p => p.Key, p => p.Value)), name);
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
                Same(expected, new OrderedDictionary<int, T>(pairs), name);
                var named = pairs.Select(p => new KeyValuePair<string, T>("k" + p.Key, p.Value)).ToArray();
                Same(NinoSerializer.Serialize(named), new OrderedDictionary<string, T>(named), name + " by string");
#endif
                // Read back into a table of another size, whose enumeration order may differ: the same pairs.
                var concurrent = new ConcurrentDictionary<int, T>(pairs);
                byte[] bytes = NinoSerializer.Serialize(concurrent);
                Same(NinoSerializer.Serialize(concurrent.ToArray()), concurrent, name, reads: false);
                var back = NinoDeserializer.Deserialize<ConcurrentDictionary<int, T>>(bytes);
                CollectionAssert.AreEqual(NinoSerializer.Serialize(pairs),
                    NinoSerializer.Serialize(back.OrderBy(p => p.Key).ToArray()), name + " read back");

                var byString = pairs.Select(p => new KeyValuePair<string, T>("k" + p.Key, p.Value))
                    .OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
                Same(NinoSerializer.Serialize(byString),
                    new SortedList<string, T>(byString.ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal),
                    name + " by string", reads: false);
                Same(NinoSerializer.Serialize(byString),
                    new SortedDictionary<string, T>(byString.ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal),
                    name + " by string", reads: false);
                var concurrentByString = new ConcurrentDictionary<string, T>(byString);
                Same(NinoSerializer.Serialize(concurrentByString.ToArray()), concurrentByString, name + " by string",
                    reads: false);
            }
        }

        /// <summary>
        /// <paramref name="value"/> writes <paramref name="expected"/>, and what is read back writes it too (unless
        /// <paramref name="reads"/> is false: a list whose comparer the read does not have, a table whose order the
        /// read does not keep).
        /// </summary>
        private static void Same<TCollection>(byte[] expected, TCollection value, string name, bool reads = true)
        {
            byte[] bytes = NinoSerializer.Serialize(value);
            CollectionAssert.AreEqual(expected, bytes, $"{typeof(TCollection).Name} of {name}");
            if (!reads)
                return;
            var back = NinoDeserializer.Deserialize<TCollection>(bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(back), $"{typeof(TCollection).Name} of {name}, read back");
            // Into the instance read: cleared and refilled.
            NinoDeserializer.Deserialize(bytes, ref back);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(back), $"{typeof(TCollection).Name} of {name}, refilled");
        }

        [TestMethod]
        public void NestedGathersOfTheSameKindTakeChunksOfTheirOwn()
        {
            var trees = new SortedDictionary<int, SortedSet<int>>();
            for (int i = 0; i < 50; i++)
                trees[i] = new SortedSet<int>(Enumerable.Range(i, i * 37));
            var back = RoundTrip(trees);
            Assert.AreEqual(50, back.Count);
            foreach (var pair in trees)
                CollectionAssert.AreEqual(pair.Value.ToArray(), back[pair.Key].ToArray());

            var lists = new LinkedList<LinkedList<string>>();
            for (int i = 0; i < 30; i++)
                lists.AddLast(new LinkedList<string>(Enumerable.Range(0, i * 200).Select(j => "x" + j)));
            var read = RoundTrip(lists);
            CollectionAssert.AreEqual(lists.Select(l => string.Join(",", l)).ToArray(),
                read.Select(l => string.Join(",", l)).ToArray());
        }

        private static T RoundTrip<T>(T value) => NinoDeserializer.Deserialize<T>(NinoSerializer.Serialize(value));

        [TestMethod]
        public void SortedListsReadAnyPairIntoTheirArrays()
        {
            var longs = new SortedList<long, double>(Enumerable.Range(0, 5000).ToDictionary(i => (long)i << 20, i => i * 0.25));
            CollectionAssert.AreEqual(longs.ToArray(), RoundTrip(longs).ToArray());
            var strings = new SortedList<int, string>(Enumerable.Range(0, 3000).ToDictionary(i => i, i => "v" + i));
            CollectionAssert.AreEqual(strings.ToArray(), RoundTrip(strings).ToArray());
            var mixed = new SortedList<short, PaddedItem>(Enumerable.Range(0, 3000)
                .ToDictionary(i => (short)i, i => new PaddedItem { Id = i, Count = (short)-i, Bound = i % 3 == 0 }));
            CollectionAssert.AreEqual(mixed.ToArray(), RoundTrip(mixed).ToArray());

            // Out of order (another writer): sorted as they are added.
            var shuffled = Enumerable.Range(0, 3000).Select(i => new KeyValuePair<int, string>((i * 7919) % 3001, "s" + i))
                .ToArray();
            var sorted = NinoDeserializer.Deserialize<SortedList<int, string>>(NinoSerializer.Serialize(shuffled));
            CollectionAssert.AreEqual(shuffled.OrderBy(p => p.Key).ToArray(), sorted.ToArray());

            // A key twice is invalid data.
            var twice = new[] { new KeyValuePair<long, int>(1, 1), new KeyValuePair<long, int>(2, 2), new KeyValuePair<long, int>(1, 3) };
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<SortedList<long, int>>(NinoSerializer.Serialize(twice)));
            var nulls = new[] { new KeyValuePair<string, int>("a", 1), new KeyValuePair<string, int>(null, 2) };
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<SortedList<string, int>>(NinoSerializer.Serialize(nulls)));
        }

#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        private enum HeapRank : sbyte
        {
            First = -2,
            Middle = 0,
            Last = 3
        }

        [TestMethod]
        public void PriorityQueuesReadAnyPairIntoTheirHeap()
        {
            var random = new Random(355);
            var floats = new PriorityQueue<long, float>(Enumerable.Range(0, 5000).Select(i => ((long)i, (float)random.NextDouble())));
            Assert.AreEqual(Dequeued(floats), Dequeued(RoundTrip(floats)));
            var special = new PriorityQueue<long, float>(new[]
            {
                (1L, float.PositiveInfinity), (2L, -0f), (3L, float.NaN),
                (4L, float.NegativeInfinity), (5L, +0f)
            });
            var specialBack = RoundTrip(special);
            CollectionAssert.AreEqual(special.UnorderedItems.ToArray(), specialBack.UnorderedItems.ToArray());
            Assert.IsTrue(specialBack.TryDequeue(out _, out float first) && float.IsNaN(first));
            Assert.IsTrue(specialBack.TryDequeue(out _, out float second) && float.IsNegativeInfinity(second));

            var ranks = new PriorityQueue<long, HeapRank>(new[]
            {
                (1L, HeapRank.Last), (2L, HeapRank.Middle), (3L, HeapRank.First), (4L, HeapRank.Last)
            });
            var ranksBack = RoundTrip(ranks);
            CollectionAssert.AreEqual(ranks.UnorderedItems.ToArray(), ranksBack.UnorderedItems.ToArray());
            Assert.AreEqual(3L, ranksBack.Dequeue());
            Assert.AreEqual(2L, ranksBack.Dequeue());
            var strings = new PriorityQueue<string, long>(Enumerable.Range(0, 3000).Select(i => ("e" + i, (long)random.Next(100))));
            CollectionAssert.AreEqual(strings.UnorderedItems.ToArray(), RoundTrip(strings).UnorderedItems.ToArray());

            // Published as a heap: used through the public API afterwards.
            var built = NinoDeserializer.Deserialize<PriorityQueue<string, long>>(NinoSerializer.Serialize(
                new PriorityQueue<string, long>(Enumerable.Range(0, 3000).Select(i => ("e" + i, (long)(i * 7919 % 3001))))));
            built.Enqueue("first", -1);
            Assert.AreEqual("first", built.Peek());
            Assert.AreEqual(3001, built.Count);
            long previous = long.MinValue;
            while (built.TryDequeue(out _, out long priority))
            {
                Assert.IsTrue(priority >= previous, $"{priority} after {previous}");
                previous = priority;
            }

            // Not a heap (another writer): enqueued in turn, each still dequeued by its priority.
            var descending = Enumerable.Range(0, 3000).Select(i => ("d" + i, (long)(3000 - i))).ToArray();
            var queue = NinoDeserializer.Deserialize<PriorityQueue<string, long>>(NinoSerializer.Serialize(descending));
            Assert.AreEqual(3000, queue.Count);
            long last = long.MinValue;
            while (queue.TryDequeue(out _, out long priority))
            {
                Assert.IsTrue(priority >= last);
                last = priority;
            }
        }

        private static string Dequeued<TElement, TPriority>(PriorityQueue<TElement, TPriority> queue)
        {
            var copy = new PriorityQueue<TElement, TPriority>(queue.UnorderedItems);
            var order = new List<TPriority>();
            while (copy.TryDequeue(out _, out var priority))
                order.Add(priority);
            return string.Join(",", order);
        }
#endif

        [TestMethod]
        public void ARejectedReadLeavesTheCollectionEmpty()
        {
            Rejected(new LinkedList<int>(Enumerable.Range(0, 9000)), new LinkedList<int>(new[] { 1, 2 }), l => l.Count);
            Rejected(new LinkedList<string>(Enumerable.Range(0, 5000).Select(i => "s" + i)),
                new LinkedList<string>(new[] { "a" }), l => l.Count);
            Rejected(new LinkedList<(int, string)>(Enumerable.Range(0, 5000).Select(i => (i, "s" + i))),
                new LinkedList<(int, string)>(new[] { (1, "a") }), l => l.Count);
            Rejected(new SortedList<int, long>(Enumerable.Range(0, 5000).ToDictionary(i => i, i => (long)i)),
                new SortedList<int, long> { [1] = 1 }, l => l.Count);
            Rejected(new SortedList<int, string>(Enumerable.Range(0, 5000).ToDictionary(i => i, i => "v" + i)),
                new SortedList<int, string> { [1] = "a" }, l => l.Count);
            Rejected(new ConcurrentDictionary<int, string>(Enumerable.Range(0, 5000)
                .Select(i => new KeyValuePair<int, string>(i, "v" + i))), null, d => d?.Count ?? 0, expectEmpty: false);
            // Read into its heap (.NET 10), published only once whole.
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
            Rejected(new PriorityQueue<string, long>(Enumerable.Range(0, 5000).Select(i => ("e" + i, (long)i))),
                new PriorityQueue<string, long>(new[] { ("a", 1L) }), q => q.Count);
            Rejected(new PriorityQueue<long, (int, long)>(Enumerable.Range(0, 5000).Select(i => ((long)i, (i, (long)i)))),
                new PriorityQueue<long, (int, long)>(new[] { (1L, (1, 1L)) }), q => q.Count);
#endif
        }

        /// <summary>
        /// Every proper prefix of <paramref name="value"/>'s bytes is invalid data, and read into
        /// <paramref name="target"/> leaves it as it was (a count the data cannot hold is rejected first) or empty,
        /// never half filled.
        /// </summary>
        private static void Rejected<T>(T value, T target, Func<T, int> count, bool expectEmpty = true)
        {
            byte[] bytes = NinoSerializer.Serialize(value);
            int before = target == null ? 0 : count(target);
            foreach (int cut in new[] { 4, 5, bytes.Length / 3, bytes.Length / 2, bytes.Length - 1 })
            {
                var into = target;
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes.AsSpan(0, cut), ref into),
                    $"{typeof(T).Name} cut at {cut}");
                if (expectEmpty)
                    Assert.IsTrue(count(into) == 0 || count(into) == before,
                        $"{typeof(T).Name} cut at {cut}: {count(into)}");
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<T>(bytes.AsSpan(0, cut)));
            }
        }
    }
}
