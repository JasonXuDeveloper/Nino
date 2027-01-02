# Tests: file map

> Read when: adding or changing a test, or finding where a feature, a platform or hostile input is tested.

The .NET test projects (MSTest), the trimmed / NativeAOT program, the runtime-internals program and the fuzzer. The
runtimes outside .NET test themselves (`runtimes/*/AGENTS.md`); the shared corpus is `tests/conformance/`. `audit-code`
audits the structure, `audit-security` the fuzzer and the hostile-input tests; the `verify` skill lists the commands.

```
Nino.Conformance/            writes and verifies the corpus every runtime reads and writes, which stays at
                             tests/conformance (tests/conformance/AGENTS.md)
Nino.UnitTests/              the main suite (net8.0, net10.0, and net11.0; netstandard2.1
                             compile-only, as Unity builds it);
                             its types are marked version tolerant; -p:NinoCoreTfm picks a Nino.Core
                             build; folders below
Nino.UnitTests.Subset/       netstandard2.1 library of types the main suite needs positional (raw, fixed-size, block
                             and deep types) or compiled with a newer C# (required members, primary constructors),
                             compiled with the Roslyn 4.3 generator
Nino.RuntimeTests/           one program (net10.0; net472, Mono's, with the netstandard2.1 builds, made where Mono is
                             installed) that CI's "Runtime internals" job runs on .NET (x64, Arm64, Arm32 under qemu,
                             Windows x64 and x86) and Mono:
                             the same bytes everywhere (through a foreign buffer writer too), and every fast path
                             through a runtime's internals taken
                             (FastPaths: a row per startup flag of CollectionViews, HashTables, ConcurrentTables,
                             SortedSetNodes, ObjectTypes, HashTrees, SortedTrees and the tuples' field mirrors
                             (TupleFields1 to 7)); BclStructs.cs: every BCL struct
                             inside a raw struct, and tuples and pairs, against CoreCLR x64's bytes both ways
                             (BclFixtures.cs and BclFixtureTypes.cs, linked from Unity's Assets/Test/Runtime, which
                             shares them; `--write-fixtures` rewrites BclFixtures.cs), structs under every StructLayout
                             form (Pack, Size, Explicit: LayoutShapes, alone, nullable, in collections and as members of a
                             [NinoType]; IL2CPP's Pack never moves a BCL struct field), and each runtime's layout of them
                             (`# layout` lines; layouts.py turns CI's into docs/layouts.md's tables); FunctionPointers.cs:
                             function pointers in raw structs, 8 bytes zero-extended from the generated registry: a
                             field reported as an IntPtr (as Mono and IL2CPP report one; every build) and declared
                             delegate* fields, directly, through an alias and captured by a primary constructor, the
                             last two reached only by generic code (net10.0 only: stock Mono 6.8 and 6.12 cannot load
                             such a struct)
Nino.AotTests/               a program over every kind of type, published trimmed and with NativeAOT (warnings are
                             errors); prints a hash of everything written to compare runs, and checks that the block
                             shuffle keeps its instruction (pshufb) under NativeAOT and that collections of another
                             assembly's types (Subset) keep their kernels
