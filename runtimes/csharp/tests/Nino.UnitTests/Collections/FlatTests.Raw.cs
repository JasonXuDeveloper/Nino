using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using Nino.UnitTests.Subset.FieldBlocks;
using Nino.UnitTests.Subset.Flat;

namespace Nino.UnitTests
{
    /// <summary>
    /// #452: classes whose body is one raw block nested in flat bodies (their presence byte or type id, then a block),
    /// which makes ShallowUser's and Comment's shapes flat: the bytes against twins written by generated bodies, the
    /// startup check of the nested blocks in the outer one's, reads into existing elements, every cut, subtypes and
    /// hostile headers read alike both ways, and the runs through the kernels. And the runs of such classes themselves,
    /// whose bodies all take the same number of bytes: against bytes written by hand, and what a read rejects.
    /// </summary>
    public partial class FlatTests
    {
        [TestMethod]
        [DataRow(0, 1)]
        [DataRow(1, 0)]
        [DataRow(1, 1)]
        [DataRow(2, 1)]
        [DataRow(3, 1)]
        [DataRow(1000, 1)]
        public void SealedRawRunsMatchTheWireFormat(int count, int nullOffset)
        {
            var values = new FlatLongBox[count];
            using var stream = new MemoryStream();
            using var wire = new BinaryWriter(stream);
            wire.Write(count);
            for (int i = 0; i < count; i++)
            {
                if (i % 5 == nullOffset)
                {
                    wire.Write((byte)0);
                    continue;
                }

                long x = 1_000_000_003L * (i + 1);
                values[i] = new FlatLongBox { A = x, B = -x, C = x + 1, D = ~x };
                wire.Write((byte)1);
                wire.Write(x);
                wire.Write(-x);
                wire.Write(x + 1);
                wire.Write(~x);
            }

            byte[] expected = stream.ToArray();
            var list = values.ToList();
            // The small buffer fits one full element after the count. The large buffer fits the entire run.
            foreach (int capacity in new[] { 64, sizeof(int) + count * 33 })
            {
                using var arrayBuffer = new NinoArrayBufferWriter(capacity);
                using var listBuffer = new NinoArrayBufferWriter(capacity);
                NinoSerializer.Serialize(values, arrayBuffer);
                NinoSerializer.Serialize(list, listBuffer);
                CollectionAssert.AreEqual(expected, arrayBuffer.ToArray());
                CollectionAssert.AreEqual(expected, listBuffer.ToArray());
            }
        }

        [TestMethod]
        public void SealedRawRunsMatchTheWireFormatAtOtherBodySizes()
        {
            CheckSealedRawSize(12, i => new FlatThreeInts { A = i, B = -i, C = ~i }, (wire, i) =>
            {
                wire.Write(i);
                wire.Write(-i);
                wire.Write(~i);
            });
            CheckSealedRawSize(9, i => new FlatLongAndByte { A = -3_000_000_001L * i, B = (byte)i }, (wire, i) =>
            {
                wire.Write(-3_000_000_001L * i);
                wire.Write((byte)i);
            });
            CheckSealedRawSize(40, i => new FlatFiveLongs { A = i, B = i + 1, C = i + 2, D = i + 3, E = i + 4 },
                (wire, i) => WriteConsecutiveLongs(wire, i, 5));
            CheckSealedRawSize(72, i => new FlatNineLongs
            {
                A = i, B = i + 1, C = i + 2, D = i + 3, E = i + 4,
                F = i + 5, G = i + 6, H = i + 7, I = i + 8,
            }, (wire, i) => WriteConsecutiveLongs(wire, i, 9));

            // Laid out in pieces, a padded value beside a block, and no two fields together.
            CheckSealedRawSize(SplitSize - 1, i => Splits(i + 1, 3)[i], (wire, i) =>
            {
                var value = Splits(i + 1, 3)[i];
                wire.Write(value.Id);
                wire.Write(value.Scale);
                wire.Write(value.Code);
                wire.Write(value.Flag);
                wire.Write(value.Stamp);
                wire.Write(value.Last);
                wire.Write(value.At.ToBinary());
                wire.Write(value.Key.ToByteArray());
            });
            CheckSealedRawSize(16, i =>
            {
                var value = new FieldBlockBesidePadded { Id = i, Count = -i, Value = new FieldBlockPadded { B = ~i } };
                Unsafe.As<FieldBlockPadded, int>(ref value.Value) = -1; // garbage in the padding, too
                value.Value.A = (byte)i;
                return value;
            }, (wire, i) =>
            {
                wire.Write(i);
                wire.Write(-i);
                wire.Write((int)(byte)i);
                wire.Write(~i);
            });
            CheckSealedRawSize(15, i => new FieldBlockAscending { A = (byte)i, B = (short)-i, C = ~i, D = 1L << i % 64 },
                (wire, i) =>
                {
                    wire.Write((byte)i);
                    wire.Write((short)-i);
                    wire.Write(~i);
                    wire.Write(1L << i % 64);
                }, blocks: false);

            // Parts of the body in calls, which take the room they have from the loop.
            StringAssert.Contains(Formatter<FlatWideRaw>("__Fields").BaseType!.ToString(), "NinoPartCall`2[");
            CheckSealedRawSize(18 * (sizeof(bool) + sizeof(long) + sizeof(int)), i => Filled<FlatWideRaw>(1, i)[0],
                (wire, i) =>
                {
                    var value = Filled<FlatWideRaw>(1, i)[0];
                    foreach (var field in typeof(FlatWideRaw).GetFields())
                        wire.Write(NinoSerializer.SerializeBoxed(field.GetValue(value), field.FieldType));
                }, blocks: false);
        }

