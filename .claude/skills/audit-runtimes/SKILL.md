---
name: audit-runtimes
description: "Audit Nino's runtimes outside .NET (runtimes/go, runtimes/rust, runtimes/typescript) and nino-gen (runtimes/csharp/src/Nino.Codegen), which writes code for them - safety on hostile input, speed against each language's competitors, SIMD beyond strings, allocation, idiomatic API, parity with .NET's bytes and limits, and the templates against the hand-written samples. Use when changing a runtime or a template, when a runtime is slower than a competitor or than the previous main, or for a runtimes review. Triggers: Go runtime, Rust runtime, TypeScript runtime, TS runtime, runtimes/go, runtimes/rust, runtimes/typescript, nino.ts, runtimes/csharp/src/Nino.Codegen, nino-gen, Templates/*.sbn, NINOGEN*, cargo, go test, npm test, wasm, benchstat, criterion, Go 运行时, Rust 运行时, TS 运行时, 代码生成."
metadata:
  internal: true
  triggers: "Rust, TypeScript, Golang, go rust, go/rust, 三种语言, 四种语言, 其他语言, 各语言"
---

# Runtimes audit

Each runtime's rules are in its `AGENTS.md` (`runtimes/go`, `runtimes/rust`, `runtimes/typescript`) and nino-gen's in
`runtimes/csharp/src/Nino.Codegen/AGENTS.md`: read the one you touch in full. This skill is the checklist across them.

## Parity with .NET

- The same bytes for every value (the conformance corpus round-trips), the same rejections (every malicious case and
  truncation), the same depth counting and deferral, the same caps on lengths and allocations (`audit-security`).
