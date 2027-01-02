# Benchmarks

`runtimes/csharp/benchmarks/Nino.Benchmark` is the runtime benchmark of this repository (Nino v4 against MemoryPack, MessagePack,
protobuf-net, Google.Protobuf, System.Text.Json and LuminPack).
The same benchmark project builds against **Nino 3.3.13 from nuget.org**, the last v3 release, so v4 and v3 can run
on the same machine. The v3 build times the Nino and MemoryPack cases that 3.3.13 can express. It shares the job and
the models in `Fixtures/` and `Workloads/` with v4, selecting the corresponding API and model attributes
with `#if NINO_BENCH_V3`. The version-tolerant types
(`Workloads/VersionedModels.cs` with `Common.cs`, and `Fixtures/TolerantClass.cs`) build in a project of their own,
`V3/Versioned`, which defines `WEAK_VERSION_TOLERANCE`: v3's version tolerance holds for a whole project and changes the
bytes of every type in it, so the other v3 cases keep v3's default format. Where v3 has no API for what a case does,
it takes v3's own way, as MessagePack and protobuf-net take theirs: shared objects as copies, a new object where v4
reads into an existing one, the removed member's slot kept, a span or an array where v3 writes no overload for the
type. The case classes document v3-specific behavior and omissions, including pooling (v3 has no pool),
`ReferenceTest` (its graph has cycles, which v3, writing every reference by value, never finishes), `CollectionsTest`'s
`SelfTree` (v3's generator overflows the compiler's stack on a list that holds itself), and `BclTypesTest`'s
`BigInteger`, `Uri`, `Version`, `StringBuilder`, `BitArray`, `CultureInfo`, `TimeZoneInfo`, `Lazy<T>` and `ILookup`
(v3 writes none of them and has no API for a formatter of one's own). None of it is part of `runtimes/csharp/Nino.slnx`.

```sh
runtimes/csharp/benchmarks/run.sh                          # v3, then the full v4 suite; about six hours
runtimes/csharp/benchmarks/run.sh /path/to/out             # write the results somewhere else
QUICK=1 runtimes/csharp/benchmarks/run.sh                  # development run, about 30 to 45 minutes (see below)
FILTER='*PooledTest*' runtimes/csharp/benchmarks/run.sh    # only some v4 classes (v3 uses the release report's derived filters)
FILTER='*Vectors* *FixedStruct*' runtimes/csharp/benchmarks/run.sh   # several patterns, separated by spaces
FILTER='*.Nino* *.MemoryPack*' runtimes/csharp/benchmarks/run.sh    # Nino and MemoryPack only (337 of 728 cases)
```

`QUICK=1` is for trends and regressions while developing: it sets `NINO_BENCH_QUICK=1`, which switches every class's
`[NinoJob]` from the published job to 250 ms iterations, 3 warm-up iterations and 6 to 10 measured ones that stop once
the error is within 2% of the mean. Do not publish its numbers: the README, the docs site
and the release notes use the full protocol, which is what supports "x× faster" and "on par" (within 5%).

Requires the .NET 11 SDK, Python 3 and jq. The script prints `v4 vs v3` per case; the BenchmarkDotNet
reports are in `<out>/v3` and `<out>/v4`. Both runs use one project, `runtimes/csharp/benchmarks/Nino.Benchmark`: built with
`NINO_BENCH_V3=true` (an environment variable, so the builds BenchmarkDotNet makes for its runs take it too), it
references Nino 3.3.13 from nuget.org instead of the repository's code, compiles the shared cases with their conditional v3 call sites, references `V3/Versioned`, and goes to `bin/v3` and
`obj/v3`.
`--verify` (`runtimes/csharp/benchmarks/Nino.Benchmark/Harness/Verify.cs`, run by `run.sh` and `report.yml`, for v3 too, and on every push by
`ci.yml`'s integrations job on x64 and its Arm64 runtime-internals job) checks every case: each serialize case writes its payload's bytes, and every case of a deserialize category reads back the
same value, deep-compared. The data is seeded (`BenchmarkRandom`), so every run serializes the same values. Nino
serializes to its `NinoArrayBufferWriter`, MemoryPack and MessagePack to `ArrayBufferWriter<byte>`, protobuf-net to
a `MemoryStream`, Google.Protobuf and System.Text.Json (through a `Utf8JsonWriter`) to `ArrayBufferWriter<byte>`:
each to the writer it writes fastest, all reused (`ExternalBufferTest` writes all of them to one
`ArrayBufferWriter<byte>`: the caller's writer is what it measures).

The runtime tables in [docs/v4-benchmarks.md](../../../docs/v4-benchmarks.md) come from the newest release's report (see
below); the release notes of each release carry its numbers.

The v4-only `Coverage*Test` classes time ordinary .NET values with Nino, MemoryPack and LuminPack
on the same logical input. Size suffixes identify array and collection lengths. Report and A/B
shards group the 32-element and top-level rows separately so more small cases can run together.
The coverage fixtures are .NET-only and are excluded from `--write-data`.

For `DateTimeOffset[]`, the local .NET 11 benchmark payloads from MemoryPack and LuminPack both use
16 bytes per element (4 bytes of offset minutes, 4 bytes of padding and 8 bytes of UTC ticks).
Nino uses 10 bytes per element (8 bytes of UTC ticks and 2 bytes of offset minutes).
All three arrays have a four-byte count. The 32-element payloads are 516, 516 and 324 bytes, respectively.

`CanonicalNinoNullable*` and `CanonicalNullable*` use Nino's wrapper and canonical `T?[]` paths,
respectively, against prebuilt MemoryPack `SafeNullable<T>[]`. LuminPack 2.0.0-rc.3 has no public
`SafeNullable<T>` wrapper in the installed package. The `LibraryDefaultNullable*` rows give all
three libraries ordinary `T?[]`; Nino still canonicalizes its slots and the formats can have
different sizes. All conversions to wrappers happen before timing.

MemoryPack's formatter provider does not supply a formatter for the concrete
`ReadOnlyDictionary<TKey,TValue>`. The noncontiguous unordered-set and varying immutable-list rows
read Nino array payloads through Nino's collection formatters, so they are Nino-only. The pinned
LuminPack generator overflows its stack for `SelfTree`, a recursive subclass of `List<SelfTree>`.

Every release runs the same protocol in CI: [`report.yml`](../../../.github/workflows/report.yml) runs the benchmark
classes in parallel on twelve runners per architecture (SimpleTest split into its serialize and deserialize cases,
BclTypesTest, CollectionsTest, CommonTypesTest and WorkloadTest by type), every serializer's run of a case always on one, every
case in three processes, and
[`merge_reports.py`](reports/merge_reports.py) merges their reports into one table, naming each class's runner under it.
Every result is attached to the release under a fixed name and listed in `benchmarks-manifest.json`
([`release_assets.py`](reports/release_assets.py)): `dotnet-x64.md` and `dotnet-arm64.md` (the merged reports),
`dotnet-v3-x64.md`, `runtime-<lang>-<arch>.md` with their JSON or CSV data, `unity-x64.md`, `build-x64.md` with
the generator benchmark's JSON. The release notes get no table: [`release_body.py`](reports/release_body.py) draws a
chart of each section ([`charts.py`](reports/charts.py), as a light and a dark SVG on the `release-notes` branch,
since GitHub shows no image from a release asset; a .NET section gets README's charts, one per group, in collapsed
blocks of its own) and writes one collapsed section per result with a one-line summary, the charts and links to the
assets; README, docs and the documentation site read the assets.
BenchmarkDotNet writes a report of one class without a Type column: `merge_reports.py` then takes the class
from the file name (`Nino.Benchmark.SimpleTest-report-github.md`), so keep that name when copying one.
Each x64 shard runs its v3 cases directly before its v4 cases with the same settings. The planner derives Nino and
MemoryPack globs from the report filters in `shards.json`. Local `run.sh` uses the same derivation. The merged v3
report is attached as `dotnet-v3-x64.md`, and the release notes put v3 in the x64 chart between v4 and the other
libraries (n/a where v3 does not run). The documentation site takes its v4-vs-v3 ratios from that report and `dotnet-x64.md` of the newest v4 release. A v3
failure only leaves the v3 results out; re-running the workflow for the tag publishes them all again.

The runtimes outside .NET get a section each: **🌐 TypeScript runtime benchmark** (`runtimes/typescript/bench`,
Node), **🐹 Go runtime benchmark** (`runtimes/go/bench`) and **🦀 Rust runtime benchmark** (`runtimes/rust/bench`),
each against the serializers of its language, run on one runner from the tag's sources and formatted by
[`runtimes_report.py`](reports/runtimes_report.py) (`runtime-<lang>-x64.md`); a language whose benchmark fails is
left out without touching the rest. The same three run on an Arm64 runner too (`runtime-<lang>-arm64.md`, headed
**🌐 Arm64: TypeScript runtime benchmark** and so on: `runtimes_report.py --arch arm64`, the same tables).

The Unity section (`unity-x64.md`), **🎮 Unity benchmark (Burst, IL2CPP)**, times Nino in a Unity IL2CPP player without and with the
Burst kernels (`Nino.Burst`), for each Unity version `unity.yml` tests: `report.yml` calls `unity.yml` with
`benchmark: true` for the tag, which builds the test player without the Development flag
(`Test.Editor.Burst.BenchmarkPlayerBuild`, from `-ninoBenchmark`) with `Test.Runtime.Burst.BurstBenchmark` in it. Its
cases are this suite's: before the build, `runtimes/csharp/src/Nino.Unity/bench/generate.sh` copies the models
(`Nino.Benchmark.Schema`'s files, which also build for netstandard2.1, Unity's API) into the project and writes the case
list and each case's Nino bytes (`--write-data`), which the player reads, writes back as .NET wrote them and times
(`NinoSerializer.Serialize` to a new array, `NinoDeserializer.Deserialize` to a new value), so a new case needs no
Unity edit; cases held as `object` (the BCL types) are left out. The benchmark measures each case with the Unity Performance Testing package (`Measure.Method`, one sample group without
the kernels and one with them, plus "SSSE3 only" on AVX2 CPUs), whose results and run metadata (Unity version, backend,
CPU, packages) land in the player's NUnit results; the player adds a `NINO_UNITY_ENV` line (the kernels' instruction
set) and the editor a `NINO_UNITY_BUILD` line (IL2CPP's settings and Burst's x64 targets, which the package does not
record). [`unity_report.py`](reports/unity_report.py) turns them into a line per Unity version naming the player and the
machine and a table per version (tested by `test_unity_report.py` on `fixtures/unity-bench-*/`). It waits for the Unity
license's seat like every Unity run, and a failure leaves only this section out (the run shows it as failed).

Every publish job runs `release_body.py publish`; a dry run against a directory standing in for the release:

```sh
python3 runtimes/csharp/benchmarks/reports/release_body.py publish --tag v4.0.0-rc.10 --dir work --release-dir fake \
  dotnet-x64.md=x64.md dotnet-v3-x64.md=v3.md dotnet-arm64.md=arm64.md     # fake/body.md, fake/assets/, fake/release-notes/
```

The README numbers and charts and the charts and runtime tables of `docs/v4-benchmarks.md` follow the newest v4
release too: for that release, `report.yml` runs [`readme.py`](reports/readme.py) on its assets (`--assets`), which
rewrites everything between the `<!--bench:...-->` markers of `README.md`, `README.zh.md` and `docs/v4-benchmarks.md`
and the charts (`docs/assets/benchmark-<group>.svg` and `-dark.svg`, one per group of cases in `readme.py`'s `GROUPS`:
real workloads, basic types and structs, polymorphism, nullable values, collections and common types, reuse and
pooling, reference tracking and version tolerance, others; and the overview `benchmark.svg` and `.png`, the image
the NuGet packages' README shows by its URL on `main`), then pushes them to `main`. That README, `runtimes/csharp/src/nuget-readme.md`, is
README.md without HTML and without numbers, which `.github/scripts/nuget_readme.py` writes (a package's README is
frozen when it is packed, before `report.yml` measures it). `--release <tag>` downloads a release's assets and does the same; after a full local run, the same script
updates them from your reports (`--png` renders the overview PNG with headless Chrome, `CHROME=` or `--chrome` names it):

```sh
python3 runtimes/csharp/benchmarks/reports/readme.py --v4 out/v4/results/*-joined-*-report-github.md \
  --v3 out/v3/results/*-report-github.md --png
```

Every multiple has one decimal below 10 and is a whole number from 10, rounded half up (`bdn.times`: "1.4×",
"77×"). Within 5% is written as "on par", and a case where v4 is slower is left out of the README's v3 sentence and is a
dash in the tables. A time under 1 ns (about three clock cycles) cannot be told apart from another: a v4 time under
it against a measurable one is faster by more than that time / 1 ns ("> 1.4×" in the charts, "> 1.4× faster" in the
tables and the v3 sentence: v4 took less than 1 ns), both under it are on par, and the ranges leave such a case out.
Build-time numbers and everything outside the markers are edited by hand.

The scripts that read reports (`readme.py`, `ab.py`, `merge_reports.py`, `release_body.py`, `compare_v3.py`,
`members/table.py`) share one parser, unit table and floor: [`bdn.py`](reports/bdn.py).

## Benchmark Classes

`runtimes/csharp/benchmarks/Nino.Benchmark` runs these classes (BenchmarkDotNet categories in parentheses). Every one compares Nino with
MemoryPack, and with MessagePack and protobuf-net wherever they can write the same data (see
[MessagePack and protobuf-net](#messagepack-and-protobuf-net)); every class that declares its cases (see
[Cases and adapters](#cases-and-adapters)) also with LuminPack (see [LuminPack](#luminpack)) and, where the case names
a Protocol Buffers message, with Google.Protobuf; `SimpleTest`, `PolymorphicTest`, `NullableTest`, `CollectionsTest`'s
nullable collections and `WorkloadTest` also with System.Text.Json (see
[Google.Protobuf and System.Text.Json](#googleprotobuf-and-systemtextjson)). All of them land in one joined table, which
each release attaches as `dotnet-x64.md` (and `dotnet-arm64.md`).

| Class | What it measures |
|---|---|
| `SimpleTest` | `SimpleClass`, `SimpleClass[100]`, `SimpleStruct`, `SimpleStruct[100]`, `Vector4[10000]`: serialize to a reused buffer writer, deserialize new instances (`SimpleClassSerialize`, ..., `VectorsDeserialize`), against every library |
| `PolymorphicTest` | Polymorphic class, polymorphic class array, polymorphic `Foo[]` (`PolymorphicClassSerialize`, ...), against every library; an array of 1,000 C# union values (`UnionArray`, Nino only: no other library writes C# unions; Go, Rust and TypeScript time it through the unions nino-gen writes) |
| `NullableTest` | `NullableFields`, a class of eight nullable members (`int?`, `long?`, `double?`, `bool?`, `DateTime?`, `Guid?`, `decimal?`, an enum), half of them null, alone and as `NullableFields[100]` whose objects alternate which half is null (`NullableFieldsSerialize`, `NullableFieldsArraySerialize`); and nullable values on their own: one `SimpleStruct?` with a value (`NullableStructSerialize`), `SimpleStruct?[100]` with every fifth null (`NullableStructsSerialize`), one `SimpleClass` reference that is null (`NullableObjectSerialize`; `SimpleTest`'s `SimpleClass` is its counterpart with a value) `SimpleClass[100]` with every fifth null (`NullableObjectsSerialize`) and `string[1000]` with every fifth null (`NullableStringsSerialize`); `RawNullable`, a raw (unmanaged) struct with nullable members (`int`, `long?`, `double?`), one and `RawNullable[1000]` (`RawNullableSerialize`, `RawNullablesSerialize`); and `ManagedStruct`, a struct that holds a reference (`int`, `string`, `double`: not raw), with a value and nullable: one, `ManagedStruct[100]`, one `ManagedStruct?` with a value and `ManagedStruct?[100]` with every fifth null (`ManagedStructSerialize`, `ManagedStructsSerialize`, `NullableManagedStructSerialize`, `NullableManagedStructsSerialize`); and the `Deserialize` ones; against every library (see [Nullable values](#nullable-values)) |
| `PooledTest` | `SimpleClass`'s members pooled with `[NinoPooled]`, against MemoryPack's overwrite (`PooledDeserialize`) |
| `PooledGraphTest` | Pooled node and leaves: new, reused in place, pooled elements, against MemoryPack's overwrite (`Plain`, `Node`, `Leaves`) |
| `ReferenceTest` | A 200-node graph with shared tags, shared peers and cycles: `[NinoType(trackReferences: true)]` against MemoryPack's `GenerateType.CircularReference` (`GraphSerialize`, `GraphDeserialize`) |
| `VersionTolerantTest` | `SimpleClass`'s members as `NinoFormat.VersionTolerant` against MemoryPack's `GenerateType.VersionTolerant`, one and 100 (`TolerantClassSerialize`, `TolerantClassesSerialize`, `TolerantClassDeserialize`, `TolerantClassesDeserialize`) |
| `FixedSizeTest` | Types of fixed size (`NinoSerializer.GetFixedSize<T>()` is not -1), serialized to a new `byte[]` of exactly that size: a 40-byte unmanaged struct, a sealed class of the same members, and an array of 100 of the classes (`FixedStructSerialize`, `FixedClassSerialize`, `FixedClassesSerialize` and the `Deserialize` ones); against MemoryPack and LuminPack only, single values made of fixed items, for which it is -1: a tuple, a tuple object, a `DateTimeOffset` and a closed generic struct (`FixedTupleSerialize`, `FixedReferenceTupleSerialize`, `FixedDateTimeOffsetSerialize`, `FixedGenericSerialize` and the `Deserialize` ones) |
| `WorkloadTest` | 12 payloads shaped like real workloads (`Workloads/`), to a reused buffer and back, against MemoryPack, MessagePack, protobuf-net, Google.Protobuf and System.Text.Json: jvm-serializers' `MediaContent`, a Stack Exchange API page of 20 questions (the models of Jil's and MessagePack-CSharp's benchmarks), an RPC call with an interface result, a profile cached by the previous version (Nino keyed, MemoryPack version tolerant), an event store page (two-level hierarchies in generic envelopes), 1,000 log events, a state-sync snapshot read into the client's copy, 10 lockstep frames of 8 players, an MMO AOI update, an SLG map region and a card battle replay that share objects (Nino and MemoryPack references, JSON `Preserve`, copies elsewhere), and an idle save of the previous version read in place (`MediaContentSerialize`, ..., `IdleSaveSerialize` and the `Deserialize` ones; docs/v4-benchmarks.md has the table). The README's, the docs site's and the release notes' headline numbers come from it |
| `CommonTypesTest` | Common type shapes (`CommonTypes.cs`), to a reused buffer writer and into new instances: a `TreeNode` tree (1,365 nodes), `InventoryItem[1000]` (a padded struct), `Waypoint[1000]` (a struct of fixed size that is not raw: a value tuple member) and `Dictionary<string, string>` (1,000) (`TreeSerialize`, `InventorySerialize`, `WaypointsSerialize`, `StringDictionarySerialize` and the `Deserialize` ones) |
| `CollectionsTest` | Collections of the base class library, 1,000 elements each, to a reused buffer writer and into new instances: `List<(int, long)>`, `KeyValuePair<int, int>[]`, `HashSet<int>`, `Dictionary<int, int>`, `Queue<int>`, `LinkedList<int>`, `SortedSet<int>`, `SortedDictionary<int, int>`, `SortedList<int, int>` and `ConcurrentDictionary<int, int>` (`TupleListSerialize`, `KeyValuePairsSerialize`, `HashSetSerialize`, `IntDictionarySerialize`, `QueueSerialize`, `LinkedListSerialize`, `SortedSetSerialize`, `SortedDictionarySerialize`, `SortedListSerialize`, `ConcurrentDictionarySerialize` and the `Deserialize` ones); `KeyValuePair<int, List<int>>[]` and `(int, List<int>)[]`, 80 items whose lists hold 1 to 24 ints (`KeyValuePairsOfListsSerialize`, `TuplesOfListsSerialize` and the `Deserialize` ones); tuples with a polymorphic item, `(PolymorphicFooBase, int)[]` and `List<(string, PolymorphicFooBase)>` (`PolymorphicIntTuplesSerialize`, `StringPolymorphicTuplesSerialize` and the `Deserialize` ones; only against MemoryPack and LuminPack); `SelfTree`, a class derived from `List<SelfTree>` nested 6 deep, 4 wide (5,461 lists, each level counted; Nino and MemoryPack: `SelfTreeSerialize`, `SelfTreeDeserialize`); and `long?[]`, `List<int?>`, `decimal?[]` and `Vec3?[]` (a user's struct of three floats, the workloads' `Vec3`: a 16-byte stride with 4-byte alignment) with every fifth value null, the raw nullable strides (against every library, see [Nullable values](#nullable-values): `NullableLongsSerialize`, `NullableIntsSerialize`, `NullableDecimalsSerialize`, `NullableVec3sSerialize` and the `Deserialize` ones); and a raw `int?` as the element of the other collections, 1,000 with every fifth null: `Queue<int?>`, `HashSet<int?>` (a set holds null once), `LinkedList<int?>`, `Collection<int?>`, `ConcurrentQueue<int?>`, `int?[40, 25]`, `Memory<int?>` and `IList<int?>` (`NullableQueueIntsSerialize`, `NullableHashSetIntsSerialize`, `NullableLinkedListIntsSerialize`, `NullableCollectionIntsSerialize`, `NullableConcurrentQueueIntsSerialize`, `NullableGridIntsSerialize`, `NullableMemoryIntsSerialize`, `NullableIListIntsSerialize` and the `Deserialize` ones; each library that has the collection) |
| `NonGenericCollectionsTest` | The collections of `System.Collections`, 1,000 elements, to a reused buffer writer and into new instances: an `ArrayList` of two subtypes in turn, each written with its type (`DirectSequenceArrayListSerialize`, `DirectSequenceArrayListDeserialize`). Only Nino, only v4, and not in `CollectionsTest`: against a commit without a formatter for one of them its static constructor fails, which would take every other collection's case with it |
| `OtherAssemblyTest` | Collections of another assembly's types (`OtherAssembly/`, a project of its own), as in an application that keeps its models in a library, 1,000 elements, to a reused buffer writer and into new instances: an array and a list of a struct of fixed size that is not raw (`OtherWaypoint`, the members of `CommonTypesTest`'s `Waypoint`), of a sealed class of fixed size (`OtherFixedClass`) and of a sealed class with a string (`OtherFlatClass`) (`OtherAssemblyWaypointsSerialize`, `OtherAssemblyWaypointListSerialize`, `OtherAssemblyFixedClassesSerialize`, `OtherAssemblyFixedClassListSerialize`, `OtherAssemblyFlatClassesSerialize`, `OtherAssemblyFlatClassListSerialize` and the `Deserialize` ones). Against MemoryPack and LuminPack, only v4 |
| `BclTypesTest` | Base class library types beyond the common collections, to a reused buffer writer and into new instances: `BigInteger` (3^1000), `Uri`, `Version`, `StringBuilder` (1,000 chars), `BitArray` (1,000 bits), `CultureInfo`, `TimeZoneInfo`, `Lazy<string>`, and with 1,000 elements `Memory<int>`, `ReadOnlySequence<int>`, `ReadOnlyCollection<int>`, `IReadOnlyList<string>` (a `ReadOnlyCollection<string>`: elements written one by one behind an interface, `InterfaceStrings`), `ILookup<int, int>`, `BlockingCollection<int>` and the immutable collections of Nino.Immutable (`ImmutableHashSet`, `ImmutableSortedSet`, `ImmutableQueue`, `ImmutableStack`, `ImmutableDictionary`, `ImmutableSortedDictionary`) (`BigIntegerSerialize`, ..., `ImmutableSortedDictionarySerialize` and the `Deserialize` ones). Nino only for `BigInteger`: MemoryPack (1.22.0 too) reads back another `BigInteger` than it wrote (up to 255 bytes); `BitArray` against MemoryPack since 1.22.0, which fixed its .NET 10 crash |
| `StringsTest` | Text, the string cases of the other platforms' benchmarks, to a reused buffer writer and into new instances: Go's, Rust's and TypeScript's 1,000 ASCII strings and 1,000 mixed strings (ASCII, Latin-1, and Cyrillic, CJK and an emoji in turn), the mixed ones also as a `[NinoUtf8] string[]`; Unity's one string of 32, 1,000 and 100,000 printable ASCII chars and of CJK chars, the ASCII ones and 1,000 CJK chars also as a `[NinoUtf8]` member, and a `List<string>` of 1,000 ASCII words (`AsciiStringsSerialize`, `MixedStringsSerialize`, `Utf8MixedStringsSerialize`, `AsciiString32Serialize`, ..., `CjkString100000Serialize`, `Utf8AsciiString32Serialize`, ..., `Utf8CjkString1000Serialize`, `AsciiWordsSerialize` and the `Deserialize` ones), against every library; the `[NinoUtf8]` cases only in v4 |
| `RawArraysTest` | Arrays Nino copies as blocks, the other platforms' cases: Unity's arrays of `(int, long)`, `(byte, int)`, `(double, long, double, float, byte)` and `PaddedRaw` (a `short` and a `long`: padding in memory, none on the wire) of 32, 1,000 and 100,000 elements, and 1,000 objects of a generic `[NinoType]` against its non-generic twin (`Box<long>`, `LongBox`); Rust's 10,000 doubles and 10,000 ints (`IntLongPairs32Serialize`, ..., `PaddedRaws100000Serialize`, `Doubles10000Serialize`, `Ints10000Serialize`, `GenericBoxesSerialize`, `LongBoxesSerialize` and the `Deserialize` ones), against every library |
| `AppDataTest` | The TypeScript benchmark's scenarios (`Fixtures/AppDataModels.cs`, its data's first variant), each as one array: 1,000 players, 50 zoos of 100 animals behind type ids two levels deep, 100 order books of 50 orders, 200 articles, 20 meshes, 20 sample sets, 50 lookups and 1,000 events (`PlayersSerialize`, `ZoosSerialize`, `OrderBooksSerialize`, `ArticlesSerialize`, `MeshesSerialize`, `SampleSetsSerialize`, `LookupsSerialize`, `EventsSerialize` and the `Deserialize` ones), against every library |
| `ScatteredTest` | Arrays of 1,000,000 objects whose order in the array is not their order in memory (shuffled after allocation), as objects created and replaced over a program's life are: `Shape[]` through the abstract base and `ScatteredItem[]` (an int, a string allocated in an order of its own, a long) to a reused buffer writer, the items read into an existing shuffled array; the same shapes in allocation order, and 8,192 of them in order, which stay in the cache (`ScatteredShapesSerialize`, `InOrderShapesSerialize`, `HotShapesSerialize`, `ScatteredItemsSerialize`, `ScatteredItemsDeserializeInto`). Every other class allocates its objects in order and fits in the cache |
| `ExternalBufferTest` | The caller's buffers: `int[1000]`, `Memory<int>` of 1,000, `int?[1000]`, `int?[8, 8]`, a `FixedClass`, 100 of them and `SimpleClass[100]` written to an `ArrayBufferWriter<byte>` (reset per operation), which Nino fills through its external-writer paths (a value whose size it knows beforehand straight into the writer's span: all of these but `SimpleClass[100]`, which goes through its scratch buffer), and an `int[1000]` read from a `ReadOnlySequence<byte>` of three segments, which Nino copies into one span first (`ExternalIntsSerialize`, `ExternalMemorySerialize`, `ExternalNullablesSerialize`, `ExternalNullableGridSerialize`, `ExternalFixedClassSerialize`, `ExternalFixedClassesSerialize`, `ExternalClassesSerialize`, `SegmentedIntsDeserialize`). Every serializer writes to the same writer and reads the same segments, protobuf-net through its `IBufferWriter<byte>` and `ReadOnlySequence<byte>` APIs |
| `UntrustedTest` | Reads with `NinoSettings.Untrusted` on (set before first use; the class runs in a process of its own): `List<CheckedSample>` of 1,000 raw structs whose `DateTime` and `bool` fields Nino checks before copying them (`UntrustedListDeserialize`). Against MemoryPack only, which copies them unchecked; under `--verify` the setting is already frozen and the case reads in trusted mode |

Method names are unique across classes (`<Serializer><Serialize|Deserialize><Case>`, e.g. `NinoSerializeTolerantClass`,
`MemoryPackDeserializeGraph`, `ProtobufSerializeStackOverflowPage`; the serializers are `Nino`, `MemoryPack`,
`LuminPack`, `MessagePack`, `Protobuf` (protobuf-net), `GoogleProtobuf` and `Json` (System.Text.Json)): the
documentation site and the `Payload` column key rows by method name alone.

### Cases and adapters

A class can declare its cases instead of writing their methods ([#271](https://github.com/JasonXuDeveloper/Nino/issues/271);
every class that compares libraries case by case: `SimpleTest`, `PolymorphicTest`, `GenericPolymorphicTest`,
`WorkloadTest`, `CollectionsTest`, `NonGenericCollectionsTest`, `OtherAssemblyTest`, `CommonTypesTest`,
`FixedSizeTest`, `BclTypesTest`, `NullableTest`, `VersionTolerantTest`, `StringsTest`, `RawArraysTest`,
`AppDataTest` and `ReferenceTest`): one
`[BenchCase("Name", ...)]` per case on the class, and a library per adapter in `Nino.Benchmark/Adapters/`. An adapter
is a C# class of templates (`Setup`, `ToBytes`, `Serialize`, `Deserialize`, `DeserializeInto` for a read into an
existing object, and `Prepare` for a value made outside the timed region, as Google.Protobuf's message), not compiled:
`runtimes/csharp/tools/BenchGen` expands each template into the class's `<File>.Cases.g.cs` with the case's names put
in, so every method is what the same method written by hand would be, with the same name, category, baseline, IL and
machine code (a generic call would take Nino's slower path for a type the call site does not name). The generated file
holds the buffers, the bytes each library reads, their payload sizes, the `[GlobalSetup]` (after the class's own
`partial void OnSetup()`), the timed methods, and the v3 build's class under `NINO_BENCH_V3`, from the adapters whose
`Builds` name `v3` (Nino 3.3.13 and MemoryPack, what the v3 run times; 3.3.13 has no read into an existing object, so
an in-place case reads a new one there).

A case's properties (`Harness/BenchCase.cs`) are formats with `{Case}`, `{Library}`, `{Slot}` and other properties put
in, and default to the class's `[BenchClass]`:

| Property | What it is | Default |
|---|---|---|
| `Value` | the static field of the value | `{Case}` |
| `<Library>Value` | the field one library writes instead (`MemoryPackValue`: its `SafeNullable<T>` copy, `ProtobufValue`: a contract wrapping the value, `NinoNullableValue`, `MemoryPackUnsafeValue`) | `Value` |
| `ProtobufMember` | member returned by protobuf-net after it reads the concrete `ProtobufValue` contract | `Items` |
| `Export` | include the case in the data exported to other runtimes. `ReferenceTest` sets false and keeps its models in `Fixtures/DotNet/` | true |
| `NullableForms` | also time the other forms of a nullable value: the adapters with `When = "NullableForms"` (`NinoNullable`, `MemoryPackConverted`, `MemoryPackUnsafe`) | false |
| `Libraries`, `Without` | only these libraries, or not these (adapter names, space separated): a library without the type has no rows | every library that can |
| `Broken` | the libraries that break on the case, `"<Library> <kind>: <reason>"` separated by `;`, kind `compile`, `throws`, `crash` or `wrong-read`: no rows, listed in `bench-cases.json`, drawn as error with the reason | none |
| `Quick` | in the quick subset a pull request labeled `benchmark` runs (Nino and MemoryPack, quick mode) | false |
| `Builds` | only in these builds (`v4`, `v3`): a type v3's generator cannot take | both |
| `MessagePackOptions` | MessagePack's options for the value (a static field: the immutable collections' resolver); MessagePack's methods then come from `MessagePackOptionsAdapter` | none |
| `Returns` | the deserialize methods' return type (`object` in `BclTypesTest`, whose lazy and enumerable results BenchmarkDotNet would not time) | the value's type |
| `ReadsNull` | the value is null: the baseline's deserialize method gets `[ReadsNull]` | false |
| `Proto` | the value's Protocol Buffers message, which Google.Protobuf (in the namespace of the file's alias `P`) and the other platforms' libraries read (see [Google.Protobuf and System.Text.Json](#googleprotobuf-and-systemtextjson)): without one, none of them has rows | none |
| `Json` | System.Text.Json's type info: without one, it has no rows | none |
| `JsonContext` | the source-generated context of `Json` | `CaseJson` |
| `Old`, `OldProto`, `OldJson` | the previous version's value, message and type info: the deserialize methods read its bytes (`OldBytes`) | none |
| `InPlace` | read into the object `Setup` read first, with each library that has `DeserializeInto` | false |
| `NinoGen` | the v3 build's generated serializers (`V3Versioned.NinoGen` for the version-tolerant models) | `NinoGen` |
| `Buffer` (class) | each buffer's capacity | `320 * 1024` |
| `Bytes` (class) | where each library's bytes go: an array per case, or a field per library and case (`{Library}{Case}Payload`) | `Serialized{Case}[{Slot}]` |
| `OldBytes` (class) | the previous version's bytes | `{Library}{Case}OldBytes` |
| `Condition` (class) | a preprocessor condition around the generated file, the one around the class (`!NINO_BENCH_LEGACY`) | none |
| `Order` (class) | `verb` (every Serialize method, then every Deserialize) or `case` | `verb` |
| `Serialize` (class) | `buffer` (each library's reused buffer) or `array` (a new `byte[]` of the API's own size: each adapter's `SerializeToArray`, `FixedSizeTest`) | `buffer` |

A library joins a case when the case has every property its `[BenchArg]` formats name, and its `When` property is set
and its `Unless` property is not. An adapter's `[BenchLibrary]` also names its `Order` (where its methods go), `Slot`
(its place in a `Serialized<Case>` array), `Baseline`, `Builds`, `Prepared` and `PrepareFrom` (a value made outside
the timed region from another library's, as Google.Protobuf's message from protobuf-net's contract), `Like` (an
adapter that takes another's buffers and the templates it does not write: the nullable forms, MessagePack with
options) and `Reads` (one that reads another library's bytes: `MemoryPackConverted`).

What the class writes itself, BenchGen keeps: a prepared value (`WorkloadTest`'s `<Case>Proto`, made in the order the
class writes its values), a bytes field (the v3 build's `BclTypesTest`, which writes a `Memory<int>` through its span),
and a timed method no adapter expresses (protobuf-net reading a contract's member, `.Items` or `.Value`; MemoryPack's
conversion of a model of its own; the v3 build's ways through a type 3.3.13 writes no overload for), next to the cases
in the class's own files. `static partial void OnStaticInit()`, when the class has it, runs before the bytes are made
(`FixedSizeTest` checks there that its types are of fixed size). The values are field initializers, in each file in
the order they are written; one that another file's value depends on goes in the same file (C# orders the initializers
of one file only).

```sh
dotnet run --project runtimes/csharp/tools/BenchGen               # after changing a case or an adapter
dotnet run --project runtimes/csharp/tools/BenchGen -- --check    # what ci.yml runs: fails while a file is out of date
```

BenchGen also writes `runtimes/csharp/benchmarks/bench-cases.json`, the case manifest (`--check` covers it too): every
case of these classes, one a line, with the libraries that have its methods in each build, the libraries that break on
it (`Broken`: library, kind and reason) and whether it is `Quick`. Three things read it: the reports, which draw a
broken case as error with its reason (`reports/readme.py`; report.yml attaches the measured tag's manifest to the
release, where the docs site reads it); ci.yml, which runs the quick cases' Nino and MemoryPack methods in three
shards for a pull request labeled `benchmark`; and the other platforms' benchmarks, which time the same cases (#331).

`dotnet Nino.Benchmark.dll --write-data [DIR]` writes each of these cases' bytes, `<Case>.nino.bin` and
`<Case>.protobuf.bin` (protobuf-net's), from the values the benchmarks time, and `cases.json`: each case's .NET type
(the type its Nino deserialize method returns), whether that is a `[NinoType]`, its Protocol Buffers message, whether it
is quick and whether its bytes are a previous version, and `roots.txt`, nino-gen's `--roots` for the case types that
are not `[NinoType]`s, and `generics.txt`, the closed generic `[NinoType]`s the cases' values hold (a reader that
never writes them registers them first). The Go, Rust and TypeScript benchmarks read them as their cases and look
each case's codec up by its .NET type in the code nino-gen writes, and the Unity benchmark compiles the case list from
them, so a case declared here needs no edit on another platform (`runtimes/go/bench/generate.sh`,
`runtimes/rust/bench/generate.sh`, `runtimes/typescript/bench/generate.sh`, and Unity's `bench/generate.sh`). The four scripts
share `bench-inputs.sh` for exporting data, generating codecs or staging protobuf inputs.

The benchmark runs on .NET 11 (net11.0, C# 15 for the union case). The models (`Fixtures/`, `Workloads/*Models.cs`) are
C# 9 but for the union case's (`Fixtures/UnionBenchmarkData.cs`, behind `NET11_0_OR_GREATER`, which `cases.json` marks
`union` and Unity leaves out): `Nino.Benchmark.Schema` (net11.0 with C# 15, and netstandard2.1 with `LangVersion` 9) builds
the same files with the other libraries' attributes as no-op stand-ins (`CompetitorAttributes.cs`), the build nino-gen
and Unity read for the other platforms' benchmarks, and ci.yml checks that nino-gen writes the same code for its types
as for `Nino.Benchmark`'s. A model the schema should have goes in `Fixtures/`, never in a `Cases/` file.

The hand-written scenario classes keep conditional Nino call sites for v3 where supported. They include
`PooledTest` and `PooledGraphTest` (new, pooled, overwritten in place), `UntrustedTest` (Nino's untrusted mode,
in a process of its own), `ExternalBufferTest` (each library writes to the caller's writer and reads a segmented sequence)
and `ScatteredTest` (a million objects out of memory order,
serialized only, their bytes not kept). Their method names are the ones the charts and the docs site read, and a
library added there is a method in the class. `[NinoJob]` supplies the job and report config. The pooled pair omit
Payload and Min/Max, and UntrustedTest omits Payload.

The `benchmark-cases` skill (`.claude/skills/benchmark-cases`) is the checklist for a new case or competitor on every
platform. A case added to such a class is one attribute and its field; a library added is one adapter (its `Order` places its
methods, its `Slot` its bytes in an array), then BenchGen, `--verify`, and its globs in `shards.json`. Verify discovers
classes and their benchmark methods by reflection and compares nullable wrappers through their instance `ToNullable()`.

### MessagePack and protobuf-net

MessagePack 3 (MessagePack-CSharp) and protobuf-net 3 read and write the same values as Nino and MemoryPack, through
the same types: `[MessagePackObject]` with integer `[Key]`s and `[Union]` for subtypes, `[ProtoContract]` with
`[ProtoMember]` and `[ProtoInclude]`. Each uses the API its documentation recommends for speed:

- MessagePack: `MessagePackSerializer.Serialize(IBufferWriter<byte>, value)` into a reused `ArrayBufferWriter<byte>`
  and `Deserialize<T>(ReadOnlyMemory<byte>)`, with the default options, whose resolver takes the formatters
  MessagePack's source generator (in MessagePackAnalyzer) writes for the benchmark types at compile time. The immutable
  collections go through `ImmutableCollectionResolver` (the MessagePack.ImmutableCollection package).
- protobuf-net: `Serializer.Serialize(Stream, value)` into a reused `MemoryStream` and
  `Serializer.Deserialize<T>(ReadOnlySpan<byte>)`, on the default runtime model, which compiles a serializer for each
  type on first use (protobuf-net 3.4's compile-time model is a preview, `[Experimental]`, and is meant for native AOT
  and start-up time). `ProtobufModel.cs` adds what attributes cannot say: the fields of `Vector3` and `Vector4`, a
  surrogate for `DateTimeOffset` (ticks and offset), which protobuf-net has no serializer for, and, in
  `GenericPolymorphicTest`, the subtypes of each closed generic base. Its stream writer is its fastest: it writes a
  nested message first and its length after, where its `IBufferWriter<byte>` writer measures each nested message
  before writing it (slower in the cases compared, and it allocates). `FixedSizeTest` measures `byte[]` APIs:
  MessagePack's `Serialize(value)`; protobuf-net has none, so it writes to a reused stream and copies the bytes into
  a new array.

A case a library cannot express with the same data has no method for it, never one with other data:

| Class | No MessagePack | No protobuf-net |
|---|---|---|
| `ReferenceTest` | no reference tracking: shared objects and cycles cannot be written | the same (protobuf-net 3 does not implement `AsReference`: a compile error) |
| `PooledTest`, `PooledGraphTest` | the overwrite and pooled cases: it reads new instances only | the same: deserializing into an instance merges (appends to its lists) instead of overwriting it |
| `GenericPolymorphicTest` | the five generic bases: its unions are attributes on the base, which cannot name other subtypes for each type argument | — |
| `CommonTypesTest` | — | `Tree`: protobuf cannot tell an empty list from none, and the leaves' empty child lists read back as null |
| `BclTypesTest` | `CultureInfo`, `TimeZoneInfo`, `BlockingCollection<T>`: it throws on them | everything but `Uri` and the immutable collections: no serializer for `BigInteger`, `Version`, `StringBuilder`, `BitArray`, `CultureInfo`, `TimeZoneInfo`, `Lazy<T>`, `Memory<T>`, `ReadOnlySequence<T>`, `ReadOnlyCollection<T>`, `ILookup<,>` or `BlockingCollection<T>` |
| `ScatteredTest` | `ScatteredItemsDeserializeInto`: it reads new instances only | the same: deserializing into an instance merges instead of overwriting it |
| `ExternalBufferTest` | — | `ExternalMemorySerialize`, `ExternalNullableGridSerialize`: no serializer for `Memory<T>` or a multi-dimensional array |
| `UntrustedTest` | the case: it times Nino's checks of untrusted data, which MessagePack and protobuf-net do not make either; MemoryPack is the unchecked copy to compare with | the same |

The formats differ in what they write, and the Payload column shows it: MessagePack writes a `Guid` as a 36-character
string and a `DateTime` as a UTC timestamp (it reads a local time back in UTC: the same instant), protobuf-net nests
one message per level of a class hierarchy and writes a `DateTime` as its own `bcl.DateTime` message.

```sh
cd runtimes/csharp/benchmarks/Nino.Benchmark
dotnet run -c Release -- --filter '*'   # the published settings (NinoJobAttribute: 3 launches, 5 warmups, 15 iterations)
dotnet run -c Release -- --filter '*FixedSizeTest*' --launchCount 1 --warmupCount 1 --iterationCount 3   # a quick look
```

`CpuProbe.cs` holds probes, classes named `*Probe` that only a filter naming them runs (never `'*'`, and
`report.yml` leaves them out). `NinoUnsafe`'s block copies run against Memmove by size, alignment and distance, on jobs
of their own (AVX-512 on, off and with 256-bit vectors preferred; one job on Arm64), and the two copies by where the
destination lies against the source modulo 4 KB (`CopyGapProbe`, and `MaskedCopyGapProbe` for structs with padding).
Nino.Core picks its copy by CPU from what they measured; run them again on a CPU those choices were not measured on.
`SelfTreeProbe` reads a list that holds itself in three shapes, to compare two builds on EPYC 7763. Each probe's
comment says what its results mean.

```sh
dotnet run -c Release -- --filter '*CopyProbe*' '*NewArrayCopyProbe*'   # x64
dotnet run -c Release -- --filter '*Copy128Probe*'                      # Arm64
dotnet run -c Release -- --filter '*CopyGapProbe*'                      # both gap probes
dotnet run -c Release -- --filter '*SelfTreeProbe*'                     # in both builds
```

### Nullable values

`NullableTest` (nullable fields, a nullable struct alone and in an array, a null class reference alone and in an array,
an array of strings with nulls, a raw struct with nullable members alone and in an array, a struct that holds a
reference with a value and nullable) and `CollectionsTest`'s `long?[]`, `List<int?>`, `decimal?[]` and `Vec3?[]` and
its other collections of `int?` (a queue, a set, a linked list, a `Collection`, a concurrent queue, a two-dimensional
array, a `Memory` and an `IList`; every fifth value null) compare every library on the same nullable values, each
through the representation its users write for them. A raw `T?` is a fixed-size slot as the element of any collection
and a presence byte and its value anywhere else (a member, even of a raw struct), so both places have cases. Together they cover every kind of `T?`: a primitive (`long?`, `int?`), an
unmanaged struct of the base class library (`decimal?`, `DateTime?`, `Guid?`), a user's unmanaged struct (`SimpleStruct?`,
12 bytes of `int` and `DateTime` packed to 4; `Vec3?`, three floats, whose `T?` is 16 bytes with 4-byte alignment), a
user's struct that holds a reference (`ManagedStruct?`) and a class reference:

- MemoryPack writes `SafeNullable<T>` (`NullableFieldsMemoryPack`, `SafeNullables` in `Fixtures/NullableBenchmarkData.cs`;
  the owner's choice): its plain `Nullable<T>` of an unmanaged `T` is the value's memory layout (bool, padding, value)
  with the padding left uninitialized, so one value can give different bytes with leftover memory in them; SafeNullable
  writes (hasValue as a `T`, value), with no padding, like Nino's canonical bytes. Its data is copied to SafeNullable
  outside the timed region, and `--verify` compares its results through `ToNullable()`. The `SimpleStruct?` cases are
  `SafeNullable<SimpleStruct>`, the `Vec3?[]` case `SafeNullable<Vec3>[]`; a null class reference is MemoryPack's own
  null. `ManagedStruct?` is MemoryPack's own nullable formatter (a flag, then the value's members): SafeNullable takes
  an unmanaged `T` only, and a struct with a reference is never copied as memory, so there is no padding to leak.
  `RawNullable`, unmanaged, is copied whole by MemoryPack, so its safe form is the same struct with `SafeNullable<T>`
  members (`RawNullableMemoryPack`). A null string is MemoryPack's own null.
- MessagePack and System.Text.Json write null natively (nil, `null`), at the top level too. System.Text.Json has no
  multi-dimensional array, so `int?[40, 25]` has no JSON case.
- Protobuf has no null in a repeated field (protobuf-net throws on one), so protobuf-net writes the collections through
  contracts (`NullableLongList`, `NullableIntList`, `NullableDecimalList` in `Formats/CaseFormats.cs`) whose elements
  are `[NullWrappedValue]`: a message per element with an optional value, empty for null, protobuf-net's documented way;
  the protobuf-net cases serialize the contract around the same collection and return its `Items`. `NullableFields`'s
  scalars are `[NullWrappedValue]` too, which at `CompatibilityLevel.Level300` is `google.protobuf.Int32Value` and its
  siblings (Google.Protobuf reads them as `int?`, ...), `DateTime?` a `google.protobuf.Timestamp` (UTC), `Guid?` and
  `decimal?` strings (absent is null), and the enum keeps zero for proto3's "unspecified", which the data never uses
  (a proto3 enum has no presence). A null message is an absent field, and protobuf has no top-level null: one
  `SimpleStruct?` and the null `SimpleClass` are a message with an optional field (`OptionalSimpleStruct`,
  `OptionalSimpleClass`; the null one is an empty message, 0 bytes); `SimpleClass[100]` with nulls is
  `[NullWrappedValue]` (`NullableObjectList`). protobuf-net cannot null-wrap a `Nullable<T>` of a message type in a
  repeated field (it throws "No serializer for type System.Nullable`1[SimpleStruct]"), so `SimpleStruct?[100]` is an
  array of `OptionalSimpleStruct`, the same bytes the wrapper writes, made outside the timed region as MemoryPack's
  copies are; `ManagedStruct?`, `ManagedStruct?[100]` and `Vec3?[1000]` are written the same way (`OptionalManagedStruct`,
  `OptionalVec3`), and `ManagedStruct[100]` is a top-level array as `SimpleStruct[100]` is. `string[1000]` with nulls
  is `[NullWrappedValue]` (`NullableStringList`), `RawNullable`'s members are too (Level300, as `NullableFields`), and
  the other collections of `int?` go through one generic contract (`NullableIntsIn<TCollection>`, each element wrapped
  as `List<int?>`'s are); protobuf-net has no multi-dimensional array and no `Memory` of anything but bytes, so
  `int?[40, 25]` and `Memory<int?>` have no protobuf-net case. Google.Protobuf reads and writes the messages
  `cases.proto` has for them (one repeated field for every sequence: `NullableIntList` is the message of each collection
  of `int?`). `--verify` checks that every library reads the null `SimpleClass` back as null (`[ReadsNull]` on the
  baseline).
- v3 3.3.13 runs the Nino and MemoryPack cases of both (the v3 parts of their generated files; `ManagedStruct`, `Vec3?[]`, `RawNullable`, the strings and the queue,
  set, linked list, `Collection` and concurrent queue of `int?` too; its generator writes no overload for `int?[,]`,
  `Memory<int?>` or `IList<int?>`); v3 has no `NinoNullable<T>` and runs none of the forms below.
- The nullable-struct cases (`NullableFields`, `NullableFieldsArray`, `NullableStruct`, `NullableStructs`,
  `NullableLongs`, `NullableInts`, `NullableDecimals`, `NullableVec3s`, the other collections of `int?`,
  `RawNullable` and `RawNullables`) also time the other forms a user can choose
  (`NullableForms` in `Cases/Scenarios/NullableTest.NullableForms.cs`; a case declares them with `NullableForms = true`
  and the fields each form writes, see [Cases and adapters](#cases-and-adapters)), each its
  own method prefix and its own bars in the charts (`FORMS` in `reports/readme.py`, with the charts' footnote):
  `NinoNullable` (the model declares `NinoNullable<T>` instead of `T?`: its memory, always clean, written as it is,
  so every value and array is one copy; two `T` a value, the bytes of the `T?` array only for `long` and `int`), `MemoryPackUnsafe` (MemoryPack given `T?` as it is, which copies the uninitialized padding:
  fast, not safe) and `MemoryPackConverted` (the model's `T?` converted to `SafeNullable<T>` and back inside the timed
  region: what MemoryPack's safe form costs a model that holds `T?`). The plain `MemoryPack` rows stay
  `SafeNullable<T>` data the model already holds. Nino's `T?` is always safe; the release's summary of libraries leaves
  the forms out. For `RawNullable` the forms are structs: `RawNullableNino` (its members `NinoNullable<T>`, so the
  struct is raw and Nino writes it, and an array of it, as memory, where the `T?` members of `RawNullable` are each a
  presence byte and a value), `RawNullableMemoryPack` (SafeNullable members) and, as MemoryPack's unsafe form,
  `RawNullable` as it is (copied with the padding of each `T?`). The `ManagedStruct` cases and the references
  (`NullableObject`, `NullableObjects`, `NullableStrings`) have no other form: `NinoNullable<T>` and `SafeNullable<T>`
  take an unmanaged `T`, and MemoryPack's `ManagedStruct?` is already member by member.

### Google.Protobuf and System.Text.Json

The two serializers most .NET services use by default join these classes: Google.Protobuf in every declared case
protobuf-net runs, but for `BclTypesTest`'s (types of .NET alone, which no other platform's benchmark has);
System.Text.Json in every case of `SimpleTest`, `PolymorphicTest`, `NullableTest` and `WorkloadTest` and in
`CollectionsTest`'s nullable collections:

- Google.Protobuf 3 writes and reads its own generated messages, as its users do, compiled at build time by the
  protoc of Grpc.Tools: `Workloads/workloads.proto` for the workloads, `Fixtures/cases.proto` for the other cases. Each
  file is what protobuf-net's contracts of the models generate (`RuntimeTypeModel.GetSchema`, proto3; `ProtoFile` in
  `Formats/ProtobufModel.cs`), so both libraries write the same messages, and Google.Protobuf's data is parsed from
  protobuf-net's bytes of the same values outside the timed region. Go's, Rust's and TypeScript's Protocol Buffers
  libraries read the same files and bytes.
- A case names its message (`Proto`). A model's or a contract's own name is its message (`SimpleClass`,
  `NullableLongList` of `Formats/CaseFormats.cs`); any other name is given to a value that is no message by itself, an
  array, a collection, a map or a string, which protobuf-net writes as field 1 of a message (`SimpleClassList`,
  `IntMap`, `Text`; `TopLevelMessage<T>`). A `HashSet<int>`, a `Queue<int>` and an `int[]` are the same message, so
  their cases share its name (`IntList`). After naming a new message, add it empty (`message IntList {` and `}`) to
  `Fixtures/cases.proto`, or the generated methods do not build; after that, and after changing a model, build and run
  `dotnet bin/Release/net11.0/Nino.Benchmark.dll --write-proto` in `runtimes/csharp/benchmarks/Nino.Benchmark`, which
  writes the files. The program checks for stale ones before verification or benchmarking. A list inside a pair or a
  tuple is a repeated field in protobuf-net's bytes and an undefined message in its schema (`List_Int32`): `ProtoFile`
  writes the field, for `int`s so far.
- The workload models carry `CompatibilityLevel.Level300` (`DateTime` as `google.protobuf.Timestamp`, `decimal` and
  `Guid` as strings), and so do the nullable data's (see [Nullable values](#nullable-values)); the others keep
  protobuf-net's default, so `cases.proto` imports protobuf-net's `bcl.proto` (`Fixtures/protobuf-net/`, for
  `bcl.DateTime` and `bcl.Guid`). Subtypes are a `oneof` per level of the hierarchy, as protobuf-net's `[ProtoInclude]`
  nests them.
- Google.Protobuf writes with `message.WriteTo(IBufferWriter<byte>)` into a reused `ArrayBufferWriter<byte>`
  (`ToByteArray()`, a new `byte[]`, in `FixedSizeTest`) and reads with `Parser.ParseFrom(ReadOnlySpan<byte>)`;
  `--verify` reads its result back through protobuf-net into the model (`ProtobufModel.ReadBack` selects the named
  contract and unwraps `IProtoWrapper.Content`) and compares it with Nino's. protobuf-net reads the subtype's field
  before the base's, and Google.Protobuf writes fields in the order of their numbers: a workload type numbers its
  subtypes from 1 and its own members from 20 (a `oneof` before the base's fields), and the read-back moves every
  `oneof` field first for the other models, which number their subtypes after their members.
- System.Text.Json writes UTF-8 through its source generator (`WorkloadJson` and `CaseJson`, `IncludeFields`, subtypes
  by `[JsonDerivedType]`), with `JsonSerializer.Serialize(Utf8JsonWriter, value, JsonTypeInfo<T>)` into a reused
  `Utf8JsonWriter` (`SkipValidation`, as the serializer's own writers) over an `ArrayBufferWriter<byte>`, and reads with
  `JsonSerializer.Deserialize(ReadOnlySpan<byte>, JsonTypeInfo<T>)`: the same model types as the others. The
  workloads that share objects go through a second context with `ReferenceHandler.Preserve` (`WorkloadReferenceJson`).
  BenchGen writes these JSON contexts and the list of protobuf contracts from the cases' `Json`, `JsonContext` and
  `Proto` properties, including the types of any previous versions.

In `WorkloadTest`, unlike the other classes, a library that lacks a feature a workload needs is measured with its
usual workaround rather than left out (the owner's choice: the workloads are what applications send, whatever the
library): MessagePack and protobuf write a copy of a shared object for each reference (read back as equal copies);
the libraries that cannot read into an existing object read a new one (MemoryPack overwrites, Nino reads in place).

### LuminPack

[LuminPack](https://github.com/TheLight-233/LuminPack) 2.0.0-rc.2 (MIT; the `LuminPack` package on nuget.org, which brings
its source generator, its IDE fixes and its IL rewriting tool; #304, #379) is a source-generated binary serializer derived
from MemoryPack. It joins every class that declares its cases through one adapter, `Adapters/LuminPackAdapter.cs`: its
fastest documented calls, `LuminPackSerializer.Serialize(in value, LuminBufferWriter)` into a reused writer
(`ResetForReuse` per operation) and `LuminPackSerializer.Deserialize(ReadOnlySpan<byte>, ref value)` from null, a new
object as the others read (and `LuminPackSerializer.Serialize(value)`, a new `byte[]`, in `FixedSizeTest`). The models
carry `[LuminPackable]` beside `[MemoryPackable]` (`[LuminPackOption(GeneratorType = GeneratorType.Version)]` with
`[LuminPackOrder]` where MemoryPack is version tolerant, and `TrackReferences = true` in it too where MemoryPack tracks
references)
and `[LuminPackUnion]` with MemoryPack's tags on each union base; the models MemoryPack reads in its own form (its
`SafeNullable<T>` copies) do not, so LuminPack reads the model itself, as Nino does. The models of another assembly
(`OtherAssemblyTest`) do not either: `[assembly: LuminPackable(typeof(T))]` beside their cases declares them,
LuminPack's way for the types of a referenced library.

- Writers: `Harness/LuminPackBuffers.cs` rents each class's writer from LuminPack's pool and grows it to 1 MiB up
  front, as the other libraries' writers are sized, and writes the bytes the deserialize cases read through one. Each
  write starts an independent session with `ResetForReuse`: from 2.0 a writer keeps its reference and version-tolerant
  schema tables across `ResetCore`, and a record written after another refers to the earlier one's entries and does not
  read back alone (`--verify` caught it: `TolerantClass`, `ProfileCache`, `IdleSave`, `WorldRegion` and `CardBattleLog`
  wrote fewer bytes than their payload, and those bytes threw "Unknown version-tolerant schema ordinal" or "Object is not
  found in this reference id"). LuminPack 1.1.9 wrote a list of polymorphic elements past the end of a writer that had
  to grow (its pooled writers start at 32 KiB): `PolymorphicTest`'s class of 1,000 elements corrupted the native heap.
- Build: the v4 build runs LuminPack's generator with the package's defaults: generation follows the calls and the
  declared models (2.0 ignores 1.1.9's `LuminPackGenerationMode`), its calls are bound through interceptors
  (`LuminPackUseInterceptors`) and rewritten in the IL after compilation (`LuminPackUseIlRewriting`), and its reads
  check their input (`[LuminPackOption(UntrustedData = true)]`, its default), as Nino's do. The v3 builds reference
  LuminPack for the models' attributes and drop its generator, interceptors and IL rewriting (`Directory.Build.props`).
- Bytes: LuminPack 1.1.9 copied unmanaged values as they are in memory, padding and absent `T?` values included, so one
  value could give different bytes: its bytes were not canonical, as MemoryPack's `T?` ones are not. It has no other
  form of a nullable value, so the nullable cases time its `T?`.

`--verify` reads every case back equal to Nino's: 2.0.0-rc.2 runs all 28 cases 1.1.9 could not (generator errors, a
crash reading a `BitArray`, generic bases over tuples it threw on, 13 cases it read back wrong). A case a later version
breaks on is declared on the case with `Broken = "LuminPack <kind>: <reason>"` (#356, which tracks reporting them
upstream; retry each on an upgrade): `bench-cases.json` lists them, and the charts and tables show its bar or cell of
such a case as error with the reason (`reports/readme.py`, #368).

The scenario classes include LuminPack for fresh pooled-model reads, the untrusted workload with
LuminPack's default settings, external buffers and scattered collections. Pool return and recall
measure Nino's pool. The tracked graph case requires shared reference identities to survive a
round trip.

## Member by Member

`members/` takes `SimpleClass` apart: each member type (`int`/`Guid`/`DateTime` header, UTF-16 and UTF-8 strings,
`int[]`, `List<DateTime>`, both dictionaries) is its own type, plus struct and `Vector4` arrays, built once against
Nino 3.3.13 and once against this repository. When a case of the full run is slower, this shows which member is.

```sh
runtimes/csharp/benchmarks/members/run.sh                     # v3, v4, v3 again, in-process; a few minutes
FILTER='*DMap*' runtimes/csharp/benchmarks/members/run.sh     # only some cases
FILTER='*DStr*' DISASM=1 runtimes/csharp/benchmarks/members/run.sh   # also the JIT's code for x64 and arm64
```

## Machine Code for x64 and ARM64

A slower case is found in the JIT's Tier1 code, and it has to be read for **both x64 and ARM64**: what costs one
instruction on x64 (`cmp dword ptr [mem], 128`, `inc dword ptr [mem]`) is a load, an operation and a store on ARM64,
so a value kept in memory instead of a register (a `Reader`/`Writer` whose address reaches a call that is not
inlined, a `ref` local, a struct with too many live fields) costs more there.

On a Mac with Apple silicon, `rosetta.sh` installs Microsoft's x64 .NET 11 runtime in `~/.dotnet-x64` and prints the path
of its `dotnet`. Rosetta runs it, so the listing is what the x64 JIT really compiles, dynamic PGO included:

```sh
X64=$(runtimes/csharp/benchmarks/asm/rosetta.sh)                  # once before: softwareupdate --install-rosetta
ROSETTA_ADVERTISE_AVX=1 DOTNET_JitDisasm='Nino*:* NinoGen*:*' DOTNET_JitStdOutFile=out.asm "$X64" exec <app>.dll
```

`ROSETTA_ADVERTISE_AVX=1` lets the process see AVX2; without it, it has SSE4.2. There is no AVX-512, and the timings say
nothing about an x64 machine.

`cross-jit.sh` installs the JIT for the other architecture (arm64 on an x64 machine, x64 on Apple silicon) from
Microsoft's crossgen2 package into the .NET 11 runtime. With it every method is compiled for both, so one machine
shows both listings:

```sh
JIT=$(runtimes/csharp/benchmarks/asm/cross-jit.sh)
DOTNET_AltJit='*' DOTNET_AltJitName=$JIT DOTNET_JitDisasm='Nino*' dotnet <app>.dll > out.txt   # stdout, not
python3 runtimes/csharp/benchmarks/members/split-asm.py out.txt asm      # DOTNET_JitStdOutFile; writes asm-x64.txt, asm-arm64.txt
```

`DISASM=1` on `members/run.sh` does this for the member cases. The cross JIT's code is never run, and the timings of
a run with it are meaningless. Its ARM64 code is the generic Unix ABI; Apple's differs only in calls with stack
arguments.

### What a change did to the code: `asm.py`

`asm.py` compares the Tier1 code of every Nino case, and of the generated formatters and Nino.Core methods they
call, between two commits, in about two minutes (BenchmarkDotNet needs half an hour and moves by 15% between runs on
a shared machine; the JIT's code barely moves):

```sh
python3 runtimes/csharp/benchmarks/asm/asm.py compare v4.0.0-rc.6             # that tag against the working tree
python3 runtimes/csharp/benchmarks/asm/asm.py dump --ref main base.json       # or one side at a time,
python3 runtimes/csharp/benchmarks/asm/asm.py dump --asm head.asm head.json   # keeping the listing,
python3 runtimes/csharp/benchmarks/asm/asm.py diff base.json head.json        # and compared
```

It runs `Nino.Benchmark` of each side with the startup hook in `asm/jitwarm/`, which calls every case until it is compiled
at Tier1 (the code BenchmarkDotNet times: everything a top-level call reaches is inlined into the case), and lists
the methods whose code grew by more than 15% and 64 bytes or that access the stack more often (a reader, a writer or
a cursor left in memory), with the calls each makes that it did not make before. What the JIT inlines also depends on
profile data gathered while the process runs, so each side runs three times and keeps each method's leanest code; a
method listed alone, in code the change does not reach, is that variation (dump again). Run both sides on one machine; set
`DOTNET_EnableAVX512=0` for the code of a machine without AVX-512 (.NET 10 ignores `DOTNET_EnableAVX512F`), and
`DOTNET_EnableAVX2=0` for SSSE3-only code. It shows x64 (or whatever the machine is); the
cross JIT above shows ARM64.

Why a helper stayed a call: `--inline` (on `dump` and `compare`) also records the inlines the JIT gave up, with its
own reason, from the runtime's `MethodJitInliningFailed` events (an `EventListener` in the startup hook,
`NINO_JIT_INLINE`): `dump` writes them next to its JSON (`head.json` -> `head.inline.json`: per root, `inlinee |
reason` and how often), and `diff` and `compare` list the failures head has and base has not (callees marked
`NoInlining` left out: those show as new calls). `DOTNET_TieredCompilation=0` in the environment gives the FullOpts
code and failures (what NativeAOT and the first calls compile; one call per case, about a minute) instead of Tier1.
What each reason asks for: `optimize`'s references/jit.md, "Inlining budget".

```sh
python3 runtimes/csharp/benchmarks/asm/asm.py compare --inline origin/main
DOTNET_TieredCompilation=0 python3 runtimes/csharp/benchmarks/asm/asm.py dump --inline --runs 1 fullopts.json
```

Where a box is: `dump --boxes` lists, per method, every value type the listings box, and exits with 1 when there is
one (Nino boxes nothing on a read or write path: `optimize`, "Never box"). The JIT calls a helper for a `T?`
(`CORINFO_HELP_BOX_NULLABLE`) but expands any other box inline, as an allocation (`CORINFO_HELP_NEWSFAST`) of the value
type's method table, which in a listing looks like any `new` of a class: the startup hook names the type behind each
address in the process (`NINO_JIT_BOXES`; x64 only). With `DOTNET_TieredCompilation=0` it checks the FullOpts code,
where a field a branch tests is not folded yet: a box there may sit on a branch never taken.

```sh
python3 runtimes/csharp/benchmarks/asm/asm.py dump --boxes --runs 1 tier1.json
DOTNET_TieredCompilation=0 python3 runtimes/csharp/benchmarks/asm/asm.py dump --boxes --runs 1 fullopts.json
```

## Runtimes outside .NET

Each runtime is benchmarked with its language's standard tool on this suite's cases (`--write-data`, above), against
Protocol Buffers (on the messages of `cases.proto` and `workloads.proto`, read from protobuf-net's bytes) and
MessagePack, plus each language's usual serializers. The code nino-gen generates reads each case's Nino bytes and
must write them back exactly, and every other serializer is checked to read back the value it wrote
before it is timed. `report.yml`'s `runtimes` job runs each as below on one x64 runner and on one Arm64 runner, and
`runtimes_report.py` turns its output into the release's sections: a row per case and operation, a column per
serializer (Nino first), and the encoded sizes. Local numbers are for comparing changes back to back on one machine; never publish them.
`NINO_BENCH_QUICK=1` shortens each (Go 100 ms per benchmark, Rust 100 ms of warm-up and 300 ms measured with 10
samples, tinybench 100 ms per task with 25 ms of warm-up): runtimes.yml's `benchmark` job runs them so for a pull
request labeled `benchmark` that changes the runtime, its section in the job's summary, a trend only.

### TypeScript

`runtimes/typescript/bench/` times this suite's cases in the TypeScript nino-gen generates against Protocol Buffers
(protobuf-es), MessagePack (msgpackr) and `JSON`, in Node and in headless Chromium (Playwright), with
[tinybench](https://github.com/tinylibs/tinybench) (warm-up, then samples for a set time; the mean, its relative margin
of error, p75/p99 and passes per second):

```sh
runtimes/typescript/bench/run.sh                  # every case
runtimes/typescript/bench/run.sh 'Simple*|Players'  # these cases (NINO_BENCH_CASES too; * for any run)
NINO_BENCH_TIME=300 runtimes/typescript/bench/run.sh Players   # 300 ms per task instead of 1,000
```

`generate.sh` writes the cases' bytes (`--write-data`) to `bench/out/data`, their types and codecs
(`nino-gen --lang ts` on `Nino.Benchmark.Schema` with `roots.txt`) to `bench/gen/model.ts`, and the messages of the
suite's `.proto` files (buf and protoc-gen-es, no protoc) to `bench/gen/pb`, all ignored. `bench.ts` finds each case's
codec by its .NET type (`ninoCodecOf`), so a case declared here needs no TypeScript edit. A case runs when the
generated code writes .NET's bytes back exactly: TypeScript reads a `DateTime` as a `Date` (to the millisecond, without
its kind), so the cases holding one (`SimpleTest`'s, `NullableTest`'s structs, `TolerantClass`) are left out with the
reason, as are objects holding a .NET type it has no form of. A task is one pass over the case's value. Nino has a
third task, `serializeInto`: the value written with `serializeInto` into one `NinoWriter` reset before each pass, as an
application that sends each value before the next one does; it allocates no `ArrayBuffer` once the writer is large
enough, where `serialize` takes a new 64 KiB (or larger) buffer as its results fill the last one.

Inputs rotate: each case's value is made in up to 64 variants (the first is .NET's; the others rotate the letters of
every string, Map key and Set member, so shapes, lengths and encodings stay the same; fewer for a large value, 16 MiB
of Nino's bytes in all), every serializer gets them ready before the timing, and each pass of every task takes the
next variant in turn. Repeating one input lets V8 reuse work: a repeated JSON text parses along the hidden-class
transitions and internalized keys of the previous parse (a Lookup-like text took 0.21 ms a parse repeated, 7.8 to 8.4
ms with 200 different texts in turn), which made `JSON.parse` look several times faster than it is. The sizes are a
variant's mean. Protocol Buffers reads protobuf-net's bytes into its message once and rotates that message's text the
same way. MessagePack (standard maps, no msgpackr records) gets the values Nino read, as they are (classes and `Map`s
as maps, sets and typed arrays as arrays, `bigint`s as 64-bit integers, read back as `bigint`); JSON gets them as
plain JSON (64-bit integers as strings, maps as objects); each must read back the same plain data (a NaN, which JSON
writes as null, leaves JSON out of the case). Neither is converted back to `bigint`, `Map` or a class, so they do less
work than Nino, and neither carries the type of a polymorphic value, which Nino and protobuf (a `oneof`) do. The
bench's dependencies are in its own `package.json` and lockfile (`npm ci`, which run.sh does). It needs the .NET SDK,
Node 22.18+ (which runs TypeScript directly) and, for the Chromium run, Playwright with Chromium; the browser gets the
bench bundled by esbuild. The release's section is the Node run (`NINO_BENCH_JSON`); runtimes.yml runs every case for
a millisecond per task on each push that changes a runtime.

### Go

`runtimes/go/bench` (a module of its own: the runtime's has no dependencies) uses `testing.B` (`b.Loop`,
`ReportAllocs`, `SetBytes`, and the encoded size as the `wire-B` metric), summarized by benchstat:

```sh
cd runtimes/go/bench
go test -run='^$' -bench=. -benchmem -count=6 . | tee bench.txt
go run golang.org/x/perf/cmd/benchstat@latest bench.txt
go test -run='^$' -bench='/^strings' -benchmem -count=6 .   # one case: Benchmark{Serialize,Deserialize}/<case>/<serializer>
```

The cases are this suite's, on the bytes `--write-data` writes (`./generate.sh --data` first; runtimes/go/README.md,
"Benchmarks"): every case nino-gen can write Go for, read with the generated code and written back to the same bytes.
The serializers, one adapter each (`adapter_*.go`): the generated code (`Nino`), the struct tags (`NinoTags`),
Protocol Buffers (google.golang.org/protobuf on `benchpb/`, generated from `cases.proto` and `workloads.proto` by
`generate.sh --proto`, parsed from protobuf-net's bytes; `MarshalAppend` into a reused buffer), MessagePack
(vmihailenco/msgpack, one reused encoder), encoding/json and gob; a serializer that does not read a case back is
skipped for it with the reason. `TestCases` checks each and logs the sizes. The release job runs six counts of 300 ms
and `benchstat -format csv`; a pull request labeled `benchmark` the quick cases at 100 ms.

### Rust

`runtimes/rust/bench` uses criterion: a group per case, `serialize/<serializer>` and `deserialize/<serializer>` in
it, `black_box` on every input and output:

```sh
cd runtimes/rust
bench/generate.sh --data
cargo bench -p nino-bench --bench compare                                  # every case
NINO_BENCH_CASES='Simple*|Players' cargo bench -p nino-bench --bench compare  # some cases (names, * for any run)
```

The cases are this suite's, on the bytes `--write-data` writes (runtimes/rust/README.md, "Benchmarks"): every case
nino-gen can write Rust for (`bench/src/model.rs`, `--serde`), read with the generated code and written back to the
same bytes, then timed with the generated code (`nino`), Protocol Buffers (prost on the messages `build.rs` compiles
from `cases.proto` and `workloads.proto` with protox, parsed from protobuf-net's bytes), MessagePack (rmp-serde),
bincode, postcard and serde_json on the generated types; a serializer whose read-back writes other Nino bytes is
left out of the case with the reason. It prints each case's encoded sizes; the release job (300 ms warm-up, 1 s
measured) keeps that output and criterion's estimates (`target/criterion/**/new/estimates.json`) for the section,
and runtimes.yml runs each benchmark once (`cargo test --bench compare`).