        /// <summary>A row finds the room for all bodies of a marked class at once, so none may take more.</summary>
        [TestMethod]
        public void MarkedBodiesAllTakeTheirLongestForm()
        {
            int marked = 0;
            foreach (var formatter in typeof(FlatLongBox).Assembly.GetTypes()
                         .Concat(typeof(FlatTests).Assembly.GetTypes()))
            {
                if (formatter.ContainsGenericParameters || !typeof(INinoFixedBody).IsAssignableFrom(formatter))
                    continue;
                var type = formatter.GetInterfaces().Single(static i => i.IsGenericType &&
                    i.GetGenericTypeDefinition() == typeof(INinoFormatter<>)).GenericTypeArguments[0];
                // Every member at its default: a string, a nullable or a nested class would then be shorter than its
                // longest form.
                object value = RuntimeHelpers.GetUninitializedObject(type);
                GC.SuppressFinalize(value); // DispatchTests counts the finalized objects of one of them
                byte[] bytes = NinoSerializer.SerializeBoxed(value, type);
                Assert.AreEqual(((INinoWriteItem)Activator.CreateInstance(formatter)!).WriteSpace, bytes.Length,
                    type.ToString());
                marked++;
            }

            Assert.AreNotEqual(0, marked);
        }

        private static void WriteConsecutiveLongs(BinaryWriter wire, long first, int count)
        {
            for (int i = 0; i < count; i++)
                wire.Write(first + i);
        }

