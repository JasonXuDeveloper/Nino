# Nino diagnostics

Reported by the analyzer as you type (the generator itself reports nothing). 🔧: a code fix exists in Visual Studio,
Rider and VS Code. Severity can be changed in `.editorconfig` (`dotnet_diagnostic.NINO006.severity = none`), but a
warning here usually means data is dropped. Full text: https://nino.xgamedev.net/en/docs/v4/analyzers.md

| Id | Severity | Meaning | Fix |
| --- | --- | --- | --- |
| NINO001 | Error | The type (or a containing type) is not `public`/`internal`, or is a `static` class or `ref struct` | Make it public or internal 🔧 |
| NINO002 | Error | Non-public members (or `[NinoPooled]`) where generated code cannot use `[UnsafeAccessor]` (before .NET 8, generic types before .NET 9, fixed-size buffers, Unity) | Make the type and every containing type `partial` 🔧 |
| NINO003 | Warning | A subtype of a `[NinoType(inheritedBySubtypes: false)]` base is not serialized as itself | Add `[NinoType]` to the subtype 🔧 |
| NINO004 | Error | No usable constructor | Add a parameterless one, one whose parameters match members by name, or `[NinoConstructor]` |
| NINO005 | Error | A `[NinoConstructor]` parameter or name matches no serialized member | Fix the names |
| NINO006 | Warning | A read-only member of a re-created type is not a constructor parameter: read and dropped | Add it to the constructor, make it settable, or `[NinoIgnore]` 🔧 |
| NINO007 | Warning | No formatter for the member type (delegate, `Task`, pointer or function pointer, `Type`, an uncreatable collection): skipped; or a generic `[NinoType]` closed over such a type (`Box<Action>`): written, but writing a value throws | `[NinoIgnore]` 🔧, or a custom formatter |
| NINO008 | Error | `[NinoMemberFormatter]` is not a struct implementing `INinoFormatter<T>` for exactly the member type | Fix the formatter |
| NINO009 | Error | Non-public `[NinoMember]` without `includeNonPublicMembers: true` | Remove it, or set the option 🔧 |
| NINO010 | Warning | `[NinoMember]` with `autoCollect: true` changes nothing | Remove it 🔧 |
| NINO011 | Warning | `[NinoIgnore]` with `autoCollect: false` changes nothing | Remove it 🔧 |
| NINO012 | Error | Both `[NinoMember]` and `[NinoIgnore]` | Remove one 🔧 |
| NINO013 | Error | Duplicate `[NinoMember]` index | Use the next free index 🔧 |
| NINO014 | Error | Two keyed member names (or former names) hash to the same key | Rename one |
| NINO015 | Warning | `trackReferences` on a struct is ignored | Remove it 🔧 |
| NINO016 | Error | `trackReferences` on a type re-created from its constructor (positional record, init-only members) | Make the members assignable |
| NINO017 | Error | Invalid `[NinoFactory]`: must be public, static, non-generic, callable without arguments, return the type | Fix the method |
| NINO018 | Error | `[NinoPooled]` on a struct, a non-sealed class or a re-created type | Make it a sealed class with assignable members 🔧 |
| NINO019 | Error | `[NinoPooled]` class lacks `OnNinoPoolWarmup` / `OnNinoPoolReturn` | Implement both partial methods 🔧 |
| NINO020 | Error | Unusable `[assembly: NinoFormatter]` (not a struct, nested in a generic type, uninferable type parameter, ...) | Fix the registration |
| NINO021 | Error | `[NinoConstructor]` is `private`/`protected` | Make it public or internal |
| NINO022 | Warning | A non-public base member hidden with `new` cannot be reached | Rename one, or make it public |
| NINO023 | Error | A struct serializes no member (zero bytes; its collections cannot be read back) | Serialize a member, or make it `VersionTolerant`/`Keyed` |
| NINO024 | Warning | Member `[NinoFormerName]` on a type that is not keyed has no effect | Remove it, or use `NinoFormat.Keyed` |
| NINO025 | Warning | `[NinoFactory]` on a type created through `[NinoConstructor]` is never called | Remove one of the two |
| NINO026 | Error | More than one `[NinoFormerName]` on a type | Keep the name the stored data used |
| NINO027 | Warning | `[NinoFormerName]` on a generic type written with its type id: all instantiations share one id | Remove it, or use it on non-generic types only |
| NINO028 | Warning | `[NinoMember]` on a member never serialized (static, constant, indexer, a property without a setter no constructor takes, a backing field) | Remove it 🔧, or give a constructor a parameter for a get-only auto-property |
| NINO029 | Error | A member, a `NinoSerializer`/`NinoDeserializer` call, or a Nino.Core formatter (made, or held in a field, property or local) or `Writer`/`Reader` method used by hand needs `System.Numerics.Vector<T>` (alone, as an element, type argument or base type, in a plain struct, or as a type argument a generic `[NinoType]` or one of its generic subtypes writes): 16, 32 or 64 bytes, chosen by the CPU; never serializable | Store a fixed number of lanes and expose the vectors through `[NinoIgnore]` members |
| NINO030 | Warning | `[NinoUtf8]` has no effect: the member's type holds no string the built-in formatters write (an `int`; a `[NinoType]`, `object` or type parameter writes its own strings), a `[NinoMemberFormatter]` writes it, or the member is never serialized (`[NinoIgnore]`, non-public, get-only, static, an explicit interface implementation, no `[NinoMember]` under `autoCollect: false`) | Remove it 🔧 |
| NINO031 | Info | `[NinoMemberFormatter(typeof(Utf8StringFormatter))]` on a string member (read as `[NinoUtf8]`, same bytes) | Use `[NinoUtf8]` 🔧 |
| NINO032 | Error | `WEAK_VERSION_TOLERANCE` does not make types version tolerant (it did before 4.0): the project still defines it, and a positional type it made version tolerant cannot read its data | Add `format: NinoFormat.VersionTolerant` to each type 🔧 (same bytes), then remove the symbol |
| NINO033 | Warning | `[NinoUtf8]`, `[NinoMemberFormatter]` or `[NinoIgnore]` on an interface member: implementing types write their own member with its own attributes (only `[NinoMember(index)]` on the interface counts; an explicit implementation writes the interface member, with its attributes, and then NINO033 is silent) | Move it to the implementing members, or remove it 🔧 |
| NINO034 | Warning | Only with a layout baseline (`[assembly: NinoLayouts]`): a change to a stored type breaks reading old data, old builds reading new data, or both (format, `sealed`, type id, raw struct, a positional member, a version-tolerant member not appended, a keyed key written differently, a type removed) | Undo it as the message says (`[NinoFormerName("Old.Type")]`, `sealed` back, the member moved to the end 🔧), or accept it into the baseline 🔧 |
| NINO035 | Warning | A keyed member renamed without `[NinoFormerName]`: old data's value and new data's value are both lost without an error | Add `[NinoFormerName("Old")]` 🔧 |
| NINO036 | Info | Compatible with a condition: a keyed member removed (old builds read its default), renamed with `[NinoFormerName]` (old builds do not know the new key: deploy readers first), `deferrable` changed | Accept it into the baseline 🔧 |
| NINO037 | Warning | `[assembly: NinoLayouts]` cannot be read (reason and line given): nothing is checked | Correct the line, or write the baseline again (`nino-gen layouts`) |
| NINO038 | Error | A serialization callback (`[NinoOnSerializing]` ...) takes parameters, returns a value or is generic: never called | Make it `void M()` |
| NINO039 | Error | A callback is `private` or `protected` (or `internal` to a base class's other assembly): the generated formatter cannot call it | Make it `internal` 🔧 (`public` across assemblies) |
| NINO040 | Warning | A callback on a type that is not a `[NinoType]` class or struct, or on an interface: never called | Mark the type `[NinoType]`, or remove the attribute 🔧 |
| NINO041 | Error | Two methods of one type marked with the same callback: only the first runs | Merge them (a base class may declare its own) |
| NINO042 | Error | A static `[NinoOnSerializing]`, `[NinoOnSerialized]` or `[NinoOnDeserialized]`: they run on the value | Make it an instance method |
| NINO043 | Error | An instance `[NinoOnDeserializing]` on a type created from its members (record, constructor parameters, `init`/`readonly` members): no instance before the read | Make it static, or use `[NinoOnDeserialized]` |
| NINO044 | Error | A callback on a raw struct (positional, unmanaged fields only), copied as memory: never called | Call it from the holding type's callback, or make the struct `VersionTolerant` (changes its bytes) |
| NINO045 | Error | A case of a `[NinoType]` C# `union` has no Nino formatter | Mark the case type `[NinoType]`, use a supported type, or register a formatter with `[assembly: NinoFormatter(...)]` |
| NINO046 | Warning | A member's type holds a dictionary's `ValueCollection`: written as a sequence, but reading it throws `NotSupportedException` (no keys) | Use `List<TValue>` or the dictionary itself |
| NINO047 | Error | An inline array or fixed-size buffer Nino cannot write whole: a `[NinoType]` inline array that is not raw, an inline array of a type that is not unmanaged (`string`) without a formatter, a buffer over 1 MiB, `[NinoMemberFormatter]` on a buffer | Remove `[NinoType]` 🔧 (an inline array of unmanaged values is written without it), or use an array |
| NINO048 | Warning | The keys of a dictionary, set or lookup are a struct without a `GetHashCode` of its own, of which .NET hashes only the field named (padding, a reference, a `float`, a nested struct ...): keys with the same value there collide, and a read refuses more than `MaxHashCollisions` (100) of them | Make it a `record struct`, or override `GetHashCode` and `Equals` (same bytes); for a struct that is not yours, start the member with a table that has a comparer |

`NinoSuppressor` also hides CS0169/CS0414/CS0649 and IDE0051/IDE0052/IDE0044 for private members Nino serializes.

## nino-gen

| Id | Severity | Meaning |
| --- | --- | --- |
| NINOGEN001 | Error | Invalid arguments or `<NinoCodegen>` metadata, or the assembly cannot be read; exit code 1, the build fails |
| NINOGEN002 | Warning | A type is left out because the target language cannot express it (the reason is given), with the types that hold it |
| NINOGEN003 | Warning | Old Nino.TypeScript `NinoTypeScript*` properties: declare a `<NinoCodegen Include="typescript" />` item instead |
| NINOGEN004 | Warning | Nino.Codegen is referenced but no `<NinoCodegen>` item is declared: add one, or set `NinoCodegenEnabled` to `false` |

## Runtime errors people hit

- `Nino: no formatter for T`: mark `T` `[NinoType]`, declare a formatter, and install `Nino` in the project declaring
  it (in Unity, reference `Nino.Core`). Under Native AOT, name the exact closed type in code the generator sees.
- A type id that is not a registered subtype: load the assembly first, rename with `[NinoFormerName]`, or
  `NinoPolymorphic.TryRegister<Closed<T>>()` for a closed generic only read. Where the message names a type instead of
  an id ("the data holds a X where a Y is expected"), the program knows it, but it is no `Y`: read the data as the base
  it was written as. On write: the runtime type is not a `[NinoType]` (base with `inheritedBySubtypes: false`, or no
  generator in its assembly).
- A cycle while serializing: `trackReferences: true` on the types of the cycle. Nested deeper than `MaxDepth`: give
  the recursive type a parameterless constructor and settable members so it can be deferred.
- More than `NinoSettings.MaxHashCollisions` keys of the data share a hash bucket: hostile data, or keys with a poor
  hash code, which a struct often inherits (NINO048). Give it one of all its fields: the bytes stay the same, so the
  data that was refused reads back.
- Old data unreadable or wrong values: the type is positional and its members changed; see the formats table.
