#if !NINO_BENCH_V3
using System;
using System.Collections.Generic;
using System.Linq;
using MemoryPack;
using Nino.Core;

#nullable disable
namespace Nino.Benchmark;

/// <summary>A node of a tracked graph: a back reference to its graph (a cycle), a shared tag and a peer.</summary>
[NinoType(trackReferences: true)]
[MemoryPackable(GenerateType.CircularReference)]
public sealed partial class RefNode
{
    [MemoryPackOrder(0)] public int Id;
    [MemoryPackOrder(1)] public double Weight;
    [MemoryPackOrder(2)] public RefGraph Graph;
    [MemoryPackOrder(3)] public RefTag Tag;
    [MemoryPackOrder(4)] public RefNode Peer;
}

/// <summary>Shared by many nodes.</summary>
[NinoType(trackReferences: true)]
[MemoryPackable(GenerateType.CircularReference)]
public sealed partial class RefTag
{
    [MemoryPackOrder(0)] public int Id;
    [MemoryPackOrder(1)] public string Name;
}

/// <summary>The root: every node points back to it.</summary>
[NinoType(trackReferences: true)]
[MemoryPackable(GenerateType.CircularReference)]
public sealed partial class RefGraph
{
    [MemoryPackOrder(0)] public int Version;
    [MemoryPackOrder(1)] public List<RefNode> Nodes;
    [MemoryPackOrder(2)] public List<RefTag> Tags;

    /// <summary>
    /// <paramref name="count"/> nodes sharing 16 tags; each node's peer is an earlier node (a back reference, so the
    /// nesting stays shallow), and every node refers back to the graph.
    /// </summary>
    public static RefGraph Create(int count)
    {
        var r = new Random(3);
        var graph = new RefGraph
        {
            Version = 1,
            Nodes = new List<RefNode>(count),
            Tags = Enumerable.Range(0, 16).Select(i => new RefTag { Id = i, Name = "tag" + i }).ToList()
        };
        for (int i = 0; i < count; i++)
        {
            graph.Nodes.Add(new RefNode
            {
                Id = i, Weight = r.NextDouble(), Graph = graph, Tag = graph.Tags[r.Next(graph.Tags.Count)],
                Peer = i == 0 ? null : graph.Nodes[r.Next(i)]
            });
        }

        return graph;
    }
}
#endif
