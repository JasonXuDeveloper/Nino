# Mono, Unity, IL2CPP and WebGL

Part of the `platforms` skill: what classic Mono's JIT accelerates, and what Unity's players (IL2CPP, HybridCLR,
WebGL) lack or do differently. Read it before a netstandard `Vector<T>` path, a static initializer of a generic
cache, a decision from attributes at run time, or a change to the Burst or WebGL kernels. Unity's own files and
tests: `runtimes/csharp/src/Nino.Unity/AGENTS.md`; the kernels' techniques: `optimize`, references/unity.md.

## Classic Mono

- Gate every netstandard `Vector<T>` path per operation, never on `Vector.IsHardwareAccelerated` alone: classic Mono's
  JIT (mono/mono 6.x and Unity-Technologies/mono, `vector_t_intrinsics` in mono/mini/simd-intrinsics.c) accelerates
  only `Vector<T>`'s own operators (`+ - * / & | ^`), constructors (`T`, `T[]`), `Equals`, signed comparisons,
  `CopyTo`, `Zero`/`AllOnes`/`Count`, and only for the type in the System.Numerics.Vectors package (class-init.c marks
  `Vector`1` a SIMD type only in an assembly of that name), on x86 and x64 only. Static `Vector` methods that do not
  inline into those (`Narrow`, `Widen`, `ConditionalSelect`, `AndNot`, `~`) run the package's software form, and
  `Vector<T>` from Mono's own mscorlib (Unity's too) is never accelerated, though `IsHardwareAccelerated` was true on
  Unity 2022.3.47f1 and 6000.0.20f1 (UUM-77339; Unity reverted that change in its fork in February 2025). So the text
  kernels (`Narrow`/`Widen`) take `NinoUnsafe.NumericVectors` (.NET Core only) and the padding
  masks (loads, stores, `&`) `NinoUnsafe.VectorMasks` (also classic Mono with the package). Evidence, Mono 6.8 on x64
  (local): 1,024 chars narrowed in 5,400 ns with `Vector.Narrow` against 550 for the 8-byte loop, widened in 6,700
  against 400; `Vector.EqualsAll` inlines to `Equals` and is fast (the check before Narrow in 120 ns); an array of
  1,000 padded 16-byte structs serialized in 8.4 to 9.2 µs with `Vector<byte>` masks against 11.8 to 13.4 with ulongs
  (36 to 40 with `Unsafe.ReadUnaligned` loads, see `optimize`). Test a new operation on Mono with
  `MONO_VERBOSE_METHOD=<method> mono app.exe` (prints the IR, "SIMD intrinsic ..." per accelerated call, and the
  machine code through objdump) before gating it on.
- Offset a `ref byte` by a value that can be negative only with `Unsafe.AddByteOffset(ref x, (nint)offset)`, never
  `Unsafe.Add(ref x, intOffset)`. Why: classic Mono's JIT, once the helper inlined across assemblies into generated
  code, mishandled the negative `int` offset and dereferenced a wild address; the interpreter and
  `--optimize=-all` were right and no single `-O` flag fixed it, so the bug hides from every quick check. Evidence:
  #355 PR 3's run cursor (`NinoRun.Skips`/`WriteKey`, `NinoRuns`' key reads): on Mono 6.8 x64 a dictionary entry puts
  the key at 8 and the value at 16, so the key's offset from the value is -8, and every `Dictionary<K, Shape>` case of
  `Nino.RuntimeTests` died with SIGSEGV in the generated `WriteRun` (lists and sets, with positive offsets, passed);
  with `(nint)` byte offsets Mono's output matched .NET's, also under `MONO_GC_DEBUG=verify-before-collections`. It came
  back in the regions of the item loop (#631: `at - length - 4` turns negative once a string has moved the cursor), and
  only Unity's editor tests crashed, since no case of `Nino.RuntimeTests` had a region: it has now (`RtTolerant`,
  `RtKeyed`). Search a changed write path for `Unsafe.Add(ref` with a subtraction, and run Mono (`platforms`, the table).

## Unity and IL2CPP

- No module initializers on HybridCLR: registration goes through the generated registration calls.
- Never decide anything at run time from custom attributes on generic parameters: IL2CPP keeps none (Unity 2022.3 and
  6000.3 players: `typeof(UnmanagedFormatter<>).GetGenericArguments()[0].IsDefined(typeof(NinoRawAttribute))` is
  false, true in the editor's Mono), so the resolver bound the raw list formatter to `List<(byte, long, int)>` and the
  player could not read CoreCLR's bytes (unity.yml run 41270331318). `NinoParameterMarks` falls back to registered marks
  there: Nino.Core registers its own formatters', and each generated registry (its static constructor, before
  `NinoRegistry.Add` hands the assembly's `[assembly: NinoFormatter]` registrations to the resolver) those of the generic
  formatters its assembly registers (`FormatterRules.OwnMarks`; Unity's `UserRawFormatterIsBoundByItsMarks`). Any new
  mark on a type parameter goes into both. A check over attributes on types or members is fine.
- Never throw from the static initializer of a generic cache the top-level calls name (`NinoLayout<T>`, `NinoRaw<T>`,
  `NinoTopFormatter<T>`): Mono runs a `beforefieldinit` class's initializer when a method naming it is compiled, not
  when the field is read, so a refusal there escapes as `TypeInitializationException` from code that never took that
  branch. A `NotSupportedException` thrown by `NinoLayout.Create` for `Vector<T>` reached `NinoSerializer.Serialize`
  through `NinoRaw<T>`'s initializer on Mono 6.14 (`runtimes/csharp/tests/Nino.RuntimeTests`, net472), while CoreCLR threw it from the
  resolver as meant. Give such a type a layout that is neither raw nor sized, and throw where its formatter is
  resolved (`NinoReflection.RefuseHostSizedVector`) and, for code that skips the resolver (a hand-made
  `UnmanagedFormatter<T>`, `Writer.Write<T>`), on the layout's converted paths behind a `static readonly bool`
  (`NinoLayout<T>.HoldsHostSizedVector`): a JIT constant, folded away on canonical types (`asm.py compare`: no method
  changed), where the layout of no size threw `NullReferenceException` before.
- Never assume a struct's memory follows `[StructLayout(Pack = n)]` under IL2CPP: `Pack` there lowers the alignment
  of primitive fields (`long`, `double`, `float`, enums) and of a struct that has its own `Pack`, but never of a BCL
  struct field (`DateTime`, `decimal`, `Guid`, `TimeSpan`, `DateTimeOffset`), which keeps its natural 8, in code made
  for the type and in generic structs alike. `Size`, `Explicit`, `Auto`, `fixed` buffers and `CharSet` lay out as on
  Mono (the `LayoutShapes` sizes, unity.yml run 44097003122, the same on 2022.3 and 6000.6: Pack 1 over every leaf 70
  bytes on Mono and 96 on IL2CPP, `PackedPair1<DateTime>` 9 and 16, `PackedPair1<long>` 9 on both). IL2CPP on 6000.6
  also refuses to load an `Explicit` struct whose struct field lies at offset 1 (`TypeLoadException` "Invalid field
  offset"; 2022.3 loads it), so such a type cannot be used there at all. Measure the layout on the running runtime
  (`NinoLayout`, which converts where memory and the canonical layout differ), never from the declaration. The
  benchmark's `SimpleStruct` (`int` + `DateTime`, `Pack = 4`) is 12 bytes with its `DateTime` at 4 on CoreCLR and Mono,
  and 16 bytes with it at 8 on IL2CPP (Unity 2022.3 and 6000.6 players, unity.yml run 44063778182); its `T?` is 24 bytes there. Nino.Core writes the
  canonical 12 bytes from it, and the reads that lost 4 bytes and wrote past a value are #378. The generator's
  `RawLayout.IsPortable` measures both of its models with `Pack` applied, so it calls such a struct portable and
  generated code copied it as raw memory where it is a member (#378, fixed in fe7aff6f). Never let NUnit format a
  list of failures in the IL2CPP player (`CollectionAssert.IsEmpty`): it crashed there (SIGSEGV in
  `MsgUtils.FormatCollection`) and lost them; log each failure in its own line as it is found and fail with one
  string. A new layout form gets a
  case in `LayoutShapes` (BclFixtureTypes.cs), which Nino.RuntimeTests (.NET, Mono) and Unity's
  `StructLayoutsWriteCoreClrBytes` (editor and IL2CPP player) check against CoreCLR x64's bytes, each shape alone,
  nullable, in collections, inside a struct and as a member of a `[NinoType]`; the Unity test logs every shape's
  `SizeOf<T>` and `SizeOf<T?>` on the runtime that runs it. No Unity document states the rule: libil2cpp's own
  `FieldLayout::LayoutFields` applies `Pack` (`min(alignment, packing)`), but it places only generic instances; a
  non-generic type's offsets are those of the C++ struct il2cpp.exe writes, which the C++ compiler lays out, so check
  a generic struct with `Pack` (`PackedPair1<T>`) apart from a plain one. Burst gets `Pack` wrong as well: it reports
  another size than C# and Mono for a struct whose `Pack` under-aligns a field (Unity issue 21013, UUM-143671; Burst
  1.8.13 and 1.8.29, fixed in 7000.0.0a17, open for 6000.6 and 6000.7 in Nov 2026). Nino's kernels take bytes and
  offset tables, never such a struct, so pass Burst only bytes, never a user's packed struct type.
- Never build a formatter at run time for a generic struct (`T?` included) that holds a packed struct on IL2CPP:
  libil2cpp computes a generic instance's field offsets itself (`FieldLayout::LayoutFields`), which reflection and
  fully shared generic code use, and they differ from the C++ struct compiled code uses (unity.yml run 44102730242,
  both Unity versions: `Around<PackedIntDateTime4>`'s `B` at 8 compiled and 4 by reflection, `Around<PackedPair1<long>>`
  at 1 and 8; a `PackedPair1<long>?` built in shared code got its value at 8 of 10 bytes and the player's heap broke).
  `NinoReflection.Il2CppSplitLayoutIn` finds such types and the resolver and `NinoFormatterCache.Build` refuse them
  with `NotSupportedException` (Il2CppSplitLayoutTests pins the rule; Unity's `StructLayoutsWriteCoreClrBytes`
  requires every shape that read wrong bytes to be refused through generic code, and nothing refused on Mono). Never
  measure such a struct by reflection for a generated formatter either: compiled code copies the C++ layout, so the
  generator's `SplitLayouts` (the same rule over symbols; keep the two in step) registers, in the registry's static
  constructor, the offsets compiled code takes (`NinoLayoutOffsets.Register`, `Unsafe.ByteOffset` of each field;
  `RegisterNullable` for `T?`), `NinoLayout` measures from them, and a top-level call of a raw value holding one
  registers its formatter so it is compiled code too (the owner's rule: what v3 supported must not throw; Unity's
  `SplitStructsNamedInCodeWriteCoreClrBytes` and `SplitHolder` check it; Il2CppSplitLayoutTests checks that the
  tables lay out as reflection does on CoreCLR). A struct the generator cannot name every field of stays refused
  (`NinoLayout.Info.Il2CppSplit`); `docs/pitfalls.md` tells users what to do. Probe a layout question in the
  player by logging `Unsafe.ByteOffset` of a field (compiled) next to the first byte `FieldInfo.GetValue` returns from a
  box filled with each byte's offset (reflection).
- Know why IL2CPP splits these layouts, from libil2cpp's source (HybridCLR's mirror focus-creative-games/il2cpp_plus,
  branches `2022-main` and `6000.3.x-main`, identical here): two IL2CPP bugs, not Nino's.
  (1) `vm/GenericClass.cpp` `GenericClass::CreateClass` never copies `packingSize` from the generic definition, while
  `vm/Class.cpp` `LayoutFieldsLocked` passes `klass->packingSize` to `FieldLayout::LayoutInstanceFields` (packing
  applies only when above 0, `metadata/FieldLayout.cpp:179`): every generic instance is laid out at run time as if
  it had no `Pack`, and il2cpp.exe's C++ struct (`#pragma pack`) keeps it (`PackedPair1<long>` 9 compiled, 16 at run
  time).
  (2) A non-generic struct takes size and offsets from il2cpp.exe's metadata but its `minimumAlignment` is computed
  at run time with its `Pack` (4 for `PackedIntDateTime4`), while its C++ struct keeps a `DateTime` field 8-aligned
  (alignment 8, 16 bytes): a generic struct holding it is laid out with alignment 4 at run time and 8 in C++
  (`Around<PackedIntDateTime4>` 24 against 32, `HoldsPacked?` 36 against 40).
  An array takes the run-time size (`ArrayMetadata.cpp`: `element_size = Class::GetArrayElementSize`; `Array.cpp`
  `NewSpecific` allocates `n * element_size`) and compiled code indexes it with the C++ `sizeof`, so where the C++
  struct is larger compiled code writes past the array: the heap corruption the IL2CPP player crashed on (run
  44123790941; Unity 2022.3.62f2 and 6000.6.9f1 log the same sizes; Array.Copy moves other bytes, run 44129906923).
  Never refuse these arrays (the owner's rule: a struct with StructLayout must stay usable): allocate every array
  Nino creates of such a type with enough memory for compiled code and set its length back
  (`NinoElementLayouts<T>`, `NinoUnsafe.NewArray`, `ListAccess.Create`; `Il2CppArray::max_length` is the word after
  the header's `bounds`), and read users' arrays as compiled code laid them out. Never build such an array in a test
  on IL2CPP where its compiled elements are larger (`LayoutShapes.ElementsFit`): the test itself writes past it. Measure the
  run-time element size with `Marshal.UnsafeAddrOfPinnedArrayElement` (it is `il2cpp_array_addr_with_size` with
  `il2cpp_array_element_size`) next to `Unsafe.SizeOf<T>()` in code compiled for `T`; in shared generic code
  `sizeof` is the run-time size (`il2cpp_codegen_sizeof`, `stack_slot_size`) and the two agree. Read libil2cpp in
  il2cpp_plus before guessing how IL2CPP lays something out; #378 holds the report for Unity.
- Expect an unaligned load to crash Arm32 IL2CPP players (Android ARMv7), as it crashed Arm32 .NET: IL2CPP compiles
  the C# as written, and an unaligned `long`, `double` or `float` access becomes `ldrd`/`vldr`, which fault (K4os.LZ4
  issue 40, Unity Addressables IN-40828). Read and write through `Unsafe.ReadUnaligned` / `WriteUnaligned` or byte
  copies wherever an offset can be unaligned (`layouts.md`, unaligned fields by reflection; `emulation.md`, Arm32).
- Debug an IL2CPP-only failure in the benchmark player (unity.yml with `benchmark`, `-ninoBenchmark`), since CoreCLR
  and Mono cannot show it: log each fact in its own line as soon as it exists, the memory first, before any Nino call,
  because a write past a value corrupts the heap and the player crashes (SIGSEGV, or NUnit's `StringBuilder` failing)
  before later output or the results XML is written. Read the lines from the artifact
  `test-results-unity-<version>/player/standalone-player.log`, not the job log. Never read Nino.Core's internal
  generic statics by reflection there (runs 44019990430 and 44063778182 lost their results to crashes).
- IL2CPP has no `Reflection.Emit` and shares generic code: no runtime code generation, and the mirror-class rules of
  `runtime-internals` (static code only).
- WebGL had no Burst until Burst 1.8.26 (Web) and Unity 6000.6 (WebAssembly64), which run no kernel of Nino's (next
  bullet but one): Burst compiles jobs with LLVM into a native library the player calls, and the WebGL player (IL2CPP
  to C++, Emscripten to one wasm module) has no slot for it, so `[BurstCompile]` is ignored there and the code runs as
  IL2CPP output (Unity staff, discussions.unity.com/t/burst-for-webgl/849368, 2021-2024: not on the roadmap). IL2CPP has
  no `System.Runtime.Intrinsics` either. WebGL's kernels are therefore C (`Packages/.../WebGL/nino_wasm.c`, a source
  plugin Unity's Emscripten compiles into the player, called through `[DllImport("__Internal")]`), with SIMD only under
  `__wasm_simd128__`: Unity 6's "Target WebAssembly 2023" (`PlayerSettings.WebGL.wasm2023`, Unity 2023.2+) compiles the
  whole player, plugins included, with `-msimd128`. Unity 2022.3 has no such setting and supports Safari 15+ (its WebGL
  browser compatibility page), while wasm SIMD needs Safari 16.4 (caniuse "wasm-simd"; MDN browser-compat-data
  `webassembly.simd`): a 2022.3 player built with SIMD would not load there, so Nino never turns it on; a project may
  (`--compiler-flags=-msimd128` in Additional IL2CPP Arguments reaches the plugin's compile too). Write the C with
  Clang's vector extensions and `__builtin_wasm_*`, never `#include <wasm_simd128.h>`: 2022.3's Emscripten 3.1.8 sysroot
  has a wrapper of it whose `#include_next` finds nothing in Unity's LLVM, and the build fails (`fatal error:
  'wasm_simd128.h' file not found`, unity.yml run 40717516438); with vector extensions the 2022.3 player builds, loads
  in Chrome and passes (run 40735278928). The WebGL player collects garbage only between frames: a test or benchmark
  that allocates must yield a frame now and then (a coroutine), or the heap fills within one frame (`OOM`, then "memory
  access out of bounds").
- The Burst kernels (`runtimes/csharp/src/Nino.Unity/Packages/com.jasonxudeveloper.nino/Burst/NinoBurst*.cs`) write the same bytes as
  Nino.Core; their golden-bytes tests (`Assets/Test/Runtime/Burst/BurstKernelTests.cs`) change with any wire-format
  change (`wire-format`).
- Treat every Burst version as a new platform: the same kernel source compiles differently from one Burst to the next,
  so test each in its own `if` per instruction set whose block only calls and returns (`NinoBurst.Vectors.cs`, the
  header: never `Arm.Neon.IsNeonSupported || X86.Sse2.IsSse2Supported`, never code after an ISA block that another
  path reaches), keep every kernel under `NinoBurst.SelfTest` (each one through its pointer against Nino.Core's scalar
  code at registration; one that throws or differs is left out with a warning naming it and the Burst version), and
  give each Burst major the package supports a row in unity.yml (`audit-ci`) before the package claims it. Why: Burst's
  `CheckIntrinsicUsageTransform` (identical in 1.8.29 and 2.0, decompiled from each) marks each block with the
  instruction set of the first IsXxxSupported edge that reaches it (its visited set compares any two known sets as
  equal, so a second edge is ignored) and replaces a block marked with a set the target lacks by `throw null`, which
  surfaces as `burst_abort` / "This Exception was thrown from a function compiled with Burst" (InvalidOperationException,
  no message). Under Unity 6000.6's built-in Burst 2.0 (`Editor/Data/Tools/Burst`, the compiler now a .NET 8 process
  `bcl.dll` where 1.8 compiled in the editor's Mono) the vector block of `Narrow`'s `(Neon || Sse2) && length >= 16`
  kept Neon on Windows x64: every [NinoType] string of 16 chars or more threw (rc.9 user report); Burst 1.8's editor
  passed the same code, and standalone Burst 1.8.21 had already aborted the old combined Interleave32 guard on Linux
  x64 (97f686ff). In players Burst aborts the process on a throw, so the self-test catches only wrong bytes there:
  the form and the CI rows are what keep throws out. Unity 6000.6 also turns Burst on for Web (WebAssembly64) and
  Burst 1.8.26 for Web players: the kernels' `InstructionSet` returns 0 there and nothing registers, Nino.WebGL's C
  kernels stay the Web path.
