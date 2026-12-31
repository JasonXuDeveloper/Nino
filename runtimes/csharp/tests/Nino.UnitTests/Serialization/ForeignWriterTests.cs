using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.Internal;
using Nino.UnitTests.Subset.Blocks;
using Nino.UnitTests.Subset.Corner;
using Nino.UnitTests.Subset.Fixed;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Writes into a buffer writer that is not Nino's own (<see cref="NinoExternal"/>, #267): a value whose size is known
/// before goes straight into the span it hands out, any other through the thread's scratch buffer, both with the bytes
/// of a write to an array, whether the span is of that size, shorter, longer or over the value itself.
/// </summary>
[TestClass]
public class ForeignWriterTests
{
    private const byte Untouched = 0xCC;

    private delegate Span<byte> BytesOf();

    /// <summary>Whether this thread is writing into its scratch buffer: only then is another call given a buffer of its
    /// own, which does not go back to the thread.</summary>
    private static bool ScratchInUse()
    {
        var probe = NinoScratch.Rent();
        bool inUse = probe.ScratchState == 0;
        NinoScratch.Return(probe);
        return inUse;
    }

    /// <summary>Hands out one array from where the last write ended to its end, with bytes on both sides that are not
    /// the write's.</summary>
    private sealed class RoomyWriter : IBufferWriter<byte>
    {
        private const int Before = 7, Behind = 40;
        private readonly byte[] _bytes;
        private int _end = Before;

        public RoomyWriter(int size) => _bytes = Enumerable.Repeat(Untouched, Before + size + Behind).ToArray();

        public void Advance(int count) => _end += count;

        public Memory<byte> GetMemory(int sizeHint = 0) => _bytes.AsMemory(_end);

        public Span<byte> GetSpan(int sizeHint = 0) => _bytes.AsSpan(_end);

        public void Check(byte[] expected, string what)
        {
            var bytes = Enumerable.Repeat(Untouched, _bytes.Length).ToArray();
            expected.CopyTo(bytes, Before);
            AssertBytes(bytes, _bytes, what);
            Assert.AreEqual(Before + expected.Length, _end, what);
        }
    }

    /// <summary>Hands out memory of the value being written.</summary>
    private sealed class OverWriter : IBufferWriter<byte>
    {
        private readonly BytesOf _bytes;
        private readonly int _start;
        private int _written;

        public bool Scratch;

        public OverWriter(BytesOf bytes, int start = 0)
        {
            _bytes = bytes;
            _start = start;
        }

        public Span<byte> Written => _bytes().Slice(_start, _written);

        public void Advance(int count) => _written += count;

