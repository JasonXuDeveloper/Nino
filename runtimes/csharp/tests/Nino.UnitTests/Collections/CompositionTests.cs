using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using Nino.UnitTests.Subset.Blocks;
using MaybeFormatter = Nino.Core.NullableFormatter<int, Nino.Core.UnmanagedFormatter<int>>;
using MixedFormatter = NinoGen.Nino_UnitTests_DispatchTests_MixedRootFormatter;
using OpenFormatter = NinoGen.Nino_UnitTests_CompositionTests_OpenItemFormatter;
using RootFormatter = NinoGen.Nino_UnitTests_DispatchRootFormatter;
using SealedFormatter = NinoGen.Nino_UnitTests_CompositionTests_SealedItemFormatter;

#nullable disable
namespace Nino.UnitTests
{
    /// <summary>
    /// Composites (a <c>KeyValuePair</c>, a value tuple of two) compose what their items do on a run, one rule for all of
    /// them (NinoItems): a run holding strings through the item loops, a polymorphic item through its base's run loop,
    /// the other one in front of it or behind it, one holding a collection value by value, and a dropped composite's
    /// items recycled. The bytes are always each item's own write.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class CompositionTests
    {
        private static string Text(int i) => (i % 4) switch
        {
            0 => null,
            1 => "",
            2 => "héllo" + i,
            _ => new string('x', 50 + i % 90),
        };

        /// <summary>The count, then each tuple's items through their own formatters.</summary>
        private static byte[] Expected<T1, T2, TF1, TF2>(IReadOnlyCollection<(T1, T2)> values)
            where TF1 : struct, INinoFormatter<T1>
            where TF2 : struct, INinoFormatter<T2>
        {
            var buffer = new NinoArrayBufferWriter();
            var writer = new Writer(buffer);
            writer.WriteLength(values.Count);
            foreach (var (a, b) in values)
            {
                default(TF1).Serialize(a, ref writer);
                default(TF2).Serialize(b, ref writer);
            }

            writer.Flush();
            return buffer.ToArray();
        }

        private static void Tuples<T1, T2, TF1, TF2>(Func<int, T1> first, Func<int, T2> second, bool cursor)
            where TF1 : struct, INinoFormatter<T1>
            where TF2 : struct, INinoFormatter<T2>
        {
            string name = $"({typeof(T1).Name}, {typeof(T2).Name})";
            Assert.AreEqual(cursor, NinoKind<ValueTupleFormatter<T1, T2, TF1, TF2>>.Cursor, name);
            foreach (int count in new[] { 0, 1, 7, 300 })
            {
                var array = Enumerable.Range(0, count).Select(i => (first(i), second(i))).ToArray();
                var list = array.ToList();
                byte[] expected = Expected<T1, T2, TF1, TF2>(array);
                byte[] bytes = NinoSerializer.Serialize(array);
                CollectionAssert.AreEqual(expected, bytes, name);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(list), name);
                CollectionAssert.AreEqual(array, NinoDeserializer.Deserialize<(T1, T2)[]>(bytes), name);
                CollectionAssert.AreEqual(list, NinoDeserializer.Deserialize<List<(T1, T2)>>(bytes), name);

                // Into an existing array of the length: each item read over the old one.
                var existing = Enumerable.Range(0, count).Select(i => (first(i + 1), second(i + 1))).ToArray();
                NinoDeserializer.Deserialize(bytes, ref existing);
                CollectionAssert.AreEqual(array, existing, name);

                for (int cut = 4; cut < bytes.Length; cut += Math.Max(1, bytes.Length / 31))
                {
                    var prefix = bytes.AsSpan(0, cut).ToArray();
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<(T1, T2)[]>(prefix),
                        $"{name}, cut {cut}");
                }
            }
        }

        /// <summary>
        /// Value tuples of two with a string among their items take the item loops, as a pair does (a list, an
        /// array, in both encodings' default form), and write each item's bytes.
        /// </summary>
        [TestMethod]
        public void TuplesHoldingStringsTakeTheStringRuns()
        {
            Tuples<int, string, UnmanagedFormatter<int>, StringFormatter>(i => i * 3, Text, true);
            Tuples<string, string, StringFormatter, StringFormatter>(Text, i => Text(i + 1), true);
            Tuples<string, long, StringFormatter, UnmanagedFormatter<long>>(Text, i => -i * 1000L, true);
            Tuples<string, DateTimeOffset, StringFormatter, DateTimeOffsetFormatter>(Text,
                i => new DateTimeOffset(2021, 3, 4, 5, 6, 7, TimeSpan.FromMinutes(i % 300)), true);
            // A tuple of values is a block, not a cursor run.
            Tuples<int, long, UnmanagedFormatter<int>, UnmanagedFormatter<long>>(i => i, i => i * 7L, false);
        }

        /// <summary>
        /// A value tuple of two whose second item is a polymorphic base with a run loop composes onto that loop, its
        /// first item written by it, as a pair does: the bytes of each item's own write.
        /// </summary>
        [TestMethod]
        public void TuplesOfAPolymorphicItemTakeItsRunLoop()
        {
            Assert.IsTrue(NinoKind<ValueTupleFormatter<int, DispatchRoot, UnmanagedFormatter<int>, RootFormatter>>.Runs);
            Assert.IsTrue(NinoKind<ValueTupleFormatter<string, DispatchRoot, StringFormatter, RootFormatter>>.Runs);
            DispatchRoot Root(int i) => (i % 3) switch
            {
                0 => null,
                1 => new DispatchLeaf { A = i, B = "b" + i, C = -i },
                _ => new DispatchSibling { A = i * 2, D = i * 0.5 },
            };

            foreach (int count in new[] { 0, 1, 40 })
            {
                var ints = Enumerable.Range(0, count).Select(i => (i, Root(i))).ToList();
                byte[] bytes = NinoSerializer.Serialize(ints);
                CollectionAssert.AreEqual(
                    Expected<int, DispatchRoot, UnmanagedFormatter<int>, RootFormatter>(ints), bytes);
                var back = NinoDeserializer.Deserialize<List<(int, DispatchRoot)>>(bytes);
                Assert.AreEqual(count, back.Count);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(back));

                var strings = Enumerable.Range(0, count).Select(i => (Text(i), Root(i))).ToArray();
                CollectionAssert.AreEqual(
                    Expected<string, DispatchRoot, StringFormatter, RootFormatter>(strings),
                    NinoSerializer.Serialize(strings));
            }
        }

        // Positional: the item loops take only such a sealed class as one of two items (NinoKind.SealedRunItem). In this
        // assembly, as no other one sees the formatters that the tests bind.
        [NinoType]
        public sealed class SealedItem
        {
            public int A;
            public string B;
            public long C;
        }

        [NinoType]
        public class OpenItem
        {
            public int A;
            public string B;
        }

        private static SealedItem Sealed(int i) =>
            i % 4 == 2 ? null : new SealedItem { A = i, B = Text(i), C = (long)i << 40 };

        private static OpenItem Open(int i) => i % 4 == 1 ? null : new OpenItem { A = i, B = Text(i) };

        private static int? Maybe(int i) => i % 3 == 0 ? null : i;

        // Of a base whose types a table finds: copies and bodies of other kinds side by side.
        private static DispatchTests.MixedRoot Mixed(int i) => (i % 6) switch
        {
            0 => new DispatchTests.Mixed84 { Id = i, A = -i, T = ~i },
            1 => new DispatchTests.MixedText0 { Id = i, S = Text(i) },
            2 => null,
            3 => new DispatchTests.Mixed5 { Id = i, A = (byte)i },
            4 => new DispatchTests.MixedInts { Id = i, A = new[] { i, 1, 2 } },
            _ => new DispatchTests.MixedOpen { Id = i, S = "open" }
        };

        /// <summary>
        /// <typeparamref name="TFormatter"/> without its runs: a collection over it writes and reads one element after
        /// the other, each by the element's own methods.
        /// </summary>
        private readonly struct Alone<T, TFormatter> : INinoFormatter<T> where TFormatter : struct, INinoFormatter<T>
        {
            public void Serialize(T value, ref Writer writer) => default(TFormatter).Serialize(value, ref writer);
            public void Deserialize(ref Reader reader, ref T value) =>
                default(TFormatter).Deserialize(ref reader, ref value);
        }

        /// <summary>
        /// A composite of two with a polymorphic item, a flat class or a nullable, the other item in front of it or behind
        /// it: a run of any length, on both sides of those its loops start at, writes and reads what the collection does
        /// element by element, into the same objects, and refuses the same data.
        /// </summary>
        [TestMethod]
        public void CompositesInRunsDoWhatEachDoesAlone()
        {
            Assert.IsTrue(NinoKind<ValueTupleFormatter<DispatchRoot, int, RootFormatter, UnmanagedFormatter<int>>>.ReadRuns);
            Assert.IsTrue(NinoKind<ValueTupleFormatter<DispatchRoot, string, RootFormatter, StringFormatter>>.ReadRuns);
            Assert.IsTrue(NinoKind<KeyValuePairFormatter<DispatchRoot, int, RootFormatter, UnmanagedFormatter<int>>>.ReadRuns);
            Assert.IsTrue(NinoKind<SealedFormatter>.SealedRunItem);
            Assert.IsTrue(NinoKind<OpenFormatter>.Flat && !NinoKind<OpenFormatter>.SealedRunItem);

            BothWays<DispatchRoot, int, RootFormatter, UnmanagedFormatter<int>>(RunTests.Root, i => -i, everywhere: true);
            BothWays<DispatchRoot, long, RootFormatter, UnmanagedFormatter<long>>(RunTests.Root, i => (long)i << 33);
            BothWays<DispatchRoot, Guid, RootFormatter, UnmanagedFormatter<Guid>>(RunTests.Root,
                i => new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10));
            BothWays<DispatchRoot, string, RootFormatter, StringFormatter>(RunTests.Root, Text);
            BothWays<DispatchRoot, int?, RootFormatter, MaybeFormatter>(RunTests.Root, Maybe);
            BothWays<DispatchRoot, SealedItem, RootFormatter, SealedFormatter>(RunTests.Root, Sealed);
            BothWays<DispatchRoot, OpenItem, RootFormatter, OpenFormatter>(RunTests.Root, Open);
            BothWays<DispatchRoot, DispatchRoot, RootFormatter, RootFormatter>(RunTests.Root, RunTests.Root);
            BothWays<DispatchTests.MixedRoot, int, MixedFormatter, UnmanagedFormatter<int>>(Mixed, i => -i);
            BothWays<DispatchTests.MixedRoot, string, MixedFormatter, StringFormatter>(Mixed, Text);
            BothWays<SealedItem, int, SealedFormatter, UnmanagedFormatter<int>>(Sealed, i => -i);
            BothWays<SealedItem, string, SealedFormatter, StringFormatter>(Sealed, Text, everywhere: true);
            BothWays<OpenItem, int, OpenFormatter, UnmanagedFormatter<int>>(Open, i => -i);
            BothWays<int?, int, MaybeFormatter, UnmanagedFormatter<int>>(Maybe, i => -i);

            static void BothWays<T1, T2, TF1, TF2>(Func<int, T1> first, Func<int, T2> second, bool everywhere = false)
                where TF1 : struct, INinoFormatter<T1>
                where TF2 : struct, INinoFormatter<T2>
            {
                Each<T1, T2, TF1, TF2>(first, i => second(i + 1), everywhere);
                Each<T2, T1, TF2, TF1>(second, i => first(i + 1), everywhere);
            }

            static void Each<T1, T2, TF1, TF2>(Func<int, T1> first, Func<int, T2> second, bool everywhere)
                where TF1 : struct, INinoFormatter<T1>
                where TF2 : struct, INinoFormatter<T2>
            {
                InRuns<(T1, T2), ValueTupleFormatter<T1, T2, TF1, TF2>>(i => (first(i), second(i)),
                    item => new object[] { item.Item1, item.Item2 }, everywhere);
                InRuns<KeyValuePair<T1, T2>, KeyValuePairFormatter<T1, T2, TF1, TF2>>(
                    i => new KeyValuePair<T1, T2>(first(i), second(i)),
                    item => new object[] { item.Key, item.Value }, everywhere);
            }

            static void InRuns<T, TFormatter>(Func<int, T> make, Func<T, object[]> items, bool everywhere)
                where TFormatter : struct, INinoFormatter<T>
            {
#if NET10_0_OR_GREATER && !NINO_CORE_NETSTANDARD
                const bool valuesHaveLoop = true;
#else
                const bool valuesHaveLoop = false; // NinoItems.HasRunLoop says why.
#endif
                Assert.AreEqual(valuesHaveLoop || RuntimeHelpers.IsReferenceOrContainsReferences<T>(),
                    NinoKind<TFormatter>.Runs, typeof(T).ToString());
                foreach (int count in new[] { 0, 1, 2, 3, 4, 7, 8, 9, 40 })
                {
                    T[] values = Enumerable.Range(0, count).Select(make).ToArray();
                    // Every other element holds objects of the types the data has for it: the kinds repeat within 60.
                    T[] Old() => Enumerable.Range(0, count).Select(i => make(i % 2 == 0 ? i + 60 : i + 1)).ToArray();
                    AsAlone<T[], ArrayFormatter<T, TFormatter>, ArrayFormatter<T, Alone<T, TFormatter>>, T>(
                        values, Old, all => all.ToArray(), all => all.SelectMany(items));
                    if (!everywhere)
                        continue;

                    AsAlone<List<T>, ListFormatter<List<T>, T, TFormatter>,
                        ListFormatter<List<T>, T, Alone<T, TFormatter>>, T>(
                        values, Old, all => all.ToList(), all => all.SelectMany(items));
                    AsAlone<HashSet<T>, HashSetFormatter<HashSet<T>, T, TFormatter>,
                        HashSetFormatter<HashSet<T>, T, Alone<T, TFormatter>>, T>(
                        values, Old, all => all.ToHashSet(), all => all.SelectMany(items));
                    AsAlone<LinkedList<T>, CollectionFormatter<LinkedList<T>, T, TFormatter>,
                        CollectionFormatter<LinkedList<T>, T, Alone<T, TFormatter>>, T>(
                        values, Old, all => new LinkedList<T>(all), all => all.SelectMany(items));
                    AsAlone<Dictionary<int, T>, DictionaryFormatter<int, T, UnmanagedFormatter<int>, TFormatter>,
                        DictionaryFormatter<int, T, UnmanagedFormatter<int>, Alone<T, TFormatter>>, T>(values, Old,
                        all => all.Select((value, i) => (value, i)).ToDictionary(pair => pair.i, pair => pair.value),
                        all => all.Values.SelectMany(items));
                }
            }
        }

        /// <summary>
        /// <typeparamref name="TRun"/> and <typeparamref name="TAlone"/>, a collection's formatter over its elements' own
        /// and over <see cref="Alone{T,TFormatter}"/>, write <paramref name="values"/> and read them, new and over
        /// <paramref name="old"/>, alike: the same bytes, the same objects kept; for nine elements also where the buffer
        /// ends after any byte, and for data cut short or with a changed byte.
        /// </summary>
        private static void AsAlone<TCollection, TRun, TAlone, T>(T[] values, Func<T[]> old,
            Func<IEnumerable<T>, TCollection> collect, Func<TCollection, IEnumerable<object>> items)
            where TRun : struct, INinoFormatter<TCollection>
            where TAlone : struct, INinoFormatter<TCollection>
        {
            string name = $"{typeof(TCollection)} of {values.Length}";
            var collection = collect(values);
            byte[] bytes = Rt.Write<TCollection, TAlone>(collection);
            CollectionAssert.AreEqual(bytes, Rt.Write<TCollection, TRun>(collection), name);
            CollectionAssert.AreEqual(bytes, Rt.Write<TCollection, TAlone>(Rt.Read<TCollection, TRun>(bytes)),
                name + ", read new");

            CollectionAssert.AreEqual(KeptBy<TAlone>(), KeptBy<TRun>(), name + ", objects kept");
            if (values.Length != 9)
                return;

            for (int size = 1; size <= bytes.Length; size++)
            {
                using var buffer = new NinoArrayBufferWriter(size, new DispatchTests.OnRentPool());
                var writer = new Writer(buffer);
                default(TRun).Serialize(collection, ref writer);
                writer.Flush();
                Assert.IsTrue(buffer.WrittenSpan.SequenceEqual(bytes), $"{name}, a buffer of {size}");
            }

            for (int at = 0; at < bytes.Length; at++)
            {
                byte[] cut = bytes.AsSpan(0, at).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => Rt.Read<TCollection, TRun>(cut), $"{name}, cut at {at}");
                byte[] changed = (byte[])bytes.Clone();
                changed[at] ^= (byte)(at % 3 == 0 ? 1 : at % 3 == 1 ? 0x80 : 0xFF);
                Assert.IsTrue(Outcome<TAlone>(changed).AsSpan().SequenceEqual(Outcome<TRun>(changed)),
                    $"{name}, byte {at} changed");
            }

            // Which objects a read over others keeps, by their places.
            bool[] KeptBy<TFormatter>() where TFormatter : struct, INinoFormatter<TCollection>
            {
                var target = collect(old());
                object[] before = items(target).ToArray();
                target = Rt.Read<TCollection, TFormatter>(bytes, target);
                CollectionAssert.AreEqual(bytes, Rt.Write<TCollection, TAlone>(target), name + ", read over others");
                return items(target).Zip(before, ReferenceEquals).ToArray();
            }

            // What was read, written again behind the count of the bytes left, or null for data that was refused.
            static byte[] Outcome<TFormatter>(byte[] data) where TFormatter : struct, INinoFormatter<TCollection>
            {
                var reader = new Reader(data);
                TCollection value = default;
                try
                {
                    default(TFormatter).Deserialize(ref reader, ref value);
                }
                catch (NinoDataException)
                {
                    return null;
                }
                return BitConverter.GetBytes(reader.Remaining).Concat(Rt.Write<TCollection, TAlone>(value)).ToArray();
            }
        }

        /// <summary>
        /// A dictionary emptied and filled again reads its pairs by the loop of its keys, as a new one does: the same
        /// pairs, and none of them once the data is cut short. Written again, they are the bytes of each pair alone.
        /// </summary>
        [TestMethod]
        public void AnEmptiedDictionaryIsFilledByTheLoopOfItsKeys()
        {
            Refill<DispatchRoot, int, RootFormatter, UnmanagedFormatter<int>>(RootKey, i => -i);
            // A flat class that is not sealed dispatches too, but its loop writes no key (NinoKind.WordKeyRuns).
            Refill<OpenItem, int, OpenFormatter, UnmanagedFormatter<int>>(OpenKey, i => -i);
            Refill<OpenItem, long, OpenFormatter, UnmanagedFormatter<long>>(OpenKey, i => (long)i << 33);
            Refill<DispatchRoot, string, RootFormatter, StringFormatter>(RootKey, Text);
            Refill<(int, string), long, ValueTupleFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>,
                UnmanagedFormatter<long>>(i => (i, Text(i)), i => (long)i << 33);
            Refill<Tuple<int, string>, int, TupleFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>,
                UnmanagedFormatter<int>>(i => Tuple.Create(i, Text(i)), i => -i);
            Refill<(int, string), string, ValueTupleFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>,
                StringFormatter>(i => (i, Text(i)), i => Text(i + 1));

            static DispatchRoot RootKey(int i) => RunTests.Root(i) ?? new DispatchMid { A = i };
            static OpenItem OpenKey(int i) => new OpenItem { A = i, B = Text(i) };

            static void Refill<TKey, TValue, TF1, TF2>(Func<int, TKey> key, Func<int, TValue> value)
                where TF1 : struct, INinoFormatter<TKey>
                where TF2 : struct, INinoFormatter<TValue>
            {
                foreach (int count in new[] { 1, 3, 4, 9 })
                {
                    string name = $"{typeof(TKey)}, {typeof(TValue)}, {count} pairs";
                    Dictionary<TKey, TValue> Filled(int from, int to) =>
                        Enumerable.Range(from, to - from).ToDictionary(key, value);
                    byte[] bytes = Rt.Write<Dictionary<TKey, TValue>, DictionaryFormatter<TKey, TValue,
                        Alone<TKey, TF1>, Alone<TValue, TF2>>>(Filled(0, count));
                    for (int length = 0; length <= bytes.Length; length++)
                    {
                        var map = Filled(100, 120);
                        map.Clear();
                        if (length < bytes.Length)
                        {
                            byte[] cut = bytes.AsSpan(0, length).ToArray();
                            Assert.ThrowsExactly<NinoDataException>(() => Rt.Read<Dictionary<TKey, TValue>,
                                DictionaryFormatter<TKey, TValue, TF1, TF2>>(cut, map), $"{name}, cut at {length}");
                            if (HashTables.Plan<TKey, TValue>.Inserts)
                                Assert.AreEqual(0, map.Count, $"{name}, cut at {length}");
                            map.Clear();
                        }

                        Assert.AreSame(map, Rt.Read<Dictionary<TKey, TValue>,
                            DictionaryFormatter<TKey, TValue, TF1, TF2>>(bytes, map), name);
                        CollectionAssert.AreEqual(bytes, Rt.Write<Dictionary<TKey, TValue>,
                            DictionaryFormatter<TKey, TValue, TF1, TF2>>(map), $"{name}, after {length} bytes");
                        foreach (var pair in map.ToArray())
                            Assert.IsTrue(map.Remove(pair.Key), name);
                        Assert.AreEqual(0, map.Count, name);
                    }
                }
            }
        }

        /// <summary>
        /// Composites that hold a collection, beside a key of each kind (raw, a block, a string), write each item's
        /// own bytes and read back, new and over other items; cut short they are refused.
        /// </summary>
        [TestMethod]
        public void CompositesHoldingCollectionsWriteEachItem()
        {
            BesideEachKey(i => Items(i, n => n));
            BesideEachKey(i => Items(i, n => n)?.ToArray());
            BesideEachKey(i => Items(i, Text));
            BesideEachKey(i => Items(i, Text)?.ToArray());
            BesideEachKey(i => Items(i, n => n % 3 == 0 ? null : (int?)n));
            BesideEachKey(i => Items(i, n => n % 3 == 0 ? null : (int?)n)?.ToArray());
            BesideEachKey(i => Items(i, n => Items(n, m => m)));
            BesideEachKey(i => Items(i, n => n)?.ToDictionary(n => n, Text));
            BesideEachKey(i => Items(i, n => n)?.ToDictionary(n => n, n => Items(n, m => m)));
        }

        /// <summary>None, one, a few and many items, or no list at all.</summary>
        private static List<T> Items<T>(int i, Func<int, T> make)
        {
            int count = new[] { 3, 0, 1, -1, 40, 8 }[i % 6];
            return count < 0 ? null : Enumerable.Range(i, count).Select(make).ToList();
        }

        private static void BesideEachKey<T>(Func<int, T> value)
        {
            Beside(i => i * 3, value);
            Beside(i => new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11), value);
            Beside(i => new DateTimeOffset(2021, 3, 4, 5, 6, 7, TimeSpan.FromMinutes(i % 300)), value);
            Beside(Text, value);
        }

        private static void Beside<TKey, T>(Func<int, TKey> key, Func<int, T> value)
        {
            Run(i => new KeyValuePair<TKey, T>(key(i), value(i)), pair => Joined(pair.Key, pair.Value));
            Run(i => (key(i), value(i)), pair => Joined(pair.Item1, pair.Item2));
            Run(i => (value(i), key(i)), pair => Joined(pair.Item1, pair.Item2));
            Run(i => (key(i), value(i), key(i + 1)),
                items => Joined(items.Item1, items.Item2).Concat(NinoSerializer.Serialize(items.Item3)));
            Run(i => Tuple.Create(key(i), value(i)),
                pair => new byte[] { 1 }.Concat(Joined(pair.Item1, pair.Item2)));
        }

        private static IEnumerable<byte> Joined<T1, T2>(T1 first, T2 second) =>
            NinoSerializer.Serialize(first).Concat(NinoSerializer.Serialize(second));

        private static void Run<T>(Func<int, T> make, Func<T, IEnumerable<byte>> expected)
        {
            foreach (int count in new[] { 0, 1, 7, 40 })
            {
                string name = $"{typeof(T)} x{count}";
                var array = Enumerable.Range(0, count).Select(make).ToArray();
                byte[] bytes = NinoSerializer.Serialize(array);
                CollectionAssert.AreEqual(BitConverter.GetBytes(count).Concat(array.SelectMany(expected)).ToArray(),
                    bytes, name);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(array.ToList()), name);
                CollectionAssert.AreEqual(bytes,
                    NinoSerializer.Serialize(NinoDeserializer.Deserialize<T[]>(bytes)), name);

                // Numbers past the data's: a dictionary refilled over keys it has keeps them where they are, in another
                // order than the data.
                var existing = Enumerable.Range(121, count).Select(make).ToArray();
                NinoDeserializer.Deserialize(bytes, ref existing);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(existing), name + ", over other items");

                for (int cut = 4; cut < bytes.Length; cut += Math.Max(1, bytes.Length / 31))
                {
                    var prefix = bytes.AsSpan(0, cut).ToArray();
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<T[]>(prefix),
                        $"{name}, cut {cut}");
                }
            }
        }

        [TestMethod]
        public void TupleRestKeepsEachPresenceAndItemInWireOrder()
        {
            var rest = Tuple.Create(new DispatchLeaf { A = 1, B = "leaf", C = 2 } as DispatchRoot, (int?)3);
            var tuple = new Tuple<int, GenericBlock<string>, RcItem, DispatchRoot, string, int?, long,
                Tuple<DispatchRoot, int?>>(7, new GenericBlock<string> { A = 8, Item = "managed", B = true },
                new RcItem { Id = 9 }, new DispatchSibling { A = 10, D = 11 }, "text", null, -12, rest);
            byte[] expected = new byte[] { 1 }.Concat(NinoSerializer.Serialize(tuple.Item1))
                .Concat(NinoSerializer.Serialize(tuple.Item2)).Concat(NinoSerializer.Serialize(tuple.Item3))
                .Concat(NinoSerializer.Serialize(tuple.Item4)).Concat(NinoSerializer.Serialize(tuple.Item5))
                .Concat(NinoSerializer.Serialize(tuple.Item6)).Concat(NinoSerializer.Serialize(tuple.Item7))
                .Concat(NinoSerializer.Serialize(rest)).ToArray();
            byte[] bytes = NinoSerializer.Serialize(tuple);
            CollectionAssert.AreEqual(expected, bytes);

            var array = new[] { tuple, null, tuple };
            var run = NinoSerializer.Serialize(array);
            CollectionAssert.AreEqual(BitConverter.GetBytes(3).Concat(bytes).Append((byte)0).Concat(bytes).ToArray(), run);
            var existing = array.ToArray();
            NinoDeserializer.Deserialize(run, ref existing);
            Assert.IsInstanceOfType<DispatchSibling>(existing[0].Item4);
            Assert.IsInstanceOfType<DispatchLeaf>(existing[0].Rest.Item1);
            Assert.IsNull(existing[1]);
            CollectionAssert.AreEqual(run, NinoSerializer.Serialize(existing));

            byte[] missingRest = bytes.Take(bytes.Length - NinoSerializer.Serialize(rest).Length).Append((byte)0).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(missingRest, ref tuple));
        }

        [TestMethod]
        public void EmptyValueTupleKeepsItsRawWireWidth()
        {
            byte[] single = NinoSerializer.Serialize(default(ValueTuple));
            CollectionAssert.AreEqual(new byte[] { 0 }, single);
            var array = new ValueTuple[3];
            byte[] run = NinoSerializer.Serialize(array);
            CollectionAssert.AreEqual(BitConverter.GetBytes(3).Concat(single).Concat(single).Concat(single).ToArray(), run);
            CollectionAssert.AreEqual(array, NinoDeserializer.Deserialize<ValueTuple[]>(run));
        }

        [TestMethod]
        public void FixedStandaloneWritesUseTheSameItemsAsTheRun()
        {
            Check<(int, bool), ValueTupleFormatter<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>>(
                (123, true), BitConverter.GetBytes(123).Append((byte)1).ToArray());
            Check<KeyValuePair<int, bool>, KeyValuePairFormatter<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>>(
                new(123, true), BitConverter.GetBytes(123).Append((byte)1).ToArray());
            Check<Tuple<int, bool>, TupleFormatter<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>>(
                Tuple.Create(123, true), new byte[] { 1 }.Concat(BitConverter.GetBytes(123)).Append((byte)1).ToArray());
            Check<Tuple<int, bool>, TupleFormatter<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>>(
                null, new byte[] { 0 });

            static void Check<T, TFormatter>(T value, byte[] expected) where TFormatter : struct, INinoFormatter<T>
            {
                CollectionAssert.AreEqual(expected, NinoDirect.Serialize<T, TFormatter>(value));
                CollectionAssert.AreEqual(BitConverter.GetBytes(2).Concat(expected).Concat(expected).ToArray(),
                    NinoDirect.Serialize<T[], ArrayFormatter<T, TFormatter>>(new[] { value, value }));
            }
        }

        private readonly List<object> _recycled = new();

        /// <summary>
        /// A collection that drops composites recycles their items, each once as its own type, whatever holds them: a
        /// list's tail of pairs, an array's dropped tuples, a dictionary's pairs, a refilled set of tuples.
        /// </summary>
        [TestMethod]
        public void DroppedCompositesRecycleTheirItems()
        {
            NinoSettings.SetRecycler<RcItem>(item => _recycled.Add(item));
            try
            {
                var items = Enumerable.Range(0, 4).Select(i => new RcItem { Id = i }).ToArray();

                // A list of pairs that shrinks: the dropped pairs' values.
                var pairs = items.Select(i => new KeyValuePair<string, RcItem>("k" + i.Id, i)).ToList();
                NinoDeserializer.Deserialize(NinoSerializer.Serialize(pairs.Take(1).ToList()), ref pairs);
                CollectionAssert.AreEquivalent(items.Skip(1).ToArray(), _recycled);
                _recycled.Clear();

                // An array of tuples read into a shorter array: the dropped tuples' items.
                var tuples = items.Select(i => (i, i.Id)).ToArray();
                NinoDeserializer.Deserialize(NinoSerializer.Serialize(tuples.Take(2).ToArray()), ref tuples);
                CollectionAssert.AreEquivalent(items.Skip(2).ToArray(), _recycled);
                _recycled.Clear();

                // A set of tuples refilled: every old tuple's item.
                var set = new HashSet<(int, RcItem)>(items.Select(i => (i.Id, i)));
                NinoDeserializer.Deserialize(NinoSerializer.Serialize(new HashSet<(int, RcItem)>()), ref set);
                CollectionAssert.AreEquivalent(items, _recycled);
                _recycled.Clear();

                // A dictionary refilled with other keys: the stale pairs' values.
                var map = items.ToDictionary(i => i.Id, i => i);
                NinoDeserializer.Deserialize(NinoSerializer.Serialize(new Dictionary<int, RcItem>()), ref map);
                CollectionAssert.AreEquivalent(items, _recycled);
            }
            finally
            {
                NinoSettings.SetRecycler<RcItem>(null);
                _recycled.Clear();
            }
        }
    }
}
