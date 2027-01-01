using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.CodeAnalysis;
using Nino.Generator.Common;

namespace Nino.Generator.Generation;

/// <summary>
/// Everything model builds ask about the symbols of one compilation, memoized and shared by every transform and
/// analyzer action on it: the Nino attribute types (<see cref="Symbols"/>), what generated code can access
/// (<see cref="Visibility"/>), serialized members (<see cref="Members"/>), raw layout (<see cref="Raw"/>), formatters
/// (<see cref="Resolver"/>), delegation and type ids. Symbols belong to their compilation, which is what an instance
/// lives as long as.
/// </summary>
internal sealed class TypeFacts
{
    private static readonly ConditionalWeakTable<Compilation, TypeFacts> Shared = new();

    /// <summary>The facts of the files of a compilation whose preprocessor symbols differ from the first's, by symbols.</summary>
    private static readonly ConditionalWeakTable<Compilation, ConcurrentDictionary<string, TypeFacts>> Others = new();

    private readonly ConcurrentDictionary<ISymbol, bool> _delegatable = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<ISymbol, bool> _fixedSize = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<ISymbol, bool> _blocks = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<ITypeSymbol, int> _typeIds = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<ISymbol, int> _bounds = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<ISymbol, bool> _holdsItself = new(SymbolEqualityComparer.Default);
    private readonly Func<ISymbol, bool> _computeHoldsItself;
    private readonly ConcurrentDictionary<ISymbol, TypeShape?> _shapes = new(SymbolEqualityComparer.Default);
    private ConcurrentDictionary<ITypeSymbol, UsageRegistration?>? _topLevelUsages;
    private readonly Func<ITypeSymbol, UsageRegistration?> _computeTopLevelUsage;
    private readonly Func<ISymbol, TypeShape?> _computeShape;
    [ThreadStatic] private static HashSet<ISymbol>? t_bounding;
    private readonly ConcurrentDictionary<ISymbol, FlatModel?> _flats = new(SymbolEqualityComparer.Default);
    [ThreadStatic] private static HashSet<ISymbol>? t_flattening;
    private readonly Func<ISymbol, bool> _computeDelegatable;
    private readonly Func<ISymbol, bool> _computeFixedSize;
    private readonly Func<ISymbol, bool> _computeBlock;
    private readonly ParseOptions? _options;
    private readonly Compilation _compilation;
    private static readonly ConditionalWeakTable<IAssemblySymbol, INamedTypeSymbol[]> ReferencedGenericDefinitions = new();
    private INamedTypeSymbol[]? _ownGenericDefinitions;
    private HashSet<ISymbol>? _implementedAsInterface;
    private readonly ConcurrentDictionary<IAssemblySymbol, Dictionary<ISymbol, List<(INamedTypeSymbol, INamedTypeSymbol)>>>
        _subtypes = new(SymbolEqualityComparer.Default);
    private readonly string[] _symbols;

    /// <summary>The facts of <paramref name="compilation"/> (whose files share <paramref name="options"/>).</summary>
    public static TypeFacts For(Compilation compilation, ParseOptions? options)
    {
        if (!Shared.TryGetValue(compilation, out var facts))
            facts = Shared.GetValue(compilation, c => new TypeFacts(c, options));
        // A project's files normally share one ParseOptions instance: compare symbols only when they do not.
        if (ReferenceEquals(options, facts._options) || SymbolsOf(options).SequenceEqual(facts._symbols))
            return facts;
        // Files of the same compilation with other preprocessor symbols get facts of their own, shared by every file
        // with the same symbols.
        return Others.GetValue(compilation, static _ => new ConcurrentDictionary<string, TypeFacts>())
            .GetOrAdd(ModelCache.SymbolKey(options), _ => new TypeFacts(compilation, options));
    }

    private static IEnumerable<string> SymbolsOf(ParseOptions? options) =>
        options?.PreprocessorSymbolNames ?? Array.Empty<string>();

