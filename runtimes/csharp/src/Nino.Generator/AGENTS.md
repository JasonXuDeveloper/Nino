# Nino.Generator: file map

> Read when: reading or changing the source generator, the emitted formatter code, the analyzer, the code fixes or the Roslyn 4.8 / 4.12 builds.

The incremental generator and the analyzer (netstandard2.0, loaded by every Roslyn host and by Unity), packed as
`Nino.Generator` with its other builds and the code fixes (section below). `audit-generator` audits the
pipeline and models, `audit-generated-code` `Generation/Emit`, `audit-analyzer` `Analysis/` and the code fixes.

When you add, rename or delete a file here, update its line (`tools/agents.sh --check` fails on a `.cs` file it does
not find named here).

## Root

```
Nino.Generator.csproj        the Roslyn 4.3 build (the oldest Roslyn Unity has) and the package: packs the 4.8 and
                             4.12 builds and the code fixes into analyzers/dotnet/roslyn<version>/cs
Generator.Build.props        what the three builds share (set NinoRoslynVersion first): ROSLYN4_8 / ROSLYN4_12, the
                             sources the newer builds link, the Nino.Core files compiled in (NINO_GENERATOR)
Roslyn.Build.props           what every Roslyn component shares (generator builds and code fixes): netstandard2.0,
                             analyzer rules, the AnalyzerReleases files
build/Nino.Generator.props   adds NinoGen to InterceptorsNamespaces / InterceptorsPreviewNamespaces in consumers
AnalyzerReleases.Shipped.md  diagnostics of released versions (Roslyn release tracking)
AnalyzerReleases.Unshipped.md  diagnostics added since the last release
Properties/launchSettings.json  debug profile: runs the generator on runtimes/csharp/tests/Nino.UnitTests
```

## Analysis/

```
NinoAnalyzer.cs              the DiagnosticAnalyzer: registration, assembly attributes ([NinoFormatter], the layout
                             baseline), top-level calls (the generator reports nothing); its other parts:
NinoAnalyzer.Formatters.cs     Nino.Core's generic formatters made by hand over Vector<T> (NINO029)
NinoAnalyzer.Types.cs          what ModelBuilder finds for a type, the layout baseline check of it, NINO032, and what
                               the collections of its members hold (CollectionSearch)
NinoAnalyzer.Callbacks.cs      methods marked as serialization callbacks (NINO038-NINO044)
CollectionSearch.cs          what a value's collections are searched for, in one walk down the formatters that write
                             them: a dictionary's view of its values (NINO046), a table whose keys hash one field
                             (NINO048)
HashKeys.cs                  which types hash keys when Nino reads them, and whether with the default comparer (NINO048)
NinoDiagnostics.cs           every NINO0xx descriptor, grouped by id range (also compiled into the code fixes)
NinoSuppressor.cs            suppresses "never used / never assigned / make readonly" on private members Nino serializes
LayoutCheck.cs               the layout baseline of a compilation as the analyzer checks it (NINO034-NINO037): parsed
                             once per text, the section of each type (renamed and moved ones paired), removed types
```

## Common/

```
TextScratch.cs               one bounded character buffer for type names and emitter rewrites
EquatableArray.cs            immutable array with value equality, for incremental caching
NinoNames.cs                 Nino.Core names for syntax-only filters and metadata lookups (also in the code fixes)
NinoTypeHelper.cs            which [NinoType] applies to a type, context-free (also over referenced assemblies);
                             NinoTypeOptions
PoolHooks.cs                 the partial methods a [NinoPooled] class implements (NINO019; also in the code fixes)
LayoutBaseline.cs            the layout baseline's format: LayoutEntry (a NinoTypeLayout split into fields), the TOML
                             subset written, read and updated a section at a time (also in the code fixes and nino-gen)
LayoutRules.cs               the layout baseline's rules: what a change does to old and new readers (NINO034-NINO036),
                             which types a baseline holds, which section a renamed type matches (also in the code
                             fixes and nino-gen)
```

## Generation/ (pipeline and model)

### Generation/Discovery/

