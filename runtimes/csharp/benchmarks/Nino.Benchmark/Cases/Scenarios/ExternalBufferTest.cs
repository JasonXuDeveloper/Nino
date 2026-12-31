using System;
using System.Buffers;
using System.Linq;
using BenchmarkDotNet.Attributes;
using MemoryPack;
using MessagePack;
#if !NINO_BENCH_V3
using LuminPack;
using LuminPack.Option;
using Nino.Core;
#endif
using ProtoBuf;

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// The caller's buffers rather than Nino's own: values written to an <see cref="ArrayBufferWriter{T}"/> (reset per
/// operation, so nothing is allocated), which Nino fills through its external-writer paths (a value whose size is known
/// before it is written straight into the writer's span, other values through its scratch buffer), and an <c>int[]</c>
/// read from a <see cref="ReadOnlySequence{T}"/> of three segments, which Nino first copies into one span. Every
/// serializer gets the same writer and the same three segments: <c>int[1000]</c> and <c>Memory&lt;int&gt;</c> of 1,000
/// (raw blocks), <c>int?[1000]</c> and <c>int?[8, 8]</c> (every fifth element null; MemoryPack's are <c>SafeNullable</c>,
/// as in CollectionsTest), a <see cref="FixedClass"/> and 100 of them (sealed, one size for every value),
/// <c>SimpleClass[100]</c> (a class graph), and the segmented <c>int[1000]</c>. protobuf-net has no serializer for
/// <c>Memory&lt;T&gt;</c> and none for a multi-dimensional array, and v3's generator writes no overload for one of a
/// nullable value.
/// </summary>
[NinoJob]
public class ExternalBufferTest
{
    private const int N = 1000;

    private static readonly int[] Ints = Enumerable.Range(0, N).Select(i => i * 7919).ToArray();
    private static readonly Memory<int> MemoryValue = Enumerable.Range(0, N).ToArray();
    private static readonly SimpleClass[] SimpleClasses;
    private static readonly int?[] Nullables = NullableIntCollections.Memory().ToArray();
    private static readonly SafeNullable<int>[] NullablesAsSafeNullable = SafeNullables.From(Nullables);
    private static readonly FixedClass FixedClass = FixedClass.Create(new Random(5));
    private static readonly FixedClass[] FixedClasses =
        Enumerable.Range(0, 100).Select(i => FixedClass.Create(new Random(6 + i))).ToArray();
#if !NINO_BENCH_V3
    private static readonly NullableIntsIn<int?[]> NullablesProtobuf = new() { Items = Nullables };
    private static readonly int?[,] NullableGrid = NullableIntCollections.Grid(8, 8);
    private static readonly SafeNullable<int>[,] NullableGridAsSafeNullable = SafeNullables.From(NullableGrid);
#endif

    private static readonly ReadOnlySequence<byte> NinoSegmentedInts;
    private static readonly ReadOnlySequence<byte> MemoryPackSegmentedInts;
#if !NINO_BENCH_V3
    private static readonly ReadOnlySequence<byte> MessagePackSegmentedInts;
    private static readonly ReadOnlySequence<byte> ProtobufSegmentedInts;
    private static readonly ReadOnlySequence<byte> LuminPackSegmentedInts;
#endif

    // Large enough for every case, so no write grows it once warmed.
    private readonly ArrayBufferWriter<byte> _buffer = new(1 << 20);
#if NINO_BENCH_V3
    private readonly byte[] _segmentScratch = new byte[1 << 16];
#endif