    private TypeFacts(Compilation compilation, ParseOptions? options)
    {
        _options = options;
        _compilation = compilation;
        _computeDelegatable = s => ComputeIsDelegatable((INamedTypeSymbol)s);
        _computeFixedSize = s => ComputeIsFixedSize((INamedTypeSymbol)s);
        _computeBlock = s => ComputeIsBlock((INamedTypeSymbol)s);
        _computeHoldsItself = s => ComputeHoldsItself((INamedTypeSymbol)s);
        _computeTopLevelUsage = ComputeTopLevelUsage;
        _computeShape = s => ((INamedTypeSymbol)s).GetNinoTypeOptions() is { } attr
            ? new TypeShape((INamedTypeSymbol)s, attr, this)
            : null;
        _symbols = SymbolsOf(options).ToArray();
        Net8 = _symbols.Contains("NET8_0_OR_GREATER");
        Net9 = Net8 && _symbols.Contains("NET9_0_OR_GREATER");
        Net10 = Net9 && _symbols.Contains("NET10_0_OR_GREATER");
        Unity = _symbols.Contains("UNITY_5_3_OR_NEWER");
        Symbols = new NinoSymbols(compilation);
        Visibility = new Visibility(compilation.Assembly);
        Members = new MemberCache(Symbols);
        WrittenParameters = new WrittenParameters(Members, Symbols, GenericSubtypesOf);
        Raw = new RawRules(Symbols, Members, WrittenParameters);
        Resolver = new FormatterResolver(compilation, this);
    }

    public INamedTypeSymbol ObjectType => _compilation.GetSpecialType(SpecialType.System_Object);

    /// <summary>Registrations for a closed type named by a top-level call, shared by calls to that type.</summary>
    public UsageRegistration? TopLevelUsage(ITypeSymbol type) =>
        LazyInitializer.EnsureInitialized(ref _topLevelUsages,
                static () => new ConcurrentDictionary<ITypeSymbol, UsageRegistration?>(SymbolEqualityComparer.Default))!
            .GetOrAdd(type, _computeTopLevelUsage);

    private UsageRegistration? ComputeTopLevelUsage(ITypeSymbol type)
    {
        if (TypeNames.ContainsTypeParameter(type))
            return null;
        var generics = new List<TypeRegistration>();
        ClosedGenerics.Collect(type, this, generics);
        var layouts = new List<string>();
        LayoutTypes.Collect(type, this, layouts);
        var splits = new List<string>();
        SplitLayouts.Collect(type, this, splits);
        var formatter = Resolver.Resolve(type, false);
        // A raw value is registered where IL2CPP lays out a generic struct in it in two ways: the formatter made at
        // run time would be shared generic code, which takes the other layout (SplitLayouts).
        bool registered = formatter is { Registered: true } && (!Raw.IsRawUnmanaged(type) || splits.Count != 0) &&
                          Visibility.CanName(type);
        // The nesting formatters named by the registration, closed generics or interceptor.
        var nesting = formatter is { } named
            ? Resolver.NestingFormattersNamedIn(generics.Select(static g => g.Formatter).Append(named.Code.ToString()))
            : EquatableArray<NestingModel>.Empty;
        if (!registered && generics.Count == 0 && layouts.Count == 0 && nesting.Length == 0 && splits.Count == 0)
            return null;
        return new UsageRegistration(
            registered ? new FormatterRegistration(TypeNames.Global(type), formatter!.Value.Code, TypeId(type)) : null,
            registered ? formatter!.Value.Factories : EquatableArray<FactoryRegistration>.Empty,
            new EquatableArray<TypeRegistration>(generics.Distinct()),
            LayoutTypes.ToArray(layouts), nesting, LayoutTypes.ToArray(splits));
    }

    /// <summary>
    /// The generic <c>[NinoType]</c> definitions deriving from <paramref name="definition"/>, each with the ancestor
    /// through which it does (its nearest base of that definition, else such an interface), for
    /// <see cref="WrittenParameters"/> and for registration by id (<see cref="ClosedGenerics"/>), so the two agree:
    /// those of this compilation and of every referenced assembly that is the definition's or references it, nested in
    /// generic types too. Indexed by ancestor once per assembly asked, so
    /// each slot costs a lookup, not a pass over every generic definition.
    /// </summary>
    public IReadOnlyList<(INamedTypeSymbol Subtype, INamedTypeSymbol Ancestor)> GenericSubtypesOf(
        INamedTypeSymbol definition) =>
        _subtypes.GetOrAdd(definition.ContainingAssembly, IndexSubtypes).TryGetValue(definition, out var found)
            ? found
            : Array.Empty<(INamedTypeSymbol, INamedTypeSymbol)>();