        public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Scratch |= ScratchInUse();
            return _bytes().Slice(_start + _written);
        }
    }

    private static void AssertBytes(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, string what)
    {
        if (!expected.SequenceEqual(actual))
            Assert.Fail($"{what}: {Hex(actual)}, expected {Hex(expected)}");

        static string Hex(ReadOnlySpan<byte> bytes) => BitConverter.ToString(bytes.ToArray());
    }

    /// <summary>Writes <paramref name="value"/> to every writer; <paramref name="direct"/>: without the scratch
    /// buffer.</summary>
    private static void Check<T>(T value, bool direct)
    {
        byte[] expected = NinoSerializer.Serialize(value);
        CheckWrite(expected, direct, writer => NinoSerializer.Serialize(value, writer), typeof(T).ToString());

        var boxed = new StingyBufferWriter();
        NinoSerializer.SerializeBoxed(value, boxed, typeof(T));
        AssertBytes(expected, boxed.Written, typeof(T) + ", boxed");
    }

    private static void CheckWrite(byte[] expected, bool direct, Action<IBufferWriter<byte>> write, string what)
    {
        bool scratch = false;
        var exact = new StingyBufferWriter { OnGetSpan = () => scratch |= ScratchInUse() };
        write(exact);
        AssertBytes(expected, exact.Written, what);
        Assert.AreEqual(1, exact.GetSpanCalls, what);
        Assert.AreEqual(direct, !scratch, what + ", straight into the span");

        foreach (int most in new[] { 7, expected.Length - 1 })
        {
            var shorter = new StingyBufferWriter { MaxChunk = most };
            write(shorter);
            AssertBytes(expected, shorter.Written, $"{what}, in spans of {most}");
        }

        var roomy = new RoomyWriter(expected.Length);
        write(roomy);
        roomy.Check(expected, what + ", in a longer span");
    }

    private static T[] Items<T>(int count, Func<int, T> item) => Enumerable.Range(0, count).Select(item).ToArray();

    private static int? Slot(int i) => i % 3 == 1 ? null : i * 5 - 3;

    private static (byte, int) Pair(int i) => ((byte)i, i * 7 - 3);

    private static RawPadded Padded(int i) => new() { A = (byte)i, B = i * 3, C = (short)-i, D = (long)i << 40 };

    private static DateTimeOffset Date(int i) =>
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(i % 14)).AddMinutes(i);

    private static BlockNested Block(int i) => new()
    {
        Inner = new BlockTuple { A = i * 3 - 7, T = (i, (long)i << 40), B = i % 3 == 0 }, Tag = (byte)i,
    };

    private static BlockWaypoint Waypoint(int i) =>
        new() { X = i * 1.5f, Y = -i, Stamp = (i, (short)i), Visited = i % 3 == 1 };

    private static FixedTupleSealed Sealed(int i) => new() { Id = i, T = (-i, (long)i << 33) };

    private static GenericBlock<double> Generic(int i) => new() { A = i, Item = i * 0.5, B = i % 2 == 0 };

    private static FixedIgnored Ignored(int i) => new() { A = i - 5, Skipped = 99, B = (long)i << 40, C = i % 2 == 0 };

    private static FixedNested Nested(int i) => new()
    {
        Tag = (byte)i, G = new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11), S = (short)-i, Inner = Ignored(i),
    };

    [TestMethod]
    public void ValuesOfAFixedSize()
    {
        Check(Ignored(1), true);
        Check(Nested(2), true);
        Check(Block(3), true);
        Check(new NotBlockConstructed(4, (5, 6)), true);
        Check(Generic(5), true);
        Check(Sealed(7), true);
        Check<FixedTupleSealed>(null, true);
        Check(new FixedSealed { Id = 8, Nested = Nested(9), D = 0.5, T = new DateTime(2026, 1, 1) }, true);
        Check(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8)), true);
        Check((1, 2L, true), true);
        Check(((byte)1, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(-3))), true);
        Check(new KeyValuePair<int, short>(11, -12), true);
        Check(System.Tuple.Create(1, 2L), true);
        Check<System.Tuple<int, long>>(null, true);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(100)]
    public void CollectionsWrittenAsOneBlock(int count)
    {
        CheckCollections(count, static i => i * 3 - 7);
        CheckCollections(count, Padded);
        CheckCollections(count, Slot);
        CheckCollections(count, static i => i % 3 == 0 ? (bool?)null : i % 3 == 1);
        CheckCollections(count, static i => i % 4 == 0 ? (long?)null : (long)i << 33);
        CheckCollections(count, static i => i % 5 == 1 ? (Guid?)null : new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11));
        CheckCollections(count, static i => i % 2 == 0 ? (decimal?)null : i / 4m);
        CheckCollections(count, static i => (NinoNullable<int>)Slot(i));
        CheckCollections(count, Pair);
        CheckCollections(count, Date);
        CheckCollections(count, Block);
        CheckCollections(count, Waypoint);
        CheckCollections(count, Generic);
    }

    /// <summary>An ignored field, or a constructor, keeps a struct of a fixed size from being a block: a collection of
    /// them is written value by value.</summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    public void CollectionsWrittenValueByValue(int count)
    {
        CheckCollections(count, Ignored, direct: false);
        CheckCollections(count, static i => new NotBlockConstructed(i, (-i, i * 2)), direct: false);
        CheckCollections(count, static i => i % 2 == 0 ? null : "text", direct: false);
    }

    private static void CheckCollections<T>(int count, Func<int, T> item, bool direct = true)
    {
        var items = Items(count, item);
        var list = new List<T>(count + 3);
        list.AddRange(items);
        var around = Items(count + 5, item);
        Check(items, direct);
        Check(list, direct);
        Check(new ArraySegment<T>(around, 2, count), direct);
        Check(around.AsMemory(2, count), direct);
        Check((ReadOnlyMemory<T>)around.AsMemory(2, count), direct);
        Check(new ReadOnlySequence<T>(around, 2, count), direct);
#if NET8_0_OR_GREATER
        int rows = count > 0 && count % 4 == 0 ? 4 : 1, columns = count / rows;
        Check(Fill(new T[rows, columns], items), direct);
        Check(Fill(new T[columns, 1, rows], items), direct);
        Check(Fill(new T[1, rows, columns, 1], items), direct);
#if NINO_CORE_NETSTANDARD
        direct = false; // .NET Standard 2.1 has no reference to the first element of an array of more dimensions.
#endif
        Check(Fill(new T[rows, 1, columns, 1, 1], items), direct);
#endif
    }

