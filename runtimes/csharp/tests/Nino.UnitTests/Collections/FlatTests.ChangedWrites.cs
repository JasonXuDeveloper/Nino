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
        [TestMethod]
        public void BoundedStringItemChecksTheCapturedValueBeforeWriting()
        {
            string text = new string('界', 16);
            byte[] buffer = new byte[64];
            Array.Fill(buffer, (byte)0xA5);
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                default(NinoUtf16Item.Bounded).WriteAt(ref buffer[0], 8, ref Unsafe.As<string, byte>(ref text)));
            for (int i = 0; i < buffer.Length; i++)
                Assert.AreEqual((byte)0xA5, buffer[i]);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("longer than the bytes a null slot reserves")]
        public void NullSlotThatGainsAValueAfterItsSizingIsRejectedBeforeWriting(string name)
        {
            Type body = Formatter<FlatPoint>();
            var item = (INinoItem)Activator.CreateInstance(
                typeof(NullableFormatter<,>).MakeGenericType(typeof(FlatPoint), body));
            FlatPoint? slot = null;
            int reserved = (int)item.MaxSize(ref Unsafe.As<FlatPoint?, byte>(ref slot));
            slot = new FlatPoint { Id = 37, Name = name };

            // What the null reserved, then every reservation without room for the value's fixed bytes after its flag.
            byte[] buffer = new byte[256];
            int required = ((INinoItem)Activator.CreateInstance(body)).RequiredWriteSpace;
            Assert.IsTrue(reserved <= required);
            for (int available = reserved; available <= required; available++)
            {
                Array.Fill(buffer, (byte)0xA5);
                int room = available;
                Assert.ThrowsExactly<InvalidOperationException>(() =>
                    item.WriteAt(ref buffer[0], room, ref Unsafe.As<FlatPoint?, byte>(ref slot)));
                foreach (byte untouched in buffer)
                    Assert.AreEqual((byte)0xA5, untouched);
            }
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
            null, "", new string('界', 16), new string('界', 20), "0123456789abcdef", "0123456789abcdefghijklmnopqrstuv",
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
        [DataRow(-1L)]
        [DataRow((long)int.MaxValue - sizeof(int) + 1)]
        public void PolymorphicFlatRunFallsBackWhenSizingCannotIncludeTheTypeId(long firstSize)
        {
            FlatOne value = new FlatOneDerived { Id = 37, Name = new string('界', 8192), Extra = 42 };
            FlatOne[] values = { value, null, value };
            byte[] expected = Each(values);
            // Captured from the polymorphic array writer at 62332b47.
            using var hash = SHA256.Create();
            Assert.AreEqual("22976698749B94F261E2ED8845629926552E0B244C4C97123F001620BF9505E4",
                Rt.ToHex(hash.ComputeHash(expected)));
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values));

            var encoded = NinoSerializer.Serialize(value);
            int id = NinoUnsafe.Read<int>(ref encoded[0]);
            var probe = new FlatBodySizeProbe(id, encoded.AsSpan(sizeof(int)).ToArray(), firstSize);
            FlatBodySizeProbe[] run = { probe, null, probe };
            using var buffer = new NinoArrayBufferWriter(1);
            var writer = new Writer(buffer);
            writer.WriteLength(run.Length);
            // Model a failed first sizing pass without allocating a multi-gigabyte string. The legacy
            // write re-observes the value, whose actual body is the long-string subtype above.
            var row = NinoRun.Of<FlatBodySizeProbe>(run);
            NinoDispatch.WriteRow<ProbeCases>(ref row.First, row.Count, row.Stride, ref writer);
            writer.Flush();

            CollectionAssert.AreEqual(expected, buffer.WrittenSpan.ToArray());
            var decoded = NinoDeserializer.Deserialize<FlatOne[]>(buffer.WrittenSpan);
            Assert.IsTrue(Same(value, decoded[0]));
            Assert.IsNull(decoded[1]);
            Assert.IsTrue(Same(value, decoded[2]));
        }

        private sealed class FlatBodySizeProbe
        {
            public FlatBodySizeProbe(int id, byte[] body, long firstSize)
            {
                Id = id;
                Body = body;
                NextSize = firstSize;
            }

            public int Id { get; }
            public byte[] Body { get; }
            public long NextSize { get; set; }
        }

        private readonly struct ProbeCases : INinoWriteCases
        {
            public bool TryWrite(object value, ref NinoWriteCursor cursor, ref Writer writer)
            {
                NinoFlat<ProbeLayout, ProbeBody>.WriteDispatchBody(value, ((FlatBodySizeProbe)value).Id, ref cursor,
                    ref writer);
                return true;
            }

            public void WriteOther(object value, ref Writer writer) => throw new NotSupportedException();
        }

        private readonly struct ProbeLayout : INinoFlatLayout
        {
            public object Create() => throw new NotSupportedException();
            public bool IsExact(object value) => value is FlatBodySizeProbe;
            public int TypeId => throw new NotSupportedException();
        }

        private readonly struct ProbeBody : INinoPart
        {
            public int RequiredWriteSpace => 0;
            public int FixedBytes => 0;
            public bool Leaves => false;

            public long MaxSize(ref byte item)
            {
                var probe = Unsafe.As<byte, FlatBodySizeProbe>(ref item);
                long size = probe.NextSize;
                probe.NextSize = probe.Body.Length;
                return size;
            }

            public int WriteAt(ref byte destination, int available, ref byte item)
            {
                var body = Unsafe.As<byte, FlatBodySizeProbe>(ref item).Body;
                body.AsSpan().CopyTo(MemoryMarshal.CreateSpan(ref destination, available));
                return body.Length;
            }

            public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
                throw new NotSupportedException();

            public bool UnsafeRead(scoped ref NinoReadCursor cursor, scoped ref byte item, bool fresh) =>
                throw new NotSupportedException();
        }

        [TestMethod]
        public void GrowingStringPropertyThrowsForSingleValueAndIsLoadedOnceInRuns()
        {
            Assert.IsTrue(HasFlat(Formatter<GrowingFlatClass>()));

            // The second string fits the full reservation but cannot fit beside the four longs after it.
            AssertBoundedWrite(new GrowingFlatClass());

            // A run sizes the text it writes, so there is no second string: the first one's bytes, and none after them.
            foreach (int count in new[] { 1, 2, 20 })
            {
                var values = new GrowingFlatClass[count];
                using var buffer = new NinoArrayBufferWriter();
                var writer = new Writer(buffer);
                writer.WriteLength(count);
                for (int i = 0; i < count; i++)
                {
                    values[i] = new GrowingFlatClass();
                    writer.Write(NinoWire.NotNull);
                    writer.Write((string)null);
                    for (int j = 0; j < 4; j++)
                        writer.Write(0L);
                }

                writer.Flush();
                AssertFirstLoads(values, buffer.WrittenSpan.ToArray());
                foreach (var value in values)
                    value.Name = null;
                AssertFirstLoads(new List<GrowingFlatClass>(values), buffer.WrittenSpan.ToArray());
            }
        }

        // A generic call writes through the elements' generated formatter, as their own assembly does; one from here
        // writes a run of one as the single value it is.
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

            // Flat struct runs switch to the chain at 16 elements. A run may write each value through a path that loads it
            // once, or bound it by the writer's free space: it either rejects the value or writes it within bounds.
            AssertBoundedWrite(new GrowingFlatStruct[16], mayFit: true);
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

        private static void AssertBoundedWrite<T>(T value, bool mayFit = false)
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
                if (mayFit)
                {
                    int written = writer.Position;
                    writer.Write(marker);
                    writer.Flush();
                    Assert.AreEqual(marker, NinoDeserializer.Deserialize<int>(buffer.WrittenSpan.Slice(written)));
                    return;
                }

                Assert.Fail("The changed member should have exceeded its reservation.");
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
