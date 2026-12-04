#if NINO_BURST
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AOT;
using Nino.Burst;
using Nino.Core;
using NUnit.Framework;
using Unity.Burst;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;
using Random = System.Random;

namespace Test.Runtime.Burst
{
    /// <summary>A raw struct with padding (2 + 6 + 8 bytes): arrays of it are written by the masked copy.</summary>
    public struct PaddedRaw
    {
        public short A;
        public long B;
    }

    /// <summary>A <c>[NinoUtf8]</c> string, which the UTF-8 kernels (NarrowAscii, WidenAscii) serve.</summary>
    [NinoType]
    public partial class Utf8Text
    {
        [NinoUtf8] public string Text;

        public override bool Equals(object obj) => obj is Utf8Text other && other.Text == Text;
        public override int GetHashCode() => Text?.GetHashCode() ?? 0;
    }

    /// <summary>
    /// The Burst kernels (Nino.Burst) against Nino.Core's scalar paths: the same bytes with the kernels registered and
    /// without, for every kernel kind and lengths around each threshold. Run in play mode and in an IL2CPP player
    /// (Burst AOT), and in edit mode through Test.Editor.Burst.BurstKernelsInEditMode. Their speed is measured by
    /// BurstBenchmark, in the release benchmark's player only.
    /// </summary>
    [BurstCompile]
    public unsafe class BurstKernelTests
    {
        private static readonly int[] Lengths = { 0, 1, 2, 15, 16, 17, 31, 32, 33, 47, 63, 64, 65, 100, 1000 };

        [OneTimeSetUp]
        public void Compile()
        {
            Assert.IsTrue(BurstCompiler.IsEnabled, "Burst is off");
            Assert.IsTrue(NinoBurst.Register(), "the kernels did not register");
            // SSSE3, AVX2 or AArch64 Neon; 0 would be the scalar branch (or managed code, not Burst's).
            Assert.AreNotEqual(0, NinoBurst.Isa);
            // Nino.Core calls each kernel through its function pointer.
            Assert.IsTrue(NinoBurst.Registered);
            Assert.IsTrue(NinoKernels.Current.Permute != null && NinoKernels.Current.Interleave32 != null &&
                          NinoKernels.Current.NormalizeBoolSlots != null && NinoKernels.Current.NullableSlots != null &&
                          NinoKernels.Current.Narrow != null &&
                          NinoKernels.Current.Widen != null && NinoKernels.Current.NarrowAscii != null &&
                          NinoKernels.Current.WidenAscii != null, "a kernel is missing");
            Debug.Log($"Nino Burst kernels: instruction set {NinoBurst.IsaName}");
        }

        [OneTimeTearDown]
        public void Restore() => NinoBurst.Register();

        /// <summary>Every instruction set the kernels take on this machine: SSSE3 and AVX2 on an AVX2 CPU.</summary>
        private static int[] Tiers
        {
            get
            {
                Assert.IsTrue(NinoBurst.Register());
                return NinoBurst.Isa == NinoBurst.Avx2 ? new[] { NinoBurst.Ssse3, NinoBurst.Avx2 } : new[] { NinoBurst.Isa };
            }
        }

        private static NinoKernels Use(int tier)
        {
            Assert.IsTrue(NinoBurst.Register(tier));
            return NinoKernels.Current;
        }

        [Test]
        public void PermuteMatchesTheScalarReference()
        {
            foreach (int tier in Tiers)
                Permute(Use(tier), NinoBurst.IsaName);
        }

