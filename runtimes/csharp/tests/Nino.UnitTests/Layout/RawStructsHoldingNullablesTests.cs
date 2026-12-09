using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
using Nino.Core.Internal;
#endif
using Nino.UnitTests.Subset.RawNullables;

namespace Nino.UnitTests
{
    /// <summary>
    /// An unmanaged <c>[NinoType]</c> struct is written as its memory, also when it holds <c>T?</c> or
    /// <c>NinoNullable&lt;T&gt;</c> fields (spec 5.1): each <c>T?</c> where it lies, a flag, padding and the value,
    /// with padding and absent values cleared; one copy alone, in arrays and in any collection. A struct that is not
    /// raw for another reason keeps its members one by one, a <c>T?</c> a presence byte and the value.
    /// </summary>
    [TestClass]
    public class RawStructsHoldingNullablesTests
    {
        private static string Layout(Type type) => typeof(RawHoldsNullables).Assembly
            .GetCustomAttributes<NinoTypeLayoutAttribute>().Single(a => a.Type == type).ToString();

        [TestMethod]
        public void TheirBytesAreTheirMemory()
        {
            var value = new RawHoldsNullables { Id = 1, Total = null, Score = 2.0 };
            CollectionAssert.AreEqual(Rt.FromHex(
                "01000000 00000000" + // Id, padding to 8
                "0000000000000000 0000000000000000" + // Total: no flag, no value
                "0100000000000000 0000000000000040"), // Score: its flag, 2.0
                NinoSerializer.Serialize(value));
            Assert.AreEqual(value, NinoDeserializer.Deserialize<RawHoldsNullables>(NinoSerializer.Serialize(value)));
            StringAssert.Contains(Layout(typeof(RawHoldsNullables)), "raw=true");

            var nino = new RawHoldsNinoNullables { Id = 1, Total = 7, Price = default };
            Assert.AreEqual(8 + 16 + 32, NinoSerializer.Serialize(nino).Length);
            Assert.AreEqual(nino, NinoDeserializer.Deserialize<RawHoldsNinoNullables>(NinoSerializer.Serialize(nino)));
            StringAssert.Contains(Layout(typeof(RawHoldsNinoNullables)), "raw=true");

            var nested = new RawHoldsNested { Tag = 3, Inner = new RawHoldsNullables { Id = 5, Total = 6 } };
            Assert.AreEqual(8 + 8 + 40, NinoSerializer.Serialize(nested).Length);
            Assert.AreEqual(nested, NinoDeserializer.Deserialize<RawHoldsNested>(NinoSerializer.Serialize(nested)));
            Assert.AreEqual(default(RawHoldsNested),
                NinoDeserializer.Deserialize<RawHoldsNested>(NinoSerializer.Serialize(default(RawHoldsNested))));
        }

        [TestMethod]
        public void RunsClearWhatTheMemoryHeld()
        {
            foreach (int count in new[] { 1, 2, 7, 64, 1000 })
            {
                var values = new RawHoldsNullables[count];
                var memory = MemoryMarshal.AsBytes(values.AsSpan());
                var expected = new List<byte>(BitConverter.GetBytes(count));
                for (int i = 0; i < count; i++)
                {
                    var clean = new RawHoldsNullables
                    {
                        Id = i, Total = i % 5 == 0 ? null : i * 3L, Score = i % 3 == 0 ? null : i + 0.5,
                    };
                    expected.AddRange(NinoSerializer.Serialize(clean));
                    // Old bytes everywhere, then the fields: the padding and the absent values keep them.
                    var element = memory.Slice(i * 40, 40);
                    element.Fill(0xD7);
                    values[i].Id = clean.Id;
                    if (clean.Total.HasValue)
                        values[i].Total = clean.Total;
                    else
                        element[8] = 0;
                    if (clean.Score.HasValue)
                        values[i].Score = clean.Score;
                    else
                        element[24] = 0;
                }

                byte[] bytes = NinoSerializer.Serialize(values);
                CollectionAssert.AreEqual(expected.ToArray(), bytes, count.ToString());
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(new Queue<RawHoldsNullables>(values)), "Queue");
                var read = NinoDeserializer.Deserialize<RawHoldsNullables[]>(bytes);
                Assert.AreEqual(count, read.Length);
                for (int i = 0; i < count; i++)
                    Assert.IsTrue(read[i].Id == i && read[i].Total == (i % 5 == 0 ? null : i * 3L) &&
                                  read[i].Score == (i % 3 == 0 ? null : i + 0.5));
            }
        }

#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        [TestMethod]
        public void RawNullableWordCopyMatchesScalarReference()
        {
            CheckWordCopy<RawHoldsNullables>();
            CheckWordCopy<ByteAndNullableInt>();
            CheckWordCopy<TwoNullableShortsAndLong>();
            CheckWordCopy<ThreeNullableInts>();
            CheckWordCopy<NullableDoubleFirst>();
            CheckWordCopy<NullableIntAndShort>();
            CheckWordCopy<NullableShorts>();
            CheckWordCopy<FourNullableLongs>();
            CheckWordCopy<NestedNullable>(hasPlan: false);
            CheckWordCopy<FourNullableBytes>(hasPlan: false);
            CheckWordCopy<FiveNullableLongs>(hasPlan: false);

            CheckWordCopy<IntAndTwoLongs>(paddingOnly: true);
            CheckWordCopy<ByteAndInt>(paddingOnly: true);
            CheckWordCopy<RawNullableNino>(paddingOnly: true);
            CheckWordCopy<ShortIntAndByte>(paddingOnly: true);
            CheckWordCopy<Padded72>(hasPlan: false, paddingOnly: true);
            CheckWordCopy<long>(hasPlan: false);
        }

