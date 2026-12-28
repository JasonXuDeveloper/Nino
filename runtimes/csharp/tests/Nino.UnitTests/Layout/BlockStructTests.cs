using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;
using Nino.UnitTests.Subset.Blocks;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Structs of fixed size that are not raw (a tuple or pair member, a runtime layout, auto-properties, another such
/// struct inside): their generated formatters write collections of them as blocks, several values at a time by vector
/// shuffles where the CPU has them. The bytes must be those of the values written one at a time, every value must read
/// back, and a bool byte other than 0 or 1 must be rejected wherever it is.
/// </summary>
[TestClass]
public class BlockStructTests
{
    private static readonly int[] Lengths = { 0, 1, 2, 3, 7, 16, 17, 33, 64, 100, 257 };

    private static BlockTuple Tuple(int i) => new() { A = i * 3 - 7, T = (i, (long)i << 40 | (uint)i), B = i % 3 == 0 };

    private static BlockAuto Auto(int i) =>
        new()
        { Tag = (byte)i, L = -((long)i << 33) - i, S = (short)(i * 7), On = i % 2 == 1 };

    private static BlockPair Pair(int i) =>
        new()
        { K = new KeyValuePair<int, short>(i * 11, (short)-i), F = i / 4f };

    private static BlockProps Props(int i) => new() { X = i ^ 0x5A5A, Flag = i % 5 == 0, P = ((short)(i * 3), i % 2 == 0) };

    private static BlockTwoProps TwoProps(int i) => new() { First = (i * 7, (byte)i), Second = (~i, (byte)(i * 3)) };

    private static BlockWaypoint Waypoint(int i) =>
        new()
        { X = i * 1.5f, Y = -i, Stamp = (i * 7, (short)(i % 300)), Visited = i % 3 == 1 };

    private static BlockNested Nested(int i) => new() { Inner = Tuple(i), Tag = (byte)(255 - i) };

    private static BlockDated Dated(int i) =>
        new()
        { Id = i, When = new DateTime(2026, 1, 1).AddMinutes(i), Flags = ((short)i, i % 2 == 0) };

    /// <summary>The bytes of a collection of <paramref name="values"/> written one value at a time.</summary>
    private static byte[] OneByOne<T>(T[] values) =>
        BitConverter.GetBytes(values.Length).Concat(values.SelectMany(v => NinoSerializer.Serialize(v))).ToArray();

    private static void RoundTrips<T>(Func<int, T> create, int size)
    {
        Assert.AreEqual(size, NinoSerializer.GetFixedSize<T>(), typeof(T).Name);
        var single = create(42);
        var singleBuffer = new NinoArrayBufferWriter(1);
        NinoSerializer.Serialize((byte)1, singleBuffer);
        NinoSerializer.Serialize(single, singleBuffer);
        CollectionAssert.AreEqual(NinoSerializer.Serialize(single), singleBuffer.WrittenSpan.Slice(1).ToArray(),
            "single after a byte, " + typeof(T).Name);
        foreach (int length in Lengths)
        {
            var values = Enumerable.Range(0, length).Select(create).ToArray();
            var expected = OneByOne(values);
            Assert.AreEqual(4 + length * size, expected.Length);
            string what = $"{typeof(T).Name}[{length}]";
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values), what);
            CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(values.ToList()), "List of " + what);
            CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<T[]>(expected), what);
            CollectionAssert.AreEqual(values, NinoDeserializer.Deserialize<List<T>>(expected), "List of " + what);
            // Into existing arrays: one of the same length is overwritten in place.
            var existing = Enumerable.Range(1000, length).Select(create).ToArray();
            NinoDeserializer.Deserialize(expected, ref existing);
            CollectionAssert.AreEqual(values, existing, "existing " + what);
            // Inside an array, unaligned to the length prefix: the span overload.
            var buffer = new NinoArrayBufferWriter(1);
            NinoSerializer.Serialize((byte)1, buffer);
            NinoSerializer.Serialize(values, buffer);
            CollectionAssert.AreEqual(expected, buffer.WrittenSpan.Slice(1).ToArray(), "after a byte, " + what);
        }
    }

    [TestMethod]
    public void TupleMember() => RoundTrips(Tuple, 17);

    [TestMethod]
    public void AutoLayout() => RoundTrips(Auto, 12);

    [TestMethod]
    public void PairMember() => RoundTrips(Pair, 10);

    [TestMethod]
    public void AutoProperties()
    {
        RoundTrips(Props, 8);
        RoundTrips(TwoProps, 10);
    }

    /// <summary>
    /// An auto-property's place in a struct, told by the bytes of a marked value: without those a copy leaves out
    /// (padding), and with others around it only where the value is whole. Two places are none.
    /// </summary>
    [TestMethod]
    public void MarkedValuesAreFoundWithoutTheirPadding()
    {
        ulong mark = NinoBlocks.Marked<ulong>();
        Found(8, 0, mark);
        Found(0, mark, 0);
        Found(8, 0, mark & 0x00FF_FFFF_00FF_FFFF);
        Found(0, mark & 0xFF00_0000_0000_0000, 0);
        Found(8, 0x0101_0101_0101_0101, mark);
        Found(-1, 0x0101_0101_0101_0101, mark & 0x00FF_FFFF_FFFF_FFFF);
        Found(-1, mark & 0xFF, mark & 0xFF00);
        Found(-1, 0, 0);
        // Marks repeat after 255 bytes.
        Assert.AreEqual(4, NinoBlocks.Find(Unsafe.SizeOf<Bytes300>(),
            () => new AfterAnInt { Before = 0, Item = NinoBlocks.Marked<Bytes300>() }));

        static void Found(int expected, ulong first, ulong second) => Assert.AreEqual(expected,
            NinoBlocks.Find(sizeof(ulong), () => new TwoWords { First = first, Second = second }), $"{first:X}, {second:X}");
    }

    private struct TwoWords
    {
        public ulong First, Second;
    }

    private unsafe struct Bytes300
    {
        public fixed byte Data[300];
    }

    private struct AfterAnInt
    {
        public int Before;
        public Bytes300 Item;
    }

    [TestMethod]
    public void NestedBlockStruct() => RoundTrips(Nested, 18);

    [TestMethod]
    public void PaddedOverSixteenBytes() => RoundTrips(Waypoint, 15);

    /// <summary>
    /// Every byte of a new array read as blocks is written, padding as zero: below 6 KB the array is zeroed, so a
    /// path that fills padding with other bytes shows; from 6 KB it is allocated uninitialized
    /// (NinoElements.CopiedWhole), after memory of its size was filled with 0xCC and dropped, so a byte left unwritten
    /// shows. Every count up to a few vectors, and long ones. (An existing array may be read a value at a time, through
    /// a formatter that leaves its padding as it was.)
    /// </summary>
    [TestMethod]
    public void ReadsWriteEveryByte()
    {
        WritesEveryByte(Tuple);
        WritesEveryByte(Auto);
        WritesEveryByte(Pair);
        WritesEveryByte(Props);
        WritesEveryByte(Waypoint);
        WritesEveryByte(Nested);
        WritesEveryByte(Dated);
    }

    private static void WritesEveryByte<T>(Func<int, T> create) where T : unmanaged
    {
        foreach (int length in Enumerable.Range(0, 70).Concat(new[] { 300, 1000, 1001 }))
        {
            var values = Padding.Zeroed(Enumerable.Range(0, length).Select(create).ToArray());
            var data = NinoSerializer.Serialize(values);
            string what = $"{typeof(T).Name}[{length}]";
            var garbage = new T[length];
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(garbage.AsSpan()).Fill(0xCC);
            garbage = null;
            GC.Collect(0);
            SameBytes(values, NinoDeserializer.Deserialize<T[]>(data), "new " + what);
            SameBytes(values, NinoDeserializer.Deserialize<List<T>>(data).ToArray(), "List of " + what);
        }
    }

    private static void SameBytes<T>(T[] expected, T[] actual, string what) where T : unmanaged
    {
        var want = System.Runtime.InteropServices.MemoryMarshal.AsBytes(expected.AsSpan());
        var got = System.Runtime.InteropServices.MemoryMarshal.AsBytes(actual.AsSpan());
        int at = 0;
        while (at < got.Length && at < want.Length && got[at] == want[at])
            at++;
        if (at < want.Length || got.Length != want.Length)
            Assert.Fail($"{what}: byte {at} is {(at < got.Length ? got[at] : -1):X2}, not {(at < want.Length ? want[at] : -1):X2}");
    }

    [TestMethod]
    public void CheckedValues() => RoundTrips(Dated, 15);

    [TestMethod]
    public void OtherFixedSizeTypesWithTuples()
    {
        // Of fixed size, but not blocks: written and read one at a time, as before.
        Assert.AreEqual(17, NinoSerializer.GetFixedSize<FixedTupleSealed>());
        Assert.AreEqual(12, NinoSerializer.GetFixedSize<NotBlockIgnored>());
        Assert.AreEqual(12, NinoSerializer.GetFixedSize<NotBlockConstructed>());
        var sealedValue = new FixedTupleSealed { Id = 5, T = (6, 7L) };
        var bytes = NinoSerializer.Serialize(sealedValue);
        Assert.AreEqual(17, bytes.Length);
        var back = NinoDeserializer.Deserialize<FixedTupleSealed>(bytes);
        Assert.AreEqual(5, back.Id);
        Assert.AreEqual((6, 7L), back.T);

        // An ignored field keeps the value of the instance read into.
        var ignored = Enumerable.Range(0, 40).Select(i => new NotBlockIgnored { A = i, Kept = 99, T = (i, -i) }).ToArray();
        var data = NinoSerializer.Serialize(ignored);
        CollectionAssert.AreEqual(OneByOne(ignored), data);
        var into = Enumerable.Range(0, 40).Select(_ => new NotBlockIgnored { Kept = 7 }).ToArray();
        NinoDeserializer.Deserialize(data, ref into);
        for (int i = 0; i < into.Length; i++)
        {
            Assert.AreEqual(i, into[i].A);
            Assert.AreEqual((i, -i), into[i].T);
            Assert.AreEqual(7, into[i].Kept);
        }

        var constructed = Enumerable.Range(0, 40).Select(i => new NotBlockConstructed(i, (i, i * 2))).ToArray();
        data = NinoSerializer.Serialize(constructed);
        CollectionAssert.AreEqual(OneByOne(constructed), data);
        CollectionAssert.AreEqual(constructed, NinoDeserializer.Deserialize<NotBlockConstructed[]>(data));
    }

    private static void Invalid<T>(byte[] data, string what) =>
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<T>(data), what);

    /// <summary>
    /// Every bool of <paramref name="create"/>'s blocks (at <paramref name="bools"/> in a block of
    /// <paramref name="size"/> bytes) set to each invalid byte in the first, a middle and the last value: rejected in
    /// an array and a list, whichever path (vectors, one at a time) reads that value.
    /// </summary>
    private static void RejectsBools<T>(Func<int, T> create, int size, params int[] bools)
    {
        foreach (int length in new[] { 1, 9, 33, 100 })
        {
            var data = NinoSerializer.Serialize(Enumerable.Range(0, length).Select(create).ToArray());
            // Every place in a step of eight (the strided check), a middle and the last.
            foreach (int at in new[] { 0, 1, 2, 3, 4, 5, 6, 7, length / 2, length - 1 }.Where(a => a < length).Distinct())
            foreach (int offset in bools)
            foreach (byte b in new byte[] { 2, 0x80, 0xFF })
            {
                var bad = (byte[])data.Clone();
                bad[4 + at * size + offset] = b;
                string what = $"{typeof(T).Name}[{length}], value {at}, byte {offset}: {b}";
                Invalid<T[]>(bad, what);
                Invalid<List<T>>(bad, "List of " + what);
            }
        }
    }

    [TestMethod]
    public void BoolsOtherThanZeroOrOneAreErrors()
    {
        RejectsBools(Tuple, 17, 16);
        RejectsBools(Auto, 12, 11);
        RejectsBools(Props, 8, 4, 7);
        RejectsBools(Nested, 18, 16);
        RejectsBools(Waypoint, 15, 14);
        RejectsBools(Dated, 15, 14);
    }

