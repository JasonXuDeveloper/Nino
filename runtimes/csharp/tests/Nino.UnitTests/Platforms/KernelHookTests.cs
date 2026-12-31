#if NINO_CORE_NETSTANDARD
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;

#nullable disable
namespace Nino.UnitTests;

/// <summary>A <c>[NinoUtf8]</c> string, for the UTF-8 kernels.</summary>
[NinoType]
public partial class Utf8Text
{
    [NinoUtf8] public string Text;

    public static bool Equal(Utf8Text a, Utf8Text b) => a.Text == b.Text;
}

/// <summary>
/// The kernel hook of the netstandard builds (<see cref="NinoKernels"/>), which Unity's Burst kernels register through:
/// a managed stand-in that runs the scalar references through the hook, so the paths that call it write and read the
/// same bytes as those that do not. Run with <c>-p:NinoCoreTfm=netstandard2.1</c> (or 2.0); the Burst kernels
/// themselves are tested in the Unity project (Assets/Test/Editor/Burst).
/// </summary>
[TestClass]
[DoNotParallelize]
public unsafe class KernelHookTests
{
    /// <summary>
    /// The scalar references as native-callable functions, counting their calls: the kernels Nino calls through the
    /// hook's function pointers.
    /// </summary>
    internal static class ScalarKernels
    {
        public static int Permutes, Interleaves, Narrows, Widens, NarrowAsciis, WidenAsciis, BoolSlots, BoolPrefix, MinBlocks, MinChars;

        public static int NullableWrites, NullableReads;

