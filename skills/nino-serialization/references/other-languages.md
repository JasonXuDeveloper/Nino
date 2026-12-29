# TypeScript, Go and Rust (Nino.Codegen, nino-gen)

nino-gen writes the `[NinoType]`s of a built .NET assembly as TypeScript, Go or Rust types with codecs that read and
write the bytes .NET writes. It reads only the `[assembly: NinoTypeLayout]` metadata the generator publishes (no
source, no running code), from the assembly and the referenced assemblies it uses. It runs on .NET 8+. Full guide:
https://nino.xgamedev.net/en/docs/v4/advanced/codegen.md (setup, options, what every language shares), with a page per
language: https://nino.xgamedev.net/en/docs/v4/advanced/typescript.md, .../go.md and .../rust.md.

## In a build

```shell
dotnet add package Nino --prerelease
dotnet add package Nino.Codegen --prerelease   # development dependency (PrivateAssets="all")
```

```xml
<ItemGroup>
  <NinoCodegen Include="typescript" Out="../web/src/model" ImportExtension=".js" />
  <NinoCodegen Include="go" Out="../server/model" Package="model" Tags="json" />
  <NinoCodegen Include="rust" Out="../client/src" Name="model.rs" Serde="true" />
</ItemGroup>
```

- One item per output; the item is the language (`typescript` or `ts`, `go`, `rust`), other metadata are the options
  in PascalCase (`Out`, `Name`; TS `Names`, `ImportExtension`, `Runtime`, `NumericArrays`; Go `Package`, `Tags`,
  `TagNames`; Rust `Serde`, `SerdeNames`, `Strings`, `Maps`). Without `Out`: `ts/`, `go/` or `rust/` next to the
  project.
- Properties: `NinoCodegenTargetFramework` (which target framework's build writes, default the first),
  `NinoCodegenEnabled=false` to turn it off.
- Files are written only when their text changes; stale files listed in `.nino-gen` are deleted.

## From the command line

```shell
dotnet tool install -g Nino.Codegen.Tool --prerelease
nino-gen --assembly bin/Release/net8.0/MyGame.Shared.dll --lang go --out ../server/protocol
```

```
nino-gen --assembly <dll> --lang ts|go|rust --out <dir> [--references <file>] [--name <file name>] [--roots <Name=Type;...>]
  ts:   [--names camel|keep] [--import-extension <.js|.ts|.mjs|.mts>] [--runtime <module>] [--numeric-arrays plain|typed]
  go:   [--package <name>] [--tags json,yaml] [--tag-names camel|snake|original]
  rust: [--serde] [--serde-names camel|snake|original] [--strings string|wide] [--maps indexmap|std]
```

A `[NinoType]` gets its codec by itself. A payload sent as a bare collection or nullable (`List<int>`,
`Dictionary<string, Item>`, `long?`) needs a name: `--roots "Items=System.Collections.Generic.List<MyGame.Item>"`
(`Roots="..."` on the item; `;` between entries, .NET type names with `<...>`) writes `ItemsCodec` in TypeScript,
`ReadItems`/`WriteItems` in Go and `type Items` in Rust.

A class library's `bin/` has no copy of its packages (`Nino.Core.dll`): pass them with `--references` (a file with
one path per line).

## Inspecting a message

`nino-gen inspect` reads one message with an assembly's layouts and prints what each byte is: every member with its
offset, length, encoding and value, the type each type id names, keyed entries with their keys (unknown ones as
skipped bytes), reference headers and deferred bodies. On malformed data it prints what it read, then the offset and
the check that failed (exit code 2), the checks .NET's untrusted mode makes. Use it when bytes from another language,
a capture or a save file do not read, or read to something unexpected:

```shell
nino-gen inspect --assembly bin/Release/net8.0/MyGame.Shared.dll --type MyGame.Login login.bin
xxd -p frame.bin | nino-gen inspect --assembly MyGame.Shared.dll --type MyGame.Login --hex --offset 4
```

`--type` is the runtime-form name (`Ns.Outer+Inner`, `Ns.Box<System.Int32>`); the message is a file or standard
input; `--hex` reads hex text, `--offset` skips a frame header, `--json` writes the tree for tools. Members written by
a custom formatter show as opaque bytes inside a keyed entry; elsewhere their length is unknown and reading stops
there. Positional data cannot be read without the assembly: the bytes carry no names or types.

## Runtimes

| Language | Runtime | Use |
| --- | --- | --- |
| TypeScript (5.7+, ES2022) | `nino.ts`, written next to the code; or npm `nino-serialization` with `Runtime="nino-serialization"` | `serialize(OrderCodec, order)`, `serializeInto(OrderCodec, order, writer)` (a reused `NinoWriter`, or a `Uint8Array`), `deserialize(OrderCodec, bytes)`, `deserializeExact`, `deserializeInto(OrderCodec, bytes, order)` |
| Go (1.22+) | `go get github.com/JasonXuDeveloper/Nino/runtimes/go/v4` (package `nino`, no dependencies) | `nino.Serialize(p, model.WritePlayer)`, `nino.Append(buf[:0], p, model.WritePlayer)`, a reused `*nino.Writer` (`Reset`, `Bytes`), `nino.Deserialize(data, model.ReadPlayer)`, `nino.DeserializeExact`, `nino.DeserializeInto(data, &p, model.ReadPlayerInto)` |
| Rust (1.88+) | crate `nino-serialization` (library `nino`) with feature `indexmap`, plus `indexmap`; `Maps="std"` needs the crate alone | `nino::serialize(&v)?`, `nino::serialize_into(&v, &mut buf)?` (appends to a reused `Vec`), `nino::deserialize_exact::<T>(&bytes)?`, `nino::deserialize_into(&bytes, &mut v)?` |

