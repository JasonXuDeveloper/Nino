using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using MemoryPack;
using Nino.Benchmark.Workloads;
#if !NINO_BENCH_V3
using System.Collections.ObjectModel;
using System.Globalization;
using BenchmarkDotNet.Attributes;
using Nino.Core;
using P = Nino.Benchmark.Proto;
#endif

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// Collections of the base class library with 1,000 elements each, serialized to a reused buffer writer and
/// deserialized into new instances: a list of tuples (packed by Nino, copied with padding by MemoryPack), an array
/// of key-value pairs, a dictionary of ints, and the hashed, queued, linked, sorted and concurrent collections, whose fast paths depend on
/// the runtime's collection layouts and on SIMD. Against MemoryPack, MessagePack, protobuf-net and Google.Protobuf
/// (whose messages know sequences and maps only, so a set, a queue and a list are one message). Also 80 pairs and 80
/// tuples that each hold a list of 1 to 24 ints (<c>KeyValuePair&lt;int, List&lt;int&gt;&gt;[]</c>,
/// <c>(int, List&lt;int&gt;)[]</c>), where the inner list's write is inlined below the pair's and the array's. Tuples of a
/// polymorphic object and an int, and of a string and such an object, whose runs its base's loop takes as it does a
/// dictionary's. And a list that holds itself (<see cref="SelfTree"/>, 5,461 lists), which counts the depth at every
/// level: against MemoryPack only (MessagePack fails to read it back, protobuf-net has no list of lists). And nullable
/// values with every fifth one null (<c>long?[]</c>, <c>List&lt;int?&gt;</c>, <c>decimal?[]</c> and <c>Vec3?[]</c>, a
/// user's struct of three floats: 16 bytes with 4-byte alignment), which Nino writes as a fixed stride with each absent
/// value zeroed: against every library. MemoryPack writes them as <c>SafeNullable&lt;T&gt;</c> (no uninitialized padding in
/// its bytes, <see cref="NullableFieldsMemoryPack"/>); protobuf, which has no null in a repeated field, as a message per
/// element with an optional value (protobuf-net's <c>[NullWrappedValue]</c>, the contracts in CaseFormats.cs, whose
/// messages Google.Protobuf reads, parsed from protobuf-net's bytes outside the timed region); System.Text.Json source
/// generated, UTF-8. And a raw <c>int?</c> as the element of the other collections (a queue, a set, a linked list, a
/// <c>Collection</c>, a concurrent queue, a two-dimensional array, a <c>Memory</c>, an <c>IList</c>:
/// CollectionsTest.NullableCollections.cs).
/// The timed methods are CollectionsTest.Cases.g.cs, generated from the cases below and the adapters (Adapters/,
/// runtimes/csharp/tools/BenchGen). The v3 build times Nino 3.3.13 and MemoryPack on the same values, without the
/// SelfTree cases: v3's generator recurses without end on a list that holds itself (CollectionSerializerGenerator calls
/// its filters on the element type again and again until the compiler process dies with a stack overflow).
/// </summary>
[BenchCase("NullableLongs", Quick = true, MemoryPackValue = "{Case}AsSafeNullable", ProtobufValue = "{Case}Protobuf",
    NinoNullableValue = "{Case}AsNinoNullable", NullableForms = true, Proto = "NullableLongList", Json = "NullableInt64Array")]
[BenchCase("NullableInts", MemoryPackValue = "{Case}AsSafeNullable", ProtobufValue = "{Case}Protobuf",
    NinoNullableValue = "{Case}AsNinoNullable", NullableForms = true, Proto = "NullableIntList", Json = "ListNullableInt32")]
[BenchCase("NullableDecimals", MemoryPackValue = "{Case}AsSafeNullable", ProtobufValue = "{Case}Protobuf",
    NinoNullableValue = "{Case}AsNinoNullable", NullableForms = true, Proto = "NullableDecimalList",
    Json = "NullableDecimalArray")]
