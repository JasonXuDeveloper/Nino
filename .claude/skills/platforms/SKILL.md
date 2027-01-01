---
name: platforms
description: "Every platform Nino runs on and how to test each locally - x64 with AVX-512/AVX2/SSSE3 only, Arm64 and Arm32 under qemu (with the flags that keep qemu from crashing), macOS Arm64, 32-bit and big-endian, no SIMD, WebAssembly, Mono and the net472 build, Unity IL2CPP and Burst, the netstandard2.1 build and interceptors off. Use when a change adds a platform-specific path, when something fails on one platform only, or before landing a change to a read or write path. Triggers: qemu, Arm32, linux-arm, macOS, osx-arm64, Apple silicon, x86, crossgen2, unaligned, SIGBUS, exit 138, stack size, StructLayout, Pack, FieldOffset, LayoutShapes, Vector<T>, s390x, big-endian, Mono, net472, IL2CPP, Unity, Burst, DOTNET_EnableHWIntrinsic, netstandard2.1, netstandard2.0, .NET Framework, MissingMethodException, NinoRegularCalls, 平台, 跨平台, 32位, 大端, 对齐, 布局."
metadata:
  internal: true
  triggers: "cpu型号, CPU 型号, Arm64, AVX-512, 模拟器, SDE, qemu-user, NativeAOT, Native AOT, MSB4216, MSB4022"
---

# Platforms

Every optimization has to hold on each platform Nino runs on: x64 with AVX-512, AVX2 or SSSE3 only, Arm64, Arm32 and
other 32-bit targets, WebAssembly and anything without SIMD (`DOTNET_EnableHWIntrinsic=0`), Mono and Unity (IL2CPP
included). .NET Framework is not one: the runtime packages target netstandard2.1, net8.0 and net10.0 (the owner
dropped netstandard2.0 in rc.11; only the Roslyn components, generator, analyzer and code fixes, stay netstandard2.0,
as Roslyn hosts require). Fix a problem everywhere it occurs, not only in the case that showed it, and say in the
commit body which platforms a change speeds up and which keep the old path.

