using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;

namespace Nino.UnitTests
{
    /// <summary>Two values with no padding between them: a struct of any size is a tree of these over bytes.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Packed<TA, TB> where TA : unmanaged where TB : unmanaged
    {
        public TA A;
        public TB B;
    }

    /// <summary>Two values at their natural alignment: a struct of any number of ints or longs is a tree of these.</summary>
    public struct Aligned<TA, TB> where TA : unmanaged where TB : unmanaged
    {
        public TA A;
        public TB B;
    }

    public struct OneNullable
    {
        public int A;
        public long? B;
    }

    public struct TwoNullables
    {
        public int? A;
        public double? B;
        public byte C;
    }

    public struct ByteNullables
    {
        public byte? A;
        public byte? B;
    }

    public struct TwelveBytes
    {
        public short? A;
        public int? B;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct NineBytes
    {
        public byte A;
        public int? B;
    }

    public struct GuidNullable
    {
        public Guid? Id;
        public int Tail;
    }

    public struct DecimalNullable
    {
        public decimal? Price;
        public long Tail;
    }

    public struct SixNullables
    {
        public long? A, B, C, D, E, F;
    }

    /// <summary>A Nullable inside another's value: its value is cleared when either has none.</summary>
    public struct NullableOfNullables
    {
        public HoldsNullables? Inner;
        public int Tail;
    }

    /// <summary>Three deep.</summary>
    public struct NullableThreeDeep
    {
        public NullableOfNullables? Inner;
        public byte Tail;
    }

    /// <summary>A flag more than 64 bytes before the end of its value.</summary>
    public struct FarNullable
    {
        public Aligned<Aligned<Aligned<long, long>, Aligned<long, long>>, Aligned<Aligned<long, long>, Aligned<long, Aligned<long, long>>>>? Far;
        public int Tail;
    }

    /// <summary>
    /// Runs of raw <c>T?</c> of every stride, and of raw structs that hold <c>T?</c> fields, written from memory whose
    /// padding and absent values hold garbage: the bytes are the slots built one by one (the flag, zeros up to T's
    /// alignment, T; zeros for an element without a value), whatever kernel the stride, the run's length, the
    /// destination's place in a cache line and the CPU's instruction sets select. The test matrix runs this file with
    /// AVX-512, without it, without AVX2 and without SIMD.
    /// </summary>
    [TestClass]
    public class NullableRunTests
    {
        private static Type Tree(Type open, Type leaf, int leaves) => leaves == 1
            ? leaf
            : open.MakeGenericType(Tree(open, leaf, leaves / 2), Tree(open, leaf, leaves - leaves / 2));

        private static void Invoke(string method, Type type, params object[] arguments)
        {
            try
            {
                typeof(NullableRunTests).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(type).Invoke(null, arguments);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            }
        }

        // Run lengths in elements: the first few, and those whose bytes end on both sides of one, two, three and
        // four 64-byte vectors, of a period of five, and of a run long enough for every loop to turn.
        private static int[] Counts(int stride)
        {
            var counts = new SortedSet<int> { 1, 2, 3, 4, 5, 7 };
            foreach (int bytes in new[] { 16, 32, 48, 64, 128, 192, 256, 320, 384, 700, 1024, 1500 })
            {
                counts.Add(Math.Max(1, (bytes - 1) / stride));
                counts.Add(bytes / stride + 1);
                counts.Add(bytes / stride + 2);
            }

            return counts.ToArray();
        }

        private static readonly int[] FewOffsets = { 4, 12, 33 };

        private static readonly int[] EveryOffset = Enumerable.Range(0, 64).ToArray();

