# Nino v4 wire format

**Specification version 4.8 (draft), for Nino 4.0.0-rc.11.**

This document specifies the bytes Nino v4 writes and reads. A reader and a writer built from it, in any language,
exchange data with the .NET implementation (`Nino.Core` plus the code `Nino.Generator` emits). Every rule here was
taken from the source at the commit this file was added in. The examples in [Appendix A](#appendix-a-worked-examples)
are the output of Nino itself. Statements that could not be checked by running Nino are marked **(unverified)**.

How this specification is versioned, and how it relates to Nino's own version, is described in
[§2.7](#27-versioning) and in [README.md](README.md).

## Contents

1. [Terminology and conformance](#1-terminology-and-conformance)
2. [Conventions](#2-conventions)
3. [Primitive and BCL values](#3-primitive-and-bcl-values)
4. [Strings](#4-strings)
5. [Raw values and the canonical layout](#5-raw-values-and-the-canonical-layout)
6. [Collections, tuples and nullables](#6-collections-tuples-and-nullables)
7. [`[NinoType]` objects](#7-ninotype-objects)
8. [Type layout metadata and its grammar](#8-type-layout-metadata-and-its-grammar)
9. [Validation requirements for readers](#9-validation-requirements-for-readers)
10. [Open points and known irregularities](#10-open-points-and-known-irregularities)
- [Appendix A: worked examples](#appendix-a-worked-examples)
- [Appendix B: reference algorithms](#appendix-b-reference-algorithms)

---

## 1. Terminology and conformance

The key words **MUST**, **MUST NOT**, **REQUIRED**, **SHALL**, **SHOULD**, **SHOULD NOT**, **RECOMMENDED**, **MAY**
and **OPTIONAL** are to be interpreted as described in RFC 2119.

- **Writer**: code that produces a payload. **Reader**: code that consumes one.
- **Payload**: the bytes of one top-level value, produced by one top-level serialize call.
- **Declared type**: the static type a value is written or read as: the type passed to the top-level call, the
  declared type of a member, or the element type of a collection. Nino payloads are not self-describing. The
  declared type alone decides how the bytes are read.
- **Runtime type**: the actual type of an object, which differs from the declared type under polymorphism.
- **Body**: the encoding of a `[NinoType]` value without its header (§7.1).
- **Region**: a byte range with an `int32` length in front (§7.5, §7.6).
- **.NET reader / .NET writer**: the reference implementation (`Nino.Core` 4.0.0-rc.8 with generated formatters).

A conforming **writer** MUST produce the exact bytes this document specifies for every value it writes. The only
exceptions are where the specification lists a choice (for example, the iteration order of hash-based collections,
§6.3). A conforming **reader** MUST accept every payload a conforming writer produces for the same declared types.
It MUST also apply the checks in §9 to data it does not trust.

## 2. Conventions

### 2.1 Byte order and alignment

All multi-byte integers and floating-point values are **little-endian**. Nothing is aligned: a value starts right
after the previous one, whatever its size. The .NET implementation refuses to run on big-endian hosts
(`PlatformNotSupportedException`). Implementations on big-endian hosts MUST byte-swap.

The only padding on the wire is inside raw structs (§5) and inside raw nullable elements of sequences (§6.2). Writers
MUST write that padding as zero bytes.

### 2.2 No envelope

A payload has no magic number, no version field, no length and no type descriptor. It is the encoding of the
top-level value under its declared type, followed by the deferred bodies the value needs (§7.10). Nothing else
follows.

A reader that has read the top-level value (and its deferred bodies) stops there. The .NET reader **ignores any
bytes that follow** by default (verified: `Deserialize<int>` of `01 00 00 00 FF FF` returns 1), and rejects them with
`NinoSettings.Untrusted` set. See §9.12.

### 2.3 Integer types

| Name | Size | Encoding |
| --- | --- | --- |
| `u8` / `i8` | 1 | unsigned / two's complement |
| `u16` / `i16` | 2 | little-endian |
| `u32` / `i32` | 4 | little-endian |
| `u64` / `i64` | 8 | little-endian |

#### 2.3.1 String headers (`header`)

String headers (§4) are the only variable-length integers in the format. A `header` is an unsigned integer below
2^32 whose first byte gives its size, as MessagePack's string markers do:

| First byte | Size | Value |
| --- | --- | --- |
| `0x00`..`0x7F` | 1 | the byte itself (0 to 127) |
| `0x80` | 3 | the next two bytes, a `u16` (128 to 65,535) |
| `0x81` | 5 | the next four bytes, a `u32` (65,536 to 2^32 - 1) |
| `0x82`..`0xFF` | | invalid |

- It is **minimal**: a value takes the shortest form that holds it (`0x80` never carries a value below 128, `0x81`
  never one below 65,536).
- A reader knows the size from the first byte alone, and reads the value with one load at a constant offset.

```
0          00
127        7F
128        80 80 00
300        80 2C 01
65535      80 FF FF
65536      81 00 00 01 00
2^32 - 1   81 FF FF FF FF
```

Writers MUST write minimal headers. Readers MUST reject a header that is not minimal, that runs past the data, or
whose first byte is `0x82` or above; see §9.4.

### 2.4 Lengths, counts and null markers

| Marker | Encoding | Used by |
| --- | --- | --- |
| Length / count | `i32`, `>= 0` | collections, regions, keyed entries |
| Null length | `i32` `-1` (`FF FF FF FF`) | collections, `Version`, `BitArray`, ... |
| String header | `header` (§2.3.1): `0` null | strings (§4) |
| Presence byte | `u8`: `0` = null / absent, `1` = present | sealed classes, `T?`, `Lazy<T>`, `Tuple<...>` |
| Null type id | `i32` `0` | non-sealed classes, abstract classes, interfaces, `object` |
| Reference header | `i32`: `0` null, `-1` new, `n > 0` back reference | `trackReferences` types (§7.9) |

- A length or count of `-1` means null. Any other negative length is invalid and readers MUST reject it.
- Writers MUST write presence bytes and `bool` as exactly `0` or `1`, and readers MUST reject any other byte (§9.3).

### 2.5 Booleans and enums

`bool` is one byte, `0` or `1`. An enum is encoded as its underlying integer type (`enum Color : byte` takes 1 byte,
`enum Big : long` takes 8 bytes). Readers do not check enum values against the defined members.

### 2.6 Errors

The .NET reader reports every invalid input as `Nino.Core.NinoDataException` (derived from
`System.InvalidOperationException`) with a message that begins with `Nino:`, running out of data included. The
exceptions are listed in §9.14.

### 2.7 Versioning

- **The format** is versioned with Nino's major version. Nino v4 is not wire-compatible with v3 or with v4 betas
  before the format froze. Payloads carry no version. A writer and a reader agree on the format by agreeing on the
  Nino major version and on the type definitions.
- **Changes inside v4.** A change to the bytes Nino writes is announced in the release notes under "Wire Format"
  (from the `Wire-Format:` trailer of Nino's commits). Each such change bumps this specification's minor version
  and adds a row to the change log in [README.md](README.md).
- **This specification** is versioned `major.minor`. The major version is Nino's (this is `4.x`). The minor version counts
  wire-format changes and normative clarifications within that major version. Editorial fixes do not change it.
- **Schema evolution** (adding members to types) is not format versioning. It is handled per type by the
  version-tolerant and keyed formats (§7.5, §7.6).

---

## 3. Primitive and BCL values

Unless stated otherwise, these values are written **raw**: their bytes, little-endian, with no header. The following
are all raw: integers, `float` (IEEE 754 binary32), `double` (binary64), `Half` (binary16), `char` (one UTF-16 code
unit), `bool` and enums.

| Type | Size | Encoding | Example |
| --- | --- | --- | --- |
| `bool` | 1 | `0` / `1` | `true` → `01` |
| `sbyte` / `byte` | 1 | raw | `-2` → `FE` |
| `short` / `ushort` / `char` | 2 | raw | `0x1234` → `34 12`, `'A'` → `41 00` |
| `int` / `uint` / `float` | 4 | raw | `1.5f` → `00 00 C0 3F` |
| `long` / `ulong` / `double` | 8 | raw | `1.5` → `00 00 00 00 00 00 F8 3F` |
| `Half` | 2 | raw | `1.5` → `00 3E` |
| `nint` / `nuint` | **8** | `i64` / `u64` on every platform | `(nint)(-1)` → `FF` × 8 |
| `Int128` / `UInt128` | 16 | low 64 bits, then high 64 bits | `-2` → `FE FF ... FF` |
| `decimal` | 16 | see §3.1 | `1.5m` → `00 00 01 00 00 00 00 00 0F 00 00 00 00 00 00 00` |
| `Guid` | 16 | see §3.2 | |
| `DateTime` | 8 | see §3.3 | |
| `TimeSpan` | 8 | `i64` ticks (100 ns) | 1 s → `80 96 98 00 00 00 00 00` |
| `DateOnly` | 4 | `i32` day number (days since 0001-01-01) | 2024-01-02 → `46 46 0B 00` |
| `TimeOnly` | 8 | `i64` ticks since midnight | 01:00 → `00 68 C4 61 08 00 00 00` |
| `DateTimeOffset` | 10 | see §3.4 | |
| `Vector2/3/4`, `Quaternion`, `Matrix*` | raw | floats in field order | `Vector3(1,2,3)` → `00 00 80 3F 00 00 00 40 00 00 40 40` |
| `Complex` | 16 | real `f64`, imaginary `f64` | `(1,2)` → `00..F0 3F 00..00 40` |
| `Rune` | 4 | `i32` scalar value | U+1F600 → `00 F6 01 00` |
| `Vector<T>` | — | **not serializable** (see below) | |
| `Vector64<T>` to `Vector512<T>` | 8 to 64 | their lanes in order | `Vector128.Create(1, 2, 3, 4)` → `01 00 00 00 02 00 00 00 ...` |

A 32-bit writer sign-extends `nint` and zero-extends `nuint` to 8 bytes. A 32-bit reader MUST reject a value
outside the destination range. For a single value, .NET passes the wire integer to `new IntPtr(long)` or
`new UIntPtr(ulong)`. The same constructors handle individual items in a generated body. Inside a raw struct
(§5.2), .NET checks the range during layout conversion and throws `NinoDataException` on overflow.

**Unverified on a 32-bit host:** the exception from the constructors. To check for `OverflowException`, read
`00 00 00 80 00 00 00 00` as `nint` and `00 00 00 00 01 00 00 00` as `nuint` on x86 or Arm32. Repeat with the
same values at the field offsets of a raw struct to check the conversion path.

`Vector<T>` has no encoding. It is 16, 32 or 64 bytes, chosen by the CPU of the host .NET runs on. This section is the
one list of widths the other documents point to:

| Host | `Vector<T>` |
| --- | --- |
| CoreCLR x64 and x86 with AVX2 or AVX-512, default settings | 32 bytes |
| CoreCLR x64 with AVX-512 and `DOTNET_MaxVectorTBitWidth=512` | 64 bytes |
| Arm64, Arm32, x64 without AVX2, Mono, IL2CPP (Unity, on x64 too) | 16 bytes |

No width on the wire lets every host read what every other host writes (a 16-byte host
cannot hold 32 bytes of lanes), so no type that is or holds one is serializable: alone, as an element or type argument
of a collection, tuple or `Nullable`, or as a field of a raw struct. Writers MUST NOT write one. The .NET
implementation refuses such a type when its formatter is first resolved (`NotSupportedException`), before any byte is
written or read, and its analyzer reports a member or call that would need one (NINO029). Data that a `Vector<T>`
holds is written in a form of fixed size (an array or fixed buffer of a set number of lanes, `Vector128<T>` or
`Vector256<T>`), from which the program builds its vectors.

### 3.1 `decimal`

Sixteen bytes, in this order: `i32 flags`, `u32 hi32`, `u64 lo64`. The value is
`(-1)^sign × (hi32 × 2^64 + lo64) / 10^scale`. `scale` is bits 16–23 of `flags` (0–28) and `sign` is bit 31. All
other bits of `flags` are zero.

```
1.5m     00 00 01 00 | 00 00 00 00 | 0F 00 00 00 00 00 00 00      (scale 1, 15)
-0.01m   00 00 02 80 | 00 00 00 00 | 01 00 00 00 00 00 00 00      (scale 2, sign, 1)
2^64+3   00 00 00 00 | 01 00 00 00 | 03 00 00 00 00 00 00 00
```

### 3.2 `Guid`

Sixteen bytes. This is the .NET in-memory layout (`Guid.ToByteArray()`): the first group as `u32` little-endian,
the second and third groups as `u16` little-endian, then the last eight bytes in textual order.

```
00112233-4455-6677-8899-aabbccddeeff  →  33 22 11 00 55 44 77 66 88 99 AA BB CC DD EE FF
```

### 3.3 `DateTime`

One `u64`. Bits 0–61 are the ticks (100 ns since 0001-01-01T00:00:00). Bits 62–63 are the kind: `0` Unspecified,
`1` Utc, `2` Local.

```
2024-01-02 03:04:05 Unspecified  80 C0 BF 7A 3F 0B DC 08
                    Utc          80 C0 BF 7A 3F 0B DC 48
                    Local        80 C0 BF 7A 3F 0B DC 88
```

A `Local` value is written with the ticks of its local time. Readers MUST NOT convert it. Kind `3` is a `Local` value in
the repeated hour of a daylight saving change: .NET marks such a time when `ToLocalTime` produces it, writes the mark,
and reads it back as `DateTimeKind.Local`. Readers MUST accept it and treat it as `Local`, and SHOULD keep the mark so
that writing the value back gives the same bytes. See §9.10 for what readers check.

### 3.4 `DateTimeOffset`

Ten bytes: `i64` **UTC** ticks, then `i16` offset in minutes. This is not the in-memory layout. Inside a collection
every element takes exactly 10 bytes, with no padding.

```
2024-01-02 03:04:05 +02:00   80 F0 36 B7 2E 0B DC 08 | 78 00      (UTC 01:04:05)
2024-01-02 03:04:05 -05:30   80 FC 77 94 6D 0B DC 08 | B6 FE      (UTC 08:34:05)
```

Readers MUST reject an offset outside ±14 hours (±840 minutes), and MUST reject UTC ticks that put the UTC or the
local time outside `DateTime`'s range. The .NET reader does both (`Nino: invalid DateTimeOffset`).

### 3.5 Variable-size BCL values

| Type | Encoding |
| --- | --- |
| `BigInteger` | `i32 n` (`n >= 1`), then `n` bytes: the value in two's complement, little-endian, minimal length (`ToByteArray()`). |
| `Version` | `i32 major`. If major is `-1`, the value is null and nothing follows. Otherwise `i32 minor, i32 build, i32 revision`. An undefined build or revision is `-1`. |
| `BitArray` | `i32` bit count `n` (`-1` = null), then `ceil(n/8)` bytes. Bit `i` is bit `i % 8` (LSB first) of byte `i / 8`. Writers MUST zero the unused high bits of the last byte. |
| `Uri` | its `OriginalString` as a string (§4). Null is a null string. |
| `CultureInfo` | its `Name` as a string. The invariant culture is `""`. A reader that creates cultures by name MUST accept only a bounded set of names (.NET 8+: the cultures the runtime ships, by names without a singleton subtag such as `-u-` or `-x-`; custom cultures are invalid data), since .NET keeps every culture it creates for the life of the process. |
| `StringBuilder` | a string, always in the UTF-16 form (§4.1, even header), even when Latin-1 would fit. An empty builder is the empty string (`01`), since a UTF-16 header of `0` is null. Readers MUST accept both forms. |
| `TimeZoneInfo` | the `Id` as a string (null = null zone, and nothing follows), then a second string: null for a zone the system knows (`FindSystemTimeZoneById`), otherwise .NET's `ToSerializedString()` of the custom zone. |

```
BigInteger 0      01 00 00 00 00
BigInteger 255    02 00 00 00 FF 00
BigInteger -1     01 00 00 00 FF
BigInteger -129   02 00 00 00 7F FF
Version 1.2       01 00 00 00 02 00 00 00 FF FF FF FF FF FF FF FF
Version null      FF FF FF FF
BitArray [1,0,1,0,0,0,0,0,1,1]   0A 00 00 00 05 03
TimeZoneInfo UTC  07 55 54 43 | 00
```

`BigInteger` has no null encoding: a `BigInteger` is a struct. A count of `0` reads as zero. Writers MUST NOT write
it. A count of `-1` is invalid.

The custom-zone string of `TimeZoneInfo` is a .NET-specific text format. Non-.NET implementations MAY treat it as
opaque, but it is then not portable (§10, item 4).

---

## 4. Strings

A string has one of two encodings. Which one is chosen per member, by the type's layout (§8): `string` or `utf8`.
The default is `string`.

### 4.1 Default encoding (`string`)

```
header h                    (§2.3.1)
  h == 0          null; nothing follows
  h odd           n = h >> 1 chars (h == 1: ""), then n bytes: Latin-1 (each byte is the code unit U+0000..U+00FF)
  h even, >= 2    n = h >> 1 chars, then n UTF-16LE code units (2n bytes)
```

- A writer MUST use the Latin-1 form when every code unit is `<= U+00FF` (the empty string included: `01`), and
  the UTF-16 form otherwise. The one exception is `StringBuilder`, which always uses UTF-16 (§3.5).
- Both forms of a string of `n` chars have headers of the same size (`2n` and `2n + 1` take as many bytes): one
  byte up to 63 chars, three up to 32,767, five above. A writer can therefore place the chars before it knows which
  form they take.
- `n` is at most `2^31 - 1`, which any header below 2^32 satisfies.
- The string is the sequence of UTF-16 code units, not of Unicode scalars. Unpaired surrogates are written as they
  are, in the UTF-16 form. Readers MUST NOT reject or replace them: the .NET reader returns them unchanged.

```
null        00
""          01
"abc"       07 61 62 63
"é"         03 E9
"ÿ"         03 FF
"a中"       04 61 00 2D 4E
"\uD800"    02 00 D8
"😀"        04 3D D8 00 DE
64 × "a"    80 81 00 61 61 ... 61
```

### 4.2 UTF-8 encoding (`utf8`, members marked `[NinoUtf8]`)

```
header u                    (§2.3.1)
  u == 0         null; nothing follows
  u == 1         ""; nothing follows
  u >= 2         c = u - 1 chars (the length in UTF-16 code units), then header b (byte count), then b bytes of UTF-8
```

- `c` and `b` are each at most `2^31 - 1` (so `u <= 2^31`). Readers MUST reject larger values.
- Writers MUST encode each unpaired surrogate as U+FFFD (`EF BF BD`). U+FFFD is one code unit, so `c` is also the
  length of the string read back.
- Every valid payload satisfies `c <= b <= 3c`. Readers MUST check this, MUST check that `b` bytes remain, and MUST
  reject bytes that are not strict UTF-8 (overlong forms, encoded surrogates, values above U+10FFFF, a sequence cut
  at the end) or that decode to a number of UTF-16 code units other than `c`. The .NET reader does all of this.

```
"é😀"         04 | 06 | C3 A9 F0 9F 98 80
"a\uD800"     03 | 04 | 61 EF BF BD
null          00
""            01
```

---

## 5. Raw values and the canonical layout

### 5.1 Which values are raw

A value is **raw** when it is written as one block of bytes in the **canonical layout** (§5.2). The following are
raw:

1. Every type in the raw rows of §3 and every enum.
2. An unmanaged struct that is not a `[NinoType]` (no reference fields at any depth), whatever its fields. This
   excludes `Nullable<T>`, `ValueTuple<...>`, `KeyValuePair<,>` and `DateTimeOffset` themselves, which have encodings
   of their own (§6.5, §6.6, §3.4); as fields of such a struct they are part of its raw bytes, in the canonical layout
   of §5.2.
3. A `[NinoType]` struct that is unmanaged, positional (§7.4), has sequential layout, has no custom formatter on any
   member, serializes every instance field (backing fields included), and whose `[NinoType]` struct fields are all
   raw too. Its layout metadata has `raw=true`. A closed generic `[NinoType]` struct (`Pad<int>`) is raw exactly
   when its definition is, whatever its type arguments: a field of a type parameter makes every instance member by
   member, as the definition's layout metadata says.
   A `T?` field (`T` raw) and a `NinoNullable<T>` field do not make it member by member: they are part of its raw
   bytes, the `T?` in the canonical `Nullable<T>` layout of §5.2 (the element of §6.2: a flag byte, padding to `T`'s
   alignment, the value, all `0` when there is none), not the presence byte and optional value a `T?` member of a
   member-by-member type takes (§6.5).

Every other struct is written member by member (§7.4), with no padding.

A struct marked `[InlineArray(N)]` declares one field for its `N` elements (§5.2) and is serializable only as a raw
struct. One of a type that is not unmanaged (`string`), and a `[NinoType]` one of more than one element that rule 3
leaves out, have no encoding: writers MUST NOT write their first element in place of the value. .NET refuses them
(analyzer NINO047, and `NotSupportedException` for the first).

`NinoNullable<T>` (Nino.Core; `T` raw) is a raw struct under rule 2, and has this one encoding wherever it stands, as
a value, a member, an element of any collection or a field of a raw struct: `2 × size(T)` bytes, a **presence** of
`size(T)` bytes (its first byte `1` when there is a value and `0` when there is none, its other bytes `0`), then the
value in `T`'s canonical layout, all `0` when there is none. Its layout metadata names the two parts as it names
`Nullable<T>`'s inside a raw struct: `raw(2n){hasValue:bool@0:raw(1),value:T@n:...}`. It is not the encoding of
`T?`: a single `T?` is a presence byte and the value only when present (§6.5), and an element of a `T?` sequence is
`A + size(T)` bytes (§6.2), which is the same bytes only where `T` is as large as its alignment (`int`, `long`,
`double`, `bool`, `DateTime`, an enum).

| Value | Bytes |
|---|---|
| `NinoNullable<int>` = 5 | `01 00 00 00 05 00 00 00` (8; an element of an `int?` sequence is the same) |
| `NinoNullable<int>` without a value | 8 × `00` |
| `NinoNullable<decimal>` = 1 | `01`, 15 × `00`, then the `decimal` (32; an element of a `decimal?` sequence is 24) |

For each type, the layout metadata (§8) is the normative statement of whether it is raw: `raw=true`, or a member
encoding `raw(n)` / `raw(n){...}`. The rules above explain where that comes from.

### 5.2 The canonical layout

The canonical layout is the one CoreCLR uses for the struct on a 64-bit host (x64 and Arm64, .NET 8 and later),
fixed where CoreCLR's own layout changed between versions (`DateTimeOffset`, below). It does not depend on the
runtime that writes or reads it. Implementations MUST compute it as follows (`NinoLayoutCore.Measure`, also given in
[Appendix B.2](#b2-canonical-layout)):

- **Leaves** (size, alignment): 1-byte types (1, 1). 2-byte types (2, 2). 4-byte types (4, 4). 8-byte primitives,
  `DateTime` and `TimeSpan` (8, 8). `decimal` (16, 8). `Guid` (16, 4). `Int128` and `UInt128` (16, 16). Enums are
  their underlying type. `nint`, `nuint`, pointers and function pointers (`delegate*`) (8, 8): `nint` sign-extended,
  the others zero-extended where the host's pointer is 4 bytes. (.NET knows a `delegate*` field from the generated
  registry, not from reflection, which reports it as an `IntPtr` on Mono and IL2CPP: every runtime zero-extends it.)
  `Vector64<T>` (8, 8), `Vector128<T>` (16, 16), `Vector256<T>` (32, 32), `Vector512<T>`
  (64, 64): x64 CoreCLR's alignments (Arm64 aligns the last two to 16, Arm32 every one to 8). `Vector<T>` is not a
  leaf: a struct holding one is not serializable (§3).
- **BCL structs of private fields**, as .NET 10 declares them: `KeyValuePair<K, V>` is sequential `{ K key; V value; }`;
  `Nullable<T>` is sequential `{ bool hasValue; T value; }` (`value` zero when there is none); `Complex`
  `{ double; double; }`; `Range` `{ Index; Index; }`; `Half`, `DateOnly`, `TimeOnly`, `Index` and `Rune` are leaves of
  their size. `DateTimeOffset` is auto-layout `{ DateTime dateTime; int offsetMinutes; }`, which the rule below places
  as 16 bytes aligned to 8: the offset in minutes as an `i32` at 0, four zero bytes, then the UTC ticks as a `u64`
  (kind bits zero) at 8. (.NET 8 and Mono keep the minutes in a `short`, and Mono puts the date
  first; .NET 10 lays it out as here.)
- **Structs**: fields in declaration order. The effective alignment of a field is `min(field alignment, Pack)`,
  where `Pack` comes from `[StructLayout(Pack = n)]` (0 means no limit).
  - Sequential layout: each field goes at the next multiple of its effective alignment after the end of the
    previous field.
  - Explicit layout: each field goes at its `[FieldOffset]`.
  - The struct's alignment is the largest effective alignment of its fields. Its size is the end of its furthest
    field rounded up to that alignment, then raised to `[StructLayout(Size = n)]` if that is larger.
  - Structs nest: a struct field is laid out the same way, then placed as one field.
- **Repeated fields**: two kinds of struct declare one field that stands for `N` values of its type. All `N` are part
  of the layout, back to back: element `i` is at `i × size(field)`.
  - An **inline array** is a struct marked `[InlineArray(N)]`. Its alignment is that of a struct with its one field,
    and its size is `N` times that struct's size. This is more than the elements take only where the size of an
    element is not a multiple of its alignment: three structs of an `int` and `Size = 7` are at 0, 7 and 14, in an
    inline array of 24 bytes.
  - A **fixed-size buffer** is a field `fixed T X[N]`, `T` a primitive type: `N × size(T)` bytes, aligned as `T`.
  - Every element is a field of its type: its padding is written as zeros, and what a reader checks in such a field
    it checks in each element (§9.3, §9.10).
- `LayoutKind.Auto` with more than one field (every `ValueTuple`, `DateTimeOffset`, and user structs that ask for it)
  is placed by 64-bit CoreCLR's auto-layout rule (its type loader, and crossgen2's
  `MetadataFieldLayoutAlgorithm.ComputeAutoFieldLayout`):
  - **Primitive fields** (integers, `bool`, `char`, `float`, `double`, `nint`, `nuint`, pointers, function pointers, enums) first, by
    size from 8 bytes down to 1, in declaration order within a size, each at the next multiple of its size.
  - **Struct fields** (every other value type: `DateTime`, `TimeSpan`, `decimal`, `Guid`, tuples...) after them, in
    declaration order, each at the next multiple of its own alignment.
  - The struct's alignment is 8 when it has a primitive field, else the largest alignment of its fields; where its
    fields end within 8 bytes, it is instead the least power of two that holds them. Its size is the end of its
    furthest field rounded up to its alignment. `Pack` and `Size` do not apply.
  - So `(int, long)` is the `long` at 0 and the `int` at 8 (16 bytes); `(byte, short)` the `short` at 0 and the `byte`
    at 2 (4 bytes, aligned to 4); `(int, int)` 8 bytes aligned to 8; `(int, int, int)` 16 bytes; `(byte, DateTime, int)`
    the `int` at 0, the `byte` at 4, the `DateTime` at 8; `(byte, Guid)` 24 bytes.
- An empty struct (no instance fields) is raw with a size of 1, as in CoreCLR: it is written as one `00` byte, at
  the top level, as a member and as each element of a collection. Its layout is the bare `raw` encoding
  (`raw=true; ... members=raw` for a `[NinoType]`). Readers MUST read and skip that byte (verified: corpus cases
  `struct-root-empty` and `empties`).
- Every byte not covered by a leaf is padding. Writers MUST write it as `00`.

| Struct | Canonical bytes |
| --- | --- |
| `{ byte A; long B; }` = `{1, 2}` | `01 00 00 00 00 00 00 00 02 00 00 00 00 00 00 00` (16) |
| same, `Pack = 1` | `01 02 00 00 00 00 00 00 00` (9) |
| `Explicit, Size = 12 { [0] int A; [8] short B; }` = `{1, 2}` | `01 00 00 00 00 00 00 00 02 00 00 00` (12) |
| `{ int A; decimal D; }` = `{1, 1m}` | `01 00 00 00 00 00 00 00 \| 00 00 00 00 00 00 00 00 01 00 00 00 00 00 00 00` (24) |
| `{ bool A; int B; }` = `{true, 2}` | `01 00 00 00 02 00 00 00` (8) |
| `{ byte A; Int128 B; }` = `{1, -2}` | `01`, 15 × `00`, `FE`, 15 × `FF` (32) |
| `{ int A; (int, long) B; }` = `{1, (2, 3)}` | `01 00 00 00 00 00 00 00 \| 03 00 00 00 00 00 00 00 02 00 00 00 00 00 00 00` (24) |
| `{ byte A; (byte, short) B; }` = `{1, (2, 3)}` | `01 00 00 00 \| 03 00 02 00` (8) |
| `{ byte A; KeyValuePair<int, long> B; }` = `{1, (2, 3)}` | `01`, 7 × `00`, `\|`, `02 00 00 00 00 00 00 00 03 00 00 00 00 00 00 00` (24) |
| `{ int A; DateTimeOffset B; }`, `A` = 1, `B` at −01:30 | `01`, 7 × `00`, `\|`, `A6 FF FF FF 00 00 00 00`, `\|`, `B`'s UTC ticks as a `u64` (24) |
| `{ int A; nint B; }` = `{1, -1}` | `01 00 00 00 00 00 00 00 FF FF FF FF FF FF FF FF` (16, on every host) |
| `{ byte A; Vector256<long> B; }` = `{1, (1, 2, 3, 4)}` | `01`, 31 × `00`, `\|`, `01`, 7 × `00`, `02`, 7 × `00`, `03`, 7 × `00`, `04`, 7 × `00` (64) |
| `[InlineArray(3)] { int }` = `{1, 2, 3}` | `01 00 00 00 02 00 00 00 03 00 00 00` (12) |
| `{ byte A; [InlineArray(3)] { int } B; short C; }` = `{1, {2, 3, 4}, 5}` | `01 00 00 00 \| 02 00 00 00 03 00 00 00 04 00 00 00 \| 05 00 00 00` (20) |
| `{ byte A; fixed short B[3]; int C; }` = `{1, {2, 3, 4}, 5}` | `01 00 \| 02 00 03 00 04 00 \| 05 00 00 00` (12) |
| `[InlineArray(2)] { { byte A; long B; } }` = `{{1, 2}, {3, 4}}` | `01`, 7 × `00`, `02`, 7 × `00`, `\|`, `03`, 7 × `00`, `04`, 7 × `00` (32) |
| `[InlineArray(3)] { [Size = 7] { int } }` = `{1, 2, 3}` | `01 00 00 00 00 00 00 \| 02 00 00 00 00 00 00 \| 03 00 00 00 00 00 00 \| 00 00 00` (24) |
| `[NinoType] { int X; byte Y; }` = `{1, 2}` | `01 00 00 00 02 00 00 00` (8) |
| `[NinoType] { int Id; long? Total; }` = `{1, 2}` | `01 00 00 00 00 00 00 00 \| 01 00 00 00 00 00 00 00 02 00 00 00 00 00 00 00` (24) |
| same, `Total` = null | `01 00 00 00`, 20 × `00` (24) |

The bytes of a raw value are copied as they are. Readers MUST NOT normalize them: a `bool` field holding `2` is
written as `02`.

Runtimes whose memory layout differs (32-bit hosts, Mono, IL2CPP, .NET 8 for `DateTimeOffset`, .NET 7
for `Int128`, Arm64 for the wide vectors) convert each value field by field into the canonical layout;
[docs/layouts.md](../layouts.md) lists the measured layout of each BCL struct on each runtime. The bytes on the wire
are the same on every runtime: a writer in any runtime or language MUST write the canonical bytes, and a reader MUST
read them as such.

---

## 6. Collections, tuples and nullables

### 6.1 Sequences

```
i32 count        -1 = null
element × count
```

Every one-dimensional collection uses this encoding. Each element is encoded under the element's declared type.
This covers:

- `T[]`, `List<T>`, `HashSet<T>`, `SortedSet<T>`, `LinkedList<T>`, `Queue<T>`, `Stack<T>`;
- the concurrent collections (`ConcurrentQueue`, `ConcurrentStack`, `ConcurrentBag`, `BlockingCollection`);
- `ObservableCollection<T>`, `ReadOnlyCollection<T>`, `ReadOnlyObservableCollection<T>`, `Collection<T>`;
- the interfaces `IEnumerable<T>`, `ICollection<T>`, `IList<T>`, `IReadOnlyCollection<T>`, `IReadOnlyList<T>`,
  `ISet<T>`, `IReadOnlySet<T>`, `IProducerConsumerCollection<T>`;
- `FrozenSet<T>` (.NET 8+) and `ReadOnlySet<T>` (.NET 10+);
- `Memory<T>`, `ReadOnlyMemory<T>`, `ReadOnlySequence<T>`, `ArraySegment<T>`;
- the immutable sequences (`ImmutableArray<T>`, `ImmutableList<T>`, `ImmutableQueue<T>`, `ImmutableStack<T>`,
  `ImmutableHashSet<T>`, `ImmutableSortedSet<T>`), their interfaces (`IImmutableList<T>`, ...) and the builders of
  `ImmutableArray`, `ImmutableList`, `ImmutableHashSet` and `ImmutableSortedSet`;
- a dictionary's `KeyCollection` (read into a new dictionary with default values) and `ValueCollection` (written
  only);
- user classes that derive from or implement these collections.

The BCL's non-generic collections use it too, with every element an `object` (§7.8): `IEnumerable`, `ICollection`,
`IList`, `ArrayList`, `Queue`, `Stack` and subclasses of `CollectionBase`. `StringCollection` is a sequence of strings,
and `NameValueCollection` one of pairs `(string, sequence of strings)`.

When the elements are raw (§5), the elements follow as one contiguous block of `count × size` bytes. This produces
the same bytes as writing them one by one. When they are `T?` of a raw `T`, each is a slot of a fixed size (§6.2),
not the single `T?` of §6.5.

Element order:

| Collection | Order |
| --- | --- |
| arrays, lists, `LinkedList`, `Queue`, `ConcurrentQueue`, `ImmutableQueue` | index order / head to tail |
| `Stack<T>`, `ConcurrentStack<T>`, `ImmutableStack<T>`, `Stack` | **bottom to top** (the first pushed comes first) |
| `SortedSet`, `ImmutableSortedSet` | sorted order |
| `HashSet`, `ImmutableHashSet`, `FrozenSet`, `ReadOnlySet`, `ConcurrentBag`, interfaces | enumeration order (unspecified; readers MUST NOT depend on it) |
| `PriorityQueue<TElement, TPriority>` | the heap's array order, as `(element, priority)` pairs (§6.4) |

Null and empty values:

- A `Memory<T>`, `ReadOnlyMemory<T>` or `ReadOnlySequence<T>` cannot be null. Its default value is written as count `0`.
- A default `ArraySegment<T>` (no array) is written as `-1`.
- A default `ImmutableArray<T>` is written as `-1`, and `-1` reads back as a default `ImmutableArray<T>`.
- Jagged arrays nest: `int[][] {{1}, null}` → `02 00 00 00 | 01 00 00 00 01 00 00 00 | FF FF FF FF`.

```
int[] {1, 2}              02 00 00 00 01 00 00 00 02 00 00 00
int[] null                FF FF FF FF
string[] {"a", null, ""}  03 00 00 00 03 61 00 01
bool[] {true, false}      02 00 00 00 01 00
Stack<int> push 1, 2      02 00 00 00 01 00 00 00 02 00 00 00
```

### 6.2 Raw nullable elements: the fixed stride

Every sequence of §6.1 whose element type is `T?` with a raw `T` is written as a count followed by `count` elements of **stride `S = A + size(T)`**. Here `A` is `T`'s
canonical alignment and `size(T)` its canonical size. Each element is laid out like this:

```
offset 0       u8 hasValue (0 / 1)
offset 1..A-1  00 padding
offset A       T in the canonical layout, all zero when hasValue = 0
```

| `T` | `A` | stride |
| --- | --- | --- |
| `byte` | 1 | 2 |
| `int` | 4 | 8 |
| `long`, `double`, `DateTime` | 8 | 16 |
| `decimal` | 8 | 24 |
| `Guid` | 4 | 20 |
| `{byte; long}` | 8 | 24 |
| `[NinoType] {int; byte}` | 4 | 12 |

```
int?[]  {1, null}   02 00 00 00 | 01 00 00 00 01 00 00 00 | 00 00 00 00 00 00 00 00
byte?[] {1, null}   02 00 00 00 | 01 01 | 00 00
```

This applies to every sequence, whatever holds it: arrays, lists, sets, queues, stacks, linked lists, the
concurrent and immutable collections, `Memory` and its relatives, the collection interfaces, the elements of a
multi-dimensional array (§6.7) and of a lookup's groups (§6.4): `Queue<int?> {1, null}`, `IList<int?> {1, null}` and
`HashSet<int?> {1, null}` are the bytes of `int?[] {1, null}` above. The layout metadata says so: `seq(raw(S){...})`,
`grid(r,raw(S){...})`, `group(K,raw(S){...})`.

A raw struct field uses the same slot (§5.1). A member written individually, a dictionary's key or value, the
item of a pair or a tuple and the element or priority of a `PriorityQueue` are single values (§6.5), also inside a
sequence (`Dictionary<int, int?>`, `List<(int, int?)>`, `KeyValuePair<string, int?>[]`). A `T?` element whose `T` is
not raw also uses the single-value encoding (`DateTimeOffset?`, a value tuple, a struct holding a reference): `seq(nullable(...))`. But see §10, items 1
and 2.

Nino up to 4.0.0-rc.10 wrote the slot only for `T?[]`, `List<T?>` and types derived from it, and a single `T?` per
element in every other sequence. A reader of this version does not read such data.

### 6.3 Maps

```
i32 count        -1 = null
(key, value) × count
```

This covers `Dictionary`, `SortedDictionary`, `SortedList`, `ConcurrentDictionary`, `OrderedDictionary<TKey, TValue>`
(.NET 10+, insertion order), `FrozenDictionary` (.NET 8+), `ReadOnlyDictionary`, `IDictionary`, `IReadOnlyDictionary`,
`ImmutableDictionary`, `ImmutableSortedDictionary`, `IImmutableDictionary`, the two immutable builders, and user
subclasses. Sorted maps are written in key order. Hash maps are written in enumeration order, which is unspecified.

The non-generic maps have `object` keys and values (§7.8): `IDictionary`, `IOrderedDictionary`, `Hashtable`, the
non-generic `SortedList`, `OrderedDictionary`, `HybridDictionary`, `ListDictionary` and subclasses of
`DictionaryBase`. `StringDictionary` is a map of strings.

"Key order" is the order of the collection's comparer, and the default comparer of a .NET sorted collection
(`Comparer<T>.Default`) is culture-sensitive for `string` keys (`string.CompareTo`, the current culture's
collation): `"a"` sorts before `"B"`, unlike ordinal order (`"B" < "a"`), and the order can differ between
cultures, ICU versions and invariant-globalization mode. Other keys (integers, enums, `Guid`, ...) sort as their values. Therefore:

- A reader in another language MUST keep the entries in wire order (or accept any order) and MUST NOT reject or
  re-sort a sorted map or set whose string keys are not in ordinal order. The same applies to `SortedSet<string>`,
  `ImmutableSortedSet<string>`, `SortedList<string, ...>` and `ImmutableSortedDictionary<string, ...>`.
- A writer in another language cannot reproduce .NET's string order in general. It SHOULD write the entries in the
  order it was given them (as read), or in ordinal order when it builds the map itself. .NET reads either: it
  checks the order with its own comparer and inserts the entries one at a time when they are not in that order. The bytes then differ from what .NET would write for the same map.

```
Dictionary<int,string> {1:"a"}             01 00 00 00 | 01 00 00 00 03 61
SortedDictionary<string,int> {b:2, a:1}    02 00 00 00 | 03 61 01 00 00 00 | 03 62 02 00 00 00
```

### 6.4 Groupings and priority queues

- `IGrouping<TKey, TElement>`: `i32 count` (`-1` = null), then the key, then `count` elements.
- `ILookup<TKey, TElement>`: `i32 groupCount` (`-1` = null), then for each group `i32 count`, the key and the
  elements. The count comes before the key.
- `PriorityQueue<TElement, TPriority>` and its `UnorderedItems`: `i32 count` (`-1` = null), then `count` pairs
  `(element, priority)` in the heap's internal order.

```
ILookup<int,int> {1:[1,3], 2:[2]}   02 00 00 00 | 02 00 00 00 01 00 00 00 01 00 00 00 03 00 00 00 | 01 00 00 00 02 00 00 00 02 00 00 00
PriorityQueue {("a",2), ("b",1)}    02 00 00 00 | 03 62 01 00 00 00 | 03 61 02 00 00 00
```

### 6.5 Nullable values, `Lazy<T>` and `Tuple<...>`

- `T?` (a nullable value type): a presence byte, then `T` when present. This holds at every place a single `T?`
  appears: members, the keys and values of maps, the items of pairs and tuples. The exceptions, where `T` is raw, are
  the places a `T?` is copied as memory: the elements of a sequence (§6.2) and the fields of a raw struct (§5.1).
- `Lazy<T>`: the same as `T?`, holding the lazy's `Value`.
- `Tuple<T1, ...>` (a class): a presence byte, then the items in order. The eighth item of an 8-tuple is its rest,
  itself a `Tuple` with a presence byte; a null rest is rejected.

```
int? null         00
int? 5            01 05 00 00 00
Color? Green      01 02
Tuple<int,string> (1,"a")   01 | 01 00 00 00 | 03 61
```

### 6.6 `ValueTuple` and `KeyValuePair`

The items are written in order, each under its own type, with **no padding and no header**. This holds even when
every item is raw: `(byte, int)` takes 5 bytes, alone and inside a `List`. A `ValueTuple` of 8 or more items (a
`ValueTuple` whose eighth argument holds the rest) is written the same way, every item in order, and published as one
`tuple(...)` of all its items.

```
(byte, int) (1, 2)                01 02 00 00 00
List<(byte,int)> {(1,2)}          01 00 00 00 | 01 02 00 00 00
KeyValuePair<int,string> (1,"a")  01 00 00 00 03 61
```

A `DictionaryEntry` is a pair of `object`s.

### 6.7 Multi-dimensional arrays

```
i32 len0         -1 = null; nothing follows
i32 length × (rank - 1)
elements × (len0 × len1 × ...), row-major (last index varies fastest)
```

Ranks 2 to 32 are supported. Only `len0` may be `-1`. The other lengths, and `len0` when it is not null, MUST be
`>= 0`. Lower bounds are not written. A .NET writer accepts an array whose lower bounds are not zero and writes the
same bytes as the zero-based array of the same lengths; a reader allocates a zero-based array.

```
int[2,3] {{1,2,3},{4,5,6}}   02 00 00 00 03 00 00 00 | 01.. 02.. 03.. 04.. 05.. 06..
int[0,3]                     00 00 00 00 03 00 00 00
int[,] null                  FF FF FF FF
```

### 6.8 Collections are values

The same collection instance in two places is written twice. Reference tracking (§7.9) covers `[NinoType]` objects
only.

---

## 7. `[NinoType]` objects

### 7.1 Headers

The header depends on the **declared** type, as published in its layout (`header=`, §8):

| Declared type | Layout `header` | Header bytes |
| --- | --- | --- |
| struct | `None` | none (a struct is never null) |
| sealed class | `Presence` | presence byte: `00` null, `01` present |
| non-sealed class, abstract class, interface, `record` class, `object` | `TypeId` | `i32` type id of the runtime type, `0` = null |

A record class that is not sealed is a non-sealed class, so it gets a type-id header. With `trackReferences` the
header changes (§7.9).

The body follows the header unless the value is null or its body was deferred (§7.10).

### 7.2 Type ids

The type id is the 32-bit **FNV-1a** hash of the type's **id name**. The hash runs over each UTF-16 code unit,
feeding first its low byte and then its high byte:

```
h = 2166136261
for each UTF-16 code unit c of name:
    h = (h XOR (c & 0xFF)) × 16777619        mod 2^32
    h = (h XOR (c >> 8))   × 16777619        mod 2^32
if h == 0: h = 1
id = h reinterpreted as i32
```

The **id name** is the `[NinoFormerName("...")]` argument of the type, when it has one. Otherwise it is the
runtime-form name (`NinoTypeId.GetRuntimeName`).

A former name replaces the entire name, including generic arguments. For example, with
`[NinoFormerName("Old.Name")]` on `Box<T>`, both `Box<int>` and `Box<string>` have wire id `A578B9DB`.
The generator reads the attribute on the original definition. The runtime uses the same name for the wire id
and keeps the runtime name for lookups by type. NINO027 warns when a generic type uses a former name in
polymorphic dispatch. Registering two different types with that id in one subtype table throws
`InvalidOperationException`.

Without a former name, the rules are:

- `Namespace.Name`, or `Name` alone when the type has no namespace.
- Nested types: `Namespace.Outer+Inner`, with the outer chain joined by `+`.
- Generic types: the name without the arity suffix, then `<`, the argument names joined by `,` **(no space)**, then
  `>`. Each argument is written in this same form, with full namespaces (`System.Int32`, not `int`). For a generic
  type nested in a generic type, all the arguments (the outer type's and its own) come at the end, after the last
  name.
- Arrays: the element's name, then `[]`, or `[` plus `rank - 1` commas plus `]` (`System.Int32[,]`).

| Name | Id (hex, as `u32`) | Bytes on the wire |
| --- | --- | --- |
| `Spec.Small` | `F8B7D639` | `39 D6 B7 F8` |
| `Spec.Outer+Inner` | `0FF257FA` | `FA 57 F2 0F` |
| `Spec.Box<System.Int32>` | `6781EE38` | `38 EE 81 67` |
| `Spec.Box<System.String>` | `F0DD44FF` | |
| `Spec.Box<System.Collections.Generic.List<System.Int32>>` | `CB133F4F` | |
| `Spec.Box<System.Int32[]>` | `140E75B6` | |
| `Spec.Box<System.Int32[,]>` | `803DF882` | |
| `Old.Name` (a `[NinoFormerName("Old.Name")]` type) | `A578B9DB` | |
| `""` | `811C9DC5` | |
| `a` | `2B24D044` | |

The layout metadata publishes the id of every non-generic type (`id=`). For a generic type definition it
publishes `0`, and the id of each closed type MUST be computed from its name as above.

### 7.3 Members and their order

Each type's layout (§8) lists its members in the order they are written. **That list is normative.** The rules the
generator follows to build it are given here for reference:

- The body holds the members of the whole hierarchy: the root `[NinoType]` base first, then each derived level down
  to the type itself.
- The members of a `[NinoType]` interface come first in the first class that implements it.
- Within a level, members appear in declaration order. With `autoCollect: false` they are ordered by their
  `[NinoMember(n)]` index instead, then by name (ordinal).
- An `override` is written once, at its base's position. A member hidden with `new` is a separate member, and the
  base's member comes first.
- Private members of a base class are not included. A get-only auto-property is included only when a constructor
  parameter restores it.

### 7.4 Positional format (`format=Positional`)

The body is the members, in order, each in its own encoding, with **no padding, no lengths and no names**. A
struct body is the same: a non-raw struct has no header and no padding.

```
sealed class Mixed { int A; byte B; long C; string D; short E; short F; } = {1, 2, 3, "x", 4, 5}
01 | 01 00 00 00 | 02 | 03 00 00 00 00 00 00 00 | 03 78 | 04 00 | 05 00
```

A fixed-size buffer is a member like any other, in each of the three formats: its `N` values back to back,
`N × size(T)` bytes, with no count in front.

```
struct Samples { byte A; fixed short B[3]; string C; } = {1, {2, 3, 4}, "x"}
01 | 02 00 03 00 04 00 | 03 78
```

### 7.5 Version-tolerant format (`format=VersionTolerant`)

```
header | i32 L | members of the whole hierarchy, root first (L bytes)
```

- `L` counts the bytes of the members. It does not count the header or `L` itself. A type with no members still
  writes `L = 0`.
- **Reading.** The reader limits itself to the `L` bytes. Before each member it checks whether the region is
  exhausted.
  - When the region is exhausted, the remaining members keep their current value (when reading into an existing
    object) or their default.
  - Bytes left over after the last known member are skipped.
  - A member that is only partly inside the region is an error.
- When the length has bit 31 set, the region carries a section of deferred bodies (§7.10.3).
- Only members appended to the most derived type are tolerated. An appended base member shifts every derived
  member that follows it.
- A version-tolerant struct has no header: `TolStruct { int X = 1 }` → `04 00 00 00 01 00 00 00`.
- A version-tolerant struct is never raw. Only the type's own `format` makes it version tolerant (before 4.0 the
  compile-time symbol `WEAK_VERSION_TOLERANCE` did so for a whole assembly; it was removed). The layout metadata shows
  the format (`format=VersionTolerant`).

### 7.6 Keyed format (`format=Keyed`)

```
header | i32 L | entries (L bytes)
entry = i32 key | i32 len | value (len bytes)
```

- **Keys.** The key of a member is the FNV-1a hash (§7.2, including the `0 → 1` rule) of its C# name. A member
  hidden by a `new` member in a derived type, when both are serialized, uses `DeclaringTypeSimpleName.Name`. The
  layout publishes each key (`:key=0x...`) and its former-name keys (`:former=0x...,...`). Implementations MUST use
  the published keys rather than recompute them.
- **Writing.** Writers MUST write one entry for every member, in layout order. A member with a null value still
  gets its entry: for example `len = 4` with the value `FF FF FF FF`.
- **Reading.**
  - Readers MUST accept entries in any order.
  - For each entry, the reader looks the key up among the member keys and the former keys of the type. When it
    finds a match, it reads the value from exactly `len` bytes. Otherwise it skips `len` bytes.
  - Members with no entry keep their current or default value.
  - When a key appears more than once, the .NET reader silently keeps the last one (§9.8).
  - A value that reads past `len` is an error. Writers MUST make `len` the exact size of the value, and readers MUST
    reject a known member whose value leaves bytes unread in its entry (`Nino: bytes left over at the end of a keyed
    member`). Entries of unknown keys are skipped whole.
- Keyed types are never raw. A keyed type that is also a `[NinoType]` collection puts its elements inside the
  region, before the entries (§7.7).

### 7.7 `[NinoType]` collections

A `[NinoType]` class or struct that is also a collection (for example `class Bag : List<int> { string Tag; }`) writes
the collection's elements first, then its members. The layout shows this with a first entry `[elements]::<encoding>`.

| Format | Body |
| --- | --- |
| Positional | `elements | members` |
| VersionTolerant | `elements | i32 L | members`: the elements are **outside** the region |
| Keyed | `i32 L | elements | entries`: the elements are **inside** the region, before the entries |

```
Bag (non-sealed, so a type id header) {1}, Tag = "t"
9A 4F 30 73 | 01 00 00 00 01 00 00 00 | 03 74
```

```
TolBag : List<int>, VersionTolerant, {1}, Tag = "t"   D5 08 56 C7 | 01 00 00 00 01 00 00 00 | 02 00 00 00 03 74
KeyBag : List<int>, Keyed, {1}, Tag = "t"             A5 B3 61 8A | 12 00 00 00 | 01 00 00 00 01 00 00 00 | 57 4F FF 26 02 00 00 00 03 74
```

### 7.8 Polymorphism

- A value whose declared type has a `TypeId` header is written as the id of its **runtime** type, then the body of
  the runtime type (in that type's own format). There is no presence byte, even when the runtime type is sealed.
- A `[NinoType]` struct held through a `[NinoType]` interface or `object` is written as its type id followed by its
  struct body.
- **Reading under a declared base or interface** (`T`): readers MUST accept only ids of registered `[NinoType]`
  types that are assignable to `T`. An unknown id, or the id of a type that is not a subtype, is an error.
- **Reading under `object`**: any registered `[NinoType]` id is accepted, including closed generic types.
  - In .NET, an id it has never seen makes the reader scan every loaded assembly once, looking for a type with that
    id (§9.6).
  - Implementations SHOULD restrict `object` to an explicit set of types.

```
Shape s = new Circle { Id = 1, R = 2f }      AC 2B C0 ED | 01 00 00 00 | 00 00 00 40
Circle c (declared as the sealed Circle)     01 | 01 00 00 00 | 00 00 00 40
IAnimal a = new Dog { Name = "d", Age = 3 }  92 46 6C 92 | 03 64 | 03 00 00 00
List<Shape> {Circle(1,1f), Square(2,2f), null}
  03 00 00 00 | AC 2B C0 ED 01 00 00 00 00 00 80 3F | 1F 27 E7 8F 02 00 00 00 00 00 00 40 | 00 00 00 00
```

### 7.9 Reference tracking (`trackReferences=true`)

Subtypes inherit tracking from a tracked type. Every tracked object carries a **reference header**:

```
i32 r     0 = null
          -1 = a new object; its encoding follows
          n > 0 = the n-th new object written in this payload (1-based)
```

New objects are numbered in the order their `-1` headers are written, across the whole payload. This includes
objects inside regions and deferred bodies. One numbering is shared by every slot type. How the header combines with
the slot's header depends on the slot:

| Slot (declared type) | Encoding |
| --- | --- |
| tracked sealed class | `r`, then the body when `r == -1` (no presence byte) |
| tracked non-sealed class or interface | `r`, then when `r == -1`: the type id, then the body |
| untracked declared type (`object`, an untracked base or interface) holding a tracked object | the type id, then `r`, then the body when `r == -1` |

In the third form, a back reference is 8 bytes (id, index). The index MUST name an object whose type matches the id.

```
sealed tracked Node {V, Next}, n.Next = n:      FF FF FF FF | 01 00 00 00 | 01 00 00 00
non-sealed tracked TNode, t.Next = t:           FF FF FF FF | 62 41 7C 78 | 01 00 00 00 | 01 00 00 00
sealed Holder { object Any; Node N; }, Any = N = node{5, null}:
  01 | 06 2E 6C 29 FF FF FF FF 05 00 00 00 00 00 00 00 | 01 00 00 00
```

### 7.10 Deep nesting and deferred bodies

To bound stack use, deeply nested class bodies are moved out of line. Shallow data is unaffected: nothing on the
wire marks deferral when it does not happen. **Every reader MUST implement this section.** Payloads nested more than
128 class bodies deep (a linked list of 130 nodes is enough) cannot be read without it.

#### 7.10.1 Depth

- The depth `D` is the number of `[NinoType]` **class** bodies open at the current position. It is 0 at the top
  level and when a deferred body starts (see below).
- Struct bodies, collections, tuples and other built-in types do not count. Struct bodies, union bodies and
  collections that can hold themselves still count toward the limit of 512 below (§9.9).
- A class body opens (`D` increases by 1) after its header, and closes when its last member has been written.

When a class body is about to open while `D >= 128` (`NinoDepth.Inline`):

- If the runtime type is **deferrable**, the header (presence byte, type id or reference header) is written as
  usual, **but the body is not**. The object is queued instead.
- Otherwise the body is written inline. Writers and readers MUST fail when a body would open at `D >= 512`
  (the default `MaxDepth`). **.NET:** the limit is `NinoSettings.MaxDepth` (512 by default, at least 128); it may also fail
  earlier, when its thread runs low on stack.

**Deferrable**: a class that Nino creates before reading its members. That excludes:

- abstract classes and interfaces;
- types re-created through a constructor or factory that takes member values (records with a primary
  constructor, init-only or read-only members);
- types compared by value (records, types that override `GetHashCode`, types that implement `IComparable`).

The layout metadata publishes it as `deferrable=true|false` (§8): readers and writers in other languages MUST
take it from there, not work it out from the rules above. Struct bodies are never deferred (`deferrable=false`).
Layouts written by an older generator (from before Nino.Core had the property) leave it out; a type is then
deferrable exactly when the rules above say so.

#### 7.10.2 Deferred bodies outside regions

A body deferred while no region (§7.5, §7.6) is open goes into the **top queue**:

- When a class body closes and `D` returns to 0, the writer writes every queued body, in queue order, right there.
- Each queued body is written as just the body (its header is already in place), starting at `D = 1`, as if
  inside one open body.
- Bodies deferred while writing them are appended to the same queue.

The bodies therefore come right after the outermost class value that contains them. For a top-level class, that is
after the whole value. For a top-level `List<LinkedNode>`, it is after each element (verified). The reader mirrors
this: at the point the writer deferred, it creates the object, stores it in the slot and queues it. When its own
depth returns to 0, it reads the queued bodies in order.

```
sealed LinkFirst { LinkFirst Next; int V; }, a chain of 131 nodes, V = 1..131:
01 ×129                 presence bytes of nodes 1..129, each followed by its Next
                        (node 129's body is deferred: D = 128 when it opens)
04-byte V of nodes 128..1   (nodes 1..128 close, innermost first)
01 01 00 83 00 00 00 82 00 00 00 | 81 00 00 00
                        deferred body of node 129 at D = 1: Next present, node 130 (Next present, node 131
                        (Next null, V = 131), V = 130), V = 129
```

#### 7.10.3 Deferred bodies inside regions: sections

A body deferred while a region is open goes into a **section** at the end of the **outermost** open region. Only
the outermost region holds a section.

```
i32 (T | 0x80000000) | members (M bytes) | entry* | i32 M
entry = i32 key | i32 len | body (len bytes)
```

- `T` is the total size of everything after the length field: members, entries and the trailing `i32 M`.
- The trailing `i32 M` is the offset of the section, which is also the length of the members. Both `T` and `M` are
  measured from the first byte after the length field.
- `key` is the position, relative to that same start, where the deferred body would have begun if it had been
  written inline: the byte right after the object's header.
- Entries are written in deferral order. Bodies deferred while writing entries are appended as further entries of
  the same section.
- Each entry body is written starting at depth `min(Dr, 127) + 1`. `Dr` is the depth while the outermost region's
  members are written: it counts the region's own class, if the region belongs to one.
- Inner regions hold no sections. Their lengths (bit 31 clear) cover only their inline members.

Reading:

1. A region length with bit 31 set is valid only when `T >= 4` and `T` fits in the remaining data, and only on the
   outermost region: an inner region with bit 31 set MUST be rejected. `M` is read from the last 4 bytes of the
   region and MUST satisfy `0 <= M < T - 4` (a section holds at least one entry). The members are read from the
   first `M` bytes only.
   The entries MUST fill the section exactly: each has its 8-byte head and a `len` that fits in what is left before
   the trailing `M`, and the keys MUST be strictly increasing, `>= 0`, and no greater than the entry's own offset
   (a body is deferred from the members, at most at their end, or from the body of an earlier entry). Readers check
   this when they open the region, before reading any member; .NET throws `Nino: invalid offset of deferred
   bodies` or `Nino: invalid section of deferred bodies`.
2. After the outermost region's members, the reader goes through its queue in order. For each queued object, it
   scans entries forward until it finds one with `key` equal to the object's position, skipping the others by their
   `len`. A reader that skipped unknown members never queued their objects, so their entries are skipped.
3. An entry's body MUST be read from exactly its `len` bytes.
4. When the reader has queued objects but the region has no section (bit 31 clear), the data is invalid
   (`Nino: missing deferred bodies`).

```
VersionTolerant sealed LinkTol { int V; LinkTol Next; }, 130 nodes, V = 1..130 (1183 bytes):
01 | 9A 04 00 80 | 01 00 00 00 01 | 73 04 00 00 02 00 00 00 01 | 6A 04 00 00 ...
     T = 0x49A, flag set          node 2's region, L = 0x473 (an inner region: no flag)
...  05 00 00 00 80 00 00 00 01    node 128's region: L = 5, V = 128, Next present (body deferred)
     7C 04 00 00 | 12 00 00 00 | 0E 00 00 00 81 00 00 00 01 05 00 00 00 82 00 00 00 00
     entry: key = 0x47C, len = 18, body of node 129 (its region: V = 129, Next = node 130 inline)
     7C 04 00 00                   M = 0x47C: the section starts at member offset 1148
```

The keyed format works the same way, each member as its key, its length and its value, in declaration order. The
corpus case `deep-keyed-chain-129` (`Keyed sealed KeyedChain { int Value; KeyedChain Next; }`, 129 nodes, 3238
bytes) starts with the region of node 1 and its `Value` entry, then the `Next` entry holding node 2:

```
01 | A1 0C 00 80 | 3E 23 73 C3 04 00 00 00 01 00 00 00 | 3A 11 A6 C9 68 0C 00 00 01 | 63 0C 00 00 ...
     T, flag set   key(Value), len 4, Value = 1          key(Next), len, present    node 2's region
```

and ends with the section of the outermost region: `... | 7C 0C 00 00` (`M` = 0xC7C).

#### 7.10.4 Cycles

An untracked cycle deeper than 128 would make the writer defer forever. The .NET writer detects it with Brent's
algorithm over the chain of deferred objects and fails. Other writers MUST detect cycles too: untracked object
graphs MUST be trees.

### 7.11 Pooling, reuse and custom formatters

- **Pooling and reuse.** Object pooling (`NinoPool`, `NinoRecycler`) and reading into existing instances have no
  effect on the bytes.
- **Custom formatters.** A member or type that uses a custom formatter (`[NinoMemberFormatter]`, `[NinoFormatter]`,
  or a formatter from another library) is written however that formatter writes it. The layout shows it as
  `formatter(F)`. Its bytes are outside this specification.
- **Formatter-backed BCL types.** Some BCL types are also published as `formatter(F)`, for example
  `Nino.Immutable.ImmutableArrayFormatter<...>`. Their bytes are the ones given in §6.

---

### 7.12 C# union structs

A C# 15 `union` declaration marked `[NinoType]` uses a little-endian `i32` Nino type id (§7.2) for the declared
case type. Id `0` represents an empty union and has no payload. The payload uses the selected case type's normal
Nino formatter, including any header that formatter writes. When the union itself is stored in an `object` slot,
the union's own type id precedes the case id.

Writers pick an exact match for the type of the boxed `Value` first, then the first assignable case in declaration
order. A non-null `Nullable<T>` case matches the boxed `T`. A case constructor given a null value produces the same
encoding as the default union. Reordering cases preserves the meaning of existing ids. Removing a case makes its
id invalid. Two distinct case types with the same id make the union ambiguous and are rejected.

For example, `[NinoType] union Result(int, string);` writes `new Result(42)` as
`A4 A2 97 20 2A 00 00 00` and `default(Result)` as `00 00 00 00`.

The published layout uses `format=Positional`, `header=TypeId` and
`members=[elements]::union(type(int),type(string))`. The `union` encoding lists the case types in sorted name order.
It does not give a case's encoding: a reader takes the case types from the union's constructors of one argument and
writes each value as the formatter Nino.Core finds for that type writes it (as for a type argument): a tuple or a
`KeyValuePair` item by item, also where a member of the same type is one block of raw memory (§6.6). nino-gen writes
unions in Go, Rust and TypeScript except a generic union, whose case ids depend on its type arguments (NINOGEN002). The
corpus cases are `unions-*`, `union-root` and `type-id-union-*`.

## 8. Type layout metadata and its grammar

For every `[NinoType]` it generates a formatter for, the generator adds `[assembly: NinoTypeLayout(...)]` to the
assembly:

```
NinoTypeLayout(Type type, NinoFormat format, NinoHeader header, bool trackReferences, bool raw, int id,
               string members) { Deferrable = bool }
NinoFormat:  Positional = 0, VersionTolerant = 1, Keyed = 2
NinoHeader:  None = 0, Presence = 1, TypeId = 2
```

`Deferrable` is a named argument (a settable property): whether a body of the type nested too deep is deferred
(§7.10.1). The generator always sets it; layouts from an older generator (from before Nino.Core had the property) do not,
and their `ToString()` has no `deferrable` part.

Tools can read it through reflection or straight from metadata (`nino-gen`, in Nino.Codegen, uses `MetadataLoadContext`). It is
the intended input for code generators in other languages. Its `ToString()`:

```
format=Keyed; header=Presence; trackReferences=false; raw=false; id=0xA333A1B0; deferrable=true; members=Id:int:raw(4):key=0x98C41948;Name:string:string:key=0x3085B3E2:former=0x93A29D95;Score:long:raw(8):key=0x044AB14D
```

### 8.1 Grammar (EBNF, ISO 14977 style)

```ebnf
layout        = "format=" , format , "; header=" , header ,
                "; trackReferences=" , bool , "; raw=" , bool ,
                "; id=0x" , hex8 , [ "; deferrable=" , bool ] ,
                "; members=" , members ;                (* left out only by older generators *)
format        = "Positional" | "VersionTolerant" | "Keyed" ;
header        = "None" | "Presence" | "TypeId" ;
bool          = "true" | "false" ;

(* the members attribute argument alone *)
members       = raw_encoding                      (* when raw = true *)
              | [ member_list ] ;                 (* empty for a type without members *)
member_list   = member , { ";" , member } ;
member        = elements | named ;
elements      = "[elements]::" , encoding ;       (* only first *)
named         = name , ":" , type , ":" , ( encoding | repeated ) , [ key ] ;
key           = ":key=0x" , hex8 , [ ":former=0x" , hex8 , { ",0x" , hex8 } ] ;   (* Keyed only *)

encoding      = raw_encoding
              | "string" | "utf8" | "object"
              | "type(" , type , ")"
              | "nullable(" , encoding , ")"
              | "seq(" , encoding , ")"
              | "map(" , encoding , "," , encoding , ")"
              | "pair(" , encoding , "," , encoding , ")"
              | "tuple(" , encoding , { "," , encoding } , ")"
              | "group(" , encoding , "," , encoding , ")"
              | "union(" , union_case , { "," , union_case } , ")"
              | "grid(" , size , "," , encoding , ")"            (* rank, element *)
              | "datetimeoffset" | "bigint" | "version" | "bits" | "timezone"
              | "formatter(" , type , ")" ;
union_case    = "type(" , type , ")" ;
raw_encoding  = "raw" , [ "(" , size , ")" , [ "{" , field , { "," , field } , "}" ] ] ;
field         = name , ":" , type , "@" , size , ":" , ( encoding | repeated ) ;
repeated      = raw_encoding , "*" , size ;         (* that many values of the type, see 5.2 *)

name          = identifier ;                        (* the C# member name *)
type          = ? a C# type name, see 8.2 ? ;
size          = digit , { digit } ;                 (* decimal *)
hex8          = 8 * hexdigit ;                      (* upper case; the i32 as u32 *)
hexdigit      = digit | "A" | "B" | "C" | "D" | "E" | "F" ;
```

### 8.2 Type names and splitting

- Type names are written like C# source: fully qualified, without `global::`. Keyword aliases are used for the
  primitive types (`int`, `long`, `string`, `decimal`, `object`).
- Constructed types are spelled out in full: `System.Nullable<int>` (not `int?`), `System.ValueTuple<int, long>`,
  `System.IntPtr`.
- Generic arguments are separated by `", "` (comma and space), unlike type-id names (§7.2). Arrays are `int[]` and
  `int[,]`. Type parameters appear by name (`Value:T:type(T)`). Nested types are written in C# form, with a dot
  between outer and inner type (`Spec.Outer2.In2`), unlike the `+` of type-id names.
- Type names can contain `,`, `:`, `<`, `>`, `[` and `]`. To split a list (members on `;`, fields and arguments on
  `,`, parts on `:`), a parser MUST track nesting depth over `()`, `{}`, `<>` and `[]` and split only at depth 0.
  This is what `runtimes/csharp/src/Nino.Codegen/Layouts/WireEncoding.cs` (`SplitMembers`, `Parse`) does.

### 8.3 Meaning of the encodings

| Encoding | Bytes |
| --- | --- |
| `raw(n)` | `n` raw bytes (§3, §5) |
| `raw(n){f:T@o:E,...}` | a raw struct of `n` canonical bytes, field `f` at offset `o` |
| `raw(n)*c` | `c` values of `raw(n)` back to back, `c × n` bytes, with no count (§5.2, repeated fields): a fixed-size buffer, or the field of an inline array |
| `raw` | a raw struct whose layout the generator could not publish (§10, item 3) |
| `string`, `utf8` | §4.1, §4.2 |
| `object` | `i32` type id (`0` = null), then that type's body (§7.8) |
| `type(T)` | `T` as its own layout says (header and body). `T` may be a type parameter. |
| `nullable(E)` | presence byte, then `E` (also `Lazy<T>`, and `Tuple` as `nullable(tuple(...))`) |
| `seq(E)` | §6.1 (`PriorityQueue` is `seq(pair(E,P))`, `ILookup` is `seq(group(K,E))`) |
| `map(K,V)` | §6.3 |
| `pair(K,V)`, `tuple(E,...)` | the items, no header, no padding (§6.6) |
| `group(K,E)` | `i32 count`, key, elements (§6.4) |
| `grid(r,E)` | §6.7 |
| `union(type(T),...)` | case type id and selected payload (§7.12) |
| `datetimeoffset`, `bigint`, `version`, `bits`, `timezone` | §3.4, §3.5 |
| `formatter(F)` | written by `F` (§7.11) |

`Uri`, `CultureInfo` and `StringBuilder` are published as `string`. `nint` and `nuint` are published as `raw(8)`.
A raw struct holding `nint`, `nuint`, pointers, function pointers, `Int128`/`UInt128` or `DateTimeOffset` publishes its fields at their
canonical offsets (§5.2): `B:System.Int128@16:raw(16){_lower:ulong@0:raw(8),_upper:ulong@8:raw(8)}` after a `byte`,
`B:System.IntPtr@8:raw(8)`, and `DateTimeOffset` as
`raw(16){dateTime:System.DateTime@8:raw(8),offsetMinutes:int@0:raw(4)}`. A `Nullable<Int128>` element of a
sequence is `seq(raw(32){hasValue:bool@0:raw(1),value:System.Int128@16:raw(16){...}})` (§6.2; corpus cases
`bcl-raw-host`, `bcl-raw-offset`).
A repeated field (§5.2) is published once, with the type and the encoding of one element and the number of elements
after a `*`: `fixed short B[3]` is `B:short@2:raw(2)*3` in a raw struct and `B:short:raw(2)*3` as a member (keyed:
`B:short:raw(2)*3:key=0x...`), and an inline array of three `int`s is `raw(12){_item:int@0:raw(4)*3}`. The count is part
of the layout: another count is another layout. Layouts from before version 4.8 carry no count, and their data no element
after the first.
`Vector64<T>` to `Vector512<T>`, and raw structs holding one, are published as the bare `raw`: no target of nino-gen
expresses them, and it leaves out the types that hold them (NINOGEN002). `Vector<T>` is never published: no type that
holds one is serializable (§3).

The layout does not publish everything a reader needs. The gaps are listed in §10.

---

## 9. Validation requirements for readers

A reader that accepts data from an untrusted source MUST satisfy the requirements below. For each one, the note
**.NET** says what the .NET reader does today. **"Note: the .NET reader currently ..."** marks a place where the
.NET reader is weaker than the requirement. Requirements stated only as SHOULD are recommendations that the .NET
reader does not meet.

### 9.1 Bounds

Every read MUST stay inside the payload, or inside the current region or entry. Data that ends early MUST be
rejected. **.NET:** done. Running out of data throws `NinoDataException`, and reads never go past a
region's end.

### 9.2 Lengths and allocation

A length or count MUST be `-1` (where null is allowed) or `>= 0`. Before allocating, a reader MUST check that
`count × minimum element size` does not exceed the remaining bytes. The minimum element size is the stride for raw
elements and at least 1 for everything else.

**.NET:** done (`TryReadLength`, with the product computed in 64 bits). Where an element takes far more memory than
its minimum wire size (more than 16 bytes), .NET grows the collection as it reads instead of pre-allocating
`count` slots. Implementations SHOULD bound memory per input byte the same way. Multi-dimensional shapes are
checked one product at a time against overflow and the remaining bytes.

### 9.3 Presence bytes and `bool`

A presence byte or a `bool` MUST be `0` or `1`, and readers MUST reject other values: a `bool` read as a value or a
member, the elements of a `bool[]` or `List<bool>` (and other raw blocks of `bool`), those of a `fixed bool X[N]`
member (§7.4), the presence byte of a sealed class, `T?`, `Lazy<T>` or `Tuple<...>`, and the presence bytes of the
fixed-stride elements of a sequence (§6.2). **.NET:** done (`Nino: invalid bool byte`, `Nino: invalid presence byte`);
so are the Go, Rust and TypeScript runtimes.

A `NinoNullable<T>` (§5.1) MUST have a presence whose first byte is `0` or `1` and whose other bytes are `0`, and a
value of zeros where the presence is `0`; readers MUST reject anything else, under the rule for raw structs below.

A fixed-stride `T?` slot (§5.1, §6.2) MUST have zero padding after the presence byte and a value of zeros when
the presence byte is `0`. The Go, Rust and TypeScript readers MUST reject any nonzero byte in those regions.
.NET checks these regions in `NinoSettings.Untrusted` mode (§9.10). The corpus marks the corresponding cases
`untrusted` (`presence-slot-absent-value-*`).

Note: the .NET reader validates sequence slot flags in both modes. For raw struct fields (§5), it checks a
`bool` or a `T?` flag only in untrusted mode, then in every element of a repeated field (§5.2). The same applies to
the presence of `NinoNullable<T>`, whether it stands on its own or is a raw struct field. These checks run when
`NinoSettings.Untrusted` is set (§9.10). In the default mode such a byte other than 0 or 1 is undefined behavior to
the .NET JIT, not only a wrong value: the struct can compare unequal to itself once its code is recompiled (a `long?` with a flag of 2 was boxed as null by one compiled body and as a value by another), and be lost
as a key or value in a `Dictionary`. Data from an untrusted source MUST be read with `NinoSettings.Untrusted`. The
corpus marks these inputs `untrusted` (`presence-raw-*`): readers in their untrusted mode reject them; the Go, Rust and
TypeScript runtimes always do.

### 9.4 Strings

Readers MUST reject a string header (§2.3.1) that is not minimal, runs past the data or starts with a byte of
`0x82` or above, MUST apply the checks of §4.2 to UTF-8 strings (counts in range, `c <= b <= 3c`, strict UTF-8), and MUST
reject string headers whose length does not fit in the remaining bytes, before allocating. A string's minimum size
on the wire is one byte (null or empty), the size a reader checks a count of strings with (§9.2). Unpaired
surrogates in the default encoding MUST be accepted (§4.1). **.NET:** done.

### 9.5 Regions and keyed entries

- A region length MUST fit in the remaining bytes. The section rules of §7.10.3 MUST be checked.
- A member that runs past its region's end MUST be rejected.
- Each keyed entry's `len` MUST fit in the remaining region, and a known member's value MUST fill it exactly (§7.6).

**.NET:** done (`ReadRegion`, `SectionedRegion`, `EndMember`); so are the Go, Rust and TypeScript runtimes.

### 9.6 Type ids

- An id MUST be `0` (where null is allowed) or a known type that is assignable to the declared type.
- Unknown ids MUST be rejected.
- Ids outside a union's declared case set MUST be rejected. A nonzero case id MUST have a non-null payload,
  and its formatter runs within the normal depth limit (§9.9).
- Readers SHOULD restrict `object` slots to an allow-list.

**.NET:** unknown ids and non-subtypes throw.

Note: the .NET reader currently accepts any registered `[NinoType]` under `object`, from any loaded assembly. When
it meets an unknown id, it also scans every loaded assembly once to find the type.

### 9.7 References

A back reference MUST be in `1..k`, where `k` is the number of objects created so far, and MUST name an object of a
compatible type. Negative headers other than `-1` MUST be rejected. **.NET:** done (`Nino: invalid object
reference`).

### 9.8 Duplicate keys

- A keyed body with the same key twice SHOULD be rejected.
- A dictionary or set with a key repeated under the reader's comparer MUST be rejected when it is filled from empty.
  Two keys of other bytes can be one key: `0` and `-0`, two NaNs (`Half`, `float`, `double`), and two `DateTime` of the
  same ticks and another kind.

**.NET:** dictionaries, `HashSet<T>` and lookups throw on a repeated key when filled from empty. When reading into a
non-empty dictionary, the last value wins. The Go and Rust runtimes reject a repeated key or element too, `Half` and
`DateTime` as .NET compares them. The TypeScript runtime compares keys as JavaScript's `Map` and `Set` do: numbers,
`bigint`s, strings, booleans and null by value (a string in Latin-1 and the same string in UTF-16 are one key), so it
rejects those repeated, and generated code compares `DateTime` keys, which it reads as `Date`s, by their ticks. Other
keys it reads as objects (structs, tuples) and `decimal`s that differ only in scale (read as their text) are not
compared, and such a map keeps both entries.

- A reader that fills a hash table from the data SHOULD bound the work each key costs. Keys built to share a hash
  bucket (hash flooding) make each insert scan all the keys before it, and the read quadratic in the data.

**.NET:** a key that finds more than `NinoSettings.MaxHashCollisions` (default 100) keys in its bucket throws
`NinoDataException`, in `Dictionary<TKey, TValue>`, `HashSet<T>`, lookups, `ConcurrentDictionary<TKey, TValue>`,
`ImmutableDictionary` and `ImmutableHashSet` (more than that many keys with one hash code). Nino walks the bucket as
it adds a key to a new table, and walks it after the table adds a key itself; string keys of tables that switch to a
randomized comparer on their own are left to
them. **Go** and **Rust** fill tables hashed with a per-process seed (Go's maps and the duplicate checks' own tables;
Rust's `RandomState`). **TypeScript:** V8 hashes number and `bigint` keys without a seed, so for a `Map` or `Set` of
more than 128 such keys the reader counts the buckets of the table V8 ends with (`NinoKeyGuard`) and fails a key that
would find more than 100 keys in its bucket; other engines hash differently, and there it bounds V8's buckets.

Note: the .NET reader currently accepts a keyed body with a repeated key, and the last entry wins (verified).

### 9.9 Depth

Readers MUST bound nesting and implement deferral (§7.10). Data that nests a deferrable type inline past depth 128
is not what writers produce:

- Inside a region, it MUST be rejected (no matching section entry).
- Outside a region, the .NET reader treats it as deferred bodies, which keeps the stack bounded.

Non-deferrable bodies MUST NOT exceed depth 512. **.NET:** done, with `NinoSettings.MaxDepth` in place of 512 (the
default). It also fails early when its thread is low on stack.

Struct and union bodies do not count toward `D` (§7.10.1) and are never deferred, but those that can hold themselves
count toward the limit of 512, when reading and when writing: they would otherwise nest without bound. **One rule
decides which count, in every language, for a union as for a struct:** a value of the type can hold another of the same
type through its members, elements or cases, whatever is on the way (a collection, a nullable, a `Lazy`, another
struct, a class), or through an *open slot*, which code the reader's author does not see can fill:

- `object`,
- a value behind a type id (an interface, a class that is not sealed),
- a type parameter of its own,
- a type or a formatter of another assembly.

An open slot counts whatever is known to fill it: two structs of two assemblies can hold each other through a third's
interfaces, and neither sees the cycle. A raw struct never counts.

A reader keeps the number of such bodies open and MUST fail when it plus `D` exceeds 512, or when a non-deferrable
class body opens with `D` plus that number at 512 or more; collections that hold themselves count their levels the same
way. A struct that reaches itself through a class that cannot be deferred therefore takes two of the 512 a level: 256
of its values nest, and the next is refused. **.NET:** `Reader.EnterStruct`, with `NinoSettings.MaxDepth` in place of
512; the writer counts the same bodies (`Writer.EnterStruct`) and throws `InvalidOperationException` instead of writing
nesting its reader would reject. Other languages count as .NET does (Rust: `enter_struct`), or they accept data it
refuses. A reader that sees one type at a time (Rust's derive) MAY count every struct, which only refuses sooner.

A struct or union that does not count nests no deeper than its types do. Values nest without end only around a cycle
of types. A class on the cycle counts its own body, a collection of itself its own level; a struct or union on it
reaches itself, so it counts, or the cycle passes an open slot, and its holder counts. Between two levels that count,
every other type is entered at most once.

### 9.10 Value ranges

`DateTimeOffset` MUST be validated (§3.4). `DateTime` SHOULD be rejected when its ticks exceed
`DateTime.MaxValue.Ticks`. Kind `3` is valid: .NET writes it for a local time in the repeated hour of a daylight saving
change (`DateTime.ToBinary`), and reads it back as `DateTimeKind.Local`. A `decimal` SHOULD be rejected when its flags
have bits set other than the sign and the scale, or its scale exceeds 28; `DateOnly` when its day number exceeds
`DateOnly.MaxValue`'s, and `TimeOnly` when its ticks reach a day.

**.NET:** with `NinoSettings.Untrusted` set, every such value is checked where it is read, as a value, a member, an
element or a field of a raw struct or tuple (each element of a repeated field, §5.2), and so is every `bool` inside one
(§9.3); a `DateTimeOffset` inside a raw struct gets the checks of §3.4, on its 32-bit offset. Without it (the default)
these values are copied as they are, at no cost: a `DateTime` with out-of-range ticks, or a `decimal` with an invalid scale,
then reaches the caller. `TimeSpan`, `Guid` and `char` have no invalid bits. Enum values are never checked against
the enum's defined members (§2.5), in either mode: flags enums combine them, and data written by a newer version may
carry members this one lacks.

`Version` MUST reject a negative major (other than `-1`) and a negative minor. **.NET:** done.

Note: the .NET reader currently treats any negative build as undefined (and any negative revision, when the build is
defined), not only `-1`.

A reader that creates a `CultureInfo` from its name MUST accept only a bounded set of names (§3.5): .NET keeps
every culture it creates for the life of the process, so names from the data could otherwise grow it without bound.
**.NET:** done in the net8.0 and net10.0 builds: `""` is the invariant culture, a name with a one-character subtag
(`-u-`, `-t-`, `-x-`, `i-`) is rejected, and any other name must be a culture the runtime ships
(`GetCultureInfo(name, predefinedOnly: true)`); in invariant globalization mode only `""` reads back. The
netstandard2.1 build (Mono, Unity) reads the names their own culture tables know.

### 9.11 Unused bits

The padding and absent value of a raw nullable slot follow the mandatory checks in §9.3.

Readers SHOULD reject a `BitArray` whose bits past the count are not zero, nonzero padding elsewhere in raw
values, and nonminimal `BigInteger` byte arrays. The .NET reader currently ignores these three forms.

### 9.12 Trailing data

Readers SHOULD offer a mode that rejects bytes after the top-level value (and its deferred bodies).

**.NET:** with `NinoSettings.Untrusted` set, a whole payload read through `NinoDeserializer.Deserialize` (or the
generated overloads) that leaves bytes unread throws `NinoDataException`. Without it, trailing bytes are ignored, so
that a caller may read several values from one buffer through a `Reader`; a `Reader` the caller creates is never
checked, in either mode.

### 9.13 Multi-dimensional arrays

Readers MUST reject:

- any length other than the first below 0, and a first length below `-1`;
- a dimension above the platform's array limit;
- an element count that overflows or exceeds the remaining bytes.

**.NET:** done (`MultiDim.TryReadShape`).

### 9.14 Error types

All validation failures SHOULD surface as one error type.

**.NET:** every check of the data throws `NinoDataException` (`Nino: ...`), derived from `InvalidOperationException`.
Mistakes of the caller (a null argument, a type with no formatter, a read-only collection to read into) keep their own
types, and so does a failure while writing: an object graph nested deeper than `NinoSettings.MaxDepth`, or one that
holds itself (a cycle without reference tracking, a collection that contains itself), throws
`InvalidOperationException` before the stack runs out.

---

## 10. Open points and known irregularities

These were found while writing this specification. Implementers should know about them, and the next format
revision should resolve them. Items marked **(resolved)** have been fixed in the code since; they stay listed for
readers of layouts or data from earlier builds.

1. **Published layouts of some BCL structs were wrong (resolved).** The generator read BCL structs from reference
   assemblies, where their private fields are replaced by a placeholder (`_dummyPrimitive`), so `Complex`,
   `TimeOnly`, `Half`, `Int128`/`UInt128`, `DateOnly`, `Rune` and `Nullable<T>` elements (§6.2) were published with
   wrong fields or sizes. They are now published with their real fields (`raw(16){_lower:ulong@0:raw(8),...}`,
   `raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}`). Layouts from earlier builds can still carry
   `_dummyPrimitive`: implementations MUST use §3 and §6.2 for these types.
2. **`T?[]` of a raw `[NinoType]` struct depended on who bound the formatter (resolved).** For
   `RawPoint?[]` / `List<RawPoint?>` the generated formatter wrote 28 bytes for `{p, null}` and the runtime resolver
   wrote 14 bytes, encoding each element as a single `T?`. Both the generator
   and the runtime resolver use the fixed stride (§6.2). `RawRules.IsRawUnmanaged` checks the struct's definition
   and `NinoReflection.IsRawUnmanaged` checks its formatter for `INinoRawFormatter`.
   `RawNullableWireTests.GeneratedAndRuntimeFormattersWriteTheSameBytes` checks the generated `List<Point?>`
   member and a `Point?[]` bound only at run time against the same 28 bytes for `{p, null}` and reads the array back.
3. **BCL structs inside raw structs were copied as the host lays them out (resolved).** A raw struct holding a
   `ValueTuple`, a `DateTimeOffset` or an `nint` was written as its memory where Nino could not measure it: the
   tuple's items in another order on Mono, IL2CPP and .NET Framework, other sizes on 32-bit hosts, the offset of a
   `DateTimeOffset` in another place on Mono and .NET Framework and another width on .NET 8. Every runtime now writes
   the canonical layout (§5.2), and the generator publishes tuples, pairs, `nint`/`nuint`/pointers, `Int128` and
   `DateTimeOffset` inside raw structs with their fields at the canonical offsets (§8.3; layouts from earlier builds
   showed tuples in declaration order and the others as the bare `raw`). The bare `raw` remains only for
   `Vector64<T>` to `Vector512<T>` and structs whose fields the generator cannot see (private fields of another
   library's struct): their layout is still canonical, but other languages cannot express it.
4. **`TimeZoneInfo` custom zones** carry .NET's `ToSerializedString()` text, which no other runtime defines.
5. **Deferrability was not published** (resolved): layouts now carry `deferrable=true|false` (§7.10.1,
   §8). Layouts from an older generator leave it out, and a reader can then only reconstruct it from the rules in
   §7.10.1.
6. **Presence bytes and `bool` other than `0` or `1` are rejected in every runtime (resolved)** (§9.3).
7. **Repeated keyed entries are accepted** in .NET, and the last one wins (§9.8).
8. **Trailing bytes are ignored** unless `NinoSettings.Untrusted` is set (§2.2, §9.12; corpus: `untrusted` cases).
9. **`DateTime`, `decimal`, `DateOnly` and `TimeOnly` are validated** only when `NinoSettings.Untrusted` is set
   (§9.10; corpus: `untrusted` cases).
10. *(Resolved: `-1` reads as a default `ImmutableArray<T>`, §6.1.)*
11. **Member order across `partial` declarations** follows Roslyn's `GetMembers()` order, which in practice is the
    order of the files in the compilation. Moving a member to another file of a `partial` type can change a
    positional format. **(unverified across compilers.)** The published layout is authoritative for any given
    build.
12. **Raw blocks are not normalized**: padding inside raw structs is copied as it is on read, and so are `bool`
    fields and `Nullable` flags unless `NinoSettings.Untrusted` is set (§9.3, §9.11). Such a flag or `bool` other than
    0 or 1 read in the default mode is JIT undefined behavior: the value can be unequal to itself, for example lost in
    a `Dictionary`. Untrusted data must use `NinoSettings.Untrusted`.
13. **`object` resolves any loaded type** (§9.6).
14. **`WEAK_VERSION_TOLERANCE` was removed** (§7.5). Before 4.0 it made an assembly's positional types version
    tolerant; data written so reads only with `format: NinoFormat.VersionTolerant` on each type (.NET reports NINO032
    where the symbol is still defined). The layout shows the format.
15. **`[NinoFormerName]` on a generic type** replaces the whole id name, arguments included, so every closed type of
    that definition gets the same id. **(resolved.)** For example, `[NinoFormerName("Old.Name")]` on `Box<T>`
    gives both `Box<int>` and `Box<string>` the id `A578B9DB` (§7.2). `TypeFacts.Ids` hashes the attribute on the
    original definition and `NinoTypeId.GetHashedName` returns the same name at run time. The analyzer test
    `NINO027_GenericTypeFormerName` checks the warning for polymorphic use.
16. **Hash collisions between type ids** of different types are not detected across assemblies. Within one
    compilation, keyed member collisions are an error (NINO014).

17. **`ValueTuple`s of 8 or more items** were silently skipped as members (resolved): they are now written as
    their items in order, like any `ValueTuple` (§6.6), and published as `tuple(...)` with every item.
18. **Closed generic `[NinoType]` structs** (`Pad<int>`, of `struct Pad<T> { byte A; T B; }`) were written as raw
    memory, padding included, where generated code held them as members or elements, and member by member everywhere
    else (resolved): they are now member by member everywhere, unless their definition is raw (§5.1).
19. **`Vector<T>` was written as 16 bytes on every host (resolved)**: Nino measured it from its declared fields (two
    `ulong`s) and silently dropped the upper half on x64 hosts with 32-byte vectors; `Vector128<T>` to `Vector512<T>`
    inside raw structs were placed with 8-byte alignment. `Vector128<T>` to `Vector512<T>` now take x64 CoreCLR's
    layout (§5.2); `Vector<T>`, which no fixed width serves on every host, is not serializable (§3).

Unverified overall: behavior on 32-bit hosts, big-endian hosts, Mono, IL2CPP and Arm; the exact set of BCL
exceptions that can escape a reader (§9.14). Everything else in
this document was checked against the output of the .NET implementation, built from this commit for `net10.0` on
x64 Linux.

---

## Appendix A: worked examples

All of these dumps were produced by running Nino 4.0.0-rc.8 (`net10.0`, x64). Type declarations are C#. Unless shown,
the namespace is `Spec`, whose names enter the type ids.

### A.1 A small `[NinoType]`

```csharp
[NinoType] public sealed class Small { public int A; public string B; }
new Small { A = 1, B = "a" }
```
```
01                presence byte (sealed class)
01 00 00 00       A = 1
03 61             B = "a" (Latin-1: 2 × 1 + 1)
```
`null` → `00`. Layout: `format=Positional; header=Presence; trackReferences=false; raw=false; id=0xF8B7D639; members=A:int:raw(4);B:string:string`.

### A.2 Polymorphism

```csharp
[NinoType] public abstract class Shape { public int Id; }
[NinoType] public sealed class Circle : Shape { public float R; }
[NinoType] public sealed class Square : Shape { public float Side; }
new List<Shape> { new Circle { Id = 1, R = 1f }, new Square { Id = 2, Side = 2f }, null }
```
```
03 00 00 00                   count 3
AC 2B C0 ED                   type id of "Spec.Circle" (0xEDC02BAC)
01 00 00 00 00 00 80 3F       Id = 1 (Shape's member first), R = 1f
1F 27 E7 8F                   type id of "Spec.Square" (0x8FE7271F)
02 00 00 00 00 00 00 40       Id = 2, Side = 2f
00 00 00 00                   null
```

The same `Circle` declared as itself (sealed) writes a presence byte and no id: `new Circle { Id = 1, R = 1f }` →
`01 01 00 00 00 00 00 80 3F`; `null` → `00`. A non-sealed base held as itself also writes its id: `[NinoType] class Open { int A; }`, `new Open { A = 1 }` →
`32 CC 13 82 01 00 00 00`. A generic type under `object`: `(object)new Box<int> { Value = 3 }` →
`38 EE 81 67 03 00 00 00` (`Spec.Box<System.Int32>`).

### A.3 Keyed and version-tolerant types

```csharp
[NinoType(format: NinoFormat.Keyed)]
public sealed class Keyed { public int Id; [NinoFormerName("Title")] public string Name; public long Score; }
new Keyed { Id = 1, Name = "n", Score = 2 }
```
```
01                            presence byte
26 00 00 00                   L = 38
48 19 C4 98 04 00 00 00       key FNV("Id") = 0x98C41948, len 4
01 00 00 00                     1
E2 B3 85 30 02 00 00 00       key FNV("Name") = 0x3085B3E2, len 2
03 6E                           "n"
4D B1 4A 04 08 00 00 00       key FNV("Score") = 0x044AB14D, len 8
02 00 00 00 00 00 00 00         2
```
A reader also accepts key `0x93A29D95` (`FNV("Title")`) for `Name`. With `Name = null`, the `Name` entry is
`E2 B3 85 30 01 00 00 00 00` and `L = 37`.

```csharp
[NinoType(format: NinoFormat.VersionTolerant)] public class TolBase { public int A; }
[NinoType(format: NinoFormat.VersionTolerant)] public sealed class TolLeaf : TolBase { public int B; }
new TolLeaf { A = 1, B = 7 }
```
```
as TolLeaf:   01 | 08 00 00 00 | 01 00 00 00 07 00 00 00
as TolBase:   77 30 46 2B | 08 00 00 00 | 01 00 00 00 07 00 00 00     (type id of Spec.TolLeaf)
```
A `TolBase`-only reader of the second payload reads `A = 1` and skips the 4 bytes of `B`.

Appending a member to the base shifts the derived members (§7.5). Version 2 declares `TolBase { int A; int R; }`:
```
new TolLeaf { A = 1, R = 2, B = 7 }, as TolLeaf:   01 | 0C 00 00 00 | 01 00 00 00 02 00 00 00 07 00 00 00
```
A version-1 reader of it reads `B = 2` (the bytes of `R`) and skips the last 4 bytes; a version-2 reader of the
version-1 payload above reads `R = 7` and leaves `B` at its default.

### A.4 Strings in each encoding

```csharp
[NinoType] public sealed class Strings { public string Def; [NinoUtf8] public string U8; }
new Strings { Def = "x", U8 = "é😀" }
```
```
01                                     presence byte
03 78                                  Def: Latin-1 "x"
04 06 C3 A9 F0 9F 98 80                U8: 3 chars (+ 1), 6 bytes UTF-8
```

| Value | Default (`string`) | `[NinoUtf8]` (`utf8`) |
| --- | --- | --- |
| `null` | `00` | `00` |
| `""` | `01` | `01` |
| `"abc"` | `07 61 62 63` | `04 03 61 62 63` |
| `"é"` | `03 E9` | `02 02 C3 A9` |
| `"a中"` | `04 61 00 2D 4E` | `03 04 61 E4 B8 AD` |
| `"a\uD800"` | `04 61 00 00 D8` | `03 04 61 EF BF BD` |
| `"😀"` | `04 3D D8 00 DE` | `03 04 F0 9F 98 80` |
| 100 × `"a"` | `80 C9 00 61 ... 61` | `65 64 61 ... 61` |

### A.5 Reference tracking

```csharp
[NinoType(trackReferences: true)] public sealed class Node { public int V; public Node Next; }
[NinoType] public sealed class Holder { public object Any; public Node N; }
var n = new Node { V = 5 }; n.Next = n; new Holder { Any = n, N = n }
```
```
01                    Holder presence
06 2E 6C 29           Any: type id of Spec.Node (slot "object" is untracked: id first)
FF FF FF FF           reference header: new object #1
05 00 00 00           V = 5
01 00 00 00           Next: reference header 1 = object #1 (the cycle)
01 00 00 00           N: reference header 1 = object #1
```

### A.6 Raw values and nullable strides

```
[NinoType] struct RawPoint { int X; byte Y; }      {1, 2}       01 00 00 00 02 00 00 00
RawPoint[] {(1,2), (3,4)}                          02 00 00 00 | 01 00 00 00 02 00 00 00 | 03 00 00 00 04 00 00 00
long?[] {1, null}                                  02 00 00 00 | 01 00×7 01 00×7 | 00×16
sealed class Nulls { int?[] Arr; List<int?> L; IList<int?> IL; Dictionary<int, int?> D; int? One; long? LongOne; }
  = { {1,null}, {1,null}, {1,null}, {1: 1, 2: null}, 7, null }
01
02 00 00 00 01 00 00 00 01 00 00 00 00 00 00 00 00 00 00 00     Arr (stride 8)
02 00 00 00 01 00 00 00 01 00 00 00 00 00 00 00 00 00 00 00     L   (stride 8)
02 00 00 00 01 00 00 00 01 00 00 00 00 00 00 00 00 00 00 00     IL  (stride 8)
02 00 00 00 01 00 00 00 01 01 00 00 00 02 00 00 00 00           D   (a key, then one T? each)
01 07 00 00 00                                                   One
00                                                               LongOne
```

Repeated fields (§5.2), with no count in the bytes and one in the layout:

```
[InlineArray(3)] struct Three { int Item; }        {1, 2, 3}    01 00 00 00 | 02 00 00 00 | 03 00 00 00
Three[] {{1,2,3}, {4,5,6}}                         02 00 00 00 | 01 00 00 00 02 00 00 00 03 00 00 00 | 04 00 00 00 05 00 00 00 06 00 00 00
[NinoType] unsafe struct Buffered { byte A; fixed short B[3]; int C; }
  = {1, {2,3,4}, 5}                                01 00 | 02 00 03 00 04 00 | 05 00 00 00
```
A `Three` is published as `raw(12){Item:int@0:raw(4)*3}`, and `Buffered` as
`members=raw(12){A:byte@0:raw(1),B:short@2:raw(2)*3,C:int@8:raw(4)}`.

---

## Appendix B: reference algorithms

### B.1 FNV-1a over UTF-16 (type ids and keys)

```text
function ninoHash(s: sequence of UTF-16 code units) -> i32:
    h: u32 = 0x811C9DC5
    for c in s:
        h = (h xor (c and 0xFF)) * 0x01000193   (mod 2^32)
        h = (h xor (c >> 8))     * 0x01000193   (mod 2^32)
    if h == 0: h = 1
    return h as i32
```

### B.2 Canonical layout

```text
function measure(t) -> (size, align, leaves):
    if t is a leaf: return (leafSize(t), leafAlign(t), [(0, leafSize(t))])
        leaf sizes / aligns: 1/1, 2/2, 4/4, 8-byte primitives 8/8, decimal 16/8, Guid 16/4, Int128/UInt128 16/16,
        pointer and function pointer 8/8 (nint sign-extended, nuint and pointers zero-extended), Vector64/128/256/512 8/8, 16/16, 32/32, 64/64 (Vector<T>: not serializable, §3)
    fields = instance fields of t in declaration order (DateTimeOffset: [DateTime, int]; §5.2)
    if layoutKind(t) == Auto and count(fields) > 1: return measureAuto(fields)
    pack = Pack(t) if Pack(t) > 0 else infinity
    end = 0; align = 1; leaves = []
    for f in fields:
        (fs, fa, fl) = measure(type(f))
        fa = min(fa, pack)
        off = explicitOffset(f) if layoutKind(t) == Explicit else roundUp(end, fa)
        leaves += [(off + o, s) for (o, s) in fl]
        end = max(end, off + fs)
        align = max(align, fa)
    n = N for a struct marked [InlineArray(N)]; 1 for every other
    leaves = [(i * end + o, s) for i in 0 .. n - 1 for (o, s) in leaves]
    size = max(n * roundUp(end, align), SizeAttribute(t))
    if size == 0: fail
    return (size, align, leaves)
```

A field `fixed T X[N]` is measured as an inline array of `N` fields of type `T`.

```text
function measureAuto(fields) -> (size, align, leaves):
    m = [measure(type(f)) for f in fields]
    largest = max(8 if isPrimitive(type(f)) else m[f].align for f in fields)
    end = 0; off = []
    for s in [8, 4, 2, 1]:                       # primitives, largest first, declaration order within a size
        for f in fields where isPrimitive(type(f)) and m[f].size == s:
            off[f] = roundUp(end, m[f].align); end = off[f] + m[f].size
    for f in fields where not isPrimitive(type(f)):   # then structs, declaration order
        off[f] = roundUp(end, m[f].align); end = off[f] + m[f].size
    align = largest if end > 8 else leastPowerOfTwoAtLeast(end)
    size = roundUp(end, align)
    leaves = [(off[f] + o, s) for f in fields for (o, s) in m[f].leaves]     # declaration order
    return (size, align, leaves)
```

`isPrimitive` holds for integers, `bool`, `char`, `float`, `double`, `nint`, `nuint`, pointers, function pointers and
enums.

The wire bytes of a raw value are its leaves at their offsets, with every other byte zero.