        private static void CheckWordCopy<T>(bool hasPlan = true, bool paddingOnly = false) where T : unmanaged
        {
            var info = NinoLayout<T>.Info;
            int[] absent = info.Absent;
            int size = Unsafe.SizeOf<T>();
            if (!info.Canonical && IntPtr.Size == 4)
            {
                Assert.IsFalse(NinoLayout<T>.HasWordCopyPlan, typeof(T).Name);
                return;
            }
            Assert.IsTrue(info.Canonical, typeof(T).Name);
            if (paddingOnly)
            {
                Assert.IsNotNull(info.Mask, typeof(T).Name);
                Assert.IsNull(absent, typeof(T).Name);
            }
            Assert.AreEqual(hasPlan, NinoLayout<T>.HasWordCopyPlan, typeof(T).Name);
            foreach (int count in Enumerable.Range(0, 71).Append(1000))
            {
                // The offsets deliberately leave the source and destination unaligned. Compare the guard bytes too.
                byte[] source = new byte[3 + size * count + 8];
                byte[] expected = new byte[5 + size * count + 8];
                expected.AsSpan().Fill(0xDA);
                byte[] actual = (byte[])expected.Clone();
                byte[] dispatched = (byte[])expected.Clone();
                for (int i = 0; i < count; i++)
                {
                    ref byte from = ref source[3 + i * size];
                    ref byte to = ref expected[5 + i * size];
                    for (int offset = 0; offset < size; offset++)
                        Unsafe.Add(ref from, offset) = (byte)(1 + (i * 53 + offset * 11) % 255);
                    for (int slot = 0; absent != null && slot < absent.Length; slot += 3)
                    {
                        // Vary the flags independently, including nonzero bytes with just the high bit set.
                        int pattern = i >> (slot / 3 % 4);
                        Unsafe.Add(ref from, absent[slot]) = (pattern & 3) switch
                        {
                            0 => 0,
                            1 => 1,
                            2 => 0x80,
                            _ => 0xFF,
                        };
                    }

                    Unsafe.CopyBlockUnaligned(ref to, ref from, (uint)size);
                    if (info.Mask != null)
                        for (int offset = 0; offset < size; offset++)
                            Unsafe.Add(ref to, offset) &= info.Mask[offset];
                    if (absent != null)
                        NinoLayout.ClearAbsent(absent, ref to);
                }

                string shape = $"{typeof(T).Name}[{count}]";
                if (hasPlan)
                {
                    NinoLayout<T>.CopyWordsToWire(ref actual[5], ref source[3], count);
                    CollectionAssert.AreEqual(expected, actual, shape);
                }
                NinoLayout<T>.CopyToWire(ref dispatched[5], ref source[3], count);
                CollectionAssert.AreEqual(expected, dispatched, shape);
            }
        }

        public struct ByteAndNullableInt { public byte Tag; public int? Value; }
        public struct TwoNullableShortsAndLong { public short? A, B; public long? C; }
        public struct ThreeNullableInts { public int? A, B, C; }
        public struct NullableDoubleFirst { public double? Value; public byte Tag; }
        public struct NullableIntAndShort { public int? A; public short? B; }
        public struct NullableShorts { public short? A; }
        public struct FourNullableLongs { public long? A, B, C, D; }
        public struct NestedNullable { public NullableIntAndShort? Value; }
        public struct FourNullableBytes { public byte? A, B, C, D; }
        public struct FiveNullableLongs { public long? A, B, C, D, E; }
        public struct IntAndTwoLongs { public int Id; public long A, B; }
        public struct ByteAndInt { public byte Tag; public int Value; }
        public struct RawNullableNino { public int Id; public NinoNullable<long> Total; public NinoNullable<double> Score; }
        public struct ShortIntAndByte { public short A; public int B; public byte C; }

        [StructLayout(LayoutKind.Sequential, Size = 72)]
        public struct Padded72 { public byte Tag; public long Value; }
#endif

        [TestMethod]
        public void AStructThatIsNotRawKeepsItsMembers()
        {
            // An ignored field: the int, then the T? as a single value.
            CollectionAssert.AreEqual(Rt.FromHex("07000000 00"),
                NinoSerializer.Serialize(new MemberByMember { Id = 7, Skipped = 9 }));
            CollectionAssert.AreEqual(Rt.FromHex("07000000 01 0500000000000000"),
                NinoSerializer.Serialize(new MemberByMember { Id = 7, Total = 5 }));
            Assert.IsFalse(Layout(typeof(MemberByMember)).Contains("raw=true"));
        }
    }
}