        private static void Permute(NinoKernels kernels, string tier)
        {
            var random = new Random(1);
            for (int trial = 0; trial < 4000; trial++)
            {
                // Half the values of up to 16 bytes, the ones the AVX2 path takes two or more a vector.
                int most = trial % 2 == 0 ? 17 : 65;
                int from = random.Next(1, most), to = random.Next(1, most);
                int count = trial % 4 == 0 ? random.Next(0, 1200) : random.Next(0, 70);
                var table = new byte[to];
                for (int j = 0; j < to; j++)
                    table[j] = random.Next(5) == 0 ? (byte)0xFF : (byte)random.Next(from);
                var source = new byte[from * count + 1];
                random.NextBytes(source);
                // Guard bytes after each destination: nothing may be written past the values.
                var burst = new byte[to * count + 64];
                random.NextBytes(burst);
                var scalar = (byte[])burst.Clone();
                fixed (byte* s = source, b = burst, c = scalar, t = table)
                {
                    kernels.Permute(s, from, b, to, t, count);
                    NinoKernels.PermuteScalar(s, from, c, to, t, count);
                }

                if (!burst.SequenceEqual(scalar))
                    Assert.Fail($"{tier}: permute of {count} values, {from} to {to} bytes");
            }
        }

        [Test]
        public void NullableBoolSlotsMatchTheScalarPrefix()
        {
            foreach (int tier in Tiers)
            foreach (int count in Lengths)
            foreach (bool invalid in new[] { false, true })
            {
                var kernels = Use(tier);
                var source = new byte[1 + count * 2];
                for (int i = 0; i < count; i++)
                {
                    source[1 + i * 2] = i % 3 == 0 ? (byte)0 : (byte)1;
                    source[2 + i * 2] = i % 3 == 0 ? (byte)0x7F : (byte)(i % 2);
                }
                if (invalid && count != 0)
                {
                    int at = count / 2;
                    source[1 + at * 2] = 1;
                    source[2 + at * 2] = 2;
                }
                var actual = Enumerable.Repeat((byte)0xA5, source.Length + 16).ToArray();
                var expected = (byte[])actual.Clone();
                fixed (byte* from = source, into = actual, scalar = expected)
                {
                    int expectedDone = NinoKernels.NormalizeBoolSlotsScalar(from + 1, scalar + 1, count);
                    int done = kernels.NormalizeBoolSlots(from + 1, into + 1, count);
                    Assert.GreaterOrEqual(done, 0);
                    Assert.LessOrEqual(done, expectedDone);
                    done += NinoKernels.NormalizeBoolSlotsScalar(from + 1 + done * 2,
                        into + 1 + done * 2, count - done);
                    Assert.AreEqual(expectedDone, done);
                }
                CollectionAssert.AreEqual(expected, actual);
            }
        }

        [Test]
        public void NullableSlotsMatchTheScalarReference()
        {
            foreach (int tier in Tiers)
            {
                var kernels = Use(tier);
                foreach (int stride in new[] { 2, 4, 8, 16, 24, 25 })
                for (int count = 0; count <= 65; count++)
                    Assert.IsTrue(NinoBurst.NullableSlotsMatch(kernels, stride, count),
                        $"{NinoBurst.IsaName}: {count} nullable slots of {stride} bytes");
            }
        }

        [Test]
        public void NarrowAndWidenMatchTheScalarReference()
        {
            foreach (int tier in Tiers)
                NarrowAndWiden(Use(tier), NinoBurst.IsaName);
        }

        private static void NarrowAndWiden(NinoKernels kernels, string tier)
        {
            var random = new Random(2);
            for (int n = 16; n < 600; n++)
            for (int bad = -1; bad < n; bad += Math.Max(1, n / 4))
            {
                var chars = new char[n];
                for (int j = 0; j < n; j++)
                    chars[j] = (char)random.Next(256);
                if (bad >= 0)
                    chars[bad] = (char)(0x100 + random.Next(0xD700));
                var burst = new byte[n + 16];
                var scalar = new byte[n + 16];
                bool narrowed, expected;
                fixed (char* c = chars)
                fixed (byte* b = burst, s = scalar)
                {
                    narrowed = kernels.Narrow((ushort*)c, b, n) != 0;
                    expected = NinoKernels.NarrowScalar(c, s, n);
                }

                Assert.AreEqual(expected, narrowed, $"{tier}: narrow {n}, bad at {bad}");
                if (expected)
                    CollectionAssert.AreEqual(scalar, burst, $"{tier}: narrow {n}");
            }

            for (int n = 16; n < 600; n++)
            {
                var bytes = new byte[n];
                random.NextBytes(bytes);
                var burst = new char[n + 8];
                var scalar = new char[n + 8];
                fixed (byte* p = bytes)
                fixed (char* b = burst, s = scalar)
                {
                    kernels.Widen(p, (ushort*)b, n);
                    NinoKernels.WidenScalar(p, s, n);
                }

                CollectionAssert.AreEqual(scalar, burst, $"{tier}: widen {n}");
            }
        }

