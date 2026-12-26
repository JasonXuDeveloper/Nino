#if !NINO_BENCH_V3
using System.Collections;
using System.Linq;

namespace Nino.Benchmark;

/// <summary>
/// The non-generic collections of <c>System.Collections</c>, 1,000 elements, serialized to a reused buffer writer and
/// deserialized into new instances: their elements are objects of any type, each written with its type. Nino only. Not
/// in <see cref="CollectionsTest"/>: an A/B against a commit without a formatter for one of them fails in the static
/// constructor, which would take every other collection's case with it.
/// </summary>
[BenchClass(Buffer = "1 << 16", Bytes = "{Library}{Case}Bytes")]
[BenchCase("DirectSequenceArrayList", Builds = "v4", Libraries = "Nino", Export = false, Returns = "object")]
[NinoJob]
public partial class NonGenericCollectionsTest
{
    private static readonly ArrayList DirectSequenceArrayList = new(Enumerable.Range(0, 1000)
        .Select(i => i % 2 == 0 ? (PolymorphicFooBase)new FooA { Id = i } : new FooB { Id = i }).ToArray());
}
#endif
