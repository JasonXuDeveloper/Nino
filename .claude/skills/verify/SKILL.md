---
name: verify
description: "The full Nino gate before anything reaches main or the test branch - build, the unit test matrix, runtime internals, AOT, fuzz, conformance, Go/Rust/TypeScript checks, codegen, actionlint, agent instructions, the docs site - then landing through a pull request and how the owner cuts a release. Use before opening a pull request to main or pushing to the test branch, after landing other branches, and before a release. Triggers: push, pull request, PR, landing, land on main, merge to main, fast-forward, cherry-pick, release, \"is it ready\", all checks, 合入, 合进, 提 PR, 合并 PR, 合到 main, 分支能不能合, 推送, 推到, 发版, 发布, 全部检查."
metadata:
  internal: true
  triggers: "合并, 能合并, 能合, merge the PR, PR 合, 合好, Nino.Codegen.Integration.Tests, not in std"
---

# Verify

Run what the change touches; before a release, all of it. Every command runs under `flock -o /tmp/nino-heavy.lock`
when other agents share the machine, after `export PATH=$HOME/.dotnet:$HOME/go/bin:$PATH DOTNET_ROOT=$HOME/.dotnet`.
With the lock shared, run a long series as one detached script (`setsid nohup script.sh &`, each step under the
lock, an exit line per step in a log, a done file at the end) and wait on the done file: a background task is killed
at its time limit while it still waits for the lock (round 103 lost a fuzz series and a test run that way).

## .NET