        /// <summary>
        /// One T as the wire holds it (<paramref name="clean"/>: padding zero, a Nullable without a value zero) and
        /// the same value as memory may hold it (<paramref name="dirty"/>: garbage in both).
        /// </summary>
        private static void Value<T>(Random random, Span<byte> clean, Span<byte> dirty) where T : unmanaged
        {
            var info = NinoLayout<T>.Info;
            random.NextBytes(clean);
            int[] absent = info.Absent ?? Array.Empty<int>();
            for (int i = 0; i < clean.Length; i++)
                if (info.Mask != null)
                    clean[i] &= info.Mask[i];
            // Outer values first: a flag inside a value without one is zero with it.
            for (int i = 0; i < absent.Length; i += 3)
            {
                clean[absent[i]] = (byte)(clean[absent[i]] != 0 && random.Next(3) != 0 ? 1 : 0);
                if (clean[absent[i]] == 0)
                    clean.Slice(absent[i + 1], absent[i + 2]).Clear();
            }

            clean.CopyTo(dirty);
            for (int i = 0; i < dirty.Length; i++)
                if (info.Mask != null && info.Mask[i] == 0)
                    dirty[i] = (byte)random.Next(1, 256);
            for (int i = 0; i < absent.Length; i += 3)
                if (clean[absent[i]] == 0)
                    for (int at = absent[i + 1]; at < absent[i + 1] + absent[i + 2]; at++)
                        dirty[at] = (byte)random.Next(1, 256);
        }

        /// <summary>The memory of an array's elements (a <c>T?</c> is not a type <c>MemoryMarshal.AsBytes</c> takes).</summary>
        private static Span<byte> Memory<TElement>(TElement[] array) => array.Length == 0
            ? default
            : MemoryMarshal.CreateSpan(ref Unsafe.As<TElement, byte>(ref array[0]), array.Length * Unsafe.SizeOf<TElement>());

        private static byte[] WithCount(int count, byte[] elements)
        {
            var bytes = new byte[4 + elements.Length];
            BitConverter.TryWriteBytes(bytes, count);
            elements.CopyTo(bytes, 4);
            return bytes;
        }

        private static void WritesAt<T>(T value, byte[] expected, int[] offsets, string what)
        {
            using var writer = new NinoArrayBufferWriter(expected.Length + 256);
            foreach (int offset in offsets)
            {
                writer.ResetWrittenCount();
                writer.GetSpan(64).Slice(0, offset).Fill(0xEE);
                writer.Advance(offset);
                NinoSerializer.Serialize(value, writer);
                Assert.IsTrue(writer.WrittenSpan.Slice(offset).SequenceEqual(expected), $"{what}, {offset} bytes into the buffer");
                foreach (byte before in writer.WrittenSpan.Slice(0, offset))
                    Assert.AreEqual((byte)0xEE, before, $"{what}: the bytes before");
            }
        }

        private static void NullableRuns<T>(int[] offsets) where T : unmanaged
        {
            if (!NinoNullables<T>.Raw)
                return;
            int size = Unsafe.SizeOf<T>(), stride = Unsafe.SizeOf<T?>();
            var random = new Random(stride * 31 + size);
            foreach (int count in Counts(stride))
            for (int pattern = 0; pattern < 3; pattern++)
            {
                var clean = new byte[count * stride];
                var dirty = new T?[count];
                var dirtyBytes = Memory(dirty);
                for (int i = 0; i < dirtyBytes.Length; i++)
                    dirtyBytes[i] = (byte)random.Next(1, 256);
                for (int i = 0; i < count; i++)
                {
                    bool has = pattern == 0 ? i % 2 == 0 : pattern == 1 ? i % 3 == 2 : i % 7 != 3;
                    dirtyBytes[i * stride] = has ? (byte)1 : (byte)0;
                    if (!has)
                        continue;
                    clean[i * stride] = 1;
                    Value<T>(random, clean.AsSpan(i * stride + stride - size, size),
                        dirtyBytes.Slice(i * stride + stride - size, size));
                }

                string what = $"{typeof(T).Name}?[{count}] (stride {stride}), pattern {pattern}";
                byte[] expected = WithCount(count, clean);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(dirty), what);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(new List<T?>(dirty)), "List of " + what);
                WritesAt(dirty, expected, pattern == 0 ? offsets : FewOffsets, what);
                var read = NinoDeserializer.Deserialize<T?[]>(expected);
                Assert.IsTrue(Memory(read).SequenceEqual(clean), "read back, " + what);
            }
        }