```
AssemblyReferences.cs        the assemblies an assembly references (only those referencing Nino.Core matter)
AssemblyTypes.cs             every type an assembly declares, nested ones included (the one namespace walk)
ClosedGenerics.cs            the closed generic [NinoType]s a compilation names, for registration by type id
FunctionPointerFields.cs     the delegate* fields of every struct a compilation sees, registered by the registry: the
                             project's from syntax (aliases: every struct it declares), every reference's from its
                             metadata
InheritedCandidates.cs       types that may inherit [NinoType], found from syntax without binding
NinoSymbols.cs               the Nino.Core types compared against, resolved once per compilation
ProjectFacts.cs              what is read from the whole compilation in one step (enabled, options, referenced NinoTypes)
Visibility.cs                what generated code in one assembly can name, read and assign
UnionCases.cs                C# union declarations and their case constructor types
```

### Generation/Models/

```
Callbacks.cs                 the serialization callbacks: which marked methods a formatter calls (CallbackModel) and
                             why the others are never called (NINO038-NINO044)
ConstructionPlanner.cs       how a type is instantiated when read: reused, a constructor, or a factory
MemberCache.cs               MemberCollector's results memoized per compilation
MemberCollector.cs           the serialized members in wire order, and the findings about their annotations
Model.cs                     the equatable model records (TypeModel, MemberModel, registrations, intercepted calls,
                             dispatch); TypeModel.Need, DispatchesSubtypes, IsDispatchRoot
ModelBuilder.cs              turns a [NinoType] symbol into a TypeModel (reports through a DiagnosticSink): the type,
                             its construction, dispatch and registrations
ModelBuilder.Members.cs      the MemberModel of each serialized member, and whether members start at their defaults
FlatRules.cs                 whether a class's or struct's body is flat (#355) and its items (FlatModel): blocks of
                             primitives, bools and raw structs without padding (#444) the CoreCLR auto layout places as
                             on the wire (NinoLayoutCore.PlacePrimitives, then the structs in declaration order),
                             values, structs, bools, raw T?s (slots) and strings, fields or properties, a value tuple in
                             a field of a positional body as its own items (TakeApart), and flat bodies
                             of other generated types nested as one item each (a raw-only class too, whose own runs
                             take its blocks when it is sealed: FlatModel.NestOnly, TypeModel.HasFlatHooks, #452);
                             positional, version-tolerant and keyed
                             bodies; the chain as a balanced tree of groups (Tree, Fanout); the levels within the
                             JIT's inline depth (MaxItems) and the depth literal of the
                             class bodies an element opens; single writes of eligible classes (FlatModel.WriteSingle),
                             including framed bodies with stable getters and generics constrained to value-type
                             arguments; whether a property's accessors are the compiler's (FlatItem.Automatic); the
                             locals of a run's loop budgeted for the target's JIT (Locals, MaxLocals: over it the
                             heaviest neighbors are written and read by methods of their own, Calls, #456)
PrefetchRules.cs             which classes' top-level arrays and lists prefetch their objects (INinoFormatter.PrefetchBytes):
                             the object's estimated bytes for the cache budget, and which members' objects it prefetches
TypeFacts.cs                 everything model builds ask about one compilation's symbols, memoized and shared (Flat: a
                             member type's flat model, for nesting; cycles end as not flat; HoldsItself: which structs and
                             unions count their nesting)
TypeShape.cs                 TypeShape (what a [NinoType] is: kind, format, tracking, raw, ...) and TypeRules (the rules
                             that decide what its formatter has)
WrittenParameters.cs         which type parameters of a generic [NinoType] its formatter writes (a fixpoint over the
                             definitions, memoized per compilation): what NINO029 and NINO007 search of a closed one
Pattern.cs                   Pattern and PatternKind: what a generic formatter writes of one type argument
```

### Generation/Binding/

