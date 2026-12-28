#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;

[assembly: NinoFormatter(typeof(Nino.UnitTests.RepeatedFieldTests.NamesFormatter))]

namespace Nino.UnitTests
{
    /// <summary>Structs whose one declared field stands for several elements: <c>[InlineArray]</c> and <c>fixed</c> buffers (#617).</summary>
    [TestClass]
    public partial class RepeatedFieldTests
    {
        [InlineArray(3)]
        public struct Three
        {
            private int _element;

            // C# 11 has no indexer for inline arrays.
            [UnscopedRef]
            private Span<int> Items => MemoryMarshal.CreateSpan(ref _element, 3);

            public static Three Of(params int[] items)
            {
                var value = new Three();
                items.CopyTo(value.Items);
                return value;
            }

            public override string ToString() => string.Join(",", Items.ToArray());
        }

        [NinoType]
        public struct HoldsInline
        {
            public byte Before;
            public Three Values;
            public int After;
        }

        /// <summary>No [NinoType]: written as its memory.</summary>
        public unsafe struct PlainFixed
        {
            public fixed int Values[3];
        }

        [NinoType]
        public struct HoldsPlainFixed
        {
            public PlainFixed Values;
            public int After;
        }

        [NinoType]
        public unsafe struct HoldsFixed
        {
            public fixed int Values[3];
            public int After;
        }

        [NinoType]
        public partial class Holder
        {
            public Three One;
            public Three[] Many;
            public Dictionary<int, Three> Map;
        }

        [TestMethod]
        public void InlineArraysKeepEveryElement()
        {
            var three = Three.Of(1, 2, 3);
            Assert.AreEqual("1,2,3", NinoDeserializer.Deserialize<Three>(NinoSerializer.Serialize(three)).ToString());

            var held = NinoDeserializer.Deserialize<HoldsInline>(
                NinoSerializer.Serialize(new HoldsInline { Before = 7, Values = three, After = 9 }));
            Assert.AreEqual("7 1,2,3 9", $"{held.Before} {held.Values} {held.After}");

            var holder = NinoDeserializer.Deserialize<Holder>(NinoSerializer.Serialize(new Holder
                { One = three, Many = new[] { three, Three.Of(4, 5, 6) }, Map = new() { [1] = Three.Of(7, 8, 9) } }));
            Assert.AreEqual("1,2,3 1,2,3 4,5,6 7,8,9", $"{holder.One} {holder.Many[0]} {holder.Many[1]} {holder.Map[1]}");
        }

        [TestMethod]
        public unsafe void FixedBuffersKeepEveryElement()
        {
            var value = new HoldsFixed { After = 9 };
            (value.Values[0], value.Values[1], value.Values[2]) = (1, 2, 3);
            var read = NinoDeserializer.Deserialize<HoldsFixed>(NinoSerializer.Serialize(value));
            Assert.AreEqual("1,2,3 9", $"{read.Values[0]},{read.Values[1]},{read.Values[2]} {read.After}");
        }

        [TestMethod]
        public unsafe void FixedBuffersOfPlainStructsKeepEveryElement()
        {
            var value = new HoldsPlainFixed { After = 9 };
            (value.Values.Values[0], value.Values.Values[1], value.Values.Values[2]) = (1, 2, 3);
            var read = NinoDeserializer.Deserialize<HoldsPlainFixed>(NinoSerializer.Serialize(value));
            Assert.AreEqual("1,2,3 9", $"{read.Values.Values[0]},{read.Values.Values[1]},{read.Values.Values[2]} {read.After}");
        }

