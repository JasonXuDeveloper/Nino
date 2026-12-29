using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;
using Nino.UnitTests.Subset.Flat;

namespace Nino.UnitTests
{
    public partial class FlatTests
    {
        /// <summary>An element's room is checked once, for its short texts (how long depends on the vectors there are):
        /// one <paramref name="past"/> chars longer grows the buffer before it writes a byte, and keeps the element's
        /// room behind it.</summary>
        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(1000)]
        public void AStringPastItsRoomGrowsTheBufferBeforeWriting(int past)
        {
            string text = new string('界', NinoStrings.ShortLength + past);
            var item = default(NinoUtf16Item);
            int space = item.WriteSpace;
            byte[] first = WriteItem(item, ref Unsafe.As<string, byte>(ref text), space,
                NinoSerializer.Serialize(text));
            Assert.AreEqual(past > 0, first.All(static b => b == 0xA5));
        }

        /// <summary>A nullable's room is its value's whether or not it holds one: a slot that gains its value after the
        /// check writes inside it, or grows the buffer first.</summary>
        [TestMethod]
        [DataRow(null)]
        [DataRow("longer than the bytes a null slot reserves")]
        public void NullSlotThatGainsAValueAfterItsRoomCheckWritesInside(string name)
        {
            Type body = Formatter<FlatPoint>();
            var item = (INinoItem)Activator.CreateInstance(
                typeof(NullableFormatter<,>).MakeGenericType(typeof(FlatPoint), body));
            FlatPoint? slot = null;
            int space = item.WriteSpace;
            WriteItem(item, ref Unsafe.As<FlatPoint?, byte>(ref slot), space, NinoSerializer.Serialize(slot));
            Assert.AreEqual(1 + ((INinoItem)Activator.CreateInstance(body)).WriteSpace, space);
            slot = new FlatPoint { Id = 37, Name = name };
            WriteItem(item, ref Unsafe.As<FlatPoint?, byte>(ref slot), space, NinoSerializer.Serialize(slot));
        }

        // Writes the item where its room ends with the buffer, behind bytes already written; returns the first buffer's
        // room as the write left it.
        private static byte[] WriteItem<TItem>(TItem item, ref byte value, int space, byte[] expected)
            where TItem : INinoItem
        {
            const int start = 5;
            var pool = new ExactPool();
            using var buffer = pool.Buffer = new NinoArrayBufferWriter(start + space, pool);
            buffer.GetSpan().Fill(0xA5);
            buffer.Advance(start);
            byte[] first = buffer.Buffer;
            var writer = new Writer(buffer);
            var cursor = new NinoWriteCursor(ref writer);
            cursor.Advance(item.UnsafeWrite(ref value, ref cursor, 0, space, 0, ref writer));
            cursor.Back(ref writer);
            int end = writer.Position;
            CollectionAssert.AreEqual(expected, buffer.Buffer.AsSpan(start, end - start).ToArray());
            Assert.IsTrue(buffer.Buffer.Take(start).All(static b => b == 0xA5));
            return first.AsSpan(start).ToArray();
        }

