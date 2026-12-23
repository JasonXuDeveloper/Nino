using System;
using System.Collections.Generic;
using System.Linq;
using MemoryPack;
using MessagePack;
#if !NINO_BENCH_V3
using Nino.Core;
using LuminPack;
#endif
using ProtoBuf;

#nullable disable
namespace Nino.Benchmark;

[NinoJob(payload: false, minMax: false)]
public class PooledTest
{
    private static readonly PooledSimpleClass Value = PooledSimpleClass.From(SimpleClass.Create());
#if NINO_BENCH_V3
    private static readonly byte[] NinoData = NinoGen.Serializer.Serialize(Value);
#else
    private static readonly byte[] NinoData = NinoSerializer.Serialize(Value);
#endif
    private static readonly byte[] MemoryPackData = MemoryPackSerializer.Serialize(Value);
#if !NINO_BENCH_V3
    private static readonly byte[] LuminPackData = LuminPackBuffers.Bytes(Value, (value, writer) => LuminPackSerializer.Serialize(value, writer));
    private static readonly byte[] MessagePackData = MessagePackSerializer.Serialize(Value);
    private static readonly byte[] ProtobufData = ProtobufModel.Serialize(Value);
#endif

    private PooledSimpleClass _memoryPackTarget;

    [GlobalSetup]
    public void Setup() => _memoryPackTarget = MemoryPackSerializer.Deserialize<PooledSimpleClass>(MemoryPackData);

    // Keep BenchmarkDotNet listing order across the shared and v4-only blocks.
    [Benchmark(sourceCodeLineNumber: 1, Baseline = true), BenchmarkCategory("PooledDeserialize")]
    public PooledSimpleClass NinoDeserializeNew()
    {
#if NINO_BENCH_V3
        NinoGen.Deserializer.Deserialize(NinoData, out PooledSimpleClass value);
        return value;
#else
        // Nothing is ever returned here, so the pool stays empty and every call creates the graph.
        return NinoDeserializer.Deserialize<PooledSimpleClass>(NinoData);
#endif
    }

    [Benchmark(sourceCodeLineNumber: 3), BenchmarkCategory("PooledDeserialize")]
    public PooledSimpleClass MemoryPackDeserializeNew() => MemoryPackSerializer.Deserialize<PooledSimpleClass>(MemoryPackData);

    [Benchmark(sourceCodeLineNumber: 6), BenchmarkCategory("PooledDeserialize")]
    public PooledSimpleClass MemoryPackDeserializeOverwrite()
    {
        MemoryPackSerializer.Deserialize(MemoryPackData, ref _memoryPackTarget);
        return _memoryPackTarget;
    }

#if !NINO_BENCH_V3
    [Benchmark(sourceCodeLineNumber: 2), BenchmarkCategory("PooledDeserialize")]
    public int NinoDeserializePooled()
    {
        var value = NinoDeserializer.Deserialize<PooledSimpleClass>(NinoData);
        int id = value.Id;
        value.ReturnToPool();
        return id;
    }

    [Benchmark(sourceCodeLineNumber: 4), BenchmarkCategory("PooledDeserialize")]
    public PooledSimpleClass MessagePackDeserializeNew() => MessagePackSerializer.Deserialize<PooledSimpleClass>(MessagePackData);

    [Benchmark(sourceCodeLineNumber: 5), BenchmarkCategory("PooledDeserialize")]
    public PooledSimpleClass ProtobufDeserializeNew() =>
        Serializer.Deserialize<PooledSimpleClass>(new ReadOnlySpan<byte>(ProtobufData));

    [Benchmark(sourceCodeLineNumber: 7), BenchmarkCategory("PooledDeserialize")]
    public PooledSimpleClass LuminPackDeserializeNew() => LuminPackSerializer.Deserialize<PooledSimpleClass>(LuminPackData);
#endif
}
