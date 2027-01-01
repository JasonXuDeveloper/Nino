# nino-serialization (Rust)

Reads and writes [Nino](https://github.com/JasonXuDeveloper/Nino)'s binary wire format, the bytes Nino v4 writes in
.NET, as specified in `docs/spec/wire-format.md`. The crate is `nino-serialization` (the same name as the npm package;
`nino` is taken on crates.io) and its library is `nino`. Its version is Nino's: each release publishes it to crates.io
with the NuGet packages (`cargo add nino-serialization@=4.0.0-rc.10`, `features = ["derive"]` for the derive).

- Edition 2021, MSRV 1.88.
- `#![deny(unsafe_code)]`: the only `unsafe` code is `src/simd.rs` and its submodules (`simd/x86.rs`, `simd/neon.rs`),
  checked under Miri: the string writer's transcoding, and the reader's decoding of text into a `String` it builds;
  and one block in `Shared::get` ([Reference tracking](#reference-tracking)). The reader's bounds checks are safe code.
- No required dependencies. Every integration is an opt-in feature.

How to generate Rust code from your `[NinoType]`s and the options are in the guide's
[TypeScript, Go and Rust](https://nino.xgamedev.net/en/docs/v4/advanced/codegen); the C# to Rust type mapping, what
nino-gen writes and untrusted data are on its [Rust](https://nino.xgamedev.net/en/docs/v4/advanced/rust) page.
This file is the crate's reference: its API, the derive, serde, implementation notes, tests and benchmarks (how
nino-gen works: [docs/codegen.md](../../docs/codegen.md)).

Build settings that make it faster (`lto`, `codegen-units`, `target-cpu` and what each changes here): [Recommended
Build Configuration](https://nino.xgamedev.net/en/docs/v4/advanced/build-configuration#rust).

```rust
let bytes = nino::serialize(&vec![1i32, 2])?;
let back: Vec<i32> = nino::deserialize_exact(&bytes)?;
```

## API

| Item | What it is |
| --- | --- |
| `serialize`, `serialize_into` | Write a value under its declared type, as `NinoSerializer.Serialize<T>` does. `serialize_into` appends to a `Vec`, and on an error truncates it back to where it was: a `Vec` the caller clears and reuses is .NET's `NinoArrayBufferWriter`, with no allocation once its capacity is large enough. |
| `deserialize`, `deserialize_exact` | Read a value. `deserialize_exact` also rejects trailing bytes (`ErrorKind::TrailingData`). |
| `deserialize_into` | Read a value into an existing one, as `NinoDeserializer.Deserialize(data, ref value)` does: the members of classes and structs are read in place, a `Vec` reuses its buffer and reads its elements into the old ones by index (extra ones dropped), maps, sets and deques are cleared and refilled in their buffers, and a polymorphic slot is read into only when the data holds the same type (else replaced, as are tracked objects and class bodies deeper than 128). On an error the value is still valid: the members read before the error are the new ones, the rest are the old. Every type has it through `NinoRead::read_into`, which the derive and nino-gen write as the one body `read` also uses. |
| `NinoRead`, `NinoWrite` | A type's whole encoding. Implemented here for the types in the table below, and by generated or derived code for each `[NinoType]`. |
| `NinoReadBody`, `NinoWriteBody` | A class's body, behind its presence byte or type id. They carry `TYPE_ID` (the type's id, as the derive and nino-gen set it; 0 when it has none, as for a generic type) and `DEFERRABLE` (whether .NET may defer it, spec §7.10.1). |
| `Reader`, `Writer` | What the codecs call: primitives, lengths, the three string encodings, classes (`read_sealed`, `read_sealed_boxed`, `read_class`, `write_sealed`, `write_class`; `sealed_read!` and `sealed_write!` write a sealed class's `NinoRead` and `NinoWrite` methods; `raw_read!` and `raw_write!` write a raw struct's from its `Raw` impl), structs and collections that can hold themselves (`enter_struct`, closed with the reader's `leave_struct` and the writer's `exit_struct`; `read_self_collection`, `write_self_collection`), version-tolerant and keyed regions (`begin_region`, `end_region`, `end_member`), and deferral (`mark`, `trail`, `Step`, `field!`). |
| `sum_fixed_sizes`, `decode_member`, `encode_member` | What a struct of fixed-size members (generated or derived) states its `FIXED_SIZE` with, and reads or writes each member from its bytes with, so that a list of it is one block. |
| `type_id(name)` | The type id of a .NET full name: FNV-1a over its UTF-16 code units, as a `const fn`. |
| `type_consts!(id, name, layout)` | The `NINO_TYPE_ID`, `NINO_TYPE_NAME` and `NINO_LAYOUT` constants nino-gen declares in each type's impl (`Cat::NINO_TYPE_ID`; the body traits' `TYPE_ID` is set from it), documented once here; a generic type passes no id (`type_consts!(name, layout)`). |
| `Error`, `ErrorKind` | Every failure. `ErrorKind` is `#[non_exhaustive]`. |

How C# types map to Rust types (`String`, `WideString` and `Utf8` for strings, `Grid<T, R>`, `NullableSlot<T>`,
`NinoNullable<T>`, the value types of the same names as .NET's) is the guide's [Types](https://nino.xgamedev.net/en/docs/v4/advanced/rust#types).

.NET writes a nullable raw `T` (a number, a date, a raw struct) in three ways, and Rust's codecs go by the type, so
each has a type:

| .NET | Bytes | Rust |
|---|---|---|
| `T?`, a single value (a member, a map's key or value, a tuple's item) | a presence byte, then the value when present | `Option<T>` |
| `T?`, the element of a sequence (`T?[]`, `List<T?>`, `Queue<T?>`, `HashSet<T?>`, `T?[,]`, nested ones) | a slot of `T`'s alignment plus its size: the presence byte, zeros, then the value, zeros when absent (`int?` 8 bytes, `long?` 16, `decimal?` 24) | `nino::NullableSlot<T>` |
| `NinoNullable<T>`, wherever it is | its memory, `2 * size(T)` bytes: a presence as wide as `T` (0 or 1), then the value, zeros when absent | `nino::NinoNullable<T>` |

`NullableSlot<T>` and `NinoNullable<T>` wrap the `Option<T>` they stand for (`.0`, `From` both ways, `Deref`). The
slot is the element in every collection: `Vec<NullableSlot<i32>>` for an `int?[]` or a `List<int?>`,
`VecDeque<NullableSlot<i64>>` for a `Queue<long?>`, `HashSet<NullableSlot<i32>>` for a `HashSet<int?>`,
`Grid<NullableSlot<i32>, 2>` for an `int?[,]`, each read and written as one block. `Queue<int?> {5, null}` is
`02000000 01000000 05000000 00000000 00000000`; `Vec<Option<i32>>` is not those bytes (a presence byte and the value
an element: what .NET writes for a `T?` whose `T` is not raw). A `NinoNullable<int>` of 5 is `01000000 05000000`
alone, as an element of any collection (`Vec<NinoNullable<T>>`) and inside a raw struct, in the code nino-gen writes
and with the derive alike: the bytes of a slot only for a `T` as large as its alignment. A `T?` field of a raw
`[NinoType]` struct lies in the struct's memory as the same slot, at its offset: there it is an `Option<T>` field
(`Raw for Option<T>`), in the code nino-gen writes and in a derived `kind = "raw"` struct.

The one field of an `[InlineArray(N)]` struct and a `fixed T X[N]` buffer are an array of `N` raw values, `[T; N]`: one
after another, without a length (`fixed short X[3]` of 1, 2, 3 is `0100 0200 0300`), each checked as a `T` is. The inline
array stays a struct with that field, as in C#: `struct ThreeInts { item: [i32; 3] }`. A .NET array or list has a length
of its own and is a `Vec<T>`.

A polymorphic declared type (an abstract class, an interface, or a class that is not sealed) becomes a Rust enum with
one variant per concrete type. The reader rejects any type id that is not one of the variants
(`ErrorKind::UnknownTypeId`).

## Guarantees

The reader assumes the input may be hostile. What every runtime guarantees is in the guide's
[Untrusted Data](https://nino.xgamedev.net/en/docs/v4/advanced/rust#untrusted-data); for this crate, for any input:

- It never panics, never reads out of bounds, and returns either the whole value or an `Error`. A panic is a bug,
  whatever the input.
- It recurses at most 128 class bodies deep. Deeper bodies are deferred onto a heap work list, as .NET defers them.
  It stops at 512 nested bodies (`MAX_DEPTH`, `ErrorKind::TooDeep`), the bodies of structs that can hold themselves
  included. A derive sees one type at a time, so a derived struct counts unless it is of a fixed size.
- Memory is bounded by the input:
  - Up-front allocation for collections comes from one budget per read: 16 bytes per input byte, plus 4 KiB.
  - A collection whose count the remaining input cannot fill fails before it allocates (`InvalidLength`).
  - The heaviest shape found so far is a deferral chain, at about 70 bytes of memory per input byte. The tests'
    ceiling is 256 times the input size plus 64 KiB.
- Writing fails only where a value has no wire form: a length or count over `i32::MAX` (`TooLarge`), or bodies
  nested more than 512 deep, counted as the reader counts them (`TooDeep`).

### Stricter than .NET

The reader rejects bytes that .NET never writes. It reads everything .NET writes. .NET rejects some of them in
every mode, some only with `NinoSettings.Untrusted` set, and the rest not at all:

- Bools and presence bytes must be 0 or 1 (.NET: in every mode, except a `bool` inside a raw struct or tuple, which
  it checks only with `Untrusted`).
- `DateTime`, `DateOnly`, `TimeOnly` and `DateTimeOffset` must be in .NET's range (.NET: `DateTimeOffset` always,
  the others with `Untrusted`).
- A `decimal` must have zero flag bits and a scale of 28 or less (.NET: with `Untrusted`).
- A `BitArray` must have zeros in its unused bits (.NET: no).
- A `BigInteger` must be in its minimal form. A count of 0 reads as zero (.NET: no).
- Nullable slots reject nonzero padding and nonzero bytes in an absent value (.NET: Untrusted mode).
- The padding of raw structs must be zero (.NET: no).
- A `NinoNullable<T>` must have a presence of 0 or 1 with zeros above its first byte, and a value of zeros where it is
  absent (.NET: with `Untrusted`).
- Sets and maps must not contain duplicate keys (.NET: in every mode). `Half` and `DateTime` are equal when .NET's are:
  both zeros, any two NaNs, and the same ticks whatever the kind.
- A keyed member must use up its whole length (`end_member`) (.NET: in every mode).
- A deferred-body section must be the outermost region, must be filled exactly by its entries, and every entry's key
  must be at or below its own offset (.NET: in every mode).
- A tracked class in a slot that does not track (`object`, an untracked base) must not have a reference header of 0
  after its type id: null is a type id of 0, and .NET never writes the other form (.NET: reads it as null).

### Reference tracking

A type declared with `trackReferences=true` is held as a [`Shared<T>`](src/shared.rs)
([Reference Tracking](https://nino.xgamedev.net/en/docs/v4/advanced/rust#reference-tracking)). The code nino-gen
writes uses it (`Option<nino::Shared<Node>>`), through `Reader::read_shared`, `ref_header`, `back_ref`,
`read_shared_new`, `read_shared_after_id` and their writer counterparts; the derive does not take `trackReferences`
yet. A deferred body waits in the queue until the bodies inside it are read; a bad header or back reference is
`ErrorKind::InvalidReference`.

The objects one read creates belong to that read (its arena), cycles included, as .NET's collector would free them:

- A `Shared` the reader stores inside a tracked object refers to its target weakly; one it stores anywhere else (the
  value returned, or a struct or collection outside every tracked object) keeps all of the read's objects alive, and so
  does every clone of any `Shared`. When the last of those is dropped, every object of the read is freed, however they
  refer to each other. A read that fails frees what it made.
- `Shared::get` returns the value, `None` only for an object made by `Shared::empty` and not filled; `Shared::ptr_eq`
  and `==` compare identity. To keep a part of a graph after dropping the value read, clone the `Shared`s you keep.
- A graph built by hand (`Shared::new`, `Shared::empty` and `fill`) is reference counted like an `Rc`: a cycle built
  that way is not freed.
- The one `unsafe` block outside `simd.rs` is in `Shared::get` for a weak link (its SAFETY comment says why the object
  is alive); `tests/shared.rs` (cycles, deferred bodies, failed reads, a `Drop` that reads another object) runs under
  Miri in CI.

## Strings

The wire's string forms (a null, Latin-1, UTF-16 or `[NinoUtf8]` header, then the text) are in the specification's §4;
the reader rejects a header cut short, not minimal or with another first byte, as .NET does.

How each Rust type handles them:

- `String` decodes Latin-1 and UTF-16, and replaces each unpaired surrogate with U+FFFD. Use it when the text is known
  to be valid Unicode.
- `WideString` keeps the UTF-16 code units exactly as they were, so a value with lone surrogates writes back byte for
  byte. Writing a `String` picks Latin-1 or UTF-16 as .NET does.
- `Utf8` (or a field marked `#[nino(utf8)]`) is a `[NinoUtf8]` member. The reader checks that the byte count is
  between c and 3c, where c is the char count, and that the bytes are valid UTF-8.

For text-heavy types, prefer `[NinoUtf8]` (`#[nino(utf8)]` or `Utf8`) where the .NET side can declare it. A `String`
in the default encoding is transcoded to Latin-1 or UTF-16 on every write and back to UTF-8 on every read, so formats
that store UTF-8 (bincode, postcard, MessagePack, protobuf) copy their strings faster than Nino can transcode them.
A `[NinoUtf8]` member is written as a count of its UTF-16 code units and one copy of its bytes, and read with std's
UTF-8 check, that count and one copy.

## Features

| Feature | Adds |
| --- | --- |
| `derive` | `#[derive(NinoRead, NinoWrite)]`, from the `nino-serialization-derive` crate in this workspace (directory `nino-derive`) (proc-macro2, quote, syn) |
| `serde` | `Serialize` and `Deserialize` for the value types above, in readable forms (described below). It also turns on serde for `indexmap` and `uuid` when those features are on. |
| `uuid` | Reads and writes `uuid::Uuid` as `Guid`; `From` conversions between them |
| `rust_decimal` | Reads and writes `rust_decimal::Decimal` as `decimal`; conversions between them |
| `chrono` | `TryFrom` conversions between `DateTime`, `DateOnly`, `TimeOnly`, `TimeSpan`, `DateTimeOffset` and chrono's types |
| `num-bigint` | Reads and writes `num_bigint::BigInt` as `BigInteger`; conversions between them |
| `indexmap` | `IndexMap` and `IndexSet`, which keep the wire order, so a map or set reads back and writes back byte for byte. Code nino-gen generates uses them unless run with `--maps std`, which uses `HashMap` and `HashSet` instead (no dependency, but written in `HashMap`'s iteration order, so the bytes differ from what was read) |

## `#[derive(NinoRead, NinoWrite)]`

This is the Rust counterpart of Go's `nino` struct tags. The derive expands to the same calls the shared templates
generate: there is no reflection, and nothing runs that hand-written code would not run.

```rust
use nino::{NinoRead, NinoWrite};

#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(format = "keyed")]                       // [NinoType(NinoFormat.Keyed)] sealed class
pub struct Player {
    #[nino(key = "Name", utf8)]                 // [NinoUtf8], keyed by the .NET name "Name"
    pub name: Option<String>,
    #[nino(former = "Health")]                  // keyed "Hp", and read under "Health" too
    pub hp: i32,
    #[nino(skip)]                               // not on the wire, Default on read
    pub cached: u64,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, NinoRead, NinoWrite)]
#[nino(kind = "raw")]                           // an unmanaged struct: raw memory, canonical layout
pub struct Vec2 { pub x: f32, pub y: f32 }

#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(kind = "open", id = "MyGame.Dog")]       // a class that is not sealed: written behind its type id
pub struct Dog { pub name: Option<String>, pub at: Vec2 }

#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(kind = "open", id = "MyGame.Cat", format = "version_tolerant")]
pub struct Cat { pub lives: u8 }

#[derive(Debug, Clone, PartialEq, NinoRead, NinoWrite)]
pub enum Animal { Dog(Box<Dog>), Cat(Box<Cat>) } // the abstract Animal: one variant per concrete type
```

Type attributes:

| Attribute | Meaning |
| --- | --- |
| `format = "positional" \| "version_tolerant" \| "keyed"` | `NinoFormat.Positional`, `VersionTolerant` or `Keyed`. The default is positional. |
| `kind = "class" \| "open" \| "struct" \| "raw"` | The type's header (defaults to `class`): <ul><li>`class`: a sealed class, written behind a presence byte.</li><li>`open`: a class that is not sealed, written behind its type id.</li><li>`struct`: no header.</li><li>`raw`: an unmanaged struct written as its memory, in the canonical layout. It takes `pack = n` and `size = n`, as `[StructLayout]` does. Its fields are numbers (`i128`/`u128` aligned to 16, as .NET does), other raw structs, and `Option<T>` of a raw `T`, which is .NET's `T?`: the presence byte, zeros up to `T`'s alignment, then `T` (zero when absent), and arrays of these (`[i32; 3]`: an `[InlineArray(3)]` struct's field, a `fixed int X[3]` buffer).</li></ul> |
| `id = "Full.Name"` or `id = 0x…` | The type id: a .NET full name, hashed at compile time, or the number itself. 0 is rejected. |
| `deferrable = false` | Marks a type .NET never defers (a record, a type built through a constructor taking its members). Taken from the layout's `deferrable=` when not given. |
| `layout = "…"` | The type's published `[NinoTypeLayout]` string, checked at compile time. Format, kind, type id and deferrability come from it when not given. It checks member names and order, keys and former keys, `[NinoUtf8]`, and raw sizes, offsets and the lengths of arrays (through const asserts). |
| `crate = "path"` | Where the runtime is, when it is not `nino`. |

Field attributes:

| Attribute | Meaning |
| --- | --- |
| `index = n` | The position in .NET's member order. Give it on every field or on none; without it, declaration order is the member order. |
| `name = "CSharpName"` | The .NET member name. The default is the field's name in PascalCase (`max_hp` becomes `MaxHp`). |
| `key = "Name"` | A keyed member's key, which is otherwise its .NET name. `keyed` format only. |
| `former = "OldName"` | A former key that is also accepted on read. It can be repeated. `keyed` format only. |
| `utf8` | `[NinoUtf8]`, on a `String` or `Option<String>`. |
| `skip` | The field is not on the wire. On read it is `Default::default()`. |

An enum is a polymorphic declared type. Each variant holds one concrete type (or a `Box` of it) with a type id. An
`#[nino(id = …)]` on a variant overrides that type's id. Duplicate or zero ids are compile errors.

Anything the wire format cannot express is a compile error, and the message names the field:

- `usize` or `isize`;
- a Rust `char` (use `u16` or `Rune`);
- references, slices, `str`, pointers, `fn` types or trait objects;
- `utf8` on a field that is not a string;
- `key` or `former` outside `keyed`;
- `index` on only some fields, or the same index twice;
- colliding keys;
- tuple structs, unions, or a generic `raw` struct;
- unknown attributes;
- a `layout` that does not match the struct.

`tests/compile_fail/` holds one case for each, with the expected message.

## serde

The `serde` feature implements serde for the runtime's value types, so a struct with Nino codecs can also derive serde
and be written as JSON, YAML, or any other serde format. Generated types (`nino-gen --lang rust --serde`, or
`<NinoCodegen Include="rust" Serde="true" />` with the Nino.Codegen package, and
`tests/conformance/gen.py`) and the derive tests add:

```rust
#[cfg_attr(feature = "serde", derive(serde::Serialize, serde::Deserialize), serde(rename_all = "camelCase"))]
```

camelCase matches the JSON names .NET's `System.Text.Json` gives by default. The naming policy is any serde
`rename_all` rule. `gen.py` takes it as `--serde-rename <rule>`, and `none` keeps the Rust names; nino-gen takes
`--serde-names camel|snake|original` and renames each field from its C# name.

The value types take these forms:

| Type | Form |
| --- | --- |
| `Decimal`, `Guid`, `BigInteger` | strings: `"-1.50"`, `"00112233-4455-6677-8899-aabbccddeeff"`, `"-129"` |
| `DateTime` | `{ "ticks": n, "kind": "Utc" }` |
| `DateTimeOffset` | `{ "utcTicks": n, "offsetMinutes": m }` |
| `TimeSpan`, `TimeOnly` | ticks |
| `DateOnly` | the day number |
| `Half` | the bits |
| `Version` | `{ "major", "minor", "build", "revision" }`, with -1 for an undefined part |
| `BitArray` | an array of booleans |
| `WideString` | a string, or its code units when it holds an unpaired surrogate |
| `Grid` | `{ "lengths": [..], "items": [.. row-major] }` |

serde takes arrays of up to 32 values itself. On a field with a longer one, nino-gen writes
`serde(with = "nino::serde_array")`, a sequence of exactly as many values; a derived struct adds it by hand. (std's
`Default` ends at 32 too: write it for such a struct.)

Deserializing checks the same ranges the Nino reader checks. Without the feature, `Decimal`, `Guid` and `BigInteger`
still parse from these strings (`FromStr`) and print to them (`Display`).

## Testing

```sh
cargo fmt --all --check
rustfmt --edition 2021 --check src/impls/*.rs
cargo clippy --workspace --all-features --all-targets -- -D warnings
cargo test --workspace --all-features
```

- **Unit tests:**
  - `tests/spec.rs`: the specification's examples, byte for byte, including the deferral examples.
  - `tests/values.rs`: primitives, value types, errors and features.
- **Conformance** (`tests/conformance.rs`):
  - Every valid case of the shared corpus must be read, written back byte for byte, and match its JSON.
  - Every malicious case and every truncated prefix must be rejected, without a panic and within the memory
    ceiling.
  - The corpus comes from `NINO_CORPUS`, or by default `../../tests/conformance/corpus`. Without a corpus the test is
    skipped, unless `NINO_CORPUS_REQUIRED=1` is set, which makes a missing corpus a failure.
  - `tests/conformance/types.rs` holds the codecs, generated from the corpus's layouts:
    `python3 tests/conformance/gen.py <corpus> > tests/conformance/types.rs && cargo fmt`.
- **Fuzzing** (`mutational_fuzz` in `tests/conformance.rs`):
  - It mutates the corpus's cases and reads each result as its type. Each input gets one to four mutations: bit
    flips, interesting bytes and i32s (lengths, headers, type ids), nudged lengths and offsets, cuts, insertions,
    deletions and copied chunks.
  - Every read must return a value or an `Error`, without a panic and within the memory ceiling.
  - `NINO_FUZZ_ITERATIONS` sets the inputs per case (default 300). The random seeds are fixed per case, so a run can
    be repeated.
  - It runs on stable, in CI.
- **Coverage-guided fuzzing** (`fuzz/`, cargo-fuzz on nightly; its own workspace, not run in CI): the targets
  `conformance` and `generated` read each input as the type its first byte picks (of `tests/conformance/types.rs`'
  hand-written codecs, or of nino-gen's code), without a panic and within the memory ceiling; a value read must be
  written, read back and written again to the same bytes, and reading the input into that value must succeed too.
  `python3 fuzz/seeds.py` writes the corpus's cases as seeds (`fuzz/corpus/<target>`), then
  `cargo +nightly fuzz run -O generated fuzz/corpus/generated -- -max_total_time=900` (from `fuzz/`), with
  LeakSanitizer on: a read that leaves an object allocated, cycles included, is a finding.
- **Generated code** (`tests/generated.rs`, feature `indexmap`): `tests/generated/` holds what `nino-gen --lang rust`
  writes for the corpus's types and for `runtimes/csharp/tests/Nino.Codegen.Tests`' shapes (docs/codegen.md; regenerated by
  `NINO_UPDATE_GENERATED=1 dotnet test runtimes/csharp/tests/Nino.Codegen.Tests`). They run against the corpus like `types.rs`, plus
  a short fuzz.
- **Derive** (`tests/derive.rs`, features `derive` and `indexmap`):
  - The corpus's types are declared through the derive with their published layouts, and run against the corpus.
  - Plain structs of fixed-size members are read and written as blocks: the bytes each element writes on its own,
    every truncation and a bad `bool` or `Rune` in any element rejected.
  - `tests/compile_fail.rs` (trybuild) checks every rejection and its message. After a deliberate change to a message,
    `TRYBUILD=overwrite cargo test --features derive --test compile_fail` rewrites the expected messages.

- **Unsafe code** (`src/simd.rs`, `src/simd/x86.rs`, `src/simd/neon.rs`): writing a `String` transcodes its UTF-8 to
  Latin-1 or UTF-16 straight into the buffer, in one pass that combines each char's bytes in a lane and packs the
  lanes with a shuffle (or a compress), as Latin-1 until a char above U+00FF and then as UTF-16. Each instruction set
  has its own kernel, found once at run time on x86_64 (`is_x86_feature_detected!`, cached):
  - x86_64 with AVX-512 (F, BW, VL, VBMI2; built with Rust 1.89 or later): 64 bytes a step with masked loads and
    stores, packed by `vpcompressb`/`vpcompressw`;
  - x86_64 with AVX2 (and BMI1, BMI2, LZCNT): 32-byte windows, each char's code unit computed in 16-bit lanes;
  - x86_64 with SSE4.1: 16-byte windows;
  - little-endian Arm64 (NEON): text over 64 bytes in 32-byte windows, runs of three-byte chars (CJK) 48 bytes a step
    (`ld3`); shorter text char by char;
  - elsewhere (and x86_64 with SSSE3 or SSE2 only): text up to 64 bytes char by char, longer text a block of 16 bytes
    at a time (SSE2, plus SSSE3 for two-byte chars in text of 48 bytes or more; two `u64` words on other targets).

  Reading a string decodes its Latin-1 or UTF-16 straight into the `String`'s allocation (sized from the code units
  first) and builds it unchecked: what the decoder writes is valid UTF-8 by construction, with U+FFFD for each unpaired
  surrogate as before. Latin-1 of 32 bytes or more and UTF-16 of 24 units or more take a vector decoder (AVX-512; SSSE3
  for Latin-1 and SSE4.1 for UTF-16 on x86_64; NEON on Arm64), shorter text and other targets a plain one eight bytes a
  word. Its tests compare every kernel the CPU has (not only the one it picks), and the decoders, with plain ones for
  every char class at every position of text up to 256 chars, runs and random input (unpaired and reversed surrogates
  included), and `string_encodings` (`tests/values.rs`) compares `serialize` with .NET's bytes the same way. CI runs the
  module's tests under Miri on x86_64 (SSE2 only, SSSE3, SSE4.1, AVX2, AVX-512), Arm64 and big-endian s390x (Miri lacks
  the AVX-512 compress instructions and `pdep`: under Miri those kernels pack with a plain loop, the rest of them as on
  the CPU):
  `cargo +nightly miri test -p nino-serialization --lib simd` (`--target aarch64-unknown-linux-gnu`, or
  `RUSTFLAGS='-C target-feature=+avx2,...'`, ...).

## Benchmarks

```sh
bench/generate.sh --data                                 # the .NET suite's cases (the .NET SDK)
cargo bench -p nino-bench --bench compare                # every case
NINO_BENCH_CASES='Simple*|Players' cargo bench -p nino-bench --bench compare
```

`bench/benches/compare.rs` runs the cases of the .NET suite (`runtimes/csharp/benchmarks`) on the bytes it writes:
`generate.sh` writes each case's Nino and protobuf-net bytes and its .NET type, and the code nino-gen generates for
the suite's types (`bench/src/model.rs`, `--serde`) reads .NET's bytes and must write them back. The case's value is
then timed with Nino against Protocol Buffers (prost, on the messages of the suite's `.proto` files, which
`build.rs` compiles without protoc), MessagePack (rmp-serde), bincode (2, its standard configuration: variable-length
integers), postcard and serde_json on the same generated types, with criterion. A library runs a case only where
what it reads back writes the same Nino bytes (serde_json loses a NaN, the serde formats a shared reference), and
each case prints every format's encoded size. A new C# case needs no edit here. `NINO_BENCH_QUICK=1` runs the
quick subset with short timings, `NINO_BENCH_DATA` moves the data.

Compare changes back to back on one machine; local numbers are not published. Each release publishes one run of this
benchmark on GitHub's x64 and Arm64 runners (`report.yml`, `runtimes/csharp/benchmarks/reports/runtimes_report.py`): attached as
`runtime-rust-x64.md` and `runtime-rust-arm64.md`, charted in the release notes and shown on the site's
[Benchmarks in Other Languages](https://nino.xgamedev.net/en/docs/v4/benchmarks-runtimes).