        private static void CheckSealedRawSize<T>(int bodySize, Func<int, T> create, Action<BinaryWriter, int> writeBody,
            bool blocks = true) where T : class
        {
            if (BitConverter.IsLittleEndian && Environment.Is64BitProcess && Type.GetType("Mono.Runtime") == null)
                Assert.AreEqual(blocks, Checked<T>("Write"), $"block layout for {typeof(T)}");

            var values = new T[131];
            using var stream = new MemoryStream();
            using var wire = new BinaryWriter(stream);
            wire.Write(values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                bool present = i % 17 != 3;
                wire.Write((byte)(present ? 1 : 0));
                if (present)
                {
                    values[i] = create(i);
                    writeBody(wire, i);
                }
            }

            byte[] expected = stream.ToArray();
            var list = values.ToList();
            foreach (int capacity in new[] { bodySize + 1, expected.Length })
            {
                using var arrayBuffer = new NinoArrayBufferWriter(capacity);
                using var listBuffer = new NinoArrayBufferWriter(capacity);
                NinoSerializer.Serialize(values, arrayBuffer);
                NinoSerializer.Serialize(list, listBuffer);
                CollectionAssert.AreEqual(expected, arrayBuffer.ToArray(), $"array, {bodySize} B, capacity {capacity}");
                CollectionAssert.AreEqual(expected, listBuffer.ToArray(), $"list, {bodySize} B, capacity {capacity}");
            }

            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(NinoDeserializer.Deserialize<T[]>(expected)));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(NinoDeserializer.Deserialize<List<T>>(expected)));
        }

        [TestMethod]
        [DataRow(0, 1)]
        [DataRow(1, 0)]
        [DataRow(1, 1)]
        [DataRow(2, 1)]
        [DataRow(3, 1)]
        [DataRow(1000, 1)]
        public void SealedGenericRunsMatchSingleValues(int count, int nullOffset)
        {
            CheckSealedGenericRun(count, nullOffset, i => -1_000_000_003L * (i + 1));
            CheckSealedGenericRun(count, nullOffset, i => new FlatRawPair { Tag = (byte)i, Value = -3L * i });
            CheckSealedGenericRun(count, nullOffset, i => i % 3 == 0 ? null : $"box {i} 箱");
        }

        private static void CheckSealedGenericRun<T>(int count, int nullOffset, Func<int, T> item)
        {
            var values = new FlatGenericBox<T>[count];
            using var stream = new MemoryStream();
            using var wire = new BinaryWriter(stream);
            wire.Write(count);
            for (int i = 0; i < count; i++)
            {
                if (i % 5 != nullOffset)
                    values[i] = new FlatGenericBox<T> { A = item(i), B = item(i + 1), C = item(i + 2), D = item(i + 3) };
                wire.Write(NinoSerializer.Serialize(values[i]));
            }

            byte[] expected = stream.ToArray();
            var list = values.ToList();
            foreach (int capacity in new[] { 64, expected.Length })
            {
                using var arrayBuffer = new NinoArrayBufferWriter(capacity);
                using var listBuffer = new NinoArrayBufferWriter(capacity);
                NinoSerializer.Serialize(values, arrayBuffer);
                NinoSerializer.Serialize(list, listBuffer);
                CollectionAssert.AreEqual(expected, arrayBuffer.ToArray(), $"array of {typeof(T)}, capacity {capacity}");
                CollectionAssert.AreEqual(expected, listBuffer.ToArray(), $"list of {typeof(T)}, capacity {capacity}");
            }
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        public void GenericRawMembersAreCheckedInUntrustedRuns() =>
            SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedGenericRawRuns));
