using System.Globalization;
using System.Linq;
using Nino.Generator.Common;

namespace Nino.Generator.Generation;

// Everything in this file is an immutable value: the incremental pipeline compares these to decide what to
// re-emit, so they must never hold symbols, syntax nodes or the compilation.

internal enum FormatterKind
{
    /// <summary>Value type: body only.</summary>
    Struct,

    /// <summary>Sealed class: a presence byte, then body.</summary>
    SealedClass,

    /// <summary>Non-sealed instantiable class: type id, then body (subtypes dispatched through the registry).</summary>
    Class,

    /// <summary>Abstract class or interface: always dispatched through the registry.</summary>
    Polymorphic,

    /// <summary>C# union struct: case type id followed by the selected case's value.</summary>
    Union,
}

internal enum MemberAccess
{
    /// <summary><c>value.Member</c>.</summary>
    Direct,

    /// <summary>
    /// <c>[UnsafeAccessor]</c> declared in the formatter (.NET 8+; generic types .NET 9+, see
    /// <c>ModelBuilder.UnsafeAccessorReaches</c>).
    /// </summary>
    UnsafeAccessor,

    /// <summary>Accessor class generated inside the (partial) declaring type.</summary>
    Partial,

    /// <summary>
    /// <c>((Declaring)value).Member</c>: a public member of a base class that a derived member of the same name hides
    /// (<c>new</c>), or a member of an interface a class implements explicitly. Never part of an object initializer,
    /// which would name the derived member.
    /// </summary>
    Cast,

    /// <summary>
    /// A member of an interface a struct implements explicitly: generic accessors constrained to the interface,
    /// declared in the formatter (<c>__G_Name&lt;TI&gt;(ref TI o) where TI : IFoo</c>), which call it without boxing.
    /// </summary>
    Interface,
}

/// <summary>How a member written raw is read (<c>RawLayout.ReadOf</c>).</summary>
internal enum RawRead
{
    /// <summary>As its bytes: every bit pattern is a value.</summary>
    Plain,

    /// <summary>A <c>bool</c>: its byte is checked to be 0 or 1.</summary>
    Bool,

    /// <summary>A <c>fixed</c> buffer of <c>bool</c>: each of its bytes is checked as one.</summary>
    Bools,

    /// <summary>
    /// A type that may hold values no constructor makes, checked in <c>NinoSettings.Untrusted</c> mode
    /// (<c>ReadChecked</c>): a struct (not a primitive or enum, whose sizes are constants), or a <c>DateTime</c>,
    /// <c>decimal</c>, <c>DateOnly</c> or <c>TimeOnly</c>.
    /// </summary>
    Checked,
}

/// <summary>
/// Size of a member written raw (as part of an unmanaged block). <see cref="Bytes"/> is the size when it is a
/// compile-time constant (primitives, enums), else 0; <see cref="Expression"/> is the size as C# source either way.
/// <see cref="Layout"/> is the bytes in the canonical layout, as the member's published layout shows them
/// (<c>RawLayout.Describe</c>).
/// </summary>
internal sealed record RawSize(int Bytes, string Expression)
{
    public string Layout { get; init; } = "raw";

    /// <summary>How the member is read.</summary>
    public RawRead Read { get; init; }

    /// <summary>Whether the size is a constant; otherwise the member is a struct (<c>NinoUnsafe.SizeOf&lt;T&gt;()</c>).</summary>
    public bool IsConstant => Bytes != 0;

