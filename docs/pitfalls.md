# Pitfalls

Problems met while building Nino v4, why they matter, and what Nino does about them. Read this before
changing the wire format, the raw-memory fast paths or the generator pipeline.

## Reading into an existing value

Do not keep a separate reference to the array behind a value that you read into again, nor a slice of it. At the same
length the next read overwrites that array, so the reference shows the new elements; at another length the value gets a
new array, and the reference still shows the old ones. Read the array from the `ref` value after each call.

| Value | When it is refilled | When new storage is needed |
|---|---|---|
| `T[]` | The existing array has the incoming length. | The array is missing or has a different length. |
| `Memory<T>` | The existing memory has the incoming length. | The length differs. |
| `ArraySegment<T>` | The segment has the incoming length and its array can hold values of `T`. Only the segment's range is written. | The segment has no usable array or the length differs. |
| `List<T>` | The existing list is refilled even when its count changes. | A missing list is created. The array inside a list can grow. |
| `ObservableCollection<T>` | The existing collection is refilled even when its count changes. | A missing collection is created. The storage inside it can grow. |

When the data represents a missing value, an array, list or observable collection becomes null. A memory or array
segment becomes its default value. A rejected read can leave some elements changed.

```csharp
ArraySegment<int> segment = default;
NinoDeserializer.Deserialize(first, ref segment);

// Wrong: the array is kept across the next read.
int[] cached = segment.Array;
NinoDeserializer.Deserialize(second, ref segment);
Use(cached);

// Right: the array is taken from the segment after each read.
NinoDeserializer.Deserialize(second, ref segment);
Use(segment.Array, segment.Offset, segment.Count);
```

Copy the elements (`segment.ToArray()`) to keep them past the next read.

### Arrays rented from a pool

The arrays Nino puts into a value are ordinary ones, never rented: there is nothing to return. When you rent the array
yourself, keep your own reference for returning it, and only for that. The read may have replaced the segment's array.

```csharp
int[] rented = ArrayPool<int>.Shared.Rent(count);
try
{
    var segment = new ArraySegment<int>(rented, 0, count);
    NinoDeserializer.Deserialize(data, ref segment);
    Use(segment);                            // the elements: from the segment
}
finally
{
    ArrayPool<int>.Shared.Return(rented);    // the rented array, not segment.Array
}
```

Do not use the segment after returning the array: it may still point to it.

### An `ObservableCollection<T>` raises one Reset per read

Reading into an existing `ObservableCollection<T>` fills it first and then notifies its subscribers once: `Count`,
`Item[]` and a `CollectionChanged` with `Reset`. Data bindings follow it. A handler that keeps its own copy from `Add`
events must read the collection again on `Reset`. Existing class elements can be reused, so subscribers can see the
same objects with updated values. If a constructor or callback tries to edit the collection during the read, the
edit throws before changing the collection. Only derived collections and runtimes on which Nino cannot raise the
events itself keep the per-element notifications.

## Struct keys of dictionaries and sets

A read throws when a key finds more than `NinoSettings.MaxHashCollisions` (100) others in its hash bucket, because keys
built to collide would make it take time quadratic in the data. Keys with a poor hash code fail the same check, and the
one a struct inherits is often poor: of many structs .NET hashes a single field. A program can then write a table that
it cannot read back.

```csharp
public struct Cell                // a byte, three bytes of padding, an int: .NET hashes Layer alone
{
    public byte Layer;
    public int Index;
}

[NinoType]
public class Board
{
    public HashSet<Cell> Cells;   // NINO048: 1,000 cells of one layer are written, but reading them throws
}
```

Give the struct a hash code of all its fields: make it a `record struct`, or override `GetHashCode` and `Equals(object)`
(implement `IEquatable<T>` too, or the table boxes the keys it compares). The data holds no hash codes, so the bytes
stay the same, and data written before reads back.

