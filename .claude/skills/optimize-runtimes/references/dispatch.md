# Direct calls and reuse branches outside .NET

Part of the `optimize-runtimes` skill: the owner's rule of no dispatch per element in Go, Rust and TypeScript, and
keeping the read-into paths' checks off the fresh read. Read it before writing a collection loop, a class body
call, a helper that takes a function, or a `read_into` / `deserializeInto` path.

## Dispatch

- Call the element's code directly in every collection loop, never through a func value, an interface method or a
  shared helper given a closure (the owner's rule: no virtual dispatch on a serialize or deserialize path). Go: a
  generic helper that takes `read func(*Reader) T` is not inlined, and GC-shape stenciling would pass a dictionary
  anyway, so each element is an indirect call the compiler can neither inline nor see through; a type parameter with
  methods does not help either (types of one shape share the dictionary's indirect call). nino-gen's Go helpers
  write their loops (`read_loop`, `write_loop` in `Templates/go/types.sbn`; `go tool objdump` shows `CALL ...ReadBag`
  where it was `CALL CX`). Runners (4225c20 against main 78ceaa1, go#12, 12 rounds a job, medians of jobs against
  main-vs-main floors within 0.98-1.02): a `string[]` read through `nino.ReadStrings` instead of `ReadSlice(r, 1,
  (*Reader).String)` took 0.74 of the time on EPYC 7763, 0.80 on 9V74, 0.82 on Xeon 8573C, 0.86 on 8370C, 0.91 on
  Neoverse-N2; mixed and [NinoUtf8] strings 0.95-0.97; 1M records read 0.92 on EPYC 7763; SimpleClass serialize
  0.94-0.97 on every CPU but EPYC 7763 (1.015, n=12, where the unchanged machine code of `WriteStrings` moved 1.008
  in the same jobs). One case held past its floor: 1M records serialize took 1.20 of the time on Xeon 8573C (4 jobs of 12 rounds,
  1.19-1.25, floor 0.975-0.996) while main with only the records loop written out took 0.955 (bcbbcbe, one job) and
  the change without it 1.02 (31b8e79); calling the class body directly removed it (below). A loss that holds is
  fixed, not filed as layout, however the controls point. Rust needs nothing of the kind (generics are monomorphized; `dyn` only on the
  deferral path past depth 128), nor does nino-gen's TypeScript (a function per collection shape, subtypes by a
  `switch` on the id or the constructor). Class bodies and dictionary key checks went the same way (414a0a28): `Reader`/`Writer.EnterBody` and `ExitBody` open a
  body in place (`BelowInlineDepth` where nothing in it checks the depth: inlining-gc.md) and fall back to
  `ReadClassInto`/`WriteClass` from 128 open bodies, and `nino.CheckUniqueKeys` checks
  the pairs once; 1M records then read in 0.93-0.96 of the time on EPYC 7763, 9V45, 9V74 and Neoverse-N2, and the
  Xeon 8573C loss above went to 0.947 of the old base (one job of 12 rounds). Sets followed with `nino.CheckUniqueValues` (no bench case
  holds a set, so no runner number). Still dispatched by design: tracked classes, generic type arguments (Go `NinoArg`, TypeScript codec objects) and the struct-tag
  path (a plan of closures).
- Rust: a sealed class's forwarding methods with `#[inline]` (`nino::sealed_read!` / `sealed_write!`, as the derive
  had them and the template did not) read records-1000 2.0-4.3 % and wrote it 2.0-9.2 % faster on EPYC 7763, 9V45 and
  Neoverse-N2 (run 41042990902; floor -2.1 to +0.7 %).
  A raw struct's impls followed in round 129 (`nino::raw_read!` / `raw_write!`, the derive's code with `#[inline]`;
  the template's had none): in the release build of `tests/generated` the standalone raw `read`/`write` symbols are
  gone and their callers inline them (no runner number yet: the benches' `Point` uses the macros since).
- Set Rust's `MAY_DEFER` exactly, from what a type can hold (`CodegenModel.OpensBodies`), never `true` to be safe: with
  it every container around the value marks and trails the bodies that may be deferred past depth 128, an element at a
  time. A collection of itself (`Tree(Vec<Tree>)`, #381's `SelfTree`) read 16 % slower with a constant `true` and as
  fast as before with the exact flag (Criterion's `compare`, local Arm64, a decision only). It cannot be a constant
  expression over the value's own type there (a const cycle), so nino-gen writes the answer. The derive sees one type
  at a time and cannot (#636): the type itself adds nothing to its constant, a type held inline gives its own (it
  cannot lead back), and only another user type behind a collection or a `Box` is `true`, which costs a list of such
  structs a mark and a trail an element. No bench type is one; before widening what is `true`, check that again.

- Generate a direct fixed-stride fallback when `TryReadRaw` or `TryWriteRaw` declines a Go layout. Apple Arm64
  disassembly of the padded Gappy and Marked fixtures had direct decode and encode calls on the fallback.
  Keep the exported callback helpers available for callers that supply their own codecs.
- Keep structural composite-key discovery outside Go's scalar and string duplicate loops. When the initial #353
  implementation sent all keys through the shared cache and added a byte-size test to the string loop,
  [44339615693](https://github.com/JasonXuDeveloper/Nino/actions/runs/44339615693) measured the eight-int control
  15 % higher on Neoverse-N2. Caching only the composite field walk and restoring the string probe brought both
  controls within 2 % by median on that CPU ([44347813411](https://github.com/JasonXuDeveloper/Nino/actions/runs/44347813411)).
  The bytewise path still uses the reader's shared seeded table and bounded probing. Prepare generated duplicate
  checks in package initializers, shared by key type across set and dictionary helpers; primitive-entry readers
  know the key width and distinguish integer `K(1)/K(2)` from floating point at compile time.
  In [44451141322](https://github.com/JasonXuDeveloper/Nino/actions/runs/44451141322), eight-element Guid sets and
  maps took 6–10 % and 5–7 % less time on sampled x64 CPUs and stayed on par on Neoverse-N2. The 1,024-entry Guid
  map, eight-integer and 1,024-string controls were within 2 % by CPU median.

## Reuse branches

- Keep reuse branches off the read path of a new value: share the body, not the dispatch. Reading into an existing
  value (`deserializeInto`, `ReadXInto`, `read_into`) shares each type's body with the plain read, but a member that
  holds nothing goes straight to the plain read (`v.m == null ? readX(r) : into`), and a slot's switch and a
  collection's loop keep a fresh form without the reuse checks. TypeScript with one switch and one helper for both
  (`read: (r) => XCodec.readInto(r, null)`, helpers taking an optional `cur`) took Player deserialize 4-9 % and Zoo
  7-8 % longer in Chromium (run 40961396786, n=9-30); with the fresh forms back, on par (40969410249). Reading a
  struct member into the instance its class's initializer already made, instead of a second one, made Mesh
  deserialize 8-24 % faster. Go kept its slots' and sealed classes' plain reads (with 414a0a28's direct body calls)
  and read lists through the into loop: on par (40976827882, geomean within 0.8 %); Rust's `read = Default +
  read_into` was on par too (40925188020).

## Unions

- Judge a C# union's generated code against each language's closest form of the same data, case by case, on both
  architectures: Rust's serde enums (rmp-serde, bincode, postcard, serde_json), TypeScript's MessagePack and JSON of
  the same plain values; Go has no competitor, since none of its libraries reads a Go interface union back (struct
  tags, msgpack, JSON and gob each fail; the harness says why). Why: nino-gen writes a union three ways (#327), a
  plain TypeScript union when values tell the cases apart and a tagged `{ case, value }` one otherwise, a Go class case
  as the type itself and every other case as a wrapper struct, a Rust enum, and each costs differently. The first
  runner numbers (runtime-ab runs 44220042959 and 44235292415, d9a715b9, PolymorphicTest's UnionArray and
  TaggedUnionArray, 1,000 values each): Rust nino serializes 2.3-2.6x faster than postcard but deserializes 1.11-1.23x
  slower than postcard and bincode (Xeon 6975P-C, Neoverse-N2); TypeScript (Node) leads MessagePack and JSON in every
  row but the plain union's serialize on Neoverse-N2 (43.9 µs against JSON's 38.5; on AMD EPYC 9V45 23.1 against 27.6),
  and the tagged union is the faster form (12.1 µs serialize, 7.5 deserialize against 23.1 and 13.0 on EPYC 9V45, with
  fewer and smaller values); Go deserializes in about three times its serialize time (35.7 against 11.9 µs, EPYC
  9V74) with an allocation per non-int case (808 for UnionArray). The gaps are #387.
- Use direct TypeScript values for the first case of each runtime test. Keep the tag on later cases sharing that
  test and cases without one. An int and a short can hold the same number, so choose the direct case by declaration
  order and keep the other case's tag even when its value lies in both ranges. The official tagged array reads
  333 tagged objects for 1,000 elements. In [44458051073](https://github.com/JasonXuDeveloper/Nino/actions/runs/44458051073),
  its write took 14–16 % less time on the sampled x64 CPUs and 20 % less on Neoverse-N2. Tagged reads took about
  12 % less time on the AMD CPUs and 17 % less on Neoverse-N2. The Xeon read and ordinary union cases stayed on par.
  V8 inlines the 124-byte tagged reader and 235-byte tagged writer into their collection loops.
- Construct the Rust union variant directly in its read, and record a deferred trail only for cases that can open
  deferred bodies. Against 44d49866 on runtime A/B 44333395182, `UnionArray` / `TaggedUnionArray` deserialize
  medians fell 38 % / 51 % on EPYC 9V74, 43 % / 55 % on Xeon 6975P-C and 33 % / 44 % on Neoverse-N2.
  Both serialize controls stayed on par. Count struct depth around each non-null case, including a failed read.
- Measure the whole Rust enum array before storing a boxed class inline. In the `UnionArray` probe, moving
  the sealed class into the enum removed a box per class case and expanded the 64-bit stride from 24 to
  40 bytes. In [44458051073](https://github.com/JasonXuDeveloper/Nino/actions/runs/44458051073), the actual read
  took 31–33 % more time on the sampled x64 AMD CPUs and 36 % more on Neoverse-N2. The unchanged tagged read
  stayed on par on both architectures. Keep the box for the measured class variant.
- Reserve the case ID and fixed payload together in TypeScript union writers. Use the same offset writer and padding
  policy as other fixed shapes. On runtime A/B 44333395182, Node's `UnionArray` / `TaggedUnionArray` serialize
  medians fell 17 % / 22 % on Neoverse-N2. The plain union wrote its 1,000 values in 37.1 µs against JSON's 38.8 µs
  on that CPU, within 5 %. The sampled x64 medians fell 10–14 % / 17–23 %.
- Use pointer cases for generated Go union values that would allocate an interface box. Before the pointer change,
  `go build -gcflags=-m ./model` reported escapes for `UnionValueInt32`, `UnionValueInt64`, `UnionValueUnionPoint`,
  `UnionTaggedInt32` and `UnionTaggedInt16`. Keep one-pointer wrappers such as the string case and wrappers using
  static storage such as byte cases as values. A case's concrete type is part of its generated Go API.
- Allocate existing pointer class cases in small typed blocks owned by one union sequence decode. A retained class
  pointer keeps its block of up to eight slots alive, and a later read cannot reuse them. On
  [44451141322](https://github.com/JasonXuDeveloper/Nino/actions/runs/44451141322), Go `UnionArray` dropped from
  808 to 636 allocations on x64 and Arm64. The Neoverse-N2 read took 7 % less time and its same-revision control
  shifted less than 1 %. The allocated bytes rose by 0.4 %, and tagged reads and the write controls stayed on par.
- Give a collection local typed blocks per pointer case. Allocate through the reader's capacity budget and use
  smaller blocks for cases with variable-size payloads. The earlier experiment with immutable value blocks and
  reflection cut the tagged probe's allocations from 581 to 54, but tagged reads took 19–27 % more time on the
  sampled x64 CPUs and 11 % more on Neoverse-N2.
  With typed pointers in [44458051073](https://github.com/JasonXuDeveloper/Nino/actions/runs/44458051073), the
  official `UnionArray` and `TaggedUnionArray` cases dropped from 808 to 77 and 582 to 43 allocations. Median reads
  took 12–15 % and 9–20 % less time on the sampled x64 CPUs, and 22 % and 16 % less on Neoverse-N2. The linked
  benchmark readers on both architectures lost the five `runtime.convT*` calls for those cases.
  Keep the slab's `next` as it is and its block limits at 32 fixed-size and 8 variable-size slots: after the
  pointer cases, GC (`scanobject`, write barriers) and string reads take most of a union read's profile, not `next`.
  A `next` that advances an index (no slice store, so no write barrier) with its growth in a `//go:noinline` method
  measured on par locally (UnionArray 28.6 against 28.4 µs, TaggedUnionArray 18.8 against 19.2, `-count 6`), and the
  shaped method stays out of line anyway (cost 88-89 against the budget of 80: the dictionary call). Blocks of
  256 / 64 slots took 4-7 % longer locally (more bytes to clear and scan: 39.4 against 36.6 KB per UnionArray read).
- Keep TypeScript's direct union cases without a tag. Every value carrying its case (a wrapper, or a class with a
  `case` field) costs an object per number, string or array, which is the allocation #387 removed; a generated class
  cannot carry one either, since one class can be a case of several unions. Users narrow a direct case by its runtime
  test (`typeof`, `Array.isArray`, `instanceof`) and a tagged one by `case`; the union's generated comment lists each
  direct case's test (docs/codegen.md, C# unions).