        [TestMethod]
        public void RunPreservesBytesAcrossGrowthAndLongStrings()
        {
            string wide = new string('界', 1024);
            var values = new[]
            {
                new FlatShortTexts { Id = 37, First = "small", Second = "界short" },
                new FlatShortTexts { Id = 38, First = null, Second = "" },
                null,
                new FlatShortTexts { Id = 39, First = wide, Second = "tail" },
                new FlatShortTexts { Id = 40, First = "head", Second = wide },
                new FlatShortTexts { Id = 41, First = "after", Second = "growth" },
            };
            byte[] expected = Each(values);
            using var buffer = new NinoArrayBufferWriter(8);
            NinoSerializer.Serialize(values, buffer);
            CollectionAssert.AreEqual(expected, buffer.WrittenSpan.ToArray());
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(new List<FlatShortTexts>(values)));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(
                NinoDeserializer.Deserialize<FlatShortTexts[]>(expected)));
        }

        /// <summary>
        /// An element's room is checked once, with each string at its longest short form, and a longer string checks its
        /// own: the buffer grows at every byte of the run in turn, for fields, properties and a struct.
        /// </summary>
        [TestMethod]
        public void RunPreservesBytesWhereverTheBufferGrows()
        {
            GrowAtEveryByte((id, first, second) => new FlatShortTexts { Id = id, First = first, Second = second });
            GrowAtEveryByte((id, first, second) =>
                new FlatShortProps { Id = id, First = first, Second = second, At = ~id });
            GrowAtEveryByte((id, first, second) =>
                new FlatShortPoint { Id = id, First = first, Second = second, At = ~id });
        }

        // The longest text the one room check of an element covers and longer ones, of two bytes a char, then of one.
        private static readonly string[] GrowingTexts =
        {
            null, "", new string('界', NinoStrings.ShortLength), new string('界', NinoStrings.ShortLength + 4),
            new string('x', NinoStrings.ShortLength), new string('x', NinoStrings.ShortLength * 2),
        };

        private static void GrowAtEveryByte<T>(Func<int, string, string, T> element)
        {
            Assert.IsTrue(HasFlat(Formatter<T>()));
            var values = new List<T>();
            foreach (string first in GrowingTexts)
            {
                foreach (string second in GrowingTexts)
                    values.Add(element(values.Count, first, second));
                values.Add(default);
            }

            const int start = 5;
            byte[] expected = Enumerable.Repeat((byte)0xA5, start).Concat(Each(values.ToArray())).ToArray();
            for (int capacity = start; capacity <= expected.Length + 1; capacity++)
            {
                var pool = new ExactPool();
                using var buffer = pool.Buffer = new NinoArrayBufferWriter(capacity, pool);
                buffer.GetSpan().Slice(0, start).Fill(0xA5);
                buffer.Advance(start);
                var writer = new Writer(buffer);
                NinoSerializer.Serialize(values, ref writer);
                writer.Flush();
                pool.AssertInside();
                Assert.IsTrue(buffer.WrittenSpan.SequenceEqual(expected), $"{typeof(T).Name}, capacity {capacity}");
            }
        }

        [TestMethod]
        public void PolymorphicFlatRunGrowsForALongText()
        {
            FlatOne value = new FlatOneDerived { Id = 37, Name = new string('界', 8192), Extra = 42 };
            FlatOne[] values = { value, null, value };
            byte[] expected = Each(values);
            // Captured from the polymorphic array writer at 62332b47.
            using var hash = SHA256.Create();
            Assert.AreEqual("22976698749B94F261E2ED8845629926552E0B244C4C97123F001620BF9505E4",
                Rt.ToHex(hash.ComputeHash(expected)));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values));

            var decoded = NinoDeserializer.Deserialize<FlatOne[]>(expected);
            Assert.IsTrue(Same(value, decoded[0]));
            Assert.IsNull(decoded[1]);
            Assert.IsTrue(Same(value, decoded[2]));
        }

        /// <summary>The longest size of a text, with the room behind it, may pass an int's range: refused before the
        /// buffer or a byte of it changes.</summary>
        [TestMethod]
        [DataRow(int.MinValue)]
        [DataRow(-1)]
        public void AWindowPastAnIntsRangeIsRefused(int size)
        {
            using var buffer = new NinoArrayBufferWriter(16);
            byte[] first = buffer.Buffer;
            Assert.ThrowsExactly<OverflowException>(() =>
            {
                var writer = new Writer(buffer);
                new NinoWriteCursor(ref writer).Grow(sizeof(int), size, ref writer);
            });
            Assert.AreSame(first, buffer.Buffer);
            Assert.AreEqual(0, buffer.WrittenCount);
        }

        [TestMethod]
        public void GrowingStringPropertyIsLoadedOnce()
        {
            Assert.IsTrue(HasFlat(Formatter<GrowingFlatClass>()));

            // A write sizes the text it writes, so there is no second string: the first one's bytes, and none after
            // them.
            using var one = new NinoArrayBufferWriter();
            var writer = new Writer(one);
            writer.Write(NinoWire.NotNull);
            writer.Write((string)null);
            for (int i = 0; i < 4; i++)
                writer.Write(0L);
            writer.Flush();
            byte[] first = one.WrittenSpan.ToArray();
            AssertFirstLoads(new GrowingFlatClass(), first);

            foreach (int count in new[] { 1, 2, 20 })
            {
                var values = new GrowingFlatClass[count];
                using var buffer = new NinoArrayBufferWriter();
                writer = new Writer(buffer);
                writer.WriteLength(count);
                for (int i = 0; i < count; i++)
                {
                    values[i] = new GrowingFlatClass();
                    writer.WriteUnmanagedRaw<byte>(first);
                }

                writer.Flush();
                AssertFirstLoads(values, buffer.WrittenSpan.ToArray());
                foreach (var value in values)
                    value.Name = null;
                AssertFirstLoads(new List<GrowingFlatClass>(values), buffer.WrittenSpan.ToArray());
            }
        }

        // A generic call writes through the type's generated formatter, as its own assembly does; one from here writes
        // a run of one as the single value it is.
        private static void AssertFirstLoads<T>(T values, byte[] expected)
        {
            using var buffer = new NinoArrayBufferWriter(128);
            var writer = new Writer(buffer);
            NinoSerializer.Serialize(values, ref writer);
            writer.Flush();
            CollectionAssert.AreEqual(expected, buffer.WrittenSpan.ToArray());
        }

        [TestMethod]
        public void GrowingUtf8PropertyThrowsForFlatStructRun()
        {
            Assert.IsTrue(HasFlat(Formatter<GrowingFlatStruct>()));

            // Flat struct runs switch to the chain at 16 elements. A run may write each value through a path that loads
            // it once, or bound it by the writer's free space: it either rejects the value or writes it within bounds.
            AssertBoundedWrite(new GrowingFlatStruct[16]);
        }

        [TestMethod]
        [DoNotParallelize] // Forces process-wide compacting collections.
        public void ASetsRunEndsAtItsLastEntryWhileTheHeapMoves()
        {
            Assert.IsTrue(HasFlat(Formatter<WatchedFlatStruct>()));

            // As many values as the set has entries, a prime. Its values lie behind the hash code and the next index, so
            // the address one entry after the last value is the next object's: here one that stays where it is, while
            // the entries move into the room before them.
            const int count = 17;
            var values = Enumerable.Range(0, count)
                .Select(i => new WatchedFlatStruct { Name = "name " + i, Id = i }).ToArray();
            byte[] expected = NinoSerializer.Serialize(values);
            foreach (int moved in new[] { 1, 9, count })
            {
                GC.KeepAlive(new byte[1024]);
                var set = new HashSet<WatchedFlatStruct>(count);
                var next = GCHandle.Alloc(new byte[64], GCHandleType.Pinned);
                int loads = 0;
                try
                {
                    set.UnionWith(values);
                    WatchedFlatStruct.Loading = () =>
                    {
                        Assert.IsLessThanOrEqualTo(count, ++loads, "The run went past its last entry.");
                        if (loads == moved)
                            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    };
                    CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(set));
                }
                finally
                {
                    WatchedFlatStruct.Loading = null;
                    next.Free();
                }
            }
        }

        private static void AssertBoundedWrite<T>(T value)
        {
            const byte canary = 0xA5;
            const int marker = 0x12345678;
            using var buffer = new NinoArrayBufferWriter(128);
            buffer.GetSpan().Fill(canary);
            var writer = new Writer(buffer);
            writer.Write(marker);
            int start = writer.Position;

            try
            {
                NinoSerializer.Serialize(value, ref writer);
                int written = writer.Position;
                writer.Write(marker);
                writer.Flush();
                Assert.AreEqual(marker, NinoDeserializer.Deserialize<int>(buffer.WrittenSpan.Slice(written)));
                return;
            }
            catch (InvalidOperationException e)
            {
                StringAssert.Contains(e.Message, "member changed during serialization");
            }

            // A failed string can leave the collection or class header, but must not write any of its own bytes.
            // The prefix covers the count and the class presence byte, where present.
            foreach (byte tail in buffer.GetSpan().Slice(start + sizeof(int) + 1))
                Assert.AreEqual(canary, tail);
            int following = writer.Position;
            writer.Write(marker);
            writer.Flush();
            Assert.AreEqual(marker, NinoDeserializer.Deserialize<int>(buffer.WrittenSpan.Slice(0, start)));
            Assert.AreEqual(marker, NinoDeserializer.Deserialize<int>(buffer.WrittenSpan.Slice(following)));
        }
    }
}
