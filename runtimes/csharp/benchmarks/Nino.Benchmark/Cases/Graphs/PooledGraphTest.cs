using System;
#if !NINO_BENCH_V3
using LuminPack;
#endif
using System.Collections.Generic;
using System.Linq;
using MemoryPack;
using MessagePack;
using Nino.Core;
using ProtoBuf;

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// Pooling without strings, so steady state allocates nothing: a pooled graph, and a list of pooled elements.
/// "New" creates everything; "Pooled" returns what it got so the next call reuses it; MemoryPack overwrites the
/// previous result in place. MessagePack and protobuf-net read new instances only: neither overwrites one in place.
/// </summary>
[NinoJob(payload: false, minMax: false)]
public class PooledGraphTest
{
    private static readonly PooledNode Node = PooledNode.Create(new Random(1));
    private static readonly List<PooledLeaf> Leaves =
        Enumerable.Range(0, 100).Select(_ => PooledLeaf.Create(new Random(2))).ToList();
#if NINO_BENCH_V3
    private static readonly byte[] NinoNode = NinoGen.Serializer.Serialize(Node);
#else
    private static readonly byte[] NinoNode = NinoSerializer.Serialize(Node);
#endif
    private static readonly byte[] MemoryPackNode = MemoryPackSerializer.Serialize(Node);
#if NINO_BENCH_V3
    private static readonly byte[] NinoLeaves = NinoGen.Serializer.Serialize(Leaves);
#else
    private static readonly byte[] NinoLeaves = NinoSerializer.Serialize(Leaves);
#endif
    private static readonly byte[] MemoryPackLeaves = MemoryPackSerializer.Serialize(Leaves);

    private static readonly List<PlainLeaf> Plain =
        Enumerable.Range(0, 100).Select(_ => PlainLeaf.Create(new Random(2))).ToList();
#if NINO_BENCH_V3
    private static readonly byte[] NinoPlain = NinoGen.Serializer.Serialize(Plain);
#else
    private static readonly byte[] NinoPlain = NinoSerializer.Serialize(Plain);
#endif
    private static readonly byte[] MemoryPackPlain = MemoryPackSerializer.Serialize(Plain);
    private static readonly byte[] MessagePackLeaves = MessagePackSerializer.Serialize(Leaves);
#if !NINO_BENCH_V3
    private static readonly byte[] LuminPackNode = LuminPackBuffers.Bytes(Node, (value, writer) => LuminPackSerializer.Serialize(value, writer));
    private static readonly byte[] LuminPackLeaves = LuminPackBuffers.Bytes(Leaves, (value, writer) => LuminPackSerializer.Serialize(value, writer));
    private static readonly byte[] LuminPackPlain = LuminPackBuffers.Bytes(Plain, (value, writer) => LuminPackSerializer.Serialize(value, writer));
    private static readonly byte[] MessagePackNode = MessagePackSerializer.Serialize(Node);
    private static readonly byte[] ProtobufNode = ProtobufModel.Serialize(Node);
    private static readonly byte[] ProtobufLeaves = ProtobufModel.Serialize(Leaves);
    private static readonly byte[] MessagePackPlain = MessagePackSerializer.Serialize(Plain);
    private static readonly byte[] ProtobufPlain = ProtobufModel.Serialize(Plain);
#endif

    // Keep BenchmarkDotNet listing order across the shared and v4-only blocks.
    [Benchmark(sourceCodeLineNumber: 1, Baseline = true), BenchmarkCategory("Plain")]
    public List<PlainLeaf> NinoPlainNew()
    {
#if NINO_BENCH_V3
        NinoGen.Deserializer.Deserialize(NinoPlain, out List<PlainLeaf> ret);
        return ret;
#else
        return NinoDeserializer.Deserialize<List<PlainLeaf>>(NinoPlain);
#endif
    }

    [Benchmark(sourceCodeLineNumber: 2), BenchmarkCategory("Plain")]
    public List<PlainLeaf> MemoryPackPlainNew() => MemoryPackSerializer.Deserialize<List<PlainLeaf>>(MemoryPackPlain);

    private PooledNode _memoryPackNode;
    private List<PooledLeaf> _memoryPackLeaves, _ninoLeaves;

    [GlobalSetup]
    public void Setup()
    {
        _memoryPackNode = MemoryPackSerializer.Deserialize<PooledNode>(MemoryPackNode);
        _memoryPackLeaves = MemoryPackSerializer.Deserialize<List<PooledLeaf>>(MemoryPackLeaves);
#if NINO_BENCH_V3
        NinoGen.Deserializer.Deserialize(NinoLeaves, out _ninoLeaves);
#else
        _ninoLeaves = NinoDeserializer.Deserialize<List<PooledLeaf>>(NinoLeaves);
#endif
    }

    [Benchmark(sourceCodeLineNumber: 5, Baseline = true), BenchmarkCategory("Node")]
    public PooledNode NinoNodeNew()
    {
#if NINO_BENCH_V3
        NinoGen.Deserializer.Deserialize(NinoNode, out PooledNode ret);
        return ret;
#else
        return NinoDeserializer.Deserialize<PooledNode>(NinoNode);
#endif
    }