        public static NinoKernels Create(int minBlocks = 16, int minChars = 32)
        {
            Permutes = Interleaves = Narrows = Widens = NarrowAsciis = WidenAsciis = 0;
            BoolSlots = BoolPrefix = NullableWrites = NullableReads = 0;
            MinBlocks = minBlocks;
            MinChars = minChars;
            return new NinoKernels
            {
                MinBlocks = minBlocks,
                MinChars = minChars,
                Permute = &Permute,
                Interleave32 = &Interleave32,
                Narrow = &Narrow,
                Widen = &Widen,
                NarrowAscii = &NarrowAscii,
                WidenAscii = &WidenAscii,
                NormalizeBoolSlots = &NormalizeBoolSlots,
                NullableSlots = &NullableSlots,
            };
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void Permute(byte* source, int sourceStride, byte* destination, int destinationStride,
            byte* table, int count)
        {
            Check(count >= MinBlocks && sourceStride is > 0 and <= 64 && destinationStride is > 0 and <= 64);
            // The two ranges never overlap (NinoKernels.Permute): Burst's 16-byte path stores whole vectors past a
            // value's own bytes, so in place it overwrote the values after it before reading them (#378).
            Check(source + (long)sourceStride * count <= destination || destination + (long)destinationStride * count <= source);
            Permutes++;
            NinoKernels.PermuteScalar(source, sourceStride, destination, destinationStride, table, count);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void Interleave32(int* first, int* second, byte* target, int count)
        {
            Check(count >= Math.Max(16, MinBlocks) && count % 4 == 0);
            Interleaves++;
            NinoKernels.Interleave32Scalar(first, second, target, count);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int Narrow(ushort* source, byte* destination, int length)
        {
            Check(length >= MinChars);
            Narrows++;
            return NinoKernels.NarrowScalar((char*)source, destination, length) ? 1 : 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void Widen(byte* source, ushort* destination, int length)
        {
            Check(length >= MinChars);
            Widens++;
            NinoKernels.WidenScalar(source, (char*)destination, length);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NarrowAscii(ushort* source, byte* destination, int length)
        {
            Check(length >= MinChars);
            NarrowAsciis++;
            int ascii = NinoKernels.NarrowAsciiScalar((char*)source, destination, length);
            // Garbage past the ASCII chars, which the contract allows: Nino must write over it.
            for (int i = ascii; i < length; i++)
                destination[i] = 0xEE;
            return ascii;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int WidenAscii(byte* source, ushort* destination, int length)
        {
            Check(length >= MinChars);
            WidenAsciis++;
            int ascii = NinoKernels.WidenAsciiScalar(source, (char*)destination, length);
            for (int i = ascii; i < length; i++)
                destination[i] = 0xEEEE;
            return ascii;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NormalizeBoolSlots(byte* source, byte* destination, int count)
        {
            Check(count >= Math.Max(16, MinBlocks));
            Check(source + 2 * count <= destination || destination + 2 * count <= source);
            BoolSlots++;
            // A vector stand-in: reject a whole group before storing any of its slots.
            for (int start = 0; start < count; start += 8)
            {
                int length = Math.Min(8, count - start);
                for (int i = start; i < start + length; i++)
                {
                    if (source[2 * i] != 0 && source[2 * i + 1] > 1)
                        return BoolPrefix = start;
                }

                NinoKernels.NormalizeBoolSlotsScalar(source + 2 * start, destination + 2 * start, length);
            }

            return BoolPrefix = count;
        }

        // An exception may not leave a native-callable function: a failed check is counted and asserted after.
        public static int Failures;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NullableSlots(byte* source, byte* destination, byte* keep, int stride, int offset, int count)
        {
            Check(count >= Math.Max(32, MinBlocks));
            Check(source + stride * count <= destination || destination + stride * count <= source);
            if (keep == null)
                NullableReads++;
            else
                NullableWrites++;
            return NinoKernels.NullableSlotsScalar(source, destination, keep, stride, offset, count);
        }

        private static void Check(bool condition)
        {
            if (!condition)
                Failures++;
        }
    }

    private static readonly int[] Lengths = { 0, 1, 2, 15, 16, 17, 31, 32, 33, 64, 100, 1000 };
    private NinoKernels _previous;

    [TestInitialize]
    public void Initialize() => _previous = NinoKernels.Current;

    [TestCleanup]
    public void Cleanup()
    {
        NinoKernels.Register(_previous);
        Assert.AreEqual(0, ScalarKernels.Failures, "a kernel was called below its threshold or out of its range");
    }

    /// <summary>The bytes with the hook and without, and the values read back each way.</summary>
    private static void Same<T>(T value, Func<T, T, bool> equal)
    {
        NinoKernels.Register(null);
        Assert.IsNull(NinoKernels.Current);
        byte[] scalar = NinoSerializer.Serialize(value);
        var kernels = ScalarKernels.Create();
        NinoKernels.Register(kernels);
        Assert.AreSame(kernels, NinoKernels.Current);
        byte[] hooked = NinoSerializer.Serialize(value);
        CollectionAssert.AreEqual(scalar, hooked, typeof(T).Name);
        Assert.IsTrue(equal(value, NinoDeserializer.Deserialize<T>(hooked)));
        NinoKernels.Register(null);
        Assert.IsTrue(equal(value, NinoDeserializer.Deserialize<T>(hooked)));
    }

    private static bool Equal<T>(T[] a, T[] b) => a.SequenceEqual(b);

    [TestMethod]
    public void NullableBoolSlotsNormalizeDirtyNullsThroughTheHook()
    {
        foreach (int count in Lengths)
        {
            var values = Enumerable.Range(0, count).Select(i => i % 3 == 0 ? (bool?)null : i % 2 == 0).ToArray();
            for (int i = 0; i < count; i += 3)
                Unsafe.Add(ref Unsafe.As<bool?, byte>(ref values[i]), 1) = 0xEF;
            Same(values, Equal);
            Assert.AreEqual((count >= 32 ? 1 : 0) + (count >= 16 ? 1 : 0), ScalarKernels.BoolSlots,
                $"nullable bool x {count}");
            var bytes = NinoSerializer.Serialize(values);
            for (int i = 0; i < count; i += 3)
            {
                Assert.AreEqual((byte)0, bytes[4 + 2 * i]);
                Assert.AreEqual((byte)0, bytes[5 + 2 * i]);
            }
        }
    }

    [TestMethod]
    public void NullableBoolHookKeepsTheFirstInvalidValueAndWrittenPrefix()
    {
        const int count = 40;
        foreach (int invalid in new[] { 0, 7, 8, 15, 16, 19, 31, 39 })
        {
            var bytes = new byte[count * 2];
            for (int i = 0; i < count; i++)
            {
                bytes[2 * i] = 1;
                bytes[2 * i + 1] = (byte)(i & 1);
            }
            bytes[2 * invalid + 1] = 7;
            var expected = Enumerable.Repeat<bool?>(true, count).ToArray();
            NinoKernels.Register(null);
            string scalarError = ReadInvalidBoolSlots(bytes, expected);
            var actual = Enumerable.Repeat<bool?>(true, count).ToArray();
            NinoKernels.Register(ScalarKernels.Create());
            Assert.AreEqual(scalarError, ReadInvalidBoolSlots(bytes, actual));
            Assert.AreEqual(1, ScalarKernels.BoolSlots);
            Assert.AreEqual(invalid / 8 * 8, ScalarKernels.BoolPrefix);
            CollectionAssert.AreEqual(expected, actual);
        }
    }

    private static string ReadInvalidBoolSlots(byte[] bytes, bool?[] destination)
    {
        var reader = new Reader(bytes);
        try
        {
            NinoNullables<bool>.ReadPrechecked(destination, ref reader);
        }
        catch (NinoDataException error)
        {
            Assert.AreEqual(typeof(NinoDataException), error.GetType());
            Assert.AreEqual(0, reader.Remaining);
            return error.Message;
        }

        Assert.Fail("The invalid bool was accepted.");
        return null;
    }

    [TestMethod]
    public void NullableBoolWriterKeepsUnsafeValuesInTheScalarSuffix()
    {
        var values = Enumerable.Repeat<bool?>(true, 40).ToArray();
        Unsafe.Add(ref Unsafe.As<bool?, byte>(ref values[19]), 1) = 7;
        NinoKernels.Register(null);
        byte[] expected = NinoSerializer.Serialize(values);
        NinoKernels.Register(ScalarKernels.Create());
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values));
        Assert.AreEqual(1, ScalarKernels.BoolSlots);
        Assert.AreEqual(16, ScalarKernels.BoolPrefix);
        Assert.AreEqual((byte)7, expected[4 + 2 * 19 + 1]);
    }

    [TestMethod]
    public void NullableBoolHookRespectsItsFloorAndAbsentPointer()
    {
        var values = Enumerable.Repeat<bool?>(true, 40).ToArray();
        var kernels = ScalarKernels.Create(minBlocks: 1);
        NinoKernels.Register(kernels);
        NinoSerializer.Serialize(values.AsSpan(0, 31).ToArray());
        Assert.AreEqual(0, ScalarKernels.BoolSlots);
        NinoSerializer.Serialize(values.AsSpan(0, 32).ToArray());
        Assert.AreEqual(1, ScalarKernels.BoolSlots);
        kernels.NormalizeBoolSlots = null;
        NinoSerializer.Serialize(values);
        Assert.AreEqual(2, ScalarKernels.BoolSlots, "registration copies the pointer");
        NinoKernels.Register(kernels);
        byte[] bytes = NinoSerializer.Serialize(values);
        CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<bool?[]>(bytes));
        Assert.AreEqual(2, ScalarKernels.BoolSlots);
        NinoKernels.Register(null);
        var target = new byte[values.Length * 2];
        Assert.AreEqual(0, NinoKernelHook.TryNormalizeBoolSlots(ref bytes[4], ref target[0], values.Length));
        NinoKernels.Register(ScalarKernels.Create(minBlocks: 48));
        NinoSerializer.Serialize(values);
        Assert.AreEqual(0, ScalarKernels.BoolSlots);
    }

    [TestMethod]
    public void RawNullableRunsUseTheHookAndClearRejectedCopies()
    {
        Assert.IsTrue(NinoNullables<long>.Raw);
        var values = Enumerable.Range(0, 65).Select(i => i % 2 == 0 ? null : (long?)i).ToArray();
        const int stride = 16;
        ref byte first = ref Unsafe.As<long?, byte>(ref values[0]);
        Unsafe.Add(ref first, 1) = 0xEE;
        Unsafe.Add(ref first, 8) = 0xAA;
        Unsafe.Add(ref first, stride + 7) = 0xBB;

        NinoKernels.Register(null);
        byte[] expected = NinoSerializer.Serialize(values);
        NinoKernels.Register(ScalarKernels.Create(minBlocks: 1));
        NinoSerializer.Serialize(values.AsSpan(0, 31).ToArray());
        Assert.AreEqual(0, ScalarKernels.NullableWrites);
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values));
        Assert.AreEqual(1, ScalarKernels.NullableWrites);
        CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<long?[]>(expected));
        Assert.AreEqual(1, ScalarKernels.NullableReads);

        expected[4 + (values.Length - 1) * stride] = 0x80;
        var target = Enumerable.Repeat<long?>(42, values.Length).ToArray();
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(expected, ref target));
        Assert.AreEqual(2, ScalarKernels.NullableReads);
        CollectionAssert.AreEqual(new long?[values.Length], target);
    }

