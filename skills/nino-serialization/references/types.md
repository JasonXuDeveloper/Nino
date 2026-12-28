# Types Nino writes, raw structs and layouts

Read this when a member's type is not a plain class, string, primitive, list or dictionary; when a struct is
involved (raw copying, padding, `StructLayout`, BCL structs inside it); when NINO007 or NINO029 appears; or when
data moves between .NET, Mono, IL2CPP, 32-bit hosts and other languages. Full pages:
https://nino.xgamedev.net/en/docs/v4/types.md and https://nino.xgamedev.net/en/docs/v4/struct-layouts.md

## Supported

- Primitives, enums, `decimal`, `DateTime`, `TimeSpan`, `Guid`, unmanaged structs (Unity and `System.Numerics`
  vectors, `Vector64<T>` to `Vector512<T>`), `string`, `T?`, `ValueTuple` and `Tuple` of any arity, `KeyValuePair`,
  `DateTimeOffset`, `nint`, `BigInteger`, `Version`, `Uri`, `StringBuilder`, `BitArray`, `CultureInfo`,
  `TimeZoneInfo`, `Lazy<T>`.
- `T[]`, arrays of rank 2 to 32, `ArraySegment<T>`, `Memory<T>`, `ReadOnlyMemory<T>`, `ReadOnlySequence<T>`,
  `List<T>`, `HashSet<T>`, `Queue<T>`, `Stack<T>`, `LinkedList<T>`, `SortedSet<T>`, `Dictionary`, `SortedDictionary`,
  `SortedList`, the concurrent collections, `BlockingCollection<T>`, `PriorityQueue` (.NET 8+ builds only, not Unity),
  `FrozenSet`/`FrozenDictionary` (.NET 8+), `OrderedDictionary<K,V>`/`ReadOnlySet<T>` (.NET 10+), `ILookup`,
  `IGrouping`, read-only wrappers, immutable collections, their interfaces and builders (with `Nino.Immutable`), and
  any class with a public parameterless constructor (or `[NinoFactory]`) implementing `ICollection<T>`,
  `IDictionary<K,V>` or `IProducerConsumerCollection<T>`. Members declared as interfaces read back as `List<T>`,
  `HashSet<T>`, `Dictionary<K,V>`.
- Non-generic collections (`ArrayList`, `Hashtable`, `Queue`, `Stack`, `SortedList`, `IList`, `IDictionary`, the
  `Specialized` ones, `CollectionBase`/`DictionaryBase` subclasses): items are `object`, so `[NinoType]` values or
  null, except `StringCollection`, `StringDictionary` and `NameValueCollection` (strings).
- `object` members hold any `[NinoType]` (by type id), nothing else.

## Not supported (NINO007: the member is skipped, silently at run time)

Delegates, `Task`, pointers and function pointers (`delegate*`) as members, `Span<T>`, `System.Type` (on purpose:
store your own id), your own classes that only implement non-generic collection interfaces or derive from
`ArrayList` and the like, abstract or struct collections, Unity/Godot engine classes except
Unity's `AnimationCurve`, `Gradient`, `RectOffset`. Fix with `[NinoIgnore]` (say it is meant) or a custom formatter.
A generic `[NinoType]` closed over such a type (`Box<Action>`) compiles, but writing a value throws.

## Raw structs

- Structs have no header. An unmanaged, sequential, positional struct whose fields are all raw is copied as one block
  of memory (one block per array or list): its field order, `Pack` and `Size` are the format. Reordering fields or
  changing `StructLayout` changes the bytes. Order fields largest first to avoid padding (padding is written as zeros).
- `Nullable<T>`, tuples, `KeyValuePair`, `nint` and `DateTimeOffset` are never raw *on their own* (written item by
  item). A `[NinoType]` struct holding a tuple, a `KeyValuePair`, a `nint` or a `DateTimeOffset` is written member by
  member; one whose other fields are raw stays one block with `T?` (of a raw `T`) and `NinoNullable<T>` fields, each
  `T?` a canonical slot (flag, zero padding, value zeroed when absent). Sequences such as arrays, lists, queues,
  sets and multidimensional arrays use the same fixed stride for elements of raw `T?`. A single `T?`, such as a
  class member or a dictionary value, uses a presence byte and the value only when present. Sequences of
  `T?` whose `T` has its own non-raw encoding use this single-value form per element. A plain unmanaged struct (no `[NinoType]`) that holds any of them is one block
  too, in the canonical layout below.
- A `[NinoType]` struct with a `[NinoIgnore]`d field, or with `format: NinoFormat.VersionTolerant` (so fields can be
  added later), is not raw: it is written member by member, and its `bool` members are checked in every mode.
- A struct that serializes no member is NINO023.
- An inline array (`[InlineArray(N)]`, .NET 8+) of unmanaged values and a fixed-size buffer (`fixed int X[N]`, Unity
  too) are written whole, element after element with no count, so `N` is part of the format. An inline array needs no
  `[NinoType]`. One of a type that is not unmanaged (`string`) is refused (NINO047), as is a buffer over 1 MiB: use an
  array. Up to 4.0.0-rc.10 only the first element was written: serialize such data again.

### `NinoNullable<T>`: nullable values in hot collections

`NinoNullable<T>` (Nino.Core, `T : unmanaged`) is a nullable value in a format of its own, not `T?`'s: Nino writes it
as a raw value wherever it stands. The presence and value each occupy `size(T)` bytes. The first presence byte is
0 or 1, the remaining presence bytes are zero, and an absent value is all zero. Nino can copy directly when memory
matches the wire layout. Runs of `T?` also need to clear padding and absent values. It converts implicitly from `T` and `T?` and to `T?`, and has
`HasValue`, `Value`, `GetValueOrDefault`, `ToNullable()`.

