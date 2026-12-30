#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.UnitTests
{
    /// <summary>
    /// NinoUnsafe's block copies: the bytes copied, and nothing around them, for every short size and the ones around each
    /// limit, for runs that share bytes, and at every distance between source and destination modulo 4 KB, where AMD
    /// processors copy downward (4K aliasing).
    /// </summary>
    [TestClass]
    [DoNotParallelize] // GuardedMemory is one for all tests.
    public unsafe class BlockCopyTests
    {
        private static readonly uint[] Sizes = { 65, 129, 200, 1000, 8000, 24000, 32768 };
        private static readonly int[] Gaps = { 0, 4, 36, 64, 132, 1028, 2047, 2048, 4036 };
        private static readonly int[] Shifts = { 0, 8, 40 };

        private delegate void CopyFn(ref byte destination, ref byte source, uint size);

        private static readonly CopyFn[] Copies =
        {
            (ref byte d, ref byte s, uint n) => NinoUnsafe.Copy(ref d, ref s, n),
            (ref byte d, ref byte s, uint n) => NinoUnsafe.CopyToNew(ref d, ref s, n),
        };

        // Every size up to three rounds of the widest loop, and those around the limits of the loops and of Memmove.
        private static IEnumerable<int> EverySize() => Enumerable.Range(0, 3 * 256 + 2).Concat(
            new[] { 1023, 1024, 1025, 4095, 4096, 4097, 6143, 6144, 6145, 32767, 32768, 32769, 65535, 65536 });

        [TestMethod]
        public void EverySizeCopiesItsBytesAndNoOthers()
        {
            const int around = 64;
            const byte other = 0xA5;
            var random = new Random(11);
            var target = new byte[around + 64 + 65536 + around];
            foreach (int size in EverySize())
            {
                var bytes = new byte[size];
                random.NextBytes(bytes);
                for (int shift = 0; shift < 64; shift += size < 1023 ? 5 : 21)
                foreach (CopyFn copy in Copies)
                foreach (bool atEnd in new[] { false, true })
                {
                    // Against an inaccessible page: a load outside the source ends the test run.
                    Span<byte> source = atEnd ? GuardedMemory.AtEnd(bytes) : GuardedMemory.AtStart(bytes);
                    if (source.Length != size)
                        source = bytes;
                    int start = around + shift;
                    Span<byte> run = target.AsSpan(start - around, size + 2 * around);
                    run.Fill(other);
                    copy(ref target[start], ref MemoryMarshal.GetReference(source), (uint)size);
                    string at = $"size {size}, shift {shift}";
                    Assert.IsTrue(run.Slice(around, size).SequenceEqual(bytes), at);
                    Assert.AreEqual(-1, run.Slice(0, around).IndexOfAnyExcept(other), at + ": before the block");
                    Assert.AreEqual(-1, run.Slice(around + size).IndexOfAnyExcept(other), at + ": behind the block");
                }
            }
        }

        private static readonly int[] Distances =
            { -300, -129, -65, -64, -33, -32, -17, -16, -15, -8, -3, -1, 0, 1, 3, 8, 15, 16, 17, 32, 33, 64, 65, 129, 300 };

        [TestMethod]
        public void RunsThatShareBytesCopyWhatTheSourceHeld()
        {
            const int around = 512;
            var memory = new byte[2 * around + 65536];
            var random = new Random(12);
            foreach (int size in EverySize())
            foreach (int distance in Distances)
            foreach (CopyFn copy in Copies)
            {
                random.NextBytes(memory.AsSpan(0, 2 * around + size));
                byte[] before = memory.AsSpan(around, size).ToArray();
                copy(ref memory[around + distance], ref memory[around], (uint)size);
                Assert.IsTrue(memory.AsSpan(around + distance, size).SequenceEqual(before), $"size {size}, distance {distance}");
            }
        }

        [TestMethod]
        [DataRow(20)]
        [DataRow(100)]
        [DataRow(200)]
        [DataRow(1000)]
        [DataRow(5000)]
        [DataRow(70000)]
        public void ReadsIntoStorageThatHoldsTheirInput(int count)
        {
            byte[] values = Enumerable.Range(0, count).Select(i => (byte)(i * 7 + i / 256)).ToArray();
            byte[] wire = NinoSerializer.Serialize(new Memory<byte>(values));
            bool[] bools = values.Select(v => v % 3 == 0).ToArray();
            byte[] boolWire = NinoSerializer.Serialize(new Memory<bool>(bools));
            foreach (int distance in Distances)
            {
                const int around = 512;
                int target = around + wire.Length - count + distance;
                var bytes = new byte[2 * around + wire.Length];
                wire.CopyTo(bytes, around);
                var memory = new Memory<byte>(bytes, target, count);
                NinoDeserializer.Deserialize(bytes.AsSpan(around, wire.Length), ref memory);
                Assert.IsTrue(memory.Span.SequenceEqual(values), $"Memory<byte>, distance {distance}");
                Assert.IsTrue(memory.Span == bytes.AsSpan(target, count), "read into the storage given");

                var flags = new bool[2 * around + boolWire.Length];
                boolWire.CopyTo(MemoryMarshal.AsBytes(flags.AsSpan(around)));
                var flagMemory = new Memory<bool>(flags, target, count);
                NinoDeserializer.Deserialize(MemoryMarshal.AsBytes(flags.AsSpan(around, boolWire.Length)), ref flagMemory);
                Assert.IsTrue(flagMemory.Span.SequenceEqual(bools), $"Memory<bool>, distance {distance}");
            }

            // The list's own array holds the input: its values move forward by the length before them.
            var list = new List<byte>(wire);
            var read = list;
            NinoDeserializer.Deserialize(CollectionsMarshal.AsSpan(list), ref read);
            Assert.AreSame(list, read);
            CollectionAssert.AreEqual(values, read);
        }

        [TestMethod]
        public void CopyWritesTheBlockAtEveryGap() => Check(Copies[0]);

#if !NINO_CORE_NETSTANDARD
        // These loops are in Nino.Core's .NET 8+ builds only. Copy takes one of the widths; 64-byte vectors run in
        // software where the CPU has none.
        [TestMethod]
        public void TheLoopOfEveryWidthCopiesEverySize()
        {
            CheckLoop<Vector128<byte>>();
            CheckLoop<Vector256<byte>>();
            CheckLoop<Vector512<byte>>();
        }

        private static void CheckLoop<TVector>() where TVector : struct
        {
            const int around = 1024;
            int width = Unsafe.SizeOf<TVector>();
            var original = new byte[around + 3 * 13 * 64];
            new Random(13).NextBytes(original);
            var memory = new byte[original.Length];
            var expected = new byte[original.Length];
            for (int size = AdvSimd.Arm64.IsSupported ? 4 * width : 2 * width + 1; size < 13 * width; size++)
            for (int shift = 0; shift < width; shift += 5)
            foreach (int distance in new[] { size, size + 7, -size, -size - 7 })
            {
                int source = around + shift;
                original.CopyTo(memory, 0);
                original.CopyTo(expected, 0);
                Array.Copy(original, source, expected, source + distance, size);
                NinoUnsafe.CopyVectors<TVector>(ref memory[source + distance], ref memory[source], (nuint)size);
                if (!memory.AsSpan().SequenceEqual(expected))
                    Assert.Fail($"{width}, size {size}, shift {shift}, distance {distance}");
            }
        }

        [TestMethod]
        public void DownwardCopyWritesTheBlockAtEveryGap()
        {
            if (!Vector512.IsHardwareAccelerated)
                Assert.Inconclusive("64-byte vectors are not accelerated here.");
            Check((ref byte d, ref byte s, uint n) =>
            {
                if (n > 128)
                    NinoUnsafe.CopyVectorsDown(ref d, ref s, n);
                else
                    NinoUnsafe.Copy(ref d, ref s, n);
            });
        }
#endif

        private static void Check(CopyFn copy)
        {
            const int region = 1 << 17;
            byte* memory = (byte*)NativeMemory.AlignedAlloc(region * 2, 4096);
            try
            {
                var random = new Random(7);
                foreach (uint size in Sizes)
                foreach (int gap in Gaps)
                foreach (int shift in Shifts)
                {
                    byte* source = memory + shift;
                    byte* destination = memory + region + shift + gap;
                    new Span<byte>(memory, region * 2).Fill(0xA5);
                    random.NextBytes(new Span<byte>(source, (int)size));
                    copy(ref *destination, ref *source, size);
                    string at = $"size {size}, gap {gap}, shift {shift}";
                    Assert.IsTrue(new Span<byte>(destination, (int)size).SequenceEqual(new Span<byte>(source, (int)size)), at);
                    Assert.AreEqual(0xA5, destination[-1], at);
                    Assert.AreEqual(0xA5, destination[size], at);
                }
            }
            finally
            {
                NativeMemory.AlignedFree(memory);
            }
        }
    }
}
#endif
