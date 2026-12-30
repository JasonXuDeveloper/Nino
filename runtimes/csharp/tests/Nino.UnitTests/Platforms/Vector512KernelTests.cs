#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// The x64 512-bit kernels, called directly. Nino dispatches to them only where <c>NinoSimd.Prefer512</c> holds
/// (AVX-512, not Ice Lake), so CI on Ice Lake runners never reaches them through the public API; these tests need only
/// the instructions, so any AVX-512 host checks them. Each kernel is compared with a scalar reference at the lengths
/// around its vector widths, its source placed against a guard page (<see cref="GuardedMemory"/>) so a read past it
/// crashes, its destination followed by bytes that must stay untouched; kernels that reject data get one invalid
/// element at the first, a middle and the last position. Hosts without the instructions report inconclusive.
/// The narrowing and the widening of text and the moves of pairs are one kernel for every width, so the narrower ones are
/// checked here too, on any host.
/// </summary>
[TestClass]
[DoNotParallelize]
public class Vector512KernelTests
{
    private const byte Sentinel = 0xCC;
    private const int Long = 1031;

    private static void Require(bool supported, string isa)
    {
        if (!supported)
            Assert.Inconclusive($"{isa} is not supported on this host.");
    }

    /// <summary>A copy of <paramref name="data"/> ending at a guard page (one window: the previous copy is gone).</summary>
    private static Span<byte> Guard(ReadOnlySpan<byte> data)
    {
        if (GuardedMemory.AtEnd(new byte[1]).IsEmpty)
            Assert.Inconclusive("Guard pages are unavailable on this platform.");
        return GuardedMemory.AtEnd(data);
    }

    /// <summary>0 to 3, then around one, two and three vectors of each lane count, and a long length.</summary>
    private static int[] Lengths(int minimum, params int[] lanes)
    {
        var set = new SortedSet<int> { 0, 1, 2, 3, Long };
        foreach (int l in lanes)
            foreach (int n in new[] { l - 1, l, l + 1, 2 * l - 1, 2 * l, 2 * l + 1, 3 * l + 1 })
                set.Add(n);
        set.RemoveWhere(n => n < minimum);
        return set.ToArray();
    }

