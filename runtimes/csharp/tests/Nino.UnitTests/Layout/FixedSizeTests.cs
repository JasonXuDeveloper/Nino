using System;
using System.Buffers;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using Nino.UnitTests.Subset.Blocks;
using Nino.UnitTests.Subset.Fixed;

#nullable disable
namespace Nino.UnitTests;

[NinoType]
public sealed class FixedGetterClass
{
    public int A;
    [NinoIgnore] public bool Fails;
    public long B { get => Fails ? throw new InvalidOperationException() : 2; set { } }
}

[NinoType]
public struct FixedGetterStruct
{
    public int A;
    [NinoIgnore] public bool Fails;
    public long B { get => Fails ? throw new InvalidOperationException() : 2; set { } }
}

/// <summary>
/// Exact-size serialization of fixed-size types: NinoSerializer.Serialize(T) to byte[] (and the NinoDirect.SerializeFixed
/// call the interceptors route it to) allocates the array at its final size and writes it in place, as it does for
/// tuples, pairs, DateTimeOffset, closed generic structs of fixed items and arrays of fixed-size classes. The bytes
/// must equal the regular writer's.
/// </summary>
[TestClass]
public class FixedSizeTests
{
    private static FixedIgnored Ignored() => new() { A = -5, Skipped = 99, B = 0x0102030405060708, C = true };