        [Test]
        public void AsciiKernelsMatchTheScalarReference()
        {
            foreach (int tier in Tiers)
                Ascii(Use(tier), NinoBurst.IsaName);
        }

        private static void Ascii(NinoKernels kernels, string tier)
        {
            var random = new Random(4);
            for (int n = 0; n < 600; n++)
            for (int bad = -1; bad < n; bad += Math.Max(1, n / 5))
            {
                // Chars from U+0080 (the first not ASCII) up, and bytes from 0x80: where each kernel must stop.
                var chars = new char[n];
                var bytes = new byte[n];
                for (int j = 0; j < n; j++)
                {
                    chars[j] = (char)random.Next(128);
                    bytes[j] = (byte)random.Next(128);
                }

                if (bad >= 0)
                {
                    chars[bad] = (char)(bad % 2 == 0 ? 0x80 : random.Next(0x80, 0x10000));
                    bytes[bad] = (byte)(bad % 2 == 0 ? 0x80 : random.Next(0x80, 0x100));
                }

                var burst = new byte[n + 16];
                var scalar = new byte[n + 16];
                var burstChars = new char[n + 8];
                var scalarChars = new char[n + 8];
                int narrowed, expected, widened, expectedWidened;
                fixed (char* c = chars, bc = burstChars, sc = scalarChars)
                fixed (byte* p = bytes, b = burst, s = scalar)
                {
                    narrowed = kernels.NarrowAscii((ushort*)c, b, n);
                    expected = NinoKernels.NarrowAsciiScalar(c, s, n);
                    widened = kernels.WidenAscii(p, (ushort*)bc, n);
                    expectedWidened = NinoKernels.WidenAsciiScalar(p, sc, n);
                }

                Assert.AreEqual(expected, narrowed, $"{tier}: narrow ASCII {n}, bad at {bad}");
                CollectionAssert.AreEqual(scalar.Take(expected).ToArray(), burst.Take(expected).ToArray(),
                    $"{tier}: narrow ASCII {n}");
                Assert.IsTrue(burst.Skip(n).All(x => x == 0), $"{tier}: narrow ASCII {n} wrote past the chars");
                Assert.AreEqual(expectedWidened, widened, $"{tier}: widen ASCII {n}, bad at {bad}");
                CollectionAssert.AreEqual(scalarChars.Take(expectedWidened).ToArray(),
                    burstChars.Take(expectedWidened).ToArray(), $"{tier}: widen ASCII {n}");
                Assert.IsTrue(burstChars.Skip(n).All(x => x == 0), $"{tier}: widen ASCII {n} wrote past the bytes");
            }
        }