[BenchCase("NullableVec3s", Quick = true, MemoryPackValue = "{Case}AsSafeNullable", ProtobufValue = "{Case}Protobuf",
    NinoNullableValue = "{Case}AsNinoNullable", NullableForms = true, Proto = "OptionalVec3List", Json = "NullableVec3Array")]
[BenchCase("TupleList", Proto = "IntLongPairList")]
[BenchCase("DateTimeOffsetTupleList", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DateTimeOffsetTupleArray", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DateTimeOffsetTupleDictionary", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("KeyValuePairsOfBlocks", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("KeyValuePairs", Proto = "IntPairList")]
[BenchCase("HashSet", Quick = true, Proto = "IntList")]
[BenchCase("RandomIntSet", Proto = "IntList")]
[BenchCase("StringSet", Quick = true, Proto = "StringList")]
[BenchCase("IntDictionary", Quick = true, Proto = "IntMap")]
[BenchCase("Queue", Proto = "IntList")]
[BenchCase("LinkedList", Proto = "IntList")]
[BenchCase("SortedSet", Proto = "IntList")]
[BenchCase("SortedDictionary", Proto = "IntMap")]
[BenchCase("SortedList", Proto = "IntMap")]
[BenchCase("ConcurrentDictionary", Proto = "IntMap")]
[BenchCase("ImmutableArrayStrings", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ImmutableArrayPolymorphic", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ConcurrentStackRaw", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ConcurrentStackStrings", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ConcurrentStackPolymorphic", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ConcurrentStackReferencePairs", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ConcurrentQueue", Builds = "v4", Libraries = "Nino LuminPack MemoryPack", Export = false)]
[BenchCase("ConcurrentBag", Builds = "v4", Libraries = "Nino LuminPack MemoryPack", Export = false)]
[BenchCase("SortedListMixed", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("SortedListIntLong", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("SortedListLongInt", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("PriorityQueueMixed", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("PriorityQueueStrings", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("SortedDictionaryPolymorphic", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ConcurrentDictionaryPolymorphic", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ImmutableDictionaryPolymorphic", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("MixedPairsPolymorphicKey", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("MixedPairsStringManaged", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("MixedPairsStringSealed", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("MixedPairsNullableRaw", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("PolymorphicIntTuples", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("StringPolymorphicTuples", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("FlatEntriesManagedSet", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("FlatEntriesSealedSet", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("FlatEntriesManagedMap", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ManagedSlotsList", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ManagedSlotsMap", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("NullableManagedStructDictionary", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("ManagedSlotsArrayRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true)]
[BenchCase("ManagedSlotsListRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true)]
[BenchCase("ManagedSlotsMapRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true)]
[BenchCase("ManagedSlotsSetRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true)]
[BenchCase("ManagedSlotsRawMapRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true)]
[BenchCase("ObservableCollectionRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true, DeserializeOnly = true)]
[BenchCase("ObservableClassRefill", Builds = "v4", Libraries = "Nino LuminPack MemoryPack", Export = false, InPlace = true, DeserializeOnly = true)]
[BenchCase("SortedListStringRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true, DeserializeOnly = true)]
[BenchCase("StringListRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true, DeserializeOnly = true)]
[BenchCase("StringIntDictionaryRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true, DeserializeOnly = true)]
[BenchCase("HashSetRefill", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false, InPlace = true, DeserializeOnly = true, Value = "HashSet")]
[BenchCase("DirectSequenceQueueSmall", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DirectSequenceStackSmall", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("DirectSequenceBagSmall", Builds = "v4", Libraries = "Nino MemoryPack LuminPack", Export = false)]
[BenchCase("SelfTree", Libraries = "Nino MemoryPack", Builds = "v4")]
[BenchCase("JaggedInts", Without = "Protobuf", Builds = "v4", Export = false)]
[BenchCase("NestedLists", Without = "Protobuf", Builds = "v4", Export = false)]
[BenchCase("NestedStringLists", Without = "Protobuf", Builds = "v4", Export = false)]
[BenchCase("DictionaryOfLists", Without = "Protobuf", Builds = "v4", Export = false)]
[BenchCase("KeyValuePairsOfLists", Proto = "IntListPairList", Export = false)]
[BenchCase("TuplesOfLists", Proto = "IntListTupleList", Export = false)]
[BenchClass(Buffer = "1 << 16", Bytes = "{Library}{Case}Bytes", Order = "case")]
[NinoJob]
public partial class CollectionsTest
{
    private const int N = 1000;
    private static readonly List<(int, long)> TupleList = Enumerable.Range(0, N).Select(i => (i, (long)i * 31)).ToList();
#if !NINO_BENCH_V3
    private static readonly int[][] JaggedInts = Enumerable.Range(0, 80)
        .Select(i => Enumerable.Range(i, i % 24 + 1).ToArray()).ToArray();
    private static readonly List<List<int>> NestedLists = JaggedInts.Select(items => items.ToList()).ToList();
    private static readonly List<List<string>> NestedStringLists = JaggedInts
        .Select(items => items.Select(i => i % 2 == 0 ? "member " + i : "成员 " + i).ToList()).ToList();
    private static readonly Dictionary<int, List<int>> DictionaryOfLists = NestedLists
        .Select((items, key) => (key, items)).ToDictionary(pair => pair.key, pair => pair.items);

    private static readonly List<(int, DateTimeOffset)> DateTimeOffsetTupleList = Enumerable.Range(0, N)
        .Select(i => (i, new DateTimeOffset(637_000_000_000_000_000 + i * 1_000_003L,
            TimeSpan.FromMinutes((i % 29 - 14) * 30)))).ToList();
    private static readonly (int, DateTimeOffset)[] DateTimeOffsetTupleArray = DateTimeOffsetTupleList.ToArray();
    private static readonly Dictionary<int, (int, DateTimeOffset)> DateTimeOffsetTupleDictionary =
        DateTimeOffsetTupleArray.ToDictionary(item => item.Item1);
    private static readonly KeyValuePair<int, (int, bool)>[] KeyValuePairsOfBlocks = Enumerable.Range(0, N)
        .Select(i => new KeyValuePair<int, (int, bool)>(i, (i * 7, i % 3 == 0))).ToArray();
    private static readonly ImmutableArray<string> ImmutableArrayStrings =
        Enumerable.Range(0, N).Select(i => "member " + i).ToImmutableArray();
    private static readonly ImmutableArray<PolymorphicFooBase> ImmutableArrayPolymorphic =
        Enumerable.Range(0, N).Select<int, PolymorphicFooBase>(i => i % 2 == 0 ? new FooA { Id = i } : new FooB { Id = i })
            .ToImmutableArray();
    private static readonly ConcurrentStack<int> ConcurrentStackRaw = new(Enumerable.Range(0, N));
    private static readonly ConcurrentStack<string> ConcurrentStackStrings = new(ImmutableArrayStrings);
    private static readonly ConcurrentStack<PolymorphicFooBase> ConcurrentStackPolymorphic = new(ImmutableArrayPolymorphic);
    private static readonly ConcurrentStack<(string, int)> ConcurrentStackReferencePairs =
        new(Enumerable.Range(0, N).Select(i => (ImmutableArrayStrings[i], i)));
    private static readonly ConcurrentQueue<int> ConcurrentQueue = new(Enumerable.Range(0, N));
    private static readonly ConcurrentBag<int> ConcurrentBag = new(Enumerable.Range(0, N));
    private static readonly Dictionary<int, PolymorphicFooBase> PolymorphicValues =
        Enumerable.Range(0, N).ToDictionary(i => i, i => ImmutableArrayPolymorphic[i]);
    private static readonly SortedDictionary<int, PolymorphicFooBase> SortedDictionaryPolymorphic =
        new(PolymorphicValues);
    private static readonly ConcurrentDictionary<int, PolymorphicFooBase> ConcurrentDictionaryPolymorphic =
        new(PolymorphicValues);
    private static readonly ImmutableDictionary<int, PolymorphicFooBase> ImmutableDictionaryPolymorphic =
        ImmutableDictionary.CreateRange(PolymorphicValues);
    private static readonly Dictionary<PolymorphicFooBase, int> MixedPairsPolymorphicKey =
        Enumerable.Range(0, N).ToDictionary(i => ImmutableArrayPolymorphic[i], i => i);
    private static readonly Dictionary<string, ManagedStruct> MixedPairsStringManaged =
        Enumerable.Range(0, N).ToDictionary(i => ImmutableArrayStrings[i], CreateManagedEntry);
    private static readonly Dictionary<string, ScatteredItem> MixedPairsStringSealed =
        Enumerable.Range(0, N).ToDictionary(i => ImmutableArrayStrings[i], i => i % 5 == 0 ? null : CreateSealedEntry(i));
    private static readonly Dictionary<int, int?> MixedPairsNullableRaw =
        Enumerable.Range(0, N).ToDictionary(i => i, i => i % 5 == 0 ? (int?)null : i * 31);
    private static readonly (PolymorphicFooBase, int)[] PolymorphicIntTuples =
        Enumerable.Range(0, N).Select(i => (ImmutableArrayPolymorphic[i], i)).ToArray();
    private static readonly List<(string, PolymorphicFooBase)> StringPolymorphicTuples =
        Enumerable.Range(0, N).Select(i => (ImmutableArrayStrings[i], ImmutableArrayPolymorphic[i])).ToList();
    private static readonly HashSet<ManagedStruct> FlatEntriesManagedSet =
        CreateSparseSet(CreateManagedEntry);
    private static readonly HashSet<ScatteredItem> FlatEntriesSealedSet =
        CreateSparseSet(CreateSealedEntry);
    private static readonly Dictionary<int, ManagedStruct> FlatEntriesManagedMap =
        Enumerable.Range(0, N).ToDictionary(i => i, CreateManagedEntry);
    private static readonly ManagedStruct?[] ManagedSlotsArrayRefill = ManagedStruct.CreateNullableArray(N);
    private static readonly List<ManagedStruct?> ManagedSlotsList = new(ManagedSlotsArrayRefill);
    private static readonly Dictionary<int, ManagedStruct?> ManagedSlotsMap =
        Enumerable.Range(0, N).ToDictionary(i => i, i => ManagedSlotsArrayRefill[i]);
    private static readonly Dictionary<int, ManagedStruct?> NullableManagedStructDictionary =
        Enumerable.Range(0, N).ToDictionary(i => i, i => i % 3 == 0 ? (ManagedStruct?)null : CreateManagedEntry(i));
    private static readonly List<ManagedStruct?> ManagedSlotsListRefill = ManagedSlotsList;
    private static readonly Dictionary<int, ManagedStruct?> ManagedSlotsMapRefill = ManagedSlotsMap;
    private static readonly HashSet<ManagedStruct> ManagedSlotsSetRefill = FlatEntriesManagedSet;
    private static readonly Dictionary<int, int?> ManagedSlotsRawMapRefill = MixedPairsNullableRaw;

    private static readonly ObservableCollection<int> ObservableCollectionRefill = new(Enumerable.Range(0, N));
    private static readonly ObservableCollection<FixedClass> ObservableClassRefill =
        new(Enumerable.Range(0, N).Select(i => new FixedClass { Id = i, Ticks = i * 19L }));
    private static readonly SortedList<int, string> SortedListStringRefill =
        new(Enumerable.Range(0, 500).ToDictionary(i => i, i => "v" + i.ToString(CultureInfo.InvariantCulture)));
    private static readonly List<string> StringListRefill = CreateRefillStrings();
    private static readonly Dictionary<string, int> StringIntDictionaryRefill =
        Enumerable.Range(0, 500).ToDictionary(i => "k" + i.ToString(CultureInfo.InvariantCulture), i => i);

    private static readonly ConcurrentQueue<int> DirectSequenceQueueSmall = new(Enumerable.Range(0, 24));
    private static readonly ConcurrentStack<int> DirectSequenceStackSmall = new(Enumerable.Range(0, 24));
    private static readonly ConcurrentBag<int> DirectSequenceBagSmall = new(Enumerable.Range(0, 24));

    private static ManagedStruct CreateManagedEntry(int i) => new() { Id = i, Name = ImmutableArrayStrings[i] };

    private static List<string> CreateRefillStrings()
    {
        int[] lengths = [4, 5, 6, 7, 8, 12, 24, 40];
        return Enumerable.Range(0, 100)
            .Select(i => i.ToString("D4", CultureInfo.InvariantCulture).PadRight(lengths[i % lengths.Length], 'x'))
            .ToList();
    }

    private static ScatteredItem CreateSealedEntry(int i) =>
        new() { Id = i, Name = ImmutableArrayStrings[i], Value = i * 31L };

    private static HashSet<T> CreateSparseSet<T>(Func<int, T> create)
    {
        var items = Enumerable.Range(0, N).Select(create).ToArray();
        var set = new HashSet<T>(items);
        for (int i = 0; i < items.Length; i += 5)
            set.Remove(items[i]);
        return set;
    }
    private static readonly SortedList<short, long> SortedListMixed =
        new(Enumerable.Range(0, N).ToDictionary(i => (short)i, i => (long)i * 3001));
    private static readonly SortedList<int, long> SortedListIntLong =
        new(Enumerable.Range(0, N).ToDictionary(i => i * 3, i => (long)i << 35));
    private static readonly SortedList<long, int> SortedListLongInt =
        new(Enumerable.Range(0, N).ToDictionary(i => (long)i << 35, i => i * 3));
    private static readonly PriorityQueue<long, float> PriorityQueueMixed =
        new(Enumerable.Range(0, N).Select(i => ((long)i, (i * 7919 % 1009) * 0.5f)));
    private static readonly PriorityQueue<string, int> PriorityQueueStrings =
        new(Enumerable.Range(0, N).Select(i => (ImmutableArrayStrings[i], i * 7919 % 1009)));
#endif
    private static readonly KeyValuePair<int, int>[] KeyValuePairs = Enumerable.Range(0, N).Select(i => new KeyValuePair<int, int>(i, i * 7)).ToArray();
    private static readonly KeyValuePair<int, List<int>>[] KeyValuePairsOfLists = Enumerable.Range(0, 80)
        .Select(i => new KeyValuePair<int, List<int>>(i, Enumerable.Range(i, i % 24 + 1).ToList())).ToArray();
    private static readonly (int, List<int>)[] TuplesOfLists =
        KeyValuePairsOfLists.Select(pair => (pair.Key, pair.Value)).ToArray();
    private static readonly HashSet<int> HashSet = new(Enumerable.Range(0, N).Select(i => i * 3));
    // The Go, Rust and TypeScript benchmarks' sets: 1,000 distinct non-negative ints in no order, and "member 0" to
    // "member 999" added in no order (HashSet above holds multiples of 3, added in order).
    private static readonly HashSet<int> RandomIntSet = RandomInts(new Random(42), N);
    private static readonly HashSet<string> StringSet =
        new(Enumerable.Range(0, N).OrderBy(i => (i * 7919) % N).Select(i => "member " + i));

    private static HashSet<int> RandomInts(Random random, int count)
    {
        var set = new HashSet<int>();
        while (set.Count < count) set.Add(random.Next());
        return set;
    }
    private static readonly Dictionary<int, int> IntDictionary = Enumerable.Range(0, N).ToDictionary(i => i * 3, i => i * 7);
    private static readonly Queue<int> Queue = new(Enumerable.Range(0, N));
    private static readonly LinkedList<int> LinkedList = new(Enumerable.Range(0, N));
    private static readonly SortedSet<int> SortedSet = new(Enumerable.Range(0, N).Select(i => i * 7));
    private static readonly SortedDictionary<int, int> SortedDictionary =
        new(Enumerable.Range(0, N).ToDictionary(i => i * 7, i => i));
    private static readonly SortedList<int, int> SortedList = new(Enumerable.Range(0, N).ToDictionary(i => i, i => i * 7));
    private static readonly ConcurrentDictionary<int, int> ConcurrentDictionary = new(Enumerable.Range(0, N).ToDictionary(i => i, i => i * 7));

    // Every fifth element null: the raw nullable stride (spec 6.2), 16 bytes (long?), 8 (int?) and 24 (decimal?).
    private static readonly long?[] NullableLongs = Enumerable.Range(0, N).Select(i => i % 5 == 0 ? null : (long?)i * 31).ToArray();
    private static readonly List<int?> NullableInts = Enumerable.Range(0, N).Select(i => i % 5 == 0 ? null : (int?)i * 7).ToList();
    private static readonly decimal?[] NullableDecimals =
        Enumerable.Range(0, N).Select(i => i % 5 == 0 ? null : (decimal?)i / 8).ToArray();
    // A user's own unmanaged struct (the workloads' Vec3, three floats): its Vec3? is 16 bytes with 4-byte alignment,
    // the stride whose flag has 3 bytes of padding and whose value is not a multiple of 8 bytes.
    private static readonly Vec3?[] NullableVec3s =
        Enumerable.Range(0, N).Select(i => i % 5 == 0 ? null : (Vec3?)new Vec3 { X = i * 0.5f, Y = i * 1.25f, Z = -i }).ToArray();

#if !NINO_BENCH_V3
    private static readonly SelfTree SelfTree = SelfTree.Create(6, 4);
#endif

    // MemoryPack's copies (SafeNullable<T>).
    private static readonly SafeNullable<long>[] NullableLongsAsSafeNullable = SafeNullables.From(NullableLongs);
    private static readonly List<SafeNullable<int>> NullableIntsAsSafeNullable = SafeNullables.From(NullableInts);
    private static readonly SafeNullable<decimal>[] NullableDecimalsAsSafeNullable = SafeNullables.From(NullableDecimals);
    private static readonly SafeNullable<Vec3>[] NullableVec3sAsSafeNullable = SafeNullables.From(NullableVec3s);
#if !NINO_BENCH_V3
    // Nino's NinoNullable<T> copies (NullableForms), and protobuf's contracts holding the same collections
    // (CaseFormats.cs), whose messages Google.Protobuf reads. A Nullable<T> of a message type cannot be null-wrapped in
    // a repeated field: an array of an optional field, as NullableTest's SimpleStruct?[] (CaseFormats.cs).
    private static readonly NinoNullable<long>[] NullableLongsAsNinoNullable = NullableForms.Nino(NullableLongs);
    private static readonly List<NinoNullable<int>> NullableIntsAsNinoNullable = NullableForms.Nino(NullableInts);
    private static readonly NinoNullable<decimal>[] NullableDecimalsAsNinoNullable = NullableForms.Nino(NullableDecimals);
    private static readonly NinoNullable<Vec3>[] NullableVec3sAsNinoNullable = NullableForms.Nino(NullableVec3s);
    private static readonly NullableLongList NullableLongsProtobuf = new() { Items = NullableLongs };
    private static readonly NullableIntList NullableIntsProtobuf = new() { Items = NullableInts };
    private static readonly NullableDecimalList NullableDecimalsProtobuf = new() { Items = NullableDecimals };
    private static readonly OptionalVec3List NullableVec3sProtobuf = new() { Items = OptionalVec3.From(NullableVec3s) };

#endif
}