```
FormatterRef.cs              a formatter name kept in parts (twins, type parameters), rendered when written
FormatterResolver.cs         the formatter (as C#) for a member type: built-ins, then [NinoFormatter] registrations;
                             the nesting formatters of types that hold themselves (class Tree : List<Tree>)
FormatterRules.cs            the [assembly: NinoFormatter] registrations visible to a compilation, indexed
FormatterTraits.cs           reads Nino.Core's formatter trait declarations and applies their type argument conditions
SymbolTypeSystem.cs          ITypeSymbol for NinoFormatterBinding (the binding shared with the runtime)
TypeNames.cs                 type names as generated code and the runtime spell them, and the ids hashed from them
```

### Generation/Layout/

```
LayoutTypes.cs               unmanaged structs whose layout the runtime measures ([DynamicDependency] for NativeAOT)
RawLayout.cs                 whether a struct's memory is the same on every runtime (the canonical layout); its
                             canonical size, alignment and padding (Canonical, for the flat blocks of #444)
RawLayout.Hash.cs            the one field .NET hashes of a struct that inherits ValueType.GetHashCode (NINO048)
SplitLayouts.cs              generic structs IL2CPP lays out in two ways (Pack; Nino.Core's IsSplitGeneric over symbols):
                             the registry registers their compiled offsets, top-level calls their raw formatters
RawRules.cs                  which values are written as raw bytes, memoized per compilation
WireEncoding.cs              a member's encoding as the published layout shows it ([NinoTypeLayout])
```

### Generation/Pipeline/

```
DiagnosticSink.cs            receives diagnostics while a model is built (the analyzer passes one; the generator none)
EmittedFormatters.cs         emitted SourceTexts reused by model value
Interceptors.cs              interceptors of top-level NinoSerializer / NinoDeserializer calls (Roslyn 4.8+ builds)
ModelCache.cs                reuses TypeModels across compilations while nothing they depend on changed
NinoGenerator.cs             the IIncrementalGenerator: one formatter file per [NinoType], NinoGen.Registry.g.cs,
                             NinoGen.Usages.g.cs, NinoGen.Dispatch.g.cs, NinoGen.Interceptors.g.cs,
                             NinoGen.Nesting.g.cs
NinoGenerator.Syntax.cs      the syntax-only predicates (run on every keystroke): calls that may reach Nino, types
                             that may carry [NinoType]
```

## Generation/Emit/ (generated text)

```
FormatterEmitter.cs          the source file of one type's formatter
BodyEmitter.cs               WriteBody / ReadBody and WriteMembers / ReadMembers: positional, version-tolerant and
                             keyed layouts, __Shallow and fresh bodies; raw structs, fixed-size and block bodies
BodyEmitter.Writes.cs        the member writes: positional, raw blocks, a region opened with its first raw members
BodyEmitter.Reads.cs         the member reads: in place, recreating (constructor arguments), split fresh bodies,
                             through a local reader where every member allows it (TypeModel.LocalReadBody)
BodyEmitter.Keyed.cs         keyed bodies: (key, length, value) writes and the read, each member's written once: in the
                             declared order by one compare each, any other key through a switch that jumps to its member
FlatEmitter.cs               a flat type's formatter members (#355): an accessor struct per item (a field's, or a
                             property's), INinoFlatLayout's members, the chains of items (__Flat, and __Fields with the startup check
                             __Check; a struct's NinoFlatValues), the shared block and proof for raw class bodies,
                             the run hooks (a generic type's over value-type
                             arguments only, with the depth literal; a root's as __WriteFlatRun and __ReadFlatRun, which
                             DispatchEmitter's hooks call) and eligible single writes; a version-tolerant
                             base's unframed WriteMembers stays in BodyEmitter; keyed and version-tolerant chains (a
                             region around them, a key item or a tolerant item per member) and the nested types' items,
                             reached through each chain class's non-generic Nested struct (#451: a node whose type
                             arguments hold a whole nested chain was refused as a "recursive" inline)
RawBlock.cs                  consecutive raw members in one reservation (offsets as expressions)
MemberCode.cs                expressions and statements reading or assigning a member, whatever its accessibility
AccessorEmitter.cs           non-public member access: [UnsafeAccessor] (.NET 8+, generic .NET 9+) or a partial class
DispatchEmitter.cs           a root's subtypes: which of them its code tests for, whose bodies it calls instead of inlining
                             (CallBodies), and every run hook of a root's formatter, flat or not (it alone knows whether
                             subtypes exist)
DispatchEmitter.Writes.cs    the write half: how a base tells its values apart (type tests or a table), its value as an
                             element of Nino.Core's one write loop (__WriteCases), the entry points of a run, a row and one
                             value, and a flat root's choice between its items and its cases
DispatchEmitter.Reads.cs     the read half: the switch on a type id for one value (__ReadSubtype), the cases of a run
                             (__ReadCases), and a generic root's closed reads
UnionEmitter.cs              C# union case dispatch and calls to the selected case's formatter
RegistryEmitter.cs           the assembly registry and the registrations of built-in formatters it uses
LayoutEmitter.cs             the [assembly: NinoTypeLayout] of a type
NestingEmitter.cs            the nesting formatters: a struct per type that holds itself, counting each level
FormatterNames.cs            what a formatter file aliases: the inlining attributes, its generic member formatters
GeneratedCode.cs             the frame every generated file shares (header, NinoGen namespace file-scoped from C# 10),
                             and the short names of its body (aliases)
Signature.cs                 the signatures of the formatter methods generated code implements
CodeWriter.cs                C# source line by line with indentation
```