        [Test]
        public void InvalidUtf8IsRejectedWithTheKernels()
        {
            // 40 ASCII chars: the char count plus one, the byte count, then the bytes (at the end of the type's bytes).
            const int n = 40;
            byte[] valid = NinoSerializer.Serialize(new Utf8Text { Text = new string('a', n) });
            int at = valid.Length - n;
            foreach (int k in new[] { 0, 15, 16, 17, 31, 32, 39 })
            foreach (byte bad in new byte[] { 0x80, 0xC0, 0xE4, 0xFF })
            {
                var bytes = (byte[])valid.Clone();
                bytes[at + k] = bad;
                foreach (int tier in Tiers)
                {
                    Use(tier);
                    Assert.Throws<NinoDataException>(() => NinoDeserializer.Deserialize<Utf8Text>(bytes),
                        $"{NinoBurst.IsaName}: 0x{bad:X2} at {k}");
                }

                NinoBurst.Unregister();
                Assert.Throws<NinoDataException>(() => NinoDeserializer.Deserialize<Utf8Text>(bytes), $"0x{bad:X2} at {k}");
                Assert.IsTrue(NinoBurst.Register());
            }

            // One char fewer than the ASCII bytes: the last byte is left over.
            var shorter = (byte[])valid.Clone();
            shorter[at - 2] = n;
            foreach (int tier in Tiers)
            {
                Use(tier);
                Assert.Throws<NinoDataException>(() => NinoDeserializer.Deserialize<Utf8Text>(shorter), NinoBurst.IsaName);
            }
        }

        /// <summary>The bytes with the kernels and without, and the values read back each way.</summary>
        private static void Same<T>(T value, string what)
        {
            NinoBurst.Unregister();
            byte[] scalar = NinoSerializer.Serialize(value);
            foreach (int tier in Tiers)
            {
                Use(tier);
                byte[] burst = NinoSerializer.Serialize(value);
                CollectionAssert.AreEqual(scalar, burst, $"{NinoBurst.IsaName}: {what}");
                byte[] again = NinoSerializer.Serialize(NinoDeserializer.Deserialize<T>(burst));
                CollectionAssert.AreEqual(scalar, again, $"{NinoBurst.IsaName}: {what}");
            }

            NinoBurst.Unregister();
            CollectionAssert.AreEqual(scalar, NinoSerializer.Serialize(NinoDeserializer.Deserialize<T>(scalar)), what);
            Assert.IsTrue(NinoBurst.Register());
        }

        [Test]
        public void SerializedBytesAreTheSameWithAndWithoutTheKernels()
        {
            var random = new Random(3);
            foreach (int n in Lengths)
            {
                Same(Enumerable.Range(0, n).Select(_ => (random.Next(), (long)random.Next() << 13)).ToArray(),
                    $"(int, long) x {n}");
                Same(Enumerable.Range(0, n).Select(_ => ((byte)random.Next(), random.Next())).ToArray(),
                    $"(byte, int) x {n}");
                Same(Enumerable.Range(0, n)
                        .Select(_ => ((short)random.Next(), (byte)random.Next(), (long)random.Next(), random.Next(2) == 1))
                        .ToArray(), $"(short, byte, long, bool) x {n}");
                Same(Enumerable.Range(0, n)
                        .Select(_ => (random.NextDouble(), (long)random.Next(), random.NextDouble(), (float)random.NextDouble(),
                            (byte)random.Next()))
                        .ToArray(), $"(double, long, double, float, byte) x {n}");
                Same(Enumerable.Range(0, n).Select(i => new PaddedRaw { A = (short)i, B = random.Next() }).ToArray(),
                    $"PaddedRaw x {n}");
                string latin1 = new string(Enumerable.Range(0, n).Select(_ => (char)random.Next(1, 256)).ToArray());
                Same(latin1, $"Latin-1 x {n}");
                Same(latin1 + "中", $"UTF-16 x {n}");
                string ascii = new string(Enumerable.Range(0, n).Select(_ => (char)random.Next(0, 128)).ToArray());
                Same(new Utf8Text { Text = ascii }, $"[NinoUtf8] ASCII x {n}");
                Same(new Utf8Text { Text = ascii + "é中\U0001F600" + ascii }, $"[NinoUtf8] mixed x {n}");
                // An unpaired surrogate is written as U+FFFD with the kernels too.
                Same(new Utf8Text { Text = ascii + "\uD800" + ascii }, $"[NinoUtf8] unpaired surrogate x {n}");
            }
        }

