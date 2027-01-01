using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using MemoryPack;
#if !NINO_BENCH_V3
using BenchmarkDotNet.Attributes;
using LuminPack;
using Nino.Core;
using System.Globalization;
using System.Numerics;
using System.Text;
using MessagePack;
using MessagePack.ImmutableCollection;
using MessagePack.Resolvers;
#else
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
#endif

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// The base class library types both libraries have formatters for beyond the common collections: BCL classes
/// (<c>BigInteger</c>, <c>Uri</c>, <c>Version</c>, <c>StringBuilder</c>, <c>BitArray</c>, <c>CultureInfo</c>,
/// <c>TimeZoneInfo</c>, <c>Lazy&lt;T&gt;</c>), memory and sequences, read-only and lookup collections, and the
/// immutable collections (Nino.Immutable), collections with 1,000 elements, serialized to a reused buffer writer and
/// deserialized into new instances. Deserialize cases return <c>object</c>: BenchmarkDotNet refuses to time a method
/// that returns a lazy or enumerable result. MessagePack has formatters for all but <c>CultureInfo</c>,
/// <c>TimeZoneInfo</c> and <c>BlockingCollection&lt;T&gt;</c> (it throws on them); protobuf-net for <c>Uri</c> and
/// the immutable collections only.
/// The timed methods are BclTypesTest.Cases.g.cs, generated from the cases below and the adapters (Adapters/,
/// runtimes/csharp/tools/BenchGen). The v3 build times Nino 3.3.13 and MemoryPack on the memory and sequences, the
/// read-only, blocking and immutable collections; where 3.3.13 writes no overload for the type, its case takes the
/// shortest way through one it does write (its generator's selector, CollectionSerializerGenerator.Selector, accepts
/// unmanaged types, [NinoType]s, strings, key-value pairs, tuples, nullables and IEnumerable&lt;T&gt; of those; anything
/// else binds to the generic Serialize&lt;T&gt;(T) where T : unmanaged, CS8377, and v3 has no API for a formatter of
/// one's own), in the methods below:
///  - Memory&lt;int&gt;, ReadOnlySequence&lt;int&gt; (one segment): written through v3's Serialize(Span&lt;T&gt;) (the
///    value's span, nothing copied), read as int[] and wrapped.
///  - IReadOnlyList&lt;string&gt; (InterfaceStrings): written as the ICollection&lt;string&gt; it also is, read as a
///    List&lt;string&gt;, which is an IReadOnlyList&lt;string&gt;.
///  - ImmutableQueue&lt;int&gt;, ImmutableStack&lt;int&gt;: v3 writes neither, so the cases write ToArray() of them, a
///    copy timed with them.
///  - The immutable collections read back: v3 reads none of them (it builds a collection only through a constructor
///    or Add), so the cases read an int[] (KeyValuePair&lt;int, int&gt;[] for the dictionaries) and build the
///    collection from it with CreateRange (the stack pushed back from its bottom).
/// Left out of the v3 build: BigInteger, Uri, Version, StringBuilder, BitArray, CultureInfo, TimeZoneInfo and
/// Lazy&lt;string&gt;, which v3 cannot write or read (converting each into another type by hand would time that
/// conversion rather than v3), and ILookup&lt;int, int&gt;: naming the type makes v3's generator write code that does
/// not compile (CS8377 on IGrouping&lt;int, int&gt; in its NinoSerializer.Collection.g.cs).
/// </summary>
[BenchCase("BigInteger", Without = "Protobuf", Builds = "v4",
    Broken = "MemoryPack wrong-read: the large BigInteger changes after round-trip")]
[BenchCase("Uri", Builds = "v4")]
[BenchCase("Version", Without = "Protobuf", Builds = "v4",
    Broken = "LuminPack compile: its generated System.Version formatter calls its writer through the alias VersionWriter, which the class LuminPackSerializer.VersionWriter it writes for the write-only version-tolerant models (IdleSaveV1, ProfileV1) hides (CS1501)")]
