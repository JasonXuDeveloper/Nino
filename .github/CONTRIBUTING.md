# Contributing to Nino

## Build and test

Requires the .NET 10 and .NET 8 SDKs.

```bash
dotnet build
dotnet test runtimes/csharp/tests/Nino.UnitTests

# Every Nino.Core build must write identical bytes: run the suite against the netstandard2.1 build too,
# and with interceptors off (the regular entry points must agree with the intercepted ones).
dotnet test runtimes/csharp/tests/Nino.UnitTests -f net8.0 -p:NinoCoreTfm=netstandard2.1
dotnet test runtimes/csharp/tests/Nino.UnitTests -f net8.0 -p:NinoRegularCalls=true
dotnet test runtimes/csharp/tests/Nino.UnitTests -f net8.0 -p:NinoGeneratorBuild=4.8   # the .NET 8 SDK generator build
```

The unit tests run their test classes in parallel, one worker per core (the methods of a class in sequence;
`[DoNotParallelize]` classes alone, after the others); `-- MSTest.Parallelize.Workers=1` runs everything in sequence.

CI (`.github/workflows/ci.yml`) runs the unit tests on net10.0, on Nino.Core
netstandard2.1 without interceptors (what Unity runs), on Arm64 (net10.0, and net8.0 with the Roslyn 4.8
generator), on x64 without AVX-512, without AVX2 and without SIMD (`DOTNET_EnableAVX512=0`,
`DOTNET_EnableAVX2=0`, `DOTNET_EnableHWIntrinsic=0`) and on Windows, each configuration split over three runners
(everything but `ShapeMatrixTests`, and each half of its rows; "Build and Test" checks the three ran the whole suite,
`.github/scripts/test_shards.py`; each shard runs one class at a time, `Workers=1`, since three shards already share a
runner). Beside them it builds the whole solution and runs the ASP.NET Core tests and those
of Nino.Codegen (`Nino.AspNetCore.Tests`, `Nino.Codegen.Integration.Tests`, `Nino.Codegen.Tests`, Node 22.18+),
publishes `Nino.AotTests` trimmed and Native AOT, and runs `Nino.RuntimeTests` ("Runtime internals") on every runtime
whose collections Nino reads or builds through their fields: .NET on x64, Arm64, Windows x64 and x86 and Arm32 (under
qemu),
and Mono on x64 and Arm64 (also with `MONO_GC_DEBUG=verify-before-collections`; the net472 build, compiled against
Mono's class libraries and the netstandard2.1 builds, is made only where Mono is installed). Each must write .NET x64's bytes, see the same contents through the public
API and find every path meant for it (`FastPaths` in its `Program.cs`). The unit tests skip a change that is only
under `runtimes/` or `runtimes/csharp/benchmarks/`, and the push to `main` that merges an up-to-date pull request runs nothing that
pull request's run already passed (`.github/scripts/changed_paths.py`). A pull request labeled `benchmark` also runs
the quick subset of `runtimes/csharp/benchmarks/bench-cases.json` (the cases marked `Quick`), and the benchmarks of the Go, Rust and TypeScript
runtimes it changes, all in quick mode. The short jobs of pushes and of pull requests from this
repository's branches run on the maintainer's self-hosted runner; a pull request from a fork runs everything on
GitHub's runners. Locally:

```bash
dotnet build runtimes/csharp/tests/Nino.RuntimeTests -c Release
dotnet runtimes/csharp/tests/Nino.RuntimeTests/bin/Release/net10.0/Nino.RuntimeTests.dll > dotnet.txt
mono runtimes/csharp/tests/Nino.RuntimeTests/bin/Release/net472/Nino.RuntimeTests.exe > mono.txt
diff <(grep -v '^#' dotnet.txt) <(grep -v '^#' mono.txt)
```

`runtimes.yml` tests the Go (with and without `-tags purego`), Rust and TypeScript runtimes on x64 and on an Arm64
runner, and Go also on 386, Arm32 and big-endian s390x (the last two under qemu). It runs for a change under
`runtimes/` or `tests/conformance/corpus/` only, and only the jobs of the runtimes that changed (all of them for the
corpus); `ci.yml` checks that the committed corpus and generated files are what .NET and nino-gen write today. The
release's `report.yml` benchmarks the three on x64 and Arm64. CodeQL analyzes the languages a push changes, and
every language weekly. The
Unity tests (`runtimes/csharp/src/Nino.Unity`, on Unity 2022.3 and the newest Unity 6 LTS: the editor's tests, then the play mode tests in an IL2CPP player, in one job per version) run in `unity.yml`, one version at a time
and never cancelled while running, so CI holds at most one seat of the Unity license. Locally, the same split keeps a run in memory:
`--filter "FullyQualifiedName!~ShapeMatrixTests"`, then `--filter "FullyQualifiedName~ShapeMatrixTests"`.

The TypeScript runtime's WebAssembly kernels (`runtimes/typescript/wasm/text.wat`) are assembled into `nino.ts` by
`npm run build:wasm` with [wasm-tools](https://github.com/bytecodealliance/wasm-tools) (`cargo install --locked
wasm-tools`, or the binary of a release on the `PATH`); only a change to `text.wat` needs it (see
[runtimes/typescript/README.md](../runtimes/typescript/README.md)).

The workflows pin every action to a commit SHA with its version in a comment (`uses: actions/checkout@<sha> # v7.0.1`);
Dependabot updates both, all actions in one pull request. `actionlint` (with `.github/actionlint.yaml`) checks them.

A change to a read or write path (Nino.Core, Nino.Immutable, the code the generator emits) also needs
`python3 runtimes/csharp/benchmarks/asm/asm.py compare origin/main` ([runtimes/csharp/benchmarks/README.md](../runtimes/csharp/benchmarks/README.md)), which lists every
method whose machine code changed.

* `runtimes/csharp/src/Nino.Core/Formatters/TupleFormatters.g.cs` and `MultiDimFormatters.g.cs` are generated: after changing
  `runtimes/csharp/tools/CodeGen/TupleFormattersTemplate.cs` or `MultiDimFormattersTemplate.cs`, run
  `dotnet run --project runtimes/csharp/tools/CodeGen` from the repository root.
* Runtime benchmarks: `dotnet run -c Release --project runtimes/csharp/benchmarks/Nino.Benchmark`. Generator (compile time) benchmarks:
  `dotnet run -c Release --project runtimes/csharp/benchmarks/Nino.GeneratorBenchmark`.
* How the runtime and the generator fit together: [docs/v4-design.md](../docs/v4-design.md).

## Performance work

* Optimize from the JIT's Tier1 machine code for **both x64 and ARM64**, then confirm with timings. One machine shows
  both: on a Mac with Apple silicon `runtimes/csharp/benchmarks/asm/rosetta.sh` installs the x64 runtime for Rosetta;
  elsewhere, and for AVX-512, `runtimes/csharp/benchmarks/asm/cross-jit.sh` installs the other architecture's JIT, and `DISASM=1 runtimes/csharp/benchmarks/members/run.sh`
  writes both listings for the member cases ([runtimes/csharp/benchmarks/README.md](../runtimes/csharp/benchmarks/README.md#machine-code-for-x64-and-arm64)).
* ARM64 is a load/store architecture: what x64 does in one instruction on memory is a load, an operation and a store
  there, and 64-bit constants and addresses take several instructions. Keep hot state in registers:
  * never pass the address of a `Reader`, a `Writer` or a value to a call that is not inlined (pass a copy and write
    back only the fields that change), or the JIT keeps all its fields in memory;
  * keep rare paths (replaced formatters, deferral, growth, recycling, transcoding) out of line, so they neither use
    up the caller's inlining budget nor add locals (past the JIT's tracking limit, locals are zeroed in the prolog);
  * do not inline a generic method that needs a runtime lookup into shared code on a hot path.
* Timings on a shared or cloud machine vary by ±15%: interleave runs (base, new, base, new) and read the code before
  trusting a difference. The wire format must not change unless that is the point: compare the bytes.

## Pull requests

Commit under your own name and email (an AI agent working for you too: the author line in AGENTS.md is the
maintainer's own). Branch from `main`, title the pull request as a commit (`type(scope): summary`), keep it to one change (it is merged with a merge commit, so each commit stays as
written: Conventional Commits, with the release-note trailers of `.github/scripts/release_notes.py` where users see
the change), add tests for behavior changes, and update the docs (README,
`docs/`, the public skill `skills/nino-serialization`, and the website,
[JasonXuDeveloper/Nino.Docs](https://github.com/JasonXuDeveloper/Nino.Docs)) when users see the change. A change to the binary format must update the golden bytes tests on purpose.

## Issues

The issue forms (`.github/ISSUE_TEMPLATE`) set the kind label and the issue type; `triage.yml` then adds the area
labels picked in the form and the milestone the latest release tag gives, and asks Claude Haiku once (through
Workload Identity Federation, no stored key) for the kind, areas, a likely duplicate or parent issue and a suggested
split. It never closes, edits or creates an issue. Its rule and checks are tested by
`python3 -m unittest discover -s .github/scripts/triage`; `--dry-run` prints what it would do to an issue without
applying anything or calling the model:

```bash
GITHUB_TOKEN=$(gh auth token) python3 .github/scripts/triage/triage.py --issue 251 --dry-run
```

## Releasing (maintainers)

Actions → **Release** → Run workflow on `main`, and enter the version (`4.0.0`, or `4.1.0-beta.1` with
`alpha`/`beta`/`rc`). The workflow bumps the version of every package (`.github/scripts/bump_version.py`:
`runtimes/csharp/Directory.Build.props`, the Unity `package.json`, the Rust crates, the npm package) once CI has passed on `main` (it
runs no tests of its own), builds and packs it, commits the Unity DLLs with the bump, tags it (`vX.Y.Z`, and
`runtimes/go/vX.Y.Z` for the Go module), publishes the NuGet packages, the crates `nino-serialization-derive` and
`nino-serialization` and the npm package `nino-serialization` (all through Trusted Publishing, no stored key; an npm
pre-release under the dist-tag `next`) and creates the GitHub release with generated notes. Pre-releases also get the `vX.Y.Z-preview.N` tag OpenUPM reads. If a step fails after
tagging, fix the cause and re-run the failed job: each publish skips what its registry already has.

Trusted Publishing is configured on a package that exists, so the first release that carries the crates and the
npm package publishes NuGet and the Go tag as usual, and its `crates` and `npm` jobs stop with a message. Publish those
first versions by hand from the tag, with no token stored anywhere:

```bash
git checkout v<version>
cd runtimes/rust && cargo login        # a crates.io token with the publish-new scope; revoke it afterwards
cargo publish -p nino-serialization-derive && cargo publish -p nino-serialization
cd ../typescript && cp ../../LICENSE . && npm ci
npm login                              # interactive, with two-factor authentication
npm publish --access public --tag next # `next` for a pre-release, `latest` for a stable one
```

Then add the trusted publisher (repository JasonXuDeveloper/Nino, workflow `release.yml`) to both crates on crates.io
and to the npm package (where npm also offers "Require two-factor authentication and disallow tokens"); every later
release publishes them from CI. Alternatively the jobs publish a first version themselves with the repository secrets
`CARGO_REGISTRY_TOKEN` and `NPM_TOKEN`, if set; delete them once the trusted publishers are in place.