- A gate passed only when its own last line says so ("Passed! ... Total", "0 failures", "no findings") and its exit code
  is 0: write both into the log. A wrong option or path ends at once and looks like a quick pass or a failed check: a
  20-minute fuzz run was over in seconds on an unknown `--workers` (exit 2), and a corpus check failed on a mistyped
  project path (#587).

```bash
dotnet build -c Release                                    # 0 warnings
dotnet test runtimes/csharp/tests/Nino.UnitTests -c Release                # split in two if memory is short:
                                                           #   --filter "FullyQualifiedName!~ShapeMatrixTests", then "~ShapeMatrixTests"
dotnet test runtimes/csharp/tests/Nino.UnitTests -f net8.0 -p:NinoCoreTfm=netstandard2.1
dotnet test runtimes/csharp/tests/Nino.UnitTests -f net8.0 -p:NinoRegularCalls=true        # interceptors off
rm runtimes/csharp/tests/Nino.UnitTests/obj/*/net8.0/Nino.UnitTests.dll    # or the next line tests this build (below)
dotnet test runtimes/csharp/tests/Nino.UnitTests -f net8.0 -p:NinoGeneratorBuild=4.8       # the .NET 8 SDK generator
DOTNET_EnableHWIntrinsic=0 dotnet test runtimes/csharp/tests/Nino.UnitTests -c Release     # no SIMD (also AVX512=0, AVX2=0 for vector code)
for p in Nino.AspNetCore.Tests Nino.Codegen.Tests Nino.Codegen.Integration.Tests; do dotnet test runtimes/csharp/tests/$p; done  # one project per call (MSB1008)
```

- Delete the tests' DLL in `obj/<configuration>/<framework>` before a run that differs from the last one only in
  `NinoRegularCalls` or `NinoGeneratorBuild`: MSBuild sees no change in either. The first leaves out an import, the
  second swaps an analyzer for one older than that DLL, so the build is "up to date" and the tests of the last
  configuration pass under the name of the new one. The netstandard2.1 suite "without interceptors" ran that way: its
  build took 0.85 s, and `LC_ALL=C grep -c InterceptsLocationAttribute <dll>` still said 1 (0 without them; #638). CI
  builds each configuration in a fresh checkout.
- In a sandbox that keeps the tools' caches read-only, give `Nino.Codegen.Integration.Tests` writable ones, `GOCACHE` and
  `CARGO_TARGET_DIR`. Without them its Go test fails as if Go were broken ("package bufio is not in std") and its Rust
  tests on `.cargo-build-lock`; with `GOCACHE` set the Go one passed. The Rust ones also need `~/.rustup/settings.toml`
  readable.
- Runtime internals on every runtime a change to `CollectionViews`, mirrors or retyping reaches (`runtime-internals`,
  `platforms`: .NET, Mono, Arm64 and Arm32 under qemu); trimmed and Native AOT publish of `runtimes/csharp/tests/Nino.AotTests`.
- A path that a nested value runs through (a collection's, an item's, a base's or a body's read or write): also
  `dotnet test runtimes/csharp/tests/Nino.UnitTests -c Debug --filter "FullyQualifiedName~DeepNesting"`. CI tests Debug,
  where every inlined helper is a frame for each level of a tree; the Release suites passed on this Mac while six CI jobs
  failed with "nested more than 512 objects deep, or deeper than the stack has room for" (#631). x64 on an Apple Mac, whose
  frames differ: `DOTNET_ROOT_X64=<x64 runtime> dotnet vstest <net11.0 test dll> /Platform:x64 /TestCaseFilter:...`.
- A change to a read or write path Unity runs (nearly all: it loads the netstandard2.1 build): `Nino.RuntimeTests` on Mono,
  in Docker on a Mac (`platforms`, the table). The netstandard2.1 suite on .NET passed where Mono crashed (#631).
- Check every requested class in a filtered gate, using `--list-tests --filter` when choosing the names. A combined
  OR filter can pass while one branch matches nothing: `RefTrack` does not match `ReferenceTrackingTests`.
  Use the exact `ReferenceTrackingTests` and `DeepNestingTests` names for reference and deferred-body coverage.
- Read or security change: `dotnet run -c Release -f net10.0 --project runtimes/csharp/tests/Nino.Fuzz -- selftest`, then a timed `fuzz`
  (`-- fuzz --seconds 900 --seed <n> --findings <dir>`; the workers are its own)
  with and without `DOTNET_EnableHWIntrinsic=0` (`audit-security`).
- Read or write path: `python3 runtimes/csharp/benchmarks/asm/asm.py compare origin/main`, every listed method explained (`optimize`).
- Bytes: `dotnet run --project runtimes/csharp/tests/Nino.Conformance -c Release -- --verify tests/conformance/corpus` (`wire-format`).
- Benchmarks or a type a benchmark reads: `TZ=UTC dotnet run --project runtimes/csharp/benchmarks/Nino.Benchmark -c Release -- --verify`
  (ci.yml runs it on x64 and Arm64; `benchmark`).

## Other runtimes and nino-gen

The commands in `runtimes/go/AGENTS.md`, `runtimes/rust/AGENTS.md`, `runtimes/typescript/AGENTS.md` and
`runtimes/csharp/src/Nino.Codegen/AGENTS.md` (vet/race/fuzz; fmt/clippy/test with `NINO_CORPUS`; `npm ci && npm test`; regenerate
with `NINO_UPDATE_GENERATED=1`).

## Repository

```bash
actionlint                                  # with .github/actionlint.yaml, after any workflow change
tools/agents.sh --check                     # indexes, CLAUDE.md = @AGENTS.md, file maps, skill metadata
python3 .github/scripts/nuget_readme.py --check  # runtimes/csharp/src/nuget-readme.md (the packages' README) matches README.md
npx -y skills add . --list                  # lists only `nino-serialization`: every development skill is internal
```

Docs site change: in the nino.docs clone, `bun run check && bun run build`, and `bun run check:csharp` (with
`NINO_DIR` at this checkout) when a page's C# changed or Nino's public API did: it compiles every v4 C# fence.

## Landing

- Read the diff once more as CI would: what would make a job fail? A red CI run costs a cycle and the owner's
  patience; never push to find out.
- A change to the public API of Nino.Core or Nino.UnityTypes refreshes the Unity package's DLLs in its series
  (`runtimes/csharp/src/Nino.Unity/AGENTS.md`, Rules; the owner's decision, round 121): `UnityPackageDllTests` fails in the
  netstandard2.1 run otherwise. Why: Unity users who install from the repository compile against the committed
  DLLs, and after rc.7 Nino.Burst named `NinoKernels`, which the committed Nino.Core.dll lacked (round 121). Compare APIs, never bytes: each DLL embeds the
  commit it was built from, and a cold build ordered PolySharp's polyfill types differently from a warm one (field
  tokens of `RequiresDynamicCodeAttribute`), while two warm builds were identical.
- Check `git status --short` before pushing. Run `tools/agents.sh --check` against a clean checkout when local
  generated files are present: the check also includes untracked, non-ignored files.
- Cherry-pick or merge workers' branches onto the working branch, drop session lines from their messages, add the
  trailers a user-facing change needs, merge `origin/main` into it; then open the pull request to `main` (AGENTS.md,
  Rules, Landing: a merge commit, never squash). The test branch takes merges only.
- Watch the pull request's runs to the end and fix a red one at once on the same branch (`audit-ci` when the workflow
  itself is at fault); after the owner merges, watch `main`'s runs the same way. Judge "green" by every workflow run
  of the head commit (`gh run list --commit <sha>`: all completed, all success), never by `gh pr checks` alone: a
  run still queued for its runner (Unity's license seat) has no checks yet, so `gh pr checks --watch` returned with
  23 passed while Unity was pending, and #488 was merged into feat/storage-layer before its Unity run. A Unity run that ends `cancelled` was displaced, not failed: unity.yml's one `unity-license` group keeps a single pending run, so a newer pull request's run cancels the waiting one; rerun it (`gh run rerun <id>`) and wait for it (#489, #491).
- After landing a user-facing change, the nino.docs changelog gets its entry (`audit-docs`).

## Releases (the owner's)

The owner runs Actions → Release on `main` with a version (`.github/scripts/bump_version.py` bumps every package,
the workflow tags, publishes NuGet, crates, npm and the Go tag through Trusted Publishing, and writes the notes from
the trailers); `report.yml` then benchmarks the tag on x64 and Arm64 runners, attaches the results to the release as assets
(`benchmarks-manifest.json`) with a chart per section in the body, and the docs site syncs the assets. .github/CONTRIBUTING.md, "Releasing", has the details. Never trigger a release.