## The other Roslyn projects (no AGENTS.md of their own)

```
runtimes/csharp/src/Nino.Generator.Roslyn4.8/    csproj only: compiles this directory's sources against Roslyn 4.8 with ROSLYN4_8
                                 (preview [InterceptsLocation(path, line, column)]); packed into roslyn4.8/cs
runtimes/csharp/src/Nino.Generator.Roslyn4.12/   csproj only: the same against Roslyn 4.12 with ROSLYN4_8 and ROSLYN4_12 (stable
                                 [InterceptsLocation(version, data)]); packed into roslyn4.12/cs
runtimes/csharp/src/Nino.Generator.CodeFixes/    NinoCodeFixProvider.cs: the IDE code fixes, a separate assembly because they need
                                 Microsoft.CodeAnalysis.Workspaces, which the compiler and Unity never load; links
                                 NinoDiagnostics.cs, NinoNames.cs, PoolHooks.cs, LayoutBaseline.cs, LayoutRules.cs,
                                 TypeNames.cs and TextScratch.cs (and Nino.Core's NinoHash.cs) from here; packed in every
                                 roslyn<version>/cs folder. NinoLayoutFixes.cs: the layout baseline's fixes
                                 (NINO034-NINO036: accept, Fix All accepting at once, former name, sealed, move to the
                                 end) and the refactoring that creates or rewrites NinoLayouts.cs from the published
                                 layouts
```

## Rules for these files

- One set of sources, three Roslyn builds: anything newer than Roslyn 4.3 goes behind `#if ROSLYN4_8` /
  `ROSLYN4_12`. Unity runs the 4.3 build, without interceptors.
- Diagnostics are reported by the analyzer only; models carry no locations, so an edit that moves code re-emits
  nothing. A new diagnostic goes into `NinoDiagnostics.cs`, `AnalyzerReleases.Unshipped.md` (AnalyzerTests checks
  both agree) and docs/diagnostics.md (its help link).
- The Nino.Core files compiled in (`NinoHash`, `NinoLayoutCore`, `NinoWire`, `NinoFormat`, `NinoFormatterBinding`)
  are the one definition of ids, layouts and formatter binding: change them in Nino.Core, never copy them here.
- Every public overload of `NinoSerializer` / `NinoDeserializer` named `Serialize`, `Deserialize`, `SerializeAsync`
  or `DeserializeAsync` is intercepted as soon as it exists (`Interceptors.Transform` takes the name and the
  parameters as they are): add its `NinoDirect` form with the same parameters, and the `SerializeTop` /
  `DeserializeTop` form `WithTopCall` maps the call to, or the generated interceptors do not compile in every project
  that calls the new overload (the `ReadOnlySequence<byte>` and `Stream` overloads have theirs).