    private static void AssertBytes(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, string what)
    {
        Assert.AreEqual(expected.Length, actual.Length, what);
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
                Assert.Fail($"{what}: byte {i} is {actual[i]:X2}, expected {expected[i]:X2}");
        }
    }

    private static void AssertUntouched(ReadOnlySpan<byte> bytes, string what)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != Sentinel)
                Assert.Fail($"{what}: byte {i} outside the destination was written");
        }
    }

    // NinoSimd.Pairs.cs: keys and values made into pairs and split again, a group of vectors at a time: of one size zipped
    // at every width, of two sizes, one twice the other, in 64-byte vectors. The 64-byte groups run in software where the
    // host has no AVX-512.

    [TestMethod]
    public void PairsOfOneSizeZipAndUnzipAtEveryWidth()
    {
        CheckZips<byte>();
        CheckZips<short>();
        CheckZips<int>();
        CheckZips<long>();
    }

    [TestMethod]
    public void PairsOfTwoSizesMoveIn64ByteVectors()
    {
        CheckPairs<int, long, NinoSimd.PairLines<int, long>>();
        CheckPairs<long, int, NinoSimd.PairLines<long, int>>();
        CheckPairs<long, Guid, NinoSimd.PairLines<long, Guid>>();
        CheckPairs<Guid, long, NinoSimd.PairLines<Guid, long>>();
        CheckPairs<Guid, Vector256<byte>, NinoSimd.PairLines<Guid, Vector256<byte>>>();
        CheckPairs<Vector256<byte>, Guid, NinoSimd.PairLines<Vector256<byte>, Guid>>();
    }

    private static void CheckZips<T>() where T : unmanaged
    {
        if (NinoSimd.HasArm64 || Ssse3.IsSupported)
            CheckPairs<T, T, NinoSimd.PairZip<T, Vector128<byte>, NinoVectors128>>();
        if (Avx2.IsSupported)
            CheckPairs<T, T, NinoSimd.PairZip<T, Vector256<byte>, NinoVectors256>>();
        CheckPairs<T, T, NinoSimd.PairZip<T, Vector512<byte>, NinoVectors512>>();
    }

    private static void CheckPairs<TKey, TValue, TGroup>() where TKey : unmanaged where TValue : unmanaged
        where TGroup : struct, NinoSimd.IPairGroup
    {
        int key = Unsafe.SizeOf<TKey>(), value = Unsafe.SizeOf<TValue>();
        foreach (int count in Lengths(TGroup.Count, TGroup.Count))
        {
            string what = $"{key}+{value}, groups of {TGroup.Count}, x {count}";
            byte[] keys = new byte[count * key], values = new byte[count * value], pairs = new byte[count * (key + value)];
            var random = new Random(count);
            random.NextBytes(keys);
            random.NextBytes(values);
            for (int i = 0; i < count; i++)
            {
                keys.AsSpan(i * key, key).CopyTo(pairs.AsSpan(i * (key + value)));
                values.AsSpan(i * value, value).CopyTo(pairs.AsSpan(i * (key + value) + key));
            }

            // Either source against the guard page in turn.
            foreach (bool keysLast in new[] { false, true })
            {
                var both = Guard((keysLast ? values.Concat(keys) : keys.Concat(values)).ToArray());
                var packed = Room(pairs.Length);
                NinoSimd.MoveGroups<TKey, TValue, TGroup, NinoSimd.PackPairs>(ref both[keysLast ? values.Length : 0],
                    ref both[keysLast ? 0 : keys.Length], ref packed[0], count);
                AssertBytes(pairs, packed.AsSpan(0, pairs.Length), what);
                AssertUntouched(packed.AsSpan(pairs.Length), what);
            }

            byte[] first = Room(keys.Length), second = Room(values.Length);
            NinoSimd.MoveGroups<TKey, TValue, TGroup, NinoSimd.UnpackPairs>(ref first[0], ref second[0],
                ref MemoryMarshal.GetReference(Guard(pairs)), count);
            AssertBytes(keys, first.AsSpan(0, keys.Length), $"keys of {what}");
            AssertBytes(values, second.AsSpan(0, values.Length), $"values of {what}");
            AssertUntouched(first.AsSpan(keys.Length), $"keys of {what}");
            AssertUntouched(second.AsSpan(values.Length), $"values of {what}");
        }

        static byte[] Room(int bytes)
        {
            var room = new byte[bytes + 64];
            room.AsSpan().Fill(Sentinel);
            return room;
        }
    }

    // NinoSimd.Latin1.cs: the narrowing of text, one kernel at every vector width (NarrowGroups, from one group up) and
    // NarrowMedium for 17 to 63 chars, and its widening (WidenGroups, from one group up, and Widen8To15), for Latin-1
    // and for UTF-8 that must be ASCII. Their destinations lie at several offsets from a 64-byte boundary, which their
    // aligned middle stores depend on.

    [TestMethod]
    public void Narrow512NarrowsTextAndStopsBeforeAWideChar()
    {
        Require(Avx512BW.IsSupported, "AVX-512BW");
        AssertNarrows(NinoSimd.NarrowGroups<NinoSimd.NarrowWidth512>, Lengths(128, 32, 64, 128));
    }

    [TestMethod]
    public void NarrowingAtTheOtherWidthsStopsBeforeAWideChar()
    {
        AssertNarrows(NinoSimd.NarrowGroups<NinoSimd.NarrowWidth256>, Lengths(64, 16, 32, 64));
        AssertNarrows(NinoSimd.NarrowGroups<NinoSimd.NarrowWidth128>, Lengths(64, 16, 32, 64));
        foreach (bool mayWiden in new[] { false, true })
            AssertNarrows((ref ushort source, ref byte destination, nuint n, ushort wide) =>
                NinoSimd.NarrowMedium(ref source, ref destination, n, wide, mayWiden) ? (int)n : 0,
                Enumerable.Range(17, 47).ToArray(), storesFirst: true);
    }

    private delegate int Narrowing(ref ushort source, ref byte destination, nuint n, ushort wide);

    // NarrowMedium stores all its text before it tests it (storesFirst): its callers write over that.
    private static void AssertNarrows(Narrowing narrow, int[] lengths, bool storesFirst = false)
    {
        foreach (ushort wide in new[] { NinoStrings.NotLatin1, NinoStrings.NotAscii })
        foreach (int n in lengths)
        foreach (int shift in new[] { 0, 1, 31, 63 })
        {
            var random = new Random(n * 64 + shift);
            var chars = new ushort[n];
            for (int i = 0; i < n; i++)
                chars[i] = (ushort)(random.Next(256) & ~wide);
            var guarded = MemoryMarshal.Cast<byte, ushort>(Guard(MemoryMarshal.AsBytes(chars.AsSpan())));
            ref ushort source = ref MemoryMarshal.GetReference(guarded);
            var target = GC.AllocateArray<byte>(n + 128, pinned: true);
            string what = $"{n} chars at +{shift}, wide {wide:X4}";

            target.AsSpan().Fill(Sentinel);
            Assert.AreEqual(n, narrow(ref source, ref target[shift], (nuint)n, wide), what);
            AssertUntouched(target.AsSpan(0, shift), what);
            for (int i = 0; i < n; i++)
                Assert.AreEqual((byte)chars[i], target[shift + i], $"{what}: char {i}");
            AssertUntouched(target.AsSpan(shift + n), what);

            // The low bits stay a valid char: the whole char must be checked, its highest bit (the sign a saturating
            // pack looks at) included.
            foreach (int bad in new[] { 0, 15, 16, 31, 32, n / 2, n - 17, n - 1 })
            foreach (ushort bit in new ushort[] { 0x80, 0x100, 0x8000 })
            {
                if (bad >= n || (bit & wide) == 0)
                    continue;
                guarded[bad] = (ushort)(bit | chars[bad]);
                target.AsSpan().Fill(Sentinel);
                int done = narrow(ref source, ref target[shift], (nuint)n, wide);
                string stop = $"{what}: U+{guarded[bad]:X4} at {bad}, stopped at {done}";
                Assert.IsTrue(done >= 0 && done <= bad, stop);
                // Only whole groups without a wide char are stored: all of them up to the stop, and from there on each
                // byte is untouched or its char's.
                for (int i = 0; i < n && !storesFirst; i++)
                {
                    byte written = target[shift + i];
                    if (i < done ? written != (byte)chars[i]
                        : written != Sentinel && (i == bad || written != (byte)chars[i]))
                        Assert.Fail($"{stop}: byte {i} is {written:X2}");
                }

                AssertUntouched(target.AsSpan(0, shift), stop);
                AssertUntouched(target.AsSpan(shift + n), stop);
                guarded[bad] = chars[bad];
            }
        }
    }

    [TestMethod]
    public void Widen512WidensEveryByteAndFindsTheOneThatIsNotAscii()
    {
        Require(Avx512BW.IsSupported, "AVX-512BW");
        AssertWidens(NinoSimd.WidenGroups<NinoSimd.WidenWidth512, Vector512<byte>>, Lengths(64, 16, 32, 64));
    }

    [TestMethod]
    public void WideningAtTheOtherWidthsFindsTheByteThatIsNotAscii()
    {
        AssertWidens(NinoSimd.WidenGroups<NinoSimd.WidenWidth256, Vector256<byte>>, Lengths(32, 16, 32));
        // From 512 chars on the 128-bit stores are aligned too.
        AssertWidens(NinoSimd.WidenGroups<NinoSimd.WidenWidth128, Vector128<byte>>, Lengths(16, 8, 16, 512));
        AssertWidens(NinoSimd.Widen8To15, Enumerable.Range(8, 8).ToArray());
    }

    private delegate bool Widening(ref byte source, ref ushort destination, nuint n, bool ascii);

    private static void AssertWidens(Widening widen, int[] lengths)
    {
        foreach (int n in lengths)
        foreach (int shift in new[] { 0, 1, 15, 31 })
        {
            var bytes = new byte[n];
            new Random(n * 32 + shift).NextBytes(bytes);
            var guarded = Guard(bytes);
            ref byte source = ref MemoryMarshal.GetReference(guarded);
            var target = GC.AllocateArray<ushort>(n + 64, pinned: true);
            foreach (bool ascii in new[] { false, true })
            {
                string what = $"{n} bytes at +{shift} chars, {(ascii ? "ASCII" : "Latin-1")}";
                if (ascii)
                {
                    foreach (ref byte b in guarded)
                        b &= 0x7F;
                }

                MemoryMarshal.AsBytes(target.AsSpan()).Fill(Sentinel);
                Assert.IsTrue(widen(ref source, ref target[shift], (nuint)n, ascii), what);
                for (int i = 0; i < n; i++)
                    Assert.AreEqual((ushort)guarded[i], target[shift + i], $"{what}: char {i}");
                AssertOutsideUntouched(what);
            }

            for (int bad = 0; bad < n; bad++)
            {
                guarded[bad] |= 0x80;
                Assert.IsFalse(widen(ref source, ref target[shift], (nuint)n, true), $"{n} bytes, {guarded[bad]:X2} at {bad}");
                guarded[bad] &= 0x7F;
            }

            AssertOutsideUntouched($"{n} bytes at +{shift} chars, not ASCII");

            void AssertOutsideUntouched(string what)
            {
                AssertUntouched(MemoryMarshal.AsBytes(target.AsSpan(0, shift)), what);
                AssertUntouched(MemoryMarshal.AsBytes(target.AsSpan(shift + n)), what);
            }
        }
    }

    // NinoSimd.Latin1.cs: CompareLatin1_512, the long-text comparison (count >= 64), which compares whole chars.

    [TestMethod]
    public void CompareLatin1_512ComparesWholeCharsAtEveryTail()
    {
        Require(Avx512BW.IsSupported, "AVX-512BW");
        foreach (int length in Lengths(64, 16, 32, 64))
        foreach (int tailPadding in new[] { 0, 1, 7 })
        {
            // Padding shifts the source address; zero padding ends the payload at the guard page.
            var bytes = new byte[length + tailPadding];
            var chars = new ushort[length];
            for (int i = 0; i < length; i++)
                chars[i] = bytes[i] = (byte)(i * 31 + 0xE9);
            var guarded = Guard(bytes);
            ref byte source = ref MemoryMarshal.GetReference(guarded);
            Assert.IsTrue(NinoSimd.SameLatin1Blocks<NinoSimd.CompareLatin1_512>(ref source, ref chars[0], (nuint)length),
                $"{length}+{tailPadding}");
            for (int at = 0; at < length; at++)
            {
                ushort original = chars[at];
                chars[at] = (ushort)(original + 0x100);
                Assert.IsFalse(NinoSimd.SameLatin1Blocks<NinoSimd.CompareLatin1_512>(ref source, ref chars[0], (nuint)length),
                    $"high byte at {at}/{length}");
                chars[at] = (ushort)(original ^ 1);
                Assert.IsFalse(NinoSimd.SameLatin1Blocks<NinoSimd.CompareLatin1_512>(ref source, ref chars[0], (nuint)length),
                    $"low byte at {at}/{length}");
                chars[at] = original;
            }
        }
    }

    // NinoCheckPass.ForFlags over 64-byte vectors: presence bytes or bools stride bytes apart, checked alone (as
    // NinoChecks.ValidFlags does, whose runs may end with their last flag) or in the pass that copies them.

    [TestMethod]
    public void ValidFlags512FindsEveryInvalidFlag()
    {
        Require(Vector512.IsHardwareAccelerated, "Vector512");
        foreach (int stride in new[] { 2, 4, 8, 16 })
        foreach (int bytes in Lengths(0, 16, 32, 64, 128).Append(130 * stride - 1))
        {
            var pass = NinoCheckPass.ForFlags<Checked>(stride, Vector512<byte>.Count);
            var random = new Random(stride * 4096 + bytes);
            var data = new byte[bytes];
            // Every byte between the flags may hold anything.
            random.NextBytes(data);
            for (int at = 0; at < bytes; at += stride)
                data[at] = (byte)random.Next(2);
            var guarded = Guard(data);
            ref byte first = ref MemoryMarshal.GetReference(guarded);
            string what = $"stride {stride}, {bytes} bytes";
            int flags = (bytes + stride - 1) / stride;
            Assert.IsTrue(Valid(ref first), what);
            if (bytes == 0)
                continue;

            foreach (int index in new[] { 0, flags / 2, flags - 1 })
            foreach (byte invalid in new byte[] { 2, 0x80, 0xFF })
            {
                ref byte flag = ref guarded[index * stride];
                byte original = flag;
                flag = invalid;
                Assert.IsFalse(Valid(ref first), $"{what}: {invalid} at flag {index}");
                flag = original;
            }

            bool Valid(ref byte run)
            {
                bool valid = NinoChecks.ValidFlags(ref run, flags, stride);
                if (bytes % stride == 0 && bytes >= pass.Least)
                    Assert.AreEqual(valid, pass.Valid(ref run, (nuint)bytes), what);
                return valid;
            }
        }
    }

    [TestMethod]
    public void CopyFlags512CopiesAndFindsEveryInvalidFlag()
    {
        Require(Vector512.IsHardwareAccelerated, "Vector512");
        foreach (int stride in new[] { 1, 2, 4, 8, 16 })
        {
            var pass = NinoCheckPass.ForFlags<CheckedCopy>(stride, Vector512<byte>.Count);
            var lengths = new SortedSet<int>(Lengths(64, 16, 32, 64, 128).Select(n => (n + stride - 1) / stride * stride));
            foreach (int bytes in lengths)
            {
                var random = new Random(stride * 4096 + bytes);
                var data = new byte[bytes];
                random.NextBytes(data);
                for (int at = 0; at < bytes; at += stride)
                    data[at] = (byte)random.Next(2);
                var guarded = Guard(data);
                ref byte source = ref MemoryMarshal.GetReference(guarded);
                var target = new byte[bytes + 64];
                string what = $"stride {stride}, {bytes} bytes";

                target.AsSpan().Fill(Sentinel);
                Assert.IsTrue(pass.TryCopy(ref target[0], ref source, (nuint)bytes), what);
                AssertBytes(data, target.AsSpan(0, bytes), what);
                AssertUntouched(target.AsSpan(bytes), what);

                int flags = bytes / stride;
                foreach (int index in new[] { 0, flags / 2, flags - 1 })
                foreach (byte invalid in new byte[] { 2, 0x80, 0xFF })
                {
                    ref byte flag = ref guarded[index * stride];
                    byte original = flag;
                    flag = invalid;
                    target.AsSpan().Fill(Sentinel);
                    // The destination is fresh and discarded on failure: only the result and its bounds count.
                    Assert.IsFalse(pass.TryCopy(ref target[0], ref source, (nuint)bytes), $"{what}: {invalid} at flag {index}");
                    AssertUntouched(target.AsSpan(bytes), what);
                    flag = original;
                }
            }
        }
    }

    // bool? slots, at least 32 of them, written and read by the passes that clear absent values (NinoMaskPass): a slot is
    // its presence byte and its bool, zero when null. A read throws on a bool other than 0 or 1 after storing the slots
    // before it.

    private static ushort[] BoolSlots(int count, Random random, out ushort[] expected)
    {
        var slots = new ushort[count];
        expected = new ushort[count];
        for (int i = 0; i < count; i++)
        {
            bool present = random.Next(2) == 1;
            // A null slot's value byte is ignored, whatever it holds.
            int value = present ? random.Next(2) : random.Next(256);
            slots[i] = (ushort)((present ? 1 : 0) | value << 8);
            expected[i] = present ? slots[i] : (ushort)0;
        }

        return slots;
    }

    [TestMethod]
    public void BoolSlots512WritesCanonicalSlots()
    {
        Require(Vector512.IsHardwareAccelerated, "Vector512");
        const ushort marker = 0xCCCC;
        var pass = NinoMaskPass.ForAbsent(new byte[] { 0xFF, 0xFF }, new[] { 0, 1, 1 }, Vector512<byte>.Count);
        foreach (int count in Lengths(Vector512<ushort>.Count, 16, 32, 64))
        {
            var slots = BoolSlots(count, new Random(count), out var expected);
            var guarded = MemoryMarshal.Cast<byte, ushort>(Guard(MemoryMarshal.AsBytes(slots.AsSpan())));
            var target = new ushort[count + 32];
            target.AsSpan().Fill(marker);
            pass.Copy(ref MemoryMarshal.AsBytes(target.AsSpan())[0], ref MemoryMarshal.AsBytes(guarded)[0],
                (nuint)count * sizeof(ushort));
            for (int i = 0; i < count; i++)
                Assert.AreEqual(expected[i], target[i], $"{count}: slot {i}");
            for (int i = count; i < target.Length; i++)
                Assert.AreEqual(marker, target[i], $"{count}: slot {i} past the end was written");
        }
    }

    [TestMethod]
    public void BoolSlots512ReadsSlotsAndRejectsInvalidBools()
    {
        Require(Vector512.IsHardwareAccelerated, "Vector512");
        const ushort marker = 0xCCCC;
        var pass = NinoMaskPass.ForBoolSlots<CheckedChange>(Vector512<byte>.Count);
        foreach (int count in Lengths(Vector512<ushort>.Count, 16, 32, 64))
        {
            var slots = BoolSlots(count, new Random(count), out var expected);
            var guarded = MemoryMarshal.Cast<byte, ushort>(Guard(MemoryMarshal.AsBytes(slots.AsSpan())));
            var target = new ushort[count + 32];
            target.AsSpan().Fill(marker);
            Assert.IsTrue(TryCopy(guarded, target), $"{count}");
            for (int i = 0; i < count; i++)
                Assert.AreEqual(expected[i], target[i], $"{count}: slot {i}");
            for (int i = count; i < target.Length; i++)
                Assert.AreEqual(marker, target[i], $"{count}: slot {i} past the end was written");

            foreach (int bad in new[] { 0, count / 2, count - 1 })
            foreach (int invalid in new[] { 2, 0xFF })
            {
                guarded[bad] = (ushort)(1 | invalid << 8);
                Assert.IsFalse(TryCopy(guarded, new ushort[count]), $"{count}: bool {invalid} at slot {bad}");
                target.AsSpan().Fill(marker);
                bool threw = false;
                try
                {
                    var reader = new Reader(MemoryMarshal.AsBytes(guarded));
                    NinoNullables<bool>.ReadPrechecked(ref Unsafe.As<ushort, bool?>(ref target[0]), count, ref reader,
                        NinoNullables<bool>.Storage.Reused);
                }
                catch (NinoDataException)
                {
                    threw = true;
                }

                string what = $"{count}: bool {invalid} at slot {bad}";
                Assert.IsTrue(threw, what);
                // The slots before the invalid one are stored, as the scalar loop stores them; it is not.
                for (int i = 0; i < bad; i++)
                    Assert.AreEqual(expected[i], target[i], $"{what}: slot {i}");
                Assert.AreEqual(marker, target[bad], $"{what}: the invalid slot was stored");
                for (int i = count; i < target.Length; i++)
                    Assert.AreEqual(marker, target[i], $"{what}: slot {i} past the end was written");
                guarded[bad] = slots[bad];
            }
        }

        bool TryCopy(Span<ushort> source, Span<ushort> target) => pass.TryCopy(ref MemoryMarshal.AsBytes(target)[0],
            ref MemoryMarshal.AsBytes(source)[0], (nuint)source.Length * sizeof(ushort));
    }
}
#endif
