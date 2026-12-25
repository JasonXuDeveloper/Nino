using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.UnitTests
{
    /// <summary>[NinoUtf8] collections: the formatter resolved for the member writes its strings as UTF-8.</summary>
    [NinoType(format: NinoFormat.VersionTolerant)]
    public sealed class CursorUtf8Holder
    {
        [NinoUtf8] public List<string> Tags;
        [NinoUtf8] public string[] Names;
        [NinoUtf8] public HashSet<string> Set;
        [NinoUtf8] public Dictionary<string, int> Counts;
        [NinoUtf8] public Dictionary<int, string> Labels;
    }

    [NinoType]
    public sealed class CursorBodyChild
    {
        public string Text;
        public List<int> Values;
    }

    [NinoType(false, format: NinoFormat.VersionTolerant)]
    public sealed class CursorBody
    {
        [NinoMember(0)] public int Prefix;
        [NinoMember(1)] public Dictionary<int, string> Map;
        [NinoMember(2), NinoUtf8] public string Text;
        [NinoMember(3)] public CursorBodyChild Child;
        [NinoMember(4)] public int Suffix;
    }

    [NinoType]
    public sealed class CursorNullableBody
    {
        public int? Count;
        public bool? Enabled { get; set; }
        public DayOfWeek? Day;
        public DateTimeOffset? Stamp;
        public IntPtr? Address;
        public KeyValuePair<int, bool>? Pair;
    }

    /// <summary>
    /// Strings in either encoding, and pairs of a string with a string, a raw value or a block, are written and read by
    /// the string run kernels (<see cref="NinoStringRuns"/>, #355), each item at its offset in the element, their data,
    /// position and end in registers: the bytes of the formatters' own writes, every collection that reaches them
    /// (arrays, lists, sets, dictionaries and the pairs of sorted and concurrent ones), new and reused, and hostile
    /// data: every length of a run checked before a string is allocated, truncated data, invalid UTF-8, repeated keys
    /// and counts the data cannot hold.
    /// </summary>
    [TestClass]
    public class CursorTests
    {
        [TestMethod]
        [DataRow(4)]
        [DataRow(5)]
        [DataRow(7)]
        [DataRow(8)]
        [DataRow(15)]
        [DataRow(16)]
        public void ShortLatin1ListRefillKeepsOnlyEqualStrings(int length)
        {
            string retained = new string('é', length);
            var value = new List<string> { retained, new string('a', length) };
            var original = value;
            string replacement = new string('a', length - 1) + "b";
            byte[] bytes = NinoSerializer.Serialize(new List<string> { new string('é', length), replacement });

            NinoDeserializer.Deserialize(bytes, ref value);
            Assert.AreSame(original, value);
            Assert.AreSame(retained, value[0]);
            Assert.AreEqual(replacement, value[1]);
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref value));
        }

        [TestMethod]
        public void ClassCursorResumesAfterCollectionsAndNestedBodies()
        {
            var input = new CursorBody
            {
                Prefix = 11,
                Map = new Dictionary<int, string> { [13] = "héllo" },
                Text = "日本語",
                Child = new CursorBodyChild { Text = "child", Values = new List<int> { 17, 19 } },
                Suffix = 23,
            };
            byte[] bytes = NinoSerializer.Serialize(input);
            const int membersStart = 1 + sizeof(int);
            const int afterPrefix = membersStart + sizeof(int);
            int afterMap = afterPrefix + NinoSerializer.Serialize(input.Map).Length;
            int afterChild = bytes.Length - sizeof(int);
            int afterText = afterChild - NinoSerializer.Serialize(input.Child).Length;
            for (int length = 0; length < bytes.Length; length++)
            {
                byte[] prefix = bytes.AsSpan(0, length).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<CursorBody>(prefix),
                    $"Truncated payload of {length} bytes");

                if (length <= membersStart || length == afterPrefix || length == afterMap ||
                    length == afterText || length == afterChild)
                    continue;

                // A region ending between members is legal. A region ending inside one must still throw
                // when its header accurately describes the truncated payload.
                BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(1), length - membersStart);
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<CursorBody>(prefix),
                    $"Payload ending inside a member at {length} bytes");
            }

            byte[] next = NinoSerializer.Serialize(29);
            var reader = new Reader(bytes.Concat(next).ToArray());
            CursorBody fresh = NinoDeserializer.Deserialize<CursorBody>(ref reader);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(fresh));
            Assert.AreEqual(29, NinoDeserializer.Deserialize<int>(ref reader));
            Assert.IsTrue(reader.Eof);

            // An older version ended after Child. The following value is outside the region and cannot
            // supply Suffix. Existing references and the member absent from the region must be preserved.
            byte[] older = bytes.AsSpan(0, bytes.Length - sizeof(int)).ToArray();
            int size = BinaryPrimitives.ReadInt32LittleEndian(older.AsSpan(1));
            BinaryPrimitives.WriteInt32LittleEndian(older.AsSpan(1), size - sizeof(int));
            reader = new Reader(older.Concat(next).ToArray());
            var map = fresh.Map;
            var child = fresh.Child;
            var values = child.Values;
            fresh.Suffix = 31;
            NinoDeserializer.Deserialize(ref reader, ref fresh);
            Assert.AreSame(map, fresh.Map);
            Assert.AreSame(child, fresh.Child);
            Assert.AreSame(values, fresh.Child.Values);
            Assert.AreEqual(31, fresh.Suffix);
            Assert.AreEqual(29, NinoDeserializer.Deserialize<int>(ref reader));
            Assert.IsTrue(reader.Eof);

            // A declared region that ends inside Suffix must throw even with the next value in the input.
            byte[] partial = bytes.AsSpan(0, bytes.Length - 1).ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(partial.AsSpan(1), size - 1);
            byte[] partialAndNext = partial.Concat(next).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<CursorBody>(partialAndNext));
        }

        [TestMethod]
        public void NullableClassMembersAdvanceTheCursor()
        {
            var values = new[]
            {
                new CursorNullableBody
                {
                    Count = 17,
                    Enabled = true,
                    Day = DayOfWeek.Monday,
                    Stamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)),
                    Address = new IntPtr(23),
                    Pair = new KeyValuePair<int, bool>(29, true),
                },
                new CursorNullableBody(),
            };
            byte[] bytes = NinoSerializer.Serialize(values);
            var existing = new[] { new CursorNullableBody(), values[0] };
            NinoDeserializer.Deserialize(bytes, ref existing);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(existing));

            for (int length = 0; length < bytes.Length; length++)
            {
                byte[] prefix = bytes.AsSpan(0, length).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<CursorNullableBody[]>(prefix),
                    $"Truncated payload of {length} bytes");
            }

            const int countFlag = sizeof(int) + 1; // Array length and first class presence.
            byte[] bad = bytes.ToArray();
            bad[countFlag] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<CursorNullableBody[]>(bad));

            bad = bytes.ToArray();
            const int boolFlag = countFlag + 1 + sizeof(int);
            bad[boolFlag + 1] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<CursorNullableBody[]>(bad));

            bad = bytes.ToArray();
            const int stampFlag = boolFlag + 2 + 1 + sizeof(int);
            bad[stampFlag] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<CursorNullableBody[]>(bad));
        }

        private static readonly string[] Texts =
        {
            "a", null, "", "héllo", "日本語", new string('x', 70), new string('é', 200), "z\uD83D\uDE00", "end",
        };

        private static string Text(int i) => Texts[i % Texts.Length] is { } s ? s + (i / Texts.Length) : null;

        /// <summary>What the cursor loop must write: the count, then each key and value through its formatter.</summary>
        private static byte[] Expected<TKey, TValue, TKeyFormatter, TValueFormatter>(
            ICollection<KeyValuePair<TKey, TValue>> pairs)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            var buffer = new NinoArrayBufferWriter();
            var writer = new Writer(buffer);
            writer.WriteLength(pairs.Count);
            foreach (var pair in pairs)
            {
                default(TKeyFormatter).Serialize(pair.Key, ref writer);
                default(TValueFormatter).Serialize(pair.Value, ref writer);
            }

            writer.Flush();
            return buffer.ToArray();
        }

        private static byte[] Write<T, TFormatter>(T value) where TFormatter : struct, INinoFormatter<T>
        {
            var buffer = new NinoArrayBufferWriter();
            var writer = new Writer(buffer);
            default(TFormatter).Serialize(value, ref writer);
            writer.Flush();
            return buffer.ToArray();
        }

        private static T Read<T, TFormatter>(byte[] bytes, T value = default)
            where TFormatter : struct, INinoFormatter<T>
        {
            var reader = new Reader(bytes);
            default(TFormatter).Deserialize(ref reader, ref value);
            Assert.AreEqual(0, reader.Remaining);
            return value;
        }

        /// <summary>
        /// A dictionary of <paramref name="count"/> pairs, a few removed (free entries the write skips) when
        /// <paramref name="holes"/>: written as the formatters write each pair, read back new and into an existing
        /// dictionary (the merge), and its data cut anywhere rejected.
        /// </summary>
        private static void Pairs<TKey, TValue, TKeyFormatter, TValueFormatter>(Func<int, TKey> key,
            Func<int, TValue> value, int count, bool holes, bool cursor = true)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            Assert.AreEqual(cursor, NinoItems.Pair<TKey, TValue, TKeyFormatter, TValueFormatter>());
            var dictionary = new Dictionary<TKey, TValue>();
            for (int i = 0; i < count + (holes ? 3 : 0); i++)
                dictionary[key(i)] = value(i);
            if (holes)
                for (int i = 0; i < 3; i++)
                    dictionary.Remove(key(i * 2));
            string name = $"{typeof(TKey).Name}/{typeof(TValue).Name}/{typeof(TKeyFormatter).Name}/" +
                          $"{typeof(TValueFormatter).Name}, {count}";

            byte[] bytes = Write<Dictionary<TKey, TValue>,
                DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(dictionary);
            CollectionAssert.AreEqual(Expected<TKey, TValue, TKeyFormatter, TValueFormatter>(dictionary), bytes, name);

            var read = Read<Dictionary<TKey, TValue>,
                DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(bytes);
            CollectionAssert.AreEquivalent(dictionary.ToList(), read.ToList(), name);

            // Into the dictionary just read (each value read over its own), and into one with other pairs.
            var again = Read<Dictionary<TKey, TValue>,
                DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(bytes, read);
            Assert.AreSame(read, again);
            CollectionAssert.AreEquivalent(dictionary.ToList(), again.ToList(), name);
            var other = new Dictionary<TKey, TValue> { [key(count + 10)] = value(1) };
            foreach (var pair in dictionary.Take(2))
                other[pair.Key] = value(5);
            CollectionAssert.AreEquivalent(dictionary.ToList(), Read<Dictionary<TKey, TValue>,
                DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(bytes, other).ToList(), name);

            for (int cut = 0; cut < bytes.Length; cut += Math.Max(1, bytes.Length / 97))
            {
                var prefix = bytes.AsSpan(0, cut).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => Read<Dictionary<TKey, TValue>,
                    DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(prefix), $"{name}, cut {cut}");
                var existing = new Dictionary<TKey, TValue>(dictionary);
                Assert.ThrowsExactly<NinoDataException>(() => Read<Dictionary<TKey, TValue>,
                    DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(prefix, existing),
                    $"{name}, cut {cut}, into an existing one");
            }
        }

        /// <summary>
        /// Every pairing of strings (both encodings), raw values and blocks: the four string and raw pairings
        /// (<c>Dictionary&lt;string, int&gt;</c> among them, which the string loops left to the general one), UTF-8,
        /// a block (<see cref="DateTimeOffset"/>), short and long fills, and strings long enough to grow the buffer
        /// while the loop writes.
        /// </summary>
        [TestMethod]
        public void EveryStringAndRawPairingRoundTrips()
        {
            foreach (int count in new[] { 1, 3, 4, 40, 700 })
            foreach (bool holes in new[] { false, true })
            {
                Pairs<int, int, UnmanagedFormatter<int>, UnmanagedFormatter<int>>(i => i, i => i * 7, count,
                    holes, cursor: false);
                Pairs<string, int, StringFormatter, UnmanagedFormatter<int>>(i => "k" + i + Text(i), i => i, count,
                    holes);
                Pairs<int, string, UnmanagedFormatter<int>, StringFormatter>(i => i, Text, count, holes);
                Pairs<string, string, StringFormatter, StringFormatter>(i => "k" + i, Text, count, holes);
                Pairs<string, string, Utf8StringFormatter, Utf8StringFormatter>(i => "ü" + i, Text, count, holes);
                Pairs<string, int, Utf8StringFormatter, UnmanagedFormatter<int>>(i => Text(i) + i, i => i, count,
                    holes);
                Pairs<int, string, UnmanagedFormatter<int>, Utf8StringFormatter>(i => i, Text, count, holes);
                Pairs<string, DateTimeOffset, StringFormatter, DateTimeOffsetFormatter>(i => "d" + i,
                    i => new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.FromMinutes(i % 600)), count, holes);
                Pairs<bool, string, UnmanagedFormatter<bool>, StringFormatter>(i => i % 2 == 0, Text, Math.Min(count, 1),
                    false);
                // Slots' values (a raw T?), present and absent, beside a string either way round.
                Pairs<string, int?, StringFormatter, UnmanagedNullableFormatter<int>>(i => "n" + i,
                    i => i % 3 == 0 ? null : i, count, holes);
                Pairs<string, long?, Utf8StringFormatter, UnmanagedNullableFormatter<long>>(i => "ü" + i,
                    i => i % 4 == 1 ? null : -i, count, holes);
                Pairs<int?, string, UnmanagedNullableFormatter<int>, StringFormatter>(i => i, Text, count, holes);
                Pairs<int?, string, UnmanagedNullableFormatter<int>, Utf8StringFormatter>(i => i, Text, count, holes);
            }
        }

        [TestMethod]
        public void StringsWithContextualPartnersKeepWireOrderAndReuse()
        {
            ContextualPartners<RunTextKey, NinoGen.Nino_UnitTests_RunTextKeyFormatter>(
                i => new RunTextKey { A = i, B = Text(i) });
            ContextualPartners<CursorBodyChild, NinoGen.Nino_UnitTests_CursorBodyChildFormatter>(
                i => new CursorBodyChild { Text = Text(i), Values = new List<int> { i, -i } });
            ContextualPartners<DispatchRoot, NinoGen.Nino_UnitTests_DispatchRootFormatter>(
                i => i % 2 == 0 ? new DispatchLeaf { A = i, B = Text(i), C = i } : new DispatchSibling { A = i, D = i });
        }

        private static void ContextualPartners<T, TF>(Func<int, T> make) where TF : struct, INinoFormatter<T>
        {
            var values = Enumerable.Range(0, 40).ToDictionary(i => "k" + i + Text(i), make);
            var keys = Enumerable.Range(0, 40).ToDictionary(make, Text);
            CheckMixedRun<string, T, StringFormatter, TF>(values);
            CheckMixedRun<string, T, Utf8StringFormatter, TF>(values);
            CheckMixedRun<T, string, TF, StringFormatter>(keys);
            CheckMixedRun<T, string, TF, Utf8StringFormatter>(keys);
        }

        private static void CheckMixedRun<TKey, TValue, TKeyFormatter, TValueFormatter>(
            Dictionary<TKey, TValue> source)
            where TKeyFormatter : struct, INinoFormatter<TKey>
            where TValueFormatter : struct, INinoFormatter<TValue>
        {
            var expected = Expected<TKey, TValue, TKeyFormatter, TValueFormatter>(source);
            var bytes = Write<Dictionary<TKey, TValue>,
                DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(source);
            CollectionAssert.AreEqual(expected, bytes);

            var target = Read<Dictionary<TKey, TValue>,
                DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(bytes);
            CollectionAssert.AreEqual(expected, Expected<TKey, TValue, TKeyFormatter, TValueFormatter>(target));
            var oldValues = target.ToArray();
            var merged = Read<Dictionary<TKey, TValue>,
                DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(bytes, target);
            Assert.AreSame(target, merged);
            CollectionAssert.AreEqual(expected, Expected<TKey, TValue, TKeyFormatter, TValueFormatter>(target));
            if (typeof(TKey) == typeof(string) && !typeof(TValue).IsValueType)
                foreach (var pair in oldValues)
                    Assert.AreSame(pair.Value, target[pair.Key]);

            var tuples = source.Select(pair => (pair.Key, pair.Value)).ToArray();
            var tupleBytes = Write<(TKey, TValue)[], ArrayFormatter<(TKey, TValue),
                ValueTupleFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>>(tuples);
            CollectionAssert.AreEqual(expected, tupleBytes);
            var reused = Read<(TKey, TValue)[], ArrayFormatter<(TKey, TValue),
                ValueTupleFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>>(tupleBytes, tuples);
            Assert.AreSame(tuples, reused);
            CollectionAssert.AreEqual(tupleBytes, Write<(TKey, TValue)[], ArrayFormatter<(TKey, TValue),
                ValueTupleFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>>(reused));

            var truncated = bytes.AsSpan(0, bytes.Length - 1).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() => Read<Dictionary<TKey, TValue>,
                DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(truncated));
            Assert.ThrowsExactly<NinoDataException>(() => Read<Dictionary<TKey, TValue>,
                DictionaryFormatter<TKey, TValue, TKeyFormatter, TValueFormatter>>(truncated, target));
        }

        /// <summary>
        /// Value tuples of three items or more whose items are strings, raw values, blocks and slots' values take the
        /// string run kernels (<see cref="NinoItems"/>) in arrays and lists: the bytes of each item's own write, read
        /// back new and over existing values, and every cut of the data rejected.
        /// </summary>
        [TestMethod]
        public void LongTuplesTakeTheItemChain()
        {
            Assert.IsTrue(NinoKind<ValueTupleFormatter<string, int, string, StringFormatter, UnmanagedFormatter<int>,
                StringFormatter>>.Cursor);
            Assert.IsTrue(NinoKind<ValueTupleFormatter<int?, string, DateTimeOffset, long,
                UnmanagedNullableFormatter<int>, Utf8StringFormatter, DateTimeOffsetFormatter,
                UnmanagedFormatter<long>>>.Cursor);
            // An item that is neither a string nor moves beside one: value by value.
            Assert.IsFalse(NinoKind<ValueTupleFormatter<string, int, int[], StringFormatter, UnmanagedFormatter<int>,
                UnmanagedArrayFormatter<int>>>.Cursor);

            foreach (int count in new[] { 1, 5, 300 })
            {
                var triples = Enumerable.Range(0, count).Select(i => (Text(i), i, Text(i + 3))).ToArray();
                Tuples<(string, int, string), ValueTupleFormatter<string, int, string, StringFormatter,
                    UnmanagedFormatter<int>, StringFormatter>>(triples, (ref Writer w, (string, int, string) t) =>
                {
                    default(StringFormatter).Serialize(t.Item1, ref w);
                    default(UnmanagedFormatter<int>).Serialize(t.Item2, ref w);
                    default(StringFormatter).Serialize(t.Item3, ref w);
                });

                var mixed = Enumerable.Range(0, count).Select(i => (i % 3 == 0 ? (int?)null : i, Text(i),
                    new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.FromMinutes(i % 600)), (long)-i)).ToArray();
                Tuples<(int?, string, DateTimeOffset, long), ValueTupleFormatter<int?, string, DateTimeOffset, long,
                    UnmanagedNullableFormatter<int>, Utf8StringFormatter, DateTimeOffsetFormatter,
                    UnmanagedFormatter<long>>>(mixed, (ref Writer w, (int?, string, DateTimeOffset, long) t) =>
                {
                    default(UnmanagedNullableFormatter<int>).Serialize(t.Item1, ref w);
                    default(Utf8StringFormatter).Serialize(t.Item2, ref w);
                    default(DateTimeOffsetFormatter).Serialize(t.Item3, ref w);
                    default(UnmanagedFormatter<long>).Serialize(t.Item4, ref w);
                });

                // Seven items, the longest plan: every bottom item kind, strings first and last.
                var seven = Enumerable.Range(0, count).Select(i => (Text(i), i, i % 2 == 0 ? (long?)null : -i,
                    Text(i + 1), (byte)i, Guid.Empty, Text(i + 2))).ToArray();
                Tuples<(string, int, long?, string, byte, Guid, string), ValueTupleFormatter<string, int, long?, string,
                    byte, Guid, string, StringFormatter, UnmanagedFormatter<int>, UnmanagedNullableFormatter<long>,
                    Utf8StringFormatter, UnmanagedFormatter<byte>, UnmanagedFormatter<Guid>, StringFormatter>>(seven,
                    (ref Writer w, (string, int, long?, string, byte, Guid, string) t) =>
                    {
                        default(StringFormatter).Serialize(t.Item1, ref w);
                        default(UnmanagedFormatter<int>).Serialize(t.Item2, ref w);
                        default(UnmanagedNullableFormatter<long>).Serialize(t.Item3, ref w);
                        default(Utf8StringFormatter).Serialize(t.Item4, ref w);
                        default(UnmanagedFormatter<byte>).Serialize(t.Item5, ref w);
                        default(UnmanagedFormatter<Guid>).Serialize(t.Item6, ref w);
                        default(StringFormatter).Serialize(t.Item7, ref w);
                    });
            }

            Assert.IsTrue(NinoKind<ValueTupleFormatter<string, int, long?, string, byte, Guid, string, StringFormatter,
                UnmanagedFormatter<int>, UnmanagedNullableFormatter<long>, Utf8StringFormatter, UnmanagedFormatter<byte>,
                UnmanagedFormatter<Guid>, StringFormatter>>.Cursor);

            RestWithFixedItems();
        }

        private static void RestWithFixedItems()
        {
            var values = Enumerable.Range(0, 64)
                .Select(i => (Text(i), (byte)i, (short)-i, i, (long)i, Guid.Empty, i % 2 == 0, i * 3, i % 3 == 0))
                .ToArray();
            Tuples<(string, byte, short, int, long, Guid, bool, int, bool),
                ValueTupleFormatter<string, byte, short, int, long, Guid, bool, (int, bool),
                    StringFormatter, UnmanagedFormatter<byte>, UnmanagedFormatter<short>, UnmanagedFormatter<int>,
                    UnmanagedFormatter<long>, UnmanagedFormatter<Guid>, UnmanagedFormatter<bool>,
                    ValueTupleFormatter<int, bool, UnmanagedFormatter<int>, UnmanagedFormatter<bool>>>>(
                values, (ref Writer writer, (string, byte, short, int, long, Guid, bool, int, bool) value) =>
                {
                    default(StringFormatter).Serialize(value.Item1, ref writer);
                    writer.Write(value.Item2);
                    writer.Write(value.Item3);
                    writer.Write(value.Item4);
                    writer.Write(value.Item5);
                    writer.Write(value.Item6);
                    writer.Write(value.Item7);
                    writer.Write(value.Item8);
                    writer.Write(value.Item9);
                });
        }

        private delegate void ItemsWrite<T>(ref Writer writer, T value);

        private static void Tuples<T, TFormatter>(T[] values, ItemsWrite<T> items)
            where TFormatter : struct, INinoFormatter<T>
        {
            Assert.IsTrue(NinoKind<TFormatter>.Cursor);
            var buffer = new NinoArrayBufferWriter();
            var writer = new Writer(buffer);
            writer.WriteLength(values.Length);
            foreach (var value in values)
                items(ref writer, value);
            writer.Flush();
            byte[] expected = buffer.ToArray();
            byte[] array = Write<T[], ArrayFormatter<T, TFormatter>>(values);
            CollectionAssert.AreEqual(expected, array, typeof(T).Name);
            CollectionAssert.AreEqual(expected, Write<List<T>, ListFormatter<List<T>, T, TFormatter>>(values.ToList()));
            CollectionAssert.AreEqual(values, Read<T[], ArrayFormatter<T, TFormatter>>(array));
            CollectionAssert.AreEqual(values, Read<List<T>, ListFormatter<List<T>, T, TFormatter>>(array));
            var existing = (T[])values.Clone();
            CollectionAssert.AreEqual(values, Read<T[], ArrayFormatter<T, TFormatter>>(array, existing));
            for (int cut = 0; cut < array.Length; cut += Math.Max(1, array.Length / 61))
            {
                var prefix = array.AsSpan(0, cut).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => Read<T[], ArrayFormatter<T, TFormatter>>(prefix),
                    $"{typeof(T).Name}, cut {cut}");
            }
        }

        /// <summary>
        /// A slot's value beside a string (<see cref="NinoSlotItem{T,TFormatter,TSize}"/>) rejects a presence byte other than
        /// 0 or 1 and a present value cut short, as its single read does, in a new dictionary and in a merge.
        /// </summary>
        [TestMethod]
        public void SlotValuesBesideStringsRejectBadPresence()
        {
            var pairs = new Dictionary<string, int?> { ["a"] = 1, ["b"] = null, ["c"] = 3 };
            var bytes = NinoSerializer.Serialize(pairs);
            CollectionAssert.AreEquivalent(pairs.ToList(),
                NinoDeserializer.Deserialize<Dictionary<string, int?>>(bytes).ToList());
            // Count (4), "a" (header and one char: 2 bytes), then the presence byte of 1.
            const int presence = 6;
            Assert.AreEqual(1, bytes[presence]);
            var bad = (byte[])bytes.Clone();
            bad[presence] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<string, int?>>(bad));
            var existing = new Dictionary<string, int?>(pairs);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bad, ref existing));
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<Dictionary<string, int?>>(bytes.AsSpan(0, presence + 3).ToArray()));
        }

        /// <summary>
        /// Strings in a row (arrays, lists, sets with free entries) in both encodings: the element loop writes the
        /// bytes of each string's write, reads them back, and keeps an element's string read again over the same chars.
        /// </summary>
        [TestMethod]
        public void StringsInARowTakeTheElementLoop()
        {
            var values = Enumerable.Range(0, 500).Select(Text).ToArray();
            Elements<StringFormatter>(values);
            Elements<Utf8StringFormatter>(values);

            var set = new HashSet<string>(values.Where(v => v != null).Take(100));
            set.Remove(values[2]);
            set.Remove(values[11]);
            byte[] bytes = Write<HashSet<string>, HashSetFormatter<HashSet<string>, string, StringFormatter>>(set);
            CollectionAssert.AreEqual(Expected<StringFormatter>(set.ToArray()), bytes);
            CollectionAssert.AreEquivalent(set.ToList(),
                Read<HashSet<string>, HashSetFormatter<HashSet<string>, string, StringFormatter>>(bytes).ToList());
        }

        /// <summary>What the element loop must write: the count, then each string through its formatter.</summary>
        private static byte[] Expected<TFormatter>(string[] values) where TFormatter : struct, INinoFormatter<string>
        {
            var buffer = new NinoArrayBufferWriter();
            var writer = new Writer(buffer);
            writer.WriteLength(values.Length);
            foreach (var value in values)
                default(TFormatter).Serialize(value, ref writer);
            writer.Flush();
            return buffer.ToArray();
        }

        private static void Elements<TFormatter>(string[] values) where TFormatter : struct, INinoFormatter<string>
        {
            byte[] expected = Expected<TFormatter>(values);

            CollectionAssert.AreEqual(expected, Write<string[], ArrayFormatter<string, TFormatter>>(values));
            CollectionAssert.AreEqual(expected,
                Write<List<string>, ListFormatter<List<string>, string, TFormatter>>(values.ToList()));
            var array = Read<string[], ArrayFormatter<string, TFormatter>>(expected);
            CollectionAssert.AreEqual(values, array);
            var list = values.Append("discarded tail").ToList();
            var first = list[0];
            var filled = Read<List<string>, ListFormatter<List<string>, string, TFormatter>>(expected, list);
            Assert.AreSame(list, filled);
            Assert.AreSame(first, filled[0]);
            CollectionAssert.AreEqual(values, filled);

            // Read again into the same array: short ASCII strings kept, not allocated anew (both encodings compare
            // them with the data).
            var kept = (string[])array.Clone();
            var again = Read<string[], ArrayFormatter<string, TFormatter>>(expected, array);
            CollectionAssert.AreEqual(values, again);
            for (int i = 0; i < values.Length; i++)
                if (kept[i] is { Length: > 0 and < 63 } s && s.All(c => c < 0x80))
                    Assert.AreSame(kept[i], again[i], $"{typeof(TFormatter).Name} [{i}]");

            for (int cut = 0; cut < expected.Length; cut += 7)
            {
                var prefix = expected.AsSpan(0, cut).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => Read<string[], ArrayFormatter<string, TFormatter>>(prefix));
            }
        }

        /// <summary>
        /// [NinoUtf8] collection members: their strings are UTF-8 on the wire (the formatter resolved for the member)
        /// and round trip through the loops.
        /// </summary>
        [TestMethod]
        public void Utf8MembersTakeTheLoops()
        {
            var value = new CursorUtf8Holder
            {
                Tags = Enumerable.Range(0, 50).Select(Text).ToList(),
                Names = Enumerable.Range(0, 9).Select(Text).ToArray(),
                Set = new HashSet<string>(Enumerable.Range(1, 30).Select(i => "s" + i + Text(i))),
                Counts = Enumerable.Range(0, 20).ToDictionary(i => "c" + i + Text(i), i => i),
                Labels = Enumerable.Range(0, 20).ToDictionary(i => i, Text),
            };
            var copy = NinoDeserializer.Deserialize<CursorUtf8Holder>(NinoSerializer.Serialize(value));
            CollectionAssert.AreEqual(value.Tags, copy.Tags);
            CollectionAssert.AreEqual(value.Names, copy.Names);
            CollectionAssert.AreEquivalent(value.Set.ToList(), copy.Set.ToList());
            CollectionAssert.AreEquivalent(value.Counts.ToList(), copy.Counts.ToList());
            CollectionAssert.AreEquivalent(value.Labels.ToList(), copy.Labels.ToList());

            // "é" is two bytes in UTF-8 (one Latin-1 byte in the default encoding): its char count plus one, its byte
            // count, then the bytes.
            CollectionAssert.AreEqual(new byte[] { 2, 2, 0xC3, 0xA9 },
                Write<string[], ArrayFormatter<string, Utf8StringFormatter>>(new[] { "é" }).Skip(4).ToArray());
        }

        /// <summary>
        /// Sorted and concurrent dictionaries move their pairs through a rented array of pairs, whose element is the
        /// pair: with strings in it, the element loop over the pair's cursor form. Their bytes are a dictionary's.
        /// </summary>
        [TestMethod]
        public void SortedConcurrentAndImmutablePairsTakeTheElementLoop()
        {
            var pairs = Enumerable.Range(0, 300).ToDictionary(i => "k" + i.ToString("D4"), Text);
            var sorted = new SortedDictionary<string, string>(pairs, StringComparer.Ordinal);
            var bytes = NinoSerializer.Serialize(sorted);
            CollectionAssert.AreEqual(Expected<string, string, StringFormatter, StringFormatter>(sorted), bytes);
            CollectionAssert.AreEqual(sorted.ToList(),
                NinoDeserializer.Deserialize<SortedDictionary<string, string>>(bytes).ToList());

            var sortedList = new SortedList<int, string>(Enumerable.Range(0, 50).ToDictionary(i => i, Text));
            CollectionAssert.AreEqual(sortedList.ToList(), NinoDeserializer.Deserialize<SortedList<int, string>>(
                NinoSerializer.Serialize(sortedList)).ToList());

            var concurrent = new ConcurrentDictionary<string, int>(
                Enumerable.Range(0, 200).Select(i => new KeyValuePair<string, int>("c" + i + Text(i), i)));
            var read = NinoDeserializer.Deserialize<ConcurrentDictionary<string, int>>(
                NinoSerializer.Serialize(concurrent));
            CollectionAssert.AreEquivalent(concurrent.ToList(), read.ToList());

            var immutable = ImmutableDictionary.CreateRange(pairs);
            bytes = NinoSerializer.Serialize(immutable);
            CollectionAssert.AreEqual(Expected<string, string, StringFormatter, StringFormatter>(immutable), bytes);
            CollectionAssert.AreEquivalent(immutable.ToList(),
                NinoDeserializer.Deserialize<ImmutableDictionary<string, string>>(bytes).ToList());

            Assert.IsTrue(NinoKind<KeyValuePairFormatter<string, string, StringFormatter, StringFormatter>>.Cursor);
            Assert.IsTrue(NinoKind<KeyValuePairFormatter<int, string, UnmanagedFormatter<int>, StringFormatter>>.Cursor);
            Assert.IsFalse(NinoKind<KeyValuePairFormatter<string, RunTextKey, StringFormatter,
                NinoGen.Nino_UnitTests_RunTextKeyFormatter>>.Cursor);
        }

        private readonly struct ComplementFormatter : INinoFormatter<int>
        {
            public bool HasCursorItem => true;
            public bool Leaves => false;
            public int RequiredWriteSpace => sizeof(int);

            public void Serialize(int value, ref Writer writer) =>
                default(UnmanagedFormatter<int>).Serialize(~value, ref writer);

            public void Deserialize(ref Reader reader, ref int value)
            {
                default(UnmanagedFormatter<int>).Deserialize(ref reader, ref value);
                value = ~value;
            }

            public long MaxSize(ref byte item) => sizeof(int);

            public int WriteAt(ref byte destination, int available, ref byte item)
            {
                int encoded = ~Unsafe.As<byte, int>(ref item);
                return default(NinoStructItem<int>).WriteAt(ref destination, available, ref Unsafe.As<int, byte>(ref encoded));
            }

            public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
            {
                int read = default(NinoStructItem<int>).ReadAt(ref source, available, ref item, fresh);
                ref int value = ref Unsafe.As<byte, int>(ref item);
                value = ~value;
                return read;
            }
        }

        [TestMethod]
        public void CustomCursorTakesTheElementAndPairLoops()
        {
            Assert.IsTrue(NinoCursor.Own<int, ComplementFormatter>());
            int[] values = { 3, 42, -9 };
            byte[] bytes = Write<int[], ArrayFormatter<int, ComplementFormatter>>(values);
            CollectionAssert.AreEqual(values.Select(value => ~value).ToArray(),
                NinoDeserializer.Deserialize<int[]>(bytes));
            CollectionAssert.AreEqual(values, Read<int[], ArrayFormatter<int, ComplementFormatter>>(bytes));

            Assert.IsTrue(NinoDictionary<int, int, ComplementFormatter, UnmanagedFormatter<int>>.CursorPairs);
            Pairs<int, int, ComplementFormatter, UnmanagedFormatter<int>>(i => i, i => i + 42, 40, true);
            Pairs<string, int, Utf8StringFormatter, ComplementFormatter>(i => "ж" + i, i => i + 42, 40, true);
        }

        [TestMethod]
        [DataRow(2)]
        [DataRow(8)]
        [DataRow(16)]
        [DataRow(17)]
        [DoNotParallelize]
        public void StringCollectionsRefillAndRecycleWithTheirComparer(int count)
        {
            var source = Enumerable.Range(0, count).ToDictionary(i => "key" + i, i => i);
            var setSource = new HashSet<string>(source.Keys);
            byte[] mapBytes = NinoSerializer.Serialize(source);
            byte[] setBytes = NinoSerializer.Serialize(setSource);

            CollectionAssert.AreEquivalent(source.ToList(),
                NinoDeserializer.Deserialize<Dictionary<string, int>>(mapBytes).ToList());
            Assert.IsTrue(setSource.SetEquals(NinoDeserializer.Deserialize<HashSet<string>>(setBytes)));

            var comparer = StringComparer.OrdinalIgnoreCase;
            var map = new Dictionary<string, int>(comparer) { ["KEY0"] = -1, ["stale-map"] = -2 };
            var set = new HashSet<string>(comparer) { "old-set", "KEY0" };
            var originalMap = map;
            var originalSet = set;
            var recycled = new List<string>();
            NinoSettings.SetRecycler<string>(recycled.Add);
            try
            {
                NinoDeserializer.Deserialize(mapBytes, ref map);
                Assert.AreSame(originalMap, map);
                Assert.AreSame(comparer, map.Comparer);
                Assert.AreEqual(count, map.Count);
                Assert.IsTrue(map.Keys.Contains("KEY0", StringComparer.Ordinal));
                foreach (var pair in source)
                    Assert.AreEqual(pair.Value, map[pair.Key]);
                CollectionAssert.AreEqual(new[] { "stale-map" }, recycled.ToArray());

                recycled.Clear();
                NinoDeserializer.Deserialize(setBytes, ref set);
                Assert.AreSame(originalSet, set);
                Assert.AreSame(comparer, set.Comparer);
                Assert.IsTrue(set.SetEquals(setSource));
                Assert.IsTrue(set.Contains("KEY0"));
                CollectionAssert.AreEquivalent(new[] { "old-set", "KEY0" }, recycled.ToArray());
            }
            finally
            {
                NinoSettings.SetRecycler<string>(null);
            }
        }

        [TestMethod]
        public void StringPairScratchKeepsKeyAndValueEncoding()
        {
            var map = new Dictionary<string, string>
            {
                ["café"] = "水",
                ["東京"] = null,
                [""] = "été"
            };
            var bytes = Write<Dictionary<string, string>,
                DictionaryFormatter<string, string, Utf8StringFormatter, StringFormatter>>(map);
            var result = Read<Dictionary<string, string>,
                DictionaryFormatter<string, string, Utf8StringFormatter, StringFormatter>>(bytes);
            CollectionAssert.AreEqual(map.ToArray(), result.ToArray());
        }

        [TestMethod]
        public void StringCollectionsRejectDuplicatesUnderTheTargetComparer()
        {
            var source = new Dictionary<string, int> { ["alpha"] = 1, ["ALPHA"] = 2 };
            var setSource = new HashSet<string>(source.Keys);
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            byte[] mapBytes = NinoSerializer.Serialize(source);
            byte[] setBytes = NinoSerializer.Serialize(setSource);

            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(mapBytes, ref map));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(setBytes, ref set));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void TruncatedStringCollectionsLeaveTargetsUsable(bool existing)
        {
            var source = Enumerable.Range(0, 8).ToDictionary(i => "key" + i, i => "value" + i);
            var setSource = new HashSet<string>(source.Keys);
            byte[] mapBytes = NinoSerializer.Serialize(source);
            byte[] setBytes = NinoSerializer.Serialize(setSource);
            byte[] shortMap = mapBytes.AsSpan(0, mapBytes.Length - 1).ToArray();
            byte[] shortSet = setBytes.AsSpan(0, setBytes.Length - 1).ToArray();
            Dictionary<string, string> map = existing ? new Dictionary<string, string> { ["key0"] = "old" } : null;
            HashSet<string> set = existing ? new HashSet<string> { "old" } : null;

            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(shortMap, ref map));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(shortSet, ref set));
            if (existing)
            {
                map.Add("probe", "probe");
                Assert.AreEqual("probe", map["probe"]);
                Assert.IsTrue(map.Remove("probe"));
            }
            else
                Assert.IsNull(map);
            Assert.IsTrue(set.Add("probe"));
            Assert.IsTrue(set.Remove("probe"));

            NinoDeserializer.Deserialize(mapBytes, ref map);
            NinoDeserializer.Deserialize(setBytes, ref set);
            CollectionAssert.AreEquivalent(source.ToList(), map.ToList());
            Assert.IsTrue(set.SetEquals(setSource));
        }

        [TestMethod]
        public void RejectedStringPairFillLeavesNoLinkedEntries()
        {
            var source = Enumerable.Range(0, 8).ToDictionary(i => i, i => "value" + i);
            byte[] bytes = NinoSerializer.Serialize(source);
            byte[] truncated = bytes.AsSpan(0, bytes.Length - 1).ToArray();
            var map = new Dictionary<int, string>(source.Count);
            bool fills = HashTables.CanInsert(map, source.Count);

            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(truncated, ref map));
            if (fills)
            {
                Assert.AreEqual(0, map.Count);
                Assert.IsFalse(map.ContainsKey(0));
            }
            NinoDeserializer.Deserialize(bytes, ref map);
            CollectionAssert.AreEquivalent(source.ToList(), map.ToList());
        }

        /// <summary>
        /// An emptied map of string keys is filled up to 16 pairs and added to beyond that. Both reject cut data, a key
        /// twice and a null key; the fill leaves no pair behind, and either way the map reads the valid data after.
        /// </summary>
        [TestMethod]
        [DataRow(8)]
        [DataRow(17)]
        public void RejectedRefillOfAnEmptiedStringMapLeavesItUsable(int count)
        {
            Check(i => i);
            Check(i => "value" + i);

            void Check<TValue>(Func<int, TValue> value)
            {
                var source = Enumerable.Range(0, count)
                    .Select(i => new KeyValuePair<string, TValue>("key" + i, value(i))).ToArray();
                byte[] bytes = NinoSerializer.Serialize(source);
                Rejected(bytes.AsSpan(0, bytes.Length - 1).ToArray(), "");
                Rejected(EndingIn(source[0].Key), "twice");
                Rejected(EndingIn(null), "null key");

                byte[] EndingIn(string key) => NinoSerializer.Serialize(source.Take(count - 1)
                    .Append(new KeyValuePair<string, TValue>(key, value(count))).ToArray());

                void Rejected(byte[] data, string message)
                {
                    var map = new Dictionary<string, TValue>(count) { ["old"] = value(-1) };
                    map.Clear();
                    bool fills = HashTables.CanRefillStringMap(map, count);
                    StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
                        NinoDeserializer.Deserialize(data, ref map)).Message, message);
                    if (fills)
                        Assert.AreEqual(0, map.Count);
                    NinoDeserializer.Deserialize(bytes, ref map);
                    CollectionAssert.AreEqual(source, map.ToArray());
                }
            }
        }

        /// <summary>
        /// Hostile pairs are rejected per pair as before: a null key (in the fill, the adds and the merge), a key twice,
        /// and a string whose length runs past the data, before anything is allocated for it.
        /// </summary>
        [TestMethod]
        public void HostilePairsAreRejected()
        {
            foreach (int count in new[] { 2, 8 })
            {
                var pairs = Enumerable.Range(0, count).ToDictionary(i => "k" + i, i => i);
                var bytes = NinoSerializer.Serialize(pairs);

                // The first key null: its header (one byte) becomes 0, the bytes of "k0" (header 2 chars) are dropped.
                var nullKey = new byte[bytes.Length - 2];
                Array.Copy(bytes, nullKey, 4);
                nullKey[4] = 0;
                Array.Copy(bytes, 7, nullKey, 5, bytes.Length - 7);
                StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<Dictionary<string, int>>(nullKey)).Message, "null key");
                var existing = new Dictionary<string, int> { ["x"] = 1 };
                StringAssert.Contains(Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize(nullKey, ref existing)).Message, "null key");

                // The second key the same as the first.
                var twice = (byte[])bytes.Clone();
                Array.Copy(bytes, 4, twice, 4 + 7, 3);
                var e = Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<Dictionary<string, int>>(twice));
                StringAssert.Contains(e.Message, "twice");

                // A string of 2^29 chars with 4 bytes left.
                var huge = (byte[])bytes.Clone();
                huge[4] = 0xFF;
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<string, int>>(huge));

                var stringKeys = Enumerable.Range(0, count).ToDictionary(i => i, i => "v" + i);
                var raw = NinoSerializer.Serialize(stringKeys);
                Array.Copy(raw, 4, raw, 4 + 7, 4);
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<int, string>>(raw));
            }
        }

        /// <summary>The bytes of <paramref name="values"/> as <typeparamref name="TFormatter"/> writes a run of
        /// them (the count, then each string).</summary>
        private static byte[] Run<TFormatter>(string[] values) where TFormatter : struct, INinoFormatter<string> =>
            Write<string[], ArrayFormatter<string, TFormatter>>(values);

        /// <summary>
        /// Whether <paramref name="data"/>, a run of strings, is rejected as an array, a list and a set, and read into
        /// an existing array of its count without changing the elements from <paramref name="bad"/> on: each string's
        /// lengths are checked before it is read, and the read stops at the first that is out of range.
        /// </summary>
        private static void Rejected<TFormatter>(byte[] data, int count, int bad, string what)
            where TFormatter : struct, INinoFormatter<string>
        {
            Assert.ThrowsExactly<NinoDataException>(() => Read<string[], ArrayFormatter<string, TFormatter>>(data),
                what);
            Assert.ThrowsExactly<NinoDataException>(() =>
                Read<List<string>, ListFormatter<List<string>, string, TFormatter>>(data), what);
            Assert.ThrowsExactly<NinoDataException>(() =>
                Read<HashSet<string>, HashSetFormatter<HashSet<string>, string, TFormatter>>(data), what);
            var existing = Enumerable.Range(0, count).Select(i => "old" + i).ToArray();
            var before = (string[])existing.Clone();
            Assert.ThrowsExactly<NinoDataException>(() =>
                Read<string[], ArrayFormatter<string, TFormatter>>(data, existing), what);
            for (int i = bad; i < count; i++)
                Assert.AreSame(before[i], existing[i], $"{what}: [{i}] read past the rejected string");
        }

        /// <summary>
        /// A length out of range at the first, a middle and the last string of a run (one past the data, a header
        /// byte no write makes, a header that a shorter one holds) is rejected before that string is allocated, and
        /// nothing after it is read, in both encodings; so is a count the data cannot hold (before any string is
        /// read), and a UTF-8 string of more chars than bytes.
        /// </summary>
        [TestMethod]
        public void BadLengthsAnywhereInARunAreRejected()
        {
            var values = Enumerable.Range(0, 5).Select(i => "abc" + i).ToArray();
            byte[] data = Run<StringFormatter>(values);
            foreach (int index in new[] { 0, 2, 4 })
            {
                // Each string is a header (9: Latin-1, 4 chars) then 4 bytes, after the 4-byte count.
                int at = 4 + 5 * index;
                Rejected<StringFormatter>(With(data, at, 0x7F), 5, index, $"past the data at [{index}]");
                Rejected<StringFormatter>(With(data, at, 0x82), 5, index, $"header out of range at [{index}]");
                Rejected<StringFormatter>(With(data, at, 0x80, 0x10, 0x00), 5, index,
                    $"header not minimal at [{index}]");
                Rejected<StringFormatter>(data.AsSpan(0, at + 3).ToArray(), 5, index, $"cut in [{index}]");
            }

            // UTF-8: the char count plus one (5), the byte count (4), the bytes.
            byte[] utf8 = Run<Utf8StringFormatter>(values);
            foreach (int index in new[] { 0, 2, 4 })
            {
                int at = 4 + 6 * index;
                Rejected<Utf8StringFormatter>(With(utf8, at + 1, 0x7F), 5, index, $"UTF-8 past the data [{index}]");
                Rejected<Utf8StringFormatter>(With(utf8, at, 0x7F), 5, index, $"UTF-8 more chars [{index}]");
                Rejected<Utf8StringFormatter>(With(utf8, at + 1, 0x80, 0x10, 0x00), 5, index,
                    $"UTF-8 count not minimal [{index}]");
                Rejected<Utf8StringFormatter>(utf8.AsSpan(0, at + 4).ToArray(), 5, index, $"UTF-8 cut [{index}]");
            }

            // A count of 2^28 strings with 25 bytes after it.
            Rejected<StringFormatter>(With(data, 0, 0x00, 0x00, 0x00, 0x10), 5, 0, "huge count");
            Rejected<Utf8StringFormatter>(With(utf8, 0, 0x00, 0x00, 0x00, 0x10), 5, 0, "UTF-8 huge count");
        }

        /// <summary>
        /// Bytes that are not UTF-8, in the first, a middle or the last string of a run, are invalid data in every
        /// collection of UTF-8 strings: arrays, sets, and either side of a dictionary.
        /// </summary>
        [TestMethod]
        public void InvalidUtf8InARunIsRejected()
        {
            var values = Enumerable.Range(0, 5).Select(i => "abc" + i).ToArray();
            byte[] data = Run<Utf8StringFormatter>(values);
            var keyed = values.ToDictionary(v => v, v => v.Length);
            byte[] keys = Write<Dictionary<string, int>,
                DictionaryFormatter<string, int, Utf8StringFormatter, UnmanagedFormatter<int>>>(keyed);
            foreach (int index in new[] { 0, 2, 4 })
            {
                // A lone continuation byte, then an unfinished sequence.
                var bad = With(data, 4 + 6 * index + 2, 0x80, 0xE2);
                Assert.ThrowsExactly<NinoDataException>(() =>
                    Read<string[], ArrayFormatter<string, Utf8StringFormatter>>(bad), $"[{index}]");
                Assert.ThrowsExactly<NinoDataException>(() =>
                    Read<HashSet<string>, HashSetFormatter<HashSet<string>, string, Utf8StringFormatter>>(bad));
                var badKey = With(keys, 4 + 10 * index + 2, 0xFF);
                Assert.ThrowsExactly<NinoDataException>(() => Read<Dictionary<string, int>,
                    DictionaryFormatter<string, int, Utf8StringFormatter, UnmanagedFormatter<int>>>(badKey));
            }

            var labels = Enumerable.Range(0, 5).ToDictionary(i => i, i => values[i]);
            byte[] valued = Write<Dictionary<int, string>,
                DictionaryFormatter<int, string, UnmanagedFormatter<int>, Utf8StringFormatter>>(labels);
            Assert.ThrowsExactly<NinoDataException>(() => Read<Dictionary<int, string>,
                DictionaryFormatter<int, string, UnmanagedFormatter<int>, Utf8StringFormatter>>(
                With(valued, 4 + 10 * 4 + 6, 0xC0)));
        }

        /// <summary>
        /// A key repeated in a set of strings or in a dictionary with strings among its pairs (its fill and its adds,
        /// both encodings, either side) is invalid data; and a pair's length out of range at the first, a middle or
        /// the last pair is rejected, the pairs after it left as they were.
        /// </summary>
        [TestMethod]
        public void RepeatedKeysAndBadPairsAreRejected()
        {
            foreach (int count in new[] { 3, 9 })
            {
                var values = Enumerable.Range(0, count).Select(i => "s" + i).ToArray();
                values[count - 1] = values[count / 2];
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<HashSet<string>>(NinoSerializer.Serialize(values)));
                Assert.ThrowsExactly<NinoDataException>(() =>
                    Read<HashSet<string>, HashSetFormatter<HashSet<string>, string, Utf8StringFormatter>>(
                        Run<Utf8StringFormatter>(values)));

                var pairs = values.Select((v, i) => new KeyValuePair<string, string>(v, "v" + i)).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<Dictionary<string, string>>(NinoSerializer.Serialize(pairs)));
                var numbered = values.Select((v, i) => new KeyValuePair<string, int>(v, i)).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<Dictionary<string, int>>(NinoSerializer.Serialize(numbered)));
                var labels = Enumerable.Range(0, count)
                    .Select(i => new KeyValuePair<int, string>(i == count - 1 ? 0 : i, "v" + i)).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<Dictionary<int, string>>(NinoSerializer.Serialize(labels)));
            }

            // Pairs of a key "kN" (header 5, two chars) and an int: 7 bytes each after the count.
            var map = Enumerable.Range(0, 5).ToDictionary(i => "k" + i, i => i);
            byte[] data = NinoSerializer.Serialize(map);
            foreach (int index in new[] { 0, 2, 4 })
            {
                var bad = With(data, 4 + 7 * index, 0x7F);
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<string, int>>(bad));
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<KeyValuePair<string, int>[]>(bad));
                var existing = Enumerable.Range(0, 5).Select(i => new KeyValuePair<string, int>("old" + i, -i))
                    .ToArray();
                var before = (KeyValuePair<string, int>[])existing.Clone();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bad, ref existing));
                CollectionAssert.AreEqual(before.Skip(index).ToArray(), existing.Skip(index).ToArray(),
                    $"pairs read past the rejected one, [{index}]");
            }
        }

        private static byte[] With(byte[] data, int at, params byte[] bytes)
        {
            var copy = (byte[])data.Clone();
            bytes.CopyTo(copy, at);
            return copy;
        }
    }
}