        /// <summary>The elements one after the other, where a field of each would lie.</summary>
        [TestMethod]
        public unsafe void TheBytesAreEveryElement()
        {
            var three = Three.Of(1, 2, 3);
            const string elements = "01000000" + "02000000" + "03000000";
            Assert.AreEqual(elements, Hex(three));
            Assert.AreEqual("07000000" + elements + "09000000", Hex(new HoldsInline { Before = 7, Values = three, After = 9 }));
            Assert.AreEqual("01" + elements, Hex<Three?>(three));

            var plain = new HoldsPlainFixed { After = 9 };
            var held = new HoldsFixed { After = 9 };
            for (int i = 0; i < 3; i++)
                plain.Values.Values[i] = held.Values[i] = i + 1;
            Assert.AreEqual(elements + "09000000", Hex(plain));
            Assert.AreEqual(elements + "09000000", Hex(held));
        }

        private static string Hex<T>(T value) => Convert.ToHexString(NinoSerializer.Serialize(value));

#pragma warning disable CS0169, CS0649 // The fields are written and read as memory.
        [InlineArray(3)]
        private struct Three<T>
        {
            private T _item;
        }

        [InlineArray(3), StructLayout(LayoutKind.Auto)]
        private struct ThreeAuto<T>
        {
            private T _item;
        }

        /// <summary>What <see cref="Three{T}"/> stands for: a field for each element.</summary>
        private struct Fields<T>
        {
            public T A, B, C;
        }

        [InlineArray(1000)]
        private struct Thousand<T>
        {
            private T _item;
        }

        [InlineArray(10)]
        private struct Ten<T>
        {
            private T _item;
        }

        private struct Between<T>
        {
            public byte Before;
            public T Value;
            public byte After;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Packed<T>
        {
            public byte Before;
            public T Value;
            public byte After;
        }

        private struct Padded
        {
            public byte A;
            public int B;
            public bool C;
        }

        [StructLayout(LayoutKind.Sequential, Size = 7)]
        private struct Seven
        {
            public int Value;
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct Overlapping
        {
            [FieldOffset(0)] public long A;
            [FieldOffset(6)] public short B;
        }

        private unsafe struct Bools { public fixed bool X[3]; }
        private unsafe struct Bytes { public fixed byte X[3]; }
        private unsafe struct SBytes { public fixed sbyte X[3]; }
        private unsafe struct Chars { public fixed char X[3]; }
        private unsafe struct Shorts { public fixed short X[3]; }
        private unsafe struct UShorts { public fixed ushort X[3]; }
        private unsafe struct Ints { public fixed int X[3]; }
        private unsafe struct UInts { public fixed uint X[3]; }
        private unsafe struct Longs { public fixed long X[3]; }
        private unsafe struct ULongs { public fixed ulong X[3]; }
        private unsafe struct Floats { public fixed float X[3]; }
        private unsafe struct Doubles { public fixed double X[3]; }

        [StructLayout(LayoutKind.Auto)]
        private unsafe struct AutoFixed
        {
            public byte A;
            public fixed long B[2];
            public int C;
        }

        [StructLayout(LayoutKind.Auto)]
        private struct AutoFields
        {
            public byte A;
            public Two B;
            public int C;

            public struct Two
            {
                public long A, B;
            }
        }

        [StructLayout(LayoutKind.Explicit)]
        private unsafe struct ExplicitFixed
        {
            [FieldOffset(4)] public fixed char A[3];
            [FieldOffset(0)] public bool B;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct ExplicitFields
        {
            [FieldOffset(4)] public char A0;
            [FieldOffset(6)] public char A1;
            [FieldOffset(8)] public char A2;
            [FieldOffset(0)] public bool B;
        }

        /// <summary>A byte over what a repeated field may take.</summary>
        public unsafe struct Huge
        {
            public fixed bool X[(1 << 20) + 1];
        }

#if !NET10_0_OR_GREATER
        /// <summary>24 bytes on .NET 8, which no count of its element explains; .NET 10 does not load it.</summary>
        [InlineArray(3), StructLayout(LayoutKind.Sequential, Size = 8)]
        private struct Sized
        {
            private int _item;
        }
#endif
#pragma warning restore CS0169, CS0649

