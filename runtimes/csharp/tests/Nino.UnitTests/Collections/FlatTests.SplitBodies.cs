using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.UnitTests.Subset.FieldBlocks;

namespace Nino.UnitTests
{
    /// <summary>
    /// Classes of raw members whose body the runtime lays out in pieces (<see cref="FieldBlockSplit"/>: blocks and the
    /// fields beside them) in runs: against twins written by generated bodies, growing the buffer at every byte, with
    /// nulls, existing elements and data behind the run, nested past the inline depth, in dictionaries and sets, and
    /// every cut, presence byte, bool and date the reads reject.
    /// </summary>
    public partial class FlatTests
    {
        // A presence byte, then Id, Scale, Code, Flag, Stamp, Last, At and Key.
        private const int SplitSize = 1 + 44, SplitFlag = 1 + 10, SplitLast = 1 + 19, SplitAt = 1 + 20;

        internal static FieldBlockSplit[] Splits(int count, int seed, params int[] nulls)
        {
            var values = Enumerable.Range(0, count).Select(i => new FieldBlockSplit
            {
                Id = i * 7 - seed, Scale = i * 0.5f, Code = (short)(i - seed), Flag = i % 2 == 0,
                Stamp = -3_000_000_001L * i + seed, Last = i % 3 == 0,
                At = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc).AddHours(i),
                Key = new Guid(i, (short)seed, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            }).ToArray();
            foreach (int i in nulls)
                values[i] = null;
            return values;
        }

        private static FieldBlockSplitTwin Twin(FieldBlockSplit v) => v == null ? null : new FieldBlockSplitTwin
        {
            Id = v.Id, Scale = v.Scale, Code = v.Code, Flag = v.Flag, Stamp = v.Stamp, Last = v.Last, At = v.At, Key = v.Key,
        };

        private static FieldBlockRunsTwin Twin(FieldBlockRuns v)
        {
            FieldBlockRunsTwin twin = null;
            var levels = new Stack<FieldBlockRuns>();
            for (; v != null; v = v.Next)
                levels.Push(v);
            foreach (var level in levels)
                twin = new FieldBlockRunsTwin
                {
                    Items = level.Items?.Select(Twin).ToArray(), List = level.List?.Select(Twin).ToList(),
                    Tail = level.Tail, Next = twin,
                };
            return twin;
        }

        [TestMethod]
        public void SplitBodiesTakeTheKernels()
        {
            Assert.IsTrue(HasFlat(Formatter<FieldBlockSplit>()));
            Assert.IsTrue(HasFlat(Formatter<FieldBlockAscending>()));
            Assert.IsFalse(HasFlat(Formatter<FieldBlockSplitTwin>()));
            Assert.AreEqual((true, true, false, true), CachedHooks<FieldBlockSplit>());
            if (Environment.Is64BitProcess && Type.GetType("Mono.Runtime") == null)
                Assert.IsTrue(Checked<FieldBlockSplit>("Write"));
        }

        [TestMethod]
        public void SplitRunsGrowTheBufferAtEveryByte()
        {
            foreach (var values in new[] { Splits(5, 3, 1, 4), Splits(3, 4), Splits(4, 5, 0, 1), Splits(1, 6) })
            {
                byte[] expected = NinoSerializer.Serialize(values.Select(Twin).ToArray());
                AssertGrows(values, values.Length, expected);
                AssertGrows(values.ToList(), values.Length, expected);
                // Full, and its first value behind the last: two runs, no count in front of either.
                var ring = new Queue<FieldBlockSplit>(values.Length);
                ring.Enqueue(null);
                ring.Dequeue();
                foreach (var value in values)
                    ring.Enqueue(value);
                AssertGrows(ring, values.Length, expected);
            }
        }

        private static void AssertGrows<T>(T values, int count, byte[] expected)
        {
            // Up to the room of a value for each null and of a second count: from there on a run's room is found once.
            int longest = sizeof(int) + count * SplitSize + sizeof(int);
            for (int capacity = 1; capacity <= longest + 1; capacity++)
            {
                var pool = new ExactPool();
                using var buffer = pool.Buffer = new NinoArrayBufferWriter(capacity, pool);
                NinoSerializer.Serialize(values, buffer);
                pool.AssertInside();
                CollectionAssert.AreEqual(expected, buffer.ToArray(), $"{typeof(T)}, capacity {capacity}");
            }
        }

