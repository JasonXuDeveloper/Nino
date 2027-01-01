---
name: benchmark
description: "How to measure Nino and what may be published - the .NET BenchmarkDotNet suite (quick mode, filters, v3 3.3.13 back to back, MemoryPack, MessagePack, protobuf-net, LuminPack), member-by-member and generator benchmarks, the Go, Rust and TypeScript benches, A/B runs on GitHub runners (ab-request.txt, dotnet-ab-request.txt, runtime-ab, dotnet-ab, ab-bench) judged per CPU against the noise floor and the release numbers report.yml writes and the docs site syncs. Use when running or reading a benchmark, deciding whether a change is faster, or touching a number in README, docs or a release. Triggers: benchmark, bench, LuminPack, BenchmarkDotNet, run.sh, QUICK=1, FILTER, A/B, AB, ab-request.txt, dotnet-ab-request.txt, runtime-ab, dotnet-ab, ab-bench.yml, report.yml, benchstat, criterion, tinybench, noise floor, floor, runner numbers, Performance trailer, Performance Report, shards.json, runner 的数字, 基准, 跑分, 跑个AB, 测一下, 测速, 性能数据, 发布数据."
metadata:
  internal: true
---

# Benchmarks

Every number that counts comes from a GitHub runner. Local runs only choose between ideas; runners decide; only
`report.yml` publishes. Where the next win is: `audit-perf`. The techniques: `optimize` (.NET, Unity) and `optimize-runtimes`. The files and options:
`runtimes/csharp/benchmarks/AGENTS.md` and runtimes/csharp/benchmarks/README.md (read it instead of guessing an option).

## What to run

- Use 64 KiB as the L1 data-cache budget when estimating a hot path's working set. Count the live input, output,
  lookup data and temporary buffers together. For hardware measurements, report the real CPU and core type, and
  compare load and store misses per operation. Cross-JIT assembly provides instruction evidence only.

