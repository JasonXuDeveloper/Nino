#if !NINO_BENCH_V3
using MemoryPack;

namespace Nino.Benchmark;

/// <summary>
/// Reference tracking: a graph of 200 nodes with shared tags, shared peers and cycles through the root, written into
/// a reused buffer and read back. Nino tracks references with <c>[NinoType(trackReferences: true)]</c>, MemoryPack
/// with <see cref="GenerateType.CircularReference"/> (which needs an explicit <see cref="MemoryPackOrderAttribute"/>
/// on each member); both write each object once and read shared references and cycles back as one instance.
/// </summary>
[BenchClass(Buffer = "64 * 1024", Bytes = "{Library}{Case}Bytes")]
[BenchCase("Graph", Libraries = "Nino MemoryPack LuminPack", Broken = "LuminPack wrong-read: its tracked reader did not preserve the graph identities", Builds = "v4", Export = false)]
[NinoJob]
public partial class ReferenceTest
{
    private static readonly RefGraph Graph = RefGraph.Create(200);

}
#endif