The runtimes are versioned with Nino. Include the generated Rust file with rustfmt off:

```rust
#[rustfmt::skip]
#[path = "nino_types.rs"]
mod protocol;
```

## Mapping notes

- Polymorphic slots: TypeScript classes switched on by constructor, Go interfaces, Rust enums `<Base>Ref` (`AnyObject`
  for `object`). A type id the slot does not allow is rejected.
- Reference tracking: TypeScript returns the same object, Go the same pointer, Rust `nino::Shared<T>`.
- TypeScript: arrays and lists of fixed-size numbers are `number[]` (`bigint[]` for 64-bit integers); `byte` sequences
  are `Uint8Array`. With `--numeric-arrays typed` (`NumericArrays="typed"`) they are typed arrays (`int[]` is
  `Int32Array`, `long[]` `BigInt64Array`, `double[]` `Float64Array`), copied in one block: assign `Int32Array.of(...)`,
  not `[...]`, and `slice()` one read before transferring its `.buffer` (they share a 64 KB buffer). Faster to
  serialize everywhere and to deserialize in Node; Chromium deserializes them 2-3x slower than arrays.
- Go: a C# `string` member is `*string` (null stays null); a TypeScript `Date` reads every `DateTime` as UTC.
- A nullable number, date or unmanaged struct has a type for each of its formats, the same names in every language: a
  single `T?` (a member, a dictionary's key or value, a tuple's item) is `T | null`, `*T`, `Option<T>`; a `T?` as the
  element of a sequence (`int?[]`, `List<int?>`, `HashSet<int?>`, `int?[,]`) is a `NullableSlot`: TypeScript
  `NullableSlot<number>[]` (an alias of `T | null`, plain values), Go `[]nino.NullableSlot[int32]` (a value,
  `HasValue` and `Value`, `nino.NullableSlotOf(v)`), Rust `Vec<nino::NullableSlot<i32>>`; a `NinoNullable<T>` is
  `NinoNullable<T>`, `nino.NinoNullable[T]`, `nino::NinoNullable<T>`.
- The field of an `[InlineArray(N)]` struct and a `fixed T X[N]` buffer are an array of exactly N values, never null:
  Go `[3]int32`, Rust `[i32; 3]`, TypeScript a typed array for numbers (`Int32Array`, in either numeric-array mode) and
  a plain array otherwise, where writing any other length throws. The inline array itself is a struct with that one
  field.
- `deserialize` leaves trailing bytes unread; the `Exact` variants reject them.
- Caller-owned buffers, as `NinoSerializer.Serialize(value, bufferWriter)` with a reused `NinoArrayBufferWriter`:
  TypeScript `serializeInto` into a `NinoWriter` reset per value (in Node, a new `ArrayBuffer` per value adds up to
  full garbage collections) or into a `Uint8Array` (returns the size; larger than the array: nothing written), Go
  `Append` or a reused `Writer`, Rust `serialize_into`.
- Reading into an existing value, as `NinoDeserializer.Deserialize(data, ref value)`: TypeScript `deserializeInto`
  (returns the value read), Go `DeserializeInto` with the generated `ReadXInto`, Rust `deserialize_into`. Nested objects
  are read in place, arrays, slices and `Vec`s keep their storage and read elements into the old ones, maps and sets are
  cleared and refilled, a polymorphic member is reused only when the data holds its type; tracked objects are read
  new. After an error the value is valid but partly updated: read into it again or drop it.
- Rust types written by hand (not generated): `#[derive(NinoRead, NinoWrite)]` (feature `derive`) with
  `#[nino(layout = "...")]` copied from the type's published layout, which checks names, order, keys and raw offsets at
  compile time. Without the derive, `nino::raw_read!()` / `raw_write!()` (a raw struct, from its `nino::Raw` impl),
  `sealed_read!()` / `sealed_write!()` (a sealed class) and `type_consts!(id, name, layout)` write the same methods
  and constants as generated code, but nothing checks them against the layout
  (https://nino.xgamedev.net/en/docs/v4/advanced/rust.md, "Hand-Written Impls").
- Every reader takes hostile input with the .NET checks (bounds before allocating, depth counted as .NET does, strict
  bytes) and throws or returns one error type.

## Left out (NINOGEN002)

- TypeScript: `DateTimeOffset`, `DateOnly`, `TimeOnly`, `Half`, `Rune`, `BigInteger`, `Version`.
- Go and Rust: generic types that hold themselves with other type arguments. Go: closed generic types of one
  definition that map to the same Go type, after the first.
- All: `Uri`, `CultureInfo`, `StringBuilder`, `BitArray`, `TimeZoneInfo`, `Index`, `Range`, `Vector64<T>` to
  `Vector512<T>`, `PriorityQueue`, `ILookup`, `IGrouping`, tuples over 7 items; generic C# unions; members written by a
  formatter outside Nino.Core (a custom formatter, `Nino.Immutable`, the Unity classes: their bytes have no layout);
  generic types with `trackReferences`; closed generic types nobody names in the assembly.
- Rust: maps and sets keyed by `f32`/`f64` (or types containing them).

The types that hold a left-out type are left out too. For a browser client that needs them, run the C# types on .NET
WebAssembly instead (https://nino.xgamedev.net/en/docs/v4/advanced/browser.md).