        /// <summary>
        /// A field that repeats is written, read and checked as a field for each of its elements is: alone, between other
        /// fields and packed, in another one, in an array and as <c>T?</c>; whatever the element is.
        /// </summary>
        [TestMethod]
        public void RepeatedFieldsAreAFieldForEachElement() => EveryElement(untrusted: false);

        /// <summary>In Untrusted mode: what is invalid in a field is invalid in every element.</summary>
        [TestMethod]
        public void EveryElementIsChecked() => SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedRepeatedFields));

        internal static void EveryElement(bool untrusted)
        {
            // The bool of the last of six elements.
            var last = NinoSerializer.Serialize(new Three<Padded>[2]);
            last[4 + 5 * 12 + 8] = 2;
            Assert.AreEqual(!untrusted, Accepts<Three<Padded>[]>(last));

            Element<bool>();
            Element<char>();
            Element<int>();
            Element<long>();
            Element<Int128>();
            Element<decimal>();
            Element<Guid>();
            Element<DateTime>();
            Element<DateTimeOffset>();
            Element<DateOnly>();
            Element<Half>();
            Element<int?>();
            Element<decimal?>();
            Element<NinoNullable<long>>();
            Element<(byte, long, bool)>();
            Element<Padded>();
            Element<Overlapping>();
            Element<DayOfWeek>();

            Buffer<Bools, bool>();
            Buffer<Bytes, byte>();
            Buffer<SBytes, sbyte>();
            Buffer<Chars, char>();
            Buffer<Shorts, short>();
            Buffer<UShorts, ushort>();
            Buffer<Ints, int>();
            Buffer<UInts, uint>();
            Buffer<Longs, long>();
            Buffer<ULongs, ulong>();
            Buffer<Floats, float>();
            Buffer<Doubles, double>();
            Same<AutoFixed, AutoFields>();
            Same<ExplicitFixed, ExplicitFields>();
            // Not of bools: .NET loads no struct that holds an automatic inline array smaller than a pointer.
            Same<ThreeAuto<int>, Fields<int>>();
            Same<ThreeAuto<long>, Fields<long>>();
            Same<ThreeAuto<decimal?>, Fields<decimal?>>();
        }

        private static void Element<T>()
        {
            Same<Three<T>, Fields<T>>();
            Same<Between<Three<T>>, Between<Fields<T>>>();
            Same<Packed<Three<T>>, Packed<Fields<T>>>();
            Same<Three<Three<T>>, Fields<Fields<T>>>();
            Same<Three<Between<T>>, Fields<Between<T>>>();
        }

        private static void Buffer<TBuffer, T>() where TBuffer : struct
        {
            Same<TBuffer, Fields<T>>();
            Same<Between<TBuffer>, Between<Fields<T>>>();
            Same<Packed<TBuffer>, Packed<Fields<T>>>();
            Same<Three<TBuffer>, Fields<Fields<T>>>();
        }

