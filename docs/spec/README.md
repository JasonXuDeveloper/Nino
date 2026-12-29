# Nino wire format specification

[wire-format.md](wire-format.md) specifies, byte by byte, what Nino v4 writes and reads. It is the contract for
Nino implementations in languages other than C# (Go, Rust, TypeScript, ...). Someone who has only that document
should be able to build a reader and a writer that exchange data with the .NET implementation.

## What it covers

- Conventions: byte order, integers, null markers, lengths.
- Primitives and BCL types (`decimal`, `Guid`, `DateTime`, `DateTimeOffset`, `BigInteger`, `Version`, ...).
- Both string encodings: the default Latin-1/UTF-16 encoding and `[NinoUtf8]`.
- Raw structs and their canonical layout.
- Collections, tuples and nullables, including the fixed-stride nullable arrays.
- `[NinoType]` objects:
  - headers and type ids;
  - member order;
  - the positional, version-tolerant and keyed formats;
  - polymorphism and reference tracking;
  - deferred bodies of deeply nested data.
- The `[assembly: NinoTypeLayout]` metadata, with an EBNF grammar of its text form. This is what a code generator in
  another language reads.
- The checks a reader of untrusted data must make, each with what the .NET reader does today.
- Known irregularities and open points.
- Worked examples, as hex dumps produced by Nino.

It does not cover custom formatters (`formatter(F)` in a layout), whose bytes belong to their authors, or Nino's
APIs, pooling and performance, none of which affect the bytes.

## Sources

Every rule comes from the source of `Nino.Core` and `Nino.Generator` at the commit that last changed the
specification. The tricky cases were checked by serializing values with Nino and reading the bytes. Anything that
could not be checked that way is marked **(unverified)** in the text. Where the source and this specification
disagree, the difference is a bug in one of them: report it.

## Versioning

- The specification's version is `major.minor`, stated at the top of `wire-format.md`.
  - The major version is Nino's major version: this document is `4.x`, and a Nino v5 format starts at `5.0`.
  - The minor version goes up with each change to the bytes within Nino v4, and with each normative clarification
    (a new MUST, or a changed one).
  - Editorial changes keep the version.
- Payloads carry no version number. Writers and readers agree on the format through the Nino version and the type
  definitions (or their published layouts).
- A change to the bytes Nino writes is made in a commit with a `Wire-Format:` trailer, which reaches the release
  notes. Such a commit updates `wire-format.md` and adds a row below.

| Spec | Nino | Change |
| --- | --- | --- |
| 4.0 (draft) | 4.0.0-rc.7 | First version. |
| 4.1 (draft) | 4.0.0-rc.8 | String headers take 1, 3 or 5 bytes, the first byte giving the size (§2.3.1, §4): the value itself up to 127, else `0x80` and a `u16`, else `0x81` and a `u32`; `0` null, `2n + 1` Latin-1, `2n` UTF-16; `[NinoUtf8]` writes its char count plus one and its byte count as headers. Readers reject non-minimal headers and other first bytes (§9.4). |
| 4.2 (draft) | 4.0.0-rc.8 | Raw structs holding BCL structs take one canonical layout on every runtime (§5.2): value tuples and other auto-layout structs placed by 64-bit CoreCLR's auto-layout rule, `DateTimeOffset` as an `i32` offset in minutes then its UTC ticks at 8, `nint`/`nuint`/pointers as 8 bytes; `KeyValuePair` and `Nullable` sequential with their real fields. Bytes change for such structs on Mono, IL2CPP, .NET Framework, 32-bit hosts and (`DateTimeOffset` with a negative offset) .NET 8. |
| 4.4 (draft) | 4.0.0-rc.8 | `Vector64<T>` to `Vector512<T>` inside raw structs are aligned to their size, as on x64 CoreCLR (§5.2). `Vector<T>` is not serializable (§3): it is 16, 32 or 64 bytes, chosen by the CPU, so no width every host reads exists; writers MUST NOT write one, and .NET refuses any type that is or holds one (`NotSupportedException`, analyzer NINO029). (4.3, a 32-byte `Vector<T>` encoding, was withdrawn before any release.) |
| 4.5 (draft) | 4.0.0-rc.9 | No byte changes. The layout grammar (§8) names the sealed-class header `Presence` (was `NullFlag`) and the type id part `id=0x...` (was `typeId=0x...`), as `NinoHeader` and `NinoTypeLayoutAttribute` now do; readers of layouts take only the new spelling. |
| 4.6 (draft) | 4.0.0-rc.11 | Adds C# union structs with a Nino type id for the selected case and the case formatter's payload (§7.12). |
| 4.7 (draft) | 4.0.0-rc.11 | Unmanaged nullables are fixed-size wherever many stand together. An element of every sequence of `T?` of raw `T` (arrays, lists, queues, stacks, sets, linked lists, memory, interfaces, multi-dimensional arrays, concurrent and immutable collections, the values of a lookup's group) is the canonical `Nullable<T>` layout, a flag byte, padding to `T`'s alignment and the value, all zero when absent (§6.2; before, only arrays, `List<T?>` and a few more were, the others a presence byte and the value when present). An unmanaged positional `[NinoType]` struct with `T?` or `NinoNullable<T>` fields is raw, its memory in the canonical layout (§5.1 rule 3; before, member by member). New: `NinoNullable<T>`, a raw struct of `2 × size(T)` bytes wherever it stands (§5.1). A single `T?` (a member of a class or of a member-by-member struct, a dictionary's key or value, a pair's or tuple's item) is unchanged (§6.5). Readers check the flags and the zeros of absent values (§9.3). |
| 4.8 (draft) | 4.0.0-rc.11 | Every element of an inline array (`[InlineArray(N)]`) and of a fixed-size buffer (`fixed T X[N]`) is written, back to back (§5.2). Before, a raw struct kept the first element only, and a `[NinoType]` struct left a buffer out. Readers check every element as they check a field of its type (§9.3, §9.10). The layout grammar (§8) gains `raw(n)*c`, `c` values back to back, for such a field; the text of every other type is unchanged. |