- It is larger where `T` is wider than its alignment (`decimal` 32 bytes against 24 as a `T?` element, `Guid` 32
  against 20), and a single one is always two `T` where a single `T?` is one byte when null.
- Changing a member between `T?` and `NinoNullable<T>` changes the format: old data does not read. Convert the
  values (`ToNullable()`, the constructor) when both must be read. With a layout baseline NINO034 reports the change;
  it reports nothing for the one case that keeps the bytes, a collection of a `T` as large as its alignment
  (`long?[]` to `NinoNullable<long>[]`).
- Use it for collections and raw structs of nullable values written often. Its values are checked only in
  `NinoSettings.Untrusted` mode, as a raw struct's are.

### One canonical layout on every runtime

Runtimes lay structs out differently (Mono keeps tuple items in declaration order, IL2CPP aligns
`decimal` to 4, 32-bit hosts have 4-byte `nint`, .NET 8 and .NET 10 hold `DateTimeOffset` differently). Nino writes
every raw struct in **one canonical layout**, 64-bit CoreCLR's: `DateTimeOffset` as .NET 10 holds it, `nint`,
`nuint`, pointers and function pointers as 8 bytes (`nint` sign-extended, the others zero-extended), the SIMD vectors
aligned as on x64, padding zero. Nino measures the layout once and converts fields where it differs from the wire. So raw data written on a .NET 10 server reads on an IL2CPP Arm phone, a
32-bit player, and in Go, Rust and TypeScript. You do not need to do anything for this; do not hand-pack structs
"for portability".

- A `delegate*` field in a plain unmanaged struct is 8 bytes like `T*`, zero-extended on every runtime (32-bit Unity
  players included) when Nino's generator sees the struct: declared in a project with the generator, or in an
  assembly such a project references (named anywhere or not). A struct only an assembly loaded by name declares (a
  plugin, a hot-update DLL) needs the generator in its own project. An address means nothing in another process anyway: keep pointers
  out of data you store or send.

### `bool` and `Nullable` flags inside raw structs are unchecked by default

Reading a raw struct copies its block. The default mode does not check a `bool` field or a `Nullable` flag inside
it, and a byte other than 0 or 1 there is undefined behavior to the .NET JIT, not only a wrong value: a `long?` with
a flag of 2 read as null in one compiled method and as a value in another, so the struct compared unequal to itself
and was lost in a `Dictionary`. `NinoSettings.Untrusted = true` rejects such bytes (and checks `DateTime`, `decimal`,
`DateOnly`, `TimeOnly` copied as bytes). It also rejects nonzero padding and absent values in `T?` slots, including
raw struct fields, and validates `NinoNullable<T>`'s presence and absent value. It checks every element of an inline
array or fixed-size buffer. .NET checks sequence slot flags in both modes. Go, Rust and TypeScript always make the
slot checks.
[Wire format §9.3](https://github.com/JasonXuDeveloper/Nino/blob/main/docs/spec/wire-format.md#93-presence-bytes-and-bool)

## `Vector<T>` is never serializable (NINO029)

`System.Numerics.Vector<T>` is 16, 32 or 64 bytes, chosen by the CPU, so no bytes can carry it between hosts (32
bytes written on an AVX2 server do not fit a 16-byte `Vector<T>` on an Arm phone). Alone or inside anything (arrays,
collections and classes deriving from one, tuples, `T?`, plain structs at any depth, a generic `[NinoType]` whose
formatter or a generic subtype writes that argument, as `Box<Vector<int>>` of `Box<T> { T Value; }`) it is NINO029,
an error, and `NotSupportedException` at run time.
`Vector64<T>` to `Vector512<T>` are fixed size and fine.

Store a fixed number of lanes that is a multiple of `Vector<T>.Count` on every host (16 lanes of a 4-byte type, 64
bytes) and view them as vectors in members Nino does not serialize:

```csharp
[NinoType]
public sealed partial class Particle
{
    public float[] Lanes = new float[16]; // serialized: 16 floats (64 bytes of data) on every host

    [NinoIgnore] // 4, 2 or 1 vectors, by the CPU
    public Span<Vector<float>> Vectors => MemoryMarshal.Cast<float, Vector<float>>(Lanes.AsSpan());
}
```

- Never write `new Vector<float>(lanes)` assuming 8 lanes: `Vector<float>.Count` is 4, 8 or 16.
- Data from an untrusted source may hold another number of lanes: check `Lanes.Length` before casting.
- Alternatives for storage: a fixed buffer, or `Vector128<T>`/`Vector256<T>` fields (.NET only; Unity has none).
- Why: https://nino.xgamedev.net/en/docs/v4/struct-layouts#vector-t

## Encodings that differ (changing one changes the bytes)

- `int?` as the element of any sequence (`int?[]`, `List<int?>`, `Queue<int?>`, `IList<int?>`: a fixed stride of
  8 bytes) and as a single value (`Dictionary<int, int?>` values, `(int, int?)` items, members: a presence byte,
  then the value).
- `[NinoUtf8]` and the default string encoding. The attribute covers every string Nino's built-in
  formatters write in the member. For only some of them, wrap those: `Dictionary<string, Line>` with
  `[NinoType] public struct Line { [NinoUtf8] public string Text; }` writes the values as UTF-8 and the keys in the
  default encoding, with no extra bytes.
- A raw struct and the same struct made `VersionTolerant`.
