using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

namespace Nino.UnitTests
{
    /// <summary>Checks packed nullable values, collections, members and layout metadata.</summary>
    [TestClass]
    public class NinoNullableTests
    {
        public enum Tone : short { None, Low = 3, High = 7 }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct Cell
        {
            public int Row;
            public long Mark;
        }

        // Four padding bytes follow Row.
        public struct Pair
        {
            public int Row;
            public long Mark;
        }

        [NinoType(format: NinoFormat.VersionTolerant)]
        public struct ManagedValue
        {
            public int Id;
            public string Name;
        }

        [TestMethod]
        public void FreshManagedNullableReadsPresenceThenPayload()
        {
            var item = new ManagedValue { Id = 42, Name = "player" };
            var bytes = NinoSerializer.Serialize<ManagedValue?>(item);
            CollectionAssert.AreEqual(new byte[] { 1 }.Concat(NinoSerializer.Serialize(item)).ToArray(), bytes);
            Assert.AreEqual<ManagedValue?>(item, NinoDeserializer.Deserialize<ManagedValue?>(bytes));
            Assert.IsFalse(NinoDeserializer.Deserialize<ManagedValue?>(new byte[] { 0 }).HasValue);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ManagedValue?>(Array.Empty<byte>()));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ManagedValue?>(new byte[] { 1 }));