        [TestMethod]
        public void SplitRunsKeepTheDataBehindThem()
        {
            foreach (int count in new[] { 0, 1, 2, 3, 40 })
            foreach (bool nulls in new[] { false, true })
            foreach (int behind in new[] { 0, 1, 40 * SplitSize / sizeof(long) })
            {
                string what = $"{count}{(nulls ? " with nulls" : "")}, {behind} behind";
                var values = nulls && count > 0 ? Splits(count, 1, 0, count / 2, count - 1) : Splits(count, 1);
                var source = new FieldBlockRuns
                {
                    Items = values, List = values.Reverse().ToList(),
                    Tail = Enumerable.Range(1, behind).Select(static i => (long)i).ToArray(),
                };
                byte[] data = NinoSerializer.Serialize(source);
                CollectionAssert.AreEqual(NinoSerializer.Serialize(Twin(source)), data, what);
                CollectionAssert.AreEqual(data, NinoSerializer.Serialize(NinoDeserializer.Deserialize<FieldBlockRuns>(data)), what);

                // Into elements that are there, every other one null.
                var kept = Splits(count, 2);
                var target = new FieldBlockRuns
                {
                    Items = kept.Select((v, i) => i % 2 == 0 ? v : null).ToArray(), List = Splits(count / 2, 3).ToList(),
                };
                NinoDeserializer.Deserialize(data, ref target);
                CollectionAssert.AreEqual(data, NinoSerializer.Serialize(target), $"{what}, into existing");
                for (int i = 0; i < count; i += 2)
                    if (values[i] != null)
                        Assert.AreSame(kept[i], target.Items[i], $"{what}: element {i} kept");
            }
        }

        [TestMethod]
        public void SplitRunsPastTheInlineDepthWriteTheGeneratedBodysBytes()
        {
            FieldBlockRuns node = null;
            for (int i = 0; i < 200; i++)
                node = new FieldBlockRuns { Items = Splits(3, i, i % 3), List = Splits(2, -i).ToList(), Next = node };

            byte[] data = NinoSerializer.Serialize(node);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(Twin(node)), data);
            CollectionAssert.AreEqual(data, NinoSerializer.Serialize(NinoDeserializer.Deserialize<FieldBlockRuns>(data)));
        }