For a struct that is not yours, such as `KeyValuePair<int, string>`, use a comparer. A read keeps the one of the table
that it fills: start the member, a field or a property with `set`, with
`new HashSet<KeyValuePair<int, string>>(comparer)`, or read into such a table with
`NinoDeserializer.Deserialize(data, ref set)`. An `ImmutableHashSet` or `ImmutableDictionary` is built anew, with the
default comparer.

### What .NET hashes of a struct

A struct that does not override `GetHashCode` inherits `ValueType`'s. That hashes every byte when it can compare two
values as memory, which takes all of these:

- The struct does not override `Equals(object)` either.
- It has no padding, and no field lies over another.
- No field is a reference, a `float` or a `double` (`-0.0` equals `0.0`).
- No field's type overrides either method, as `Guid`, `decimal`, `DateTime`, `TimeSpan`, `T?`, tuples and record structs
  do.
- No field is itself a struct of more than one byte, not even one that meets all of this.

Of any other struct it hashes the first field that is not null and nothing else: by that field's own hash code, by these
rules again if it is a struct that inherits one, or by its first element if it is a fixed-size buffer or an inline
array. A struct of one field, such as `struct Id { public Guid Value; }`, loses nothing by that. NINO048 reports the
keys of which .NET 10 and 11 leave something out.

.NET 8 leaves out more. NINO048 does not report it, because .NET 10 and 11 hash these keys whole:

- It hashes in words of four bytes and drops the rest. All keys of fewer bytes have one hash code, and so have all keys
  of which it hashes only a field of fewer (`Layer` above).
- If the field it hashes is a struct, it takes that struct's first field, whatever the struct overrides: of
  `struct Price { public decimal Value; }` the sign and the scale, but no digit.

A tuple or a record struct combines the hash codes of its fields, so a struct that hashes poorly still does inside one,
and NINO048 does not look there. Mono hashes every field of a struct, so NINO048 is not reported in Unity projects.

## Wire format and memory layout

Nino copies unmanaged values as raw memory wherever it can. That is only correct when every runtime that
reads the data lays the type out the same way. CoreCLR, Mono (Unity editor, Unity Mono builds) and IL2CPP
(Unity players, where the C++ compiler decides the layout) do not always agree.

### `Nullable<T>` field order differs between runtimes

- corefx / CoreCLR, and Unity 2021.3+ (its Mono uses the corefx source): `bool hasValue; T value;`
- Old Mono (Unity 2019.4 and earlier): `T value; bool has_value;`, value first.

Copying a `T?` as raw memory (what MemoryPack does) therefore produces different bytes on old Unity
versions. Nino defines the bytes instead:

- A single `T?` is a presence byte followed by the value when present.
- A `T?` element of a sequence (an array, a list, a set, a queue, a collection interface, ...) with a raw
  `T` uses the canonical (64-bit corefx) `Nullable<T>` layout: a
  presence byte, zero padding up to `T`'s alignment, then `T` (zero when null). On runtimes whose
  `Nullable<T>` layout matches, Nino can copy the block, clearing padding and absent values. Elsewhere it is converted element
  by element: `NullableLayout<T>` probes the runtime's field offsets once (it builds `default(T)` as a
  `T?` and finds the flag byte) instead of assuming an order.
- The two encodings are not interchangeable. The elements of every sequence (`int?[]`, `List<int?>`,
  `Queue<int?>`, `HashSet<int?>`, `IList<int?>`, `Memory<int?>`, `int?[,]`...) use the fixed stride (here 8 bytes
  per element: flag, 3 bytes of padding, value), so one sequence type can replace another without changing the
  bytes. A `T?` field of a raw struct uses the same slot at its field offset. A single `int?` takes 1 byte
  when null and 5 when present (a member written individually, a dictionary's key or value, the item of a
  pair or a tuple, also inside a collection:
  `Dictionary<int, int?>`, `List<(int, int?)>`). The single-value encoding also applies to each element of a sequence
  whose `T` is not raw (`DateTimeOffset?`, a struct holding a reference). Up to 4.0.0-rc.10 only arrays, `List<T?>` and its derived types used the fixed stride: data of other
  sequences written then is not read now.
