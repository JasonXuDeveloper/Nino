using System;
using System.Collections.Generic;
#if !NINO_BENCH_V3
using System.Collections.Immutable;
#endif
using System.Linq;
#if !NINO_BENCH_V3
using P = Nino.Benchmark.Proto;
#endif

namespace Nino.Benchmark;

#nullable disable

/// <summary>
/// Polymorphic data written through its base type, against MemoryPack's and MessagePack's unions, protobuf-net's
/// <c>[ProtoInclude]</c> (a nested message per level of the hierarchy), Google.Protobuf's messages of the same schema
/// (a <c>oneof</c> per level, cases.proto) and System.Text.Json's <c>[JsonDerivedType]</c> (a <c>"$type"</c> property):
/// one class holding 1,000 elements of 20 subtypes (one to nine levels below their base), an array of 1,000 such
/// elements in rotating and shuffled order, an array of 100 classes holding 50 each, two arrays of 1,000 C# union values, one
/// TypeScript writes as a plain union and one it tags (Nino only: no other library writes C# unions), and the 1,000
/// elements of the array in an <c>ImmutableList</c> (a tree) and an <c>ImmutableStack</c> (linked nodes), which Nino
/// gathers a chunk at a time into the base's run loop (Nino v4 only: the cases time the gather of class elements,
/// #355, and v3 3.3.13 writes neither collection). The timed methods are PolymorphicTest.Cases.g.cs, generated
/// from the cases below and the adapters (Adapters/, runtimes/csharp/tools/BenchGen); the v3 build times Nino 3.3.13
/// and MemoryPack on the same values.
/// </summary>
[BenchClass(Buffer = "1024 * 1024")]
[BenchCase("PolymorphicClass", Value = "PolymorphicInstance", Proto = "PolymorphicClassBase", Json = "PolymorphicClassBase")]
[BenchCase("PolymorphicFooArray", Proto = "PolymorphicFooList", Json = "PolymorphicFooBaseArray")]
[BenchCase("PolymorphicFooShuffled", Proto = "PolymorphicFooList", Json = "PolymorphicFooBaseArray")]
[BenchCase("PolymorphicFooNullableArray", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("PolymorphicFooNullableList", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("PolymorphicClassArray", Quick = true, Proto = "PolymorphicClassList", Json = "PolymorphicClassBaseArray")]
[BenchCase("UnionArray", Libraries = "Nino", Builds = "v4")]
[BenchCase("TaggedUnionArray", Libraries = "Nino", Builds = "v4")]
[BenchCase("PolymorphicFooImmutableList", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Returns = "object")]
[BenchCase("PolymorphicFooImmutableStack", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Returns = "object")]
[BenchCase("PolymorphicFooLinkedList", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Returns = "object", Export = false)]
[BenchCase("PolymorphicFooLinkedListSmall", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Returns = "object", Export = false)]
[BenchCase("PolymorphicFooHashSet", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Returns = "object", Export = false)]
[BenchCase("PolymorphicWideArray", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Export = false)]
[BenchCase("PolymorphicWideShuffled", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Export = false)]
[BenchCase("PolymorphicWideMixedArray", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Export = false)]
[BenchCase("PolymorphicWideMixedShuffled", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Export = false)]
[BenchCase("PolymorphicWideFixedShuffled", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Export = false)]
[BenchCase("PolymorphicWideOrderedRefill", Value = "PolymorphicWideOrdered", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Export = false, InPlace = true, DeserializeOnly = true)]
[BenchCase("PolymorphicWideShuffledRefill", Value = "PolymorphicWideShuffled", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Export = false, InPlace = true, DeserializeOnly = true)]
[BenchCase("PolymorphicWideFixedOrderedRefill", Value = "PolymorphicWideFixedOrdered", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Export = false, InPlace = true, DeserializeOnly = true)]
[BenchCase("PolymorphicWideFixedShuffledRefill", Value = "PolymorphicWideFixedShuffled", Libraries = "Nino MemoryPack LuminPack", Builds = "v4", Export = false, InPlace = true, DeserializeOnly = true)]
[NinoJob]
public partial class PolymorphicTest
{
    // The values, made before the generated static constructor makes their bytes, in this order.
    private static readonly PolymorphicClassBase PolymorphicInstance = CreateInstance();
    private static readonly PolymorphicFooBase[] PolymorphicFooArray = CreateFooArray();
    private static readonly PolymorphicFooBase[] PolymorphicFooShuffled = CreateShuffledFooArray();
    private static readonly PolymorphicClassBase[] PolymorphicClassArray = CreateClassArray();
#if !NINO_BENCH_V3
    private static readonly PolymorphicFooBase[] PolymorphicFooNullableArray =
        PolymorphicFooArray.Select((item, i) => i % 3 == 0 ? null : item).ToArray();
    private static readonly List<PolymorphicFooBase> PolymorphicFooNullableList = new(PolymorphicFooNullableArray);
    private static readonly WidePolymorphicBase[] PolymorphicWideArray =
        Enumerable.Range(0, 1000).Select(WidePolymorphicBase.Create).ToArray();
    // Each library sees the same long, seeded order. Repeating a shuffled 1,000-element array can train the
    // branch predictor on that sequence. Mixed payloads use a smaller run to stay inside the pre-sized buffer.
    private static readonly WidePolymorphicBase[] PolymorphicWideOrdered =
        Enumerable.Range(0, 50_000).Select(WidePolymorphicBase.Create).ToArray();
    private static readonly WidePolymorphicBase[] PolymorphicWideShuffled = ShuffledCopy(PolymorphicWideOrdered);
    private static readonly MixedWidePolymorphicBase[] PolymorphicWideMixedArray =
        Enumerable.Range(0, 1000).Select(MixedWidePolymorphicBase.Create).ToArray();
    private static readonly MixedWidePolymorphicBase[] PolymorphicWideMixedShuffled =
        ShuffledCopy(Enumerable.Range(0, 32_768).Select(MixedWidePolymorphicBase.Create).ToArray());
    private static readonly MixedWidePolymorphicBase[] PolymorphicWideFixedOrdered =
        Enumerable.Range(0, 50_000).Select(MixedWidePolymorphicBase.CreateFixed).ToArray();
    private static readonly MixedWidePolymorphicBase[] PolymorphicWideFixedShuffled = ShuffledCopy(PolymorphicWideFixedOrdered);
    private static readonly UnionValue[] UnionArray = CreateUnionArray();
    private static readonly UnionTagged[] TaggedUnionArray = CreateTaggedUnionArray();
    private static readonly ImmutableList<PolymorphicFooBase> PolymorphicFooImmutableList =
        ImmutableList.CreateRange(PolymorphicFooArray);
    private static readonly ImmutableStack<PolymorphicFooBase> PolymorphicFooImmutableStack =
        ImmutableStack.CreateRange(PolymorphicFooArray);
    private static readonly LinkedList<PolymorphicFooBase> PolymorphicFooLinkedList = new(PolymorphicFooArray);
    private static readonly LinkedList<PolymorphicFooBase> PolymorphicFooLinkedListSmall =
        new(PolymorphicFooArray.Take(8));
    private static readonly HashSet<PolymorphicFooBase> PolymorphicFooHashSet = new(PolymorphicFooArray);
#endif

    /// <summary>One polymorphic class holding 1,000 polymorphic elements.</summary>
    private static PolymorphicClassBase CreateInstance()
    {
        var instance = PolymorphicClass.Create();
        var polyClass = (PolymorphicClass)instance;
        for (int i = 0; i < 1000; i++)
            polyClass.Numbers2.Add(Foo(i));
        return instance;
    }

    /// <summary>
    /// The key polymorphism case: an array of 1,000 elements of the base type, its 20 subtypes in turn, one to nine
    /// levels deep.
    /// </summary>
    private static PolymorphicFooBase[] CreateFooArray()
    {
        var array = new PolymorphicFooBase[1000];
        for (int i = 0; i < 1000; i++)
            array[i] = Foo(i);
        return array;
    }

    private static PolymorphicFooBase[] CreateShuffledFooArray() => ShuffledCopy(PolymorphicFooArray);

    private static T[] ShuffledCopy<T>(T[] values)
    {
        var array = (T[])values.Clone();
        BenchmarkRandom.Create().Shuffle(array);
        return array;
    }

    /// <summary>100 polymorphic classes (one subtype, through the base type), each holding 50 polymorphic elements.</summary>
    private static PolymorphicClassBase[] CreateClassArray() => Enumerable.Range(0, 100).Select(_ =>
    {
        var instance = (PolymorphicClassBase)PolymorphicClass.Create();
        var pClass = (PolymorphicClass)instance;
        for (int i = 0; i < 50; i++)
            pClass.Numbers2.Add(Foo(i));
        return instance;
    }).ToArray();

#if !NINO_BENCH_V3
    /// <summary>1,000 C# union values, its five cases in turn: an int, a long, a string, a raw struct and a class.</summary>
    private static UnionValue[] CreateUnionArray() => Enumerable.Range(0, 1000).Select(i => (i % 5) switch
    {
        0 => new UnionValue(i * 7),
        1 => new UnionValue(i * 1_000_000_007L),
        2 => new UnionValue("value " + i),
        3 => new UnionValue(new UnionPoint { X = i, Y = -i, Z = i * 0.5f }),
        _ => new UnionValue(new UnionItem { Id = i, Name = "item " + i, Score = i * 1.25 }),
    }).ToArray();

    /// <summary>1,000 values of a union TypeScript tags: an int, a short and a string in turn.</summary>
    private static UnionTagged[] CreateTaggedUnionArray() => Enumerable.Range(0, 1000).Select(i => (i % 3) switch
    {
        0 => new UnionTagged(i * 7),
        1 => new UnionTagged((short)(i - 500)),
        _ => new UnionTagged("tag " + i),
    }).ToArray();
#endif

    /// <summary>The <paramref name="i"/>th of the 20 subtypes in turn (FooA is one level below the base, FooI to FooZ nine).</summary>
    private static PolymorphicFooBase Foo(int i) => (i % 20) switch
    {
        0 => FooA.Create(),
        1 => FooB.Create(),
        2 => FooC.Create(),
        3 => FooD.Create(),
        4 => FooE.Create(),
        5 => FooF.Create(),
        6 => FooG.Create(),
        7 => FooH.Create(),
        8 => FooI.Create(),
        9 => FooJ.Create(),
        10 => FooK.Create(),
        11 => FooL.Create(),
        12 => FooM.Create(),
        13 => FooN.Create(),
        14 => FooO.Create(),
        15 => FooP.Create(),
        16 => FooQ.Create(),
        17 => FooR.Create(),
        18 => FooS.Create(),
        _ => FooZ.Create(),
    };

}
