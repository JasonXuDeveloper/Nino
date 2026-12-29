using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.UnitTests.Subset.FieldBlocks;

namespace Nino.UnitTests
{
    /// <summary>
    /// Raw class bodies copied in blocks where the runtime lays fields out as the body does (<c>NinoBlockAt</c>), and
    /// written field by field where it does not: the bytes are the same either way.
    /// </summary>
    [TestClass]
    public class FieldBlockTests
    {
        private static byte[] Concat(params byte[][] parts)
        {
            var all = new List<byte>();
            foreach (var part in parts)
                all.AddRange(part);
            return all.ToArray();
        }

        [TestMethod]
        public void FieldsInOrderAreCopiedAsOneBlock()
        {
            var value = new FieldBlockInOrder { A = 0x01020304, B = 1.5f, C = -2 };
            var bytes = NinoSerializer.Serialize(value);

            CollectionAssert.AreEqual(Concat(new byte[] { 1 }, BitConverter.GetBytes(value.A),
                BitConverter.GetBytes(value.B), BitConverter.GetBytes(value.C)), bytes);
            if (Type.GetType("Mono.Runtime") == null)
            {
                Assert.IsTrue(FlatTests.Checked<FieldBlockInOrder>("Write"));
                Assert.IsTrue(FlatTests.Checked<FieldBlockInOrder>("Read"));
            }
            var read = NinoDeserializer.Deserialize<FieldBlockInOrder>(bytes);
            Assert.AreEqual((value.A, value.B, value.C), (read.A, read.B, read.C));
        }

        [TestMethod]
        public void ReorderedFieldsAreWrittenInTheirBlocks()
        {
            var value = new FieldBlockReordered { A = 7, B = 0x0102030405060708, C = 9 };
            var bytes = NinoSerializer.Serialize(value);

            CollectionAssert.AreEqual(Concat(new byte[] { 1, value.A }, BitConverter.GetBytes(value.B),
                BitConverter.GetBytes(value.C)), bytes);
            if (Environment.Is64BitProcess && Type.GetType("Mono.Runtime") == null)
            {
                Assert.IsTrue(FlatTests.Checked<FieldBlockReordered>("Write"));
                Assert.IsTrue(FlatTests.Checked<FieldBlockReordered>("Read"));
            }

            var read = NinoDeserializer.Deserialize<FieldBlockReordered>(bytes);
            Assert.AreEqual((value.A, value.B, value.C), (read.A, read.B, read.C));
        }

        [TestMethod]
        public void FieldsThatNowhereAdjoinAreWrittenOneByOne()
        {
            var value = new FieldBlockAscending { A = 7, B = -8, C = 9, D = 0x0102030405060708 };
            var bytes = NinoSerializer.Serialize(value);

            CollectionAssert.AreEqual(Concat(new byte[] { 1, value.A }, BitConverter.GetBytes(value.B),
                BitConverter.GetBytes(value.C), BitConverter.GetBytes(value.D)), bytes);
            Assert.IsFalse(FlatTests.Checked<FieldBlockAscending>("Write"));
            Assert.IsFalse(FlatTests.Checked<FieldBlockAscending>("Read"));
            var read = NinoDeserializer.Deserialize<FieldBlockAscending>(bytes);
            Assert.AreEqual((value.A, value.B, value.C, value.D), (read.A, read.B, read.C, read.D));
        }

        /// <summary>Every size of block, each at the odd offset a presence byte gives it and behind a type
        /// id.</summary>
        [TestMethod]
        public void BlocksOfEverySizeKeepTheirBytes()
        {
            BlockKeepsItsBytes<FieldBlock20>(20);
            BlockKeepsItsBytes<FieldBlock24>(24);
            BlockKeepsItsBytes<FieldBlock28>(28);
            BlockKeepsItsBytes<FieldBlock32>(32);
            BlockKeepsItsBytes<FieldBlock36>(36);
            BlockKeepsItsBytes<FieldBlock44>(44);
            BlockKeepsItsBytes<FieldBlock48>(48);
            BlockKeepsItsBytes<FieldBlock52>(52);
            BlockKeepsItsBytes<FieldBlock64>(64);
            BlockKeepsItsBytes<FieldBlock68>(68);
        }