| Question | Run |
|---|---|
| .NET case against competitors, locally | `QUICK=1 FILTER='*SimpleTest*' runtimes/csharp/benchmarks/run.sh` (any BenchmarkDotNet filter; quick mode stops each case at 6 to 10 iterations under 2 % error, about 30-45 min for everything; on macOS run it with Homebrew's bash, `/opt/homebrew/bin/bash runtimes/csharp/benchmarks/run.sh`: macOS's /bin/bash 3.2 has no `mapfile` and the script stops at its line 35) |
| Every case still reads back right | `TZ=UTC` and `Nino.Benchmark --verify` (Verify.cs). In a zone with daylight saving time one check may fail that has nothing to do with Nino: the data holds random local times, and System.Text.Json reads one in the hour that is skipped in spring back an hour later (`JsonDeserializeNullableObjects` on a Mac in Australia, 1 of 3,129; none in UTC, which the runners use) |
| One member's cost, v3 against v4 | `runtimes/csharp/benchmarks/members/run.sh` (`DISASM=1` for listings) |
| Did the machine code change | `python3 runtimes/csharp/benchmarks/asm/asm.py compare origin/main` (`optimize`) |
| Generator time and generated size | `runtimes/csharp/benchmarks/Nino.GeneratorBenchmark` (`audit-generator`); on runners, `generator` lines of runtime-ab (below) |
| Go | `cd runtimes/go/bench && go test -run='^$' -bench=. -benchmem -count=6 . \| tee bench.txt`, then benchstat |
| Rust | `bench/generate.sh --data`, then `cargo bench -p nino-bench --bench compare` (`NINO_BENCH_CASES='Simple*'` for some cases; and `--bench text` for transcoding, `--bench blocks` for blocks of fixed-size elements). Back to back across worktrees with the shared `CARGO_TARGET_DIR`, touch each side's `.rs` and `Cargo.toml` files before its run, or give each side its own target directory: every worktree builds the workspace's crates under the same artifact names, and cargo, finding them newer than the other side's sources, ran one binary for both sides (land/rust's first local run) |
| TypeScript | `runtimes/typescript/bench/run.sh [cases]` (Node and headless Chromium; `[cases]` names separated by `|` with `*` for any run, as `NINO_BENCH_CASES` in Rust's) |
| Unity, IL2CPP and Burst | `unity.yml` only (one license seat, `audit-ci`) |

To choose between local variants of a read or write path when BenchmarkDotNet's quick mode varies more than the
difference (±15 % on a shared 4-core machine), time the benchmark's own method in a loop in one process per build: a
console app that references each tree's built `Nino.Benchmark.dll`, takes the case's function pointer (below), warms it
past Tier1 (until `JitInfo.GetCompiledMethodCount()` has stood still for a second: after a fixed 1.5 s under Rosetta
`BclArray32` read 156 ns for 43 in each of six processes, its caller still in tier 0; and not before the count has
risen a few times: under other agents' builds it stood still because the tiering thread had not run at all, and some
rows read 20 to 50 times too long), then times 2,000,000 calls;
run the builds alternated six times (`DOTNET_gcServer=1` where the class has `[GcServer(true)]`) and compare minimum
and median. `NinoDeserializePooled` read 213-284 ns (rc.7), 250-296 (main) round after round there, where quick mode
gave overlapping ranges. Never pin it to one CPU (`taskset`): the tiering thread starves and the loop times Tier0 code
(1,000 ns instead of 250); `DOTNET_TieredCompilation=0` times code whose `static readonly` fields do not fold, not what
runners measure. Runners still decide (round 123). To read a gap against a competitor in such a probe, sample the two
libraries alternately (a batch of Nino, a batch of the other, 41 times) and take the median of the per-pair ratios:
timed one case after the other, on a machine other agents shared, GenericSealedClassTupleBase's LuminPack/Nino read
0.75 to 1.13 from round to round of one build; alternated, 0.80 to 0.90 over six rounds (#441). Call each case through
its function pointer (`MethodHandle.GetFunctionPointer()`, a `delegate* managed<object, int>`) from a method marked
`NoInlining | AggressiveOptimization`. From an ordinary method that runs more than once, the JIT learns which case a
delegate calls and inlines it into the loop, which is then timed in place of the case's own Tier1 code (`BclArray32`'s
write read 75 ns for 25 on a local M4, .NET 11): look for the call in the listing of the loop. Never through a compiled
`Expression` lambda: a compiled expression is a dynamic method, never tiered, and the JIT inlines the case into it at
FullOpts without profile data, so the probe times code BenchmarkDotNet never runs (#460: NonGenericBase serialize read
1.9 against 2.3 us base to head through the lambda, 2.1 against 2.2 through the delegate, where the Tier1 listings were
equal).

- Time each build in a process of its own, not two assembly load contexts in one process: a byte-identical A/A of
  the 64-item `BlockWaypoint` case in one process showed a 5–15% gap on several Arm64 runs, even with the warmup
  order alternated; in a process per build, four default-JIT A/B rounds at each of three offsets showed no
  repeatable SIMD regression for the scalar cursor gate (the code-generation result: `optimize/references/vectors-blocks.md#scalar-block-reads`).
- Change the loop before the code when a case of a few nanoseconds takes fewer instructions but more cycles, by an
  amount that differs from process to process: a loop that stores a field which the case loads at once times that
  store and load. `int[1]` written to an `ArrayBufferWriter<byte>` right after its `ResetWrittenCount()` (M4, .NET 11,
  #267) took 135 instructions and 19 to 34 cycles against the base's 151 and 16 to 21, with code and data at the same
  places in every process; with an `Advance(0)` between the two, 140 and 14.9 to 15.5 against 155 and 17.2 to 17.4.
- Validate before warming, warm the timing wrapper as well as the target under default tiering, and never classify
  a surprising small-case result from a short per-case warmup until a longer isolated warmup and same-binary
  controls reproduce it: the string-miss probe timed a seven-char ASCII hit at 29–44 ns after 100 ms per case, and
  near 3.7 ns on both builds after an isolated one-second warmup (Tier1 listings). The fixture that held validates
  first, warms every case path and its wrapper for two seconds, then alternates complete processes over four rounds.
- Look at the build's result before timing it: a failed build leaves the last binary where it was, and the comparison is
  then the old code with itself, called "new" (#587: an interface member missing in one struct, four cases of plausible
  ratios). Stop the script on the error (`set -o pipefail`; a `grep` behind the build hides its exit code), or check that
  the DLL is newer than the sources.
- Never read a gap off a hand-timed loop that calls one method over and over (a Stopwatch around `b.NinoX()`) until
  the same loop, run after other calls, agrees: the method can stay on its on-stack-replacement code (`Tier1-OSR` in
  `DOTNET_JitDisasmSummary`) for the whole process. LuminPack's `ActiveBuff[]` serialize measured 985 to 1,097 ns
  against LuminPack's 475 in three such probes, and 475 to 481 against 505 once the probe first wrote other arrays;
  a reflection sweep of every pair with `DOTNET_TC_CallCountingDelayMs=0` showed `Scalars` at 9.5x and
  `SkillLevels` reads at 4.8x, each within 10 % when timed alone (#305).
- Move a hand-timed loop's inputs out of generation 0 before the first sample: `GC.Collect();
  GC.WaitForPendingFinalizers();` three times after the warmup. Where little survives, the collector promotes nothing,
  so inputs allocated just before stay in generation 0 and every collection of the loop marks them again, more or
  fewer from build to build. 1,000 orders read new marked 177, 427 and 226 KB a collection in three builds, a false gap
  of up to 6 % in cycles; once collected, 119, 119 and 125 KB (#587). BenchmarkDotNet collects between its iterations;
  `asm/loop/Program.cs` does not yet.
- Where a case moves at the same instruction count, time it over many placements of its data before reading its code:
  allocate a pad of 0 to 16 KB, in steps, before the fixture is made, a process each, and compare the medians. One
  16-byte load that crosses a page (16 KB on a Mac, 4 KB on x64) costs about 30 cycles, and where it lies differs from
  build to build. IdleSave's dictionary of 100 entries took 104 or 135 cycles in byte-identical code, 7 % of the whole
  write; over 16 placements the builds were level (#587).
  The path of a build's folder moves them too, for its strings lie on the same heap: give both builds paths of one
  length. Two letters more moved source and target by 16 bytes, and five 16-byte structs were written in 17 cycles, or
  in 43 to 79 where the bytes written crossed a page (M4, one DLL in folders of eight name lengths, the same
  instructions).
  A long copy depends on where both of its ends lie: an `int[40,25]` written to an `ArrayBufferWriter<byte>` took 150 or
  215 cycles by the offset it was written at, on both builds, and read as 1.42 times the base's until the offset was
  varied too (#267, M4, .NET 8, a memmove of 4,000 bytes). So does a write of a few bytes at the start of an empty
  buffer, beside the array's own length, which `Advance` reads next: `int[1]` took 40 cycles there against the base's
  26 to 34, and 24 against 25 at offsets 8, 64 and 200, with a sixth fewer instructions (x64 code under Rosetta).
- Where one build is slower at the same instructions in every placement of its data, rebuild the harness, or compile
  other methods of the class first, before reading its code: the addresses of the code decide which random branches
  the predictor tells apart. In Go, build both sides four times, with none to three `//go:noinline` functions that
  something calls in a file whose name sorts first: each moves the code behind it by 16 bytes. Main's own write of a
  text of 200 chars took 55.6 to 63.9 ns over the four, the change blamed for 7 % of it 59.6 to 63.7 (Apple M4). In
  .NET, `EventStream` (500 random events of 8 types) wrote in 56,000 cycles, whatever the data's
  place, with one build of the harness and in 28,800 with the next, for the same builds of Nino and in 13 loading
  orders (Apple M4).
- Time a short loop from more than one calling loop and at other lengths of its data before you look in its code for a
  few percent. The same code on the same data takes one of two times, about 8 cycles a call apart, and which one depends
  on the loop that calls it and on the row's length, so one length from one caller is a single draw. `BclArray32`'s
  write (32 classes) read 1.08 of the old build from one loop, 1.00 from another and 0.99 from one unrolled 16 times as
  BenchmarkDotNet's; over 25 lengths of 4 to 128 elements it was level with it from all three, and the build before the
  fix 3 to 5 % slower. `EmptyIntArray`, the same instructions in all three builds, took 1.6 or 3.4 ns (Apple M4).
- On Arm64, compare the listings before blaming a base's run for 2 to 5 % more instructions: the loop compares method
  tables, and the JIT forms an address from its neighbour's with one `add` where they lie within 4 KB and with three
  moves where not. One more interface on each formatter moved the tables from 2,700 to 3,040 bytes apart, and
  `PolymorphicFooArray` took 71,965 instead of 69,310 instructions in the same code. x64 has one `mov` either way.
- Time a loop whose round count comes from the data in two processes: one that reads only that size, and one that
  reads 1 to 8 elements first. .NET compiles what the first calls skipped as cold (`optimize`, references/jit.md, "Give
  a loop that small collections skip"), and the two can disagree about which build is faster: the same build read a
  `HashSet<double>` of 1,000 at 1.14 and at 0.80 of main's speed, and 32 events in place at 1.16 and at 0.81 (#587).
- Time a kernel for short runs at random lengths beside the fixed ones, from a generator or a table no predictor learns
  (2^20 lengths): with a few thousand the M4 learned them, runs of 4 took 100 cycles instead of 230 to 275 and the
  variants ranked the other way round. So did 4,096 arrays of one or two 24-byte structs written in a circle: the form
  with more branches took 25 cycles against 36, and 63 against 42 where a generator chose the array. A branch on how
  many elements are left won at every fixed length and lost 20 to 30 % of a short read at random ones (#587).
- **Time reads of strings with payloads that change, with one that repeats and with equal lengths before believing a
  loss**: the predictor learns one payload read again and again, and learns less of it in a loop with more branches per
  element. 1,000 `(int, string)` into a `LinkedList` read one at a time instead of through a chunk: +19 % on one
  repeated payload, -2 % on 32 in turn, -3 % with equal lengths; the chunk that "cured" it ran 5 to 12 % more
  instructions and made `(string, string)` 5 to 13 %, a `ConcurrentQueue` 3 to 8 % and 4 elements 25 to 40 % slower.
- On a Mac that other work shares, count instead of timing: `proc_pid_rusage(getpid(), 4, buffer)` from
  `libSystem.dylib` gives the process's instructions and cycles without privileges (`ulong` 31 and 32 of the buffer).
  Sleep 2 ms before each query, which brings the counters up to date, and take the least of 8 to 10 stretches. Both
  repeated within 1 % at a load average of 10, where `asm/loop.sh` had main's own rounds up to 2.2 times apart (#587).
  Divide the cycles by the nanoseconds too, and compare only runs on the same kind of core: 4.0 to 4.4 GHz is a
  performance core of the M4, about 2.1 GHz an efficiency core, where the same 122 instructions took 40 cycles instead
  of 17. Beside another heavy job a short process ran now on the one, now on the other.
- Count Go's reads with its collector off (`debug.SetGCPercent(-1)`) and each case in a process of its own. With the
  collector on, the same machine code read in 20 % fewer to 47 % more instructions; in one process a pooled reader keeps
  what an earlier case left on it, and every small read ran 4 to 11 % more instructions after `SelfTree`. Where a set or
  a map's keys are checked, compare the least of six processes or more: the table's seed is drawn per process, and one
  build read `IntDictionary` in 27,835 to 72,050 instructions.
- Run all four suites for a polymorphic write change. Use `asm/loop.sh` with `PolymorphicTest` (wide,
  ordered, shuffled and mixed), `ScatteredTest` (HotShapes, InOrderShapes, ScatteredShapes,
  ScatteredShapeMap and ScatteredLinkedShapes at their full sizes), `GenericPolymorphicTest`
  (GenericIntBase) and `WorkloadTest` (LockstepFrames, StateSnapshot, AoiUpdate). Compare the
  generated exact-type chains and mapped bodies in both the caller and the run. In #590 the
  PolymorphicTest-only loop checks missed the regression in the two-case Shape hierarchy,
  the closed generic base and short runs inside other objects. The full runner A/B 51441125605
  exposed it. Keep the fixture size and the serialized bytes identical between builds.
- Judge ScatteredTest's million-object cases, and WorkloadTest's AoiUpdate and CardBattleLog medians in processes
  that run several classes, over at least five alternated processes per side, never over one sweep: a process lands
  in one of two modes (where the GC left the shuffled objects), so one sweep of three rounds can show a gap that is
  not there. `NinoDeserializeScatteredItemsInto` read 1.33-1.55x the base's time in three sweeps of #355's seam;
  five processes each of base, the previous head and the head then took 26-39, 30-37 and 27-38 ms, on par.

In the Unity player, time small cases without allocation: `NinoSerializer.Serialize` to a new array made the
6000.3 player's string rows bimodal (the same case 1.0x or 1.3x from run to run); `SerializeTo` a reused
`NinoArrayBufferWriter`, `GC.Collect` before each sample group and groups in the order A B B A, keeping the lower of
each pair, kept most rows within 10 % between the two runs of a group (unity.yml run 40735278928). A WebGL player times in a coroutine (`platforms`). Compare two
commits in Unity only within one CPU: each unity.yml job takes whatever runner it gets (`ProcessorType` in the
player's `results.xml`), and of two base/head pairs (runs 40818519412, 40822269653, 40838031821) none put the same
Unity version on the same CPU (AMD EPYC 7763, 9V74, 9V45), with untouched cases 13 to 34 % apart between them. Judge a
Unity change by the with/without ratio inside one run, or put both variants in one player.

Run a local A/B from worktrees nobody edits while it runs, one per side: BenchmarkDotNet builds a project of its
own (`Nino.Benchmark-Quick-1`) from the sources when each run starts, so an edit to a tree whose run is queued is
measured as that side (and a broken edit fails the run). The review of codex/nino-audit edited its review tree while
the branch's run waited behind main's; the branch side then ran from a worktree of the unedited commit.

Both .NET modes run v3 3.3.13 (NuGet, `NINO_BENCH_V3=true`) once, directly before v4, on the same machine; MemoryPack
runs in both, so its two results show how much the machine moved. Heavy runs go through
`flock -o /tmp/nino-heavy.lock`.

## Deciding on runners (A/B)

1. Request lines on the test branch `bench/ab`:
   - **Reach the commits** with `git merge -s ours --no-edit <ref>` (history only: the test branch keeps main's code,
     so its CI runs main's code; merging an experiment's code ran CI on it, and a Go test that overflowed `int` on 386
     and a Windows stack test mailed the owner a failure per push).
     Check `git merge-base --is-ancestor <sha> HEAD` for both refs after the history merges. The #353 benchmark
     baseline and candidate were built on independent branches, so merging only the candidate left the baseline
     missing from every runner checkout (44333395182).
   - **Find the run by the pushed commit, never by "the latest run on bench/ab"**: `gh api
     "repos/JasonXuDeveloper/Nino/actions/runs?head_sha=<sha>"`. A push can take minutes to start its run, so a
     script that took the newest run a minute after pushing waited on the previous, finished one and reported its
     numbers as the new A/B (#506's recheck); a second push to "retrigger" then started two runs for one request.
   - **Find the step and the method that got slower on one machine, not across an A/B's.** `.github/workflows/probe.yml`
     on `bench/ab` (set `SIDES` and `CASES`, push) builds every step of a branch on one x64 runner, times them in turn,
     samples each with perf and uploads its Tier1 listings: two jobs of 40 minutes. A line per step in dotnet-ab puts
     each on whatever CPU it draws, 27 jobs, and tells neither the method nor why. Evidence (#587): the probe showed the
     shared loop's call with a third of `LockstepFrames`' time, and that `Events` was fastest at the third of six steps,
     which the comparison of the branch's two ends could not show. Its samples come with the instructions they
     fell on (`.github/probe_hot.py` there), and `CPUS` keeps it to the models that were slower. Turn shares into time
     before comparing two sides (share times that side's ns per call): the shares of a slower write shift for every
     method. That is how `TolerantClasses` (1.08 on EPYC 7763, level on others, nothing to see in the listing) turned out
     to be 1 to 4 ns each in four layers of calls, not one place. Read the listings on a Mac first (`optimize`, Reading
     the listings).
   - **Compare a series of steps with the previous main, not only each step with its base.** Every #355 step was
     judged against the step before it, mostly on large collections, and each added a little fixed cost per collection;
     the A/B of the whole branch against main then found SimpleClass serialize 1.44-1.60, AppData Players 1.75-2.5 and
     WorkloadTest's serialize cases 1.3-1.9 on every x64 runner (run 44979508452), from collections of 1 to 3 strings
     inside the objects (a top-level `Dictionary<int, string>` of one entry +30 ns, 1.8x; 1,000 elements on par or
     faster), built up over #409, #412, #423 and #427. Time a run-path change at 1, 3, 32 and 1,000 elements and against
     the last main, and run the branch's A/B against main before its pull request, early enough to fix what it finds.
     When head's benchmark project needs packages main lacks, base is main plus head's
     `runtimes/csharp/Directory.Packages.props` in one commit (bcc00f8f: LuminPack 2.0.0-rc.2), reached as above.
   - **Time the Nino.Core build you mean.** BenchmarkDotNet's runner project (`Nino.Benchmark-<job>`) gets Nino.Core
     only through Nino.Benchmark's references, so a referenced package built for fewer frameworks than Nino.Core brings
     an older build into it: until f01a8d3c Nino.Immutable (net8.0 only) made every runner process load Nino.Core's
     net8.0 build, and every A/B and release number timed Nino without its .NET 10 paths (1,000 structs of an int, a
     long? and a double? 3.4 µs out of process, 1.2 in process; #301). `Harness/NinoCoreBuild.cs` now throws in such
     a process. A base commit before f01a8d3c needs that commit cherry-picked onto it (0ec9f5af is bbb6eba2 with
     it), or its side times net8.0. A new package Nino.Benchmark references targets every framework Nino.Core does.
   - **Runtime lines** go into `.github/ab-request.txt` and run `runtime-ab.yml`:
     `<go|go:<dir>|go#<rounds>|rust|rust:<bench>|typescript|generator|generator#<rounds>> <base sha> <head sha> [filter] [<base env> <head env>]`.
     At most 8 lines per push, 10 jobs each (the workflow measures the first 8 and warns; `[ab: new lines only]` in the
     commit message runs only the lines that push added). A push measures only the lines its parent did not have: to
     run a line again or twice, add or change a note after ` #` (`rust <base> <head> records-1000 # copy 2`). Never
     bend the filter to make lines differ: `r{4}ecords` demands the letter four times, every job of such a line matches
     no bench and fails (the first three-way prefetch round, 400 failed jobs).
   - **Generator and analyzer lines** are runtime-ab's `generator#<rounds> <base> <head> <arguments joined by commas>`
     (`generator#10 d2fa565f abe4906b 30,8,--layouts`): the head's `runtimes/csharp/benchmarks/Nino.GeneratorBenchmark` (so the head
     needs every option the line passes) loads each side's `Nino.Generator` (`--generator`) in a process per side and
     round, and each process gives the median of its warm runs: generator time, the analyzers' own time and the
     analysis wall time (`generate`, `analyzers`, `wall` in the summary, head against base). Judge the analyzer on
     Neoverse-N2 first: its floors were 0.995-1.003 for the analyzers' time and 0.999 for the wall time at n=50,
     while x64 floors of the analyzers' time reached 0.945 (EPYC 9V74, n=20) and 1.09 (9V45, n=10) on identical code
     (runs 42509534286, 42518707231). A line takes about 35 minutes for 10 jobs of 10 rounds at `30,8,--layouts`.
   - **.NET lines** go into `.github/dotnet-ab-request.txt` and run `dotnet-ab.yml`:
     `[cpu=<regex>] <base sha> <head sha> <rounds> <BenchmarkDotNet filters...>`, each line a job of its own per runner
     (with `cpu=`, up to 8 x64 slots, each measuring only on a matching CPU; the file's header). Both sides build the
     head's `runtimes/csharp/benchmarks/Nino.Benchmark`. At most 3 active lines across all workers, and Arm64 runs one job per line, so
     more Neoverse-N2 samples need duplicate lines. The workflow measures every active line on every push to the file,
     not only new ones: mark finished lines `# done (run N):` in the push that adds the next ones, or, with nothing to
     add, in a commit whose message carries `[skip ci]` (round 105).
   - Keep other workers' lines, mark finished ones `# done:`, batch requests into one push, merge only, never
     force-push.
   - **A release tag**: ask the owner to dispatch `ab-bench.yml` on `main` with `compare` (a session cannot: its token
     lacks `actions: write`, `audit-ci`). It builds head's `runtimes/csharp/benchmarks/Nino.Benchmark` on the tag with head's
     `runtimes/csharp/Directory.Packages.props` in `runtimes/csharp/benchmarks/`, an empty root `runtimes/csharp/Directory.Build.props` where the tag has none
     (v4.0.0-rc.7 kept its props in `src/`, without central package versions) and `NinoBenchLegacy` when the full build
     fails, and fails the run when even that does not build. From a session, compare a tag with dotnet-ab: base = the
     tag plus the same two files committed (0af6bb5e), head = the commit plus `NinoBenchLegacy` set in
     `runtimes/csharp/benchmarks/Nino.Benchmark/Directory.Build.props` (dotnet-ab passes no property; 115 of 128 Nino cases against
     rc.7, run 41413072278). A benchmark an older tag cannot compile goes inside `#if !NINO_BENCH_LEGACY` on main
     (CpuProbe, UntrustedTest, GenericPolymorphicTest).
   - **Spend CI as a budget** (the owner: "跑太多 ci job 了，concurrency 预算都吃没了"): the account runs a limited
     number of jobs at once, shared by main's CI and both A/B workflows, so one A/B run is in flight at a time across
     all workers and both workflows. Before pushing the test branch, check the API for a queued or running A/B run; if
     one is, add your lines to a shared queue file outside the repository (agents use
     `/workspace/agent-notes/ab-queue.txt` under `flock`, not /tmp, which a container restart wipes) and wait; whoever
     pushes next takes every queued line in one commit and tells their owners the run id. Request only lines that
     decide a question (narrow filters, one floor per base shared by everyone, repeats only for a verdict). The
     workflows cap themselves (`max-parallel` 10 runtime, 8 .NET jobs); cancelling and re-running from a cloud
     session returns 403, so there a run started is a run spent (with the owner's `gh`, `gh run cancel <id>` a run of your
     own once its question is answered): 8 queued runtime runs of 25 lines (250 jobs each) once blocked every
     other workflow for hours. The whole .NET suite in one line, `*Test.Nino*`, took about 24 minutes a round at 128
     cases (5 rounds 2 hours a job; an A/B line, its floor and a second Neoverse line 6 h 17 min, run 41364890698); at
     326 cases (rc.11) one side of a round takes about 33 minutes on an EPYC 9V74, so 3 rounds are 3 h 20 min a job, and
     two lines on `cpu='EPYC|Xeon|Neoverse'` made 27 jobs that ran for more than 7 hours (run 44979508452). Split the
     suite across lines by class, or take 2 rounds, when the question allows; a filter of 13 cases at 12 rounds took 2
     hours (41399172268).
   - **Skip an A/B whose code is unchanged** (identical generated files or machine code prove it), and prove it per
     runtime before requesting the line: Go, `go test -c` the bench at both commits and diff `go tool objdump` with
     paths and addresses stripped; in TypeScript, diff each revision's benchmark harness, `src/nino.ts`, and the
     codecs and data its `bench/generate.sh` writes. Since #374 the runtime A/B workflow runs each revision's own
     harness and generates its fixtures from the .NET benchmark schema. In Rust, run `objdump -d` on each benchmark
     binary built with the line's
     `RUSTFLAGS=-Cllvm-args=-align-all-functions=6`, addresses stripped (after items moved between modules, also
     the `::h<hash>` suffixes, the moved paths mapped and the `# <symbol>` comments; criterion's code and a bench's
     own setup can land in other codegen units of the bench crate, so compare every `nino::` function and timed
     closure; on x64 a call into another crate is `callq *…(%rip)` through the GOT, which reads the same for any
     callee without its address: take the callee from the binary's `R_X86_64_RELATIVE` relocation there, or following
     the calls of `AsciiString32`'s read ends after 95 of its 220 functions; Go numbers `init.N` in file order); .NET,
     the generated files (`-p:EmitCompilerGeneratedFiles=true`) and the FullOpts listings (`optimize`). Round 105
     needed 2 runtime lines of 8 (Go: only the codec builder differed; TypeScript: all three identical; Rust `compare`
     and `text`: identical code, `blocks`: not).
   - **Pick the CPUs** ([references/runners.md](references/runners.md), before writing a `cpu=` filter, requesting a
     probe or reading a verdict for one CPU): `cpu='EPYC|Neoverse'`, or `'EPYC|Xeon|Neoverse'` for a change with an
     AVX-512 path, never a model number alone and never a space; list the CPUs a run drew before reading a verdict and
     queue the line again for one it missed; an Xeon 8370C takes several runs, so take its floor from the A/B line's
     own base rounds; build a probe in Release before pushing it and confirm its verdict with the case; read the CPU
     flags, which differ between VMs of one model.
   - **Prove a filter before spending a run**: list what it matches on the built benchmark (`--list flat --filter ...`) and
     count the cases. A class name typed from memory matches nothing and fails nothing: #613's first run asked for
     Zoos and Events in `WorkloadTest`, which are `AppDataTest`'s, and had to be cancelled.
   - **Take the filter for a change to a shared kernel from every case that reaches it**, not from the cases that moved
     in the run before: put a hit call in front of every method whose IL differs from the base's, run each case once,
     and let every method with a loop be hit by a case of the filter. Why: #587's first two runs timed 16 patterns, and
     `RawNullables`, which was in neither, wrote in 1.2 of the time on Neoverse-V3 as soon as a run had it
     (52979455155). The block, set-entry and pair kernels that change rewrote were in none of the three; 39 cases
     reach them all.
   - **State what a number is against.** A size or a time in a report is against what has landed (the integration
     branch or `main`), not against the branch's own previous step, unless it says so: "generated code 22 % smaller"
     was against a step that had grown it, 14 % against what had landed.
2. Always request the floor too: the base against itself, on the same runners, over several jobs. A floor from one
   job underestimates the noise: the TimeZoneInfo floor jobs' own medians spanned 0.982 to 1.023 on one EPYC CPU.
   Before blaming a 1–2 % move on a change that touches code the case does not run, also request a null change in
   the same run: the base plus something that changes nothing (one more bench case), as its own line against the
   base. The same-against-same floor builds one binary, so it misses the layout noise of two binaries: on Rust
   records-1000 a null change (0635898 against a8b72d0, aligned build) moved +1.0 to +1.9 % on EPYC 7763, 9V45, 9V74
   and Xeon 8573C (n=10 to 36) and -0.4 % on Neoverse-N2 (n=80), as large as the 1.7 to 2.6 % the write prefetch
   (79d2c33) showed there.
3. Judge per CPU (AMD EPYC 7763, EPYC 9V74 / Zen 4, EPYC 9V45 / Zen 5, Xeon Platinum / 6973P, Neoverse-N2 / V3):
   n >= 12 per side; faster only beyond that CPU's floor; no case slower beyond it. Go through benchstat, Rust through
   criterion's change estimate, .NET through the medians. A case that runs the same machine code as the base (an
   identical listing, or IL identical to main) is not counted against the branch, whatever its number (the owner's
   rule): show the listings side by side in the report (the gen/dedupe landing, 61747f6, had cases up to 1.2 % past a
   one-job floor with IL identical to main). Pool rounds of the same code before judging; a single round is not n.
   Print every round before looking for a cause in the code: where the base alone jumps between two times by as much
   as the gap, the gap is where the data or the code landed until more processes say otherwise (`PolymorphicClass`
   write on EPYC 7763: the base took 3,280 ns in two rounds and 3,475 in two, the head 3,480 in all four; with four
   processes a side the medians read as 3 to 7 % slower, and the listings had nothing to explain it, #587).
   Read the rounds of a surprising median: a case can take one of a few times per process on both sides (Xeon
   8370C, `NinoSerializeKeyValuePairs` 105, 151 or 212 ns on identical code), and its median then follows the draw.
   Which time a side draws can follow the filter, so a confirmation line can turn a case it did not touch: with
   identical Tier1 code (x64 apart from loop-alignment padding, Arm64 through the cross JIT) `NinoSerializeTupleList`
   was 1.01 against round 105's base on EPYC 7763 in the full suite (n=20, both sides 209-216 ns) and 1.21 in a
   13-case line (n=72: base 190, head 210 or 245 ns), 0.98 and 1.39 on Xeon 6975P (base 69 or 98, head 97), 1.035 and
   1.065 on Neoverse-N2 (runs 41364890698, 41399172268). To tell such a draw from a change, compile the case in six
   processes a side (`asm/loop` under Rosetta) and compare the set and the order of the instructions:
   `NinoSerializeJaggedInts` read 1.15 on one 8370C (#643, run 53010652524) with the same 225 instructions in all
   twelve, in block orders both sides drew, one of which took 350 ns for 250 to 266. In Rust the draw can follow the side too, and a twin case
   shows whether the one function that changed is the cause (references/runners.md, One binary, two speeds).
   Before you call a regression on a block copy of a few KB real, time both commits with the data at every place in a
   cache line: a process allocates its fixtures in one order, so each build reads them from one fixed place, round after
   round, and repeated rounds agree on a difference that is only the address. `IntDictionary` writes read 0.82 (9V74)
   and 0.51 to 0.92 (9V45) of main's speed in three A/B runs with the same kernel on both sides; with the dictionary's
   entries placed at each of the eight 8-byte offsets, both commits took 52 ns at offset 0 and 75 to 90 elsewhere on
   9V45, 106 and 107 to 160 on 9V74 (probe on `bench/ab`, 8ad569fa7). The sign to look for: the base itself has two
   speeds when its process is started again. `PADS="0 8 16 24 32 40 48 56" asm/loop.sh` sweeps the
   place on a Linux machine: `IdleSave` writes read 0.81 of the base's speed in four runs with identical generated
   code, and both builds took 355 to 437 ns over the sweep.
   On the test branch, `runtime-ab.yml` builds both sides of a Rust line with
   `RUSTFLAGS=-Cllvm-args=-align-all-functions=6` (every function at a 64-byte boundary): on Zen 5 identical code
   moved by 16 bytes changed timings by 10–50%. A side's env `NINO_AB_RUSTFLAGS=` builds without it. A side's env
   is one `NAME=VALUE` without spaces: for several flags, set `CARGO_ENCODED_RUSTFLAGS` to them separated by the
   0x1f byte; cargo then ignores `RUSTFLAGS`, so repeat the alignment flag there.
4. A loss or a wash is reverted, and its numbers go into the commit message or the report, so nobody tries it again
   blind.

## Cases and competitors

Adding or changing a case, adding or upgrading a competitor, on .NET and on every other platform, and the formats
the reports write for the docs site: the `benchmark-cases` skill.

## Publishing

Read [references/publishing.md](references/publishing.md) before touching a published number, a chart, a report script,
a release body, README's or the docs' benchmark parts, or the v3 baseline. In short:

- Publish only what `report.yml` measured on GitHub's runners, through the release's assets; never a quick, local or
  A/B number, and never one typed by hand.
- Within 5 % is on par and is written so; a multiple has one decimal below 10 and none from 10; the docs never call
  Nino slower; v3 means 3.3.13.
- Dry-run the publish jobs before changing them, and render every chart in both themes.