    public static RawSize Constant(int bytes) =>
        new(bytes, bytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

internal sealed record MemberModel(
    // Unique among the type's members, names its locals and accessors: the member's name, unless a more derived
    // member of the same name is serialized too (`new`), then "Name__N" with N the number of such levels.
    string Name,
    // The member's name in C#.
    string SourceName,
    // Id of the member in keyed bodies: the hash of its name. Zero for other bodies.
    int Key,
    // Keys of its [NinoFormerName]s (keyed bodies only), also accepted when reading.
    EquatableArray<int> FormerKeys,
    string TypeName,
    FormatterRef Formatter,
    // Which formatter it is (FormatterTraits): strings are read and written directly, flat ones on local copies.
    FormatterTraits Traits,
    // Whether the bound formatter can open a class body, conservatively true for custom formatters.
    bool OpensBodies,
    StructBodyKind StructBody,
    // How the member is written, for its published layout (ResolvedFormatter.Encoding, WireEncoding).
    string Encoding,
    // Set when the member is written raw as part of an unmanaged block, otherwise null.
    RawSize? Raw,
    bool IsProperty,
    MemberAccess Access,
    // Type that declares the member (global-qualified), when emitted code needs to name it.
    string DeclaringType,
    bool DeclaringTypeIsValueType,
    // Whether the member can only be assigned while constructing the instance (readonly field, init-only).
    bool ConstructionOnly,
    // Whether the member is read-only for us even at construction (no way to assign it): read and dropped.
    bool Unassignable,
    // Runtime type id of the member type when its built-in formatter is registered for top-level use, else 0.
    int TypeId,
    // The formatter with the generated formatters it is composed of replaced by their shallow twins (see
    // TypeFacts.HasShallow), for shallow bodies; the formatter itself when none has one.
    FormatterRef ShallowFormatter,
    // Whether a new instance (TypeModel.FreshRead) holds null in this member, which a Nino.Core formatter then reads
    // from a null local rather than from the member, and a string is read without (no reuse of an equal string to
    // check, and the reader's address not taken by Reader.ReadStringOver): a field or auto-property of a reference
    // type without an initializer, in a type whose constructors set nothing.
    bool Fresh,
    // Whether the member's Nino.Core formatter reads its elements in a loop inlined into the body (any collection
    // but strings, raw arrays and lists, and dictionaries of raw keys and raw or string values; see
    // FormatterTraits.Flat).
    bool ReadsLoop,
    // Whether storing a value in the member does nothing else: a field, or a property whose accessors the compiler
    // wrote (an auto-property). Reads into an existing instance then store no string that is unchanged.
    bool PlainStore)
{
    /// <summary>A nullable whose element formatter advertises a context-free fixed wire size.</summary>
    public bool NullableFixedWire { get; init; }

    /// <summary>For an item of a value tuple a flat body takes apart (FlatRules.TakeApart), its path from the member:
    /// <c>.Item1</c>, a nested tuple's <c>.Item1.Item2</c>; "" for the member itself.</summary>
    public string Path { get; init; } = "";

    /// <summary>
    /// For a <c>fixed</c> buffer, the type of its elements; null for any other member. <see cref="TypeName"/> is then a
    /// struct the formatter declares, which holds such a buffer: the compiler's own has no name in C#.
    /// </summary>
    public string? BufferOf { get; init; }

    /// <summary>How many elements a <c>fixed</c> buffer has.</summary>
    public int BufferLength { get; init; }

    /// <summary>The member's type as its published layout names it: a buffer's is that of its elements.</summary>
    public string PublishedType => BufferOf ?? TypeName;

    /// <summary>Whether the member is a string, which generated code reads and writes through the reader and writer.</summary>
    public bool IsString => (Traits & (FormatterTraits.String | FormatterTraits.Utf8String)) != 0;
}

internal sealed record ConstructionModel(
    // Re-create the instance on every read (constructor arguments, init-only or readonly members).
    bool Recreate,
    // "new global::Ns.T" or "global::Ns.T.Factory"; empty when the type cannot be constructed.
    string Creator,
    // Member names passed as constructor arguments, in order.
    EquatableArray<string> Arguments,
    // [NinoFactory] factory method used when the target is null (in-place mode only).
    string Factory);

/// <summary>
/// For a <c>[NinoType]</c> collection: the formatter of its elements, written before its members.
/// </summary>
/// <param name="Formatter">The formatter of the collection's elements.</param>
/// <param name="ShallowFormatter"><paramref name="Formatter"/> with its element formatters' shallow twins.</param>
/// <param name="Encoding">How it writes them, for the published layout (WireEncoding).</param>
internal sealed record CollectionModel(FormatterRef Formatter, FormatterRef ShallowFormatter, string Encoding, bool OpensBodies);

/// <summary>What a type shares with its base classes and the types of its hierarchy.</summary>
internal sealed record InheritanceModel(
    // Whether static WriteMembers/ReadMembers are emitted so derived types can reuse them (classes whose
    // members are all directly accessible).
    bool EmitMembers,
    // Formatter whose WriteMembers/ReadMembers cover the first BaseMemberCount members, or "".
    string BaseFormatter,
    int BaseMemberCount,
    // Whether the first members are a shared generic base's, written here instead of through its WriteMembers.
    bool SharedBase,
    // The topmost base class of this assembly that dispatches subtypes, or "": a dispatching type below it is not a
    // root (DispatchEntry.Middle).
    string DispatchRoot,
    // The [NinoType] base classes (nearest first) and interfaces (global names), for the subtype dispatch.
    EquatableArray<string> NinoBaseClasses,
    EquatableArray<string> NinoInterfaces,
    // The closed generic ones among them that generated code can name, with their definitions: a generic base of this
    // assembly dispatches to this type when its type arguments are these (DispatchEmitter).
    EquatableArray<GenericAncestor> NinoGenericAncestors)
{
    /// <summary>Whether the type has a <c>[NinoType]</c> base class or interface, which may dispatch to it.</summary>
    public bool HasNinoBase => NinoBaseClasses.Length + NinoInterfaces.Length != 0;
}

/// <summary>How the type's bodies nest, and what that lets its formatter skip (see <c>NinoDepth</c>).</summary>
internal sealed record DepthModel(
    // A class whose body can be read after its instance is in its slot (see NinoDepth): created without its
    // members (not by a constructor taking them) and not compared by value.
    bool Deferrable,
    // Whether a class body may hold class bodies (see NinoBodyTraits.Nests): false lets it skip the depth count.
    bool Nests,
    // How deep below its own check a value can check the depth (TypeFacts.DepthBound): -1 if it opens no class
    // body, TypeFacts.Unbounded when not known.
    int Bound,
    // Whether the formatter has a __Shallow twin (TypeFacts.HasShallow).
    bool Shallow,
    // Whether a struct's or union's body counts its nesting with EnterStruct: it can hold itself, and opens no class
    // body of its own to count it (TypeFacts.HoldsItself).
    bool Counted);

/// <summary>The generated partial of the type itself (accessor class, pool hooks).</summary>
internal sealed record PartialModel(
    // Namespace and containing declarations of the partial; empty when neither is needed.
    string Namespace,
    EquatableArray<string> Declarations)
{
    public static readonly PartialModel None = new("", EquatableArray<string>.Empty);
}

/// <summary>What the type's formatter needs registered with the assembly's (NinoGen.Usages).</summary>
internal sealed record RegistrationModel(
    // (type, formatter) pairs registered for AOT platforms and top-level calls.
    EquatableArray<FormatterRegistration> Formatters,
    // Creators of the collection types the members' formatters create (NinoActivator<T>), registered like them.
    EquatableArray<FactoryRegistration> Factories,
    // Closed generic [NinoType]s the type names (member types, base types), registered by type id.
    EquatableArray<TypeRegistration> GenericTypes,
    // Unmanaged structs whose layout the runtime measures (LayoutTypes), for the registry's [DynamicDependency].
    EquatableArray<string> LayoutTypes,
    // The nesting formatters its formatters name (FormatterResolver.NestingFormattersNamedIn), declared once per assembly.
    EquatableArray<NestingModel> Nesting,
    // Statements registering the compiled offsets of the generic structs IL2CPP lays out in two ways (SplitLayouts).
    EquatableArray<string> SplitLayouts);

// A null id depends on the closed formatter's type arguments.
internal sealed record UnionCase(string TypeName, string MatchType, FormatterRef Formatter, bool CanMatchSubtype,
    bool MatchIsValueType, int? TypeId);

internal sealed record TypeModel(
    // Fully qualified type, e.g. "global::Ns.Outer.Box<T>".
    string TypeName,
    // The type for typeof: a generic type as its open definition, e.g. "global::Ns.Outer.Box<>".
    string OpenTypeName,
    // Formatter type name without type parameters, e.g. "Ns_Outer_Box_1Formatter".
    string FormatterName,
    // Type parameter names, outermost containing type first; empty for non-generic types. The formatter also takes
    // the formatter of each (TypeParameterList).
    EquatableArray<string> TypeParameters,
    // " where T : struct" ... or "".
    string Constraints,
    FormatterKind Kind,
    // Type id, or 0 for generic types (computed at runtime).
    int TypeId,
    // Hash of the runtime name ignoring [NinoFormerName]: the key a by-type lookup computes without reflection.
    int NameId,
    // The format of its body (its [NinoType]'s): Positional, VersionTolerant or Keyed.
    NinoFormat Format,
    // Objects written with a reference header (null, back reference or new): see trackReferences.
    bool TrackReferences,
    // Unmanaged struct written as its raw memory.
    bool RawStruct,
    // For [NinoType] collections: the formatter of the elements; null for any other type.
    CollectionModel? Collection,
    EquatableArray<MemberModel> Members,
    ConstructionModel Construction,
    InheritanceModel Inheritance,
    DepthModel Depth,
    // [NinoPooled]: instances are taken from NinoPool<T> before being created, and the partial adds the pool hooks.
    bool Pooled,
    PartialModel Partial,
    RegistrationModel Registrations,
    // Whether every (non-null) value is written in the same number of bytes (TypeFacts.IsFixedSize): the formatter
    // implements FixedSize and WriteFixed.
    bool FixedSize,
    // Whether the formatter implements BlockMap and ReadBlock (TypeFacts.IsBlock): a struct of fixed size whose
    // collections are read and written as blocks.
    bool Block,
    // Whether ReadBody reads a new instance (created by `new T()`, not taken from a pool or a factory) apart from
    // an existing one: its members are known to be null there (MemberModel.Fresh), so their formatters' reuse
    // paths fold away. Only for types whose members read no loop in the body (MemberModel.ReadsLoop): a second copy
    // of a loop saves little per object and the JIT may allocate its registers worse there. Sealed classes only: those
    // are what collections hold many new instances of, and the second copy costs compile time for every type.
    bool FreshRead,
    // Whether the layout publishes Deferrable (NinoSymbols.LayoutDeferrable: the referenced Nino.Core can hold it).
    bool PublishesDeferrable,
    // A raw struct's bytes in the canonical layout, its published layout (LayoutEmitter, RawLayout.Describe); empty
    // for any other type, whose layout is its members.
    string RawLayout,
    // The bytes an element of an array or list of this class brings into the cache (PrefetchRules), for the loop that
    // prefetches long ones (the formatter reports it as INinoFormatter.PrefetchBytes); 0 for none.
    int PrefetchBytes,
    // A dispatch target's exact body may benefit from lookahead. The base's read estimate is independent.
    bool PrefetchWrite,
    // The members (C# names, read as value.Member) whose objects those loops prefetch too, once the element's object is
    // in the cache (PrefetchRules.Members).
    EquatableArray<string> PrefetchMembers,
    // The serialization callbacks its bodies call (Callbacks.Build), or null for none: then nothing in its formatter
    // differs from a type without the feature.
    CallbackModel? Callbacks = null,
    EquatableArray<UnionCase> Cases = default,
    // The items of a flat body (FlatRules), or null: the chain serves runs, eligible single writes, or nesting only.
    FlatModel? Flat = null,
    EquatableArray<FlatItem> WritePrefixBlocks = default)
{
    public bool IsGeneric => TypeParameters.Length != 0;

    /// <summary>
    /// Version-tolerant positional body: the members of the whole hierarchy in one length-prefixed region, so members
    /// appended to the most derived class are skipped by older readers and missing ones are left to newer readers.
    /// </summary>
    public bool Tolerant => Format == NinoFormat.VersionTolerant;

    /// <summary>Members written as (key, length, value): see <see cref="NinoFormat.Keyed"/>.</summary>
    public bool Keyed => Format == NinoFormat.Keyed;

    /// <summary>
    /// Whether the formatter dispatches its subtypes through generated code (<c>__WriteSubtype</c> and
    /// <c>__ReadSubtype</c>, emitted with the registry) before falling back to <c>NinoSubtypes</c>.
    /// </summary>
    public bool DispatchesSubtypes => TypeRules.DispatchesSubtypes(Kind, TrackReferences);

    /// <summary>
    /// <paramref name="value"/>, one of the names the model leaves empty where it does not apply (a base, collection or
    /// dispatch root formatter, a constructor). Emitting an empty one is a bug in the rule that chose the branch: it throws, and
    /// <c>NinoGenerator</c> reports it as a build error naming the type, rather than writing code that does not compile.
    /// </summary>
    public string Need(string value, string name) =>
        value.Length != 0 ? value : throw new System.InvalidOperationException($"{name} of {TypeName} is empty");

    /// <inheritdoc cref="Need(string, string)"/>
    public T Need<T>(T? value, string name) where T : class =>
        value ?? throw new System.InvalidOperationException($"{name} of {TypeName} is empty");

    /// <summary>Whether the type is a <c>[NinoType]</c> collection, its elements written before its members.</summary>
    public bool IsCollection => Collection != null;

    /// <summary>Whether this type's formatter holds the dispatch of its hierarchy (emitted with the registry).</summary>
    public bool IsDispatchRoot => DispatchesSubtypes && Inheritance.DispatchRoot.Length == 0;

    /// <summary>Whether bases in this assembly dispatch to this type directly.</summary>
    public bool IsDispatchTarget =>
        !IsGeneric && TypeRules.IsDispatchTarget(Kind, TrackReferences);

    /// <summary>
    /// Whether the body is compiled on its own (it calls formatters): see <c>BodyEmitter</c>.
    /// </summary>
    public bool OutOfLineBody => Members.Any(static x => x.Raw == null) || IsCollection;

    /// <summary>
    /// Whether the body is small enough to be inlined wherever the formatter is used (at most two members that call
    /// formatters, of at most eight), for a class or struct whose body opens no class body (a struct's is then part
    /// of the loop over an array of it or of its nullable, with the reader or writer in registers: out of line, each
    /// element passed the address of both). A sealed class's whole-payload calls (<see cref="HasTop"/>) then hold the
    /// body too, with a writer or reader the JIT keeps in registers. A subtype writing a base's members
    /// (through its WriteMembers, or itself for a <see cref="InheritanceModel.SharedBase"/>) keeps its body out of line: inlined into a
    /// dispatch of many subtypes, the bodies would use up its inlining budget.
    /// </summary>
    public bool InlineBody => !IsGeneric && !TrackReferences && !RawStruct && !Depth.Nests &&
                              Kind != FormatterKind.Polymorphic && Format == NinoFormat.Positional &&
                              Inheritance.BaseFormatter.Length == 0 && !Inheritance.SharedBase && !IsCollection &&
                              // A holder's body inlined with its struct bodies made the caller's loop too large: writes
                              // ran at 0.56-0.88 of the out-of-line body with a local writer (#296).
                              !Members.Any(static x => x.Raw == null && x.StructBody != StructBodyKind.None) &&
                              TypeRules.SmallInlineBody(Members.Length, Members.Count(static x => x.Raw == null));

    private bool HasOutOfLineStructMember =>
        Members.Any(static x => x.Raw == null && x.StructBody == StructBodyKind.OutOfLine);

    /// <summary>
    /// Whether the formatter has calls for a whole payload (<c>INinoTopFormatter</c>), which the interceptors and the
    /// registry use: sealed classes whose body opens no class body. With no body open around it (these calls create
    /// their reader or writer), such a body is never deferred and counts no depth, so they skip the depth check and call
    /// the body directly (inlined if <see cref="InlineBody"/>, else out of line).
    /// </summary>
    public bool HasTop => TypeRules.HasTop(Kind, IsGeneric, TrackReferences, RawStruct, Depth.Nests);

    /// <summary>
    /// Whether the <c>__Shallow</c> twin has bodies of its own: a member (or the elements of a collection) is
    /// written by a formatter with twins. Otherwise the twin calls the body, which then has no depth to skip.
    /// </summary>
    public bool ShallowBodies => Depth.Shallow && !RawStruct &&
                                 (Collection is { } c && c.ShallowFormatter != c.Formatter ||
                                  Members.Any(static x => x.ShallowFormatter != x.Formatter));

    /// <summary>
    /// Whether a shallow body writes the base class's members itself rather than through its <c>WriteMembers</c>,
    /// whose formatters count the depth: one of them has a twin.
    /// </summary>
    public bool ShallowInlinesBase => Inheritance.BaseFormatter.Length != 0 &&
                                      Members.Take(Inheritance.BaseMemberCount).Any(static x => x.ShallowFormatter != x.Formatter);

    /// <summary>
    /// Whether <c>Serialize</c>/<c>Deserialize</c> choose the <c>__Shallow</c> twin when the depth leaves room for
    /// the whole nesting bound (<c>NinoObject.SerializeSealed</c> with a bound): a sealed class whose body counts the
    /// depth (<see cref="DepthModel.Nests"/>), which the twin then skips with every check inside. A body that does not nest
    /// checks only its own depth, which the twin cannot skip.
    /// </summary>
    public bool BoundedEntry => Depth.Shallow && Kind == FormatterKind.SealedClass && Depth.Nests && !TrackReferences;

    /// <summary>
    /// Whether the body of a class is raw members alone, so of one size (positional, not tracked, not a collection,
    /// calling no callbacks, which <c>WriteRawBody</c> would skip): the
    /// formatter implements <c>INinoRawBodyFormatter</c>, so the type id or presence byte in front of the body is
    /// written into the same reservation (one capacity check instead of two).
    /// </summary>
    public bool RawBody => Kind is FormatterKind.Class or FormatterKind.SealedClass && !RawStruct && Callbacks == null &&
                           Format == NinoFormat.Positional && !TrackReferences && !IsCollection && Members.Length != 0 &&
                           Members.All(static x => x.Raw != null);

    /// <summary>
    /// Whether a body that is not one raw block still takes a number of bytes known before it is written: a sealed
    /// class of fixed size (<see cref="FixedSize"/>), whose members are raw values, dates with an offset, value tuples
    /// and pairs of raw values or structs of fixed size.
    /// </summary>
    public bool FixedBody => FixedSize && Kind == FormatterKind.SealedClass && !RawBody;

    /// <summary>The members the items of <see cref="Flat"/> index: <see cref="Members"/>, with each value tuple the flat
    /// body takes apart replaced by its items.</summary>
    public EquatableArray<MemberModel> FlatMembers => Flat is { Members.Length: > 0 } flat ? flat.Members : Members;

    /// <summary>Whether a polymorphic base writes the body through its flat chain
    /// (<c>FlatEmitter.DispatchChain</c>).</summary>
    public bool FlatDispatchWrite => Flat is { WriteDispatch: true } flat && (flat.Depth != 0 || !Depth.Nests);

    /// <summary>
    /// Whether the runs of a closed generic base write and read the body of a closed type of this definition through its
    /// flat chain (<c>FlatEmitter.DispatchChain</c> and the formatter's <c>__ReadRunItem</c>), as
    /// <see cref="FlatDispatchWrite"/> for a type without parameters.
    /// </summary>
    public bool ClosedDispatchChain => Flat is { ClosedRunItem: true } &&
        TypeRules.IsDispatchTarget(Kind, TrackReferences) && Inheritance.HasNinoBase;

    /// <summary>Whether the raw body can be addressed as one block of fields.</summary>
    public bool RawBodyFields => RawBody && Members.All(static x =>
        !x.IsProperty && (x.Access != MemberAccess.Partial || !x.ConstructionOnly));

    /// <summary>
    /// Whether the type's runs take the item loops: every type with a chain (<see cref="Flat"/>), of the raw bodies
    /// only a sealed class's of fields, whose chain is its blocks. The others write and read a run value by value.
    /// </summary>
    public bool HasFlatHooks => Flat is { NestOnly: false } ||
                                Flat != null && Kind == FormatterKind.SealedClass && RawBodyFields;

    /// <summary>
    /// Whether a run of the type is read through its chain too (<c>INinoFormatter.ReadRun</c>). Not a sealed class's of
    /// blocks, values and nullable values alone: its body reads those in field order at one cursor already, and takes
    /// the loop of the other classes (<see cref="CursorBody"/>). Strings and nested bodies save work in the chain.
    /// </summary>
    public bool HasFlatRead => HasFlatHooks && !(Kind == FormatterKind.SealedClass &&
        Flat is { Generic: false, Format: NinoFormat.Positional } flat &&
        flat.Items.Any(static item => item.Kind == FlatItemKind.Slot) &&
        flat.Items.All(static item => item.Kind is not (FlatItemKind.String or FlatItemKind.Utf8 or FlatItemKind.Nested)));

    /// <summary>
    /// Whether every body in a run of a sealed class takes the same number of bytes (its blocks are all of it; a closed
    /// generic type's wherever its runs are flat): the formatter says so with <c>INinoFixedBody</c>.
    /// </summary>
    public bool FixedChain => HasFlatHooks && Kind == FormatterKind.SealedClass &&
                              (Flat!.NestOnly || Flat.HasGenericRawRunBody);

    /// <summary>Whether an exact dispatch can try to prove the whole raw body contiguous.</summary>
    public bool HasDispatchCopyPlan => IsDispatchTarget && RawBodyFields &&
        Members.All(static member => member.Access is MemberAccess.Direct or MemberAccess.Cast &&
            member.Raw is { IsConstant: true, Read: RawRead.Plain });

    /// <summary>
    /// Whether the body can run with a local reader: it opens no class body, has no keyed or reference
    /// tracking state, and has no out-of-line struct member. Struct bodies use this test for their local copy,
    /// classes when selecting top-level, reader (<see cref="LocalReadBody"/>) and writer fast paths.
    /// </summary>
    public bool LocalReader => OutOfLineBody && !Depth.Nests && !Keyed && !TrackReferences && !HasOutOfLineStructMember;

    /// <summary>
    /// Whether the out-of-line write body works on a local copy of the writer, written back at its end, for the
    /// reasons of <see cref="LocalReader"/> (the position, the buffer and its length are otherwise loaded, and the
    /// position stored, for every member). Every member is raw, has an inline struct body, or is written by a
    /// <see cref="FormatterTraits.Flat"/> formatter, which keeps the writer's address from out-of-line calls;
    /// any other member would take its address or need a copy of it around the call, which costs more than the loads
    /// and stores the local saves.
    /// </summary>
    public bool LocalWriter => LocalReader && !IsCollection &&
                               Members.All(static x => x.Raw != null || x.StructBody == StructBodyKind.Inline ||
                                                       (x.Traits & FormatterTraits.Flat) != 0);

    /// <summary>
    /// Whether a class's out-of-line write body (<see cref="LocalWriter"/>) is held by Nino.Core's calls
    /// (<c>NinoOutlined</c>, through <c>INinoOutlinedBody</c>), each with a writer of its own. Not one a flat chain
    /// writes, whose calls are <c>NinoFlat</c>'s, nor a struct's, which the calls would box.
    /// </summary>
    public bool OutlinedBody => LocalWriter && !InlineBody && Flat is not { WriteSingle: true } &&
                                Kind is FormatterKind.Class or FormatterKind.SealedClass;

    /// <summary>
    /// Whether the out-of-line read body works on a local copy of the reader's data and position, its position written
    /// back at its end, for the reasons of <see cref="LocalWriter"/>. A class's body only where nearly every member
    /// can use the copy; a tolerant one starts and ends each member at a frame the reader keeps.
    /// </summary>
    public bool LocalReadBody => Kind == FormatterKind.Struct ? LocalReader : LocalWriter && !Tolerant;

    /// <summary>
    /// Whether a sealed class's body, inlined into the loop over a collection of it, uses only the reader's or
    /// writer's data and position (<c>INinoCursorBody</c>): the loop then keeps them in registers. Not a type whose
    /// runs always take the item loops (<see cref="HasFlatRead"/>), which reach that loop with one value at most.
    /// </summary>
    public bool CursorBody => Kind == FormatterKind.SealedClass && Format == NinoFormat.Positional && !Depth.Nests &&
                              !TrackReferences && !RawStruct && !IsCollection && (InlineBody || !OutOfLineBody) &&
                              (!HasFlatRead || Flat!.Generic) &&
                              Members.All(static x => x.Raw != null || (x.Traits & FormatterTraits.Flat) != 0);

    /// <summary>
    /// Whether the whole-payload read of a new value (<c>INinoTopFormatter.Read</c>) is out of line with its reader
    /// (<c>__ReadTop</c>), for the reasons of <see cref="OutlinedBody"/>'s whole-payload write: the body that
    /// reads a new instance (<c>__ReadBodyInline</c>, or <c>__ReadBodyFreshInline</c> when <see cref="SplitFresh"/>) is
    /// then an inlinable method for the span entry point's reader. Pooled types take new values from the pool first.
    /// </summary>
    public bool ReadTop => HasTop && !InlineBody && LocalReader && !Pooled;

    /// <summary>
    /// Whether an out-of-line body reads a new instance in a method of its own (<c>__ReadBodyFresh</c>, see
    /// <see cref="FreshRead"/>), chosen by the inlined <c>ReadBody</c>: one method holding both copies of the member
    /// reads would keep more values live at once (spilled in loops). Bodies inlined wherever the formatter is used
    /// (<see cref="InlineBody"/>) have the reuse copy only: a second copy there only adds locals for the JIT to keep
    /// apart.
    /// </summary>
    public bool SplitFresh => FreshRead && OutOfLineBody && !InlineBody;

    /// <summary>
    /// The formatter's type parameters, "&lt;T1, T2, __F_T1, __F_T2&gt;": the type's, then the formatter of each
    /// (<see cref="TypeNames.FormatterParameter"/>); "" for non-generic types.
    /// </summary>
    public string TypeParameterList => IsGeneric
        ? "<" + string.Join(", ", TypeParameters.Concat(TypeParameters.Select(TypeNames.FormatterParameter))) + ">"
        : "";

    /// <summary>The type's own type parameters, "&lt;T1, T2&gt;", or "".</summary>
    public string TypeArgumentList => IsGeneric ? "<" + string.Join(", ", TypeParameters) + ">" : "";

    /// <summary>The number of the formatter's type parameters (<see cref="TypeParameterList"/>).</summary>
    public int FormatterArity => 2 * TypeParameters.Length;

    /// <summary>The constraints of the formatter's own type parameters, then of their formatters.</summary>
    public string FormatterConstraints => Constraints + string.Concat(TypeParameters.Select(static p =>
        $" where {TypeNames.FormatterParameter(p)} : struct, {TypeNames.Core}INinoFormatter<{p}>"));

    /// <summary>The formatter as its own code names it: its name with its type parameters.</summary>
    public string Self => SelfOf(FormatterName, TypeParameterList);

    /// <summary>A formatter as its own code names it (<see cref="Self"/>, <see cref="DispatchEntry.Self"/>).</summary>
    public static string SelfOf(string formatterName, string typeParameterList) => formatterName + typeParameterList;
}

/// <summary>How an item of a flat body (<see cref="FlatItem"/>) is written and read by Nino.Core's flat items.</summary>
internal enum FlatItemKind
{
    /// <summary>Consecutive fields whose memory is their bytes (primitives, bools, raw structs without padding: #444),
    /// predicted to lie in the object as on the wire, or one such struct: one copy (NinoBlockAt, its bools checked in
    /// its bytes on read), only where the startup check proves it; else each member its own item.</summary>
    Block,

    /// <summary>One primitive or enum: a field is a block of one (NinoBlockAt), a property's value a NinoRawItem.</summary>
    Value,

    /// <summary>A native integer whose wire width is eight bytes on every runtime.</summary>
    NativeWord,

    /// <summary>A raw struct (NinoStructItem: padding cleared, Untrusted mode's checks) that no block takes: a property,
    /// a struct's or a region's member, or a struct with padding.</summary>
    Struct,

    /// <summary>A bool, checked on read (NinoBoolItem).</summary>
    Bool,

    /// <summary>A type parameter whose closed formatter must write its canonical raw layout.</summary>
    GenericRaw,

    /// <summary>A string in the default encoding (NinoUtf16Item).</summary>
    String,

    /// <summary>A <c>[NinoUtf8]</c> string (NinoUtf8Item).</summary>
    Utf8,

    /// <summary>A raw <c>T?</c> (NinoSlotItem through its UnmanagedNullableFormatter: a presence byte, then the value).</summary>
    Slot,

    /// <summary>
    /// A member whose type is itself flat (<see cref="FlatItem.Nested"/>, non-generic and generated here; a class whose
    /// body is one raw block too, #452): that type's chain as one item at the member (a struct in place; a class
    /// through its element item, its presence byte or type id, then its body).
    /// </summary>
    Nested,
}

/// <summary>An item of a flat body: its kind, the index of its (first) member in TypeModel.FlatMembers, its members (more
/// than one only for a block), and whether it is a property reached through its accessors (NinoPropertyAt: never in a
/// block, never checked at startup).</summary>
/// <param name="Nested">For <see cref="FlatItemKind.Nested"/>, the member type's generated formatter, whose
/// <c>__Flat</c> (and <c>__Fields</c>, the chain of fields, where it has a startup check) has the body as one item
/// (FlatEmitter.NestedItem).</param>
/// <param name="NestedClass">For <see cref="FlatItemKind.Nested"/>, whether the member type is a class.</param>
/// <param name="NestedSealed">For <see cref="FlatItemKind.Nested"/>, the member type's <see cref="FlatModel.Sealed"/>.</param>
/// <param name="NestedChecks">For <see cref="FlatItemKind.Nested"/>, whether the member type's body has a startup check
/// (<see cref="FlatModel.Checks"/>): the chain of blocks nests its blocks, under this body's check, which includes it.</param>
/// <param name="NestedLocals">For <see cref="FlatItemKind.Nested"/>, the member type's <see cref="FlatModel.Locals"/>.</param>
/// <param name="NestedWriteLocals">For <see cref="FlatItemKind.Nested"/>, the member type's
/// <see cref="FlatModel.WriteLocals"/>.</param>
/// <param name="NestedLevels">For <see cref="FlatItemKind.Nested"/>, the member type's <see cref="FlatModel.Levels"/>.</param>
/// <param name="Automatic">For a property, whether its accessors only load and store (INinoProperty.Automatic).</param>
internal sealed record FlatItem(FlatItemKind Kind, int Member, int Count, bool Property = false, string Nested = "",
    bool NestedClass = false, bool NestedSealed = false, bool NestedChecks = false, int NestedLocals = 0,
    int NestedWriteLocals = 0, int NestedLevels = 0, bool Automatic = false)
{
    /// <summary>Whether the member's value is a reference (a string, a nested class): a property's local copy is then
    /// NinoReference, never the class itself as a type argument (code shared over classes, Nino.Core's NinoReference).</summary>
    public bool Reference => Kind is FlatItemKind.String or FlatItemKind.Utf8 || NestedClass;
}

/// <summary>
/// A part of a chain over a flat body (<see cref="FlatRules.Parts"/>): a block of <paramref name="Item"/>'s members
/// (<paramref name="Whole"/>), or the one member <paramref name="Member"/> of it.
/// </summary>
/// <param name="Locals">What its read adds to the locals of the method it is inlined into (<see cref="FlatRules.Calls"/>).</param>
/// <param name="WriteLocals">What its write adds (<see cref="FlatRules.WriteLocals"/>).</param>
/// <param name="Levels">The levels of inlining it takes below its groups, its own node included.</param>
internal readonly record struct FlatPart(FlatItem Item, int Member, bool Whole, int Locals, int WriteLocals, int Levels);

/// <summary>
/// A class body that is flat (FlatRules): its items in wire order. Where an item's fast form depends on what only the
/// running process knows (a block's layout, a struct's memory, Untrusted mode), the formatter has a second chain of
/// one item per member and a startup check read once per call (<see cref="Checks"/>): the fallback.
/// </summary>
/// <param name="ValueType">A struct: its runs only, each element in place, through one chain of one item per member.</param>
/// <param name="Generic">A generic type: its run hooks take the chain only over value-type arguments.</param>
/// <param name="Format">Positional, or a version-tolerant body (the members in a region, NinoRegionItem, each one
/// NinoTolerantItem), or a keyed one (each member NinoKeyItem in the region, NinoEntriesItem): every member
/// its own item.</param>
/// <param name="Depth">The class bodies the members nested in the chain open (<see cref="FlatItemKind.Nested"/>), the
/// element's own not counted: runs that would open one past the inline depth go element by element
/// (NinoItemRuns).</param>
/// <param name="Levels">The levels of inlining the chain takes, its deepest item's (its groups and its node in the tree
/// of the chain, FlatRules.Tree, a wrapper each, a nested body's own levels): at most <see cref="FlatRules.MaxItems"/>.</param>
/// <param name="Sealed">A sealed class: nested, its presence byte (NinoFlat's Sealed), else its type id (Typed).</param>
/// <param name="NestOnly">A class of raw members alone (<see cref="TypeModel.RawBody"/>, #452): one value is written and
/// read without its chain, which serves other flat bodies that nest it and the runs of a sealed class of fields
/// (<see cref="TypeModel.HasFlatHooks"/>).</param>
/// <param name="Locals">What its chain's read adds to the locals of the method it is inlined into, the parts in methods
/// of their own (<see cref="FlatRules.Calls"/>) counted as calls.</param>
/// <param name="Net10">Compiled for .NET 10 or later, whose JIT takes more of a chain into one method.</param>
/// <param name="StableGetters">The chain reads only ordinary fields and non-virtual auto-getters, including nested items.</param>
/// <param name="ValueTypeArgumentsOnly">Every generic parameter, including a containing type's, requires a value type.</param>
/// <param name="GenericBlock">A positional sealed class whose fields may form one block in a closed instantiation.</param>
/// <param name="WriteLocals">What its chain's write adds, counted as <paramref name="Locals"/>: for a polymorphic base's
/// run loop, which holds the writes of several bodies (DispatchEmitter.CallBodies).</param>
/// <param name="Members">Where the body takes value tuples apart (FlatRules.TakeApart), the members with each such
/// tuple replaced by its items, which <see cref="Items"/> index (<see cref="TypeModel.FlatMembers"/>); else
/// empty.</param>
internal sealed record FlatModel(EquatableArray<FlatItem> Items, bool ValueType = false, bool Generic = false,
    NinoFormat Format = NinoFormat.Positional, int Depth = 0, int Levels = 0, bool Sealed = false, bool NestOnly = false,
    int Locals = 0, bool Net10 = false, bool StableGetters = false, bool ValueTypeArgumentsOnly = false,
    bool GenericBlock = false, int WriteLocals = 0,
    EquatableArray<MemberModel> Members = default)
{
    // A raw field body keeps its blocks and the members beside them. Where no two fields are predicted to adjoin, one
    // block of the whole body serves a runtime that lays them out as declared.
    public EquatableArray<FlatItem> Items { get; } = NestOnly && Items.All(static i => !i.Property && i.Count == 1)
        ? EquatableArray<FlatItem>.Single(new FlatItem(FlatItemKind.Block, 0, Items.Sum(static i => i.Count)))
        : Items;

    /// <summary>
    /// Whether a single write takes the chain. A nested class needs the formatter's dispatch and depth checks,
    /// including deferral past the inline limit. Generic code shared over class arguments would call each accessor.
    /// Only a positional closed body may have getters of its own code: that rule is from when a chain loaded a property
    /// twice, to size it and to write it.
    /// </summary>
    public bool WriteSingle => !ValueType && !NestOnly && Depth == 0 &&
                               (!Generic && Format == NinoFormat.Positional ||
                                StableGetters && (!Generic || ValueTypeArgumentsOnly &&
                                    Items.All(static i => i.Kind != FlatItemKind.GenericRaw)));

    /// <summary>
    /// Whether a polymorphic base's runs write the body through the chain at their cursor, its type id in the same
    /// reservation (<c>NinoFlat.WriteCase</c>; where it nests class bodies, it counts their depth once and leaves a
    /// value the chain does not take to the formatter).
    /// </summary>
    public bool WriteDispatch => Depth == 0 ? WriteSingle
        : !ValueType && !NestOnly && !Generic && Format == NinoFormat.Positional && StableGetters;

    /// <summary>
    /// Whether the chain writes and reads one body in a closed generic base's run. The members that do test the
    /// formatter's <c>HasFlat</c> (value type arguments, raw where the chain writes them), a constant to the JIT.
    /// </summary>
    public bool ClosedRunItem => Generic && Sealed && !ValueType && !NestOnly && Depth == 0 && StableGetters &&
                                 Format == NinoFormat.Positional;

    /// <summary>Whether the body has a fallback chain and a startup check: a block among a positional class's items, or
    /// a nested body that has one.</summary>
    public bool Checks => !ValueType && Format == NinoFormat.Positional &&
                          Items.Any(static i => i.Kind == FlatItemKind.Block || i.NestedChecks);

    /// <summary>Whether both chains write fixed-size bodies when the generic members' formatters are raw.</summary>
    public bool HasGenericRawRunBody => Generic && Sealed && Format == NinoFormat.Positional &&
        Items.Any(static i => i.Kind == FlatItemKind.GenericRaw) &&
        Items.All(static i => i.Kind is FlatItemKind.GenericRaw or FlatItemKind.Block or FlatItemKind.Value
            or FlatItemKind.Struct or FlatItemKind.Bool);

    /// <summary>The class bodies an element of a run opens: its own (a class's) and those nested in its chain.</summary>
    public int RunDepth => (ValueType ? 0 : 1) + Depth;
}

/// <summary>
/// A call of a serialization callback: <c>Owner.Method()</c> when <see cref="Static"/>, else <c>value.Method()</c>,
/// or <c>((Owner)value).Method()</c> when <see cref="Cast"/> (a more derived class hides the name).
/// </summary>
/// <param name="Owner">The class or struct declaring it, as generated code names it (global-qualified).</param>
internal sealed record CallbackCall(string Method, string Owner, bool Static, bool Cast);

/// <summary>
/// The serialization callbacks a formatter calls (<see cref="Callbacks"/>), each in the order of its calls: base
/// classes first; the static <see cref="Deserializing"/> ones before the instance ones.
/// </summary>
internal sealed record CallbackModel(EquatableArray<CallbackCall> Serializing, EquatableArray<CallbackCall> Serialized,
    EquatableArray<CallbackCall> Deserializing, EquatableArray<CallbackCall> Deserialized)
{
    public EquatableArray<CallbackCall> Of(CallbackKind kind) => kind switch
    {
        CallbackKind.Serializing => Serializing,
        CallbackKind.Serialized => Serialized,
        CallbackKind.Deserializing => Deserializing,
        _ => Deserialized,
    };
}

// Id: runtime type id of the closed type (NinoTypeId), the key of lazy registration.
internal sealed record FormatterRegistration(string TypeName, FormatterRef Formatter, int Id);

// A NinoActivator<T> creator: Creator is a lambda ("static () => new global::Ns.Bag()"); Id as above.
internal sealed record FactoryRegistration(string TypeName, string Creator, int Id);

// How a [NinoType]'s formatter is registered (RegistryEmitter.Statements): a non-generic type's by the registry, a
// closed generic one's (ClosedGenerics) by the usages. Id: wire id; NameId: hash of the runtime name (by-type
// lookups), the same unless [NinoFormerName]. Formatter: its generated formatter, or "" when generated by another
// assembly (then registered by reflection). Concrete: a type that has instances (not an interface or abstract
// class), so registered with a handler under its id (NinoTypes); Tracked: trackReferences. Top: its whole-payload
// calls registered (TypeModel.HasTop); Fixed: of fixed size (TypeModel.FixedSize). ClosedDispatch: a recognized generic subtype
// that can use its local generated formatter through the shallow dispatch.
internal sealed record TypeRegistration(string TypeName, string Formatter, int Id, int NameId, bool Concrete,
    bool Tracked, bool Top = false, bool Fixed = false, DispatchEntry? ClosedDispatch = null);

// A top-level NinoSerializer/NinoDeserializer call: the formatter of the type it names (its type argument, or the
// typeof argument of a boxed call or IsSupported) and the creators that formatter needs
// (null when the type is a [NinoType]), and the closed generic [NinoType]s its type names.
internal sealed record UsageRegistration(FormatterRegistration? Formatter, EquatableArray<FactoryRegistration> Factories,
    EquatableArray<TypeRegistration> GenericTypes, EquatableArray<string> LayoutTypes,
    EquatableArray<NestingModel> Nesting, EquatableArray<string> SplitLayouts);

// The formatter of a type that holds itself through collections (FormatterResolver.GeneratedNestingFormatter): the struct
// Name (in NinoGen) counts a level of TypeName and calls Body, which names Name again for the elements.
internal sealed record NestingModel(string Name, string TypeName, string Body, bool SelfList);

// A generated formatter, as the registry lists it. Arity: its number of type parameters (0 if not generic).
// Registration: how the registry registers it (non-generic types only, else null).
internal sealed record RegistryEntry(string FormatterName, int Arity, TypeRegistration? Registration);

// A top-level NinoSerializer/NinoDeserializer call (NinoGenerator.TransformCall): what it registers, and how it is
// intercepted (Roslyn 4.8+ builds, where the project enables interceptors); either may be null.
internal sealed record TopLevelCall(UsageRegistration? Usage, InterceptedCall? Intercepted);

/// <summary>
/// One intercepted top-level call. <see cref="Signature"/> is the interceptor's parameter list and return type,
/// <see cref="Location"/> the arguments of its <c>[InterceptsLocation]</c>; it calls the <c>NinoDirect</c> method
/// <see cref="Method"/> with the type arguments <see cref="TypeName"/> and, unless empty, <see cref="Formatter"/>,
/// and the arguments <see cref="Arguments"/> (<see cref="Call"/>). Calls with the same signature and call share one
/// interceptor. <see cref="Inlinable"/>: the call creates its own reader or writer, so no class body is open around
/// <see cref="Formatter"/>: the call then uses the formatter's whole-payload calls (<see cref="TypeModel.HasTop"/>), and
/// the <c>__Shallow</c> twin of a formatter that has one, or of the element formatters of a built-in collection.
/// </summary>
internal sealed record InterceptedCall(string Signature, string Method, string TypeName, FormatterRef? Formatter,
    string Arguments, string Location, bool Inlinable = false, string Where = "", bool UnmanagedArray = false)
{
    /// <summary>A call of the <c>NinoDirect</c> method <paramref name="method"/> with <paramref name="formatter"/>, and this call's type and arguments.</summary>
    public string CallWith(string method, FormatterRef? formatter) =>
        formatter == null ? $"{method}<{TypeName}>({Arguments})" : formatter.RenderCall(method, TypeName, Arguments);

    /// <summary>The <c>NinoDirect</c> call, without the class name.</summary>
    public string Call => CallWith(Method, Formatter);
}

// A type in the per-assembly subtype dispatch: a base (DispatchesSubtypes: a root, IsBase, or a class below one,
// Middle), a target (IsDispatchTarget), or both. TypeParameterList: a generic base's (TypeModel.TypeParameterList), ""
// otherwise. RawBody: the target's body is one raw block (TypeModel.RawBody), FixedBody: another body of a known size
// (TypeModel.FixedBody); SizedBody: either, written with its type id in one reservation. WriteChain: the class of the
// formatter whose chain writes another body at the loop's cursor (FlatEmitter.DispatchChain), or "". WindowWrite: the
// formatter writes one with a raw sequence into the bytes behind the cursor (__WriteWindow). FlatRuns: a root's
// run loop hands the type's runs to the item loops (NinoFlat.TakesRun): flat and not NestOnly, whose
// cases are one copy with the type id and stay in the loop. CursorRead: how a run reads a body of fixed size
// (BodyEmitter.CursorReadOf), or null; ChainRead: whether it reads another through its flat chain
// (FlatEmitter.ReadsRunItem). RunDepth: the class bodies an item of a run opens that its read does not count.
internal sealed record DispatchEntry(string TypeName, string FormatterName, string TypeParameterList, int TypeId,
    bool IsBase, bool IsTarget, EquatableArray<string> BaseClasses, EquatableArray<string> Interfaces,
    EquatableArray<GenericAncestor> GenericAncestors, bool RawBody, bool Flat, bool Middle, bool FlatRuns,
    bool WindowWrite, bool Sealed,
    int DispatchPrefixSize, bool ClosedGeneric = false, CursorRead? CursorRead = null,
    int BoundedRead = -1, int CopyPlanBytes = 0, bool PrefetchWrite = false,
    bool FixedBody = false, bool ChainRead = false, int RunDepth = 1)
{
    public bool CopyPlan => CopyPlanBytes > 0;

    /// <summary>Whether a dense refill can copy the body into the slot's object (NinoDispatch.ReadMap).</summary>
    public bool CopyRead => CopyPlan && Sealed && CursorRead != null;

    public bool SizedBody => RawBody || FixedBody;

    public string WriteChain { get; init; } = "";

    /// <summary>
    /// A closed generic subtype whose type arguments are all value types: its definition (global name, as the
    /// definition's TypeModel names it), else "". The entry comes with the model of a type that names the base, which
    /// stays as it was when the definition changes, so what the definition's formatter offers a run
    /// (<see cref="TypeModel.ClosedDispatchChain"/>) is joined from its own model (NinoGenerator.RegisterDispatch).
    /// </summary>
    public string ValueDefinition { get; init; } = "";

    /// <summary>Whether <see cref="ValueDefinition"/>'s arguments are all raw values too (TypeFacts.IsRawMember).</summary>
    public bool RawArguments { get; init; }

    /// <summary>The bases whose run loops write the body in a method of its own (DispatchEmitter.CallBodies).</summary>
    public EquatableArray<string> CalledBy { get; init; }

    /// <summary>Set by the emitter: the loop it emits writes the body in a method of its own.</summary>
    public bool Called { get; init; }

    public string CalledWriteName => "__WriteBody_" + ((uint)TypeId).ToString("X8", CultureInfo.InvariantCulture);

    /// <inheritdoc cref="TypeModel.Self"/>
    public string Self => TypeModel.SelfOf(FormatterName, TypeParameterList);

    // The exact value parameter distinguishes the overloads for closed generic cases.
    public string SharedWriteName => ClosedGeneric ? "Write" : "Write_" + Self;
}

// The read of a body of fixed size at a run's cursor (BodyEmitter.EmitCursorRead). Bytes: what the generator knows of
// its size, all of it where IsConstant; the formatter's __ItemSize has the rest. Block: its fields are copied as one
// block where the type's layout was proven (the formatter's __Check.Read).
internal sealed record CursorRead(int Bytes, bool IsConstant, bool Block);

// A closed generic [NinoType] ancestor (global name) and its definition (global name, as the definition's TypeModel
// names it).
internal sealed record GenericAncestor(string Type, string Definition);

// RegisteringReferences: one formatter (open name) of each referenced assembly that registers formatters.
// FormatterMarks: the marks of the type parameters of the formatters the compilation registers (FormatterRules.OwnMarks).
internal sealed record GeneratorOptions(string AssemblyName, bool HasModuleInitializer, bool HasUnityEngine,
    bool HasUnityEditor, EquatableArray<string> RegisteringReferences, EquatableArray<FormatterMarks> FormatterMarks);

// A formatter definition (open name) and its type parameters' marks, one value per position up to the last marked one
// (NinoParameterMarks.Register: 1 [NinoRaw], 2 unmanaged, 4 [NinoCreated]).
internal sealed record FormatterMarks(string Formatter, EquatableArray<int> Marks)
{
    public const int Raw = 1, Unmanaged = 2, Created = 4;
}