#endif

        [TestMethod]
        public void GenericRawMembersMatchTrustedTwins() => CheckGenericRawRuns(rejectInvalid: false);

        internal static void CheckGenericRawRuns(bool rejectInvalid)
        {
            var raw = new FlatRawBool { Flag = true, Value = 42 };
            CheckGenericRawRun(new FlatGenericBox<FlatRawBool> { A = raw }, new FlatRawBoolBox { A = raw },
                new byte[] { 2 }, rejectInvalid);
            var date = new DateTime(123, DateTimeKind.Utc);
            // All four encoded kind patterns are used, including ambiguous local time. Corrupt the ticks
            // under the ambiguous local kind bits so the runtime's raw DateTime check rejects the value.
            byte[] invalidDate = BitConverter.GetBytes(((ulong)DateTime.MaxValue.Ticks + 1) | (3UL << 62));
            CheckGenericRawRun(new FlatGenericBox<DateTime> { A = date }, new FlatDateTimeBox { A = date },
                invalidDate, rejectInvalid);
        }

        private static void CheckGenericRawRun<T, TTwin>(FlatGenericBox<T> box, TTwin twin, byte[] invalid,
            bool rejectInvalid) where T : unmanaged where TTwin : class
        {
            var boxes = new[] { box, box };
            var twins = new[] { twin, twin };
            byte[] bytes = NinoSerializer.Serialize(boxes);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(twins), bytes);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(twins.ToList()), bytes);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(boxes.ToList()), bytes);
            int secondBody = sizeof(int) + NinoSerializer.Serialize(box).Length + 1;
            invalid.CopyTo(bytes, secondBody);

            void Check<TBoxes, TTwins>()
            {
                if (rejectInvalid)
                {
                    var expected = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<TTwins>(bytes));
                    var actual = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<TBoxes>(bytes));
                    Assert.AreEqual(expected.Message, actual.Message);
                    if (RawFormatter.Is<T, UnmanagedFormatter<T>>())
                    {
                        // The run's kernels found it, not a read of one element. Only a frame that must be missing holds
                        // however the JIT inlines them, so the hook a run takes is also called alone.
                        const string formatter = "Nino_UnitTests_Subset_Flat_FlatGenericBox_1Formatter";
                        Assert.IsFalse(actual.StackTrace.Contains(formatter + "`2.Deserialize("), actual.StackTrace);
                        var hook = Assert.ThrowsExactly<NinoDataException>(() =>
                            ReadRun<FlatGenericBox<T>>(bytes, boxes.Length, GenericFormatter<FlatGenericBox<T>>(formatter, typeof(T))));
                        Assert.AreEqual(expected.Message, hook.Message);
                    }
                }
                else
                {
                    _ = NinoDeserializer.Deserialize<TTwins>(bytes);
                    _ = NinoDeserializer.Deserialize<TBoxes>(bytes);
                }
            }

            Check<FlatGenericBox<T>[], TTwin[]>();
            Check<List<FlatGenericBox<T>>, List<TTwin>>();
        }

        /// <summary>Reads an array's <paramref name="count"/> elements through the run hook of
        /// <paramref name="formatter"/> alone.</summary>
        private static void ReadRun<T>(byte[] array, int count, Type formatter)
        {
            var hooks = (INinoFormatter)Activator.CreateInstance(formatter)!;
            Assert.IsTrue(hooks.HasFlat && hooks.HasReadRun);
            var reader = new Reader(array);
            reader.UnsafeAdvance(sizeof(int));
            hooks.ReadRun(NinoRun.Of<T>(new T[count]), ref reader);
        }

        [TestMethod]
        public void GenericRawRunsClearPaddingLikeTheTwin()
        {
            var raw = new FlatRawBool { Flag = true, Value = 42 };
            var box = new FlatGenericBox<FlatRawBool> { A = raw };
            var twin = new FlatRawBoolBox { A = raw };
            var boxes = new[] { box, box };
            var twins = new[] { twin, twin };
            byte[] expected = NinoSerializer.Serialize(twins);

            static void DirtyPadding(ref FlatRawBool value)
            {
                ref byte first = ref Unsafe.As<FlatRawBool, byte>(ref value);
                int valueOffset = (int)Unsafe.ByteOffset(ref first, ref Unsafe.As<int, byte>(ref value.Value));
                Assert.IsTrue(valueOffset > sizeof(bool));
                for (int offset = sizeof(bool); offset < valueOffset; offset++)
                    Unsafe.Add(ref first, offset) = 0xAB;
            }

            DirtyPadding(ref box.A);
            DirtyPadding(ref twin.A);
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(boxes));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(boxes.ToList()));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(twins));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(twins.ToList()));
            CollectionAssert.DoesNotContain(expected, (byte)0xAB);
        }

        [TestMethod]
        public void GenericClassesUseFlatRunsForRawFormatters()
        {
            bool packed = BitConverter.IsLittleEndian && Environment.Is64BitProcess && Type.GetType("Mono.Runtime") == null;
            GenericBoxes(i => i * 1_000_000_003L, v => new FlatLongBox { A = v.A, B = v.B, C = v.C, D = v.D },
                flat: true, block: packed ? true : null);
            GenericBoxes(i => i * -200_003, v => new FlatIntBox { A = v.A, B = v.B, C = v.C, D = v.D },
                flat: true, block: packed ? true : null);
            GenericBoxes(i => new FlatRawPair { Tag = (byte)i, Value = -3L * i },
                v => new FlatRawPairBox { A = v.A, B = v.B, C = v.C, D = v.D },
                flat: RawFormatter.Is<FlatRawPair, UnmanagedFormatter<FlatRawPair>>(), block: false);
            GenericBoxes(i => i % 3 == 0 ? null : $"box {i} 箱",
                v => new FlatStringBox { A = v.A, B = v.B, C = v.C, D = v.D }, flat: false, block: false);
        }

        [TestMethod]
        public void GenericBlockChecksTheClosedFieldOrder()
        {
            const string formatter = "Nino_UnitTests_Subset_Flat_FlatReversedBox_1Formatter";
            var sample = new FlatReversedBox<long>();
            bool contiguous = Unsafe.ByteOffset(ref sample.A, ref sample.B) == (IntPtr)sizeof(long);
            AssertGenericBlock<FlatReversedBox<long>, long>(formatter, BitConverter.IsLittleEndian && contiguous);

            var values = Enumerable.Range(0, NinoItemRuns.MinRun + 4)
                .Select(i => new FlatReversedBox<long> { A = -i, B = i + 1L }).ToArray();
            using var stream = new MemoryStream();
            using var wire = new BinaryWriter(stream);
            wire.Write(values.Length);
            foreach (var value in values)
            {
                wire.Write((byte)1);
                wire.Write(value.A);
                wire.Write(value.B);
            }

            byte[] bytes = stream.ToArray();
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(values));
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<FlatReversedBox<long>[]>(bytes)));
        }

        [TestMethod]
        public void GenericBlockChecksBoolBytes()
        {
            var values = Enumerable.Repeat(new FlatGenericBox<bool> { A = true, C = true }, NinoItemRuns.MinRun + 4)
                .ToArray();
            byte[] bytes = NinoSerializer.Serialize(values);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<FlatGenericBox<bool>[]>(bytes)));
            bytes[^1] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FlatGenericBox<bool>[]>(bytes));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<List<FlatGenericBox<bool>>>(bytes));
        }

        private static void AssertGenericBlock<TBox, T>(string formatter, bool enabled)
        {
            var closed = GenericFormatter<TBox>(formatter, typeof(T));
            var check = closed
                .GetNestedType("__BlockCheck", BindingFlags.NonPublic)!
                .MakeGenericType(closed.GetGenericArguments());
            foreach (string flag in new[] { "Write", "Read" })
                Assert.AreEqual(enabled, (bool)check.GetField(flag, BindingFlags.NonPublic | BindingFlags.Static)!
                    .GetValue(null)!, $"{flag} for {typeof(TBox)}");
        }

        private static void GenericBoxes<T, TTwin>(Func<int, T> item, Func<FlatGenericBox<T>, TTwin> twin, bool flat,
            bool? block)
            where TTwin : class
        {
            const string formatter = "Nino_UnitTests_Subset_Flat_FlatGenericBox_1Formatter";
            if (block.HasValue)
                AssertGenericBlock<FlatGenericBox<T>, T>(formatter, block.Value);
            var values = Enumerable.Range(0, NinoItemRuns.MinRun + 4)
                .Select(i => i == 3 ? null : new FlatGenericBox<T>
                {
                    A = item(i), B = item(i + 1), C = item(i + 2), D = item(i + 3),
                }).ToArray();
            var twins = values.Select(v => v == null ? null : twin(v)).ToArray();
            byte[] bytes = NinoSerializer.Serialize(twins);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(twins.ToList()));
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(values));
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(values.ToList()));

            var array = NinoDeserializer.Deserialize<FlatGenericBox<T>[]>(bytes);
            var list = NinoDeserializer.Deserialize<List<FlatGenericBox<T>>>(bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(array));
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(list));

            var (writes, reads) = GenericStacks(values, formatter, typeof(T));
            Assert.IsFalse(flat ? ValueByValue(writes) : ThroughItems(writes), writes);
            Assert.AreEqual(flat, reads.Contains("NinoFlat`2.ReadSealed"), reads);

            var originalArray = array;
            var originalList = list;
            var arrayItem = array[0];
            var listItem = list[0];
            arrayItem.A = item(-1);
            listItem.D = item(-2);
            NinoDeserializer.Deserialize(bytes, ref array);
            NinoDeserializer.Deserialize(bytes, ref list);
            Assert.AreSame(originalArray, array);
            Assert.AreSame(originalList, list);
            Assert.AreSame(arrayItem, array[0]);
            Assert.AreSame(listItem, list[0]);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(array));
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(list));

            for (int cut = 0; cut < bytes.Length; cut++)
            {
                var prefix = bytes.AsSpan(0, cut).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FlatGenericBox<T>[]>(prefix));
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<List<FlatGenericBox<T>>>(prefix));
            }
        }

        private static FlatUser User(Random random, int i) => i % 17 == 9 ? null : new FlatUser
        {
            UserId = i % 3 == 0 ? null : random.Next(), Name = i % 5 == 1 ? null : Text(random, 0, 16, i % 4 == 0),
            Reputation = i % 4 == 2 ? null : -i, Kind = (FlatKind)(i % 3), Link = "https://u/" + i,
            Badges = i % 6 == 4 ? null : new FlatBadge { Gold = i, Silver = -i, Bronze = random.Next() },
            Open = i % 7 == 3 ? null : i % 5 == 2 ? new FlatRawOpenSub { A = i * 9L, B = i, C = (short)-i }
                : new FlatRawOpen { A = random.Next() * 5L, B = -i },
        };

        private static FlatUser[] Users(int count, int seed = 31)
        {
            var random = new Random(seed);
            return Enumerable.Range(0, count).Select(i => User(random, i)).ToArray();
        }

        private static FlatPost[] Posts(int count, int seed = 32)
        {
            var random = new Random(seed);
            return Enumerable.Range(0, count).Select(i => i % 19 == 7 ? null : new FlatPost
            {
                Id = i, PostId = random.Next(), At = new DateTime(2022, 1, 1).AddMinutes(random.Next()), Score = i % 11,
                Edited = i % 2 == 0, Body = i % 9 == 5 ? null : Text(random, 10, 60, i % 3 == 0),
                Owner = User(random, i), Reply = User(random, i + 1), Link = "https://p/" + i,
            }).ToArray();
        }

        private static FlatUserTwin Twin(FlatUser v) => v == null ? null : new FlatUserTwin
            { UserId = v.UserId, Name = v.Name, Reputation = v.Reputation, Kind = v.Kind, Link = v.Link, Badges = v.Badges, Open = v.Open };

        private static FlatPostTwin Twin(FlatPost v) => v == null ? null : new FlatPostTwin
        {
            Id = v.Id, PostId = v.PostId, At = v.At, Score = v.Score, Edited = v.Edited, Body = v.Body,
            Owner = Twin(v.Owner), Reply = Twin(v.Reply), Link = v.Link,
        };

        [TestMethod]
        public void RawClassesNestAsBlocks()
        {
            Assert.IsTrue(HasFlat(Formatter<FlatUser>()));
            Assert.IsTrue(HasFlat(Formatter<FlatPost>()));
            Assert.IsFalse(HasFlat(Formatter<FlatUserTwin>()));
            // A sealed raw class's own runs take the kernels too; one with subtypes is flat only nested.
            Assert.IsTrue(HasFlat(Formatter<FlatBadge>()));
            Assert.IsFalse(HasFlat(Formatter<FlatRawOpen>()));
            // The nested blocks are proven by the outer check, which includes the raw classes' own.
            if (Environment.Is64BitProcess && Type.GetType("Mono.Runtime") == null)
            {
                Assert.IsTrue(Checked<FlatBadge>("Write"));
                Assert.IsTrue(Checked<FlatUser>("Write"));
                Assert.IsTrue(Checked<FlatPost>("Write"));
            }

            Assert.AreEqual(Checked<FlatBadge>("Write") && Checked<FlatRawOpen>("Write"), Checked<FlatUser>("Write"));

            foreach (int count in RunCounts)
            {
                var users = Users(count);
                byte[] bytes = NinoSerializer.Serialize(users);
                CollectionAssert.AreEqual(NinoSerializer.Serialize(users.Select(Twin).ToArray()), bytes, $"users {count}");
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(users.ToList()), $"list {count}");
                CollectionAssert.AreEqual(bytes, Each(users), $"each {count}");
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<FlatUser[]>(bytes)));
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<List<FlatUser>>(bytes)));

                var posts = Posts(count);
                byte[] postBytes = NinoSerializer.Serialize(posts);
                CollectionAssert.AreEqual(NinoSerializer.Serialize(posts.Select(Twin).ToArray()), postBytes, $"posts {count}");
                CollectionAssert.AreEqual(postBytes, NinoSerializer.Serialize(posts.ToList()), $"post list {count}");
                CollectionAssert.AreEqual(postBytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<FlatPost[]>(postBytes)));
                CollectionAssert.AreEqual(postBytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<FlatPostTwin[]>(postBytes)));
                // Into existing elements: every member replaced, the outer instances kept, nested raw ones too where
                // the data has one of the same type.
                var existing = Posts(count, seed: 5);
                var kept = (FlatPost[])existing.Clone();
                NinoDeserializer.Deserialize(postBytes, ref existing);
                CollectionAssert.AreEqual(postBytes, NinoSerializer.Serialize(existing), $"into existing {count}");
                for (int i = 0; i < count; i++)
                    if (posts[i] != null && kept[i] != null)
                        Assert.AreSame(kept[i], existing[i], $"post {i} kept");
            }

            var (writes, reads) = Stacks(Posts(100).Where(static v => v != null).ToArray());
            Assert.IsFalse(ValueByValue(writes[0]), "FlatPost[] write");
            Assert.IsTrue(reads[0].Contains("NinoFlat`2.ReadSealed"), "FlatPost[] read");
            var (userWrites, userReads) = Stacks(Users(100).Where(static v => v != null).ToArray());
            Assert.IsFalse(ValueByValue(userWrites[1]), "List<FlatUser> write");
            Assert.IsTrue(userReads[1].Contains("NinoFlat`2.ReadSealed"), "List<FlatUser> read");
        }

        /// <summary>
        /// Hostile nested raw bodies: every cut, a presence byte or type id other than the ones written, rejected or
        /// left to the formatter alike by the flat read and the generated one.
        /// </summary>
        [TestMethod]
        public void HostileRawClassesAreReadAlikeBothWays()
        {
            var users = Users(NinoItemRuns.MinRun + 4).Select(static v => v ?? new FlatUser()).ToArray();
            foreach (var user in users)
            {
                user.Badges ??= new FlatBadge { Gold = 1 };
                user.Open = new FlatRawOpen { A = 2, B = 3 };
            }

            byte[] bytes = NinoSerializer.Serialize(users);
            for (int cut = 0; cut < bytes.Length; cut++)
            {
                var prefix = bytes.AsSpan(0, cut).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FlatUser[]>(prefix), $"cut {cut}");
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FlatUserTwin[]>(prefix), $"twin cut {cut}");
            }

            // The last element's nested headers: Badges' presence byte, then Open's type id, are its last 1 + 12 + 4 + 12
            // bytes.
            int badges = bytes.Length - (1 + 12 + 4 + 12), open = badges + 1 + 12;
            foreach (byte flag in new byte[] { 2, 7, 0xFF })
            {
                byte[] bad = (byte[])bytes.Clone();
                bad[badges] = flag;
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FlatUser[]>(bad), $"presence {flag}");
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FlatUserTwin[]>(bad));
            }

            // Another type id: the subtype's (read by the formatter, the element left by the chain), and an unknown one.
            int subId = BitConverter.ToInt32(NinoSerializer.Serialize<FlatRawOpen>(new FlatRawOpenSub()), 0);
            foreach (int id in new[] { subId, 12345 })
            {
                byte[] other = (byte[])bytes.Clone();
                BitConverter.GetBytes(id).CopyTo(other, open);
                bool flatThrew = Throws(() => NinoDeserializer.Deserialize<FlatUser[]>(other), out var flat);
                bool twinThrew = Throws(() => NinoDeserializer.Deserialize<FlatUserTwin[]>(other), out var twin);
                Assert.AreEqual(twinThrew, flatThrew, $"id {id}");
                if (!flatThrew)
                    CollectionAssert.AreEqual(NinoSerializer.Serialize(twin), NinoSerializer.Serialize(flat.Select(Twin).ToArray()));
            }
        }

        private static bool Throws<T>(Func<T> read, out T value)
        {
            try
            {
                value = read();
                return false;
            }
            catch (NinoDataException)
            {
                value = default;
                return true;
            }
        }
    }

#if NET8_0_OR_GREATER
    public static partial class SettingsProbes
    {
        public static string UntrustedGenericRawRuns(byte[] _)
        {
            NinoSettings.Untrusted = true;
            FlatTests.CheckGenericRawRuns(rejectInvalid: true);
            return "ok";
        }
    }
#endif
}