        [TestMethod]
        public void HostileSplitRunsAreRejected()
        {
            // With data behind the run (the run's longest form fits) and without.
            foreach (int behind in new[] { 0, 4 * SplitSize })
            {
                var values = Splits(4, 2, 1);
                var source = new FieldBlockRuns { Items = values, List = values.ToList(), Tail = new long[behind / sizeof(long)] };
                byte[] data = NinoSerializer.Serialize(source);
                for (int cut = 0; cut < data.Length; cut++)
                    Rejects(data.AsSpan(0, cut).ToArray(), $"cut {cut}");

                int at = 1;
                for (int run = 0; run < 2; run++)
                {
                    at += sizeof(int);
                    foreach (var value in values)
                    {
                        foreach (int offset in value == null ? new[] { 0 } : new[] { 0, SplitFlag, SplitLast })
                        {
                            var bad = (byte[])data.Clone();
                            bad[at + offset] = 2;
                            Rejects(bad, $"run {run}, byte {offset} at {at}");
                        }

                        at += value == null ? 1 : SplitSize;
                    }
                }

                void Rejects(byte[] bad, string what)
                {
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FieldBlockRuns>(bad), what);
                    var target = new FieldBlockRuns { Items = Splits(4, 3), List = Splits(4, 4).ToList() };
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bad, ref target), what);
                }
            }
        }

        [TestMethod]
        public void DictionariesAndSetsOfSplitBodies()
        {
            foreach (int count in new[] { 0, 1, 2, 30 })
            {
                var values = count > 2 ? Splits(count, 1, 0, 7, count - 1) : Splits(count, 1);
                var map = values.Select(static (v, i) => (v, i)).ToDictionary(static x => x.i, static x => x.v);
                byte[] data = NinoSerializer.Serialize(map);
                CollectionAssert.AreEqual(NinoSerializer.Serialize(map.ToDictionary(static p => p.Key, static p => Twin(p.Value))), data);
                CollectionAssert.AreEqual(data, NinoSerializer.Serialize(NinoDeserializer.Deserialize<Dictionary<int, FieldBlockSplit>>(data)));
                var pairs = map.ToArray();
                CollectionAssert.AreEqual(data, NinoSerializer.Serialize(pairs));
                CollectionAssert.AreEqual(data, NinoSerializer.Serialize(NinoDeserializer.Deserialize<KeyValuePair<int, FieldBlockSplit>[]>(data)));
                CollectionAssert.AreEqual(data, NinoSerializer.Serialize(new SortedDictionary<int, FieldBlockSplit>(map)));
                CollectionAssert.AreEqual(data, NinoSerializer.Serialize(NinoDeserializer.Deserialize<SortedDictionary<int, FieldBlockSplit>>(data)));

                // Into existing values: a kept key keeps its instance.
                var target = Splits(count, 5).Select(static (v, i) => (v, i)).Where(static x => x.i % 3 != 1).ToDictionary(static x => x.i, static x => x.v);
                NinoDeserializer.Deserialize(data, ref target);
                Assert.AreEqual(count, target.Count);
                foreach (var pair in map)
                    CollectionAssert.AreEqual(NinoSerializer.Serialize(pair.Value), NinoSerializer.Serialize(target[pair.Key]));

                for (int cut = 0; cut < data.Length; cut++)
                {
                    byte[] prefix = data.AsSpan(0, cut).ToArray();
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<int, FieldBlockSplit>>(prefix), $"cut {cut} of {count}");
                }

                for (int i = 0, at = sizeof(int); i < count; i++)
                {
                    at += sizeof(int);
                    foreach (int offset in values[i] == null ? new[] { 0 } : new[] { 0, SplitFlag, SplitLast })
                    {
                        var bad = (byte[])data.Clone();
                        bad[at + offset] = 2;
                        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<int, FieldBlockSplit>>(bad), $"value {i}, byte {offset}");
                    }

                    at += values[i] == null ? 1 : SplitSize;
                }

                var set = new HashSet<FieldBlockSplit>(values);
                data = NinoSerializer.Serialize(set);
                CollectionAssert.AreEqual(NinoSerializer.Serialize(values.Distinct().ToArray()), data);
                CollectionAssert.AreEqual(data, NinoSerializer.Serialize(NinoDeserializer.Deserialize<HashSet<FieldBlockSplit>>(data)));
            }
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        public void DatesOfSplitBodiesAreCheckedInUntrustedRuns() =>
            SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedSplitRuns));

        internal static void CheckUntrustedSplitRuns()
        {
            Assert.IsFalse(Checked<FieldBlockSplit>("Read"));
            byte[] invalid = BitConverter.GetBytes(((ulong)DateTime.MaxValue.Ticks + 1) | (3UL << 62));
            foreach (int behind in new[] { 0, 4 * SplitSize })
            {
                var values = Splits(4, 2, 1);
                byte[] data = NinoSerializer.Serialize(new FieldBlockRuns { Items = values, Tail = new long[behind / sizeof(long)] });
                CollectionAssert.AreEqual(data, NinoSerializer.Serialize(NinoDeserializer.Deserialize<FieldBlockRuns>(data)));
                for (int i = 0, at = 1 + sizeof(int); i < values.Length; at += values[i++] == null ? 1 : SplitSize)
                {
                    if (values[i] == null)
                        continue;
                    var bad = (byte[])data.Clone();
                    invalid.CopyTo(bad, at + SplitAt);
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FieldBlockRuns>(bad), $"date {i}");
                }
            }

            byte[] one = NinoSerializer.Serialize(Splits(1, 1)[0]);
            invalid.CopyTo(one, SplitAt);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FieldBlockSplit>(one));
        }
#endif
    }

#if NET8_0_OR_GREATER
    public static partial class SettingsProbes
    {
        public static string UntrustedSplitRuns(byte[] _)
        {
            NinoSettings.Untrusted = true;
            FlatTests.CheckUntrustedSplitRuns();
            return "ok";
        }
    }
#endif
}
