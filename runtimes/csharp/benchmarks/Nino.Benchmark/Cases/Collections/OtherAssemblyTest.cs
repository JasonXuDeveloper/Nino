#if !NINO_BENCH_V3
using System.Collections.Generic;
using System.Linq;
using LuminPack.Attribute;

// LuminPack's way to serialize the types of a referenced assembly: with its generator in both, each has a public
// LuminPackSerializer of its own, and this one's finds no formatter for the other's classes.
[assembly: LuminPackable(typeof(Nino.Benchmark.OtherAssembly.OtherWaypoint))]
[assembly: LuminPackable(typeof(Nino.Benchmark.OtherAssembly.OtherFixedClass))]
[assembly: LuminPackable(typeof(Nino.Benchmark.OtherAssembly.OtherFlatClass))]

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// Arrays and lists of 1,000 elements whose type is declared in another assembly (OtherAssembly/), as in an
/// application that keeps its models in a library: structs of fixed size that are not raw, sealed classes of fixed
/// size, and classes with a string. The generated code of this assembly cannot name their formatters, so Nino's
/// collections reach them through <c>CachedFormatter&lt;T&gt;</c>. CommonTypesTest's Waypoints and FixedSizeTest's
/// FixedClasses are the same kinds of elements in this assembly.
/// The timed methods are OtherAssemblyTest.Cases.g.cs, generated from the cases below and the adapters (Adapters/,
/// runtimes/csharp/tools/BenchGen).
/// </summary>
[BenchClass(Buffer = "64 * 1024", Bytes = "{Library}{Case}Bytes", Order = "case")]
[BenchCase("OtherAssemblyWaypoints", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("OtherAssemblyWaypointList", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("OtherAssemblyFixedClasses", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("OtherAssemblyFixedClassList", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("OtherAssemblyFlatClasses", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("OtherAssemblyFlatClassList", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[NinoJob]
public partial class OtherAssemblyTest
{
    private static readonly OtherAssembly.OtherWaypoint[] OtherAssemblyWaypoints =
        Enumerable.Range(0, 1000).Select(OtherAssembly.OtherWaypoint.Create).ToArray();
    private static readonly List<OtherAssembly.OtherWaypoint> OtherAssemblyWaypointList =
        OtherAssemblyWaypoints.ToList();
    private static readonly OtherAssembly.OtherFixedClass[] OtherAssemblyFixedClasses =
        Enumerable.Range(0, 1000).Select(OtherAssembly.OtherFixedClass.Create).ToArray();
    private static readonly List<OtherAssembly.OtherFixedClass> OtherAssemblyFixedClassList =
        OtherAssemblyFixedClasses.ToList();
    private static readonly OtherAssembly.OtherFlatClass[] OtherAssemblyFlatClasses =
        Enumerable.Range(0, 1000).Select(OtherAssembly.OtherFlatClass.Create).ToArray();
    private static readonly List<OtherAssembly.OtherFlatClass> OtherAssemblyFlatClassList =
        OtherAssemblyFlatClasses.ToList();
}
#endif
