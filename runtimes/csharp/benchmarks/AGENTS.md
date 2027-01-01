# Benchmarks: file map

> Read when: adding, changing or running a .NET benchmark, or a script that turns benchmark results into the README, docs or a release body.

BenchmarkDotNet projects and the Python and shell scripts around them. runtimes/csharp/benchmarks/README.md is the reference for
every option, class and environment variable: read it instead of guessing. The runtimes outside .NET keep their
benchmarks in `runtimes/*/bench`. `audit-code` audits the scripts, `benchmark` runs them, `audit-perf` and `optimize` use them.

```
README.md                    options of run.sh, the classes, MessagePack / protobuf-net / Google.Protobuf / JSON /
                             LuminPack (how it is called and built), member by member, machine code
                             (asm/asm.py, cross JIT), the runtimes' benchmarks
run.sh                       the published runtime benchmark: v3 3.3.13 then the full v4 suite on one machine (QUICK=1,
                             FILTER=...); writes runtimes/csharp/benchmarks/results/ (ignored)
bench-inputs.sh               the shared data, codegen and protos commands for the Go, Rust, TypeScript and Unity benchmark input scripts
Nino.Benchmark/              the BenchmarkDotNet suite: Cases/Collections, Cases/Graphs and Cases/Scenarios compare Nino
                             against MemoryPack, MessagePack and protobuf-net per class (LuminPack in every class
                             that declares its cases, Google.Protobuf in each such case that names a message of
                             Fixtures/cases.proto; System.Text.Json in SimpleTest, PolymorphicTest, NullableTest and
                             CollectionsTest's nullable collections)
                             (SimpleTest, PolymorphicTest, NullableTest, GenericPolymorphicTest, PooledTest,
                             PooledGraphTest, ReferenceTest, VersionTolerantTest, FixedSizeTest, CommonTypesTest,
                             CollectionsTest, NonGenericCollectionsTest (a class of its own: an A/B against a commit
                             without their formatters keeps CollectionsTest), OtherAssemblyTest (OtherAssembly/, a
                             project of its own, holds its models), BclTypesTest, ScatteredTest,
                             UntrustedTest, ExternalBufferTest,
                             StringsTest, RawArraysTest, AppDataTest: the other platforms' cases; Coverage*Test: .NET-only
                             values, collections, models and nullable forms), Workloads/ (WorkloadTest: 12 real-world
                             payloads, the headline numbers, also against Google.Protobuf through
                             workloads.proto, which --write-proto generates, and System.Text.Json), CpuProbe (block copies against Memmove),
                             Adapters/ (one per library or form of one: the templates runtimes/csharp/tools/BenchGen expands, not
                             compiled), <Class>.Cases.g.cs (BenchGen's output for a class with [BenchCase]s: its timed
                             methods, v4 and v3; README.md, Cases and adapters), Harness/BenchCase.cs (the attribute),
                             Harness/Verify.cs (--verify: every case reads back right), Harness/LuminPackBuffers.cs
                             (LuminPack's writers, grown up front, and its cases' bytes), Harness/NinoCoreBuild.cs (stops a process that
                             loaded another Nino.Core build than its framework's), NinoJobAttribute (job and reporting
                             config), PayloadColumn; Formats/ (v4 only): CaseFormats.cs (the protobuf-net contracts
                             of values that are no message by themselves),
                             ProtobufModel.cs (protobuf-net's model, .proto generation and read-back), BenchmarkFormats.g.cs
                             (JSON contexts and protobuf contract lists written by BenchGen);
                             Fixtures/DotNet/ holds the .NET-only reference and coverage models.
                             Fixtures/ contains shared models and payloads (NullableBenchmarkData.cs: NullableTest's
                             models and MemoryPack's SafeNullable copies). NINO_BENCH_V3=true builds the same cases and
                             data with v3 3.3.13, with conditional call sites in Cases/ or in their generated files.
                             V3/Versioned holds the project with WEAK_VERSION_TOLERANCE;
                             -p:NinoBenchLegacy for older refs
Nino.GeneratorBenchmark/     the source generator on a synthetic workload: generator time, generated size, emit,
                             analyzer, re-generation after edits; --generics adds generic slots and subtypes,
                             --calls top-level calls of Nino and of another serializer, --layouts a layout baseline
                             of every type (the analyzer's NINO034-NINO037 check), --runs the measured runs after
                             --warmup's (60 s, at least one run),
                             --no-analyzers, --json (medians, sizes, machine: report.yml's build section); its restore
                             downloads v3 3.3.13's generator and runtime (PackageDownload) for --generator/--core
Nino.Benchmark.Schema/       the models (Fixtures/, Workloads/*Models.cs) built in C# 9 with the other libraries'
                             attributes as no-op stand-ins (CompetitorAttributes.cs), for net11.0 and netstandard2.1
                             (Unity's API: the stand-ins add System.Text.Json's attributes and Random's NextInt64 /
                             NextSingle there): what nino-gen and Unity read for the other platforms' benchmarks;
                             ci.yml checks its types against Nino.Benchmark's
bench-cases.json             the case manifest BenchGen writes: every case, its libraries per build, the libraries
                             that break on it (Broken) and the quick subset (ci.yml's labeled pull-request run);
                             report.yml attaches it to a release, the reports draw broken cases as error
shards.json                  the classes and the filters of each CI shard: "report" (report.yml, x64 and Arm64) and
                             "ab" (ab-bench.yml)
compare/                     comparisons of two runs, for development (never published on their own)
  ab.py                      two github reports of the same benchmarks (base, head): head against base, MemoryPack and
                             LuminPack (when head ran it); head alone (one report): head against them (ab-bench.yml)
  compare_v3.py              v3 3.3.13 against v4 from a v3 and a v4 report (every case of the v3 build), with both MemoryPack runs (run.sh, and
                             the release body's v3 section)
asm/                         the machine code of the cases
  asm.py                     the Tier1 machine code of the cases: dump / diff / compare REF (`compare origin/main`
                             before committing a read or write path change); --inline: the inlines the JIT gave up
                             and why (OUT.inline.json), and the new ones in diff; dump --boxes: every box in the
                             listings (fails on one)
  jitwarm/                   the startup hook asm.py runs Nino.Benchmark with: calls each case until Tier1, then exits
                             once the JIT is idle (#413);
                             NINO_JIT_INLINE=FILE: the MethodJitInliningFailed events of Nino's methods;
                             NINO_JIT_BOXES=FILE: the type behind each method table the listings allocate
  loop.sh                    where a case spends its time: two commits, single methods looped in one process per side on
                             this Linux machine, alternating times and each side's methods by perf samples
  loop/                      loop.sh's host: calls one method of a built Nino.Benchmark.dll without BenchmarkDotNet
  rosetta.sh                 the x64 .NET runtime for Rosetta on an Apple silicon Mac: the real x64 JIT's code there
  cross-jit.sh               installs the JIT for the other 64-bit architecture, so DOTNET_JitDisasm prints x64 and
                             Arm64 code on one machine
members/                     member-by-member v3 against v4 (run.sh: v3, v4, v3 in process; DISASM=1 for listings):
                             shared/Parts.cs built as v3/P3.csproj (NuGet 3.3.13) and v4/P4.csproj; table.py,
                             split-asm.py; results/ ignored
reports/                     what a release publishes: the results of runners as release assets, the body's charts,
                             README and docs
  bdn.py                     the one parser of BenchmarkDotNet github reports, units and FLOOR_NS (1 ns), for every
                             script that reads one (compare/ and members/table.py import it from here); show: the time
                             format of every section's table; cpu: how tables name the machine
  report_shards.jq           derives the x64 and Arm64 release matrix from shards.json, including the x64 v3 filters
                             (also used by run.sh)
  test_report_shards.py      compares the v3 selection against the legacy sharding of --list flat (fixtures/v3-report-methods.txt)
  merge_reports.py           merges the reports of parallel jobs into one report (report.yml)
  release_assets.py          the release's benchmark assets: their names (NAMES), benchmarks-manifest.json, the release
                             (GitHub, or a directory in a dry run), fetch, has (report.yml's skip checks)
  release_body.py            publish: attaches a job's results, draws a chart per section (README's chart groups in
                             a .NET section), writes the body's benchmark part (<details> with summary, charts and
                             links) from the manifest (report.yml)
  charts.py                  the charts (README's and the release body's) as SVG (light and dark), the <picture> and
                             <details> that show them, and the overview PNG by headless Chrome (readme.py --png)
  readme.py                  writes the numbers of README.md / README.zh.md, the chart groups (GROUPS, chart_groups;
                             docs/assets, README and docs/v4-benchmarks.md, the release body's too) and the runtime
                             and build tables of docs/v4-benchmarks.md from a release's assets (--assets, --release)
                             or a joined report (--v4) and a build section (--build); OTHERS (the libraries, in the
                             charts' order), NA (those whose missing cases show n/a: LuminPack)
  generator_report.py        the build section (v3 3.3.13's source generator against the release's) from
                             Nino.GeneratorBenchmark's --json files, and its parser (readme.py)
  runtimes_report.py         the Go, Rust and TypeScript sections from each benchmark's output
  unity_report.py            the Unity section from the IL2CPP player's results (unity.yml artifacts)
  test_generator_report.py   tests of generator_report.py and readme.py --build on fixtures/generator/
  test_unity_report.py       tests of unity_report.py on fixtures/
  test_release_body.py       a dry run of report.yml's publish jobs (no network, no Chrome), the old sections, the
                             PNG crop (agents.yml runs every test_*.py)
  fixtures/                  unity-bench-<version>/ results.xml + build.txt (6000.6.9f1: the .NET suite's case names),
                             and unity-bench-empty/, for those tests;
                             generator/ v3-<roots>.json and v4-<roots>.json (the old local run's numbers)
.gitignore                   results/
```