    private Dictionary<ISymbol, List<(INamedTypeSymbol, INamedTypeSymbol)>> IndexSubtypes(IAssemblySymbol assembly)
    {
        var candidates = new List<INamedTypeSymbol>(GenericDefinitionsIn(_compilation.Assembly));
        if (!SymbolEqualityComparer.Default.Equals(assembly, _compilation.Assembly))
        {
            foreach (var reference in _compilation.SourceModule.ReferencedAssemblySymbols)
            {
                if (SymbolEqualityComparer.Default.Equals(reference, assembly) ||
                    AssemblyReferences.Of(reference).Contains(assembly.Name))
                    candidates.AddRange(GenericDefinitionsIn(reference));
            }
        }

        var index = new Dictionary<ISymbol, List<(INamedTypeSymbol, INamedTypeSymbol)>>(SymbolEqualityComparer.Default);
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var candidate in candidates)
        {
            seen.Clear();
            var ancestors = new List<INamedTypeSymbol>();
            for (var b = candidate.BaseType; b != null; b = b.BaseType)
                ancestors.Add(b);
            ancestors.AddRange(candidate.AllInterfaces);
            foreach (var ancestor in ancestors)
            {
                var of = ancestor.OriginalDefinition;
                if (!ancestor.IsGenericType || !seen.Add(of) || SymbolEqualityComparer.Default.Equals(of, candidate))
                    continue;
                if (!index.TryGetValue(of, out var list))
                    index.Add(of, list = new List<(INamedTypeSymbol, INamedTypeSymbol)>());
                list.Add((candidate, ancestor));
            }
        }

