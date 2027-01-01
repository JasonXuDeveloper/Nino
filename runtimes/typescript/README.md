# Nino for TypeScript

The TypeScript runtime of Nino reads and writes the bytes Nino writes in .NET (the format is
[docs/spec/wire-format.md](../../docs/spec/wire-format.md)). nino-gen writes the single file `nino.ts` next to the classes and codecs it
generates for a project's `[NinoType]`s; each release also publishes it to npm as `nino-serialization`, with Nino's
version, which generated code imports instead with `Runtime="nino-serialization"` (`npm install nino-serialization@4.0.0-rc.10`).
How to generate the code and the options are in the guide's
[TypeScript, Go and Rust](https://nino.xgamedev.net/en/docs/v4/advanced/codegen); the type mapping, the generated API and
what untrusted data may do are on its [TypeScript](https://nino.xgamedev.net/en/docs/v4/advanced/typescript) page. This file is the
runtime's reference: its API, its implementation notes, tests and benchmarks (how nino-gen works:
[docs/codegen.md](../../docs/codegen.md)).

Engines, Content Security Policy and bundler settings that keep it fast: [Recommended Build
Configuration](https://nino.xgamedev.net/en/docs/v4/advanced/build-configuration#typescript).

```ts
import { deserialize, serialize } from "./nino";
import { PlayerCodec } from "./MyGame";

const bytes = serialize(PlayerCodec, player); // what NinoSerializer.Serialize<Player> writes in .NET
const back = deserialize(PlayerCodec, bytes);
```

A C# member is the TypeScript type the guide's [Type Mapping](https://nino.xgamedev.net/en/docs/v4/advanced/typescript#type-mapping)
lists. A `T?` is `T | null`: a presence byte and the value when it is a single value (a member, a map's key or value,
a tuple's item), and for a `T` .NET writes as raw memory (a number, a date, a raw struct) a slot of a fixed size as
the element of any sequence (an array, a `Set`: `T`'s alignment plus its size, zeros when null; `Queue<int?> {5, null}`
is `02000000 01000000 05000000 00000000 00000000`), which the generated code reads and writes from the type's layout
and declares as `NullableSlot<T>`.
.NET's `NinoNullable<T>` has bytes of its own: its memory wherever it is, a presence and a value of a `T` each
(`2 * size(T)` bytes: `01000000 05000000` for a `NinoNullable<int>` of 5, zeros for none), alone, as an element of
any collection and inside a raw struct. Reading rejects a presence other than 0 or 1, a byte set above it and a value
that is not zeros where it is absent (`NinoReader.ninoNullableAt`), as .NET does with `NinoSettings.Untrusted`.

| .NET | Bytes | TypeScript |
| --- | --- | --- |
| `T?`, a single value | a presence byte, then the value when present | `T \| null` |
| `T?` of a raw `T`, the element of a sequence | a slot of `T`'s alignment plus its size | `NullableSlot<T>` (`NullableSlot<number>[]`, `Set<NullableSlot<number>>`) |
| `NinoNullable<T>`, wherever it is | its memory, `2 * size(T)` bytes | `NinoNullable<T>` |

`NinoNullable<T>` and `NullableSlot<T>` are type aliases the runtime exports, `type NinoNullable<T> = T | null` and
`type NullableSlot<T> = T | null`: the generated members say which encoding they have
(`count: NinoNullable<number> = null`, `scores: NullableSlot<number>[] | null = null`), and nothing exists at run
time: no wrapper object, no allocation, the same values as a `T?` member (`scores = [5, null]`).

`deserialize` reads one value and leaves any bytes after it unread; `deserializeExact` also throws a `NinoError`
when bytes follow the value (Go's `DeserializeExact`, Rust's `deserialize_exact`).

`deserializeInto(codec, bytes, value)` reads into a value you already have, as `NinoDeserializer.Deserialize(data, ref
value)` does in .NET, and returns the value read (`value` itself, unless the data holds null or another class): nested
objects are read in place, arrays keep their storage and read each element into the old one at its index, maps and
sets are cleared and refilled, and a member declared as a class with subtypes or an interface is read into only when
the data holds its own class. Tracked objects and typed arrays are read new, except a member's array of a
[fixed length](#arrays-of-a-fixed-length), which is filled. If it throws, `value` holds what was read before the error
and the rest as it was. Generated codecs implement it as `NinoCodec.readInto`; a hand-written codec without it is read
new.

`serialize` returns a view of a 64 KiB (or larger) buffer that later results never overwrite, so each value costs no
`ArrayBuffer` of its own, but a new buffer every 64 KiB or so. Code that writes each value out before the next one (to
a socket or a file) can write into memory it owns instead, as `NinoSerializer.Serialize(value, bufferWriter)` does in
.NET (Go's `Append` and `Writer.Reset`, Rust's `serialize_into`):

```ts
import { NinoWriter, serializeInto } from "./nino";

const writer = new NinoWriter();          // reused: once large enough, writing allocates nothing
writer.reset();                           // empty it, keeping its buffer
serializeInto(PlayerCodec, player, writer); // appends; returns the value's size
ws.send(writer.written());                // a view of the writer's buffer: send it before writing again

const size = serializeInto(PlayerCodec, player, frame); // into a Uint8Array, from its start
if (size > frame.length) { /* did not fit: frame is unchanged; call again with `size` bytes */ }
```

Node 24 starts a full garbage collection (a pause that grows with the heap) for every 64 MB of
new `ArrayBuffer`s that no scavenge freed in between; a reused writer allocates none, so it never starts one. Writing
into a `Uint8Array` copies the value once, from a writer the runtime reuses; a `NinoWriter` is written in place.
Since the next `reset` writes over the bytes `written()` views, hand them only to a call that copies them before it
returns (a browser `WebSocket.send`, `fs.writeSync`), or wait until the write is done (a Node stream's `write` callback).

## Typed arrays

With nino-gen's `NumericArrays="typed"` (the option, its types and its trade-off per engine are in the guide's
[Typed Arrays](https://nino.xgamedev.net/en/docs/v4/advanced/typescript#typed-arrays)), generated code reads and writes
sequences of fixed-size numbers through `NinoReader.numbers(Int32Array)` and `NinoWriter.numbers(values)`. Their bytes
on the wire are the typed array's own little-endian bytes, so those over 64 bytes are copied in one block, with no loop
over the elements (a big-endian engine swaps each element's bytes after the copy); shorter ones are read element by
element. The reader copies from an aligned view of the data when the data is aligned to the elements, else from its
bytes. What it returns never refers to the data: typed arrays of 65 bytes to 8 KB are views of a shared 64 KB buffer
(as Node's small `Buffer`s share a pool, since an `ArrayBuffer` for each costs more than the copy).

A typed array keeps the bits of each `float` and `double`, a NaN's sign and payload included, as .NET writes them; so
do the grids and the arrays of a fixed length below, which are typed arrays too. A `number` need not: an engine may
give a NaN held in one other bits, so a single `float` or `double` member and the elements of a plain `number[]` come
back as a NaN, but maybe not the same one.

## Rectangular arrays

A .NET rectangular array (`T[,]`, any rank) is a `NinoGrid<TData> | null`. Its `lengths` hold the dimensions in
order, and its `data` is flat, with the last index varying fastest. An `int[,]` uses `NinoGrid<Int32Array>`, and an
`int?[,]` uses `NinoGrid<NullableSlot<number>[]>`. Numeric grid elements use typed storage in either numeric-array
mode. The writer checks that the product of the dimensions equals the length of `data`.

## Arrays of a fixed length

The one field of an `[InlineArray(N)]` struct and a `fixed T X[N]` buffer hold exactly N values, with no length on the
wire. Neither is ever null: `fixed int X[3]` is `x: Int32Array = new Int32Array(3)`, a typed array for fixed-size
numbers in either numeric-array mode, and anything else is a plain array of N default values (`boolean[]`, `string[]`
for `char`, `NullableSlot<number>[]`, raw structs). The inline array itself is a class with that one field. Set the
elements or assign an array of N: writing one of any other length throws a `NinoError`.

## Guarantees

The reader takes untrusted input: what every runtime guarantees (bounds, depth, type ids, strict bytes, trailing bytes)
is in the guide's [Untrusted Data](https://nino.xgamedev.net/en/docs/v4/advanced/typescript#untrusted-data), and each
check is in the specification's §9. Every failure is a `NinoError`, never another exception. Specific to this runtime:

- A tracked class in a slot that does not track must not have a reference header of 0 after its type id (null is a
  type id of 0). The reader records an object as it creates it, before its body; the writer numbers objects by
  identity.
- A section of deferred bodies is checked when its region is opened, before any member is read (§7.10.3).
- Arrays and the hash-flooding guards of maps and sets are presized from one budget per read: 16 bytes per byte of
  data plus 16 KB, an element counted as 8 bytes (`NinoReader.capacity`). Past it they grow as they are read, so
  nested collections that each claim the bytes left cannot each allocate them.
- A repeated key or element in a map or set (§9.8) is found with one size comparison after it is read. `DateTime` keys,
  each a `Date` of its own, are compared by their ticks (`NinoDateTimeKeys`).
- Hash flooding (§9.8): V8 hashes strings with a per-process seed but numbers and `bigint`s without one, so for a map
  or set of more than 128 number or `bigint` keys, generated code passes each key through `NinoKeyGuard`, which counts
  the keys of each bucket of the table V8 ends with and throws when a key would find more than 100 keys in its bucket
  (the smaller tables on the way stay within O(n log n) probes). JavaScriptCore (Safari, Bun) and SpiderMonkey
  (Firefox) hash numbers their own way, where it bounds V8's buckets, not theirs. A map or set of 128 keys or fewer is
  not guarded: no key there costs more than 128 probes.

## Text in browsers: WebAssembly

In browsers and Deno, `nino.ts` moves longer text through a small WebAssembly module embedded in it (built from
`wasm/text.wat`), which reads and writes JavaScript strings through the JS String Builtins (`wasm:js-string`); in Node
it uses `Buffer`'s native methods. Which text takes it, the engines that support it, the Content Security Policy it
needs and `useWasm` are in the guide's [Text in Browsers](https://nino.xgamedev.net/en/docs/v4/advanced/typescript#text-in-browsers).
The module is compiled synchronously the first time it is needed, and its paths write the same bytes as the
JavaScript ones.

`npm run build:wasm` assembles `wasm/text.wat` with [wasm-tools](https://github.com/bytecodealliance/wasm-tools)
(`wasm-tools parse`, then `strip --all`) and writes the module and the SHA-256 of its source into
`src/runtime/text.ts` (`wasm/embed.ts`), then rebuilds `src/nino.ts`. Install wasm-tools with `cargo install --locked wasm-tools`, or put the binary of a
[release](https://github.com/bytecodealliance/wasm-tools/releases) on the `PATH`. Only a change to `text.wat` needs
it: the tests check the hash, and rebuild and compare the module byte for byte where wasm-tools is installed.

## Runtime development

Edit the modules under `src/runtime/`, then run `npm run build:bundle` to refresh the checked-in `src/nino.ts`.
The npm build compiles this bundle into `dist/nino.js` and `dist/nino.d.ts`. nino-gen embeds the same bundle,
so building the .NET tool needs only the .NET SDK. Keep the bundle and its source changes in the same commit.

## Tests

```sh
npm ci && npm test
```

checks the bundle, type-checks the source and runs the `node:test` suite in `test/` three times: in Node, then as a browser runs it (the runtime
evaluated without `Buffer`, `NINO_TEST_RUNTIME=browser`, `test/runtime.ts`), with the WebAssembly module and without
it (`NINO_WASM=0`). `test/flooding.test.ts` reads sets and maps of keys V8 puts in one bucket. `test/wasm.test.ts` compares the module's paths with the JavaScript ones for every length up to
256 and longer, with every kind of char at each position. `test/corpus.test.ts` runs the conformance corpus
(`tests/conformance/corpus`, or the directory in `NINO_CORPUS`) over the code nino-gen generates for its types
(`test/generated`, checked by Nino.Codegen.Tests): every valid case read and written back byte for byte, every
malicious case and every truncated prefix of a valid case rejected with a `NinoError`. After a change to the runtime
that Nino.Codegen embeds, also run the `Nino.Codegen.Integration.Tests` .NET tests.

The runtime itself (the package's `dist`, ES2022) runs on Node 15 and later, as `engines` says; the tests need
Node 22.18 or later, which runs their TypeScript as it is (type stripping).

## Benchmarks

`bench/run.sh [cases]` times the cases of the .NET suite (`runtimes/csharp/benchmarks`) in the generated code against
Protocol Buffers (protobuf-es), MessagePack (msgpackr) and `JSON` in Node and in headless Chromium, timed by tinybench,
on the bytes .NET writes for them (it needs the .NET SDK and, for Chromium, Playwright; the bench's own dependencies
come from `bench/package-lock.json`, never this package's). `bench/generate.sh` writes the data, the cases' types
(`bench/gen/model.ts`) and the protobuf messages; each case's codec is found by its .NET type (`ninoCodecOf`), so a new
C# case needs no edit here. Each pass takes the next of up to 64 variants of a case's value, since V8 reuses work on
an input it has just read (a repeated JSON text parses many times faster), and each serializer runs with only its own
data live (a full GC marks what is live, and V8 starts one for every 64 MB of new `ArrayBuffer`s no scavenge freed).
See runtimes/csharp/benchmarks/README.md ("Runtimes outside .NET"). Compare before and after a change on one machine;
do not publish the numbers.