        private static void Same<TRepeated, TFields>() where TRepeated : struct where TFields : struct
        {
            string name = typeof(TRepeated).ToString();
            Assert.AreEqual(Unsafe.SizeOf<TFields>(), Unsafe.SizeOf<TRepeated>(), name);
            PortableLayoutTests.AssertSameLayout<TRepeated>();
            // Every byte of memory set: padding is written as zeros, whatever it holds.
            var fields = new TFields[5];
            var repeated = new TRepeated[5];
            MemoryMarshal.AsBytes(fields.AsSpan()).Fill(1);
            MemoryMarshal.AsBytes(repeated.AsSpan()).Fill(1);
            var bytes = NinoSerializer.Serialize(fields[0]);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(repeated[0]), name);
            if (AcceptAlike(bytes)) // Not in Untrusted mode, for a decimal or a date of such bytes.
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<TRepeated>(bytes)), name);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(fields), NinoSerializer.Serialize(repeated), name);
            Assert.AreEqual(Hex<TFields?>(fields[0]), Hex<TRepeated?>(repeated[0]), name);

            // One byte after the other made one that no writer writes, in the first and the last of an array.
            bytes = NinoSerializer.Serialize(new TFields[3]);
            int size = (bytes.Length - 4) / 3;
            for (int at = 4; at < bytes.Length; at++)
            {
                if (at - 4 == size)
                    at += size;
                bytes[at] = 0xFF;
                Assert.AreEqual(Accepts<TFields[]>(bytes), Accepts<TRepeated[]>(bytes), $"{name}, byte {at - 4}");
                AcceptAlike(bytes.AsSpan(at < 4 + size ? 4 : 4 + 2 * size, size).ToArray());
                bytes[at] = 0;
            }

            bool AcceptAlike(byte[] one)
            {
                bool accepts = Accepts<TFields>(one);
                Assert.AreEqual(accepts, Accepts<TRepeated>(one), $"{name}: {Convert.ToHexString(one)}");
                return accepts;
            }
        }

        public struct Key : IEquatable<Key>
        {
            public short A, B, C;

            public bool Equals(Key other) => (A, B, C) == (other.A, other.B, other.C);
            public override int GetHashCode() => HashCode.Combine(A, B, C);
        }

        [InlineArray(3)]
        public struct RepeatedKey : IEquatable<RepeatedKey>
        {
            private short _element;

            public bool Equals(RepeatedKey other) => Unsafe.As<RepeatedKey, Key>(ref this).Equals(Unsafe.As<RepeatedKey, Key>(ref other));
            public override int GetHashCode() => Unsafe.As<RepeatedKey, Key>(ref this).GetHashCode();
        }

        [NinoType(format: NinoFormat.VersionTolerant)]
        public class Everywhere<TKey, TValue> where TKey : unmanaged where TValue : unmanaged
        {
            public TKey Alone;
            public TValue? Nullable;
            public List<TValue> List;
            public TValue[,] Matrix;
            public Dictionary<TKey, TValue> Map;
            public Dictionary<TKey, string> Names;
            public Dictionary<int, TValue> ByInt;
            public HashSet<TKey> Set;
            public (TKey, TValue) Tuple;
            public List<KeyValuePair<TKey, TValue>> Pairs;
            public Stack<TValue?> Stack;
        }

        /// <summary>As keys, values, type arguments and elements of every kind of collection too.</summary>
        [TestMethod]
        public void RepeatedFieldsAreWrittenWhereverAStructIs()
        {
            Everywhere<TKey, TValue> Of<TKey, TValue>() where TKey : unmanaged where TValue : unmanaged
            {
                var key = MemoryMarshal.Read<TKey>(new byte[] { 1, 0, 2, 0, 3, 0 });
                var other = MemoryMarshal.Read<TKey>(new byte[] { 1, 0, 2, 0, 4, 0 }); // only the last element differs
                var value = MemoryMarshal.Read<TValue>(Enumerable.Range(1, 24).Select(i => (byte)i).ToArray());
                return new()
                {
                    Alone = key, Nullable = value, List = new() { value, value }, Matrix = new[,] { { value }, { value } },
                    Map = new() { [key] = value, [other] = value }, Names = new() { [key] = "first", [other] = "second" },
                    ByInt = new() { [5] = value }, Set = new() { key, other }, Tuple = (key, value),
                    Pairs = new() { new(key, value) }, Stack = new(new TValue?[] { null, value }),
                };
            }

            const int typeId = 4; // of the closed type's name
            var bytes = NinoSerializer.Serialize(Of<RepeatedKey, Three<long>>());
            CollectionAssert.AreEqual(NinoSerializer.Serialize(Of<Key, Fields<long>>()).Skip(typeId).ToArray(), bytes.Skip(typeId).ToArray());
            var read = NinoDeserializer.Deserialize<Everywhere<RepeatedKey, Three<long>>>(bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(read));
            Assert.AreEqual((2, 2, "second"), (read.Map.Count, read.Set.Count, read.Names[Of<RepeatedKey, Three<long>>().Set.Last()]));
        }

        /// <summary>One that .NET loads only alone or as an element: no struct can hold it, a measuring one included.</summary>
        [TestMethod]
        public void AutomaticArraysSmallerThanAPointerAreWrittenAlone()
        {
            var bytes = new byte[] { 1, 0, 1 };
            var value = NinoDeserializer.Deserialize<ThreeAuto<bool>>(bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(value));
            CollectionAssert.AreEqual(new byte[] { 2, 0, 0, 0, 1, 0, 1, 1, 0, 1 }, NinoSerializer.Serialize(new[] { value, value }));
        }

        [InlineArray(2)]
        public struct Names
        {
            private string _element;

            [UnscopedRef]
            public Span<string> Items => MemoryMarshal.CreateSpan(ref _element, 2);
        }

        public struct NamesFormatter : INinoFormatter<Names>
        {
            public void Serialize(Names value, ref Writer writer)
            {
                writer.Write(value.Items[0]);
                writer.Write(value.Items[1]);
            }

            public void Deserialize(ref Reader reader, ref Names value)
            {
                reader.Read(out value.Items[0]);
                reader.Read(out value.Items[1]);
            }
        }

        [NinoType(format: NinoFormat.VersionTolerant)]
        public class HoldsNames
        {
            public Names One;
            public List<Names> Many;
        }

        /// <summary>
        /// Elements are written as the memory they are: an inline array of managed values is refused by its name, where
        /// the analyzer (NINO047) does not see it, unless a formatter of the user's writes it.
        /// </summary>
        [TestMethod]
        public void ManagedInlineArraysNeedAFormatter()
        {
            var bytes = new byte[64];
            bytes[0] = 1;
            Refuse<Three<string>>();
            Refuse<Three<(int, string)>>();

            var names = new Names();
            names.Items[0] = "first";
            names.Items[1] = "second";
            var read = Rt.RoundTrip(new HoldsNames { One = names, Many = new() { default, names } });
            CollectionAssert.AreEqual(names.Items.ToArray(), read.One.Items.ToArray());
            CollectionAssert.AreEqual(names.Items.ToArray(), read.Many[1].Items.ToArray());

            void Refuse<T>()
            {
                Throws(() => NinoSerializer.Serialize(default(T)));
                Throws(() => NinoSerializer.Serialize(new List<T> { default }));
                Throws(() => NinoSerializer.SerializeBoxed(default(T), typeof(T)));
                Throws(() => NinoDeserializer.Deserialize<T>(bytes));
                Throws(() => NinoDeserializer.Deserialize<T[]>(bytes));
            }

            static void Throws(Action act)
            {
                var error = Assert.Throws<Exception>(act);
                while (error is not NotSupportedException && error.InnerException != null)
                    error = error.InnerException;
                Assert.IsInstanceOfType<NotSupportedException>(error, error.ToString());
                StringAssert.Contains(error.Message, "is an inline array, and Nino writes only those of unmanaged values");
            }
        }

        private static bool Accepts<T>(byte[] bytes)
        {
            try
            {
                NinoDeserializer.Deserialize<T>(bytes);
                return true;
            }
            catch (NinoDataException)
            {
                return false;
            }
        }

        /// <summary>
        /// Where .NET lays an inline array out otherwise than as many fields: an element whose explicit size is no
        /// multiple of its alignment. The next lies right after it, the padding is at the end.
        /// </summary>
        [TestMethod]
        public void ElementsOfAnOddSizeLieRightAfterEachOther()
        {
            var value = new Between<Three<Seven>> { Before = 1, After = 2 };
            var items = MemoryMarshal.CreateSpan(ref Unsafe.As<Three<Seven>, Seven>(ref value.Value), 3);
            for (int i = 0; i < 3; i++)
                items[i].Value = i + 3;
            string hex = "01000000" + "03000000" + "000000" + "04000000" + "000000" + "05000000" + "000000" + "000000" + "02" + "000000";
            Assert.AreEqual(hex, Hex(value));
            Assert.AreEqual(hex, Hex(NinoDeserializer.Deserialize<Between<Three<Seven>>>(Convert.FromHexString(hex))));

            // .NET aligns an automatic struct to 8 where it is a field, so this one takes 48 bytes of memory: not on the wire.
            var automatic = new Three<ThreeAuto<int>>[2];
            MemoryMarshal.AsBytes(automatic.AsSpan()).Fill(1);
            Assert.AreEqual("02000000" + new string('0', 2 * 72).Replace("00", "01"), Hex(automatic));
            Assert.AreEqual(Hex(automatic), Hex(NinoDeserializer.Deserialize<Three<ThreeAuto<int>>[]>(NinoSerializer.Serialize(automatic))));
        }

        [TestMethod]
        public void LongArraysAreWrittenWhole()
        {
            Long<Thousand<int>>(4000, 4000);
            Long<Thousand<Padded>>(12_000, 6000);
            Long<Thousand<int?>>(8000, 5000);
            // Every call copies the value to its frame, several times in a Debug build: a test thread's stack was too short.
            Rt.OnSmallStack(() => Long<Between<Thousand<Ten<Between<short>>>>>(60_004, 40_002), 16 * 1024 * 1024);
        }

        private static void Long<T>(int size, int values) where T : struct
        {
            var value = new T[1];
            MemoryMarshal.AsBytes(value.AsSpan()).Fill(1);
            var bytes = NinoSerializer.Serialize(value[0]);
            Assert.AreEqual(size, bytes.Length, typeof(T).ToString());
            Assert.AreEqual(values, bytes.Count(b => b == 1), typeof(T).ToString());
            Assert.AreEqual(size - values, bytes.Count(b => b == 0), typeof(T).ToString());
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<T>(bytes)));
        }

        /// <summary>
        /// A struct longer than its fields make it has more in it than Nino finds, as an inline array had before Nino knew
        /// its attribute: refused by its name wherever it is, never written in part.
        /// </summary>
        [TestMethod]
        public void StructsLongerThanTheirFieldsAreRefused()
        {
            Assert.IsNull(NinoLayout.LongerThanItsFields(typeof(Padded), 12));
            Assert.AreEqual(typeof(Padded), NinoLayout.LongerThanItsFields(typeof(Padded), 16));
            Assert.AreEqual(typeof(Three<Padded>), NinoLayout.LongerThanItsFields(typeof(Three<Padded>), 40));
            Assert.AreEqual(typeof(Between<Three<Padded>>), NinoLayout.LongerThanItsFields(typeof(Between<Three<Padded>>), 48));
            // .NET aligns an automatic struct to 8 where it is a field, which the fields alone do not tell.
            Assert.IsNull(NinoLayout.LongerThanItsFields(typeof(Three<ThreeAuto<int>>), 48));
            Assert.AreEqual(typeof(Three<ThreeAuto<int>>), NinoLayout.LongerThanItsFields(typeof(Three<ThreeAuto<int>>), 56));

            Refused(untrusted: false);
        }

        [TestMethod]
        public void StructsLongerThanTheirFieldsAreRefusedInUntrustedMode() =>
            SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedRefusals));

        /// <summary>Not raw (a class writes its members one by one), and nothing tells the generator that a member is refused.</summary>
        [NinoType(format: NinoFormat.VersionTolerant)]
        public class HoldsHuge
        {
            public int Before;
            public Huge Value;
        }

        internal static void Refused(bool untrusted)
        {
            Assert.AreEqual(untrusted, NinoSettings.Untrusted);
#if !NET10_0_OR_GREATER
            Refused<Sized>(nameof(Sized));
            RefusedInCollections<Sized>(nameof(Sized));
            Refused<Between<Sized>>(nameof(Sized));
            RefusedInCollections<Between<Sized>>(nameof(Sized));
#endif
            // More than 1 MiB of a value on the stack at a time. No array holds one: .NET's elements take up to 64 KB.
            Rt.OnSmallStack(() =>
            {
                Refused<Huge>(nameof(Huge));
                Unwritten(new HoldsHuge(), nameof(Huge));
            }, 64 << 20);
        }

        private static void Refused<T>(string name) where T : struct
        {
            Unwritten(new T(), name);
            Unwritten<T?>(new T(), name);
            Unwritten((1, new T()), name);
            var bytes = new byte[4 + 2 * Unsafe.SizeOf<T>()];
            Unread<T>(bytes, name);
            bytes[0] = 1;
            Unread<T?>(bytes, name);
            Unread<(int, T)>(bytes, name);
        }

        private static void RefusedInCollections<T>(string name) where T : struct
        {
            Unwritten(new T[1], name);
            Unwritten(new List<T> { new() }, name);
            Unwritten(new T?[] { new T() }, name);
            Unwritten(new Dictionary<int, T> { [1] = new() }, name);
            var bytes = new byte[8 + 2 * Unsafe.SizeOf<T>()];
            bytes[0] = 1;
            Unread<T[]>(bytes, name);
            Unread<List<T>>(bytes, name);
            Unread<Dictionary<int, T>>(bytes, name);
            // A length no data holds is refused as such, before memory is taken for it.
            BitConverter.TryWriteBytes(bytes, int.MaxValue);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<T[]>(bytes));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<List<T>>(bytes));
        }

        private static void Unwritten<T>(T value, string name) => Refuses(() => NinoSerializer.Serialize(value), name);

        private static void Unread<T>(byte[] bytes, string name) =>
            Refuses(() => NinoDeserializer.Deserialize<T>(bytes), name);

        private static void Refuses(Action act, string name)
        {
            string message = Assert.ThrowsExactly<NotSupportedException>(act).Message;
            StringAssert.Contains(message, "it is or holds");
            StringAssert.Contains(message, name);
        }

        /// <summary>Of the runtime's own structs and those of the tests, alone and between two others, only these are refused.</summary>
        [TestMethod]
        public void NoOtherStructIsLongerThanItsFields()
        {
            var expected = new HashSet<Type> { typeof(Huge).GetField(nameof(Huge.X))!.FieldType };
#if !NET10_0_OR_GREATER
            expected.Add(typeof(Sized));
#endif
            var sizeOf = typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf));
            var holdsReferences = typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences));
            var refused = new HashSet<Type>();
            int count = 0;
            foreach (var assembly in new[] { typeof(object), typeof(NinoSerializer), typeof(RepeatedFieldTests), typeof(Subset.Blocks.BlockTuple) }.Select(t => t.Assembly))
            foreach (var type in assembly.GetTypes())
            {
                if (!type.IsValueType || type.IsEnum || type.IsByRefLike || type.ContainsGenericParameters ||
                    type == typeof(void) ||
                    (bool)holdsReferences!.MakeGenericMethod(type).Invoke(null, null)!)
                    continue;
                foreach (var one in new[] { type, typeof(Between<>).MakeGenericType(type) })
                {
                    if (NinoLayout.Get(one, (int)sizeOf!.MakeGenericMethod(one).Invoke(null, null)!).Unknown is { } unknown)
                        refused.Add(unknown);
                    count++;
                }
            }

            Assert.IsTrue(refused.SetEquals(expected), string.Join("\n", refused));
            Assert.IsTrue(count > 1000, $"{count} structs");
        }
    }

    public static partial class SettingsProbes
    {
        public static string UntrustedRepeatedFields(byte[] _)
        {
            NinoSettings.Untrusted = true;
            RepeatedFieldTests.EveryElement(untrusted: true);
            return "ok";
        }

        public static string UntrustedRefusals(byte[] _)
        {
            NinoSettings.Untrusted = true;
            RepeatedFieldTests.Refused(untrusted: true);
            return "ok";
        }
    }
}
#endif