#if NET8_0_OR_GREATER
    private static int Int(int i) => i * 0x12345677;

    private static long Long(int i) => i * 0x123456789ABCDEF1;

    private static DateTimeOffset Date(int i) =>
        new(637_000_000_000_000_000 + i * 1_000_003L, TimeSpan.FromMinutes((i % 29 - 14) * 30));

    /// <summary>
    /// The static generic method <paramref name="test"/> of this class for blocks of every kind the kernels tell apart:
    /// their size and that of their values, where their padding lies, the bools and dates they check.
    /// </summary>
    private static void EveryBlock(string test)
    {
        Resolved(test, i => (Int(i), Long(i)));
        Resolved(test, i => (Long(i), Int(i)));
        Resolved(test, i => ((byte)Int(i), Int(-i)));
        Resolved(test, i => ((short)Int(i), Int(-i)));
        Resolved(test, i => ((byte)Int(i), (short)Int(-i)));
        Resolved(test, i => ((short)Int(i), (byte)Int(-i), (short)i));
        Resolved(test, i => ((byte)Int(i), Long(i)));
        Resolved(test, i => ((short)Int(i), Long(i)));
        Resolved(test, i => ((byte)Int(i), Long(i), (short)Int(-i)));
        Resolved(test, i => (Long(i), Int(i), Long(-i)));
        Resolved(test, i => (Long(i), (short)Int(i), Long(-i), i + 0.1));
        Resolved(test, i => (BitConverter.Int64BitsToDouble(Long(i)), Long(-i), i + 0.1, i / 3f, (byte)Int(i)));
        Resolved(test, i => (Long(i), Long(-i), i + 0.1, (byte)Int(i)));
        Resolved(test, i => (Long(i), Long(-i), i + 0.1, Int(i)));
        Resolved(test, i => (Long(i), Long(-i), i + 0.1, Int(i), (short)Int(-i), (byte)i));
        Resolved(test, i => new BlockSeventeenOf32 { T = (Long(i), Long(-i), (byte)Int(i)) });
        Resolved(test, i => new BlockTwentyFourOf32 { T = (Long(i), Long(-i), Long(i + 1)) });
        Resolved(test, i => (Int(i), i % 3 == 0));
        Resolved(test, i => (Long(i), i % 3 == 0));
        Resolved(test, i => (Long(i), i % 3 == 0, Long(-i)));
        Resolved(test, Date);
        Resolved(test, i => (Int(i), Date(i)));
        Resolved(test, i => new BlockFourOfEight { T = ((byte)i, (byte)Int(i), (short)Int(-i)) });
        Resolved(test, i => new BlockThreeOfEight { T = ((byte)Int(i), (short)Int(-i)) });
        Resolved(test, i => new BlockFiveOfSix { T = ((byte)Int(i), (short)Int(-i)), S = (short)(i * 0x1357) });
        Resolved(test, Tuple);
        Resolved(test, Auto);
        Resolved(test, Pair);
        Resolved(test, Props);
        Resolved(test, TwoProps);
        Resolved(test, Waypoint);
        Resolved(test, Nested);
        Resolved(test, Dated);
    }

    // With the formatter the resolver binds to the type: a generated one is internal to the Subset assembly.
    private static void Resolved<T>(string test, Func<int, T> create) =>
        typeof(BlockStructTests).GetMethod(test, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(T), ((NinoFormatterBase)NinoFormatterCache<T>.Instance).StructType)
            .Invoke(null, BindingFlags.DoNotWrapExceptions, null, new object[] { create }, null);

    /// <summary>
    /// The kernels themselves on runs of every length up to several vectors, around those from which their stores start
    /// on a boundary or sixteen prefixes are written at a time, and long ones, the bytes they write at every place in a
    /// cache line: the blocks are those of the values one at a time (a mapped write never asks the formatter for one),
    /// the values those the formatter reads one at a time into cleared memory. The bytes they read lie right after an
    /// inaccessible page, then right before one, and those around the bytes they write stay as they were.
    /// </summary>
    [TestMethod, DoNotParallelize]
    public void RunsOfEveryLengthMoveTheirBytesOnly() => EveryBlock(nameof(MovesRuns));

    private static unsafe void MovesRuns<T, TFormatter>(Func<int, T> create)
        where T : unmanaged where TFormatter : struct, INinoFormatter<T>
    {
        int size = Core.Internal.NinoBlockCollections.FixedSize<T, TFormatter>();
        bool mapped = Core.Internal.NinoBlockPlan<T, TFormatter>.Mapped, dates = HoldsDate(typeof(T));
#if NINO_CORE_NETSTANDARD
        Assert.AreEqual(!dates, mapped, typeof(T).ToString()); // That build has no map of a date.
#else
        Assert.IsTrue(mapped, typeof(T).ToString());
#endif
        var all = Padding.Zeroed(Enumerable.Range(0, 1000).Select(create).ToArray());
        var allBlocks = new byte[all.Length * size];
        for (int i = 0; i < all.Length; i++)
            default(TFormatter).WriteFixed(in all[i], ref allBlocks[i * size]);
        // Padding is read as zero, but for the two bytes after a date's minutes where they are a short (.NET 8): the
        // formatter writes an int.
        var read = new T[all.Length];
        for (int i = 0; i < all.Length; i++)
            default(TFormatter).ReadBlock(ref read[i], ref allBlocks[i * size]);
        if (dates && Core.Internal.ValueViews.DateTimeOffsetMinutesSize == sizeof(short))
            CollectionAssert.AreEqual(all, read);
        else
            SameBytes(all, read, typeof(T).ToString());
        // The bytes of a value no field covers: 0xAB in the values written, none of which may reach a block.
        var ones = new T[1];
        MemoryMarshal.AsBytes(ones.AsSpan()).Fill(0xFF);
        var fields = MemoryMarshal.AsBytes(Padding.Zeroed(ones).AsSpan()).ToArray();

        foreach (int length in Enumerable.Range(1, 70).Concat(Enumerable.Range(1024 / size - 1, 4))
                     .Concat(Enumerable.Range(1024 / sizeof(T) - 1, 4)).Concat(Enumerable.Range(127, 17))
                     .Concat(new[] { 300, all.Length }).Distinct())
        {
            var values = MemoryMarshal.AsBytes(read.AsSpan(0, length)).ToArray();
            var padded = MemoryMarshal.AsBytes(all.AsSpan(0, length)).ToArray();
            for (int i = 0; i < padded.Length; i++)
                if (fields[i % sizeof(T)] == 0)
                    padded[i] = 0xAB;
            var blocks = allBlocks.AsSpan(0, length * size).ToArray();
            foreach (bool start in new[] { true, false })
            {
                string what = $"{typeof(T)}[{length}] {(start ? "after" : "before")} the page";
                fixed (byte* at = Guarded(padded, start))
                {
                    byte* from = at;
                    WritesOnly(blocks, 1, to => Core.Internal.NinoBlockCollections.WriteAll<T, TFormatter>(
                        ref *(byte*)to, ref *(T*)from, length, size), "write " + what);
                    if (mapped)
                        WritesOnly(blocks, 16, to =>
                            Core.Internal.NinoBlockCollections.WriteMapped<T, MapOnly<T, TFormatter>>(
                                ref *(byte*)to, ref *(T*)from, length), "mapped write " + what);
                }

                fixed (byte* at = Guarded(blocks, start))
                {
                    byte* from = at;
                    WritesOnly(values, 4, to => Core.Internal.NinoBlockCollections.ReadAll<T, TFormatter>(
                        ref *from, ref *(T*)to, length, size), "read " + what);
                }
            }
        }
    }

    private static bool HoldsDate(Type type) => type == typeof(DateTimeOffset) || !type.IsPrimitive &&
        type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Any(field => HoldsDate(field.FieldType));

    /// <summary>The blocks of a formatter without its way to write one: a run of them that asks for it fails.</summary>
    private struct MapOnly<T, TFormatter> : INinoFormatter<T> where TFormatter : struct, INinoFormatter<T>
    {
        public int FixedSize => default(TFormatter).FixedSize;

        public NinoBlockMap BlockMap() => default(TFormatter).BlockMap();

        public void Serialize(T value, ref Writer writer) => throw new NotSupportedException();

        public void Deserialize(ref Reader reader, ref T value) => throw new NotSupportedException();
    }

    private static Span<byte> Guarded(byte[] data, bool start)
    {
        var guarded = start ? GuardedMemory.AtStart(data) : GuardedMemory.AtEnd(data);
        return guarded.IsEmpty ? data : guarded;
    }

    /// <summary>
    /// <paramref name="write"/> writes <paramref name="expected"/> where it is told to, every <paramref name="step"/>
    /// bytes of a cache line, over other bytes, and nothing in the 64 bytes before and after.
    /// </summary>
    private static unsafe void WritesOnly(byte[] expected, int step, Action<IntPtr> write, string what)
    {
        var room = GC.AllocateUninitializedArray<byte>(expected.Length + 256, pinned: true);
        byte* line = (byte*)(((nuint)Unsafe.AsPointer(ref room[0]) + 127) / 64 * 64);
        for (int place = 0; place < 64; place += step)
        {
            var around = new Span<byte>(line + place - 64, expected.Length + 128);
            around.Fill(0xCC);
            write((IntPtr)(line + place));
            int at = around.Slice(64, expected.Length).CommonPrefixLength(expected);
            Assert.AreEqual(expected.Length, at, $"{what} at {place}: byte {at} is wrong");
            Assert.IsTrue(around[..64].IndexOfAnyExcept((byte)0xCC) < 0 && around[^64..].IndexOfAnyExcept((byte)0xCC) < 0,
                $"{what} at {place}: bytes around it written");
        }
    }

    /// <summary>
    /// A bool other than 0 or 1 in each value of a run of each length, wherever the kernels' groups, the ones that reach
    /// back over them and the values after them start: rejected, and no value is left behind.
    /// </summary>
    [TestMethod]
    public void RunsWithAnInvalidBoolAreCleared() => EveryBlock(nameof(RejectsRuns));

    private static unsafe void RejectsRuns<T, TFormatter>(Func<int, T> create)
        where T : unmanaged where TFormatter : struct, INinoFormatter<T>
    {
        if (Core.Internal.NinoBlockPlan<T, TFormatter>.Description.Bools is not { } bools)
            return;
        int size = Core.Internal.NinoBlockCollections.FixedSize<T, TFormatter>();
        for (int length = 1; length <= 40; length++)
        {
            var blocks = new byte[length * size];
            for (int i = 0; i < length; i++)
                default(TFormatter).WriteFixed(create(i), ref blocks[i * size]);
            foreach (int at in bools.SelectMany(offset => Enumerable.Range(0, length).Select(i => i * size + offset)))
            {
                byte valid = blocks[at];
                blocks[at] = 2;
                WritesOnly(new byte[length * sizeof(T)], 64, to => Assert.ThrowsExactly<NinoDataException>(() =>
                    Core.Internal.NinoBlockCollections.ReadAll<T, TFormatter>(ref blocks[0], ref *(T*)to, length, size)),
                    $"{typeof(T)}[{length}], byte {at}");
                blocks[at] = valid;
            }
        }
    }