#if NET8_0_OR_GREATER
    private static Span<T> Elements<T>(Array array) =>
        MemoryMarshal.CreateSpan(ref Unsafe.As<byte, T>(ref MemoryMarshal.GetArrayDataReference(array)), array.Length);

    private static TArray Fill<TArray, T>(TArray array, T[] items) where TArray : class
    {
        items.CopyTo(Elements<T>((Array)(object)array));
        return array;
    }
#endif

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(100)]
    public void ClassesOfAFixedSize(int count)
    {
        var items = Items(count, Sealed);
        Check(items, true);
        Check(items.ToList(), false);
        if (count == 0)
            return;
        // A null object is one byte: the size is not the count's.
        items[count / 2] = null;
        Check(items, false);
    }

    [TestMethod]
    public void NullAndDefaultCollections()
    {
        Check<int[]>(null, true);
        Check<int?[]>(null, true);
        Check<(byte, int)[]>(null, true);
        Check<FixedTupleSealed[]>(null, true);
        Check<List<int>>(null, true);
        Check<List<int?>>(null, true);
        Check(default(ArraySegment<int?>), true);
        Check(default(Memory<int?>), true);
        Check(default(ReadOnlyMemory<int?>), true);
        Check(default(ReadOnlySequence<int?>), true);
        Check<int?[,]>(null, false);
    }

    [TestMethod]
    public void ValuesWhoseSizeIsNotKnownBefore()
    {
        Check("text", false);
        Check(Slot(0), false);
        Check(new[,] { { "a", null }, { "text", "" } }, false);
        // Memory that is not an array's.
        Check("text".AsMemory(), false);
        var first = new StorageMatrixTests.Segment<int>(new[] { 1, 2, 3 });
        var last = first.Append(new[] { 4, 5 });
        Check(new ReadOnlySequence<int>(first, 0, last, last.Memory.Length), false);
    }

    /// <summary>Generated code's calls (interceptors), one per kind.</summary>
    [TestMethod]
    public void CallsWithTheTypeKnown()
    {
        int?[] slots = Items(20, Slot);
        CheckWrite(NinoSerializer.Serialize(slots), true, w => NinoSerializer.Serialize(slots, w), "int?[]");
        List<int?> list = slots.ToList();
        CheckWrite(NinoSerializer.Serialize(list), true, w => NinoSerializer.Serialize(list, w), "List<int?>");
        int?[,] grid = { { 1, null, 3 }, { null, 5, 6 } };
        CheckWrite(NinoSerializer.Serialize(grid), true, w => NinoSerializer.Serialize(grid, w), "int?[,]");
        (byte, int)[] pairs = Items(20, Pair);
        CheckWrite(NinoSerializer.Serialize(pairs), true, w => NinoSerializer.Serialize(pairs, w), "(byte, int)[]");
        var pair = new KeyValuePair<int, short>(1, 2);
        CheckWrite(NinoSerializer.Serialize(pair), true, w => NinoSerializer.Serialize(pair, w), "KeyValuePair");
        FixedTupleSealed one = Sealed(1);
        CheckWrite(NinoSerializer.Serialize(one), true, w => NinoSerializer.Serialize(one, w), "FixedTupleSealed");
        // Another assembly's types: composed over CachedFormatter, whose formatter tells the size (#638).
        BlockWaypoint[] waypoints = Items(20, Waypoint);
        CheckWrite(NinoSerializer.Serialize(waypoints), true, w => NinoSerializer.Serialize(waypoints, w),
            "BlockWaypoint[]");
        List<BlockNested> blocks = Items(20, Block).ToList();
        CheckWrite(NinoSerializer.Serialize(blocks), true, w => NinoSerializer.Serialize(blocks, w),
            "List<BlockNested>");
        List<GenericBlock<double>> generics = Items(20, Generic).ToList();
        CheckWrite(NinoSerializer.Serialize(generics), true, w => NinoSerializer.Serialize(generics, w),
            "List<GenericBlock<double>>");
        FixedTupleSealed[] objects = Items(20, Sealed);
        CheckWrite(NinoSerializer.Serialize(objects), true, w => NinoSerializer.Serialize(objects, w),
            "FixedTupleSealed[]");
        var entry = new KeyValuePair<int, BlockWaypoint>(1, Waypoint(2));
        CheckWrite(NinoSerializer.Serialize(entry), true, w => NinoSerializer.Serialize(entry, w),
            "KeyValuePair<int, BlockWaypoint>");
        string[,] names = { { "a", null }, { "text", "" } };
        CheckWrite(NinoSerializer.Serialize(names), false, w => NinoSerializer.Serialize(names, w), "string[,]");
    }

    /// <summary>Slices written into the array they lie in, from every offset: straight into it where the block written
    /// does not meet the elements read, through the scratch buffer where it does.</summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(50)]
    public void SlicesWrittenOverTheirArray(int count)
    {
        CheckSlices(count, static i => i * 3 - 7);
        CheckSlices(count, Padded);
        CheckSlices(count, Slot);
        CheckSlices(count, static i => i % 5 == 1 ? (Guid?)null : new Guid(i, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11));
        CheckSlices(count, static i => (NinoNullable<int>)Slot(i));
        CheckSlices(count, Pair);
        CheckSlices(count, Block);
    }

    private static void CheckSlices<T>(int count, Func<int, T> item)
    {
        var items = Items(3 * count + 2, item);
        CheckSlice(items, count, static (array, from, length) => new ArraySegment<T>(array, from, length));
        CheckSlice(items, count, static (array, from, length) => array.AsMemory(from, length));
        CheckSlice(items, count, static (array, from, length) => (ReadOnlyMemory<T>)array.AsMemory(from, length));
        CheckSlice(items, count, static (array, from, length) => new ReadOnlySequence<T>(array, from, length));
    }

    private static void CheckSlice<T, TSlice>(T[] items, int count, Func<T[], int, int, TSlice> slice)
    {
        int first = count + 1, from = first * Unsafe.SizeOf<T>(), to = from + count * Unsafe.SizeOf<T>();
        byte[] expected = NinoSerializer.Serialize(slice(items, first, count));
        int block = expected.Length - sizeof(int);
        for (int start = 0; start + expected.Length <= items.Length * Unsafe.SizeOf<T>(); start += count > 3 ? 13 : 1)
        {
            var array = (T[])items.Clone();
            var writer = new OverWriter(() => Bytes(array), start);
            NinoSerializer.Serialize(slice(array, first, count), writer);
            string what = $"{typeof(TSlice)} of {count}, over byte {start}";
            AssertBytes(expected, writer.Written, what);
            Assert.AreEqual(start + sizeof(int) < to && from < start + sizeof(int) + block, writer.Scratch, what);
        }
    }

    private static Span<byte> Bytes<T>(T[] array) =>
        MemoryMarshal.CreateSpan(ref Unsafe.As<T, byte>(ref array[0]), array.Length * Unsafe.SizeOf<T>());

    /// <summary>Values that are smaller written than in memory, written over themselves.</summary>
    [TestMethod]
    public void CollectionsWrittenOverThemselves()
    {
        const int count = 48;
        var array = Items(count, Pair);
        CheckOver(array, () => Bytes(array));
#if NET8_0_OR_GREATER
        var list = Items(count, Pair).ToList();
        CheckOver(list, () => MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(list)));
        CheckGrid(new (byte, int)[6, 8]);
        CheckGrid(new (byte, int)[2, 3, 8]);
        CheckGrid(new (byte, int)[2, 2, 3, 4]);
        CheckGrid(new (byte, int)[2, 2, 2, 2, 3]);

        static void CheckGrid<TArray>(TArray grid) where TArray : class
        {
            Fill(grid, Items(count, Pair));
            CheckOver(grid, () => MemoryMarshal.AsBytes(Elements<(byte, int)>((Array)(object)grid)));
        }