[BenchCase("StringBuilder", Quick = true, Without = "Protobuf", Builds = "v4")]
[BenchCase("BitArray", Without = "Protobuf", Builds = "v4")]
[BenchCase("CultureInfo", Without = "MessagePack Protobuf", Builds = "v4")]
[BenchCase("TimeZoneInfo", Without = "MessagePack Protobuf", Builds = "v4")]
[BenchCase("BerlinTimeZoneInfo", Without = "MessagePack Protobuf", Builds = "v4", Export = false)]
[BenchCase("Lazy", Without = "Protobuf", Builds = "v4")]
[BenchCase("Memory", Without = "Protobuf")]
[BenchCase("ReadOnlySequence", Without = "Protobuf")]
[BenchCase("NonContiguousSequenceInts", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NonContiguousSequenceStrings", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NonContiguousStack", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NonContiguousStackStrings", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NonContiguousEnumerable", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NonContiguousCollectionAtCap", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NonContiguousCollectionOverCap", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NonContiguousReadOnly", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NonContiguousImmutableList", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ReadOnlyCollection", Without = "Protobuf")]
[BenchCase("InterfaceStrings", Without = "Protobuf")]
[BenchCase("Lookup", Without = "Protobuf", Builds = "v4")]
[BenchCase("ImmutableArrayBuilder", Builds = "v4", Libraries = "Nino", Export = false)]
[BenchCase("ImmutableListBuilder", Builds = "v4", Libraries = "Nino", Export = false)]
[BenchCase("ImmutableHashSetBuilder", Builds = "v4", Libraries = "Nino", Export = false)]
[BenchCase("ImmutableSortedSetBuilder", Builds = "v4", Libraries = "Nino", Export = false)]
[BenchCase("ImmutableDictionaryBuilder", Builds = "v4", Libraries = "Nino", Export = false)]
[BenchCase("ImmutableSortedDictionaryBuilder", Builds = "v4", Libraries = "Nino", Export = false)]
[BenchCase("OrderedDictionary", Builds = "v4", Libraries = "Nino", Export = false)]
[BenchCase("PriorityQueueItems", Builds = "v4", Libraries = "Nino", Export = false)]
[BenchCase("BlockingCollection", Without = "MessagePack Protobuf")]
[BenchCase("ImmutableHashSet", MessagePackOptions = "ImmutableOptions")]
[BenchCase("ImmutableSortedSet", MessagePackOptions = "ImmutableOptions")]
[BenchCase("ImmutableQueue", MessagePackOptions = "ImmutableOptions")]
[BenchCase("ImmutableStack", MessagePackOptions = "ImmutableOptions")]
[BenchCase("ImmutableDictionary", MessagePackOptions = "ImmutableOptions")]
[BenchCase("ImmutableSortedDictionary", MessagePackOptions = "ImmutableOptions")]
[BenchClass(Buffer = "1 << 16", Value = "{Case}Value", Bytes = "{Library}{Case}Bytes", Returns = "object", Order = "case")]
[NinoJob]
public partial class BclTypesTest
{
    private const int N = 1000;

#if !NINO_BENCH_V3
    // MessagePack's formatters for the immutable collections are a package of their own (MessagePack.ImmutableCollection).
    private static readonly MessagePackSerializerOptions ImmutableOptions = MessagePackSerializerOptions.Standard
        .WithResolver(CompositeResolver.Create(ImmutableCollectionResolver.Instance, StandardResolver.Instance));

    private static readonly BigInteger BigIntegerValue = BigInteger.Pow(3, 1000);
    private static readonly Uri UriValue = new("https://example.com/api/v1/items?id=42&sort=name#top");
    private static readonly Version VersionValue = new(4, 0, 1, 7);
    private static readonly StringBuilder StringBuilderValue = new(string.Concat(Enumerable.Range(0, N).Select(i => (char)('a' + i % 26))));
    // MemoryPack 1.21.4 reinterpreted a BitArray as { int[] m_array; int m_length }, its layout on .NET 8; .NET 10's
    // BitArray holds a byte[] _array, so it wrote the wrong bytes and reading one corrupted the heap. 1.22.0 goes
    // through BitArray's public API, so both libraries are timed.
    private static readonly BitArray BitArrayValue = new(Enumerable.Range(0, N).Select(i => i % 3 == 0).ToArray());
    private static readonly CultureInfo CultureInfoValue = CultureInfo.GetCultureInfo("en-US");
    private static readonly TimeZoneInfo TimeZoneInfoValue = TimeZoneInfo.Utc;
    private static readonly TimeZoneInfo BerlinTimeZoneInfoValue = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly Lazy<string> LazyValue = new(() => "a lazily created value");
    private static readonly ILookup<int, int> LookupValue = Enumerable.Range(0, N).ToLookup(i => i % 10);
    private static readonly ImmutableArray<int>.Builder ImmutableArrayBuilderValue =
        ImmutableArray.CreateRange(Enumerable.Range(0, N)).ToBuilder();
    private static readonly ImmutableList<int>.Builder ImmutableListBuilderValue =
        ImmutableList.CreateRange(Enumerable.Range(0, N)).ToBuilder();
    private static readonly ImmutableHashSet<int>.Builder ImmutableHashSetBuilderValue =
        ImmutableHashSet.CreateRange(Enumerable.Range(0, N)).ToBuilder();
    private static readonly ImmutableSortedSet<int>.Builder ImmutableSortedSetBuilderValue =
        ImmutableSortedSet.CreateRange(Enumerable.Range(0, N)).ToBuilder();
    private static readonly OrderedDictionary<int, int> OrderedDictionaryValue =
        new(Enumerable.Range(0, N).Select(i => KeyValuePair.Create(i, i * 7)));
    private static readonly ImmutableDictionary<int, int>.Builder ImmutableDictionaryBuilderValue =
        ImmutableDictionary.CreateRange(OrderedDictionaryValue).ToBuilder();
    private static readonly ImmutableSortedDictionary<int, int>.Builder ImmutableSortedDictionaryBuilderValue =
        ImmutableSortedDictionary.CreateRange(OrderedDictionaryValue).ToBuilder();
    private static readonly PriorityQueue<int, int>.UnorderedItemsCollection PriorityQueueItemsValue =
        new PriorityQueue<int, int>(Enumerable.Range(0, N).Select(i => (i, N - i))).UnorderedItems;
#endif
    private static readonly Memory<int> MemoryValue = new(Enumerable.Range(0, N).ToArray());
    private static readonly ReadOnlySequence<int> ReadOnlySequenceValue = new(Enumerable.Range(0, N).ToArray());
    private static readonly ReadOnlyCollection<int> ReadOnlyCollectionValue = new(Enumerable.Range(0, N).ToList());
    // Strings behind an interface: elements written one by one, through ICollection<T> (Nino copies them out from
    // NinoCollections.CopiedFrom elements on, instead of enumerating).
    private static readonly IReadOnlyList<string> InterfaceStringsValue = new ReadOnlyCollection<string>(Enumerable.Range(0, N).Select(i => "item" + i).ToList());
    private static readonly BlockingCollection<int> BlockingCollectionValue = MakeBlockingCollection();
    private static readonly ImmutableHashSet<int> ImmutableHashSetValue = ImmutableHashSet.CreateRange(Enumerable.Range(0, N));
    private static readonly ImmutableSortedSet<int> ImmutableSortedSetValue = ImmutableSortedSet.CreateRange(Enumerable.Range(0, N));
    private static readonly ImmutableQueue<int> ImmutableQueueValue = ImmutableQueue.CreateRange(Enumerable.Range(0, N));
    private static readonly ImmutableStack<int> ImmutableStackValue = ImmutableStack.CreateRange(Enumerable.Range(0, N));
    private static readonly ImmutableDictionary<int, int> ImmutableDictionaryValue = ImmutableDictionary.CreateRange(Enumerable.Range(0, N).Select(i => new KeyValuePair<int, int>(i, i * 7)));
    private static readonly ImmutableSortedDictionary<int, int> ImmutableSortedDictionaryValue = ImmutableSortedDictionary.CreateRange(Enumerable.Range(0, N).Select(i => new KeyValuePair<int, int>(i, i * 7)));

#if !NINO_BENCH_V3
    private static readonly ReadOnlySequence<int> NonContiguousSequenceIntsValue =
        Segmented(Enumerable.Range(0, N).ToArray());
    private static readonly ReadOnlySequence<string> NonContiguousSequenceStringsValue =
        Segmented(Enumerable.Range(0, N).Select(i => "element-" + i).ToArray());
    private static readonly Stack<int> NonContiguousStackValue = new(Enumerable.Range(0, 4097));
    private static readonly Stack<string> NonContiguousStackStringsValue =
        new(Enumerable.Range(0, 2049).Select(i => "element-" + i));
    private static readonly IEnumerable<int> NonContiguousEnumerableValue = Enumerated(4097);
    private static readonly ICollection<int> NonContiguousCollectionAtCapValue =
        new ReadOnlyCollection<int>(Enumerable.Range(0, 4096).ToList());
    private static readonly ICollection<int> NonContiguousCollectionOverCapValue =
        new ReadOnlyCollection<int>(Enumerable.Range(0, 4097).ToList());
    private static readonly IReadOnlyCollection<int> NonContiguousReadOnlyValue = new ReadOnlyCounted(4097);
    private static readonly ImmutableList<int> NonContiguousImmutableListValue =
        ImmutableList.CreateRange(Enumerable.Range(0, N));

    private static IEnumerable<int> Enumerated(int count)
    {
        for (int i = 0; i < count; i++)
            yield return i;
    }

    private sealed class ReadOnlyCounted : IReadOnlyCollection<int>
    {
        public ReadOnlyCounted(int count) => Count = count;

        public int Count { get; }
        public IEnumerator<int> GetEnumerator() => Enumerated(Count).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static ReadOnlySequence<T> Segmented<T>(T[] items)
    {
        var first = new Segment<T>(items.AsMemory(0, 17));
        var second = first.Append(items.AsMemory(17, 383));
        var last = second.Append(items.AsMemory(400));
        return new ReadOnlySequence<T>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment<T> : ReadOnlySequenceSegment<T>
    {
        public Segment(ReadOnlyMemory<T> memory) => Memory = memory;

        public Segment<T> Append(ReadOnlyMemory<T> memory)
        {
            var next = new Segment<T>(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    private const int VaryingCount = 16;

    private sealed class VaryingInputs
    {
        private readonly byte[][] _nino = new byte[VaryingCount][];
        private readonly byte[][] _lumin = new byte[VaryingCount][];
        private readonly byte[][] _memoryPack = new byte[VaryingCount][];
        private int _ninoAt, _luminAt, _memoryPackAt;

        public static VaryingInputs Create<T>(Func<int, T> fixture, Func<T, byte[]> nino,
            LuminPackBuffers.Write<T> lumin, int stride = N)
        {
            var inputs = new VaryingInputs();
            for (int i = 0; i < VaryingCount; i++)
            {
                var value = fixture(i * stride);
                inputs._nino[i] = nino(value);
                inputs._memoryPack[i] = MemoryPackSerializer.Serialize(value);
                inputs._lumin[i] = LuminPackBuffers.Bytes(value, lumin);
            }
            return inputs;
        }

        public byte[] NextNino() => _nino[_ninoAt++ & (VaryingCount - 1)];
        public byte[] NextLumin() => _lumin[_luminAt++ & (VaryingCount - 1)];
        public byte[] NextMemoryPack() => _memoryPack[_memoryPackAt++ & (VaryingCount - 1)];
    }

    private VaryingInputs _varyingHashSet, _varyingSortedSet, _varyingDictionary, _varyingSortedDictionary;
    private VaryingInputs _varyingZones, _varyingCultures;
    private byte[][] _unorderedSetInputs;
    private int _unorderedSetAt;

    partial void OnSetup()
    {
        var zones = new[] { BerlinTimeZoneInfoValue, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"),
            TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"), TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney") };
        var cultures = new[] { CultureInfoValue, CultureInfo.GetCultureInfo("fr-FR"),
            CultureInfo.GetCultureInfo("ja-JP"), CultureInfo.GetCultureInfo("zh-CN") };
        _varyingZones = VaryingInputs.Create(i => zones[i % zones.Length],
            value => NinoSerializer.Serialize(value), (value, writer) => LuminPackSerializer.Serialize(value, writer), 1);
        _varyingCultures = VaryingInputs.Create(i => cultures[i % cultures.Length],
            value => NinoSerializer.Serialize(value), (value, writer) => LuminPackSerializer.Serialize(value, writer), 1);
        _varyingHashSet = VaryingInputs.Create(start => ImmutableHashSet.CreateRange(Enumerable.Range(start, N)),
            value => NinoSerializer.Serialize(value), (value, writer) => LuminPackSerializer.Serialize(value, writer));
        _varyingSortedSet = VaryingInputs.Create(start => ImmutableSortedSet.CreateRange(Enumerable.Range(start, N)),
            value => NinoSerializer.Serialize(value), (value, writer) => LuminPackSerializer.Serialize(value, writer));
        _varyingDictionary = VaryingInputs.Create(start => ImmutableDictionary.CreateRange(VaryingPairs(start)),
            value => NinoSerializer.Serialize(value), (value, writer) => LuminPackSerializer.Serialize(value, writer));
        _varyingSortedDictionary = VaryingInputs.Create(start => ImmutableSortedDictionary.CreateRange(VaryingPairs(start)),
            value => NinoSerializer.Serialize(value), (value, writer) => LuminPackSerializer.Serialize(value, writer));
        _unorderedSetInputs = Enumerable.Range(0, VaryingCount)
            .Select(i => NinoSerializer.Serialize(Enumerable.Range(i * 4097, 4097).Reverse().ToArray())).ToArray();
    }

    private static IEnumerable<KeyValuePair<int, int>> VaryingPairs(int start) =>
        Enumerable.Range(start, N).Select(i => new KeyValuePair<int, int>(i, i * 7));

    [Benchmark(Baseline = true), BenchmarkCategory("TimeZoneInfoVaryingDeserialize")]
    public object NinoDeserializeTimeZoneInfoVarying() =>
        NinoDeserializer.Deserialize<TimeZoneInfo>(_varyingZones.NextNino());

    [Benchmark, BenchmarkCategory("TimeZoneInfoVaryingDeserialize")]
    public object MemoryPackDeserializeTimeZoneInfoVarying() =>
        MemoryPackSerializer.Deserialize<TimeZoneInfo>(_varyingZones.NextMemoryPack());

    [Benchmark, BenchmarkCategory("TimeZoneInfoVaryingDeserialize")]
    public object LuminPackDeserializeTimeZoneInfoVarying()
    {
        TimeZoneInfo result = null;
        LuminPackSerializer.Deserialize(_varyingZones.NextLumin(), ref result);
        return result;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("CultureInfoVaryingDeserialize")]
    public object NinoDeserializeCultureInfoVarying() =>
        NinoDeserializer.Deserialize<CultureInfo>(_varyingCultures.NextNino());

    [Benchmark, BenchmarkCategory("CultureInfoVaryingDeserialize")]
    public object MemoryPackDeserializeCultureInfoVarying() =>
        MemoryPackSerializer.Deserialize<CultureInfo>(_varyingCultures.NextMemoryPack());

    [Benchmark, BenchmarkCategory("CultureInfoVaryingDeserialize")]
    public object LuminPackDeserializeCultureInfoVarying()
    {
        CultureInfo result = null;
        LuminPackSerializer.Deserialize(_varyingCultures.NextLumin(), ref result);
        return result;
    }

    // Distinct payloads bypass the raw read cache and reach the sorting workspace.
    [Benchmark(Baseline = true), BenchmarkCategory("NonContiguousUnorderedHashSetDeserialize")]
    public object NinoDeserializeNonContiguousUnorderedHashSet() =>
        NinoDeserializer.Deserialize<ImmutableHashSet<int>>(
            _unorderedSetInputs[_unorderedSetAt++ & (VaryingCount - 1)]);

    [Benchmark(Baseline = true), BenchmarkCategory("NonContiguousUnorderedSortedSetDeserialize")]
    public object NinoDeserializeNonContiguousUnorderedSortedSet() =>
        NinoDeserializer.Deserialize<ImmutableSortedSet<int>>(
            _unorderedSetInputs[_unorderedSetAt++ & (VaryingCount - 1)]);

    [Benchmark(Baseline = true), BenchmarkCategory("NonContiguousImmutableListVaryingDeserialize")]
    public object NinoDeserializeNonContiguousImmutableListVarying() =>
        NinoDeserializer.Deserialize<ImmutableList<int>>(
            _unorderedSetInputs[_unorderedSetAt++ & (VaryingCount - 1)]);

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableHashSetVaryingDeserialize")]
    public object NinoDeserializeImmutableHashSetVarying() =>
        NinoDeserializer.Deserialize<ImmutableHashSet<int>>(_varyingHashSet.NextNino());

    [Benchmark, BenchmarkCategory("ImmutableHashSetVaryingDeserialize")]
    public object MemoryPackDeserializeImmutableHashSetVarying() =>
        MemoryPackSerializer.Deserialize<ImmutableHashSet<int>>(_varyingHashSet.NextMemoryPack());

    [Benchmark, BenchmarkCategory("ImmutableHashSetVaryingDeserialize")]
    public object LuminPackDeserializeImmutableHashSetVarying()
    {
        ImmutableHashSet<int> result = null;
        LuminPackSerializer.Deserialize(_varyingHashSet.NextLumin(), ref result);
        return result;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableSortedSetVaryingDeserialize")]
    public object NinoDeserializeImmutableSortedSetVarying() =>
        NinoDeserializer.Deserialize<ImmutableSortedSet<int>>(_varyingSortedSet.NextNino());

    [Benchmark, BenchmarkCategory("ImmutableSortedSetVaryingDeserialize")]
    public object MemoryPackDeserializeImmutableSortedSetVarying() =>
        MemoryPackSerializer.Deserialize<ImmutableSortedSet<int>>(_varyingSortedSet.NextMemoryPack());

    [Benchmark, BenchmarkCategory("ImmutableSortedSetVaryingDeserialize")]
    public object LuminPackDeserializeImmutableSortedSetVarying()
    {
        ImmutableSortedSet<int> result = null;
        LuminPackSerializer.Deserialize(_varyingSortedSet.NextLumin(), ref result);
        return result;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableDictionaryVaryingDeserialize")]
    public object NinoDeserializeImmutableDictionaryVarying() =>
        NinoDeserializer.Deserialize<ImmutableDictionary<int, int>>(_varyingDictionary.NextNino());

    [Benchmark, BenchmarkCategory("ImmutableDictionaryVaryingDeserialize")]
    public object MemoryPackDeserializeImmutableDictionaryVarying() =>
        MemoryPackSerializer.Deserialize<ImmutableDictionary<int, int>>(_varyingDictionary.NextMemoryPack());

    [Benchmark, BenchmarkCategory("ImmutableDictionaryVaryingDeserialize")]
    public object LuminPackDeserializeImmutableDictionaryVarying()
    {
        ImmutableDictionary<int, int> result = null;
        LuminPackSerializer.Deserialize(_varyingDictionary.NextLumin(), ref result);
        return result;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableSortedDictionaryVaryingDeserialize")]
    public object NinoDeserializeImmutableSortedDictionaryVarying() =>
        NinoDeserializer.Deserialize<ImmutableSortedDictionary<int, int>>(_varyingSortedDictionary.NextNino());

    [Benchmark, BenchmarkCategory("ImmutableSortedDictionaryVaryingDeserialize")]
    public object MemoryPackDeserializeImmutableSortedDictionaryVarying() =>
        MemoryPackSerializer.Deserialize<ImmutableSortedDictionary<int, int>>(_varyingSortedDictionary.NextMemoryPack());

    [Benchmark, BenchmarkCategory("ImmutableSortedDictionaryVaryingDeserialize")]
    public object LuminPackDeserializeImmutableSortedDictionaryVarying()
    {
        ImmutableSortedDictionary<int, int> result = null;
        LuminPackSerializer.Deserialize(_varyingSortedDictionary.NextLumin(), ref result);
        return result;
    }

#endif

    private static BlockingCollection<int> MakeBlockingCollection()
    {
        var collection = new BlockingCollection<int>();
        for (int i = 0; i < N; i++)
            collection.Add(i);
        return collection;
    }
#if NINO_BENCH_V3

    // Nino 3.3.13's ways through the types it writes no overload for (above).
    private static readonly byte[] NinoMemoryBytes = NinoGen.Serializer.Serialize(MemoryValue.Span);
    private static readonly byte[] NinoReadOnlySequenceBytes =
        NinoGen.Serializer.Serialize(MemoryMarshal.AsMemory(ReadOnlySequenceValue.First).Span);
    private static readonly byte[] NinoInterfaceStringsBytes =
        NinoGen.Serializer.Serialize((ICollection<string>)InterfaceStringsValue);
    private static readonly byte[] NinoImmutableQueueBytes = NinoGen.Serializer.Serialize(ImmutableQueueValue.ToArray());
    private static readonly byte[] NinoImmutableStackBytes = NinoGen.Serializer.Serialize(ImmutableStackValue.ToArray());

    [Benchmark(Baseline = true), BenchmarkCategory("MemorySerialize")]
    public int NinoSerializeMemory()
    {
        _ninoBuffer.ResetWrittenCount();
        NinoGen.Serializer.Serialize(MemoryValue.Span, _ninoBuffer);
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("MemoryDeserialize")]
    public object NinoDeserializeMemory()
    {
        NinoGen.Deserializer.Deserialize(NinoMemoryBytes, out int[] ret);
        return new Memory<int>(ret);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ReadOnlySequenceSerialize")]
    public int NinoSerializeReadOnlySequence()
    {
        _ninoBuffer.ResetWrittenCount();
        // One segment: its span, through v3's Span<T> overload (a sequence of several would be copied into one).
        NinoGen.Serializer.Serialize(MemoryMarshal.AsMemory(ReadOnlySequenceValue.First).Span, _ninoBuffer);
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ReadOnlySequenceDeserialize")]
    public object NinoDeserializeReadOnlySequence()
    {
        NinoGen.Deserializer.Deserialize(NinoReadOnlySequenceBytes, out int[] ret);
        return new ReadOnlySequence<int>(ret);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("InterfaceStringsSerialize")]
    public int NinoSerializeInterfaceStrings()
    {
        _ninoBuffer.ResetWrittenCount();
        // v3 writes no IReadOnlyList<T> (CS8377), but writes ICollection<T>, which the list is too.
        NinoGen.Serializer.Serialize((ICollection<string>)InterfaceStringsValue, _ninoBuffer);
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("InterfaceStringsDeserialize")]
    public object NinoDeserializeInterfaceStrings()
    {
        // v3 reads no IReadOnlyList<T> (CS8377): a List<string>, which is one.
        NinoGen.Deserializer.Deserialize(NinoInterfaceStringsBytes, out List<string> ret);
        return ret;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableHashSetDeserialize")]
    public object NinoDeserializeImmutableHashSet()
    {
        NinoGen.Deserializer.Deserialize(NinoImmutableHashSetBytes, out int[] ret);
        return ImmutableHashSet.CreateRange(ret);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableSortedSetDeserialize")]
    public object NinoDeserializeImmutableSortedSet()
    {
        NinoGen.Deserializer.Deserialize(NinoImmutableSortedSetBytes, out int[] ret);
        return ImmutableSortedSet.CreateRange(ret);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableQueueSerialize")]
    public int NinoSerializeImmutableQueue()
    {
        _ninoBuffer.ResetWrittenCount();
        NinoGen.Serializer.Serialize(ImmutableQueueValue.ToArray(), _ninoBuffer);
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableQueueDeserialize")]
    public object NinoDeserializeImmutableQueue()
    {
        NinoGen.Deserializer.Deserialize(NinoImmutableQueueBytes, out int[] ret);
        return ImmutableQueue.CreateRange(ret);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableStackSerialize")]
    public int NinoSerializeImmutableStack()
    {
        _ninoBuffer.ResetWrittenCount();
        NinoGen.Serializer.Serialize(ImmutableStackValue.ToArray(), _ninoBuffer);
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableStackDeserialize")]
    public object NinoDeserializeImmutableStack()
    {
        // Written top first: pushed back from the bottom.
        NinoGen.Deserializer.Deserialize(NinoImmutableStackBytes, out int[] ret);
        var stack = ImmutableStack<int>.Empty;
        for (int i = ret.Length - 1; i >= 0; i--)
            stack = stack.Push(ret[i]);
        return stack;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableDictionaryDeserialize")]
    public object NinoDeserializeImmutableDictionary()
    {
        NinoGen.Deserializer.Deserialize(NinoImmutableDictionaryBytes, out KeyValuePair<int, int>[] ret);
        return ImmutableDictionary.CreateRange(ret);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ImmutableSortedDictionaryDeserialize")]
    public object NinoDeserializeImmutableSortedDictionary()
    {
        NinoGen.Deserializer.Deserialize(NinoImmutableSortedDictionaryBytes, out KeyValuePair<int, int>[] ret);
        return ImmutableSortedDictionary.CreateRange(ret);
    }
#endif
}