            bytes[0] = 2;
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ManagedValue?>(bytes));
        }

        [NinoType(format: NinoFormat.VersionTolerant)]
        public sealed class WithNullable
        {
            public long? Total;
            public Guid? Owner;
            public long?[] Totals;
            public List<int?> Counts;
            public decimal?[] Prices;
        }

        [NinoType(format: NinoFormat.VersionTolerant)]
        public sealed class WithNinoNullable
        {
            public NinoNullable<long> Total;
            public NinoNullable<Guid> Owner;
            public NinoNullable<long>[] Totals;
            public List<NinoNullable<int>> Counts;
            public NinoNullable<decimal>[] Prices;
        }

        // Every fifth null, as the benchmarks; lengths around the vector widths and steps of the block paths.
        private static readonly int[] Lengths = { 0, 1, 2, 3, 7, 8, 9, 16, 31, 33, 64, 129, 1000 };

        private static T? Nth<T>(int i, Func<int, T> make) where T : unmanaged => i % 5 == 0 ? null : make(i);

        /// <summary>The bytes an array is expected to be: its length, then each presence byte and value.</summary>
        private static byte[] Memory<T>(NinoNullable<T>[] values) where T : unmanaged
        {
            var bytes = new byte[4 + values.Length * (1 + Unsafe.SizeOf<T>())];
            BitConverter.TryWriteBytes(bytes, values.Length);
            MemoryMarshal.AsBytes(values.AsSpan()).CopyTo(bytes.AsSpan(4));
            return bytes;
        }

        private static void WritesItsMemory<T>(Func<int, T> make) where T : unmanaged
        {
            foreach (int length in Lengths)
            {
                var nullables = Enumerable.Range(0, length).Select(i => Nth(i, make)).ToArray();
                var ninos = nullables.Select(v => (NinoNullable<T>)v).ToArray();
                string what = $"{typeof(T).Name}[{length}]";

                byte[] bytes = NinoSerializer.Serialize(ninos);
                CollectionAssert.AreEqual(Memory(ninos), bytes, what);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(new List<NinoNullable<T>>(ninos)), "List " + what);
                CollectionAssert.AreEqual(ninos, NinoDeserializer.Deserialize<NinoNullable<T>[]>(bytes), what);
                CollectionAssert.AreEqual(ninos, NinoDeserializer.Deserialize<List<NinoNullable<T>>>(bytes), "List " + what);
                CollectionAssert.AreEqual(ninos, NinoDeserializer.Deserialize<Queue<NinoNullable<T>>>(
                    NinoSerializer.Serialize(new Queue<NinoNullable<T>>(ninos))).ToArray(), "Queue " + what);

                // Into existing arrays and lists, longer, shorter or of the same length.
                var into = Enumerable.Repeat((NinoNullable<T>)make(77), length + (length & 1)).ToArray();
                NinoDeserializer.Deserialize(bytes, ref into);
                CollectionAssert.AreEqual(ninos, into, "into " + what);
                var intoList = new List<NinoNullable<T>> { make(5), default };
                NinoDeserializer.Deserialize(bytes, ref intoList);
                CollectionAssert.AreEqual(ninos, intoList, "into List " + what);
            }

            foreach (NinoNullable<T> single in new[] { (T?)null, make(3) })
            {
                byte[] bytes = NinoSerializer.Serialize(single);
                CollectionAssert.AreEqual(Memory(new[] { single }).AsSpan(4).ToArray(), bytes);
                Assert.AreEqual(single, NinoDeserializer.Deserialize<NinoNullable<T>>(bytes));
            }
        }

        [TestMethod]
        public void WritesItsMemoryAndReadsIt()
        {
            WritesItsMemory(i => i * 10_000_000_000L - 3);
            WritesItsMemory(i => i * 7 + 1);
            WritesItsMemory(i => i + 0.5);
            WritesItsMemory(i => new DateTime(2024, 1, 1).AddMinutes(i));
            WritesItsMemory(i => i % 2 == 0 ? Tone.Low : Tone.High);
            WritesItsMemory(i => (byte)(i + 1));
            WritesItsMemory(i => i % 3 == 0);
            WritesItsMemory(i => new Guid(i + 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11));
            WritesItsMemory(i => i + 0.25m);
            WritesItsMemory(i => new Cell { Row = i, Mark = -i });
            Assert.AreEqual(4 + 3 * 17, NinoSerializer.Serialize(new NinoNullable<decimal>[3]).Length);
            Assert.AreEqual(4 + 3 * 24, NinoSerializer.Serialize(new decimal?[3]).Length);
        }

        [TestMethod]
        public void PaddingInsideTheValueIsCleared()
        {
            // Pair has four bytes of padding after Row: the wire clears them, within the value.
            var values = Enumerable.Range(0, 9).Select(i => (NinoNullable<Pair>)Nth(i, n => new Pair { Row = n, Mark = -n }))
                .ToArray();
            MemoryMarshal.AsBytes(values.AsSpan()).Slice(1 + 4, 4).Fill(0xAB); // the first value's padding
            byte[] bytes = NinoSerializer.Serialize(values);
            Assert.AreEqual(4 + 9 * 17, bytes.Length);
            CollectionAssert.AreEqual(new byte[4], bytes.AsSpan(4 + 1 + 4, 4).ToArray());
            CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<NinoNullable<Pair>[]>(bytes));
        }

        [TestMethod]
        public void MembersWriteTheirMemory()
        {
            var nino = new WithNinoNullable
            {
                Total = -5, Owner = default, Totals = new NinoNullable<long>[] { 1, default, 3 },
                Counts = new List<NinoNullable<int>> { default, 2 }, Prices = new NinoNullable<decimal>[] { 1.5m, default },
            };
            var nullable = new WithNullable
            {
                Total = -5, Owner = null, Totals = new long?[] { 1, null, 3 }, Counts = new List<int?> { null, 2 },
                Prices = new decimal?[] { 1.5m, null },
            };
            byte[] bytes = NinoSerializer.Serialize(nino);
            // Total has the same size. Owner takes 16 more bytes, and each long, int and decimal slot is smaller.
            Assert.AreEqual(NinoSerializer.Serialize(nullable).Length + 16 - 3 * 7 - 2 * 3 - 2 * 7, bytes.Length);
            var read = NinoDeserializer.Deserialize<WithNinoNullable>(bytes);
            Assert.AreEqual(nino.Total, read.Total);
            Assert.IsFalse(read.Owner.HasValue);
            CollectionAssert.AreEqual(nino.Totals, read.Totals);
            CollectionAssert.AreEqual(nino.Counts, read.Counts);
            CollectionAssert.AreEqual(nino.Prices, read.Prices);
        }

        [TestMethod]
        public void PublishedLayoutsSayPresenceAndValue()
        {
            string[] Encodings(Type type) => typeof(NinoNullableTests).Assembly
                .GetCustomAttributes<NinoTypeLayoutAttribute>().Single(a => a.Type == type).Members.Split(';')
                .Select(m => m.Substring(m.IndexOf(':', m.IndexOf(':') + 1) + 1)).ToArray();

            var nino = Encodings(typeof(WithNinoNullable));
            Assert.AreEqual("raw(9){hasValue:bool@0:raw(1),value:long@1:raw(8)}", nino[0]);
            Assert.AreEqual("raw(17){hasValue:bool@0:raw(1),value:System.Guid@1:raw(16)}", nino[1]);
            Assert.AreEqual("seq(raw(9){hasValue:bool@0:raw(1),value:long@1:raw(8)})", nino[2]);
            Assert.AreEqual("seq(raw(5){hasValue:bool@0:raw(1),value:int@1:raw(4)})", nino[3]);
            Assert.AreEqual("seq(raw(17){hasValue:bool@0:raw(1),value:decimal@1:raw(16)})", nino[4]);
        }

        [TestMethod]
        public void BehavesAsNullable()
        {
            NinoNullable<int> none = default;
            NinoNullable<int> seven = 7;
            Assert.IsFalse(none.HasValue);
            Assert.IsTrue(seven.HasValue);
            Assert.AreEqual(7, seven.Value);
            Assert.AreEqual(0, none.GetValueOrDefault());
            Assert.AreEqual(9, none.GetValueOrDefault(9));
            Assert.ThrowsExactly<InvalidOperationException>(() => _ = none.Value);
            Assert.IsNull(none.ToNullable());
            Assert.AreEqual(7, (int?)seven);
            Assert.AreEqual(seven, (NinoNullable<int>)(int?)7);
            Assert.AreEqual(none, (NinoNullable<int>)(int?)null);
            Assert.IsTrue(seven == new NinoNullable<int>(7) && none != seven);
            Assert.IsTrue(seven.Equals((object)7) && none.Equals(null));
            Assert.AreEqual(7.GetHashCode(), seven.GetHashCode());
            Assert.AreEqual("7", seven.ToString());
            Assert.AreEqual("", none.ToString());
            Assert.AreEqual(9, Unsafe.SizeOf<NinoNullable<long>>());
            Assert.AreEqual(5, Unsafe.SizeOf<NinoNullable<int>>());
        }

        [TestMethod]
        public void AccessorsReadPackedValues()
        {
            CheckAccessors(123456789012345L);
            CheckAccessors(123.25);
            CheckAccessors(123.25m);
            CheckAccessors(new DateTime(638000000000000000, DateTimeKind.Utc));
        }

        private static void CheckAccessors<T>(T expected) where T : unmanaged
        {
            int size = Unsafe.SizeOf<NinoNullable<T>>();
            Span<long> aligned = stackalloc long[4];
            var bytes = MemoryMarshal.AsBytes(aligned);
            ref byte first = ref MemoryMarshal.GetReference(bytes);
            ref var packed = ref Unsafe.As<byte, NinoNullable<T>>(ref first);

            bytes.Fill(0xAB);
            packed = new NinoNullable<T>(expected);
            Assert.AreEqual(size, 1 + Unsafe.SizeOf<T>());
            Assert.IsTrue(packed.HasValue);
            Assert.AreEqual(expected, packed.Value);
            Assert.AreEqual(expected, (T)packed);
            Assert.AreEqual(expected, packed.GetValueOrDefault());
            Assert.AreEqual(expected, packed.GetValueOrDefault(default));
            Assert.AreEqual<T?>(expected, packed.ToNullable());
            Assert.AreEqual<T?>(expected, (T?)packed);
            Assert.IsTrue(packed.Equals((NinoNullable<T>)(T?)expected));
            Assert.IsTrue(packed.Equals((object)expected));
            Assert.AreEqual(expected.GetHashCode(), packed.GetHashCode());
            Assert.AreEqual(expected.ToString(), packed.ToString());
            Assert.AreEqual((byte)0xAB, bytes[size]);

            foreach (var absent in new[] { default, new NinoNullable<T>(), (NinoNullable<T>)(T?)null })
            {
                bytes.Fill(0xAB);
                packed = absent;
                CollectionAssert.AreEqual(new byte[size], bytes[..size].ToArray());
                Assert.IsFalse(packed.HasValue);
                Assert.AreEqual(default, packed.GetValueOrDefault());
                Assert.AreEqual(expected, packed.GetValueOrDefault(expected));
                Assert.IsNull(packed.ToNullable());
                Assert.AreEqual((byte)0xAB, bytes[size]);
            }
        }

        [TestMethod]
        public void TruncatedDataThrows()
        {
            // Its values are checked in NinoSettings.Untrusted mode, as every raw struct's (UntrustedModeTests).
            byte[] bytes = NinoSerializer.Serialize(new NinoNullable<long>[] { 1, default, 3 });
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<NinoNullable<long>[]>(bytes.AsSpan(0, bytes.Length - 1)));
            Assert.ThrowsExactly<NinoDataException>(() =>
                NinoDeserializer.Deserialize<List<NinoNullable<long>>>(bytes.AsSpan(0, bytes.Length - 1)));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<NinoNullable<long>>(new byte[8]));
        }
    }
}
