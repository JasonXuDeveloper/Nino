# Publishing benchmark results

How a release's numbers reach the release body, README, `docs/v4-benchmarks.md` and the docs site, what may be written
from them, and the v3 baseline. How to measure and judge an A/B is `benchmark`'s SKILL.md; adding a case is
`benchmark-cases`.

- Publish every result as a release asset listed in `benchmarks-manifest.json`, never as a table in the body:
  `release_body.py publish` (each publish job of report.yml, one after another) attaches the files (merged
  BenchmarkDotNet reports, the runtime, Unity and build sections, their JSON/CSV data), draws one chart per section
  (`charts.py`; a light and a dark SVG, in a `<picture>` with `prefers-color-scheme`), except the .NET x64 and Arm64
  sections, which get README's charts, one per group (`readme.chart_groups`, the same function; v3 in x64's, none in
  Arm64's; v3's section has only its summary and table, the owner's call: "v4 v3 memorypack messagepack ...
  统一比较"), each in a collapsed `<details>` inside the section with a plain summary (GitHub does not indent a
  nested block; bold summaries are the sections'), listed in the manifest entry's `charts`
  (`charts/<tag>/dotnet-<arch>-<group>.svg` and `-dark.svg`), and rewrites the body's benchmark part between its
  markers: a `<details>` per section with a one-line summary, the charts and links to the assets, about 12,000
  characters for the three .NET sections with every group and 20,000 for everything. Why: the tables grew toward GitHub's 125,000-character limit with every library and
  case (v4.0.0-rc.9: x64 and Arm64 took 34k each, the runtime sections 29k, and the 10k Unity section was dropped at
  116,977), and README, docs and the site parsed them back out of the body (#272). A body from before the manifest
  keeps an old section until the manifest has its asset.
- Reference a chart from the body by its raw URL on the release-notes branch (`charts/<tag>/<name>.svg?v=<hash>`, `<name>-dark.svg` for the dark theme),
  never by its release-download URL: GitHub serves release assets as `application/octet-stream` with
  `Content-Disposition: attachment` (the download redirect sets `response-content-type=application/octet-stream`),
  which its image proxy camo does not show, while raw.githubusercontent.com serves `image/svg+xml`. Git notes keep
  files whose paths are not commit ids, so the charts share the branch with release_notes.py's notes (the owner's
  choice: no new branch). Draw SVG, never PNG: PNGs at a
  readable 2x scale (about 1,880 x 2,220 px each) came to about 5.4 MB a release and needed Chrome, the SVGs are a
  few KB, sharp at any zoom, and a pair per chart follows the reader's theme (the owner's call). readme.py's
  `--png` (the overview chart for nuget.org, which shows no SVG) still uses headless Chrome: run it without
  `--user-data-dir` in a cloud session, with which Chromium 1243 wrote nothing and never exited.
- Dry-run the publish jobs before changing them: `python3 runtimes/csharp/benchmarks/reports/release_body.py publish --tag <tag>
  --dir <work> --release-dir <fake release dir> NAME=PATH...` for each job in report.yml's order (a directory with
  `body.md` stands in for the release), then `readme.py --assets <fake>/assets` in a copy
  of the tree; `test_release_body.py` runs the same.
- Read a joined BenchmarkDotNet summary with `grep '\| Nino'`, not `'^\| *Nino'`: with several classes it starts each
  row with a Type column.