#endif

        static void CheckOver<T>(T value, BytesOf bytes)
        {
            byte[] expected = NinoSerializer.Serialize(value);
            var writer = new OverWriter(bytes);
            NinoSerializer.Serialize(value, writer);
            AssertBytes(expected, writer.Written, typeof(T).ToString());
            Assert.IsTrue(writer.Scratch, typeof(T).ToString());
        }
    }

    [TestMethod]
    public void AWriterThatThrowsIsLeftWhereItWas()
    {
        CheckThrows(Items(5, static i => i));
        CheckThrows(Items(5, Slot));
        CheckThrows(Items(5, Pair).ToList());
        CheckThrows(new int?[,] { { 1, null }, { 3, 4 } });
        CheckThrows(Items(5, Sealed));
        CheckThrows(Sealed(1));
        CheckThrows(Block(1));
        CheckThrows(new KeyValuePair<int, short>(1, 2));
        CheckThrows("text");

        static void CheckThrows<T>(T value)
        {
            var writer = new StingyBufferWriter { OnGetSpan = static () => throw new TimeoutException() };
            Assert.ThrowsExactly<TimeoutException>(() => NinoSerializer.Serialize(value, writer));
            Assert.AreEqual(0, writer.Written.Length, typeof(T).ToString());
            Assert.IsFalse(ScratchInUse(), typeof(T).ToString());
            writer.OnGetSpan = null;
            NinoSerializer.Serialize(value, writer);
            AssertBytes(NinoSerializer.Serialize(value), writer.Written, typeof(T).ToString());
        }
    }

    /// <summary><c>GetSpan</c> is the caller's code, and may change what is being written.</summary>
    [TestMethod]
    public void ValuesChangedByTheWriter()
    {
        var list = Items(3, Slot).ToList();
        byte[] expected = NinoSerializer.Serialize(list);
        var writer = new StingyBufferWriter { OnGetSpan = () => list.AddRange(new int?[100]) };
        NinoSerializer.Serialize(list, writer);
        AssertBytes(expected, writer.Written, "a list keeps the count it had");
        Assert.AreEqual(1, writer.GetSpanCalls);

        ClearsAnElement(Items(3, Sealed));

        static void ClearsAnElement<T>(T[] items) where T : class
        {
            var writer = new StingyBufferWriter { OnGetSpan = () => items[1] = null };
            Assert.ThrowsExactly<InvalidOperationException>(() => NinoSerializer.Serialize(items, writer));
            Assert.AreEqual(0, writer.Written.Length);
        }
    }
}
