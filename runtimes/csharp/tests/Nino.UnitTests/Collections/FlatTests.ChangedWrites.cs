using System;
using System.Collections.Generic;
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
        public void ShortRecordRunPreservesBytesAcrossGrowthAndLongStrings()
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
            NinoDispatch.WriteRun<FlatBodySizeProbe, ProbeCases>(NinoRun.Of<FlatBodySizeProbe>(run),
                ref writer, entries: false);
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

        private readonly struct ProbeCases : INinoSubtypeCases<FlatBodySizeProbe>
        {
            public bool TryWrite(FlatBodySizeProbe value, ref NinoWriteCursor cursor, ref Writer writer)
            {
                NinoFlat<ProbeLayout, ProbeBody>.WriteDispatchBody(value, value.Id, ref cursor, ref writer);
                return true;
            }

            public bool TryRead(int id, ref Reader reader, ref FlatBodySizeProbe value, bool prefixChecked) =>
                throw new NotSupportedException();
        }

        private readonly struct ProbeLayout : INinoFlatLayout
        {
            public object Create() => throw new NotSupportedException();
            public bool IsExact(object value) => value is FlatBodySizeProbe;
            public int TypeId => throw new NotSupportedException();
        }

        private readonly struct ProbeBody : INinoItem
        {
            public int RequiredWriteSpace => 0;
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
        }

        [TestMethod]
        public void GrowingStringPropertyThrowsForSingleValueAndClassRuns()
        {
            Assert.IsTrue(HasFlat(Formatter<GrowingFlatClass>()));

            // The second string fits the full reservation but cannot fit beside the four longs after it.
            AssertBoundedWrite(new GrowingFlatClass());
            AssertBoundedWrite(new[] { new GrowingFlatClass() });
            AssertBoundedWrite(new List<GrowingFlatClass> { new() });
        }

        [TestMethod]
        public void GrowingUtf8PropertyThrowsForFlatStructRun()
        {
            Assert.IsTrue(HasFlat(Formatter<GrowingFlatStruct>()));

            // Flat struct runs switch to the chain at 16 elements. A run may write each value through a path that loads it
            // once, or bound it by the writer's free space: it either rejects the value or writes it within bounds.
            AssertBoundedWrite(new GrowingFlatStruct[16], mayFit: true);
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