        [Test]
        public void InterleaveWritesRawPairsAndLeavesTheTailToCore()
        {
            foreach (int count in new[] { 3, 4, 7, 8, 9, 12 }.Concat(Lengths))
            {
                var keys = Enumerable.Range(0, count).ToArray();
                var values = keys.Select(i => -13 * i - 1).ToArray();
                int pairs = count & ~3;
                foreach (int tier in Tiers)
                {
                    var kernels = Use(tier);
                    var actual = Enumerable.Repeat((byte)0xCC, count * 8 + 2).ToArray();
                    var expected = (byte[])actual.Clone();
                    for (int i = 0; i < pairs; i++)
                    {
                        Buffer.BlockCopy(keys, i * 4, expected, i * 8 + 1, 4);
                        Buffer.BlockCopy(values, i * 4, expected, i * 8 + 5, 4);
                    }

                    fixed (int* a = keys, b = values)
                    fixed (byte* target = actual)
                        kernels.Interleave32(a, b, target + 1, pairs);
                    CollectionAssert.AreEqual(expected, actual, $"{NinoBurst.IsaName}: {count} pairs");
                }

                var list = new SortedList<uint, float>(count);
                for (int i = 0; i < count; i++)
                    list.Add((uint)i, -i - 0.5f);
                Same(list, $"sorted raw pairs x {count}");
            }
        }

        [Test]
        public void GoldenBytes()
        {
            // 40 (byte, int): the length, then each as its byte and its int, little-endian.
            var values = Enumerable.Range(0, 40).Select(i => ((byte)(i * 3), i * 1000003)).ToArray();
            var expected = new byte[4 + 40 * 5];
            BitConverter.GetBytes(40).CopyTo(expected, 0);
            for (int i = 0; i < 40; i++)
            {
                expected[4 + i * 5] = values[i].Item1;
                BitConverter.GetBytes(values[i].Item2).CopyTo(expected, 4 + i * 5 + 1);
            }

            // 40 (int, long): the length, then each as its int and its long (12 bytes, whatever the memory layout).
            var wide = Enumerable.Range(0, 40).Select(i => (i * 7919, (long)i << 40 | (uint)i)).ToArray();
            var expectedWide = new byte[4 + 40 * 12];
            BitConverter.GetBytes(40).CopyTo(expectedWide, 0);
            for (int i = 0; i < 40; i++)
            {
                BitConverter.GetBytes(wide[i].Item1).CopyTo(expectedWide, 4 + i * 12);
                BitConverter.GetBytes(wide[i].Item2).CopyTo(expectedWide, 4 + i * 12 + 4);
            }

            // 40 Latin-1 chars: the one-byte header 2 * 40 + 1, then a byte each.
            string text = new string(Enumerable.Range(0, 40).Select(i => (char)(0xA0 + i)).ToArray());
            var latin1 = new[] { (byte)(2 * 40 + 1) }.Concat(text.Select(c => (byte)c)).ToArray();
            foreach (int tier in Tiers)
            {
                Use(tier);
                CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values), NinoBurst.IsaName);
                CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<(byte, int)[]>(expected), NinoBurst.IsaName);
                CollectionAssert.AreEqual(expectedWide, NinoSerializer.Serialize(wide), NinoBurst.IsaName);
                CollectionAssert.AreEqual(wide, NinoDeserializer.Deserialize<(int, long)[]>(expectedWide), NinoBurst.IsaName);
                CollectionAssert.AreEqual(latin1, NinoSerializer.Serialize(text), NinoBurst.IsaName);
                Assert.AreEqual(text, NinoDeserializer.Deserialize<string>(latin1), NinoBurst.IsaName);
            }
        }

        // A narrow that claims success and writes every char as 0: what a kernel Burst compiled wrong would do.
        [BurstCompile(CompileSynchronously = true)]
        [MonoPInvokeCallback(typeof(NinoBurst.NarrowFunction))]
        public static int WrongNarrow(ushort* source, byte* destination, int length)
        {
            for (int i = 0; i < length; i++)
                destination[i] = 0;
            return 1;
        }

        [Test]
        public void TheSelfTestLeavesOutAKernelThatWritesOtherBytes()
        {
            Assert.IsTrue(NinoBurst.Register());
            var registered = NinoKernels.Current;
            var kernels = new NinoKernels
            {
                Narrow = (delegate* unmanaged[Cdecl]<ushort*, byte*, int, int>)BurstCompiler
                    .CompileFunctionPointer<NinoBurst.NarrowFunction>(WrongNarrow).Value,
                Widen = registered.Widen,
            };
            LogAssert.Expect(LogType.Warning, new Regex("Burst kernel Narrow wrote other bytes.*Burst .*Unity .*Nino/issues"));
            Assert.IsTrue(NinoBurst.SelfTest(kernels, ""), "the widen kernel passes");
            Assert.IsTrue(kernels.Narrow == null, "the wrong narrow is left out");
            Assert.IsTrue(kernels.Widen == registered.Widen, "the widen kernel is kept");
        }

        [Test]
        public void TheRegisteredKernelsPassTheSelfTest()
        {
            Assert.IsTrue(NinoBurst.Register());
            var registered = NinoKernels.Current;
            var copy = new NinoKernels
            {
                Permute = registered.Permute, Interleave32 = registered.Interleave32,
                NormalizeBoolSlots = registered.NormalizeBoolSlots, NullableSlots = registered.NullableSlots,
                Narrow = registered.Narrow,
                Widen = registered.Widen, NarrowAscii = registered.NarrowAscii, WidenAscii = registered.WidenAscii,
            };
            // Register ran the same test and left out what failed; the setup asserts nothing was left out.
            Assert.IsTrue(NinoBurst.SelfTest(copy, ""));
            Assert.IsTrue(copy.Permute != null && copy.Interleave32 != null && copy.NormalizeBoolSlots != null &&
                          copy.NullableSlots != null && copy.Narrow != null && copy.Widen != null && copy.NarrowAscii != null &&
                          copy.WidenAscii != null, "a kernel failed its self-test");
        }