        private static void StructRuns<T>(int[] offsets) where T : unmanaged
        {
            if (!NinoLayout<T>.IsCanonical)
                return;
            int size = Unsafe.SizeOf<T>();
            var random = new Random(size);
            foreach (int count in Counts(size))
            {
                var clean = new byte[count * size];
                var dirty = new T[count];
                var dirtyBytes = MemoryMarshal.AsBytes(dirty.AsSpan());
                for (int i = 0; i < count; i++)
                    Value<T>(random, clean.AsSpan(i * size, size), dirtyBytes.Slice(i * size, size));
                string what = $"{typeof(T).Name}[{count}] ({size} bytes)";
                byte[] expected = WithCount(count, clean);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(dirty), what);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(new List<T>(dirty)), "List of " + what);
                WritesAt(dirty, expected, offsets, what);
                var read = NinoDeserializer.Deserialize<T[]>(expected);
                Assert.IsTrue(MemoryMarshal.AsBytes(read.AsSpan()).SequenceEqual(clean), "read back, " + what);
            }
        }

        [TestMethod]
        public void RawNullableRunsOfEveryStrideWriteTheirSlots()
        {
            // Strides 3 to 144 in steps of one byte (a flag and 2 to 143 bytes), of 4 (ints) and of 8 (longs).
            for (int bytes = 2; bytes <= 143; bytes++)
                Invoke(nameof(NullableRuns), Tree(typeof(Packed<,>), typeof(byte), bytes), FewOffsets);
            for (int ints = 1; ints <= 35; ints++)
                Invoke(nameof(NullableRuns), Tree(typeof(Aligned<,>), typeof(int), ints), FewOffsets);
            for (int longs = 1; longs <= 17; longs++)
                Invoke(nameof(NullableRuns), Tree(typeof(Aligned<,>), typeof(long), longs), FewOffsets);
        }

        [TestMethod]
        public void RawNullableRunsWriteTheirSlotsAtEveryPlaceInACacheLine()
        {
            NullableRuns<byte>(EveryOffset);
            NullableRuns<short>(EveryOffset);
            NullableRuns<int>(EveryOffset);
            NullableRuns<long>(EveryOffset);
            NullableRuns<decimal>(EveryOffset);
            NullableRuns<Guid>(EveryOffset);
#if NET8_0_OR_GREATER
            NullableRuns<Int128>(EveryOffset);
#endif
            NullableRuns<PaddedPlain>(EveryOffset);
            foreach (int bytes in new[] { 2, 5, 11, 39, 71, 143 })
                Invoke(nameof(NullableRuns), Tree(typeof(Packed<,>), typeof(byte), bytes), EveryOffset);
            foreach (int longs in new[] { 3, 4, 5, 7, 8, 9 })
                Invoke(nameof(NullableRuns), Tree(typeof(Aligned<,>), typeof(long), longs), EveryOffset);
        }

        [TestMethod]
        public void Raw24ByteNullableWritesCoverEveryPresencePatternAcrossPeriods()
        {
            Write24BytePatterns<decimal>();
            Write24BytePatterns<Aligned<long, long>>();
            Write24BytePatterns<Aligned<long, byte>>();
        }

        private static void Write24BytePatterns<T>() where T : unmanaged =>
            WritePresencePatterns<T>(24, new[] { 3, 4, 5, 7, 8, 9, 31, 32, 33, 63, 64, 65 });

        [TestMethod]
        public void RawNullableWritesCoverVectorAndBatchBoundaries()
        {
            int[] counts = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 15, 16, 17 };
            WritePresencePatterns<int>(8, counts);
            WritePresencePatterns<long>(16, counts);
            WritePresencePatterns<Aligned<int, Aligned<int, int>>>(16, counts);
            WritePresencePatterns<Aligned<long, long>>(24, counts);
        }

        private static void WritePresencePatterns<T>(int stride, int[] counts) where T : unmanaged
        {
            Assert.AreEqual(stride, NinoNullables<T>.Stride);
            if (!NinoNullables<T>.Raw)
                return;

            int size = Unsafe.SizeOf<T>();
            var random = new Random(size);
            // Every eight-slot window includes every presence pattern, including windows crossing a batch boundary.
            foreach (int count in counts)
            for (int pattern = 0; pattern < (1 << Math.Min(count, 8)); pattern++)
            {
                var clean = new byte[count * stride];
                var dirty = new T?[count];
                var dirtyBytes = Memory(dirty);
                dirtyBytes.Fill(0xCD);
                for (int i = 0; i < count; i++)
                {
                    int slot = i * stride;
                    byte flag = (byte)((pattern >> (i % 8)) & 1);
                    dirtyBytes[slot] = clean[slot] = flag;
                    if (flag != 0)
                        Value<T>(random, clean.AsSpan(slot + stride - size, size),
                            dirtyBytes.Slice(slot + stride - size, size));
                }

                string what = $"{typeof(T).Name}?[{count}], pattern {pattern:X2}";
                byte[] expected = WithCount(count, clean);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(dirty), what);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(new List<T?>(dirty)), "List of " + what);
                WritesAt(dirty, expected, FewOffsets, what);

                if (NinoNullables<T>.InPlace)
                {
                    NinoNullables<T>.WriteSlots(ref MemoryMarshal.GetReference(dirtyBytes), dirty);
                    Assert.IsTrue(dirtyBytes.SequenceEqual(clean), "in place, " + what);
                }
            }
        }

        [TestMethod]
        public void RawStructsHoldingNullablesWriteZerosForAbsentValues()
        {
            StructRuns<OneNullable>(EveryOffset);
            StructRuns<TwoNullables>(EveryOffset);
            StructRuns<ByteNullables>(EveryOffset);
            StructRuns<TwelveBytes>(EveryOffset);
            StructRuns<NineBytes>(EveryOffset);
            StructRuns<GuidNullable>(EveryOffset);
            StructRuns<DecimalNullable>(EveryOffset);
            StructRuns<SixNullables>(EveryOffset);
            StructRuns<HoldsNullables>(EveryOffset);
            StructRuns<NestsNullables>(EveryOffset);
            StructRuns<NullableOfNullables>(EveryOffset);
            StructRuns<NullableThreeDeep>(EveryOffset);
            StructRuns<FarNullable>(EveryOffset);
        }

        [TestMethod]
        public void RawNullableRunsOfStructsHoldingNullablesWriteTheirSlots()
        {
            NullableRuns<OneNullable>(EveryOffset);
            NullableRuns<TwoNullables>(EveryOffset);
            NullableRuns<ByteNullables>(EveryOffset);
            NullableRuns<TwelveBytes>(EveryOffset);
            NullableRuns<NineBytes>(EveryOffset);
            NullableRuns<HoldsNullables>(EveryOffset);
            NullableRuns<NullableOfNullables>(EveryOffset);
            NullableRuns<FarNullable>(EveryOffset);
        }

        private static void ReusedRuns<T>(Func<int, T> make) where T : struct
        {
            foreach (int length in new[] { 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 33, 65, 127, 128, 129, 200, 257, 1000 })
            {
                var values = Enumerable.Range(0, length).Select(i => i % 5 == 0 ? (T?)null : make(i)).ToArray();
                byte[] bytes = NinoSerializer.Serialize(values);
                var target = Enumerable.Repeat((T?)make(-1), length).ToArray();
                var same = target;
                NinoDeserializer.Deserialize(bytes, ref target);
                Assert.AreSame(same, target);
                CollectionAssert.AreEqual(values, target, $"array, length {length}");
                var list = Enumerable.Repeat((T?)make(-1), length).ToList();
                NinoDeserializer.Deserialize(bytes, ref list);
                CollectionAssert.AreEqual(values, list, $"list, length {length}");
            }
        }

        /// <summary>Raw T? runs read into storage that already holds elements (the lined check-and-copy on x64).</summary>
        [TestMethod]
        public void RawNullableRunsReadIntoExistingStorage()
        {
            ReusedRuns(i => i);
            ReusedRuns(i => (long)i * 3);
            ReusedRuns(i => (short)i);
            ReusedRuns(i => i * 0.5);
            ReusedRuns(i => (byte)i);
            ReusedRuns(i => new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10));
            ReusedRuns(i => new Aligned<long, Aligned<long, long>> { A = i, B = new Aligned<long, long> { A = 1, B = -i } });
        }

        [TestMethod]
        public void Raw24ByteNullableRunsReadIntoExistingStorage()
        {
            Reused24ByteRuns(i => (i - 150) * 1.25m);
            Reused24ByteRuns(i => new Aligned<long, long> { A = i, B = -10L * i });
        }

        private static void Reused24ByteRuns<T>(Func<int, T> make) where T : unmanaged
        {
            Assert.AreEqual(24, NinoNullables<T>.Stride);
            foreach (int length in new[] { 1, 2, 3, 4, 5, 8, 11, 127, 128, 129, 257 })
            {
                // A three-vector group has up to eight flags. Repeat every eight-bit presence pattern.
                var values = new T?[length];
                var target = new T?[length];
                var list = new List<T?>(target);
                for (int pattern = 0; pattern < 256; pattern++)
                {
                    for (int i = 0; i < length; i++)
                        values[i] = (pattern & (1 << (i % 8))) == 0 ? null : make(i);

                    byte[] bytes = NinoSerializer.Serialize(values);
                    var sameArray = target;
                    var sameList = list;
                    NinoDeserializer.Deserialize(bytes, ref target);
                    NinoDeserializer.Deserialize(bytes, ref list);
                    Assert.AreSame(sameArray, target);
                    Assert.AreSame(sameList, list);
                    CollectionAssert.AreEqual(values, target);
                    CollectionAssert.AreEqual(values, list);
                }
            }
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(3)]
        [DataRow(8)]
        [DataRow(127)]
        [DataRow(128)]
        [DataRow(129)]
        [DataRow(257)]
        public void Invalid24ByteNullableRunsPreserveDiagnostics(int length)
        {
            var values = Enumerable.Range(0, length).Select(i => (decimal?)i).ToArray();
            byte[] data = NinoSerializer.Serialize(values);
            foreach (int bad in new[] { 0, length / 2, length - 1 })
            {
                int offset = 4 + bad * 24;
                data[offset] = 0x80;
                var expected = Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<decimal?[]>(data));
                var target = (decimal?[])values.Clone();
                var list = values.ToList();
                Assert.AreEqual(expected.Message,
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref target)).Message);
                Assert.AreEqual(expected.Message,
                    Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref list)).Message);
                if (NinoNullables<decimal>.Raw)
                    Assert.IsTrue(target.All(value => value == null));
                else
                    CollectionAssert.AreEqual(values, target);
                if (NinoNullables<decimal>.Raw && ListAccess.Direct)
                    Assert.IsTrue(list.All(value => value == null));
                else
                    CollectionAssert.AreEqual(values, list);
                data[offset] = 1;
            }

            foreach (int cut in new[] { 4, 4 + (length / 2) * 24, data.Length - 1 })
            {
                var target = (decimal?[])values.Clone();
                var list = values.ToList();
                byte[] truncated = data.AsSpan(0, cut).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(truncated, ref target));
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(truncated, ref list));
                CollectionAssert.AreEqual(values, target);
                CollectionAssert.AreEqual(values, list);
            }
        }

