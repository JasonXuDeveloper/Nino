using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.UnitTests.Subset.Flat;

namespace Nino.UnitTests
{
    public partial class FlatTests
    {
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