    [Benchmark(sourceCodeLineNumber: 7), BenchmarkCategory("Node")]
    public PooledNode MemoryPackNodeNew() => MemoryPackSerializer.Deserialize<PooledNode>(MemoryPackNode);

    [Benchmark(sourceCodeLineNumber: 10), BenchmarkCategory("Node")]
    public PooledNode MemoryPackNodeOverwrite()
    {
        MemoryPackSerializer.Deserialize(MemoryPackNode, ref _memoryPackNode);
        return _memoryPackNode;
    }

    [Benchmark(sourceCodeLineNumber: 11, Baseline = true), BenchmarkCategory("Leaves")]
    public List<PooledLeaf> NinoLeavesNew()
    {
#if NINO_BENCH_V3
        NinoGen.Deserializer.Deserialize(NinoLeaves, out List<PooledLeaf> ret);
        return ret;
#else
        return NinoDeserializer.Deserialize<List<PooledLeaf>>(NinoLeaves);
#endif
    }

    /// <summary>Reuses the list in both builds. v3 reads new elements because it has no object overwrite overload.</summary>
    [Benchmark(sourceCodeLineNumber: 13), BenchmarkCategory("Leaves")]
    public List<PooledLeaf> NinoLeavesInPlace()
    {
#if NINO_BENCH_V3
        var reader = new Reader(NinoLeaves);
        NinoGen.Deserializer.Deserialize(_ninoLeaves, ref reader);
#else
        NinoDeserializer.Deserialize(NinoLeaves, ref _ninoLeaves);
#endif
        return _ninoLeaves;
    }

    [Benchmark(sourceCodeLineNumber: 14), BenchmarkCategory("Leaves")]
    public List<PooledLeaf> MemoryPackLeavesNew() => MemoryPackSerializer.Deserialize<List<PooledLeaf>>(MemoryPackLeaves);

    [Benchmark(sourceCodeLineNumber: 15), BenchmarkCategory("Leaves")]
    public List<PooledLeaf> MessagePackLeavesNew() => MessagePackSerializer.Deserialize<List<PooledLeaf>>(MessagePackLeaves);

    [Benchmark(sourceCodeLineNumber: 17), BenchmarkCategory("Leaves")]
    public List<PooledLeaf> MemoryPackLeavesOverwrite()
    {
        MemoryPackSerializer.Deserialize(MemoryPackLeaves, ref _memoryPackLeaves);
        return _memoryPackLeaves;
    }

#if !NINO_BENCH_V3
    [Benchmark(sourceCodeLineNumber: 3), BenchmarkCategory("Plain")]
    public List<PlainLeaf> MessagePackPlainNew() => MessagePackSerializer.Deserialize<List<PlainLeaf>>(MessagePackPlain);

    [Benchmark(sourceCodeLineNumber: 4), BenchmarkCategory("Plain")]
    public List<PlainLeaf> ProtobufPlainNew() => Serializer.Deserialize<List<PlainLeaf>>(new ReadOnlySpan<byte>(ProtobufPlain));

    [Benchmark(sourceCodeLineNumber: 6), BenchmarkCategory("Node")]
    public int NinoNodePooled()
    {
        var node = NinoDeserializer.Deserialize<PooledNode>(NinoNode);
        int id = node.Id;
        node.ReturnToPool();
        return id;
    }

    [Benchmark(sourceCodeLineNumber: 8), BenchmarkCategory("Node")]
    public PooledNode MessagePackNodeNew() => MessagePackSerializer.Deserialize<PooledNode>(MessagePackNode);

    [Benchmark(sourceCodeLineNumber: 9), BenchmarkCategory("Node")]
    public PooledNode ProtobufNodeNew() => Serializer.Deserialize<PooledNode>(new ReadOnlySpan<byte>(ProtobufNode));

    /// <summary>A new list each time, its elements taken from the pool and returned after use.</summary>
    [Benchmark(sourceCodeLineNumber: 12), BenchmarkCategory("Leaves")]
    public int NinoLeavesPooledElements()
    {
        var leaves = NinoDeserializer.Deserialize<List<PooledLeaf>>(NinoLeaves);
        int count = leaves.Count;
        foreach (var leaf in leaves)
            leaf.ReturnToPool();
        return count;
    }

    [Benchmark(sourceCodeLineNumber: 16), BenchmarkCategory("Leaves")]
    public List<PooledLeaf> ProtobufLeavesNew() =>
        Serializer.Deserialize<List<PooledLeaf>>(new ReadOnlySpan<byte>(ProtobufLeaves));

    [Benchmark, BenchmarkCategory("Plain")]
    public List<PlainLeaf> LuminPackPlainNew() => LuminPackSerializer.Deserialize<List<PlainLeaf>>(LuminPackPlain);

    [Benchmark, BenchmarkCategory("Node")]
    public PooledNode LuminPackNodeNew() => LuminPackSerializer.Deserialize<PooledNode>(LuminPackNode);

    [Benchmark, BenchmarkCategory("Leaves")]
    public List<PooledLeaf> LuminPackLeavesNew() => LuminPackSerializer.Deserialize<List<PooledLeaf>>(LuminPackLeaves);
#endif
}