- Stricter than .NET is allowed, looser never; each stricter check is listed in the runtime's README.
- Take what a layout does not publish about the canonical layout (spec §5.2: a raw type's alignment, which sets a
  `T?[]` element's padding, §6.2) from Nino.Core's own algorithm, never from a rule of nino-gen's or a guess from
  offsets: nino-gen links `NinoLayoutCore.cs` (`Model/CanonicalLayout.cs`, `RawStructModel.Align`), and Rust's
  `nino::Raw::ALIGN` is that alignment (Int128 16). Why: r104 found a sequential-only rule and an offset guess capped
  at 8 that missed value tuples' auto layout and Int128: `Box<Cell?[]>` of a struct holding a `(byte, short)` wrote a
  14-byte stride where .NET writes 16 in all three languages, and Rust's `RawNullables<i128>` 24 where .NET writes
  32. Pin such a value against bytes .NET writes (`Shapes.Strides`: ModelTests, and each runtime's shapes test), not
  a round trip, which agrees with itself.
- Teach nino-gen every .NET type that is given an existing encoding, and prove it against bytes .NET writes:
  nino-gen resolves an encoding against the member's .NET type by name (`CodegenModel.Value` for `nullable`,
  `CodegenModel.Raw` for a nullable in raw memory, `ArgumentEncoding` for a type no layout describes: the next
  bullet), and so do Rust's `tests/conformance/gen.py` and Go's struct tags
  (`ninoNullableName`), so the same encoding under a new type name has no form there, or the wrong one. Why:
  `NinoNullable<T>` was first published as `T?`, and nino-gen left every type holding one out of all three
  languages (NINOGEN002) while `nino-gen inspect` failed with "has no decodable form" (#285). Since #297 it is a raw
  struct wherever it is, published with the text of a `T?` in raw memory, the value at `T`'s size
  (`raw(2S){hasValue:bool@0:raw(1),value:T@S:...}`): what tells the two apart is the type's name alone where `T` is
  as large as its alignment, and they differ in what a reader rejects (zeros above the presence's first byte and in
  an absent value, as .NET's untrusted mode: `ValueModel.Clean`; a `T?`'s padding and absent value come from memory
  as they are) and in the type each language gives it (Rust `nino::NinoNullable<T>`, whose codecs go by the type;
  Go `nino.NinoNullable[T]`, a value; TypeScript the alias `NinoNullable<T>` of `T | null`: the bullet on a type for each encoding, below). The proof is the IR (`ModelTests.NinoNullableIsItsMemoryWhereverItIs`), the generated members
  (`TargetTests.NinoNullableIsGeneratedInEveryLanguage`), .NET's bytes read by `nino-gen inspect`
  (`ReadsNinoNullableWhereverNinoCoreWritesIt`) and pinned in each runtime's shapes test (`NinoNullableArgsHex`,
  where no layout describes the type arguments), the corpus's `ninonullables-*` cases with their `untrusted` ones,
  and a twin for the part that is the same bytes: runs of a narrow `T` declared both ways (`NinoNullableRuns` and
  `NullableTwins`, `ninonullable-runs-from-nullable`).
- Work out the encoding of a value no layout describes (a whole payload: `--roots`, `inspect --type`; a type argument;
  a union's case) in one place, by the rules `NinoFormatterResolver` finds a formatter with and in their order
  (`Model/CodegenModel.Formatters.cs`), never by a case for one type; what a rule leaves open (a formatter with code
  of its own, a collection Nino.Core cannot create, a SIMD vector) is refused with its reason (NINOGEN002). Why:
  `Vector4[]`, `T?[,]`, `Memory<T>` and a class derived from `List<T>` were each a gap of the list of types that stood
  there (#381). Two values are not written as a member of the same type is: a value tuple or `KeyValuePair` of raw
  items (raw memory as a member, item by item everywhere else) and a collection met among its own items
  (`type(itself)`). The proof is the text the generator publishes for the members of the test assemblies
  (`ModelTests.EncodingsWorkedOutAreThoseTheGeneratorPublishes`) and .NET's bytes
  (`InspectCommandTests.PayloadsNoLayoutDescribesAreReadAsNinoCoreWritesThem`, the integration tests' `RootCases`):
  add a new kind of value to them first.
- Ask the IR what a value can hold before a class body opens, never a walk of a target's own:
  `CodegenModel.Counted` (a struct or union body that counts toward the depth limit), `OpensBodies` (a value that can hold a
  class body: Rust's deferral flag), `Nests` (a body that must check the depth: TypeScript's and Go's) and `CountedLoop`
  (a collection of itself whose items' level is counted once, around the loop: both too). Why: three walks
  answered it differently, and Rust could not read a class held through a plain struct or a collection of itself past
  128 levels, nor did TypeScript stop where .NET does. Test a shape that nests at the last depth .NET reads and one
  past it (`GenericSamples.DepthLimits`), measured on .NET, not derived.
- Follow every way a struct leads back to itself when deciding what counts, a class included. Why: `Counted` stopped
  at classes, as `OpensBodies` and `Nests` rightly do, and a struct holding itself through a record was read to 513
  levels where .NET refuses the 257th, in all three languages (#618). The rule is spec §9.9's, one for structs and
  unions and for both generators (`TypeFacts.HoldsItself`, `CodegenModel.Counted`): change both or neither, and add the
  shape to `Shapes.cs`, where `ModelTests.DotNetCountsTheSameTypes` compares them.
  Regenerate the benchmark models too (`runtimes/{go,rust}/bench/generate.sh`): a changed count shows there
  (`SelfTree`), and only ci.yml compares them.
- Decide what depends on the whole type graph once the whole graph is built, never while a codec is being built. Why:
  a Go struct-tag codec still under construction has kind 0, which read as "raw value", so whether a struct was counted
  and how `[]T` was written depended on which type was asked for first. Test each root of a cycle in a fresh cache
  (`TestTagDepthLimits`).
- Give an encoding that depends on where a value sits a form for each place, in the IR and in every runtime, and
  pin each place against bytes .NET writes: a raw `T?` is a slot of a fixed size (`T`'s alignment plus its size) as
  the element of every sequence, grids and nested ones included, and a presence byte with the value when present
  as a single value (a member, a map's key or value, a pair's or a tuple's item: spec §6.2, §6.5). The layout says
  which (`seq(raw(8){hasValue...})`, `grid(2,raw(8){...})` against `nullable(raw(4))`); inside a type argument
  nino-gen works it out (`CodegenModel.ElementEncoding`), and Rust, whose codecs go by the type,
  needs a type for each: `Option<T>` the single value and `nino::NullableSlot<T>` the element of every container (a
  `Vec`, a `VecDeque`, a set, a `Grid`; one form for the slot: the list type `RawNullables<T>` it first had beside
  the element type was removed, the owner's decision). Why: when .NET made every sequence write slots (#295), `T?[]` and
  `List<T?>` were the only containers with the slot here: nino-gen read a `Box<HashSet<int?>>` as single values
  (`generic-nullable-arguments` failed in `nino-gen inspect`), and its Rust wrote a `HashSet<int?>` as a
  `RawNullables` (a `Vec`: no repeated element rejected) and an `int?[,]` as `Grid<Option<i32>, 2>`, single values
  where .NET writes slots. The proof is the IR (`ModelTests.RawNullablesAreSlotsInEverySequenceAndSingleValuesElsewhere`),
  .NET's bytes pinned in each runtime's shapes test (`NullableSlotsHex`, `NullableGridsHex`: a queue, a stack, a
  linked list, a sorted set, an interface, nested, a set inside type arguments, grids of ranks 2 and 3), the
  integration harnesses (`Samples.Slots`) and the corpus's `nullable-sequences`, `presence-nullable-set-*`,
  `presence-nullable-grid-*` and `length-nullable-set-single-values`. A shape added for one container kind can show
  a bug the corpus never reached: `List<Queue<int?>>` was the first list of lists read into in TypeScript, whose
  `readInto` did not compile (`values[i]` is not narrowed by a null check as `v.items` is: shapes.sbn `read_into`).
- Give each encoding of one .NET shape a type of its own in a language whose types can carry it, recognized by the
  type itself, and never pick the encoding of a host type from a layout's text: a type without a layout then has no
  way to say it. Why: Go held .NET's `NinoNullable<T>` as the `*T` of a `T?`, and struct tags read it as its memory
  only where a `NinoLayout` named `Nino.Core.NinoNullable<`, so a tagged type without a layout could not hold one at
  all, and a list of them was a pointer and an allocation an element. `nino.NinoNullable[T]` (a value: `HasValue`,
  `Value`; tags know it with or without a layout, and a layout naming the other nullable is a `TagError`) reads 1000
  of an `int` as one block (`ReadNinoNullables`) in 4.2 µs against 23.8 µs for the `[]*int32` it replaced and writes
  them in 1.4 µs against 3.3 µs, no allocation an element (748 to 1; local Xeon, `BenchmarkNinoNullables`, a decision
  only). TypeScript's types cannot carry a second encoding at run time without a wrapper object, so there it is a
  name alone (`type NinoNullable<T> = T | null`, the owner's decision), and Rust has `NinoNullable<T>` and
  `NullableSlot<T>`. The element of a `T?` sequence has the same three names everywhere (the owner's rule: the
  languages follow Rust's naming): Go `nino.NullableSlot[T]` (a value; `[]nino.NullableSlot[int32]` read as one
  block by `ReadNullableSlots` in 4.2 µs against 18.5 µs for the `[]*int32` it replaced, written in 1.5 µs against
  3.4 µs, 748 allocations to 1; `BenchmarkNullableSlots`, local, a decision only), TypeScript the alias
  `NullableSlot<T>`; a single `T?` stays `*T` and `T | null`. Struct tags take `[]nino.NullableSlot[T]` as the one
  way to hold slots: a `[]*T` is a single `T?` an element, and under a layout that declares slots a `TagError`
  (`variantElementNullable`, which picked the encoding from the layout's text, is gone). The proof is `TargetTests.NinoNullableIsGeneratedInEveryLanguage`, Go's `TestTagNinoNullable`
  (no layout and layout) and `TestNinoNullables` (each block against `NinoNullableAt` an element, every byte
  changed).
- Resolve a raw field's type from the layout when the name it publishes is canonical rather than declared:
  `DateTimeOffset` publishes `offsetMinutes` (an int at 0) and `dateTime` (at 8), which no runtime declares (.NET 10
  `_offsetMinutes`, .NET 8 a short), so reflection found nothing and nino-gen left every type holding one out
  (`CanonicalLayout.Known`, `FieldType`). A build passes nino-gen the reference assemblies, which lack .NET's private
  fields: through MSBuild every struct holding a `System.Numerics.Complex` was left out while the command line, given
  the runtime's assemblies, wrote it. Add a .NET struct to `Known` and hold one in `BuildTests`' `Reading`, which
  compares the two. A pointer field is nuint (8 bytes, zero-extended), not an unsupported reference.
  TypeScript keeps NINOGEN002 for a `DateTimeOffset` anywhere: its `Date` drops the tick and writes the kind as UTC
  (r104: bcl-raw-offset wrote `dc48` where .NET writes `dc08`). Lock such a mapping in ModelTests against bytes .NET
  writes (`HostDependentLeavesAreWhereNinoCoreWritesThem`) and with a corpus case every runtime reads.
- Type a value as nullable wherever .NET can write null there: a set's elements may be null (`HashSet<string>`
  holds one null: Go `*string`, Rust `Option<WideString>`/`Option<Utf8>`, TypeScript `string | null`), only a
  dictionary's keys never are (.NET throws on a null key and `NinoThrow.NullKey` rejects one on read). Why: r129 found
  nino-gen's Rust target typing set elements as map keys (`IndexSet<WideString>`), which failed every .NET
  `HashSet<string>` holding null (corpus case `collections-set-null`, `TargetTests.SetStringsMayBeNullDictionaryKeysNever`).
- Take what a layout does not publish from the .NET type, with the encoding Nino.Core's formatter for it writes, and
  refuse what that leaves open: a C# union publishes only its case types (`union(type(int),...)`), so nino-gen takes
  the cases from its one-argument constructors, their ids from their layouts or names, their values from
  `CodegenModel.RootValue` (a tuple or `KeyValuePair` item by item, as its formatter writes it), and leaves out a
  generic union (`CodegenModel.Unions.cs`). Why: before #313 the union encoding had no form (NINOGEN002 for every
  union and its holders) and `nino-gen inspect` reported valid union data as "unknown type id"; until #381 a case with
  a tuple was refused although its bytes are known (`Shapes.Assorted`, pinned in each runtime's shapes test as
  `AssortedHex`). What only a case holds (an enum, a raw struct, a grid) is declared like a member's.
- Run Go's struct tags over the types nino-gen writes, not only over the hand-tagged sample, and pin what they refuse
  with its reason (`TestStructTags` in `internal/generated/conformance_test.go`, after the package's
  `NinoRegisterTypes()`): a type the tags would read or write differently is refused, never mapped. Why: until #381 the
  tags ran on the sample's types only, and a generated raw struct holding a `DateTimeOffset` read wrong with no error
  (`bcl-raw-offset`: nested raw values were compared by size, not by their fields' offsets; `checkRawFields`). A C# union
  is refused for the same reason: its case keeps its own header behind the case's id, which a slot's id replaces.
- nino-gen refuses what Nino.Core no longer serializes even in a layout an older build published
  (`System.Numerics.Vector<T>`: `CodegenModel.IsHostSizedVector`, `Shapes.OldVector`).
- A C# feature users can declare is supported by each runtime and by nino-gen's templates, or reported as NINOGEN002
  naming the type, never generated code that reads differently.
- A rename of a runtime's API that no release carries gets no alias (`audit-naming`, "Output and applying").
- Each runtime offers .NET's API shapes in its own idiom, under the same concept names: a new value
  (`Serialize`), memory the caller owns and reuses (`Serialize(value, bufferWriter)` with a `NinoArrayBufferWriter`:
  TypeScript `serializeInto` with a `NinoWriter` and `reset`, or a `Uint8Array`; Go `Append` and `Writer.Reset`; Rust
  `serialize_into`), and `Exact` reads. Why: the owner wants them "the same as C#" in every runtime, and in Node a new
  `ArrayBuffer` per value adds up to full GCs (`benchmark`, "Keep only the running serializer's data live").
  Reading into an existing value (`Deserialize(data, ref value)`) is TypeScript `deserializeInto` (`NinoCodec.readInto`),
  Go `DeserializeInto` (`ReadXInto`) and Rust `deserialize_into` (`NinoRead::read_into`), with one read body per type:
  the plain read builds a new value and reads into it (`readX(r, v = new X())`, `ReadX` calling `ReadXInto`, Rust's
  struct `read` building `Default`), so a template change to a read path reaches both. The corpus tests read every
  valid case into the previous case's value and every hostile input into a valid value (same verdict as a fresh read).

## Safety

No input may panic, throw an unexpected error, read out of bounds, recurse without a bound or allocate out of
proportion (Go: sticky errors, no `recover`; Rust: the crate's lints, `unsafe` only in `src/simd.rs` with SAFETY
comments and Miri; TypeScript: bounds before allocating, `Map` for keys from the data). Fuzzers run on every change
to a read path. Rust has two fuzzers: the corpus mutation in `cargo test` (stable, CI) and coverage-guided
`runtimes/rust/fuzz` (cargo-fuzz, nightly, local): run the second for a read-path change too, with LeakSanitizer on
(a leak is a finding: `audit-security`, cyclic graphs). Round 103: its first run found that a cyclic `Shared` graph
leaked; after the arena per read, 11.1 million inputs of nino-gen's code and 6.3 million of the hand-written codecs,
nothing.

## Speed

- Each runtime leads every case of its `bench` against its competitors, on x64 and Arm64, judged per CPU on runners
  against the main-vs-main floor (`benchmark`). A bench that times one input over and over is not a fair lead: its
  parse cases must rotate their inputs, and each serializer runs with only its own data live (`benchmark`, "Adding a
  case").
- SIMD beyond strings where it measures faster (primitive blocks, bool validation, fixed-size records, transcoding),
  with the portable path kept and tested (Go `purego`, Rust without the features, TypeScript without WebAssembly).
- Hot paths: one bounds check per run of fixed-size members and per loop (the idioms per language are in
  `optimize-runtimes`, references/blocks.md), no reflection or boxing outside polymorphic slots, rare
  paths out of line (`//go:noinline`, `#[inline(never)]`), writing a value free of allocations.

## Templates (nino-gen)

- Logic in the IR (`Model/`) and each target's C# (`Targets/`), never in the templates, which only assemble text;
  a decision about the bytes goes into the IR once, for every language.
- What the hand-written samples do, the templates write (`runtimes/go/internal/sample`, Rust's conformance types,
  the TypeScript samples); the generated code is held to `audit-generated-code`.
- Every option is defined once in `Options.cs`; `build/Nino.Codegen.targets` and the integration tests agree.
- `nino-gen layouts` (`LayoutsCommand.cs`) links the layout baseline's format and rules from
  `runtimes/csharp/src/Nino.Generator/Common` (`LayoutBaseline.cs`, `LayoutRules.cs`): a rule changes there, for the analyzer, its code
  fixes and nino-gen at once, never in a copy here (`audit-analyzer`, the layout baseline).

- The code standard (`audit-code`: DRY, decoupled, clear) applies to these files, and redundancy in them
  (duplicated logic, dead code, two ways to do one job) is part of this audit; the sweep across layers is
  `audit-redundancy`.

- `nino-gen inspect` (`InspectCommand.cs`, `Inspect/`) interprets the IR; it never parses layouts or decides about
  the bytes on its own. Read UTF-16 text from the wire with `MemoryMarshal.Cast<byte, char>`, never
  `Encoding.Unicode.GetString`, which replaces lone surrogates with U+FFFD (spec §4.1 keeps them; `string-lone-surrogates`
  caught it). Raise the depth of `JsonDocument` (64) and `Utf8JsonWriter` (1000) for deep corpus cases, and run deep
  reads on a thread with a large stack.
- A `[NinoType]` added to `runtimes/csharp/tests/Nino.Codegen.Tests` (Shapes.cs, InspectTypes.cs) is in nino-gen's generated Shapes
  files unless every target leaves it out, and a keyed or version-tolerant one is in `LayoutsCommandTests`' baseline
  list: update that list with it. A type without the attribute lands there too once any test names a closed generic
  `[NinoType]` over it (`ClosedTypeScan` reads the whole assembly).
- Generate one member at a time when a target fails or a function nothing calls appears, and compile TypeScript with
  `--noUnusedLocals`: a kind of helper is registered for the shapes that call it (`TypeScriptTarget.Touch` decides as
  the template does). Why: a "read into" registered for a fixed-size tuple inside a list ended nino-gen with
  "Cannot get the member s.kind for a null object" on `(byte, long)?[]`, and one registered for a list a map, a set
  or a tuple holds was never called (`Samples.Ledger`).

## Proof

Each runtime's checks before committing (its AGENTS.md: vet/race/fuzz, fmt/clippy/test with `NINO_CORPUS`,
`npm ci && npm test`), the regenerated committed outputs (`NINO_UPDATE_GENERATED=1`), and runner A/B for speed.