Prefer one path for every platform. A platform-specific fast path (an intrinsic, `UnsafeAccessor` on .NET 8+,
`allows ref struct` on .NET 9+, a runtime's internal layout) is allowed only behind `#if` or a startup check, with
the shared path kept as the fallback; say in a comment which platforms take it, and test that both paths write and
read the same bytes (run the suite once with the fast path off: `DOTNET_EnableHWIntrinsic=0`, the netstandard2.1
build of Nino.Core, Mono).

- Give a public member one signature in every build of Nino.Core, or leave it out of the build that cannot have it:
  never another return type in netstandard2.1 than in net8.0. Why: NuGet hands a .NET application the net8.0 or
  net10.0 build while a netstandard library it references was compiled against the netstandard2.1 one, so the library
  calls a method that does not exist at run time (`MissingMethodException`); a member left out fails at the library's
  compile time instead, and can be added later without a break. Evidence: rc.10's async Stream overloads were
  `ValueTask` and left out of the then netstandard2.0 build (no `ValueTask` there) rather than typed `Task`.
- In every package shipping a .NET Standard build, including Nino.Core and Nino.Immutable, never index a
  `ReadOnlySpan<T>` (`span[i]`, or `foreach`, which the compiler lowers to the indexer):
  take `ref MemoryMarshal.GetReference(span)` and `Unsafe.Add`. Why: the netstandard2.1 build calls the indexer with
  `modreq(InAttribute)` on its `ref readonly` return, and stock Mono 6.8's mscorlib (Ubuntu's `mono-complete`)
  declares it without one, so the call throws `MissingMethodException` there. Evidence: rc.11, the first Mono run of
  the netstandard2.1 build, failed 27 `Around<(...)>[]` cases in `Writer.WriteUnmanagedRaw` and would have failed
  `NinoSequences`' header read. PR #532 reproduced the same exception in Mono's Runtime internals job while
  reading immutable sets and dictionaries. Check each built DLL with `monodis` or `ilspycmd -il` and search for
  a ``ReadOnlySpan`1`` indexer reference (`::get_Item`). `Span<T>`'s indexer returns a plain `ref` and is safe.
- Under NativeAOT, emit every instruction a run-time plan leads to as that set's own intrinsic, under its own
  `X.IsSupported` test in the method that uses it (`if (Ssse3.IsSupported) return Ssse3.Shuffle(...)`), and give the
  test a fallback that is not a call. Why: ILC compiles x64 for SSE2 and emits a later set only behind its test (a
  check at run time for SSSE3 to SSE4.x, false for AVX and later unless `IlcInstructionSet` raises the baseline),
  while a cross-platform API (`Vector128.ShuffleNative`, `Vector512` operations) takes the form of the baseline; the
  JIT folds the test, so its code does not change. Evidence: plans chosen from `Ssse3.IsSupported` (true at run
  time) led to `Vector128.ShuffleNative`, compiled to its software form: 1,000 `(int, long)` written in 25 us
  against 126 ns under the JIT, read in 18 us against 1.9 us (local, AVX-512 Xeon). Naming `Ssse3.Shuffle` with a
  call fallback still spilled every vector around the call (2.7 us); with `return value` as the never-taken
  fallback, 1.9 us, the JIT's listings unchanged on every ISA. Find such fallbacks in a NativeAOT binary: calls from
  `Nino_Core_*` symbols to `S_P_CoreLib_System_Runtime_Intrinsics_*` (`objdump -d` with the `.dbg` file's symbols);
  dead branches of another architecture show too. `runtimes/csharp/tests/Nino.AotTests` checks the shuffle is `pshufb`. Arm64 is not
  affected (AdvSimd is in its baseline); an Arm64 object can be built on x64 (`dotnet publish -r linux-arm64` stops
  at the link, `obj/.../native/*.o` is there for `llvm-objdump`). What is left: under NativeAOT a `static readonly`
  field a static constructor computes is a load, not a constant, so the plans' offsets are loaded per group and
  `Lanes16` stays a call; the lane paths ran about twice as long as the JIT's with the same instruction sets.

## Running each locally

| Platform | How |
|---|---|
| x64 ISAs | `DOTNET_EnableAVX512=0`, `DOTNET_EnableAVX2=0`, `DOTNET_EnableHWIntrinsic=0` on the test run (this last one leaves .NET 10's baseline `X86Base` supported: an unguarded `X86Base.CpuId` ran under it and failed only on Arm64, round 129; an x86-only call is proven guarded only on Arm64) |
| x64 AVX-512 on a CPU without it | CI's runners: ci.yml's "Test the AVX-512 paths" runs the suite without the Roslyn tests on each of its three jobs that draws such a CPU (`audit-ci`). Intel SDE runs a hello world, no test suite yet (references/emulation.md, "AVX-512 without an AVX-512 CPU") |
| netstandard2.1 build, interceptors off, Roslyn 4.8 | `-f net8.0 -p:NinoCoreTfm=netstandard2.1`, `-p:NinoRegularCalls=true`, `-p:NinoGeneratorBuild=4.8` (`verify`) |
| Arm64 | build `-r linux-arm64`, run under `qemu-aarch64-static -cpu neoverse-n1` |
| macOS Arm64 (no CI job runs there) | as on Linux: the unit suite on net10.0, net8.0 and the netstandard2.1 line, `Nino.RuntimeTests`, `Nino.Conformance`; .NET 8 and .NET 10 give threads different stacks (below, "Stacks on macOS") |
| x64 code from an Apple silicon Mac, as listings | `runtimes/csharp/benchmarks/asm/rosetta.sh`: Microsoft's x64 .NET runtime under Rosetta, the real x64 JIT (SSE4.2; AVX2 with `ROSETTA_ADVERTISE_AVX=1`; no AVX-512). For AVX-512 `runtimes/csharp/benchmarks/asm/cross-jit.sh` (downloads the JIT, copies it into the .NET runtime's folder); how to read both: `optimize`, Reading the listings. Where neither can be installed, NativeAOT's compiler from the NuGet cache, whose package holds the JITs for every target: `~/.nuget/packages/runtime.osx-arm64.microsoft.dotnet.ilcompiler/<v>/tools/ilc App.dll -r '<app folder>/*.dll'`, `-r` the `native` and `lib` folders of `microsoft.netcore.app.runtime.nativeaot.linux-x64`, `-O --root:<assembly> --targetos:linux --targetarch:x64 --instruction-set:x86-64-v3 --parallelism:1 --codegenopt:JitDisasm=<methods> --codegenopt:JitStdOutFile=<file>`. Compare two builds with it; it is not the JIT's Tier1 code (a `static readonly` field is a load) |
| Arm32 | build `-r linux-arm`, run under `qemu-arm-static` with `DOTNET_EnableWriteXorExecute=0` and `DOTNET_INTERNAL_ThreadSuspendInjection=0` |
| Mono | the `net472` build of `runtimes/csharp/tests/Nino.RuntimeTests` under `mono` (also `MONO_GC_DEBUG=verify-before-collections`): compiled against Mono's class libraries (`/usr/lib/mono/4.5/`, `-p:MonoLibraries=` elsewhere) and the netstandard2.1 builds, made only where they are installed (`apt-get install mono-complete`). Without Mono on the machine (a Mac): mount a copy of the tracked files into `mcr.microsoft.com/dotnet/sdk:10.0` with `docker run --rm`, `apt-get install --no-install-recommends mono-complete`, build and run there: CI's failure and its fix in two minutes (#609). On a Mac with Docker, in two minutes: `docker run --rm -v $M:/out mono:6.12 sh -c 'cp -RL /usr/lib/mono/4.5/. /out/'`, build the project with `-p:MonoLibraries=$M/`, then `docker run --rm -v $PWD/bin/Release/net472:/app:ro mono:6.12 mono /app/Nino.RuntimeTests.exe` and compare it with the net10.0 run without the lines that start with `#` (the x64 image aborts under emulation, take arm64) |
| Mono 32-bit (x86) | Mono 6.12's i386 debs extracted, run through their own `ld-linux.so.2` with `MONO_PATH` (references/layouts.md, the `delegate*` bullet) |
| .NET's interpreter, on WebAssembly (no CI job runs one) | needs only Node and the pack `microsoft.netcore.app.runtime.mono.browser-wasm`: put a small net10.0 program's DLLs beside its `lib/net10.0/*.dll`, `native/System.Private.CoreLib.dll`, `native/dotnet*.js` and `native/dotnet.native.wasm`, and run a `main.mjs` that hands them all to `dotnet.js` (`dotnet.withConfig({ mainAssemblyName, globalizationMode: 'invariant', resources: { jsModuleNative, jsModuleRuntime, wasmNative, coreAssembly, assembly } }).create()`, then `runMain`). `cmp` the `Nino.Core.dll` it runs: MSBuild takes one lying in the project's folder before the `HintPath` |
| NativeAOT | `Nino.AotTests` (ci.yml publishes it, linux-x64). A Mac whose sandbox stops MSBuild's task hosts (`MSB4216`): only ILLink's two tasks ask for one, so `dotnet publish` works with a targets file passed as `-p:CustomAfterMicrosoftCommonTargets=` that declares them again without it: `<UsingTask TaskName="ILLink" AssemblyFile="$(ILLinkTasksAssembly)" Override="true" Condition="'$(ILLinkTasksAssembly)' != ''" />` and the same for `ComputeManagedAssemblies` (#638); without the condition a tree's first publish, whose restore reads the file before it knows the package, ends in `MSB4022`. By hand: `dotnet build`, then `ilc` and `clang`, as the ILCompiler package's `build/Microsoft.NETCore.Native{,.Unix}.targets` call them; with `--feature:System.Diagnostics.Tracing.EventSource.IsSupported=false`, or the program died before `Main` without a word (SIGSEGV) |
| .NET on Windows x64 and x86 | CI's "Runtime internals" job (the net10.0 build, with an x86 .NET runtime beside the SDK) |
| Go 386, Arm32, s390x (big-endian) | `runtimes.yml`; locally `GOARCH=386`, `GOARCH=arm` / `s390x` under qemu |
| Rust Arm64 (NEON kernels) | no cross C toolchain needed: `rustup target add aarch64-unknown-linux-musl`, then `CARGO_TARGET_AARCH64_UNKNOWN_LINUX_MUSL_LINKER=rust-lld CARGO_TARGET_AARCH64_UNKNOWN_LINUX_MUSL_RUNNER="qemu-aarch64 -cpu neoverse-n1" cargo test --release --target aarch64-unknown-linux-musl --all-features` (debug: the simd tests ran over an hour; release, all tests, ~5 min); `cargo +nightly miri test --lib --target aarch64-unknown-linux-gnu simd` for the unsafe code; asm with `cargo rustc --release --lib --target aarch64-unknown-linux-gnu -- --emit asm`, or for all of a runner's benchmark `cargo bench -p nino-bench --bench compare --no-run --target <arch>-unknown-linux-musl` and `objdump -d`, on a Mac too (criterion's `alloca` compiles C: `CC_<target>=clang`, `AR_<target>=ar`, `CFLAGS_<target>="-nostdinc -I<folder>"` with stubs of `stddef.h`, `stdint.h` and `alloca.h`, the target's dashes written `_`), cycles with `llvm-mca -mcpu=neoverse-n2` over the executed instruction stream (`optimize-runtimes`, references/strings.md, the per-char decoder bullet) |
| Unity (editor tests, IL2CPP player, Burst) | `unity.yml` only (one license seat: `audit-ci`); `runtimes/csharp/src/Nino.Unity/AGENTS.md` |


## Traps, by topic

Each line is the rule; the reference file holds it in full with the evidence. Read the file for the platform you are
about to run or change: most of these cost a session before they were written down.

- **Emulated and cross-compiled targets** ([references/emulation.md](references/emulation.md)): prove a 32-bit path by
  its listing, not by a run under qemu; take x86 listings and layouts from crossgen2 with the target's CoreLib; run
  the unit suite under qemu-arm by reflection, without the Roslyn tests; set `DOTNET_EnableWriteXorExecute=0` and
  `DOTNET_INTERNAL_ThreadSuspendInjection=0` under qemu-arm, `GOMAXPROCS=1` for Go there, `-cpu neoverse-n1` under
  qemu-aarch64, plus the libssl, ICU and jitwarm settings.
- **Struct layouts and vectors** ([references/layouts.md](references/layouts.md)): take a BCL struct's layout from
  docs/layouts.md, never from memory or reference assemblies; check every CI runtime against CoreCLR x64's bytes
  (`BclFixtures.cs`) and `NinoLayout` against random shapes; never measure a vector by its declared fields, and test
  every `Vector<T>` width on one machine; never read a pointer field, or one `Pack` or `[FieldOffset]` may leave unaligned, by reflection
  (SIGBUS on Arm); take what the generator sees
  (`delegate*` fields) from generated code, not from reflection, and read field types through
  `NinoReflection.LayoutFieldType`; run 32-bit Mono from extracted debs.
- **Mono, Unity, IL2CPP and WebGL** ([references/mono-unity.md](references/mono-unity.md)): gate every netstandard
  `Vector<T>` operation on what Mono accelerates, not on `IsHardwareAccelerated`; no module initializers on HybridCLR;
  no run-time decisions from attributes on generic parameters (IL2CPP keeps none); never throw from a generic cache's
  static initializer; no runtime code generation under IL2CPP; IL2CPP's `Pack` never moves a BCL struct field (measure layouts
  on the running runtime; Burst gets `Pack` wrong too; a new layout form gets a `LayoutShapes` case) and an IL2CPP-only failure is debugged in the benchmark player, logging before any Nino call; WebGL has no Burst (C kernels, SIMD only under
  `__wasm_simd128__`, vector extensions instead of `wasm_simd128.h`); the Burst kernels write Nino.Core's bytes.
  Write a value chosen by a generic `typeof` test as two statements (`if`/`else`), never `?:`: IL2CPP gives both arms
  of a conditional one C++ temporary, and with `T` a shared `KeyValuePair` their C++ types differ, so the player build
  fails with "no viable overloaded '='" while every .NET build passes (`LegacyItems.Fill`, #576: Unity 2022.3 and 6000).
- **Ask a plan solved at run time for its answer; never read it from a listing made on another CPU.** The lane, group
  and permute plans (`NinoBlockPlan`, `NinoLanes`) are `static readonly` fields filled from `Avx2.IsSupported` and the
  like. A JIT that writes x64 code inside an Arm64 process folds that process's answers, so the listing shows a kernel
  no x64 machine runs. Evidence: `Dictionary<int, int>`'s write was listed as 16-byte lanes, two pairs a round and 10
  instructions; a Haswell solves 32-byte lanes, four pairs and 12, four of them for its one shuffle port. Call
  `NinoLanes.Solve(32, ...)` by reflection and count from `Lanes32`. Loops built from type tests, sizes and layouts
  are listed correctly.
- Run the unit tests on `net8.0` with Nino.Core's own `net8.0` build, in Debug, when a vector path changes: the
  netstandard2.1 line also runs on .NET 8 but has no vector paths, so it says nothing about them. .NET 8.0.18's Debug
  code on Arm64 compiled `Vector128.Create((ulong)uint.MaxValue, ulong.MaxValue)` to all ones (Release and .NET 10 are
  right), and only CI's "net8.0 on Arm64" job saw the valid `DateTimeOffset`s it rejected (#594). Write such a mask as
  `uint` elements.
- **Leave stack for the caller's `catch`, not only for the throw**: from .NET 9 on a `catch` block runs on top of the
  frames that threw, and `Exception.ToString()` in it took about 40 KB on macOS Arm64, 64 to 80 KB on x64 Linux (.NET 10), and on Windows a
  read that threw with 40 KB left ended the process while a test formatted the exception (#605). So a class body uses
  at most 32 KB of the runtime's 128 KB margin (`NinoDepth.BelowLine`), and a test of the limit formats what it
  catches.
- **Stacks on macOS** (#470): when nesting is refused on a Mac, look at the thread before the check. .NET 8 gives every
  thread but the main one 512 KB there (.NET 10 1.5 MB; the main thread has 8 MB), and the runtime's own check, which
  `NinoDepth` asks, refuses in the last 128 KB of any thread: 395 KB are usable. A level of the nesting tests' types
  takes 70 bytes to 1.2 KB in optimized code and 0.6 to 4.7 KB in Debug or Tier 0 code, where every
  `AggressiveInlining` helper has a frame of its own. A small stack may refuse legal data (`NinoSettings.MaxDepth`), so
  run a test of the depth limit itself on `Rt.DepthLimitStack`, never on the test's own thread; neither lower the limit
  nor weaken the check for it. Evidence: in net8.0 Debug `SelfTree` fits 243 levels written and 190 read, and six tests
  that nested 300 to 400 levels on MSTest's thread failed on a Mac and passed on CI's Linux until they ran there.
- Read exit code 138 (SIGBUS) without output on macOS as a stack overflow the runtime could not report (134 with
  "Stack overflow" is one it could) or as a field read unaligned by reflection (references/layouts.md); no `catch`
  stops either. Run the cases one at a time in a child process, with a timeout, since .NET 8 can also hang when the
  stack ends inside exception handling. Evidence: a class holding a `List` of itself, read 120 levels deep in Debug on
  a 256 KB thread, ended so, and so did `Nino.Conformance --verify` on its 512 MB stack: its JSON read `Packed.B`
  through `FieldInfo.GetValue` (`Layouts.Get` compiles a getter for each field instead).
- Tell how deep a level is by its stack address only where a JIT compiles it (`RuntimeFeature.IsDynamicCodeCompiled`);
  elsewhere ask the runtime at every level (`NinoCallContext.Asks`). Why: .NET's interpreter keeps its frames on a
  stack of its own that grows up, so once an address was called deep enough every deeper level passed; and under
  interpreted formatters a compiled Nino.Core (HybridCLR, an iOS interpreter) would see an address that hardly moves
  (reasoned, not run). Evidence: a draft of #470's check that remembered the address everywhere passed the unit suite
  on .NET 10, and on browser-wasm it let every deep struct overflow the stack, which the check before it had refused.