#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        [TestMethod, DoNotParallelize]
        public void NullableWritesClearPaddingAndAbsenceAtTheGuardPage()
        {
            CheckGuardedWrites<int>(8);
            CheckGuardedWrites<long>(16);
            CheckGuardedWrites<Guid>(20);
            CheckGuardedWrites<decimal>(24);
        }

        private static void CheckGuardedWrites<T>(int stride) where T : unmanaged
        {
            if (!NinoNullables<T>.Raw || NinoNullables<T>.Stride != stride)
                return;

            int size = Unsafe.SizeOf<T>();
            var random = new Random(size);
            foreach (int count in new[] { 1, 2, 3, 4, 5, 7, 8, 9, 31, 32, 33, 63, 64, 65 })
            for (int pattern = 0; pattern < 16; pattern++)
            {
                var input = new byte[count * stride];
                var expected = new byte[input.Length];
                var output = new byte[input.Length + 2];
                input.AsSpan().Fill(0xCD);
                output[0] = output[^1] = 0xA5;
                for (int i = 0; i < count; i++)
                {
                    int at = i * stride;
                    byte present = (byte)((pattern >> ((i + i / 4) % 4)) & 1);
                    input[at] = expected[at] = present;
                    if (present != 0)
                        Value<T>(random, expected.AsSpan(at + stride - size, size),
                            input.AsSpan(at + stride - size, size));
                }

                var guarded = GuardedMemory.AtEnd(input);
                if (guarded.IsEmpty)
                    Assert.Inconclusive("Guard pages are unavailable.");

                var slots = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<byte, T?>(ref guarded[0]), count);
                NinoNullables<T>.WriteSlots(ref output[1], slots);
                Assert.IsTrue(expected.AsSpan().SequenceEqual(output.AsSpan(1, expected.Length)));
                Assert.AreEqual((byte)0xA5, output[0]);
                Assert.AreEqual((byte)0xA5, output[^1]);

                // The guard is shared, so move it to the output only after testing the input boundary.
                var target = GuardedMemory.AtEnd(input);
                slots = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<byte, T?>(ref input[0]), count);
                NinoNullables<T>.WriteSlots(ref target[0], slots);
                Assert.IsTrue(expected.AsSpan().SequenceEqual(target));
            }
        }

        [TestMethod]
        [DoNotParallelize]
        public void Lined24ByteKernelCoversEveryPhaseWithinThePayload()
        {
            CheckLined24(16);
            CheckLined24(32);
            CheckLined24(64);
        }

        private static void CheckLined24(int width)
        {
            const int stride = 24;
            var pass = NinoCheckPass.ForFlags<CheckedCopy>(stride, width);
            const int length = 17;
            Span<byte> payload = stackalloc byte[length * stride];
            Span<byte> buffer = stackalloc byte[payload.Length + 65];
            payload.Fill(0xFE); // Bits outside presence bytes must pass through untouched.
            for (int i = 0; i < length; i++)
                payload[i * stride] = (byte)(i % 2);
            var guarded = GuardedMemory.AtEnd(payload);
            Span<byte> source = guarded.IsEmpty ? payload : guarded;
            ref byte first = ref MemoryMarshal.GetReference(source);

            for (int offset = 1; offset <= width; offset++)
            {
                var target = buffer.Slice(offset, payload.Length);
                ref byte destination = ref MemoryMarshal.GetReference(target);
                buffer.Fill(0xCD);
                Assert.IsTrue(pass.TryCopy(ref destination, ref first, (nuint)source.Length));
                Assert.IsTrue(source.SequenceEqual(target));
                Assert.AreEqual((byte)0xCD, buffer[offset - 1]);
                Assert.AreEqual((byte)0xCD, buffer[offset + target.Length]);

                for (int i = 0; i < length; i++)
                {
                    source[i * stride] = 0x80;
                    Assert.IsFalse(pass.TryCopy(ref destination, ref first, (nuint)source.Length),
                        $"width {width}, offset {offset}, flag {i}");
                    source[i * stride] = (byte)(i % 2);
                }
            }
        }