    static ExternalBufferTest()
    {
#if !NINO_BENCH_V3
        _ = ProtobufModel.Ready;
#endif
        SimpleClasses = Enumerable.Range(0, 100).Select(_ => SimpleClass.Create()).ToArray();

#if NINO_BENCH_V3
        NinoSegmentedInts = Split(NinoGen.Serializer.Serialize(Ints));
#else
        NinoSegmentedInts = Split(NinoSerializer.Serialize(Ints));
#endif
        MemoryPackSegmentedInts = Split(MemoryPackSerializer.Serialize(Ints));

#if NINO_BENCH_V3
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalInts), NinoGen.Serializer.Serialize(Ints).Length);
        // v3 has no overload for Memory<int>, but can write its span.
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalMemory), NinoGen.Serializer.Serialize(MemoryValue.Span).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalClasses), NinoGen.Serializer.Serialize(SimpleClasses).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalNullables), NinoGen.Serializer.Serialize(Nullables).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalFixedClass), NinoGen.Serializer.Serialize(FixedClass).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalFixedClasses), NinoGen.Serializer.Serialize(FixedClasses).Length);
#else
        MessagePackSegmentedInts = Split(MessagePackSerializer.Serialize(Ints));
        ProtobufSegmentedInts = Split(ProtobufModel.Serialize(Ints));
        var lumin = new ArrayBufferWriter<byte>(1 << 20);
        LuminPackSerializer.Serialize<int[], LuminPackDeclaredOptions>(Ints, lumin);
        LuminPackSegmentedInts = Split(lumin.WrittenSpan.ToArray());
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeExternalInts), lumin.WrittenCount);
        lumin.ResetWrittenCount();
        LuminPackSerializer.Serialize<Memory<int>, LuminPackDeclaredOptions>(MemoryValue, lumin);
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeExternalMemory), lumin.WrittenCount);
        lumin.ResetWrittenCount();
        LuminPackSerializer.Serialize<SimpleClass[], LuminPackDeclaredOptions>(SimpleClasses, lumin);
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeExternalClasses), lumin.WrittenCount);
        lumin.ResetWrittenCount();
        LuminPackSerializer.Serialize<int?[], LuminPackDeclaredOptions>(Nullables, lumin);
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeExternalNullables), lumin.WrittenCount);
        lumin.ResetWrittenCount();
        LuminPackSerializer.Serialize<int?[,], LuminPackDeclaredOptions>(NullableGrid, lumin);
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeExternalNullableGrid), lumin.WrittenCount);
        lumin.ResetWrittenCount();
        LuminPackSerializer.Serialize<FixedClass, LuminPackDeclaredOptions>(FixedClass, lumin);
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeExternalFixedClass), lumin.WrittenCount);
        lumin.ResetWrittenCount();
        LuminPackSerializer.Serialize<FixedClass[], LuminPackDeclaredOptions>(FixedClasses, lumin);
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeExternalFixedClasses), lumin.WrittenCount);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalInts), NinoSerializer.Serialize(Ints).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalMemory), NinoSerializer.Serialize(MemoryValue).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalClasses), NinoSerializer.Serialize(SimpleClasses).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalNullables), NinoSerializer.Serialize(Nullables).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalNullableGrid), NinoSerializer.Serialize(NullableGrid).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalFixedClass), NinoSerializer.Serialize(FixedClass).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeExternalFixedClasses), NinoSerializer.Serialize(FixedClasses).Length);
        BenchmarkPayloadRegistry.Register(nameof(MessagePackSerializeExternalInts), MessagePackSerializer.Serialize(Ints).Length);
        BenchmarkPayloadRegistry.Register(nameof(ProtobufSerializeExternalInts), ProtobufModel.Serialize(Ints).Length);
        BenchmarkPayloadRegistry.Register(nameof(MessagePackSerializeExternalMemory), MessagePackSerializer.Serialize(MemoryValue).Length);
        BenchmarkPayloadRegistry.Register(nameof(MessagePackSerializeExternalClasses), MessagePackSerializer.Serialize(SimpleClasses).Length);
        BenchmarkPayloadRegistry.Register(nameof(ProtobufSerializeExternalClasses), ProtobufModel.Serialize(SimpleClasses).Length);
        BenchmarkPayloadRegistry.Register(nameof(MessagePackSerializeExternalNullables), MessagePackSerializer.Serialize(Nullables).Length);
        BenchmarkPayloadRegistry.Register(nameof(ProtobufSerializeExternalNullables), ProtobufModel.Serialize(NullablesProtobuf).Length);
        BenchmarkPayloadRegistry.Register(nameof(MessagePackSerializeExternalNullableGrid), MessagePackSerializer.Serialize(NullableGrid).Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeExternalNullableGrid), MemoryPackSerializer.Serialize(NullableGridAsSafeNullable).Length);
        BenchmarkPayloadRegistry.Register(nameof(MessagePackSerializeExternalFixedClass), MessagePackSerializer.Serialize(FixedClass).Length);
        BenchmarkPayloadRegistry.Register(nameof(ProtobufSerializeExternalFixedClass), ProtobufModel.Serialize(FixedClass).Length);
        BenchmarkPayloadRegistry.Register(nameof(MessagePackSerializeExternalFixedClasses), MessagePackSerializer.Serialize(FixedClasses).Length);
        BenchmarkPayloadRegistry.Register(nameof(ProtobufSerializeExternalFixedClasses), ProtobufModel.Serialize(FixedClasses).Length);