        private static void BlockKeepsItsBytes<T>(int size) where T : FieldBlockSized, new()
        {
            var fields = typeof(T).GetFields();
            Array.Sort(fields, static (a, b) => a.MetadataToken.CompareTo(b.MetadataToken));
            Assert.AreEqual(size, fields.Length * sizeof(int));
            var values = new T[] { new T(), null, new T(), new T() };
            var own = new List<byte>();
            var based = new List<byte>();
            int next = 0x01020304;
            foreach (var value in values)
            {
                var body = new List<byte>();
                foreach (var field in value == null ? Array.Empty<System.Reflection.FieldInfo>() : fields)
                {
                    field.SetValue(value, next);
                    body.AddRange(BitConverter.GetBytes(next));
                    next = next * 31 + 7;
                }

                own.Add(value == null ? (byte)0 : (byte)1);
                own.AddRange(body);
                if (value != null)
                    Assert.AreEqual(sizeof(int) + size, NinoSerializer.Serialize<FieldBlockSized>(value).Length);
                based.AddRange(value == null
                    ? BitConverter.GetBytes(0)
                    : NinoSerializer.Serialize<FieldBlockSized>(value)[..sizeof(int)]);
                based.AddRange(body);
            }

            byte[] bytes = NinoSerializer.Serialize(values);
            CollectionAssert.AreEqual(own, new List<byte>(bytes[^own.Count..]), typeof(T).Name);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<T[]>(bytes)));

            bytes = NinoSerializer.Serialize<FieldBlockSized[]>(values);
            CollectionAssert.AreEqual(based, new List<byte>(bytes[^based.Count..]), typeof(T).Name);
            CollectionAssert.AreEqual(bytes,
                NinoSerializer.Serialize(NinoDeserializer.Deserialize<FieldBlockSized[]>(bytes)));
        }

        [TestMethod]
        public void PaddedValuesAreNotCopiedAsTheyLie()
        {
            var value = new FieldBlockHoldsPadded { Id = 5, Value = new FieldBlockPadded { A = 3, B = 4 } };
            var bytes = NinoSerializer.Serialize(value);

            CollectionAssert.AreEqual(Concat(new byte[] { 1 }, BitConverter.GetBytes(5), new byte[] { 3, 0, 0, 0 },
                BitConverter.GetBytes(4)), bytes);
            Assert.IsFalse(FlatTests.Checked<FieldBlockHoldsPadded>("Write"));
        }

        [TestMethod]
        public void SubtypeBodiesIncludeTheBaseFields()
        {
            FieldBlockBase value = new FieldBlockDerived { Id = 11, X = 12, Y = 2.5f };
            var bytes = NinoSerializer.Serialize(value);

            var read = (FieldBlockDerived)NinoDeserializer.Deserialize<FieldBlockBase>(bytes);
            Assert.AreEqual((11, 12, 2.5f), (read.Id, read.X, read.Y));
            Assert.AreEqual(4 + 12, bytes.Length);
            CollectionAssert.AreEqual(Concat(BitConverter.GetBytes(11), BitConverter.GetBytes(12),
                BitConverter.GetBytes(2.5f)), bytes[4..]);
            if (Type.GetType("Mono.Runtime") == null)
                Assert.IsTrue(FlatTests.Checked<FieldBlockDerived>("Write"));
        }

        [TestMethod]
        public void NestedBodyMatchesDirectBody()
        {
            var value = new FieldBlockInOrder { A = 1, B = 2.5f, C = 3 };
            var outer = new FieldBlockOuter { Value = value, Tail = 4 };
            CollectionAssert.AreEqual(Concat(new byte[] { 1 }, NinoSerializer.Serialize(value),
                BitConverter.GetBytes(outer.Tail)), NinoSerializer.Serialize(outer));

            var read = NinoDeserializer.Deserialize<FieldBlockOuter[]>(NinoSerializer.Serialize(new[] { outer }))[0];
            Assert.AreEqual((1, 2.5f, 3, 4), (read.Value.A, read.Value.B, read.Value.C, read.Tail));
        }

        [TestMethod]
        public void BlockReadChecksBoolBytes()
        {
            var bytes = NinoSerializer.Serialize(new FieldBlockWithBool { A = 7, B = true });
            CollectionAssert.AreEqual(Concat(new byte[] { 1 }, BitConverter.GetBytes(7), new byte[] { 1 }), bytes);
            bytes[^1] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FieldBlockWithBool>(bytes));
        }

        [TestMethod]
        public void BlockReadsFillAnExistingInstance()
        {
            var bytes = NinoSerializer.Serialize(new FieldBlockInOrder { A = 1, B = 2.5f, C = 3 });
            var target = new FieldBlockInOrder { A = 9, B = 9, C = 9 };
            var same = target;

            NinoDeserializer.Deserialize(bytes, ref target);

            Assert.AreSame(same, target);
            Assert.AreEqual((1, 2.5f, 3), (target.A, target.B, target.C));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<FieldBlockInOrder>(bytes[..^1]));
        }
    }
}