#endif

        /// <summary>
        /// A run of raw T? with an invalid presence byte throws wherever the byte lies, and the run is cleared first,
        /// so neither a collection read into nor a new array allocated uninitialized (Memory, List) is left with the
        /// invalid byte or stale memory.
        /// </summary>
        [TestMethod]
        public void InvalidPresenceInARunThrowsAndLeavesNoInvalidOrStaleBytes()
        {
            foreach (int length in new[] { 5, 127, 128, 129, 200, 1000 })
            foreach (int bad in new[] { 0, 1, length / 2, length - 1 })
            {
                var values = Enumerable.Range(0, length).Select(i => i % 3 == 0 ? (long?)null : i).ToArray();
                byte[] bytes = NinoSerializer.Serialize(values);
                bytes[4 + bad * 16] = 2;
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<long?[]>(bytes));
                var list = Enumerable.Repeat((long?)-1, length).ToList();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref list));
                var target = new long?[length];
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref target));
                Memory<long?> memory = default;
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(bytes, ref memory));
                foreach (var held in new[] { list.ToArray(), target })
                    for (int i = 0; i < held.Length; i++)
                    {
                        byte flag = Unsafe.As<long?, byte>(ref held[i]);
                        Assert.IsTrue(flag <= 1, $"length {length}, bad {bad}: element {i} holds flag {flag}");
                    }

                // A new array that the read published before rejecting the data holds zeros, not the heap's memory.
                // Spans have no IndexOfAnyExcept in netstandard2.1, which this suite also compiles for.
                var published = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<long?, byte>(ref MemoryMarshal.GetReference(memory.Span)), memory.Length * 16);
                for (int i = 0; i < published.Length; i++)
                    Assert.AreEqual((byte)0, published[i],
                        $"length {length}, bad {bad}: the new array holds stale byte {published[i]} at {i}");
            }
        }
    }
}