#endif
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeExternalInts), MemoryPackSerializer.Serialize(Ints).Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeExternalMemory), MemoryPackSerializer.Serialize(MemoryValue).Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeExternalClasses), MemoryPackSerializer.Serialize(SimpleClasses).Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeExternalNullables), MemoryPackSerializer.Serialize(NullablesAsSafeNullable).Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeExternalFixedClass), MemoryPackSerializer.Serialize(FixedClass).Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeExternalFixedClasses), MemoryPackSerializer.Serialize(FixedClasses).Length);
    }

    /// <summary>Three segments of about a third of <paramref name="bytes"/> each, each in an array of its own.</summary>
    private static ReadOnlySequence<byte> Split(byte[] bytes)
    {
        int third = bytes.Length / 3;
        var first = new Segment(bytes.AsMemory(0, third).ToArray(), 0);
        var second = first.Append(bytes.AsMemory(third, third).ToArray());
        var last = second.Append(bytes.AsMemory(2 * third).ToArray());
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(byte[] bytes, long runningIndex)
        {
            Memory = bytes;
            RunningIndex = runningIndex;
        }

        public Segment Append(byte[] bytes)
        {
            var next = new Segment(bytes, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ExternalIntsSerialize")]
    public int NinoSerializeExternalInts()
    {
        _buffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(Ints, _buffer);
#else
        NinoSerializer.Serialize(Ints, _buffer);
#endif
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalIntsSerialize")]
    public int MemoryPackSerializeExternalInts()
    {
        _buffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_buffer, Ints);
        return _buffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ExternalMemorySerialize")]
    public int NinoSerializeExternalMemory()
    {
        _buffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(MemoryValue.Span, _buffer);
#else
        NinoSerializer.Serialize(MemoryValue, _buffer);
#endif
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalMemorySerialize")]
    public int MemoryPackSerializeExternalMemory()
    {
        _buffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_buffer, MemoryValue);
        return _buffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ExternalClassesSerialize")]
    public int NinoSerializeExternalClasses()
    {
        _buffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(SimpleClasses, _buffer);
#else
        NinoSerializer.Serialize(SimpleClasses, _buffer);
#endif
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalClassesSerialize")]
    public int MemoryPackSerializeExternalClasses()
    {
        _buffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_buffer, SimpleClasses);
        return _buffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ExternalNullablesSerialize")]
    public int NinoSerializeExternalNullables()
    {
        _buffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(Nullables, _buffer);
#else
        NinoSerializer.Serialize(Nullables, _buffer);
#endif
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalNullablesSerialize")]
    public int MemoryPackSerializeExternalNullables()
    {
        _buffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_buffer, NullablesAsSafeNullable);
        return _buffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ExternalFixedClassSerialize")]
    public int NinoSerializeExternalFixedClass()
    {
        _buffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(FixedClass, _buffer);
#else
        NinoSerializer.Serialize(FixedClass, _buffer);
#endif
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalFixedClassSerialize")]
    public int MemoryPackSerializeExternalFixedClass()
    {
        _buffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_buffer, FixedClass);
        return _buffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ExternalFixedClassesSerialize")]
    public int NinoSerializeExternalFixedClasses()
    {
        _buffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(FixedClasses, _buffer);
#else
        NinoSerializer.Serialize(FixedClasses, _buffer);
#endif
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalFixedClassesSerialize")]
    public int MemoryPackSerializeExternalFixedClasses()
    {
        _buffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_buffer, FixedClasses);
        return _buffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("SegmentedIntsDeserialize")]
    public int[] NinoDeserializeSegmentedInts()
    {
#if NINO_BENCH_V3
        // v3 reads a span only: the segments are copied into one first (into a reused array, as v4 copies them).
        var bytes = _segmentScratch.AsSpan(0, (int)NinoSegmentedInts.Length);
        NinoSegmentedInts.CopyTo(bytes);
        NinoGen.Deserializer.Deserialize(bytes, out int[] ret);
        return ret;
#else
        return NinoDeserializer.Deserialize<int[]>(NinoSegmentedInts);
#endif
    }

    [Benchmark, BenchmarkCategory("SegmentedIntsDeserialize")]
    public int[] MemoryPackDeserializeSegmentedInts() => MemoryPackSerializer.Deserialize<int[]>(MemoryPackSegmentedInts);

#if !NINO_BENCH_V3
    [Benchmark, BenchmarkCategory("ExternalIntsSerialize")]
    public int MessagePackSerializeExternalInts()
    {
        _buffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_buffer, Ints);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalIntsSerialize")]
    public int ProtobufSerializeExternalInts()
    {
        _buffer.ResetWrittenCount();
        Serializer.Serialize<int[]>(_buffer, Ints);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalMemorySerialize")]
    public int MessagePackSerializeExternalMemory()
    {
        _buffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_buffer, MemoryValue);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalClassesSerialize")]
    public int MessagePackSerializeExternalClasses()
    {
        _buffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_buffer, SimpleClasses);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalClassesSerialize")]
    public int ProtobufSerializeExternalClasses()
    {
        _buffer.ResetWrittenCount();
        Serializer.Serialize<SimpleClass[]>(_buffer, SimpleClasses);
        return _buffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ExternalNullableGridSerialize")]
    public int NinoSerializeExternalNullableGrid()
    {
        _buffer.ResetWrittenCount();
        NinoSerializer.Serialize(NullableGrid, _buffer);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalNullableGridSerialize")]
    public int MemoryPackSerializeExternalNullableGrid()
    {
        _buffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_buffer, NullableGridAsSafeNullable);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalNullableGridSerialize")]
    public int MessagePackSerializeExternalNullableGrid()
    {
        _buffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_buffer, NullableGrid);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalNullableGridSerialize")]
    public int LuminPackSerializeExternalNullableGrid()
    {
        _buffer.ResetWrittenCount();
        LuminPackSerializer.Serialize<int?[,], LuminPackDeclaredOptions>(NullableGrid, _buffer);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalNullablesSerialize")]
    public int MessagePackSerializeExternalNullables()
    {
        _buffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_buffer, Nullables);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalNullablesSerialize")]
    public int ProtobufSerializeExternalNullables()
    {
        _buffer.ResetWrittenCount();
        Serializer.Serialize<NullableIntsIn<int?[]>>(_buffer, NullablesProtobuf);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalNullablesSerialize")]
    public int LuminPackSerializeExternalNullables()
    {
        _buffer.ResetWrittenCount();
        LuminPackSerializer.Serialize<int?[], LuminPackDeclaredOptions>(Nullables, _buffer);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalFixedClassSerialize")]
    public int MessagePackSerializeExternalFixedClass()
    {
        _buffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_buffer, FixedClass);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalFixedClassSerialize")]
    public int ProtobufSerializeExternalFixedClass()
    {
        _buffer.ResetWrittenCount();
        Serializer.Serialize<FixedClass>(_buffer, FixedClass);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalFixedClassSerialize")]
    public int LuminPackSerializeExternalFixedClass()
    {
        _buffer.ResetWrittenCount();
        LuminPackSerializer.Serialize<FixedClass, LuminPackDeclaredOptions>(FixedClass, _buffer);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalFixedClassesSerialize")]
    public int MessagePackSerializeExternalFixedClasses()
    {
        _buffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_buffer, FixedClasses);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalFixedClassesSerialize")]
    public int ProtobufSerializeExternalFixedClasses()
    {
        _buffer.ResetWrittenCount();
        Serializer.Serialize<FixedClass[]>(_buffer, FixedClasses);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalFixedClassesSerialize")]
    public int LuminPackSerializeExternalFixedClasses()
    {
        _buffer.ResetWrittenCount();
        LuminPackSerializer.Serialize<FixedClass[], LuminPackDeclaredOptions>(FixedClasses, _buffer);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("SegmentedIntsDeserialize")]
    public int[] MessagePackDeserializeSegmentedInts() => MessagePackSerializer.Deserialize<int[]>(MessagePackSegmentedInts);

    [Benchmark, BenchmarkCategory("SegmentedIntsDeserialize")]
    public int[] ProtobufDeserializeSegmentedInts() => Serializer.Deserialize<int[]>(ProtobufSegmentedInts);

    [Benchmark, BenchmarkCategory("ExternalIntsSerialize")]
    public int LuminPackSerializeExternalInts()
    {
        _buffer.ResetWrittenCount();
        LuminPackSerializer.Serialize<int[], LuminPackDeclaredOptions>(Ints, _buffer);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalMemorySerialize")]
    public int LuminPackSerializeExternalMemory()
    {
        _buffer.ResetWrittenCount();
        LuminPackSerializer.Serialize<Memory<int>, LuminPackDeclaredOptions>(MemoryValue, _buffer);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ExternalClassesSerialize")]
    public int LuminPackSerializeExternalClasses()
    {
        _buffer.ResetWrittenCount();
        LuminPackSerializer.Serialize<SimpleClass[], LuminPackDeclaredOptions>(SimpleClasses, _buffer);
        return _buffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("SegmentedIntsDeserialize")]
    public int[] LuminPackDeserializeSegmentedInts() => LuminPackSerializer.Deserialize<int[]>(in LuminPackSegmentedInts);
#endif
}