#endif

#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
    /// <summary>
    /// Runs written from each placement in memory, to their exact end: with AVX-512 the long ones by 64-byte vectors.
    /// </summary>
    [TestMethod]
    public void WriteGroupsAtEveryAlignment()
    {
        WriteGroups<(int, long), Nino.Core.ValueTupleFormatter<int, long, UnmanagedFormatter<int>,
            UnmanagedFormatter<long>>>(i => (i * 7 - 3, (long)i << 36 | (uint)i));
        WriteGroups<(long, int), Nino.Core.ValueTupleFormatter<long, int, UnmanagedFormatter<long>,
            UnmanagedFormatter<int>>>(i => (-((long)i << 33) - i, i ^ 0x5A5A));
    }

    private static unsafe void WriteGroups<T, TFormatter>(Func<int, T> create)
        where T : unmanaged where TFormatter : struct, INinoFormatter<T>
    {
        int size = Core.Internal.NinoBlockCollections.FixedSize<T, TFormatter>();
        Assert.AreEqual(12, size, typeof(T).Name);
        Assert.AreEqual(System.Runtime.Intrinsics.X86.Avx512F.IsSupported,
            Core.Internal.NinoBlockPlan<T, TFormatter>.LanePlan<Core.Internal.NinoWrites>.HasWide, typeof(T).Name);
        foreach (int count in new[] { 0, 1, 16, 20, 21, 40, 100, 1000 })
        {
            var values = Enumerable.Range(0, count).Select(create).ToArray();
            var expected = values.SelectMany(v => NinoSerializer.Serialize(v)).ToArray();
            for (int shift = 0; shift < 64; shift += 4)
            {
                // Keep every source placement independent of the managed array's address.
                var memory = GC.AllocateArray<byte>(count * sizeof(T) + 256, pinned: true);
                fixed (byte* pinned = memory)
                {
                    byte* at = pinned + 64 + (64 - (nint)((nuint)pinned % 64) + shift) % 64;
                    values.CopyTo(new Span<T>(at, count));
                    var blocks = new byte[count * size + 1];
                    blocks[^1] = 0xA5;
                    Core.Internal.NinoBlockCollections.WriteAll<T, TFormatter>(ref blocks[0], ref *(T*)at, count, size);
                    string what = $"{typeof(T).Name}[{count}] at {shift}";
                    CollectionAssert.AreEqual(expected, blocks.AsSpan(0, count * size).ToArray(), what);
                    Assert.AreEqual((byte)0xA5, blocks[^1], what);
                }
            }
        }
    }
#endif

    [TestMethod]
    public void TruncatedDataIsAnError()
    {
        var data = NinoSerializer.Serialize(Enumerable.Range(0, 50).Select(Tuple).ToArray());
        foreach (int cut in new[] { 1, 16, 17, 18, 17 * 49 })
            Invalid<BlockTuple[]>(data.AsSpan(0, data.Length - cut).ToArray(), $"cut {cut}");
        // A length past the bytes there are.
        var longer = (byte[])data.Clone();
        BitConverter.GetBytes(51).CopyTo(longer, 0);
        Invalid<List<BlockTuple>>(longer, "length 51");
    }
}