    private enum ConvertedNullableValue { Seven = 7 }

    [TestMethod]
    public void ConvertedNinoNullableRunsUseThePermuteHook()
    {
        // Model a runtime that places the two fields in reverse order. The type belongs to this test alone.
        NinoLayoutOffsets.Register<NinoNullable<ConvertedNullableValue>>(4, 0);
        var values = new NinoNullable<ConvertedNullableValue>[65];
        Span<byte> memory = MemoryMarshal.AsBytes(values.AsSpan());
        memory[0] = (byte)ConvertedNullableValue.Seven;
        memory[4] = 1;
        NinoKernels.Register(null);
        byte[] expected = NinoSerializer.Serialize(values);
        Assert.AreEqual((byte)1, expected[4]);
        Assert.AreEqual((byte)7, expected[8]);

        NinoKernels.Register(ScalarKernels.Create());
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values));
        Assert.AreEqual(1, ScalarKernels.Permutes);
        var roundTrip = NinoDeserializer.Deserialize<NinoNullable<ConvertedNullableValue>[]>(expected);
        Assert.AreEqual(2, ScalarKernels.Permutes);
        Assert.IsTrue(memory.SequenceEqual(MemoryMarshal.AsBytes(roundTrip.AsSpan())));
    }

    [TestMethod]
    public void UntrustedRawNullableRunsUseTheHook() =>
        SettingsTests.RunProbe(nameof(SettingsProbes.UntrustedNativeNullableSlots));

    [TestMethod]
    public void NullableScalarReferenceChecksStrictSlots()
    {
        byte[] source = { 0, 0xEE, 0xDD, 0xCC, 1, 0xBB, 0xAA, 0x99 };
        byte[] mask = { 0xFF, 0, 0xF0, 0xFF };
        byte[] target = new byte[source.Length];
        fixed (byte* from = source, to = target, keep = mask)
        {
            Assert.AreEqual(1, NinoKernels.NullableSlotsScalar(from, to, null, 4, 0, 2));
            CollectionAssert.AreEqual(source, target);
            Assert.AreEqual(0, NinoKernels.NullableSlotsScalar(from, to, null, 4, 2, 2));
            Assert.AreEqual(1, NinoKernels.NullableSlotsScalar(from, to, keep, 4, 0, 2));
            CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 0, 1, 0, 0xA0, 0x99 }, target);
            Assert.AreEqual(1, NinoKernels.NullableSlotsScalar(to, from, null, 4, 2, 2));
            target[2] = 1;
            Assert.AreEqual(0, NinoKernels.NullableSlotsScalar(to, from, null, 4, 2, 2));
            target[2] = 0;
            target[5] = 1;
            Assert.AreEqual(0, NinoKernels.NullableSlotsScalar(to, from, null, 4, 2, 2));
            target[5] = 0;
            target[4] = 2;
            Assert.AreEqual(0, NinoKernels.NullableSlotsScalar(to, from, null, 4, 0, 2));
        }
    }

    [TestMethod]
    public void NullableBoolScalarReferenceStopsBeforeTheInvalidSlot()
    {
        var source = new byte[] { 0, 0xEF, 1, 1, 1, 7, 1, 0 };
        var target = Enumerable.Repeat((byte)0xA5, source.Length).ToArray();
        fixed (byte* from = source, to = target)
            Assert.AreEqual(2, NinoKernels.NormalizeBoolSlotsScalar(from, to, 4));
        CollectionAssert.AreEqual(new byte[] { 0, 0, 1, 1, 0xA5, 0xA5, 0xA5, 0xA5 }, target);
    }

    [TestMethod]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(33)]
    public void SortedListPairsWriteTheSameBytesThroughTheHook(int count)
    {
        var ints = new SortedList<int, int>(Enumerable.Range(0, count).ToDictionary(i => i * 7 - 50, i => -i * 13));
        var mixed = new SortedList<uint, float>(Enumerable.Range(0, count).ToDictionary(i => (uint)i * 3, i => i * 0.5f));
        NinoKernels.Register(null);
        byte[] intsScalar = NinoSerializer.Serialize(ints), mixedScalar = NinoSerializer.Serialize(mixed);
        NinoKernels.Register(ScalarKernels.Create());
        CollectionAssert.AreEqual(intsScalar, NinoSerializer.Serialize(ints));
        CollectionAssert.AreEqual(mixedScalar, NinoSerializer.Serialize(mixed));
        int calls = ScalarKernels.Interleaves;
        NinoKernels.Register(null);
        Assert.AreEqual(count >= 16 ? 2 : 0, calls);
    }

    [TestMethod]
    public void NullableBoolPresenceIsCheckedBeforeTheHook()
    {
        var bytes = new byte[80];
        bytes[0] = 1;
        bytes[1] = 7;
        bytes[78] = 2;
        NinoKernels.Register(ScalarKernels.Create());
        var destination = new bool?[40];
        string error = ReadInvalidBoolSlots(bytes, destination);
        NinoKernels.Register(null);
        Assert.AreEqual(error, ReadInvalidBoolSlots(bytes, new bool?[40]));
        Assert.AreEqual(0, ScalarKernels.BoolSlots);
    }

    [TestMethod]
    public void NullableBoolReadsLeaveWhatLiesBehindTheirRun()
    {
        // The hook takes every slot: the one behind them, on the wire and in the storage, belongs to something else.
        const int count = 40;
        var bytes = new byte[2 * (count + 1)];
        Array.Fill(bytes, (byte)1);
        var storage = new bool?[count + 1];
        var reader = new Reader(bytes);
        NinoKernels.Register(ScalarKernels.Create());
        NinoNullables<bool>.ReadPrechecked(storage.AsSpan(0, count), ref reader);
        Assert.AreEqual(count, ScalarKernels.BoolPrefix);
        Assert.AreEqual(2, reader.Remaining);
        CollectionAssert.AreEqual(Enumerable.Repeat<bool?>(true, count).Append(null).ToArray(), storage);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NullableBoolOverlappingReadsKeepScalarOrder(bool destinationAfterSource)
    {
        const int count = 40;
        var storage = new bool?[count + 1];
        for (int i = 0; i < storage.Length; i++)
            storage[i] = i % 3 == 0 ? true : i % 3 == 1 ? false : null;
        int source = destinationAfterSource ? 0 : 1, target = destinationAfterSource ? 1 : 0;
        var expected = new bool?[count];
        if (destinationAfterSource)
            Array.Fill(expected, storage[source]);
        else
            storage.AsSpan(source, count).CopyTo(expected);
        var bytes = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<bool?, byte>(ref storage[source]), 2 * count);
        var reader = new Reader(bytes);
        NinoKernels.Register(ScalarKernels.Create());
        NinoNullables<bool>.ReadPrechecked(storage.AsSpan(target, count), ref reader);
        CollectionAssert.AreEqual(expected, storage.AsSpan(target, count).ToArray());
        Assert.AreEqual(0, ScalarKernels.BoolSlots);
    }

    [TestMethod]
    public void NullableBoolOverlappingWritesKeepScalarOrder()
    {
        byte[] Write(bool hook)
        {
            using var buffer = new NinoArrayBufferWriter();
            Span<byte> storage = buffer.GetSpan(84);
            ref bool? first = ref Unsafe.As<byte, bool?>(ref storage[4]);
            for (int i = 0; i < 40; i++)
                Unsafe.Add(ref first, i) = i % 3 == 0 ? true : i % 3 == 1 ? false : null;
            var values = MemoryMarshal.CreateReadOnlySpan(ref first, 40);
            var writer = new Writer(buffer);
            NinoKernels.Register(hook ? ScalarKernels.Create() : null);
            NinoNullables<bool>.Write(values, ref writer);
            writer.Flush();
            return buffer.ToArray();
        }

        byte[] scalar = Write(false);
        CollectionAssert.AreEqual(scalar, Write(true));
        Assert.AreEqual(0, ScalarKernels.BoolSlots);
    }

    [TestMethod]
    public void NullableSetsWrittenInPlaceNeverCallTheHookOverTheirOwnBytes()
    {
        // HashSet<int?> writes its entries' values into the output, then clears their slots there (SlotsWriteInPlace):
        // a copy over its own bytes, which the kernels must not be given (the check in ScalarKernels.Permute). Burst's
        // SSSE3 path wrote zeros from the second value on (#378).
        foreach (int count in Lengths)
        {
            var set = new HashSet<int?>(Enumerable.Range(0, count).Select(i => i % 5 == 0 ? (int?)null : 7 * i));
            Same(set, (a, b) => a.SetEquals(b));
        }
    }

    [TestMethod]
    public void BlocksWriteAndReadTheSameBytesThroughTheHook()
    {
        var random = new Random(3);
        foreach (int n in Lengths)
        {
            var a = Enumerable.Range(0, n).Select(_ => (random.Next(), (long)random.Next() << 17)).ToArray();
            var b = Enumerable.Range(0, n).Select(_ => ((byte)random.Next(), random.Next())).ToArray();
            var c = Enumerable.Range(0, n)
                .Select(_ => ((short)random.Next(), (byte)random.Next(), (long)random.Next(), random.Next(2) == 1)).ToArray();
            // 32 bytes in memory, 29 on the wire: two 16-byte vectors each side.
            var d = Enumerable.Range(0, n)
                .Select(_ => (random.NextDouble(), (long)random.Next(), random.NextDouble(), (float)random.NextDouble(), (byte)random.Next()))
                .ToArray();
            int expected = n >= 16 ? 1 : 0;
            Same(a, Equal);
            Assert.AreEqual(2 * expected, ScalarKernels.Permutes, $"(int, long) x {n}");
            Same(b, Equal);
            Assert.AreEqual(2 * expected, ScalarKernels.Permutes, $"(byte, int) x {n}");
            Same(c, Equal);
            Assert.AreEqual(2 * expected, ScalarKernels.Permutes, $"(short, byte, long, bool) x {n}");
            Same(d, Equal);
            Assert.AreEqual(2 * expected, ScalarKernels.Permutes, $"5-tuple x {n}");
        }
    }

    [TestMethod]
    public void RawStructsHaveTheirPaddingClearedThroughTheHook()
    {
        foreach (int n in Lengths)
        {
            var values = new PaddedPlain[n];
            // Garbage in the padding, as uninitialized memory would hold.
            Unsafe.InitBlockUnaligned(ref Unsafe.As<PaddedPlain, byte>(ref values.AsSpan().GetPinnableReference()), 0xAB,
                (uint)(n * Unsafe.SizeOf<PaddedPlain>()));
            for (int i = 0; i < n; i++)
            {
                values[i].A = (short)i;
                values[i].B = i * 7L;
            }

            Same(values, Equal);
            // Written by the hook (the masked copy); read back as one copy.
            Assert.AreEqual(n >= 16 ? 1 : 0, ScalarKernels.Permutes, $"PaddedPlain x {n}");
            // The padding cleared: the bytes of the same values built clean.
            var clean = values.Select(v => new PaddedPlain { A = v.A, B = v.B }).ToArray();
            NinoKernels.Register(ScalarKernels.Create());
            byte[] hooked = NinoSerializer.Serialize(values);
            NinoKernels.Register(null);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(clean), hooked);
        }
    }

    [TestMethod]
    public void PaddedCopiesTakeTheKernelsFromSixteenValuesWhateverMinBlocks()
    {
        // Blocks of tuples follow MinBlocks; the masked copy of raw structs with padding starts at 16 (its own path
        // copies whole words, which the kernels' call only beat from there on Unity's players).
        foreach (int n in Lengths)
        {
            var tuples = Enumerable.Range(0, n).Select(i => (i, (long)i << 17)).ToArray();
            var padded = Enumerable.Range(0, n).Select(i => new PaddedPlain { A = (short)i, B = i * 7L }).ToArray();
            NinoKernels.Register(ScalarKernels.Create(minBlocks: 2));
            byte[] bytes = NinoSerializer.Serialize(tuples);
            Assert.AreEqual(n >= 2 ? 1 : 0, ScalarKernels.Permutes, $"(int, long) x {n}");
            ScalarKernels.Permutes = 0;
            NinoSerializer.Serialize(padded);
            Assert.AreEqual(n >= 16 ? 1 : 0, ScalarKernels.Permutes, $"PaddedPlain x {n}");
            NinoKernels.Register(null);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(tuples), bytes);
        }
    }

    [TestMethod]
    public void StringsWriteAndReadTheSameBytesThroughTheHook()
    {
        var random = new Random(5);
        foreach (int n in Lengths.Concat(new[] { 48, 63, 255, 256, 257 }))
        {
            string latin1 = new string(Enumerable.Range(0, n).Select(_ => (char)random.Next(1, 256)).ToArray());
            Same(latin1, string.Equals);
            int expected = n >= 32 ? 1 : 0;
            Assert.AreEqual(expected, ScalarKernels.Narrows, $"Latin-1 x {n}");
            Assert.AreEqual(expected, ScalarKernels.Widens, $"Latin-1 x {n}");
            // A char above U+00FF anywhere: the narrowing fails and the string is written as UTF-16.
            for (int at = 0; at < n; at += Math.Max(1, n / 5))
            {
                var chars = latin1.ToCharArray();
                chars[at] = (char)(0x100 + random.Next(0xD700));
                Same(new string(chars), string.Equals);
                Assert.AreEqual(expected, ScalarKernels.Narrows, $"UTF-16 x {n} at {at}");
            }
        }

        var text = Enumerable.Range(0, 40).Select(i => new string((char)('a' + i % 26), i * 3)).ToArray();
        Same(text, Equal);
    }

    [TestMethod]
    public void Utf8StringsWriteAndReadTheSameBytesThroughTheHook()
    {
        var random = new Random(7);
        // Chars of every UTF-8 length, a surrogate pair and unpaired surrogates (written as U+FFFD either way).
        string[] others = { "\u00E9", "\u0080", "\u07FF", "\u4E2D", "\uFFFF", "\U0001F600", "\uD800", "\uDC00", "\uDBFFx" };
        foreach (int n in Lengths.Concat(new[] { 48, 63, 127, 128, 255, 256, 1000 }))
        {
            string ascii = new string(Enumerable.Range(0, n).Select(_ => (char)random.Next(0, 128)).ToArray());
            var value = new Utf8Text { Text = ascii };
            Same(value, Utf8Text.Equal);
            int expected = n >= 32 ? 1 : 0;
            Assert.AreEqual(expected, ScalarKernels.NarrowAsciis, $"ASCII x {n}");
            Assert.AreEqual(expected, ScalarKernels.WidenAsciis, $"ASCII x {n}");
            foreach (string other in others)
            for (int at = 0; at <= n; at += Math.Max(1, n / 4))
            {
                // A string the encoder replaces in part is read back with U+FFFD: the bytes must match, and read back
                // the same through the hook and without.
                var mixed = new Utf8Text { Text = ascii.Insert(at, other) };
                NinoKernels.Register(null);
                byte[] scalar = NinoSerializer.Serialize(mixed);
                string back = NinoDeserializer.Deserialize<Utf8Text>(scalar).Text;
                NinoKernels.Register(ScalarKernels.Create(minChars: 16));
                CollectionAssert.AreEqual(scalar, NinoSerializer.Serialize(mixed), $"{n} at {at}");
                Assert.AreEqual(back, NinoDeserializer.Deserialize<Utf8Text>(scalar).Text, $"{n} at {at}");
                // A string of whole chars reads back as itself.
                if (other != "\uD800" && other != "\uDC00" && other != "\uDBFFx")
                    Assert.AreEqual(mixed.Text, back);
            }
        }
    }

    [TestMethod]
    public void InvalidUtf8IsRejectedTheSameWayThroughTheHook()
    {
        const int n = 40;
        var value = new Utf8Text { Text = new string('a', n) };
        byte[] valid = NinoSerializer.Serialize(value);
        // The char count (n + 1) and byte count (n), one byte each, then the bytes.
        int at = valid.Length - n - 2;
        Assert.AreEqual(n + 1, valid[at]);
        Assert.AreEqual(n, valid[at + 1]);
        var cases = new List<(string, Action<byte[]>)>
        {
            ("one char fewer than the bytes", b => b[at] = n),
            ("one char more than the bytes", b => b[at] = n + 2),
        };
        foreach (int k in new[] { 0, 1, 15, 16, 17, 31, 32, 38, 39 })
        {
            cases.Add(($"continuation byte at {k}", b => b[at + 2 + k] = 0x80));
            cases.Add(($"overlong lead at {k}", b => b[at + 2 + k] = 0xC0));
            cases.Add(($"invalid byte at {k}", b => b[at + 2 + k] = 0xFF));
            cases.Add(($"truncated three-byte char at {k}", b => b[at + 2 + k] = 0xE4));
            if (k < n - 2)
                cases.Add(($"encoded surrogate at {k}", b =>
                {
                    b[at + 2 + k] = 0xED;
                    b[at + 2 + k + 1] = 0xA0;
                    b[at + 2 + k + 2] = 0x80;
                }));
        }

        foreach (var (what, corrupt) in cases)
        {
            var bytes = (byte[])valid.Clone();
            corrupt(bytes);
            NinoKernels.Register(null);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Utf8Text>(bytes), what);
            NinoKernels.Register(ScalarKernels.Create(minChars: 16));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Utf8Text>(bytes), what);
        }
    }

    [TestMethod]
    public void InvalidBoolsAreRejectedOnTheHookPath()
    {
        var values = Enumerable.Range(0, 40).Select(i => (i, i % 2 == 0)).ToArray();
        byte[] bytes = NinoSerializer.Serialize(values);
        // (int, bool) is 5 bytes a block: the bool of value 21.
        bytes[4 + 21 * 5 + 4] = 2;
        NinoKernels.Register(ScalarKernels.Create());
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<(int, bool)[]>(bytes));
        Assert.AreEqual(0, ScalarKernels.Permutes);
        NinoKernels.Register(null);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<(int, bool)[]>(bytes));
    }

    [TestMethod]
    public void ThresholdsComeFromTheKernels()
    {
        NinoKernels.Register(ScalarKernels.Create());
        NinoSerializer.Serialize(Enumerable.Range(0, 15).Select(i => (i, (long)i)).ToArray());
        NinoSerializer.Serialize(new string('x', 31));
        NinoSerializer.Serialize(new Utf8Text { Text = new string('x', 31) });
        Assert.AreEqual(0, ScalarKernels.Permutes + ScalarKernels.Narrows + ScalarKernels.NarrowAsciis);
        NinoSerializer.Serialize(Enumerable.Range(0, 16).Select(i => (i, (long)i)).ToArray());
        NinoSerializer.Serialize(new string('x', 32));
        NinoSerializer.Serialize(new Utf8Text { Text = new string('x', 32) });
        Assert.AreEqual(1, ScalarKernels.Permutes);
        Assert.AreEqual(1, ScalarKernels.Narrows);
        Assert.AreEqual(1, ScalarKernels.NarrowAsciis);
        NinoKernels.Register(null);
        NinoSerializer.Serialize(Enumerable.Range(0, 100).Select(i => (i, (long)i)).ToArray());
        NinoSerializer.Serialize(new Utf8Text { Text = new string('x', 100) });
        Assert.AreEqual(1, ScalarKernels.Permutes);
        Assert.AreEqual(1, ScalarKernels.NarrowAsciis);
    }

    [TestMethod]
    public void AbsentKernelsAreNotCalled()
    {
        // Only Narrow: every other path keeps Nino's own code, whatever the thresholds.
        var kernels = ScalarKernels.Create(minBlocks: 1, minChars: 16);
        kernels.Permute = null;
        kernels.Widen = null;
        kernels.NarrowAscii = null;
        kernels.WidenAscii = null;
        NinoKernels.Register(kernels);
        var text = new string('x', 100);
        var bytes = NinoSerializer.Serialize(text);
        Assert.AreEqual(text, NinoDeserializer.Deserialize<string>(bytes));
        var utf8 = NinoSerializer.Serialize(new Utf8Text { Text = text });
        Assert.AreEqual(text, NinoDeserializer.Deserialize<Utf8Text>(utf8).Text);
        var values = Enumerable.Range(0, 100).Select(i => (i, (long)i)).ToArray();
        CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<(int, long)[]>(NinoSerializer.Serialize(values)));
        Assert.AreEqual(1, ScalarKernels.Narrows);
        Assert.AreEqual(0, ScalarKernels.Permutes + ScalarKernels.Widens + ScalarKernels.NarrowAsciis + ScalarKernels.WidenAsciis);
    }
}
public static partial class SettingsProbes
{
    public static string UntrustedNativeNullableSlots(byte[] _)
    {
        NinoSettings.Untrusted = true;
        var values = Enumerable.Repeat<long?>(42, 65).ToArray();
        values[^1] = null;
        byte[] bytes = NinoSerializer.Serialize(values);
        NinoKernels.Register(KernelHookTests.ScalarKernels.Create());
        if (!NinoDeserializer.Deserialize<long?[]>(bytes).SequenceEqual(values))
            return "valid slots did not round-trip";

        foreach (int b in new[] { 0, 1, 8 })
        {
            const int last = 4 + 64 * 16;
            bytes[last + b] = b == 0 ? (byte)2 : (byte)1;
            var target = (long?[])values.Clone();
            try
            {
                NinoDeserializer.Deserialize(bytes, ref target);
                return $"invalid slot byte {b} was accepted";
            }
            catch (NinoDataException)
            {
                if (target.Any(v => v.HasValue))
                    return $"rejected slot byte {b} left a value in the destination";
            }

            bytes[last + b] = 0;
        }

        return KernelHookTests.ScalarKernels.NullableReads == 4 ? "ok" : "read bypassed the strict native hook";
    }
}
#endif