    private static FixedNested Nested() => new()
    {
        Tag = 7, G = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), S = -2, Inner = Ignored()
    };

    private static FixedSealed Sealed() => new()
    {
        Id = 42, Nested = Nested(), D = 1.25, T = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc)
    };

    // Through a Writer of its own: the call that takes the buffer writes a value of fixed size without one.
    private static byte[] ViaWriter<T>(T value)
    {
        var buffer = new NinoArrayBufferWriter(1);
        var writer = new Writer(buffer);
        NinoSerializer.Serialize(value, ref writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void Check<T>(T value, byte[] direct, int size)
    {
        var expected = ViaWriter(value);
        Assert.AreEqual(size, expected.Length);
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(value));
        CollectionAssert.AreEqual(expected, NinoSerializer.SerializeBoxed(value, typeof(T)));
        CollectionAssert.AreEqual(expected, direct);

        // Behind other bytes, with just the room for the value and with one byte less: the buffer grows.
        for (int missing = 0; missing <= 1; missing++)
        {
            using var buffer = new NinoArrayBufferWriter(size);
            int before = buffer.Capacity - size + missing;
            buffer.GetSpan().Slice(0, before).Fill(0xCC);
            buffer.Advance(before);
            NinoSerializer.Serialize(value, buffer);
            Assert.IsTrue(Array.TrueForAll(buffer.WrittenSpan.Slice(0, before).ToArray(), b => b == 0xCC));
            CollectionAssert.AreEqual(expected, buffer.WrittenSpan.Slice(before).ToArray());
        }

        var external = new ArrayBufferWriter<byte>(size + 1);
        external.GetSpan(size + 1).Slice(0, size + 1).Fill(0xCC);
        external.Advance(1);
        NinoSerializer.Serialize(value, external);
        Assert.AreEqual((byte)0xCC, external.WrittenSpan[0]);
        CollectionAssert.AreEqual(expected, external.WrittenSpan.Slice(1).ToArray());
    }

    [TestMethod]
    public void FixedSizes()
    {
        Assert.AreEqual(13, NinoSerializer.GetFixedSize<FixedIgnored>());
        Assert.AreEqual(32, NinoSerializer.GetFixedSize<FixedNested>());
        Assert.AreEqual(53, NinoSerializer.GetFixedSize<FixedSealed>());
        Assert.AreEqual(8, NinoSerializer.GetFixedSize<long>());
        Assert.AreEqual(16, NinoSerializer.GetFixedSize<Guid>());
        Assert.AreEqual(-1, NinoSerializer.GetFixedSize<NotFixedSealed>());
        Assert.AreEqual(-1, NinoSerializer.GetFixedSize<NotFixedOpen>());
        Assert.AreEqual(-1, NinoSerializer.GetFixedSize<string>());
        Assert.AreEqual(-1, NinoSerializer.GetFixedSize<int[]>());
        // A version-tolerant type carries a length and is never fixed size.
        Assert.AreEqual(-1, NinoSerializer.GetFixedSize<VerSealedLeafV1>());
    }

    [TestMethod]
    public void StructWithIgnoredField()
    {
        var value = Ignored();
        Check(value, FixedDirect.Serialize(value), 13);
        var back = NinoDeserializer.Deserialize<FixedIgnored>(FixedDirect.Serialize(value));
        Assert.AreEqual(value.A, back.A);
        Assert.AreEqual(value.B, back.B);
        Assert.AreEqual(value.C, back.C);
        Assert.AreEqual(0, back.Skipped);
    }

    [TestMethod]
    public void NestedStruct()
    {
        var value = Nested();
        Check(value, FixedDirect.Serialize(value), 32);
        var back = NinoDeserializer.Deserialize<FixedNested>(FixedDirect.Serialize(value));
        Assert.AreEqual(value.G, back.G);
        Assert.AreEqual(value.S, back.S);
        Assert.AreEqual(value.Inner.B, back.Inner.B);
    }

    [TestMethod]
    public void SealedClass()
    {
        var value = Sealed();
        Check(value, FixedDirect.Serialize(value), 53);
        var bytes = FixedDirect.Serialize(value);
        Assert.AreEqual(1, bytes[0]);
        var back = NinoDeserializer.Deserialize<FixedSealed>(bytes);
        Assert.AreEqual(value.Id, back.Id);
        Assert.AreEqual(value.Nested.Inner.A, back.Nested.Inner.A);
        Assert.AreEqual(value.D, back.D);
        Assert.AreEqual(value.T, back.T);
    }

    [TestMethod]
    public void NullSealedClass()
    {
        // The not-null flag alone.
        CollectionAssert.AreEqual(new byte[] { 0 }, ViaWriter<FixedSealed>(null));
        Check<FixedSealed>(null, FixedDirect.Serialize((FixedSealed)null), 1);
        using var unrented = new NinoArrayBufferWriter(0);
        NinoSerializer.Serialize<FixedSealed>(null, unrented);
        CollectionAssert.AreEqual(new byte[] { 0 }, unrented.WrittenSpan.ToArray());
        Assert.IsNull(NinoDeserializer.Deserialize<FixedSealed>(new byte[] { 0 }));
    }

    /// <summary>The bytes of a value count once all of them are written.</summary>
    [TestMethod]
    public void AMemberThatThrowsLeavesTheBufferAsItWas()
    {
        CheckThrowing(new FixedGetterClass { A = 1 }, new FixedGetterClass { A = 1, Fails = true });
        CheckThrowing(new FixedGetterStruct { A = 1 }, new FixedGetterStruct { A = 1, Fails = true });
    }

    private static void CheckThrowing<T>(T value, T throwing)
    {
        using var buffer = new NinoArrayBufferWriter(64);
        NinoSerializer.Serialize(value, buffer);
        byte[] before = buffer.WrittenSpan.ToArray();
        Assert.ThrowsExactly<InvalidOperationException>(() => NinoSerializer.Serialize(throwing, buffer));
        CollectionAssert.AreEqual(before, buffer.WrittenSpan.ToArray());
    }

    /// <summary>
    /// A top-level call that returns the array, for a composite of fixed items: the array is allocated at its final size
    /// (<see cref="NinoSized"/>), though <see cref="NinoSerializer.GetFixedSize{T}"/> does not report these types.
    /// </summary>
    private static void CheckSized<T>(T value, byte[] direct, int size)
    {
        Assert.AreEqual(-1, NinoSerializer.GetFixedSize<T>());
        Assert.IsTrue(NinoTopFormatter<T>.Formatter.Sized, typeof(T).ToString());
        CollectionAssert.AreEqual(ViaWriter(value), NinoTopFormatter<T>.Formatter.SerializeSized(value));
        Check(value, direct, size);
        Assert.AreEqual(value, NinoDeserializer.Deserialize<T>(direct));
    }

    [TestMethod]
    public void CompositesOfFixedItems()
    {
        var date = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromMinutes(-90));
        CheckSized(date, NinoSerializer.Serialize(date), 10);
        Assert.IsTrue(date.EqualsExact(NinoDeserializer.Deserialize<DateTimeOffset>(NinoSerializer.Serialize(date))));

        var tuple = (true, 0x0102030405060708L, date);
        CheckSized(tuple, NinoSerializer.Serialize(tuple), 1 + 8 + 10);
        var nested = ((byte)1, tuple, new KeyValuePair<short, Guid>(-2, Nested().G));
        CheckSized(nested, NinoSerializer.Serialize(nested), 1 + 19 + 2 + 16);
        var pair = new KeyValuePair<int, long>(-5, 6);
        CheckSized(pair, NinoSerializer.Serialize(pair), 12);
        var generic = new GenericBlock<long> { A = 1, Item = -2, B = true };
        CheckSized(generic, NinoSerializer.Serialize(generic), 13);
    }

    /// <summary>A <c>Tuple</c> of fixed items: its flag and its items, or the flag alone.</summary>
    [TestMethod]
    public void TupleObjectsOfFixedItems()
    {
        var tuple = Tuple.Create(7, 0x0102030405060708L, true);
        CheckSized(tuple, NinoSerializer.Serialize(tuple), 14);
        tuple = null;
        CheckSized(tuple, NinoSerializer.Serialize(tuple), 1);
    }

    [TestMethod]
    public void CompositesOfOtherItemsHaveNoKnownSize()
    {
        Assert.IsFalse(NinoTopFormatter<(int, string)>.Formatter.Sized);
        Assert.IsFalse(NinoTopFormatter<(int, long?)>.Formatter.Sized);
        Assert.IsFalse(NinoTopFormatter<KeyValuePair<string, int>>.Formatter.Sized);
        Assert.IsFalse(NinoTopFormatter<Tuple<int, string>>.Formatter.Sized);
        Assert.IsFalse(NinoTopFormatter<GenericBlock<string>>.Formatter.Sized);
        var value = (7, (long?)null);
        CollectionAssert.AreEqual(new byte[] { 7, 0, 0, 0, 0 }, NinoSerializer.Serialize(value));
        CollectionAssert.AreEqual(ViaWriter(("a", 1)), NinoSerializer.Serialize(("a", 1)));
    }

    [TestMethod]
    public void ArraysOfFixedClassesHaveAKnownSizeUnlessOneIsNull()
    {
        CheckArrays(static () => Sealed(), 53, static array => NinoSerializer.Serialize(array));
        CheckArrays(static () => FlatTests.Splits(1, 3)[0], 45, static array => NinoSerializer.Serialize(array));
    }

    private static void CheckArrays<T>(Func<T> create, int size, Func<T[], byte[]> direct) where T : class =>
        typeof(FixedSizeTests).GetMethod(nameof(CheckArraysOf), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(T), FlatTests.Formatter<T>()).Invoke(null, new object[] { create, size, direct });

    private static void CheckArraysOf<T, TFormatter>(Func<T> create, int size, Func<T[], byte[]> direct)
        where T : class where TFormatter : struct, INinoFormatter<T>
    {
        static byte[] Sized(T[] array) => NinoSized.Serialize<T[], ArrayFormatter<T, TFormatter>>(array);

        CollectionAssert.AreEqual(ViaWriter<T[]>(null), Sized(null));
        Check<T[]>(null, direct(null), 4);
        foreach (int count in new[] { 0, 1, 2, 3, 100 })
        {
            var array = new T[count];
            for (int i = 0; i < count; i++)
                array[i] = create();
            CollectionAssert.AreEqual(ViaWriter(array), Sized(array));
            Check(array, direct(array), 4 + count * size);

            for (int i = 0; i < count; i += Math.Max(1, count / 3))
            {
                array[i] = null;
                Assert.IsNull(Sized(array), $"null at {i} of {count}");
                Check(array, direct(array), 4 + 1 + (count - 1) * size);
                var read = NinoDeserializer.Deserialize<T[]>(direct(array));
                Assert.AreEqual(count, read.Length);
                Assert.IsNull(read[i]);
                array[i] = create();
            }
        }
    }

    /// <summary>An element another thread sets to null once the size is known: rejected before it is written.</summary>
    [TestMethod]
    public void AnElementLostDuringAnExactWriteIsRejected() =>
        typeof(FixedSizeTests).GetMethod(nameof(WriteWithoutTheSecond), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(FixedSealed), FlatTests.Formatter<FixedSealed>())
            .Invoke(null, new object[] { Sealed(), 53 });

    private static void WriteWithoutTheSecond<T, TFormatter>(T value, int size)
        where T : class where TFormatter : struct, INinoFormatter<T>
    {
        INinoFormatter<T[]> formatter = default(ArrayFormatter<T, TFormatter>);
        var destination = new byte[4 + 3 * size];
        Array.Fill(destination, (byte)0xCC);
        Assert.ThrowsExactly<InvalidOperationException>(
            () => formatter.WriteSized(new[] { value, null, value }, ref destination[0]));
        CollectionAssert.AreEqual(ViaWriter(value), destination.AsSpan(4, size).ToArray());
        foreach (byte behind in destination.AsSpan(4 + size))
            Assert.AreEqual((byte)0xCC, behind);
    }
}