        return index;
    }

    /// <summary>
    /// The generic <c>[NinoType]</c> definitions declared in <paramref name="assembly"/>: memoized for this compilation
    /// for its own assembly, and across compilations (edits) for a referenced one, whose symbol is reused while the
    /// reference does not change (<see cref="AssemblyReferences"/>).
    /// </summary>
    private INamedTypeSymbol[] GenericDefinitionsIn(IAssemblySymbol assembly) =>
        SymbolEqualityComparer.Default.Equals(assembly, _compilation.Assembly)
            ? _ownGenericDefinitions ??= FindGenericDefinitions(assembly)
            : ReferencedGenericDefinitions.GetValue(assembly, FindGenericDefinitions);

    /// <summary>
    /// Whether a class or struct this compilation declares implements the <c>[NinoType]</c> interface member
    /// <paramref name="member"/> with no field or property of its name (explicitly, or by the default implementation),
    /// so that <see cref="MemberCollector"/> collects the interface's member, with its attributes, in its place.
    /// Indexed on first use, over every <c>[NinoType]</c> of the compilation; the analyzer asks only about an interface
    /// member with an attribute that has no effect otherwise (NINO033).
    /// </summary>
    public bool ImplementsAsInterface(ISymbol member) =>
        (_implementedAsInterface ??= FindImplementedAsInterface()).Contains(member.OriginalDefinition);

    private HashSet<ISymbol> FindImplementedAsInterface()
    {
        var found = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var type in AssemblyTypes.Of(_compilation.Assembly, CancellationToken.None))
        {
            if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || !type.IsNinoType())
                continue;
            foreach (var ninoInterface in type.AllInterfaces)
            {
                if (!ninoInterface.IsNinoType())
                    continue;
                foreach (var member in ninoInterface.GetMembers())
                {
                    if (member is IFieldSymbol or IPropertySymbol && !member.IsStatic &&
                        SymbolEqualityComparer.Default.Equals(MemberCollector.FindImplementation(type, member), member))
                        found.Add(member.OriginalDefinition);
                }
            }
        }

        return found;
    }

    private static INamedTypeSymbol[] FindGenericDefinitions(IAssemblySymbol assembly) =>
        AssemblyTypes.Of(assembly, CancellationToken.None).Where(static t => t.IsGenericType && t.IsNinoType())
            .ToArray();

    /// <summary>The Nino attribute types of this compilation.</summary>
    public NinoSymbols Symbols { get; }

    /// <summary>What generated code in this assembly can access.</summary>
    public Visibility Visibility { get; }

    /// <summary>Serialized members of each type (memoized).</summary>
    public MemberCache Members { get; }

    /// <summary>Which type parameters of each generic <c>[NinoType]</c> its formatter writes (memoized).</summary>
    public WrittenParameters WrittenParameters { get; }

    /// <summary>Which values are written as raw bytes (memoized).</summary>
    public RawRules Raw { get; }

    /// <summary>Formatter resolution for this compilation (memoized).</summary>
    public FormatterResolver Resolver { get; }

    /// <summary>
    /// What the <c>[NinoType]</c> <paramref name="type"/> is, as the rules read it (memoized); null for a type that is
    /// not one.
    /// </summary>
    public TypeShape? Shape(INamedTypeSymbol type) => _shapes.GetOrAdd(type, _computeShape);

    public bool IsRawMember(ITypeSymbol type) => Raw.IsRawUnmanaged(type) && RawLayout.IsPortable(type);

    /// <summary><c>[UnsafeAccessor]</c> is available.</summary>
    public bool Net8 { get; }

    /// <summary><c>[UnsafeAccessor]</c> reaches members of generic types (declared in a generic type).</summary>
    public bool Net9 { get; }

    /// <summary>The JIT takes more of a chain into one method (<see cref="FlatRules.Calls"/>).</summary>
    public bool Net10 { get; }

    /// <summary>Compiled in Unity, for Mono and IL2CPP.</summary>
    public bool Unity { get; }

    /// <summary>Runtime type id (hash of the runtime name): many members share a type such as <c>List&lt;int&gt;</c>.</summary>
    public int TypeId(ITypeSymbol type) =>
        _typeIds.GetOrAdd(type, static t => TypeNames.ComputeId(TypeNames.RuntimeName(t)));

    /// <summary>
    /// The ids of a <c>[NinoType]</c>: <c>Id</c>, its wire id (the hash of its <c>[NinoFormerName]</c>, else of its
    /// runtime name), and <c>NameId</c>, the hash of its runtime name, which a by-type lookup computes without
    /// reflection (the same unless the type was renamed).
    /// </summary>
    public (int Id, int NameId) Ids(INamedTypeSymbol type)
    {
        int nameId = TypeId(type);
        return NinoSymbols.Get(type.OriginalDefinition, Symbols.FormerName)?.ConstructorArguments
            .FirstOrDefault().Value is string formerName
            ? (TypeNames.ComputeId(formerName), nameId)
            : (nameId, nameId);
    }

    /// <summary>
    /// Whether a class's formatter emits static <c>WriteMembers</c>/<c>ReadMembers</c> that subtypes can call: a
    /// non-sealed, non-keyed <c>[NinoType]</c> class generated in this assembly whose members are all directly
    /// readable and assignable.
    /// Computed from symbols only, so a subtype's transform reaches the same answer as the base's own.
    /// </summary>
    public bool IsDelegatable(INamedTypeSymbol type)
    {
        // Sealed classes have no subtypes to delegate to them.
        if (type.TypeKind != TypeKind.Class || type.IsStatic || type.IsSealed)
            return false;
        return _delegatable.GetOrAdd(type, _computeDelegatable);
    }

    private bool ComputeIsDelegatable(INamedTypeSymbol type)
    {
        if (!Visibility.IsOwnEligible(type))
            return false;
        var attr = type.GetNinoTypeOptions();
        if (attr == null || attr.Keyed)
            return false;

        foreach (var member in Members.Of(type, attr))
        {
            if (Visibility.IsConstructionOnly(member) || !Visibility.IsDirectlyAccessible(member))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Whether every value of <paramref name="type"/> (every non-null one, for a sealed class) is written in the same
    /// number of bytes, so its formatter implements <c>FixedSize</c> and <c>WriteFixed</c>: a struct that is not raw, or
    /// a non-generic sealed class, generated in this assembly, positional (not version tolerant or keyed), not tracked
    /// and not a collection, without serialization callbacks (<see cref="TypeShape.HasCallbacks"/>), whose members are
    /// all raw values, such structs (non-generic: a closed generic struct's size is known only at run time) or value
    /// tuples and pairs of raw values (<see cref="IsBlockItem"/>), without custom formatters. A generic struct's members
    /// typed by its type parameters (<see cref="IsComposedItem"/>) are items whose size its formatter learns at run time
    /// (<c>NinoBlocks.ItemSize</c>): its <c>FixedSize</c> is -1 where one has none. Computed from symbols only, so a
    /// type that holds it as a member, the type itself and the interceptors agree.
    /// </summary>
    public bool IsFixedSize(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Struct ? type.IsGenericType && !type.IsDefinition
            : type.TypeKind != TypeKind.Class || !type.IsSealed || type.IsGenericType)
            return false;
        return _fixedSize.GetOrAdd(type, _computeFixedSize);
    }

    // An exact subtype's body can be fixed even where its public formatter cannot
    // advertise a fixed size for arbitrary derived values.
    public bool HasFixedClassBody(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Class && (!type.IsGenericType || !type.IsDefinition) && ComputeIsFixedSize(type);

    private bool ComputeIsFixedSize(INamedTypeSymbol type)
    {
        if (Shape(type) is not { GeneratedHere: true, Keyed: false, Tolerant: false } shape ||
            shape.Kind == FormatterKind.Union)
            return false;
        bool isStruct = shape.Kind == FormatterKind.Struct;
        if (isStruct ? shape.RawStruct : shape.Tracked || shape.Collection != null)
            return false;
        // Its body calls them, which WriteFixed and the block reads would skip.
        if (shape.HasCallbacks)
            return false;
        var members = Members.Of(type, shape.Options);
        // A struct without members writes nothing.
        if (isStruct && members.Count == 0)
            return false;
        foreach (var member in members)
        {
            if (Symbols.HasCustomFormatter(member) || MemberCollector.MemberType(member) is not { } memberType)
                return false;
            if (Raw.IsRawUnmanaged(memberType) && RawLayout.IsPortable(memberType) || IsBlockItem(memberType) ||
                type.IsGenericType && IsComposedItem(memberType))
                continue;
            // A non-generic struct of fixed size, written by its generated formatter.
            if (memberType is not INamedTypeSymbol { TypeKind: TypeKind.Struct, IsGenericType: false } nested ||
                !IsFixedSize(nested) || Resolver.Resolve(nested, false) is not { Traits: var traits } ||
                (traits & FormatterTraits.Generated) == 0)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Whether a member of a generic struct of <paramref name="type"/> is an item its formatter composes at run time
    /// (<c>NinoBlocks.ItemSize</c>, <c>WriteItem</c>, <c>ReadItem</c>, <c>NinoBlockMap.Item</c>): a type parameter
    /// that may be a value type, or a value type built from type parameters (<c>(T, int)</c>, <c>Box&lt;T&gt;</c>).
    /// Raw where <c>RawFormatter</c>'s layout check says so on that runtime, a block where its formatter has one, else
    /// of no fixed size; no layout is assumed here, and raw members known here stay those
    /// <see cref="RawLayout.IsPortable"/> allows.
    /// </summary>
    private static bool IsComposedItem(ITypeSymbol type) =>
        type is ITypeParameterSymbol { HasReferenceTypeConstraint: false } ||
        type.IsValueType && TypeNames.ContainsTypeParameter(type);

    /// <summary>
    /// Whether <paramref name="type"/> is a checked fixed-width value, or a value tuple or
    /// <c>KeyValuePair</c> whose leaves are such values or portable raw values, written by Nino.Core.
    /// Its block and scalar formatters write the same bytes on every runtime.
    /// </summary>
    public bool IsBlockItem(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named || !named.IsValueType)
            return false;
        if (TypeNames.HasMetadataName(named, "System.DateTimeOffset"))
            return Resolver.Resolve(type, false) is { Code.Name: TypeNames.Core + "DateTimeOffsetFormatter" };
        if (!named.IsGenericType)
            return false;
        var definition = named.OriginalDefinition;
        if (!(TypeNames.IsValueTuple(definition) ||
              TypeNames.HasMetadataName(definition, "System.Collections.Generic.KeyValuePair`2")))
            return false;
        if (Resolver.Resolve(named, false) is not { Traits: var traits } || (traits & FormatterTraits.Core) == 0)
            return false;
        foreach (var item in named.TypeArguments)
        {
            // Bound to a raw formatter: Nino.Core's for an unmanaged value, the generated one of a raw struct.
            if (!IsBlockItem(item) && (!Raw.IsRawUnmanaged(item) || !RawLayout.IsPortable(item) ||
                Resolver.Resolve(item, false) is not { Traits: var itemTraits } ||
                (itemTraits & (FormatterTraits.Raw | FormatterTraits.Generated)) == 0))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Whether the formatter of the <c>[NinoType]</c> struct <paramref name="type"/> implements the block members
    /// (<c>BlockMap</c>, <c>ReadBlock</c>), so collections of it are read and written as blocks (several values at a
    /// time by vector shuffles where its <c>BlockMap</c> allows it): a struct of fixed size (<see cref="IsFixedSize"/>; raw
    /// structs are copied whole already) whose bytes in memory are its members' (every instance field is a member, or
    /// an auto-property's backing field) and whose members generated code reads and assigns directly, after it is
    /// created (no <c>[NinoConstructor]</c>, no read-only or init-only member), each a raw value, a value tuple or pair
    /// of raw values (<see cref="IsBlockItem"/>), another such struct, or in a generic struct an item composed at run
    /// time (<see cref="IsComposedItem"/>, a block there only where every item is). Computed from symbols only, so a
    /// struct that holds it and the struct itself agree.
    /// </summary>
    public bool IsBlock(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Struct || !IsFixedSize(type))
            return false;
        return _blocks.GetOrAdd(type, _computeBlock);
    }

    private bool ComputeIsBlock(INamedTypeSymbol type)
    {
        var shape = Shape(type)!;
        var members = Members.Of(type, shape.Options);
        var known = new HashSet<ISymbol>(members.Select(static m => m.OriginalDefinition), SymbolEqualityComparer.Default);
        // No byte of a value outside its members: reads of a block overwrite all of it.
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsStatic || field.IsConst)
                continue;
            if (MemberCollector.StoredMember(field, m => known.Contains(m.OriginalDefinition)) == null)
                return false;
        }

        // Created as default and assigned member by member, as ReadBody does it in place.
        if (type.InstanceConstructors.Any(c => NinoSymbols.Has(c, Symbols.Constructor)) ||
            type.GetMembers().OfType<IMethodSymbol>().Any(m => m.IsStatic && NinoSymbols.Has(m, Symbols.Constructor)))
            return false;
        foreach (var member in members)
        {
            if (!Visibility.IsDirectlyAccessible(member) || Visibility.IsConstructionOnly(member))
                return false;
            // A property only as an auto-property: its setter stores the value as it is (an interface member's, the
            // type's implementation).
            if (member is IPropertySymbol property &&
                (property.ContainingType.TypeKind == TypeKind.Interface
                    ? type.FindImplementationForInterfaceMember(property)
                    : property) is var implementation &&
                !type.GetMembers().OfType<IFieldSymbol>().Any(f =>
                    SymbolEqualityComparer.Default.Equals(f.AssociatedMember(), implementation)))
                return false;
            var memberType = MemberCollector.MemberType(member)!;
            if (Raw.IsRawUnmanaged(memberType) && RawLayout.IsPortable(memberType) || IsBlockItem(memberType) ||
                type.IsGenericType && IsComposedItem(memberType))
                continue;
            if (memberType is not INamedTypeSymbol nested || !IsBlock(nested))
                return false;
        }

        return true;
    }

    // ----- nesting bound -------------------------------------------------------------------------------------

    /// <summary>A nesting no bound covers (<see cref="DepthBound"/>).</summary>
    public const int Unbounded = int.MaxValue;

    /// <summary>
    /// How deep below the current depth a value of <paramref name="type"/> can check the depth: the largest
    /// <c>k</c> such that writing or reading it may open a class body with <c>depth + k</c> bodies open, where
    /// <c>depth</c> is the count when it starts; -1 when it opens no class body, <see cref="Unbounded"/> when that is
    /// not known at compile time or not below <see cref="NinoWire.InlineDepth"/>. A sealed class checks at 0 and its
    /// members one level below; a struct counts no level; collections, nullables and tuples of Nino.Core are their
    /// elements. Unbounded: recursive types (directly or through other types and collections), classes that are not
    /// sealed or interfaces (a subtype may come from anywhere), generic types, types generated elsewhere, custom
    /// formatters, other libraries' formatters and <c>object</c>. When <c>depth + k</c> stays below
    /// <see cref="NinoWire.InlineDepth"/>, no body inside is deferred and the count is seen by nothing: the shallow
    /// twins (<see cref="HasShallow"/>) skip it. Computed from symbols only, so a type, the types holding it and the
    /// interceptors agree.
    /// </summary>
    public int DepthBound(ITypeSymbol type, bool utf8)
    {
        if (Resolver.Resolve(type, utf8) is not { } resolved)
            return Unbounded;
        if (!resolved.OpensBodies)
            return -1;
        if (resolved.Body != null)
            return TypeBound(resolved.Body);
        if (resolved.Elements.IsDefault)
            return Unbounded;
        // A collection reached again through its own elements (class Tree : List<Tree>) is recursive.
        var computing = t_bounding ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        if (!computing.Add(type))
            return Unbounded;
        try
        {
            int bound = -1;
            foreach (var element in resolved.Elements)
                bound = Math.Max(bound, DepthBound(element, utf8));
            return bound;
        }
        finally
        {
            computing.Remove(type);
        }
    }

    /// <summary>
    /// The flat body (<see cref="FlatRules"/>) of a non-generic <c>[NinoType]</c> generated here, for a member of another
    /// flat body that nests it; null where it has none, or where it is reached again while its own is decided (a type
    /// holding itself, never flat). Its model is built once per compilation for this (<see cref="ModelBuilder"/>), and
    /// every body decided is kept (<see cref="Flattened"/>).
    /// </summary>
    public FlatModel? Flat(INamedTypeSymbol type)
    {
        type = type.OriginalDefinition;
        if (_flats.TryGetValue(type, out var flat))
            return flat;
        if (Shape(type) is not { GeneratedHere: true, Generic: false } || t_flattening?.Contains(type) == true)
            return null;
        ModelBuilder.Build(type, this, System.Threading.CancellationToken.None);
        return _flats.TryGetValue(type, out flat) ? flat : null;
    }

    /// <summary>Marks <paramref name="type"/>'s flat body as being decided; false where it already is (it holds
    /// itself).</summary>
    public static bool EnterFlat(INamedTypeSymbol type) =>
        (t_flattening ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(type.OriginalDefinition);

    /// <summary>Ends <see cref="EnterFlat"/>.</summary>
    public static void ExitFlat(INamedTypeSymbol type) => t_flattening!.Remove(type.OriginalDefinition);

    /// <summary>Keeps <paramref name="flat"/>, <paramref name="type"/>'s flat body as decided, for <see cref="Flat"/>.</summary>
    public FlatModel? Flattened(INamedTypeSymbol type, FlatModel? flat)
    {
        _flats.TryAdd(type.OriginalDefinition, flat);
        return flat;
    }

    /// <summary><see cref="DepthBound"/> of a <c>[NinoType]</c> generated here (its body).</summary>
    public int TypeBound(INamedTypeSymbol type)
    {
        if (_bounds.TryGetValue(type, out int bound))
            return bound;
        // A type reached again while its own bound is computed is recursive: unbounded, and so is every type on
        // the way (each reaches itself through it), which is what they compute.
        var computing = t_bounding ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        if (!computing.Add(type))
            return Unbounded;
        try
        {
            bound = ComputeTypeBound(type);
        }
        finally
        {
            computing.Remove(type);
        }

        return _bounds.GetOrAdd(type, bound);
    }

    private int ComputeTypeBound(INamedTypeSymbol type)
    {
        if (Shape(type) is not { GeneratedHere: true, Generic: false } shape)
            return Unbounded;
        bool isStruct = shape.Kind == FormatterKind.Struct;
        if (!isStruct && shape.Kind != FormatterKind.SealedClass)
            return Unbounded;
        if (isStruct && shape.RawStruct)
            return -1;

        int inner = -1;
        if (shape.Collection is { } collection)
        {
            if (!collection.OpensBodies)
                inner = -1;
            else if (collection.Elements.IsDefault)
                return Unbounded;
            else
            {
                foreach (var element in collection.Elements)
                    inner = Math.Max(inner, DepthBound(element, false));
            }
        }

        foreach (var member in Members.Of(type, shape.Options))
        {
            if (Symbols.HasCustomFormatter(member))
                return Unbounded;
            if (MemberCollector.MemberType(member) is not { } memberType)
                continue;
            inner = Math.Max(inner, DepthBound(memberType.WithNullableAnnotation(NullableAnnotation.NotAnnotated),
                Symbols.WritesUtf8(member)));
            if (inner == Unbounded)
                return Unbounded;
        }

        // A struct counts no level; a class body checks at 0 and opens its members' one level below.
        int bound = isStruct ? inner : inner + 1;
        return bound >= NinoWire.InlineDepth ? Unbounded : bound;
    }

    // ----- types that can hold themselves -----------------------------------------------------------------------

    /// <summary>
    /// Whether a value of the struct or union <paramref name="type"/> can hold another of its own type, by any route,
    /// so that its body counts its nesting (<c>EnterStruct</c>, wire-format spec 9.9). nino-gen decides it by the same
    /// rule (<c>CodegenModel.Counted</c>; <c>ModelTests.DotNetCountsTheSameTypes</c> compares the two). It is through
    /// the declared members, elements and cases, a class on the way included, or through an open slot, which code this
    /// compilation does not see can fill with anything, this type too: <c>object</c>, a value behind a type id (an
    /// interface, a class that is not sealed), a type parameter of its own, a type or a formatter of another assembly.
    /// An open slot counts whatever the compilation knows to fill it with: two structs of two assemblies can hold each
    /// other through interfaces of a third, and neither sees the cycle. It also keeps the answer to the declarations the
    /// type reaches, which are what its model is rebuilt for (<see cref="ModelCache"/>), where a subtype added anywhere
    /// is not. What this answers false for nests no deeper than its types do.
    /// </summary>
    public bool HoldsItself(INamedTypeSymbol type)
    {
        type = type.OriginalDefinition;
        // A bounded nesting is one without a cycle or an open slot, and mostly known already.
        return Shape(type) is { RawStruct: false, Kind: FormatterKind.Struct or FormatterKind.Union } &&
               TypeBound(type) == Unbounded && _holdsItself.GetOrAdd(type, _computeHoldsItself);
    }

    private bool ComputeHoldsItself(INamedTypeSymbol type)
    {
        // Definitions, each once, and the arguments of the closed types on the way beside them: a generic type that
        // holds itself with ever longer arguments ends too.
        var entered = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { type };
        var pending = new Stack<(ITypeSymbol Type, bool Utf8)>();
        if (!PushWritten(type, pending))
            return true;
        foreach (var (written, utf8) in pending)
        {
            if (TypeNames.ContainsTypeParameter(written) && Resolver.Resolve(written, utf8) is { OpensBodies: true })
                return true;
        }

        while (pending.Count != 0)
        {
            var (next, utf8) = pending.Pop();
            // A type parameter left here is another definition's, whose arguments are looked at where it is closed.
            if (next is ITypeParameterSymbol || Resolver.Resolve(next, utf8) is not { OpensBodies: true } resolved)
                continue;
            if (resolved.Body is { } body)
            {
                var definition = body.OriginalDefinition;
                if (SymbolEqualityComparer.Default.Equals(definition, type) || TypeRules.HasSubtypes(Shape(definition)!.Kind))
                    return true;
                foreach (var argument in TypeNames.AllTypeArguments(body))
                    pending.Push((argument, false));
                if (entered.Add(definition) && !PushWritten(definition, pending))
                    return true;
            }
            else if (resolved.Elements.IsDefault)
            {
                return true;
            }
            else if (entered.Add(next))
            {
                foreach (var element in resolved.Elements)
                    pending.Push((element, utf8));
            }
        }

        return false;
    }

    /// <summary>
    /// Pushes what the body of the <c>[NinoType]</c> definition <paramref name="type"/> writes: its cases, elements and
    /// members. False when a formatter it does not know writes one of them.
    /// </summary>
    private bool PushWritten(INamedTypeSymbol type, Stack<(ITypeSymbol Type, bool Utf8)> pending)
    {
        var shape = Shape(type)!;
        if (shape.Kind == FormatterKind.Union)
        {
            foreach (var item in UnionCases.Of(type))
                pending.Push((item is IDynamicTypeSymbol ? ObjectType : item, false));
            return true;
        }

        if (shape.Collection is { OpensBodies: true } collection)
        {
            if (collection.Elements.IsDefault)
                return false;
            foreach (var element in collection.Elements)
                pending.Push((element, false));
        }

        foreach (var member in Members.Of(type, shape.Options))
        {
            if (Symbols.HasCustomFormatter(member))
                return false;
            if (MemberCollector.MemberType(member) is { } memberType)
                pending.Push((memberType, Symbols.WritesUtf8(member)));
        }

        return true;
    }

    /// <summary>
    /// Whether the generated formatter of <paramref name="type"/> has a <c>__Shallow</c> twin, for where its
    /// <see cref="DepthBound"/> is known to stay below <see cref="NinoWire.InlineDepth"/>: the same bytes, counting and
    /// checking no depth, its members through the twins of theirs. Sealed classes and structs whose body opens a class
    /// body, not tracked (their own formatter is used there, which is correct anywhere). A sealed class whose body opens
    /// none (<see cref="TypeRules.HasTop"/>) counts no depth: its formatter compares it once.
    /// </summary>
    public bool HasShallow(INamedTypeSymbol type)
    {
        int bound = TypeBound(type);
        if (bound == Unbounded || bound < 0)
            return false;
        // A bound is known only for a non-generic sealed class or struct generated here.
        var shape = Shape(type)!;
        return shape.Kind != FormatterKind.SealedClass || !shape.TrackReferences && !TypeRules.HasTop(shape);
    }

    /// <summary>
    /// <paramref name="formatter"/> (resolved as <paramref name="resolved"/>) with the generated formatters it is
    /// composed of replaced by their shallow twins (<see cref="HasShallow"/>).
    /// </summary>
    public FormatterRef ShallowFormatter(FormatterRef formatter, ResolvedFormatter resolved, bool utf8)
    {
        if (!resolved.OpensBodies)
            return formatter;
        var shallow = new HashSet<string>();
        CollectShallow(resolved, utf8, shallow, 0);
        return formatter.WithTwins(shallow);
    }

    private void CollectShallow(ResolvedFormatter resolved, bool utf8, HashSet<string> shallow, int level)
    {
        if (!resolved.OpensBodies || level > 32)
            return;
        if (resolved.Body is { } body)
        {
            if (HasShallow(body))
                shallow.Add(resolved.Code.Name);
            return;
        }

        if (resolved.Elements.IsDefault)
            return;
        foreach (var element in resolved.Elements)
        {
            if (Resolver.Resolve(element, utf8) is { } inner)
                CollectShallow(inner, utf8, shallow, level + 1);
        }
    }
}