- `NinoNullable<T>` uses `2 * size(T)` bytes wherever it stands, with a presence of `size(T)` bytes followed by
  the value. Its bytes match a fixed-stride `T?` slot when `T` is as large as its alignment. Nino can copy runs
  directly when their layout matches the wire.
- A slot's padding and absent value must be zero. .NET enforces this for both encodings with
  `NinoSettings.Untrusted` enabled. Go, Rust and TypeScript always enforce it.
  [Wire format §9.3](spec/wire-format.md#93-presence-bytes-and-bool)

### `ValueTuple`, `DateTimeOffset`, `decimal` and other BCL structs differ by runtime

`ValueTuple` is `[StructLayout(LayoutKind.Auto)]` and every runtime places its items its own way; `DateTimeOffset`
has another field order or width on .NET 8 and Mono; `decimal` is aligned to 8 by CoreCLR and Mono
6.14 but to 4 by IL2CPP; `nint` is 4 bytes on 32-bit hosts; the wide SIMD vectors are aligned
differently on Arm. [layouts.md](layouts.md) has the measured layout of each on every runtime CI runs. Reference
assemblies hide some of it (they declare tuples sequential), which once made the generator publish tuples inside raw
structs in declaration order while .NET x64 wrote them reordered. So Nino defines the bytes instead of copying the
host's memory:

- On their own (values, members, elements, dictionary entries), `ValueTuple`, `KeyValuePair` and `Nullable<T>` are
  written item by item, never as raw memory; `DateTimeOffset` as UTC ticks plus offset minutes (10 bytes).
- Inside a plain raw struct they take the canonical layout (spec §5.2: 64-bit CoreCLR's, with `DateTimeOffset` as
  .NET 10 lays it out, `nint`/`nuint`/pointers and function pointers as 8 bytes, the SIMD vectors aligned as on x64). A runtime whose
  layout is the canonical one copies the struct; every other one finds its field offsets once from an instance
  (`MeasureMemory`) and converts field by field. A raw `[NinoType]` struct requires all of its fields to be raw, or
  a `T?` of a raw `T` or a `NinoNullable<T>` (spec §5.1 rule 3), so one holding a tuple, pair, `nint` or
  `DateTimeOffset` is written member by member (raw would make it larger, stop checking its bools in the default mode
  and stop its callbacks).
- A function pointer (`delegate*`) is a pointer: 8 bytes, zero-extended, on every runtime. Reflection reports its
  field differently (.NET 8+ a function pointer type; Mono and IL2CPP an `IntPtr`, which would be
  sign-extended), so the generator, which sees the field's type, lists the `delegate*` fields of every struct the
  compilation can see in the assembly's registry (`NinoFunctionPointerFields`), whether or not anything names it:
  those declared in the project (also through a `using unsafe F = delegate*<...>;` alias, and the field a primary
  constructor captures), and those of every assembly it references, read from their metadata (private and internal
  structs and fields too). Layouts read field types through `NinoReflection.LayoutFieldType`, which asks that list.
  So a struct reached only through generic code (`Save<T>` calling `Serialize<T>`) is covered when it is declared
  in a project with Nino's generator or in an assembly such a project references. What stays out, because no
  generator compiles against its declaration:
  - a struct of an assembly that no assembly built with Nino's generator references at compile time, or whose
    referencing assemblies are not loaded yet when the struct is first serialized (a plugin or HybridCLR hot-update
    assembly loaded by name);
  - a field the compile-time metadata hides: a reference assembly that replaces private fields with placeholders
    (as .NET's own reference packs do; Roslyn's reference assemblies keep every struct field), or another version of
    the assembly at run time;
  - a struct another source generator adds to a project, reached only through generic code (Roslyn gives no
    generator the others' output); a project that references this one covers it.

  There .NET 8+ refuses the struct (no formatter), and the other runtimes sign-extend the field, which differs from
  the canonical bytes on a 32-bit host only for an address with its top bit set (64-bit hosts copy both the same
  way; a 32-bit host reading the canonical bytes of such an address rejects them as too large for the field). Add
  Nino's generator to the project that declares the struct, or reference that project from one that has it and is
  loaded by then (the entry assembly always is).
- `Vector<T>` is not serializable (next section).

### High-rank arrays on Unity 2022.3

Unity 2022.3's IL2CPP backend can generate invalid C++ when user code names an array of rank 19 or higher.
Use lower-rank or jagged arrays on that Unity version. Nino resolves ranks above four only when requested.

### IL2CPP places a generic struct's fields in two ways when it holds a packed struct

IL2CPP keeps `[StructLayout(Pack)]` for primitive fields but never lowers the alignment of a BCL struct field
(`DateTime`, `decimal`, `Guid`, `TimeSpan`, `DateTimeOffset`): a `Pack = 4` struct of an `int` and a `DateTime` is 12
bytes on CoreCLR and Mono and 16 on IL2CPP (Unity 2022.3 and 6000.6). Nino converts such a struct field by field, so
it is written and read right alone, in arrays and lists and as a member of a `[NinoType]`.

A generic struct that holds one is another matter. libil2cpp computes a generic instance's field offsets at run time
(`FieldLayout::LayoutFields`); reflection and fully shared generic code use those, while the code compiled for the
type uses the C++ compiler's struct, and the two differ: `Around<T> { byte A; T B; int C; }` over that struct has `B` at
8 in compiled code and at 4 by reflection, and a `T?` of a generic `Pack = 1` struct holds its value at 1 in compiled
code where shared code writes it at 8, past the value. A formatter Nino builds at run time is shared generic code, and
Nino measured layouts by reflection, so on IL2CPP such values were read and written wrong and could overwrite the heap
(#378). The affected generic structs (`T?` included) are those that hold a struct whose `Pack` lowers a struct field's
alignment, and those with a `Pack` below their own fields' alignment.

The generator fixes what it sees, as v3 handled these types: for every such struct a `[NinoType]` member or a top-level
`NinoSerializer` / `NinoDeserializer` call names (with its elements, type arguments and `T?`), the registry registers
the offsets the compiled code uses (`NinoLayoutOffsets`, measured in the registry's own compiled code), and a top-level
call of a raw value holding one registers its formatter, which is then compiled code too. Nino.Core lays such a struct
out from those offsets on every runtime. What the generator cannot see is still refused on IL2CPP with a
`NotSupportedException` naming the type: a formatter reached only through generic code (`Save<T>(T value)` calling
`NinoSerializer.Serialize(value)`), or a struct with a field generated code cannot name (private, an auto-property's).
Name the type in code, use `NinoNullable<T>` instead of `T?`, or remove the `Pack`.

Arrays of these structs are another IL2CPP bug, in its runtime, which no serializer can fix for the arrays users
create themselves (libil2cpp's source, as HybridCLR's `il2cpp_plus` mirrors it for Unity 2022.3 and 6000.3; #378). Its
`GenericClass::CreateClass` never copies a generic definition's packing, so every generic instance is laid out at run
time without `Pack` while its C++ struct keeps it (`PackedPair1<long>`: 16 bytes against 9); and a non-generic packed
struct's run-time alignment applies `Pack` while its C++ struct keeps a `DateTime` field 8-aligned, so a generic struct
holding it is 24 bytes at run time and 32 in C++. An array is allocated with the run-time element size and indexed by
compiled code with the C++ `sizeof`: filling a `HoldsPacked?[]` that user code created (36-byte elements, 40-byte
writes) writes past it and corrupts the heap, without Nino, and `Array.Copy`, `Array.Clear` or a list's growth move
other bytes than compiled code reads (Unity 2022.3.62f2 and 6000.6.9f1 measure the same). Nino measures both sizes,
and the arrays and lists it creates of such a type get enough memory for compiled code (spare elements, then the
length set back), so reading never writes past them and the values read are those compiled code sees; writing reads
the user's arrays as their compiled code laid them out. Nothing is refused. In a Unity project, keep `Pack` off generic
structs and off structs that a generic struct or `T?` holds, use a non-generic struct where a generic one would hold a
packed struct (its layout comes from il2cpp.exe on both sides), and `NinoNullable<T>` of a non-generic `T` instead of
`T?` (two `T`s, laid out alike by both). IL2CPP on Unity 6000.6 also refuses to load an `Explicit` struct with a struct field at offset 1.
`LayoutShapes` (Unity's `Assets/Test/Runtime/BclFixtureTypes.cs`) checks every layout form on every runtime.

### Inline arrays and fixed-size buffers declare one field for all their elements

`[InlineArray(3)] struct Three { int _item; }` is 12 bytes, but metadata and reflection show one `int`. The type of a
`fixed int X[3]` field is a struct the compiler makes, of one `int` and an explicit size. A layout made from the
declared fields holds the first element only. Up to 4.0.0-rc.10 Nino wrote 4 bytes for `Three`, zeros after the first
element of a buffer, and nothing at all for a buffer of a `[NinoType]` struct, without an error (#617).

The view of a type's fields (`INinoLayoutView.TryGetFields`: reflection in Nino.Core, symbols in the generator,
metadata in nino-gen) now says how often the field repeats, and `NinoLayoutCore.Measure` places every element, so
masks, checks, conversions and blocks cover them all. What to know when changing this:

- **Elements are one element's size apart**, which is not where separate fields would be: three structs of an `int`
  and `Size = 7` are at 0, 7 and 14 in an inline array, and at 0, 8 and 16 as three fields.
- **NativeAOT's reflection shows no field in a buffer's struct.** Nino takes the element type from the
  `FixedBufferAttribute` of the field that declares the buffer (`NinoLayout.BufferElement`).
- **A repeated field is laid out up to 1 MiB**, the size .NET allows an inline array. A longer buffer is refused
  (NINO047, and `NotSupportedException` at run time).
- **.NET cannot create an array of structs of 64 KB or more** (`TypeLoadException`): a struct with such a buffer can be
  a value or a member, never an element.
- **A struct that takes more memory than the fields Nino finds in it is refused** with a `NotSupportedException` that
  names it (`NinoLayout.LongerThanItsFields`), so the next feature of this kind cannot lose data without a word. On
  IL2CPP no sizes are compared, because it drops `Pack`.

### `Vector<T>` is not serializable

`Vector<T>` is 16, 32 or 64 bytes, chosen by the CPU (the spec's §3 lists which host has which; `DOTNET_MaxVectorTBitWidth`
can change it). Its declared fields are two `ulong`s whatever its size. No wire format can carry it between hosts: 32 bytes written on x64 do not fit a 16-byte `Vector<T>` on Arm64 or in
Unity. Nino up to rc.7 measured it by its fields and wrote 16 bytes, silently dropping the upper half on AVX2 machines.
Now no type that is or holds one is serializable (alone, in arrays, collections, tuples, `Nullable`, a type argument a
`[NinoType]` uses, a base type or the `IEnumerable<T>` of a collection, as in `class Lanes : List<Vector<int>>`, or a
field at any depth of a plain struct): the analyzer reports NINO029 on the member or the
`NinoSerializer`/`NinoDeserializer` call (not NINO007, though such a type has no formatter either), the generator emits
nothing for it, and the runtime throws `NotSupportedException` when the formatter is first resolved, or, for code that
skips the resolver (an `UnmanagedFormatter<T>` made by hand, `Writer.Write<T>`), when the value is written or read;
`NinoLayout<T>` refuses it in its converted paths, never in its static initializer, which Mono runs when a method
naming it is compiled.
`Vector64<T>` to `Vector512<T>` are fixed size and stay serializable; so does a member with a `[NinoMemberFormatter]`
of your own.

Store a fixed number of lanes instead and build the vectors from them, in members Nino does not serialize. Pick a
lane count that is a multiple of `Vector<T>.Count` on every host (16 floats or ints, 64 bytes: the widest `Vector<T>`),
so the view covers every lane everywhere; or process in `Vector<T>.Count` chunks and finish the rest lane by lane.

```csharp title="Particle.cs"
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Nino.Core;

[NinoType]
public sealed partial class Particle
{
    public int Id;

    // Serialized: 16 floats (64 bytes of data) on every host. 16 is a multiple of Vector<float>.Count everywhere (4, 8 or 16).
    public float[] Lanes = new float[16];

    // Not serialized: the same lanes as Vector<float>s, 4, 2 or 1 of them depending on the CPU.
    [NinoIgnore]
    public Span<Vector<float>> Vectors => MemoryMarshal.Cast<float, Vector<float>>(Lanes.AsSpan());

    // Not serialized: the first Vector<float>.Count lanes (4, 8 or 16 of them) as one vector.
    [NinoIgnore]
    public Vector<float> Head
    {
        get => Vectors[0];
        set => Vectors[0] = value;
    }

    public void Scale(float factor)
    {
        foreach (ref var vector in Vectors)
            vector *= factor;
    }
}
```

The bytes are the same whatever `Vector<float>.Count` is (`runtimes/csharp/tests/Nino.UnitTests/Layout/VectorTTests.cs` with
`DOTNET_EnableAVX2=0` and `DOTNET_MaxVectorTBitWidth=512`, and `LaneParticle`, declared in
`runtimes/csharp/src/Nino.Unity/Assets/Test/Runtime/BclFixtureTypes.cs` and compiled into `runtimes/csharp/tests/Nino.RuntimeTests`, on every CI
runtime). CI runs the `DOTNET_MaxVectorTBitWidth=512` lines only on runners with AVX-512 (GitHub's Xeons); on an EPYC
7763 runner it skips them with a notice. A span is a ref struct, so `Vectors` could not be serialized anyway; `[NinoIgnore]` says it is meant. Data
read from an untrusted source may hold another number of lanes: check `Lanes.Length` before using the view. A fixed
buffer or `Vector128<T>`/`Vector256<T>` fields (.NET only) serve as storage too.

### Alignment on 32-bit platforms

The raw layout of a struct depends on the alignment the platform gives each field:

| Platform | Alignment of 8-byte fields inside structs | `nint`/pointer size |
| --- | --- | --- |
| x64, arm64 (CoreCLR, Mono, IL2CPP) | 8 | 8 |
| armv7 (CoreCLR, IL2CPP), wasm32 (IL2CPP/WebGL), Windows x86 MSVC (IL2CPP) | 8 | 4 |
| Windows x86 CoreCLR (.NET 10) | 8 for a `long` or `double` field and for a field of a sequential struct that holds one (`TimeSpan`, `decimal`, `Nullable<long>`, your own structs); 4 for a field of an auto-layout struct (`DateTime`, `ValueTuple`, `DateTimeOffset`) and for every 8-byte field inside one | 4 |
| x86 Mono, Linux x86 CoreCLR | not verified | 4 |

The CoreCLR rows are the layouts crossgen2 10.0.14 compiles against for each target (`Unsafe.SizeOf<T>()`
folds to a constant in its listing): on Windows x86, `struct { int a; long b; }` is 16 bytes as on x64 and
linux-arm, but `struct { int a; DateTime b; }` is 12 (16 on x64) and `(int, long)` is 12 (16 on x64 and
linux-arm). crossgen2 has no Linux x86 JIT, and 32-bit Mono was not run, so those are not verified. MemoryPack
copies such values as they are, so its data is not portable between these platforms.

Nino's wire layout for raw types is the **canonical** layout: the one 64-bit CoreCLR uses (primitives aligned
to their size, `decimal` aligned to 8, `Int128` to 16, tuples by its auto-layout rule, `DateTimeOffset` as .NET 10
lays it out; spec §5.2). `NinoLayout` measures the runtime once with probe structs
(`{byte; long}`, `{byte; DateTime}`, `{byte; decimal}` and `{byte; Int128}`) and derives each type's memory layout
from its fields:

- Where it equals the canonical layout (every 64-bit runtime except for structs with a misaligned
  `decimal` on IL2CPP, and most 32-bit ones), values are copied as raw memory. The check is a
  `static readonly` flag the JIT folds away.
- Elsewhere, values are converted field by field and the bulk raw paths are skipped.
- `nint`/`nuint` are always written as 8 bytes, inside raw structs too: where this host's field is 4 bytes, the
  conversion sign- or zero-extends it, and rejects what does not fit.
- The 64-bit path pays nothing for the others: whether a type is copied or converted is a `static readonly` bool
  (`NinoLayout<T>.IsCanonical`, `CopiesAsIs`, `HasPadding`, `Size`) computed once before Tier1, which the JIT folds,
  so the Tier1 code of a raw array, list or value on x64 holds no layout check at all (checked with JitDisasm:
  `NinoLayout<T>.Size` compiles to `mov eax, 32`). Mono, IL2CPP, NativeAOT and Tier0 read the flag.

The generator only puts struct members into unmanaged blocks when their layout is the same under every
model, so generated code never depends on the runtime's layout.

### Padding bytes

A raw copy includes padding. Padding usually stays zero, but code that builds structs in uninitialized
memory (`SkipLocalsInit`, `stackalloc`, `GC.AllocateUninitializedArray`, native memory) can leave stale
data there. Copied as is, two equal values could serialize to different bytes, and stale memory would leak
into the output. Nino clears padding on write, and writes zeros for the value of every absent `Nullable` it copies
(the element of any sequence of a raw `T?`, a `Nullable` field of a raw struct), which such memory fills with stale bytes just
as well: a rented or uninitialized `int?[]` holds whatever was there before in the value of each null. Blocks use a
masked copy (SIMD when accelerated) rather than a copy followed by masking, which would reload freshly stored bytes
and stall on store forwarding. Types without padding pay nothing: the check is a JIT-time constant.

### A raw struct's `bool` fields and `Nullable` flags are unchecked by default

Reading a raw struct copies its block, so the default mode does not check a `bool` field or a `Nullable` flag inside
it, nor a `NinoNullable<T>` (a raw struct itself: its presence and its absent value): the default mode copies raw blocks as they are, at no cost (the owner's decision, round 104). A byte other than 0 or 1 there is undefined
behavior to the JIT, not only a wrong value: a `long?` with a flag of 2 was boxed as null by one compiled body and as
a value by another, so the struct compared unequal to itself and was lost in a `Dictionary`. `NinoSettings.Untrusted`
rejects such bytes (the corpus's `presence-raw-*` cases are `untrusted`), in every element of an inline array or a
fixed-size buffer too, and the docs tell users to read untrusted data with it (spec §9.3; the site's security page).
The Go, Rust and TypeScript runtimes always reject them. The bools of a buffer that is a member of a struct written
member by member are checked in both modes, as a `bool` member is.

### Reordering fields of a raw struct changes the format

A `[NinoType]` struct that qualifies for raw copying is written in its canonical memory order.
Reordering its fields or changing its `StructLayout` breaks existing data. Give it `format: NinoFormat.VersionTolerant`
(or ignore a field) to opt out of raw copying.

## Source generator

### Roslyn re-runs every transform on each edit

`ForAttributeWithMetadataName` caches by syntax node, but its transform still runs again for every
attributed type whenever the compilation changes. Even a whitespace edit in an unrelated file means a new
`Compilation`. With 1,100 types that was ~350ms per keystroke. `ModelCache` reuses a model while every
syntax tree it depends on is still part of the compilation and the project state (assembly name,
references, file set, preprocessor symbols) is unchanged. That brings an edit down to ~80–130ms.

Direct dependencies are collected once per compilation and memoized. Collecting them lazily made the first
edit cost ~1.1s.

### Equatable models only

Incremental steps compare their outputs with `Equals`. Anything holding an `ISymbol`, `Compilation`,
`SyntaxNode` or a plain array defeats the cache and makes every step re-run. Models use records with
`EquatableArray<T>`.

### Unused labels and warnings in generated code

Generated code is compiled with the user's warning settings, which may include warnings as errors. Only
emit labels such as `__end` and `__keyed` when they are jumped to, and avoid any construct that warns in
some configurations.

### `WEAK_VERSION_TOLERANCE` was removed

Before 4.0 the symbol made every positional type of the assembly that defined it version tolerant. It does nothing
now, so a project that still defines it would write those types positionally and stop reading its stored data:
NINO032 is an error on each such type, and its code fix adds `format: NinoFormat.VersionTolerant`, which generates
the same code and the same bytes. A type that takes its `[NinoType]` from another assembly gets one of its own, with
the options it took.

### Base-class members break raw blocks

Consecutive unmanaged members are written as one block. Members delegated to a base type's formatter end
the block, so inheritance can split what looks like one contiguous run of fields.

### C# unions and Unity

A server on .NET 11 that declares `[NinoType] union Result(...)` in its shared contract cannot hand that source to a
Unity client: Unity compiles with an older Roslyn (C# 9), which cannot parse `union`, and loads Nino's Roslyn 4.3
generator, whose `UnionCases.IsUnion` finds a union by its `union` keyword in source or by the
`System.Runtime.CompilerServices.UnionAttribute` on a type from metadata.

What the compiler emits for `union Result(int, string)` (read from the IL with `System.Reflection.MetadataLoadContext`):
a `sealed` struct with one field, `object <Value>k__BackingField`, the property `object Value`, a public constructor
per case (`.ctor(int)`, `.ctor(string)`), `[UnionAttribute]` and the interface `IUnion`. The last two are .NET 11's
(`System.Runtime.CompilerServices`, in `System.Private.CoreLib`, referenced through `System.Runtime` 11.0), so a
`netstandard2.1` project fails with CS0518 (`IUnion` is not defined) and CS0656 (`UnionAttribute..ctor` is missing),
and a `net11.0` assembly is not one Unity can reference.

What works: a contract library that targets `netstandard2.1`, built with the .NET 11 SDK (`LangVersion` `preview`),
which declares the two types itself, `internal`:

```csharp
namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class)] internal sealed class UnionAttribute : Attribute { }
    internal interface IUnion { object Value { get; } }
}
```

The union then compiles, Nino's generator (its Roslyn 4.12 build, in that build) writes its formatter into the
library, and the library writes what .NET 11 writes: `new Result(42)` is `A4 A2 97 20 2A 00 00 00`, a sealed class
case `0F 79 D6 13 01 07 00 00 00`, the empty union `00 00 00 00`, read back by a `net10.0` program without
interceptors. Unity uses the compiled DLL (and its Nino.Core) as a plugin: C# 9 code calls the case constructors
(`new Result(42)`) and reads `result.Value`, and does not compile the union. The server can use the same library, or
a `net11.0` target of the same project, with the two declarations left out there (`#if !NET11_0_OR_GREATER`); it
writes the same bytes.

A polymorphic base is not the same bytes. A union writes the case's type id, then the value as the case type's own
formatter writes it; a `[NinoType]` base slot writes the runtime type's id, then its body. For a sealed class case the
union has a presence byte (`01`) after the id that the base slot has not; for a case that is a non-sealed class or an
interface, the union writes the case's id and then the runtime type's id, the base slot only the latter; and a
primitive, string or collection case has no base-slot form. Data written one way does not read the other.



## Benchmarking

### Tier-0 versus Tier-1 code

With tiered compilation, short runs measure Tier-0 or instrumented code, where calls such as
`Unsafe.Read`, `Nullable` constructors and `static readonly` checks are not inlined or folded. Compare with
`DOTNET_TieredCompilation=0` (full opts at once) or with long BenchmarkDotNet runs. Read disassembly only
from listings marked `Tier1` or `FullOpts`.

### Allocation dominates small collection benchmarks

Deserializing a 10,000-element `int?[]` spends a large part of its time allocating and zeroing the array.
Measure the element loop separately before optimizing it.