- Chart every .NET case, in the group of its class (the owner, 2026-11-13: real workloads, basic types and structs,
  polymorphism, nullable values, collections and common types, reuse and pooling, reference tracking and version
  tolerance, others): README, docs/v4-benchmarks.md and the release body draw them with `readme.py`'s `chart_groups`
  (one function, one order: Nino v4, v3 n/a where 3.3.13 has no port, then each library that has a row), one light
  and one dark SVG per group (`docs/assets/benchmark-<group>.svg`, a few dozen KB: bars and labels carry CSS classes,
  not inline styles), each in a `<details>` with the group as its summary and a `<picture>` by
  `prefers-color-scheme`; the site groups its interactive charts the same way. Check a chart change by rendering it
  in both themes (`charts.svg` into an HTML page, Playwright's `colorScheme`) and reading the screenshots: a long
  group title runs past its column (the reuse chart's allocations moved into the bar labels for that).
- Never publish a quick, local or A/B number. README.md, docs/v4-benchmarks.md, the charts, the release notes and the
  docs site take them only from `report.yml` (x64 and Arm64 shards, the runtimes and Unity sections, job id
  `ShortRun-.NET 11.0`; `ShortRun-.NET 10.0` up to the release before the benchmarks moved to .NET 11), through the release's assets: `release_body.py` / `readme.py --assets` and the site's sync.
- After changing the job, the runtime or the target framework of `Nino.Benchmark`, time one case for real
  (`NINO_BENCH_QUICK=1 dotnet bin/Release/net11.0/Nino.Benchmark.dll --filter '*CollectionsTest.NinoDeserializeIntDictionary'`)
  and one probe config: `--verify` and `--list` (all ci.yml runs) never start BenchmarkDotNet's runner. Why: #385 moved
  the job to `CoreRuntime.CreateForNewVersion("net11.0", ...)`, whose moniker `NotRecognized` makes 0.15.8 throw
  `NotImplementedException` in its SDK check and build partitions, and `CpuProbe` kept `Core10_0`, a framework the
  project no longer built (NU1201); CI stayed green while every report.yml, ab-bench and dotnet-ab run would have
  failed. `NinoJobAttribute.OnNet11` (net11.0 under the .NET 10 moniker, with a net11.0 csproj toolchain) is the one
  place every job gets its runtime; replace it with `CoreRuntime.Core11_0` once a stable BenchmarkDotNet has it.
- Take the build-time numbers (README's Build row `v3.build`, docs/v4-benchmarks.md's `doc.build.*` tables, the site's
  build tables) only from the release's `build-x64.md` asset (the "🏗️ Build: v3 3.3.13 vs v4 (source generator)"
  section): report.yml's
  `generator` job runs this commit's `Nino.GeneratorBenchmark --json --no-analyzers` with v3 3.3.13's generator and
  core (NuGet, PackageDownload) and the tag's, at 330 and 1,100 types on one x64 runner, `generator_report.py` writes
  the section, and `publish-generator` publishes it (with the --json files) and runs `readme.py --assets` for the
  newest release. Why: they were
  typed in from one local run on a 4-core Xeon, which no release refreshed (v4's generated source at 330 types had
  grown from the published 1.31 MB to 1.53 MB by main's f36cfaff). v3 at 1,100 types takes about 8 minutes a run, so it runs 3 times (2 measured).
- Time the generator benchmark only after its warm-up (`--warmup`, 60 s by default, at least one run; `--runs` counts
  the measured runs after it), and never compare a v4 time from a run with a shorter warm-up: Roslyn runs in the
  harness's process, so a workload of seconds is timed while the JIT still tiers the compiler up and its heap grows.
  Evidence: a local `--runs 3` (median of runs 1-2) showed v4's emit at 1,100 types at 3.62 s against the published
  2.1 s (221x to 129x against v3); back to back on the same Xeon, main (9fbcf901) emitted in 4.3, 3.4, 3.3, 3.2,
  2.8, 2.1 s in runs 0-5 and 1.75-1.85 s from run 6, the published commit (1938da63) in 1.8-2.0 s from run 5: on par.
  v3's runs take minutes and settle in the first. The 0.7 MB of source added since (5.09 MB against 4.38) is the
  `[assembly: NinoTypeLayout]` metadata (1.37 MB, from bd6a732b and f76fa0e0) less the later shortening, and costs
  emit 7 % more allocation (408 MB against 382) and no time beyond the noise.
- The headline (README's ranges, the site's headline) comes from `WorkloadTest`'s 12 workloads, against
  every library it measures (the owner's choice, 2026-11-11: real-world payloads, not SimpleClass); v3 runs every case
  3.3.13 can do the job of, in its own way (the owner, 2026-11-13: "v3和v4支持的东西应该一样多"; leave a case out
  only with proof that v3 cannot do it, the missing API or the generator's code, shown to the owner): every class has
  its port (`V3/<Class>.cs`, or the v3 part of a class that declares its cases, whose summary lists what it does
  differently and what it leaves out, with the proof; the
  overview chart shows `NullableFieldsArray`, `NullableStructs` and `NullableLongs` after the polymorphic group,
  `readme.py`'s `NULLABLE_CASES` in `CHART_CASES`; PooledGraphTest's `Leaves` are the reuse chart's "Into existing
  objects · leaves" bar). Find v3's way in the decompiled 3.3.13 (`ilspycmd -p` on `nino.serialization/3.3.13/lib/net8.0/
  Nino.Core.dll` and `nino.generator/3.3.13/analyzers/dotnet/cs/Nino.Generator.dll`, whose emitters hold the
  generated code as strings) and the archived v3 docs (nino.docs `content/docs/v3`). What 3.3.13 has, and how the
  ports use it: interfaces, abstract classes and generics as `[NinoType]` (every class is written with a type id,
  a hash of its name); version tolerance only through `WEAK_VERSION_TOLERANCE`, a symbol the generated code reads,
  so it holds for a whole project and changes every type's bytes (`V3/Versioned` builds the versioned models alone);
  only appended members (a deleted member keeps its slot: ProfileV2's `AvatarUrl`); `[NinoFormerName]` keeps a type's
  id across a rename (the V2 types read the V1 types' bytes); no reference tracking (`TypeCollector.Ref` exists, no
  generated code uses it: shared objects are written as copies, as MessagePack's); no reading into an existing
  object (the generator writes `Deserialize(out T, ref Reader)` only; collections with `Clear` and `Add` get
  `Deserialize(TCollection value, ref Reader reader)`, which keeps the list and reads new elements: the v3 Leaves
  "in place" case; an array, or a `[NinoType]` object, is read new: ScatteredTest's `Into`, the workloads' in-place
  reads); no pool (`[NinoPooled]`, `ReturnToPool` and `NinoPool` are v4's: `NinoLeavesPooledElements`,
  `NinoNodePooled` and `NinoDeserializePooled` stay v4 only); no settings (`NinoSettings.Untrusted` is v4's: v3's
  UntrustedTest reads unchecked, as MemoryPack does), no `GetFixedSize`; collection overloads only for the collection
  types its project's source names (its CollectionGenerator collects every generic name, array type and tuple type:
  `V3/Versioned/CollectionTypes.cs` names `TolerantClass[]`), including `Serialize(Span<T>)` and `ICollection<T>` for
  unmanaged `T` (BclTypesTest's and ExternalBufferTest's `Memory<int>` and one-segment `ReadOnlySequence<int>` are
  written through their span, `IReadOnlyList<string>` as the `ICollection<string>` it is); reading only from a
  `ReadOnlySpan<byte>` (a `ReadOnlySequence<byte>` is copied into one span first) and building a collection only by
  constructor and `Add` (the immutable collections are read as an array and built with `CreateRange`; v3 writes no
  `ImmutableQueue` or `ImmutableStack`, so their cases write `ToArray()`). What it cannot do at all, with the proof
  in the port: anything its generator's selector rejects binds to the generic `Serialize<T>(T) where T : unmanaged`
  (CS8377) and 3.3.13 has no formatter API (its runtime exports only the attributes, `NinoTuple`, `Reader`, `Writer`
  and `TypeCollector`): BclTypesTest's `BigInteger`, `Uri`, `Version`, `StringBuilder`, `BitArray`, `CultureInfo`,
  `TimeZoneInfo` and `Lazy<string>` (a hand conversion to a string or bytes would time the conversion; protobuf-net
  sits these out too); `ILookup` (its generator writes code that does not compile, CS8377 on `IGrouping`); a list
  that holds itself (CollectionsTest's `SelfTree`: `CollectionSerializerGenerator` recurses until the compiler dies
  of a stack overflow, so the type stays in the v4 `Cases/` file); a graph with a cycle (ReferenceTest: v3
  writes every reference by value and overflows the stack). Measure v3 through these workarounds, as MessagePack and
  protobuf-net get theirs, never leave a case out for them (the owner, 2026-11-13: "跟messagepack/pb一样就行"). A v3 port
  (`runtimes/csharp/benchmarks/Nino.Benchmark/V3/<Class>.cs`) keeps the v4 class's name, method names, data and attributes and
  changes only the Nino calls (`NinoGen.Serializer` / `NinoGen.Deserializer`, `ArrayBufferWriter<byte>`), shares the
  v4 models (in `Fixtures/`; an attribute 3.3.13 lacks behind `#if NINO_BENCH_V3`), drops the MessagePack,
  protobuf-net, Google.Protobuf and JSON cases (the v3 run times Nino and MemoryPack), and joins the `"v3"` globs of the
  `shards.json` shard that runs the v4 cases (the csproj compiles `V3/*.cs`, `run.sh` runs every shard's v3 globs); report.yml leaves a `v3-<shard>/none` marker for a release built before
  the port, so older tags still get their v3 section. A change of workload, case key or method prefix changes `readme.py`'s `WORKLOADS` / `OTHERS`
  and the site's `src/lib/benchmarks.ts` and sync in the same series. Prose and markers that name the workloads land
  together with `readme.py`; until a release's report measured them, their markers read "—".
- Write every multiple a reader sees with one decimal below 10 and a whole number from 10, rounded half up from the
  unrounded ratio ("1.1×", "1.4×", "77×", "231×"; a range "1.1–1.4×", one value when both ends round alike), through
  `bdn.times` only (charts, README, docs tables, the v3 sentence, the release body's summaries, the build and Unity
  sections, compare_v3.py; the docs site's `formatRatio` the same). Why: the owner chose one precision (rc.10) after
  the charts wrote "4.1×", the tables "4.06× faster" and the site "4.06×" for the same case. Within 5 % stays "on par"
  (`bdn.on_par`), so the first ratio beyond it reads "1.1×", never "1.0×" or "1.05×". Two decimals stay only in the
  developers' A/B tools (`ab.py`, `members/table.py`), which judge changes against a noise floor of a few percent.
- Within 5 % is on par and is written so; under the 1 ns floor (`bdn.py`, `FLOOR_NS`) a time is "< 1 ns"; Nino v4
  under it against a measurable time is a lower bound, that time / 1 ns ("> 77×" in a chart, `charts.multiple`;
  "> 1.4× faster" in a table or the v3 sentence, `bdn.lower_bound`; the docs site the same), never a ratio, which
  would only reflect noise; both under it are on par; a range (`ser.range`, the v3 median) leaves such a case out,
  its ends being measured ratios; A/B comparisons (`ab.py`) keep "-". Lower-bound nothing else. Why: the owner
  asked for a multiple where the charts showed MemoryPack 1.40 ns, MessagePack 77.2 ns and protobuf-net 231 ns
  beside Nino's "< 1 ns" with none ("这种怎么没写倍数？", rc.10), and "> N×" is true since Nino took less than 1 ns.
  The docs never call Nino slower; v3 means 3.3.13.
- Publish an Allocated cell only when the row's GC counts agree with it: BenchmarkDotNet printed "-" (nothing
  allocated) beside a nonzero Gen0 for 31 of 445 rows of v4.0.0-rc.9's x64 report and 6 of its Arm64 one, different
  rows on each (`ProtobufDeserializeNew` allocates 3,544 B per call measured again), and the site showed them as 0 B.
  `merge_reports.py` writes "?" for such a cell (`unmeasured_allocation`), which the site and `readme.py` show as
  unknown; a claim of 0 B (a reuse row, "no allocation") needs a run where the GC count is zero too. Every table of the
  site's Benchmarks page names every library that wrote the same data (MemoryPack, MessagePack, protobuf-net and
  Google.Protobuf; SimpleTest, PolymorphicTest, NullableTest, the nullable collections and the workloads add
  System.Text.Json): a new benchmark class gets its case list in the site's
  `moreCases` or `extraCases`, never only the raw results table (round 130: five classes and the reuse and
  polymorphism tables showed MemoryPack alone).