#if UNITY_EDITOR
        // Burst's JIT turns the throw into a managed exception; in a player it would abort the process.
        [BurstCompile(CompileSynchronously = true)]
        [MonoPInvokeCallback(typeof(NinoBurst.WidenFunction))]
        public static void ThrowingWiden(byte* source, ushort* destination, int length) =>
            throw new InvalidOperationException("broken kernel");

        [Test]
        public void TheSelfTestLeavesOutAKernelThatThrows()
        {
            var kernels = new NinoKernels
            {
                Widen = (delegate* unmanaged[Cdecl]<byte*, ushort*, int, void>)BurstCompiler
                    .CompileFunctionPointer<NinoBurst.WidenFunction>(ThrowingWiden).Value,
            };
            LogAssert.Expect(LogType.Warning, new Regex("Burst kernel Widen threw"));
            Assert.IsFalse(NinoBurst.SelfTest(kernels, ""), "no kernel is left");
            Assert.IsTrue(kernels.Widen == null);
        }
#endif

        [Test]
        public void InvalidBoolsAreRejected()
        {
            var values = Enumerable.Range(0, 64).Select(i => (i, i % 2 == 0)).ToArray();
            byte[] bytes = NinoSerializer.Serialize(values);
            bytes[4 + 33 * 5 + 4] = 2;
            foreach (int tier in Tiers)
            {
                Use(tier);
                Assert.Throws<NinoDataException>(() => NinoDeserializer.Deserialize<(int, bool)[]>(bytes), NinoBurst.IsaName);
            }
        }
    }
}
#endif