## Rules for these files

- The asset names (reports/release_assets.py) and the formats of the assets (the merged reports, the sections of
  runtimes_report.py, unity_report.py, generator_report.py) are read by the docs site (Nino.Docs
  `scripts/sync-benchmarks.ts`), which parses the old sections' headings in the bodies of releases up to
  v4.0.0-rc.9 too: change one only together with its parser there.
- The models (`Fixtures/*.cs` and `Workloads/*Models.cs` and
  `Common.cs`) are C# 9 (but `UnionBenchmarkData.cs`: C# 15 unions behind `NET11_0_OR_GREATER && !NINO_BENCH_V3`, so
  Unity and the v3 build compile nothing of it) (block-scoped namespaces, no collection expressions or primary constructors) on
  netstandard2.1's API (Unity compiles them): the schema project builds them so (`Nino.Benchmark.Schema`), and an API
  netstandard2.1 lacks gets a stand-in in its `CompetitorAttributes.cs` behind `#if !NETCOREAPP`. They (but `TolerantClass.cs`) compile in the v3 build too: a
  class's models go in `Fixtures/`, never in its `Cases/` file, an attribute or member 3.3.13 lacks goes behind `#if NINO_BENCH_V3` (the v3 form first; another library's attribute
  needs none: the v3 builds reference its package, LuminPack's without its generator, `Directory.Build.props`), and a version-tolerant
  model goes in the v3 project that tolerates versions (`V3/Versioned`: `VersionedModels.cs`, `TolerantClass.cs`; a
  collection of one that a case reads, such as `TolerantClass[]`, named in its `CollectionTypes.cs`, since v3 writes
  overloads only for the collection types its project names). A type v3's generator cannot take goes in `Fixtures/`
  behind `#if !NINO_BENCH_V3` (CollectionsTest's `SelfTree`), so the schema project, which nino-gen reads, has it.
- Guard v4-only cases and API use with `#if !NINO_BENCH_V3`. The v3 project excludes the v4 formats and probes
  by path. After changing a shared class or model, build
  `NINO_BENCH_V3=true dotnet build -c Release` (then `--verify` on `bin/v3`) after changing them or a model. No CI job
  but report.yml builds it, so a break shows only at a release (51a7bd18's `--write-proto` did, until the rc.10
  review).
- Keep hand-written Nino call sites in the same case method, with the v3 API under `#if NINO_BENCH_V3`. Group
  v4-only benchmark methods under one `#if !NINO_BENCH_V3` region per class. Explain when v3 omits a case or needs
  a different API. Use `[BenchCase]` and BenchGen for generated classes. Keep their `.Cases.g.cs` files committed.
- Declare JSON and protobuf cases through the case properties. BenchGen writes `Formats/BenchmarkFormats.g.cs`,
  including one complete declaration per JSON context and the protobuf contracts. Verify discovers timed methods
  by reflection. It unwraps nullable forms through `ToNullable()` and protobuf contracts through `IProtoWrapper`.
- Use `[NinoJob]` for the suite job and report config. Both pooled classes omit Payload and Min/Max. UntrustedTest
  omits Payload. Probes own their separate configs.
- A script that reads BenchmarkDotNet reports does it through `reports/bdn.py` (one parser, one unit table, one floor);
  the 1 ns floor is the docs site's (`src/lib/benchmarks.ts`) too.

## Running them

How to run, A/B on runners and what may be published: the `benchmark` skill. Adding a case or a competitor, here and
on every other platform: the `benchmark-cases` skill.