Nino.AspNetCore.Tests/       Nino.AspNetCore: MVC and Minimal API round trips, errors, allocations, unloading
Nino.Codegen.Tests/          nino-gen (net11.0, for the C# unions of Shapes.cs): the IR (ModelTests), targets and
                             command line (TargetTests), nino-gen layouts
                             (LayoutsCommandTests), the layout attribute contract, and GeneratedFilesTests: the files committed under runtimes/ are what nino-gen
                             writes (NINO_UPDATE_GENERATED=1 rewrites them); Shapes.cs: shapes the corpus lacks;
                             InspectCommandTests: nino-gen inspect over the whole corpus (valid, malicious, truncated,
                             mutated) and the text of chosen cases against Inspect/*.txt (NINO_UPDATE_GENERATED=1
                             rewrites them), with InspectTypes.cs (custom-formatter members)
Nino.Codegen.Integration.Tests/  build/Nino.Codegen.targets in real builds (BuildTests), and the generated
                             TypeScript (TypeScriptTests, harness.ts under Node), Go (GoTests) and Rust (RustTests)
                             against the bytes .NET writes for Samples.cs; GenericSamples.cs: the generic values and
                             the helpers the Go and Rust tests share
Nino.Fuzz/                   the deserializer fuzzer (README.md): the commands at its root (Program.cs: fuzz, repro,
                             list; Probes.cs: deep nesting, colliding keys; SelfTest.cs; LibFuzzerEntry.cs); Engine/
                             (mutations under a supervisor, workers, guard pages, findings), Checks/ (Invariants.cs,
                             StaleMemory.cs: freed memory left by rejected reads), Inputs/ (the root types, their
                             samples and the targets); libfuzzer/ (SharpFuzz driver, run.sh); Golden/ seeds it from
                             GoldenBytesTests; findings/ is ignored
Shared/                      RepositoryFiles.cs + .props: the repository root as assembly metadata, for tests that check
                             committed files (Nino.UnitTests, Nino.Codegen.Tests, Nino.Codegen.Integration.Tests)
```

## Nino.UnitTests/

```
Serialization/               round trips of the public API: private members, custom formatters, reference tracking,
                             streams, threads, issue regressions (IssueTests), serialization callbacks (CallbackTests:
                             order and counts on every path, with Subset's CallbackTypes.cs); GoldenBytesTests pins the
                             wire format for every Nino.Core build (and seeds the fuzzer); AllocationTests: no box
                             anywhere (writes allocate nothing, reads only the objects they return, reads into a value
                             nothing) over every shape of value; ForeignWriterTests: a buffer writer that is not Nino's
                             own, with spans exact, longer, short and over the source, and which values are written
                             into them without the scratch buffer
  Types/                     primitives, BCL types, DateTimeOffset, tuples and pairs, records, generics
  Strings/                   string encodings (StringEncodingTests) and UTF-8 on the wire (Utf8WireTests)
Collections/                 arrays, BCL and user collections, empty ones, Stack/Queue through their arrays, the
                             legacy string and object bindings in LegacyCollectionTests.cs, the rank and bounds
                             checks in ArrayRankTests.cs, the BCL storage matrix in StorageMatrixTests.cs,
                             runs every contiguous collection writes through (RunTests: every collection with every
                             element kind, free entries, the polymorphic run loop's keys and bytes, composites'
                             dispatch bit, pairs in lists and arrays taking a dictionary's paths, hostile pairs on every
                             dictionary read), the item loops over strings and pairs holding them
                             (CursorTests: every string, UTF-8, raw and block pairing, [NinoUtf8] members, sorted and
                             concurrent dictionaries, merges, hostile pairs, and hostile runs: bad lengths at any string
                             rejected before one is read, invalid UTF-8, repeated keys; tuple objects, alone and in runs,
                             against their items' own writes and reads), pairs and tuples in runs against each written
                             and read alone (CompositionTests: a base, a flat class, a string or a nullable value as
                             either item, over old values, growing at every byte, every cut, a changed value at every
                             byte; an emptied dictionary filled again), the item loops of classes
                             whose body is flat (FlatTests, with Subset's FlatTypes.cs: bytes against the generated
                             body, which runs take the loops (no element-by-element frame), subtypes, reuse, sets, runs
                             past the inline depth, hostile data; FlatTests.Bodies.cs: keyed, version-tolerant and
                             nested bodies, across versions, hostile bytes read alike by the flat and generated reads;
                             FlatTests.Blocks.cs: bools, raw structs and NinoNullable members in blocks, their checks
                             on every cut and bad flag; FlatTests.Raw.cs: raw-only classes nested as blocks in flat
                             bodies, against generated twins, reuse, every cut, subtypes and hostile headers read alike
                             both ways, and INinoFixedBody only on bodies of one size; FlatTests.SplitBodies.cs:
                             raw-only classes whose body lies in pieces, in runs, dictionaries and sets, growing at
                             every byte, with nulls, reuse, data behind the run, every cut and bad flag;
                             FlatTests.CalledParts.cs: bodies longer than one run loop has
                             locals for, whose parts are called; FlatTests.Cached.cs: runs reached through
                             CachedFormatter (another assembly's types) take the kernels and the run loop, the same
                             bytes, every cut; FlatTests.Getters.cs: every getter called once for each value written,
                             in every format, kind of type and collection (#481); Untrusted mode in
                             UntrustedModeTests), the prefetch of long top-level arrays
                             and lists of scattered objects and the
                             interceptors that route them there (PrefetchTests), the gather of collections that are not
                             one run across its chunks, SortedList and PriorityQueue read into their storage for any pair,
                             and rejected reads that leave them empty (GatherTests), members declared as an interface or
                             a wrapper of an array or a list (InterfaceCollectionTests), and BclBindingTests.cs for
                             producer/consumer, frozen, read-only, ordered, immutable and collection-view bindings
  FastPaths/                 the collection fast paths (arrays, blocks, dictionaries, linked lists, priority queues,
                             sorted collections and lists, OrderedDictionary, the immutable builders, every collection
                             of nodes, trees or segments written from them and read into them with every kind of
                             element: NodeCollectionFastPathTests;
                             CollectionFastPathFixtures), the HashTables fill and the
                             entries of sets and dictionaries as blocks, hostile ones among them (EntryBlockTests)
Layout/                      raw structs, padding, the portable (canonical) layout, BCL structs inside raw structs
                             (BclStructLayoutTests: CoreCLR's auto layout of tuples, DateTimeOffset), block structs
                             (BlockStructTests: their kernels too, runs of every length between inaccessible pages),
                             composites that compose their kind from raw and block items (CompositeBlockTests: tuples,
                             pairs, generic structs, with Subset's GenericBlock types), fixed-size types and the
                             composites and arrays of classes written at their exact size (FixedSizeTests: tuples,
                             pairs, generic structs and tuple objects of fixed items, arrays with and without a null,
                             a buffer with just the room and one byte less, a member that throws), the unmanaged
                             constraint, top-level fast paths, NinoUnsafe's block copies at every 4 KB distance
                             (BlockCopyTests)
Polymorphism/                inheritance, dispatch (DispatchTests; DispatchTests.Runs.cs: runs through a base's type
                             table and bodies a run loop calls, against each value written alone, the buffer growing at
                             every byte, free entries anywhere, slots replaced once their type was found, more types
                             than one hash keeps apart; refills through that table into objects of the right type and
                             of others, from cut data and unknown ids), the registry, generic polymorphic bases,
                             cross-assembly subtypes, C# union cases and their wire type ids (.NET 11),
                             what attributes on interface members do and explicit implementations of them
                             (InterfaceMemberAttributeTests)
Versioning/                  version-tolerant and keyed types read across versions
Reuse/                       reuse deserialization (ref overloads), [NinoFactory], pools, recycling ownership, null targets
Registration/                [NinoFormatter] registrations and lazy registration by type id; collections of another
                             assembly's types, whatever the process used first (ForeignElementTests: every collection
                             over CachedFormatter against itself over the element's own formatter)
Security/                    hostile input: StrictReadTests, HashFloodingTests, UntrustedModeTests, UntrustedInputTests,
                             ValueCheckLayoutTests (Untrusted mode's value checks over random struct layouts, scalar and
                             vector, against the types' own constructors), SettingsTests (limits frozen on first use,
                             each case in its own load context)
  Nesting/                   DeepNesting, BoundedNesting, SelfNestingCollection, WriteDepth
Generator/                   the generator, the analyzer and the code fixes: incremental caching
                             (IncrementalGeneratorTests), the runtimes/csharp/tools/CodeGen output checks (*FormattersGenerationTests)
  Analyzer/                  AnalyzerTests (every rule; the AnalyzerReleases files), a partial file per group of rules
                             (Types, Construction, Members, Utf8, InterfaceMembers, Vectors, Features, Pooling,
                             Registrations, RepeatedFields, HashKeys: against this runtime's hash codes of the structs
                             in KeyShapes.cs, Unions: C# 15, net11.0); the callbacks' rules and fixes
                             (CallbackAnalyzerTests: NINO038-NINO044)
  CodeFixes/                 CodeFixTests, a partial file per group of fixes (Types, Members, Annotations, Utf8,
                             InterfaceMembers, WeakTolerance, Features, Pooling)
  LayoutBaseline/            the layout baseline: LayoutRulesTests (its rules and TOML on the shared sources, linked),
                             LayoutAnalyzerTests (NINO034-NINO037, their fixes and the refactoring),
                             LayoutBaselineTests, LayoutMatchesParityTests (LayoutEmitter.Matches against Emit)
  GeneratedCode/             what the emitted code does: regions only patched (PatchOnlyRegionTests), formatters that
                             keep the read context (ReadContextParityTests), whole-payload calls, outlined bodies and
                             their interceptors (TopLevelInlineTests),
                             receiver aliases (ReceiverAliasTests), windows that hold raw and variable members, and
                             a class's header with them, at every buffer capacity (WriteWindowTests), no method
                             of the compiler's before a marked one with an `in` parameter (InterfaceBridgeTests),
                             and raw formatters that write and read an item themselves (RawFormatterTests)
Corner/                      corner cases grouped into Api/, Layout/, Modeling/, and ObjectGraphs/;
                             CornerCompiler builds in-memory fixtures, and Modeling/ShapeMatrixTests.cs
                             generates, compiles and round-trips type hierarchies
Platforms/                   Unity (UnityTypesTests against the UnityEngine stub, UnityMock/; UnityPackageDllTests: the
                             Unity package's committed DLLs have the public API of their sources), HybridCLR hot-update
                             assemblies, IL2CPP's split generic struct layouts (Il2CppSplitLayoutTests: the refusal
                             rule, the generator's SplitLayouts, NinoLayoutOffsets against reflection), the NinoKernels hook, ET framework collection shapes
Infrastructure/              shared helpers: Rt (round trips, FromHex/ToHex, OnSmallStack), GuardedMemory (bytes placed
                             right before or after an inaccessible page, so a read past them crashes), SharedTypes,
                             TestCompilation, TestReferences (the analyzer tests' references, created once),
                             MSTestSettings (classes run in parallel)
Nino.UnitTests.csproj        targets, references (Nino.Core, Immutable, UnityTypes, the
                             generator's Roslyn 4.3 build, runtimes/csharp/tools/CodeGen templates)
```

## Rules for these files

- A test never reads a field `Pack` or `[FieldOffset]` may leave unaligned through reflection (`FieldInfo.GetValue`):
  CoreCLR on Arm64 and Arm32 dies with SIGBUS there. It writes what it read again and compares the bytes
  (`platforms`, references/layouts.md).
- A hostile-input check asserts the exact exception type (`Assert.ThrowsExactly<NinoDataException>`); the caller's
  mistakes and the write side throw `InvalidOperationException`.
- A test never asserts that a frame is on a stack: CI also runs the suite in Release with
  `DOTNET_TieredCompilation=0`, where the JIT may inline it. It asserts that a frame is missing, or calls the hook
  itself (`FlatTests.Raw.cs`, `ReadRun`).
- A new way to declare a type adds a dimension to `Corner/Modeling/ShapeMatrixTests.cs`; a new path through a runtime's
  internals adds a case with known contents and a `FastPaths` row to `Nino.RuntimeTests`.
- Test classes run side by side, the methods of one class in sequence (`Infrastructure/MSTestSettings.cs`). A test
  that changes or measures process-wide state (`NinoKernels`, the shared pools, the whole heap, unloading) is
  `[DoNotParallelize]` (it then runs alone, after the others); counters shared by the methods of one class need
  nothing. Split a slow data-driven test over classes, as `ShapeMatrixTests` puts two rows in each, so its rows
  share out over the cores.
- A type of the main suite is `[NinoType(format: NinoFormat.VersionTolerant)]` (keyed where a test needs it); a test
  that needs a positional type (raw, fixed size, block) puts it in `Nino.UnitTests.Subset`.
- A struct a test puts into a set or uses as a key more than 100 times starts with a field of at least 4 bytes or has a
  `GetHashCode` of its own: .NET 8 hashes a struct with gaps by its first field alone, in whole ints, so 1,000 different
  `RawPadded` (its first field is a `byte`) have one hash code (.NET 10: 256) and `MaxHashCollisions` rejects the set.
  It shows only in the net8.0 run (#638).
- A test of the main suite compiles for netstandard2.1 too: an API that is not there (`BitOperations`) needs an `#if` or
  a helper. A run with `-f net10.0` or `-f net8.0` does not show it; the solution build and
  `dotnet build runtimes/csharp/tests/Nino.UnitTests -f netstandard2.1` do.
- Committed generated files are checked, never edited by hand: `GeneratedFilesTests` (runtimes/), the
  `*FormattersGenerationTests` (Nino.Core's `.g.cs`).
- Give a `[DataRow]` or `[DynamicData]` row only strings, numbers and enums; look a `Type` up by its name in the test.
  Why: MSTest cannot carry a row with a `Type` to the test host, so `--list-tests` shows the method once while the run
  counts every row, and ci.yml's shards compare the two numbers: all ten unit jobs of #650 went red with no test failed
  ("ran 1946 tests, its filter lists 1942"). Locally, count the lines of `--list-tests` against the run's total.
- The net8.0 run's analyzer and code fix tests read `Microsoft.NETCore.App.Ref` 8.0.0 from `$TMPDIR/test-packages` and
  fetch it from nuget.org when it is not there; the net10.0 run needs no package. macOS empties old files of that folder
  and leaves the directories. Some 200 failures with "Unable to load the service index" are this, not the change:
  where .NET cannot reach nuget.org (a sandbox's proxy), run a copy of the tree whose `runtimes/csharp/nuget.config`,
  and the `~/.nuget/NuGet/NuGet.Config` of a `HOME` of your own, name only a folder that holds the `.nupkg` (all 205
  then passed). Unpacking the package into `test-packages` alone changes nothing: the library asks the source first.
