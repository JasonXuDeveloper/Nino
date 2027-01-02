# Direct calls instead of dispatch (.NET, NativeAOT, IL2CPP, Mono)

Part of the `optimize` skill. The owner's rule is no virtual dispatch on a serialize or deserialize path where a
direct form exists; this file holds how the JIT devirtualizes, the inventory of indirect calls left and why each
stays, and what was measured. Read it when a listing shows `call [rax+0x..]`, `call [r11]` or `call rax`, or when
adding a formatter lookup, a delegate or an interface call to a hot path. Go, Rust and TypeScript:
`optimize-runtimes`, references/dispatch.md.

- Emit sealed subtype tests as `value is X` and cache the exact object header for non-sealed cases under
  `ENABLE_IL2CPP` (#355). In Unity 2021.3/2022.x IL2CPP output, `GetType() == typeof(X)` calls
  `Object_GetType`, `Type_GetTypeFromHandle` and `Type_op_Equality`. The first two look up reflection types
  in a hash map. `IsInstSealed` compares `obj->klass` directly. The first word of a live object holds its
  exact `Il2CppClass*`, which stays valid for the player lifetime. `TypeHandle.Value` represents a different
  pointer. Populate each initially empty slot through the exact type chain and leave unknown subtypes to the
  registry. The Unity Editor does not define `ENABLE_IL2CPP`; the IL2CPP player compilation does.
- Give a closed generic polymorphic base the run loop of a plain base, on writes as on reads, its closed dispatch
  selected once per run (#587), with the cursor in registers across the bodies ("The run loops of a base", below). Local
  Arm64 cycles per 1,000 values before / after: `SerializeGenericIntBase` 7,471 / 2,148, `GenericUnmanagedTupleBase`
  18,870 / 5,160, `GenericSealedClassTupleBase` 24,547 / 7,382, `GenericManagedTupleBase` 25,224 / 8,686. The first
  run-level write (#346) synced the cursor to the `Writer` around every body and lost: llvm-mca znver5 13.7 cycles
  against 9.5 on the hot path, and two runner A/Bs (49754835154, 49794127723) agreed on Zen 5: 9V45
  `SerializeGenericSealedClassTupleBase` 0.77 and `ManagedTupleBase` 0.86, 9V74 `OpenClassTupleBase` 0.72, while the
  Xeon 6975 and N2 gained up to 1.30.
- Keep `typeof(TFormatter) == typeof(X)` tests in shared generic code instead of `static readonly` capability
  flags of a generic class: in `__Canon` instantiations the flag became a runtime lookup
  (`CORINFO_HELP_RUNTIMEHANDLE_METHOD`), and `asm.py compare --filter Polymorphic` found 15 of 647 methods worse
  (`BclDictionaries.TryRead` 2112 to 3220 bytes) until the compares came back (#346). Ask `NinoKind<TFormatter>` for
  them, except in the methods every collection's write inlines (`NinoRuns.Write`, `NinoCollections.WriteSpan`), which
  write them out: the JIT folds a written-out test while it imports the method, a property's only once it has inlined
  it, and the run then stays on the stack (`NinoKind<TFormatter>.Strings` there, Arm64 stack accesses: an array of
  classes 6 to 13, `JaggedInts` 64 to 145, `NestedStringLists` 145 to 288).
- Keep the existing exact-test order and cursor reservations until a different dispatch wins on Nino's own
  timings. In two local Arm64 Quick runs against 03384a01, testing a sole sealed subtype before null moved
  PolymorphicClassArray from 16.08 µs to 16.11–16.19 µs. Its normalized ratio improved because MemoryPack moved
  from 118.79–132.61 µs to 132.30–133.09 µs. A bounded raw run sized for the largest known subtype took
  18.83–19.14 µs, and a `Dictionary<Type, int>` lookup followed by an ordinal switch in large runs took
  40.12–40.31 µs. All three candidates were discarded. The benchmark's inner twenty-case list cycles through
  distinct types, so a last-type cache would miss on adjacent elements in that run.
- Check the generated read-run depth at entry. A successful body restores its entry depth, so the shallow
  loop needs no second test and the deep loop sends each id to the registry. The first attempt at 30e65ac55
  was on par on local Arm64 (92.22–93.79 µs for PolymorphicClassArray versus 93.19–93.58 µs). The #587 split
  moved the nullable polymorphic list from 5.75 to 5.38 µs on local Arm64. Keep body depth and deferred-work
  checks for open hierarchies, and keep the middle slot's assignability check.
- Ask once per run whether every raw case is laid out as on the wire, and test each case only in the other loop (#587).
  A raw body with a hole in its fields (`short; int; short`) has a constant size on the wire, so one length check still
  covers it and its fields are read at constant offsets from the run's cursor. One such case used to send the whole
  run to the loop that moves the reader in memory per field. `__Check.Read` folds only in Tier1. In FullOpts without
  tiering and in NativeAOT it is a static-base helper call, so a test per element costs a call per element:
  `__ReadCases` is told the layouts match and `__ScatteredCases` asks. Local Arm64: 64 commands of random types took
  0.89 of the base, StateSnapshot 0.74 (with the shorter run entry of `jit-collections.md`).
- Keep the signed type-id switch and the current run cases. At a29e8dcf5 on local Arm64, an unsigned switch kept
  `PolymorphicClassArray` at 93.27 µs against 93.30 µs on the base. Routing flat-case type mismatches to the run's
  shared fallback took 101.16 µs against 93.98 µs on its base. LuminPack 2.0.0-rc.3 took 88.42–89.03 µs in those
  alternated probes. Both read checked four-byte ids into sparse switches and allocated 745,624 B per graph.
  On the separate 1,000-element `PolymorphicFooArray`, Nino took about 6.5 µs against LuminPack's 9.6 µs and both
  allocated 76,024 B. The full graph measures subtype dispatch together with a list, dictionary and int set
  per outer element. Both emitter candidates were dropped.
- Read a four-byte raw key and a polymorphic type id from one bounded block when filling checked dictionary
  entries. The generated value formatter opts in through its metadata, so older and custom formatters keep
  their per-pair read. The usual link pass still checks the keys. On local Arm64 at bdcc1ee90, removing
  `PolymorphicClassArray.Map1` reduced the Nino/LuminPack gap by 2.05–3.19 µs across three processes. Removing
  the int set reduced it by 1.13–1.90 µs. With only `Map1` populated, the combined read changed process medians
  from 15.30–15.38 µs to 13.39–13.45 µs, with LuminPack at 12.62–12.83 µs. The allocation was unchanged.
  Directly linking in-range integral hashes into empty buckets gave no repeatable whole-graph gain and was dropped.
- Keep IL2CPP write dispatch out of line and share each concrete subtype or closed union case's writer within the
  generated assembly. Use the existing value-by-value run entry so collections reach the same subtype chain. Bind
  sealed or boxed-value matches directly through an `is` pattern. This keeps the dispatch free of subtype body
  copies and avoids instantiating the cursor and body wrappers for each run case. Have run reads call the same
  out-of-line subtype readers as single-value dispatch so IL2CPP compiles the body once (#519).
- Keep `value.GetType() == typeof(X)` intact in CoreCLR dispatch chains. Never hoist `var t = value.GetType()`
  before the `typeof` comparisons: it breaks the JIT's fold to one method-table comparison. In the .NET 11
  Arm64 union probe's Tier 1 code, the hoisted form called `GetType` and kept two unbox and two class-cast helpers.
  Convert the payload with `Unsafe.Unbox<T>` or `Unsafe.As<T>` under the dominating exact comparison and pass the
  typed value to the write helper. A helper that receives an object still emits its own unbox check when compiled
  separately. Retain the checked cast for cases that can match subtypes. The large union's dictionary still needs
  the runtime type as its key.

- Keep the existing `IBufferWriter<byte>` overload for reference-type writers. A plain
  interface constraint accepts both classes and structs, but a shared reference-type
  instantiation still keeps interface dispatch. The actual raw-int serializer and the
  monomorphic interface probe already guarded and inlined `ArrayBufferWriter<byte>`
  in Tier 1. Both generic class probes still had interface fallback calls on Arm64 and
  in the x64 guest. Four M4 rounds with one concrete class took 2.23–2.41 ns through
  the interface, 2.77–2.90 ns through the generic ref path and 2.72–2.74 ns through
  the generic value path. The mixed receiver probe varied. If a mutable struct writer needs a typed entry, carry it by `ref`
  through the calls that advance it. The probe's constrained struct path inlined both
  methods and allocated zero bytes. Converting the struct to an interface every call
  allocated 32 bytes, while a generic by-value call updated only the copy's position.
  Prototype this at the output boundary: Nino's own writer already bypasses interface
  calls, and external writers receive a scratch copy for general values. Any public
  two-type-parameter overload also needs source generator coverage because interception
  currently requires one type argument.
  Compare a borrowed struct cursor with one existing `Writer` per batch before moving
  the pooled array out of `NinoArrayBufferWriter`. A probe kept the rent and return in a
  separate lease and advanced a struct cursor by reference. Four M4 rounds at 1,024
  raw ints took 0.57–0.60 ns/int with direct Nino owner writes, 0.27–0.30 with one existing
  `Writer` and one flush, 1.03–1.14 with the borrowed array and index, and 0.76–0.87 through
  its constrained interface. The borrowed struct did not beat the existing writer at
  eight or 64 items either. A single int was within local variation. Steady allocations
  were zero for every path, and grow-from-empty and reuse produced the same bytes.
  The pooled lease needs one active borrower because growth replaces its array. The
  useful distinction in this probe is the existing byref cursor and the flush boundary.

- Call a formatter known only at run time through a `static readonly` field read directly, never through
  `field ?? fallback` or a local that merges two sources: Tier1 knows the exact class of an initialized class's
  `static readonly` object and calls (and inlines) its overrides, but a merge loses it, and the JIT then loads the
  field, compares its method table and keeps a virtual call behind the compare. Keep such a field never null (a
  stand-in object whose calls report the error, `NinoMissingFormatter<T>`) instead of checking it. Evidence:
  `NinoTopFormatter<T>.Get` was `Formatter ?? NinoFormatterCache<T>.Instance`; every `CachedFormatter<T>` call (24
  sites in the benchmark, the `ProbeBox<T>` subtypes) was such a guard and virtual call, none after (6d711cb:
  GenericUnmanagedTupleBase deserializes in 0.86-0.94 of the time on EPYC 7763, 9V45, 9V74 and Neoverse-N2, floor
  0.99-1.01); a
  scratch program shows the same for any `static readonly` base-class field read with `??`. Find them with
  `call [rax+0x..]Nino...:Serialize` after a `cmp qword ptr [rdi], <method table>` in a Tier1 listing.
- No virtual dispatch on a serialize or deserialize path where a direct form exists (the owner's rule): formatters are
  structs passed as constrained type arguments, generated code names them directly, collections test their concrete
  types (`List<T>`, `T[]`) before their interfaces, and the one indirect call a polymorphic or user-extensible point
  needs (an unknown subtype through `NinoSubtypeHandler`, a recycler or `[NinoFactory]` delegate, a user collection's
  enumerator) sits behind the generated exact-type checks, out of line. What is left in the Tier1 listings and why is
  the inventory of the 6d711cb round: subtype handlers after the exact-type dispatch (cold), `NinoActivator<T>`
  delegates for user-derived collection types only, BCL internals (`ArrayPool`, string comparers inside `Dictionary`),
  calls through a shared generic's dictionary (`T` a class: `CORINFO_HELP_RUNTIMEHANDLE_METHOD` then `call rax`), and
  the enumerator of a collection declared as an interface whose object is neither a list nor an array. `SortedSet`,
  `LinkedList`, `SortedDictionary`, `SortedList` and `ConcurrentBag` read into null are created by the activator's
  delegate (`Func<T>.Invoke` once per collection; `HashSet`, `Queue`, `Stack`, `List` and `Dictionary` test their type
  and call `new`). Creating them with `new` behind `typeof(TCollection) == typeof(SortedSet<T>)` (`Unsafe.As` back,
  since a cast is a `CORINFO_HELP_CHKCASTANY` call in shared code; 4a7fc8e0) was measured and not landed: the sorted
  and concurrent reads were on par, but 1,000-node `LinkedList<int>` reads, about 8 us of allocation, took 1.023 and
  1.027 times as long on EPYC 7763 in two runs (n=48 each, floors 0.995 and 0.994) and 1.022 and 1.012 on 9V45 (floors
  1.009 and 0.984): .NET A/B runs 41211412057 and 41216990263. The one delegate call per collection is worth less than
  that; try again only with the creation out of the method that reads the elements. Under NativeAOT, IL2CPP and Mono a
  `static readonly` field is a load, not a constant (ILC does not preinitialize `NinoTopFormatter<T>.Formatter`: its
  initializer runs the registry), so the call through it is virtual. The round 104 inventory beyond the JIT's
  (NativeAOT listings of the whole suite, SKILL.md "Reading the listings"; IL2CPP C++ of unity.yml run 40969941689): per value,
  (1) `CachedFormatter<T>` of a `[NinoType]` generated in another assembly: a virtual call on
  NativeAOT, a `VirtualActionInvoker` on IL2CPP, a virtual call on Mono, for each value that neither a kernel moves
  (raw values and blocks, #638) nor a run loop of its formatter takes (#440). Flat and polymorphic values written node
  by node (`NinoNodes`: a linked list, a sorted dictionary) are among those: `WriteNodes` is generic over the walk, so
  `CachedFormatter<T>` does not forward it; hand their rows of 16 (`NinoNodes.WriteRows`) to `WriteRow` instead if such
  a collection ever matters. Before #440 and #638, locally under NativeAOT, 1,000 classes of another assembly as an
  array member serialized in 1.5 times and read in 1.37 times the time of the same class declared in the calling
  assembly, on par under the JIT (local numbers, to choose only), and an array of 32 blocks of another assembly wrote in
  2.7 times the time of an own type's; it writes in the same since. The direct form names the other assembly's
  formatter, which is `internal`. The owner decided to keep it (round 104):
  `InternalsVisibleTo` needs the referenced assembly to name its referencers, so it helps only one author's
  assemblies, never a library; public formatters would add generated types to every user's public API; and nothing
  reaches a type from an assembly loaded at run time (HybridCLR hot updates), which only polymorphism or the registry
  sees. The docs site's build configuration page advises declaring heavily serialized types in the serializing assembly
  instead. `OtherAssemblyTest` times such collections. A collection that holds itself without a `[NinoType]` body
  (`SelfTree : List<SelfTree>`, `Map : Dictionary<string, Map>`) was in this row too and is fixed: the generator writes
  a struct per such type (`NinoGen.Nesting.g.cs`, `FormatterResolver.GeneratedNestingFormatter`: `EnterStruct`, the
  type's formatter, `ExitStruct`),
  and that formatter's elements name the struct, since a named struct can name itself where a type argument cannot.
  `CachedFormatter<T>` was not devirtualized by the JIT there either: `T` is a class, so
  `ListFormatter<__Canon, __Canon, CachedFormatter<__Canon>>` is shared code everywhere, a dictionary call per
  element (`call [r12-2]`), the generic static base helper and a virtual jump, and `RawFormatter.Is` /
  `FixedSize` stayed calls per list; NativeAOT's level went from 826 bytes with four indirect calls to one 309-byte
  method calling itself directly. On runners (.NET A/B run 41253800850, `CollectionsTest.*SelfTree`, 5,461
  lists, head 70fe1544 against its bench base, base-vs-base floors 0.99-1.01, MemoryPack's rows 0.99-1.01 as the null
  control) serialize took 0.35 (EPYC 7763, n=36) to 0.42 (Xeon 8573C) of the time and deserialize 0.52 (Neoverse-N2)
  to 0.58 (EPYC 9V74), the JIT included. (2) Shared generic code where a formatter's type argument holds a class
  (`NinoRuns.ReadEachValue` over `Box<(class, int)>`): the element's `Deserialize` is found in the generic dictionary,
  a fat-pointer call per element on NativeAOT, `call rax` at Tier1, `il2cpp_rgctx_method` on IL2CPP: no direct form.
  (3) Gone (#346): the netstandard builds' block loops called each value through `NinoBlockPlan.Formatter` (a boxed
  `INinoBlockFormatter`), and slots through `NinoSlots.Formatter`; the block and slot members are now members of
  `INinoFormatter<T>` with defaults reporting none, read as queries once per type, so each value is a constrained call
  on the struct on every target. The element and pair loops of polymorphic bases and the flat-body test followed
  (#346 step 2): `WriteElements` and `BodyTraits` are members of `INinoFormatter<T>`, `HasElementLoop`, `HasPairLoop`
  and the pair writes of the non-generic `INinoFormatter` it extends, where the netstandard builds called a boxed
  `INinoElementsFormatter<T>` field per collection and the .NET 8+ builds tested `is INinoElementsFormatter<T>` and
  `is INinoPairsFormatter`. Step 3 moved the rest a formatter's struct type parameter reaches: the prefetch of long
  collections (`PrefetchBytes`, `HasMemberPrefetch`, `PrefetchMembers` on `INinoFormatter`, read by
  `NinoPrefetch.Of<TFormatter>`; `Ahead` had cast `default(TFormatter)` to `INinoPrefetchFormatter` per run) and the
  sized and external top-level writes (`NinoTopWrites<TFormatter>`; the netstandard builds had called a boxed
  `INinoSizedFormatter<T>` / `INinoExternalFormatter<T>` field per top-level call). Those queries, and every
  element-kind decision, are read from one place since #355 PR 1: `NinoKind<TFormatter>` (keyed on the formatter:
  `Traits` from `BodyTraits`, which moved to the non-generic `INinoFormatter`, `IsString`, the loops, prefetch, the
  top-level writes; it absorbed `NinoLoops`, `NinoTopWrites` and `NinoPrefetch.Of`) and `NinoKind<T, TFormatter>`
  (raw, slot, block or per value, with the stride and read policies; it absorbed `NinoSlots`, `NinoElements.Traits`
  and the `Heavy*` classes). Every collection formatter, `NinoElements`, `NinoDictionary`, `NinoCollections`,
  `BclCollections`, `BclDictionaries`, `PriorityQueueFormatter`, `MultiDim` and `ReadOnlySequenceFormatter` read them
  instead of testing `RawFormatter.Is`, a slot stride or `typeof(StringFormatter)` themselves. The composites decide
  nothing of their own since #355 PR 2 (#348): the tuple and `KeyValuePairFormatter` formatters and generated generic
  structs take each item's size from `NinoBlocks.ItemSize`, call its formatter's constrained `WriteFixed` / `ReadBlock`
  (a raw one's too, next bullet) and build their maps with `NinoBlockMap.Item`, and `DateTimeOffset` is a
  block formatter (its `typeof` tests in `NinoKind` and `NinoElements` are gone). #355 PR 3 put every contiguous collection on
  one cursor (`NinoRun`) and one write loop per kind (`NinoRuns`): `WordKey`, `WriteElements` and the pair entry points
  went for `WriteRun`, the set's and the dictionary's entries are one storage element (`NinoEntryFormatter`,
  `NinoMapEntryFormatter`) with the items it moves, and
  `ImmutableArray` writes its array. Left deciding for themselves at that step: the dedicated raw and nullable
  array and list formatters chosen by binding, `PriorityQueueHeap`'s int pair (the storage view), and Nino.Immutable's
  `Slots<T>.Possible` (gone since). What stays is not a
  formatter type parameter: `INinoRawArrayFormatter` (below) and the marker `INinoRawFormatter`, tested as a type. (4) The
  user-extensible points
  above. Per top-level call, not per value: calls the interceptors leave alone (generic methods, another assembly's
  types, Unity's Roslyn 4.3, raw values and arrays of raw elements) read `NinoTopFormatter<T>`, `NinoRaw<T>` and
  `NinoRawArray<T>` as loads, so an array of raw elements is one `INinoRawArrayFormatter` interface call per call
  under NativeAOT, and the dead virtual branches stay in the code; generic `[NinoType]`s use no `CachedFormatter`
  (Unity kernels and IL2CPP).
- **A capability is a member the formatter implements, never a type test repeated at its callers.** What a caller wants
  done to a value it calls for (`default(TFormatter).WriteFixed(in value, ref to)`), and every kind of formatter answers
  in its own body; a caller that asks "is it raw?" first has a copy of the question per direction and per platform, and
  an arm it never takes, which it pays for. `NinoBlocks.WriteItem` and `ReadItem` each had such a four-line test with an
  `#if` in it, and ten callers reached them; the raw formatters' own `WriteFixed` / `ReadBlock` (one line each, the
  generated ones through `NinoBlocks.WriteRaw` / `ReadRaw`) removed both tests (#650; the suite's listings on .NET 11:
  42 calls fewer in 5,155 methods on Arm64, 30 fewer in 5,144 on x64, instructions level; a heap of pairs lost 3 calls
  on Arm64 and 6 on x64; 161 composites on .NET 8: 58 calls and 798 instructions fewer, on .NET 10: 56 and 279). Where
  the question itself is needed (a run moved as memory, a nullable's presence byte with its value), ask
  `RawFormatter.Is` (this runtime's layout is the wire's) or `RawFormatter.IsMarked` (the marker alone), the one place
  of each spelling and of its reason. Only `CachedFormatter<T>` asks at run time what it stands for, once per member.
  - **Merge the arms of one question before adding a real body to one of them.** A kind is no constant while the JIT
    imports a method (`NinoKind.Of` is a property), so each arm's calls are inlined and charged although all but one
    are dead. `NinoScalarCursor`'s block arm had been free for a raw value, as it ended in the interface's throwing
    default; once raw formatters had `ReadBlock` it was a second real read, and the budget of
    `NinoDictionary<Guid, sealed class>.ReadFormattedEntries` ended four calls earlier, in its loop over pairs. Raw and
    block are one arm now, and that loop is as it was. What a caller saves can also go to the wrong place: on Arm64
    the same method now inlines `HashLinks.LinkEntry` for the one entry after an odd count and runs out behind it
    (44 to 56 calls, none in the loop); x64 is level.
  - **Look at the NativeAOT listing when a dead arm gets a real body.** ILC folds tests of types and no field that is
    computed, so an arm behind `FixedSize >= 0` or a kind stays in the code: with a raw write in it instead of the
    throwing default, `Nino.AotTests` grew by 81,000 instructions (1.5 % of the binary), while the JIT's listings were
    level. The cure was in the kernel, for every caller at once: `NinoLayout`'s rare parts are calls there
    (`NinoCompiler.AheadOfTime`, [jit.md](jit.md)).
  - **A new member on a formatter interface gets a default that is right for the formatters that exist**, compiled
    ones too: an assembly with raw structs generated by 4.0.0-rc.10 loads here and registers formatters with the marker
    and not the members, which a composite bound at run time then names. The defaults of `WriteFixed` / `ReadBlock`
    move such a value, and throw for any other formatter (`RawFormatterTests`).
- Split exact BCL collection paths from interface snapshots when a concrete API does the same work. Test the
  runtime type before calling the concrete API so a subclass's interface implementation still runs. A record of
  that for `ConcurrentQueue<T>` (afc6ee93, replaced since: the queue is now written through its enumerator, or by
  `ConcurrentQueueSegments` for fixed-width elements on .NET 10+): the exact fixed-width path in
  `ProducerConsumerFormatter.Serialize` called `ConcurrentQueue<T>.ToArray` directly and kept the other snapshots
  out of line. On local Arm64 FullOpts, the variable-width queue entry and its helper together went from 2,340 to
  1,336 bytes.
- Reuse concurrent queue construction for blocking collection reads. Rent the temporary array for the
  bulk path, and construct empty and single-item queues directly. Renting for a single item made the
  raw case slower and allocated 8 B more. The direct path recovered the local single-int timing and
  saved 32 B. The 1,024-item int case saved 4,080 B and was faster or within noise in each process-per-build
  round. At one item the Arm64 Tier 1 caller and helper totaled 1,216 bytes against 1,200 before, while
  the x64 cross listing had a smaller caller with the work moved into a helper. Check tiering before
  interpreting the reference case: the initial string base listing did not reach Tier 1.
  For two to four items, directly enqueuing individual reads or batching into an inline array saved
  40 B for ints and 72 B for strings. The inline array restored one bulk read, but two-string reads
  still slowed in every local round, and the enqueue path still uses synchronization per element.
  Keep the measured empty and single-item path and the existing bulk constructor for larger reads.
- Clear the full rented reference array on return from concurrent collection construction. Clearing only
  the used prefix left a sentinel from an earlier renter in the unused suffix of the same shared buffer.
  The 65-item ownership probe returned a clean prefix in both builds and a clean suffix only with
  full clearing. The prefix variant had no repeatable throughput gain for string collections at 65,
  513, 1,024 or 4,097 items. Its Arm64 Tier 1 constructor helper grew from 2,616 to 3,792 bytes.
- Refill exact concurrent stacks through `TryPop` and `Push`, and use one `Clear` when no old item needs
  recycling. Bind stacks to their own formatter and leave subclasses on their interface (62d85a1b).
  Adding the stack branch to the shared producer/consumer method changed the queue's inlining budget. The split
  restored its original IL and normalized Arm64 FullOpts listing.
  Local Arm64 Tier 1 used one release store for the clear, with the read and push inlined. Time each collection
  in its own process and verify Tier 1 in the listing before comparing: the first run warmed the old interface
  loop but was still timing instrumented Tier 0 in the new helper. The all-collection constrained-adapter
  prototype grew the code and did not consistently improve the mixed cases.
- Do not inline a generic method that needs a runtime lookup into shared code on a hot path. .NET 8's JIT does not
  inline one there at all, whatever its attribute says, so a helper of a loop is a call per element. Where a class type
  argument only decides a layout, pass `object` for it: every type is then exact and the loop inlines. Pick it in the
  shared method that makes the call, since a helper one level down gained nothing (`HashTables.Link(Dictionary)`,
  `LinkStringMap`: a class lies in an entry as `object` does, and the link never touches the value). Evidence: reads of
  maps holding classes took 18 to 27 % fewer instructions on .NET 8 (`Dictionary<int, class>` of 100: 39,697 to
  31,076), the same on .NET 10 and 11, whose JITs inlined it before. A key cannot be erased this way (its comparer is
  its type's). Give a helper that stays such a call few arguments: `Hash(table, key, mask, set, comparer)` against
  `Hash(key, comparer)` took a `HashSet<class>` of 100 from 46,916 to 47,823. Local Arm64 instruction counts; x64
  unmeasured. Where the helper must stay, its lookup runs before its first statement, so test the common case in front
  of the call: a `Tuple`'s read stores into an empty slot itself and calls `NinoRecycler.Replace` for a value it
  replaces (#348). A helper counts as one as soon as it asks about its type: `typeof(T)`, `NinoUnsafe.IsNull<T>`, a
  static field of a class generic over `T`, a call of another generic method over `T`. Ask in the method the runtime
  compiles (an override, the array's own loop) and hand the answer over (`NinoDirect.Write(…, holdsReferences)`), or
  compare a class with `== null`, which asks nothing. Evidence (#638, M4, .NET 8, instructions): 32 objects of a sealed
  class of fixed size to a foreign writer 1,531 with such a test per object in the inlined write and 887 without (856
  before). The argument also folds where the test inside does not (jit.md, "Put the test that removes a branch"): a
  pair's write 180 with the test inside, 150 with the argument, 211 behind a kind field whose class nothing had used
  yet. Where only a rare branch names a generic method, give that branch a `NoInlining` instance member of
  the class, not generic, whose context is `this`: the lookup is a call too, so every value that lives across it takes a
  saved register in every call, the common ones as well. A virtual member that handed long rows to a generic method grew
  from 48 to 236 bytes and saved four registers more per run, 208 bytes through a static member of the class, 92 through
  an instance one, with the frame and the time it had (#638, .NET 11). Every layer between a generic member and its loop
  is such a call there: the `List<Item>` of an `Ok<List<Item>>` is written through nine (`ListFormatter`,
  `NinoCollections`, `NinoRuns`, `NinoItemRuns`), one item in 356 instructions and 39 cycles against 102 and 11 on .NET
  11, each further one in 64 against 55 (local, Arm64). So a short list in a generic class is where .NET 8 stays behind
  (`RpcCall` write).
- Name no shared loop and no kernel in a virtual member of a class that every registered type instantiates
  (`StructFormatterBase<T, TFormatter>`), not even behind a test the JIT folds; let the collection name them, for the
  element types it is used with. Why: an override is compiled ahead of time for every such type, used or not, and where
  `T` is a class it is shared code that reaches what it names through its generic dictionary, which ILC fills from the
  IL, dead branches included ([jit.md](jit.md), "Tell a shared loop what a formatter's body does"). Evidence (#638, a
  program of 19 types under NativeAOT, Arm64): 6.87 MB before, 12.18 with the loops and the block kernels named there,
  10.10 with the kernels alone, two thirds of it block kernels for classes, which can use none; IL2CPP compiles every
  override as well (over the netstandard2.1 build 5.39 to 6.12 MB). Named by the collection, over `CachedFormatter<T>`,
  they need only what that reports, and the program has 7.02 MB (5.69). Values without a loop of their own keep a
  virtual call each and lose little by it: the shared loop gained only reads of a sealed class with an array (0.77-0.87
  of the time) and wrote five structs with one in 1.2 to 1.4 times the time (local, .NET 11). Compare ILC's maps after
  changing such a class ([SKILL.md](../SKILL.md), "Reading the listings").
- Leave the one indirect call a top-level call makes in shared generic code (T a class, the caller not inlined with T
  exact: `NinoDeserializer.Deserialize<__Canon>`'s `INinoRawArrayFormatter.Read`, `NinoTopFormatter<T>.Formatter`'s
  virtual members): which formatter runs is known only from the generic dictionary there, so every form (an interface,
  a virtual on an abstract class, a `delegate*` in a static field) is an indirect call, once per top-level call and not
  per element, and callers with T exact (interceptors, Tier1 code that inlines the call) read the `static readonly`
  field as its exact type and inline it. A per-element or per-value interface or virtual call where the type is known
  is the one to remove (round 103: kept after review; no form without an indirect call exists).

- Read a capability query a loop over a class element asks into a `static readonly` field of a class generic over the
  formatter alone (`NinoKind<TFormatter>`, whose queries sit on the non-generic `INinoFormatter` for it), never over
  `<T, TFormatter>`, and ask it before any path of the method that returns earlier. `NinoKind<TFormatter>` is that class;
  `NinoKind<T, TFormatter>` is read only behind `IsReferenceOrContainsReferences<T>()`. Why: with `T` a class the loop is
  shared generic code, where a class generic over `T` is a dictionary lookup and a static base helper per collection,
  while the formatter is still its exact struct; and a field the JIT has not seen initialized when Tier1 compiles the
  caller stays a helper call, with the default the formatter lacks (boxed, a call) left in the code beside it.
  Evidence (#346 step 2, `asm.py compare origin/main`): the queries as fields of `<T, TFormatter>` classes listed 29
  methods: every `ArrayFormatter<__Canon, F>` (strings, `[NinoType]` classes) gained the lookup and a call to the
  default `WriteElements`, and `Dictionary<int, string>` members (`SimpleClass`, `TolerantClass`, `AppData.Lookup`, up
  to 30 % more code and 18 more stack accesses) kept `CORINFO_HELP_GET_NONGCSTATIC_BASE`, a box and the default pair
  writes, the pair query sitting after the string pairs' early return so never initialized; with `NinoLoops` asked
  first only the renamed `WriteElements` calls and, in code fully shared over the formatter too (`Box<(class, int)>`),
  one lookup per collection beside the per-element indirect call it already makes. A `typeof` test of the formatter in
  front of such a field is a path that returns earlier too: it answers without the class, so a process that moves only
  that type never initializes it. `NinoKind<TFormatter>.Strings` therefore asks `Traits` as well, where a JIT compiles.
  Evidence (claude/lead-hashes, M4, .NET 11): 4 strings read into an `IReadOnlyCollection<string>`; `CursorItem` and
  `Flat` behind `Strings ||` stayed helper calls and their arm was imported, which took the reader's address (460 to
  1,040 bytes of code); with it 733 to 692 instructions. Look for `GET_NONGCSTATIC_BASE` with a constant class handle
  in the Tier1 code a timed method reaches: in 90 collection cases 73 had none, and all but this one and the `Lookup`
  read ([jit.md](jit.md), "Give a large loop that takes a flag") had it in cold blocks only.
- Write each subtype inline in a generated dispatch (`DispatchEmitter.EmitBase`), nesting ones included; never move
  them into `NoInlining` `__WriteExact<n>` methods to keep the dispatch small. Why: the call per element costs more than
  the repeated depth handling saves. Evidence: a70aab2c outlined nesting subtypes in dispatches of four or more; the
  case's code fell from 1,934 to 958 bytes, yet the runner A/B of the rc.10 review head against main measured
  GenericSealedClassTupleBase serialize at 0.78 to 0.86x on Neoverse-N2 (two jobs, not in the floor) with nothing won
  on x64 beyond the noise; reverted. Keep the dispatch's own size too: it is inlined into collection loops only
  while the JIT's heuristics accept it, so a check added to `__WriteSubtype` itself costs every element a call.
  Evidence: 341560ef asked `NinoObject.IsDeep` once at the top and wrote each subtype without its deep path (the
  deep chain out of line, writer by value); the array loop stopped inlining the dispatch (`NinoElements.Write` 2,489
  to 153 bytes plus a call) and run 43174700489 measured GenericIntBase serialize at 0.84x on EPYC and 0.89x on
  Neoverse-N2, the generic tuple bases 0.87x on x64, though NonGenericBase gained 1.34x; `AggressiveInlining` on it
  kept the loop inline but spilled it and grew PolymorphicClassArray's methods up to 9x. Reverted (02b9a84c).
  Mark `__WriteSubtype` of a closed generic base's `__NinoDispatch<n>` `AggressiveInlining`, and with that the
  depth asked once does pay: without the mark that dispatch sits one inlining level below the base formatter's
  selection and the loop calls it per element (the 0.84x above), while the non-generic dispatch stays inline.
  Evidence: fb34c84d (both loops 1,416 bytes with the dispatch inline, main 2,489; PolymorphicFoo's 20-subtype
  dispatch 4,696 bytes, main 7,567); run 43212065213 against main (6 rounds, 8 x64 jobs and Neoverse-N2): serialize
  GenericIntBase 1.27 to 1.46x and NonGenericBase 1.19 to 1.49x on every CPU, PolymorphicClassArray, FooArray and
  every deserialize on par; GenericSealedClassTupleBase serialize 1.04 to 1.16x except 0.93x on EPYC 9V45 and 9V74,
  CPUs whose floor reaches 0.87 there. Landed in 558b2a59.

- Emit the reservation and exact formatter call directly for a single raw subtype. The cursor refactor
  (3f4a4559d) constructed and returned a cursor even for the single-value path. A direct-reservation helper
  still ran out of inline budget in GenericIntBase (x64 follow-up: calls to `WriteRawWithId` in three callers).
  Keep the cursor reservation in run dispatch. GenericIntBase's write was 0.70–0.78x main in run 47472412804.
- Run small dense hierarchies of non-raw bodies through a local writer. The cursor loop from 826f94353 and
  b654a0238 hands the cursor back and takes it again around every body in those hierarchies. Keep the cursor
  loop for raw/mixed cases and keyed/sparse entries. Check the dense Animal dispatch in Zoos, whose write was
  0.77–0.90x main in run 47472412804.

- Inside a large body whose inlining budget is spent, a list of a polymorphic base calls the dispatch per element
  and the dispatch tail-jumps to the subtype's body (two calls an element; `CharacterSaveData`'s `Bag`). Moving that
  loop into a `NoInlining` helper with the writer by reference (`NinoElements.WriteDispatched`, the dispatch inlined
  there: one call an element) was not landed: the budget it freed went elsewhere and the `ActiveBuff[]` member after
  it then called `WritesOnLocal`, `IsEmpty`, `GetReference` and `Serialize` per element, the whole on par (1.011,
  local Xeon, six alternated rounds). Revisit only with every member's loop out of the outer body.
- Keep the write dispatch a chain of exact type checks through 20 known cases when their bodies cannot share the
  paired int writer. For heterogeneous bodies, a jump table
  through a hash of the type handle (header load, multiply, shift, exact compare, then a `switch`) lost at 20 cases. The
  chain's conditional branches predict well even in a random order of subtypes, while the table's indirect jump
  mispredicts once the case bodies are real, and the chain's compares are not where the time goes. Evidence (#305,
  1,000 values of LuminPack's 20-subtype `IFoo` list, local x64): a standalone probe with tiny bodies showed the table
  at 3.5 µs against 4.7 (fixed order) and 3.8 against 4.9 (random), but the generated dispatch measured 6.4 against 6.9
  in a fixed order and 16.0 against 6.5 in a random one; `Type.GetTypeHandle(value)` instead of the header read is a
  call (random 10 µs even in the probe). Writing only the first subtype (3.9 µs) against only the 19th (6.9) did not
  change with the table, so that difference is the 19th subtype's larger body, not its place in the chain: close the
  gap in the bodies (`WriteRawBody`), not in the dispatch. The read side's switch on ids measured the same way
  (`DispatchEmitter.EmitReadCases`). Nor through a table of delegates, one generated lambda per subtype found by that hash (what injecting a
  virtual method gives LuminPack without making the user's classes partial): 5.0 to 5.7 us for the same list,
  fixed order, since each element pays a delegate call and the writer's cursor goes back to memory across it
  (local x64, after 98518d32). Nor through a virtual method generated into partial classes (LuminPack's form: the base declares it, each
  subtype overrides it with its id and raw body), though the owner would accept requiring `partial` for a gain: on
  the same list, bytes identical, the chain took 4.93 us in a fixed order and 4.84 shuffled, the virtual calls 5.15
  and 6.95 (LuminPack 4.40): the indirect call mispredicts once the order is mixed and the writer leaves registers
  across it (local x64, 13b9a7b3). LuminPack's lead is not its dispatch.
- Map exact types to body ordinals and share the fixed write when cases name the same
  fields on their declaring class. The 65-case benchmark writes one inherited int, so the lookup supplies the
  wire id and every case uses one body. The local Arm64 write beat the registry fallback and a
  `Dictionary<Type, (int, int)>` lookup with the same shared body, in both tiering modes and both input orders.
  The tiered benchmark also beat LuminPack. Lowering the threshold to eight slowed both orders of the existing
  20-case benchmark on Arm64. Verify the crossover on native x64 before changing the threshold.
- Try a bounded search for a collision-free method-table multiplier at map construction. Keep the same exact
  handle comparison and an outlined linear probe for tables that cannot use a collision-free multiplier.
  Take the table and handle-selection policy once per dense run, and join an int payload and id in one native
  store when that is the whole body. Local Arm64 Tiering=0 checks showed the 65-case loop kept the table,
  multiplier, shift and mask in registers and used one load and exact compare for the occupied slot. Grow once
  and retry before falling back to probing. Group any two proved copy plans in a dense write, reserve their
  exact total width once, and send a null, miss or managed body through its existing writer in input order.
  Decide the copy kernel from measured plan widths. A uniform four-byte plan can still pack the id and
  payload in one store, including when the fields come from unrelated declarations. The first general loop
  lost that specialization on Arm64. With the cached uniform plan, the lower observed integrated
  single-word write still took 3.22 ns per element against 1.83 for the inherited-int kernel.
  Four-wide groups and last-size prediction did not reliably help the
  integrated Arm64 runs. Keep scalar lookups: the Haswell AVX2 gather probe took 2.5 ns per element
  against 2.0 for four scalar lookups. The overlapping vector copies are for the payload only.
- Keep the old chain through 64 cases for a plan with over 20 distinct bodies and fewer than two candidate
  copy plans. For contiguous raw bodies, prove every field's position and canonical size on an uninitialized
  instance and encode the verified start and width in the exact-type map. Keep the body ordinal when the
  proof fails. For widths of eight through sixteen bytes, two overlapping words stay within the verified
  field range. The local mixed-fixed run beat the same map with all bodies routed through its switch.
- Use an exact id table for large refills of proved contiguous bodies. Check the slot's exact header and the
  remaining bytes before copying. Hold one stride for a uniform table. Fall back to the generated read for
  misses, layout failures and different existing types. The Arm64 short-run probe kept the cyclic switch
  advantage at two and five types and was near parity at eight and twenty, while the table pulled ahead
  on long random inputs. Keep short predictable refills on the switch.
- Do not allocate new subtype objects by retyping a blank of the same size (tried in #587 and removed): no benchmark
  case gained, since types with a static constructor or an initializer cannot take it, and proving the rest read
  constructor IL and `MethodTable` flags.
  Never allocate an uninitialized layout probe for a type with a finalizer. Even an uninitialized instance
  registers its finalizer, which would run user code after a pure layout probe.
- Switch directly on the sparse type ids in both single-value and run reads, at every hierarchy size. Runner A/B
  48732424952 (efa1ba59 against 16a88e11) rejected the perfect-hash jump table. On 9V45 / 7763 / Xeon / N2, the
  ratios of sparse time to hash time were 1.07 / 0.58 / 1.04 / 0.97 for `PolymorphicFooArray`, 0.75 / 0.56 /
  0.80 / 1.00 for `PolymorphicFooShuffled`, 1.06 / 0.61 / 1.05 / 0.97 for `PolymorphicClass`, and 0.97 /
  0.83 / 1.02 / 0.99 for `PolymorphicClassArray`. Zoos and EventStream were near parity. The shuffled x64
  result matches the earlier 20-subtype probe, where indirect-branch mispredictions made the hash about 45% slower
  in random order and it tied in fixed order. Keep both Foo orders in runner comparisons.
- Reuse the closed generic registration set for an assembly's exact subtype cases. A local generic definition's
  closed formatter uses the same wire id as its registration and the existing body helpers. Keep tracked types,
  shared former-name ids, external formatters and unseen instantiations on the registry path. Capture explicit
  constructions and `typeof` expressions through the existing registration syntax provider. EventStream's three
  `Envelope<TEvent>` types then dispatch directly. In two alternating Arm64 Quick rounds against e8d12dd06, writes
  fell from 12.38–12.53 to 11.08–11.36 µs and reads from 50.44–51.06 to 46.48–47.22 µs. Nino took 1.07x
  LuminPack's write time and 0.89–0.92x its read time.
- Keep the exact-type chain and the shared run loops for writes on the cursor-pairs baseline. In two alternating
  Arm64 probe runs of the benchmark methods, a per-base open-addressed table using `GetType().TypeHandle.Value`
  plus a dense switch took 1.18–1.22x the baseline time for
  FooArray writes and 1.07–1.24x for ClassArray writes. Virtual writes injected into the benchmark's partial Foo
  classes, with an exact-type guard for inherited overrides, took 1.61–1.62x and 1.68–1.80x respectively.
  Emitting the dense write and read loops per large hierarchy gave mixed FooArray write results (0.89–1.07x)
  and slowed ClassArray reads (1.02–1.03x). Touching the next object with `NinoPrefetch.At` in dense cursor runs
  took 1.11x for FooArray writes and 0.98–1.06x for ClassArray writes.
- Keep each non-flat subtype of a generated read switch a direct call (`__ReadExactN`, `NoInlining`, the reader by
  reference); never send them, with the slot-holds-another-type and too-deep cases, through one out-of-line complete
  read that takes the reader by value (`ReadSubtypeOutOfLine` through a constrained `INinoSubtypeDispatch` call).
  Why: the by-value copy, the constrained call and a second switch on the id cost more than keeping the loop's reader
  in registers saves, and the loop it was for did not get faster. Evidence (#305, 31ecdf6a's dispatch, run
  44255510084 against main c2c6920b, 3 rounds, EPYC 7763 and Neoverse-N2): GenericSealedClassTupleBase read
  0.68–0.81x, GenericOpenClassTupleBase 0.73–0.80x, WorkloadTest CardBattleLog 0.74–0.79x, PolymorphicFooArray and
  PolymorphicClass on par (0.96–1.06x); not landed. Measured again after #439 (#305 lead step, local x64, three
  rounds, Tier1, LuminPack 2.0.0-rc.2 in the same processes), neither kept: the registry's fallback taking the reader
  by value and returning it (`reader = NinoSubtypes<T>.ReadOther(id, reader, ref value)`, so no address of it escapes)
  moved every read within noise and gave each `__ReadExactN` a 64-byte frame for the copy; and every `__ReadExactN`
  marked to inline (the non-flat ones too) left GenericSealedClassTupleBase where it was (Lumin/Nino 0.84 against
  0.83) and GenericOpenClassTupleBase within noise (0.91 against 0.93), while FooArray in a random order went 1.09 to
  0.99, NonGenericBase 1.09 to 1.00 and GenericIntBase 1.04 to 0.99. What those two cases cost is shared generic code:
  `ProbeBox<T>` over a tuple holding a class is compiled once for every reference type argument, so the value-type
  read loop (`NinoRuns.ReadEachValue`)
  calls the formatter's `Deserialize` through a runtime lookup (`call rax`) and `__ReadSubtype` picks the closed
  dispatch through the method's generic context per element, before the case's `ReadBody` call (four calls per
  element against one for a non-generic base). Read such a run in the closed instance's own dispatch class instead
  (#441): `INinoFormatter.HasReadRun` / `ReadRun` (non-generic, as `WriteRun`), asked once per collection by
  `NinoRuns.ReadClassElements`; the generic base's formatter selects `__NinoDispatch<n>.__ReadRun` by `typeof` once, and that
  loop, in a non-generic class, reads each id and runs the switch with every case's `NinoObject.ReadExactShallow`
  inline, so a value costs one call, its body's `ReadBody` (since #587 every base's loop is `NinoDispatch.ReadItems`,
  "The run loops of a base" below). Local x64, Tier1, LuminPack 2.0.0-rc.2 in the same
  processes, Nino and LuminPack sampled alternately, base `feat/storage-layer` 1d74935d and head alternated, 8 rounds:
  GenericSealedClassTupleBase read LuminPack/Nino 0.84 to 0.99 (Nino 29.6 to 24.1 us), GenericOpenClassTupleBase 0.82
  to 1.00 (29.3 to 23.7 us), GenericManagedTupleBase 1.07 to 1.20; GenericIntBase (1.03, 1.04), GenericUnmanagedTupleBase
  (0.97, 0.95; value type arguments, whose code was never shared and now take the same loop) and NonGenericBase on par. The same loop
  calling the generated `__ReadSubtype` per value (each non-flat case then a `__ReadExactN` call: two calls a value)
  reached only 0.93 and 0.95 (3 to 6 rounds). A non-generic root takes the same loop (`EmitReadRun`, its own type
  first where it is a class of its own; #305): through Nino.Core's loop each value paid `Deserialize`'s id read and the
  switch apart. Local x64, quiet machine, alternated with LuminPack 2.0.0-rc.2, 3 rounds: PolymorphicClass read 20.1 to
  18.5 us (LuminPack/Nino 0.90 to 0.95), NonGenericBase 17.4 to 16.9 (1.02 to 1.09), PolymorphicFooArray and
  PolymorphicClassArray on par (#305's earlier "about 2 %" for this form, before the switch step). Not done, and why:
  a fresh-storage flag skipping the old slot's load in `ReadExactShallow` (whether the storage is new is not known at
  `NinoRuns.Read`, which reads into reused and resized arrays alike, and on a new slot the load and the null test are
  all that would go: the `GetType` compare never runs; plumbing a flag through every run read buys two instructions a
  value). Measured anyway in #494 (a `FreshStorage` / `ReusedStorage` marker on `NinoDispatch.ReadRun`, the flag from
  `ArrayFormatter` and `ListFormatter`): on par on every runner CPU (run 46375573701, 0.96-1.08), and the flag's local
  in the array and list reads cost each nesting level's Tier0 frame about 100 bytes even behind `NinoKind.ReadRuns`
  (500 levels of `SelfArrays`: 3,000 to 3,114 bytes a level, macOS arm64), so `EveryCollectionKindThrowsPastTheLimit`
  failed on Windows' 2 MB stack; closed unmerged. And one length check per value (the id's check would fold into the body's only by reserving four bytes per
  value left in the reader's end, a Reader change for the same few instructions).
  Give each case the subtype's body and nothing else (`NinoObject.ReadExactShallow` in `__ReadExactN`, each case a
  tail call), the depth checked once before the switch (`NinoObject.IsDeep(ref Reader)`), and leave a body too deep,
  null and an unknown id (after the switch) and a slot holding another subtype (from the case) to the registry
  (`NinoSubtypes<T>.DeserializeOther`, by reference, out of line). Why: each case reading its own replacement, deep
  path and deferral inlined their calls, allocations and temporaries 20 times into whatever inlined the switch.
  Evidence (#355 switch step, `claude/storage-switch`, local x64, asm.py against `feat/storage-layer` 76612719):
  `PolymorphicClassFormatter.ReadBody` lost its "too many locals" failures (Tier1 9 to 0, FullOpts 8 to 0; 6,654 to
  5,181 bytes), `NinoRuns.ReadEach` of PolymorphicFooBase 5,438 to 3,789 bytes and 265 to 148 stack accesses,
  CardAction's 836 to 681, ProbeBase's 2,098 to 1,447; `NinoGen.Dispatch.g.cs` 196.9 to 169.2 KB with the write side's
  deep chain gone (next bullet). Time on par (local probe, 1,000 values, base and head alternated, Tier1 and TC=0,
  fixed, grouped and random order: 0.94-1.04 everywhere, `FooArray`/`FooList` reads 0.94-0.95 at TC=0 in fixed
  order). Two forms measured worse: cases returning whether they read, with the registry once after the switch, lost
  the out-of-line cases' tail call (`__NinoDispatch0.__ReadSubtype` 207 to 331 bytes against 241 now); and the ids
  never need an explicit if-tree: they are 32-bit hashes (the closest two of the benchmark's 22 switches 37.9 million
  apart), so Roslyn finds no dense range to give an IL `switch`, and the JIT, IL2CPP's C++ and Mono get a binary
  search of compares (no indirect jump in any read loop's Tier1 listing). Random order costs that search little:
  FooArray read 18.8 us in a fixed cycle, 19.2 random, 17.3 grouped (Tier1), so no dispatch shape can win more than
  a few percent there.
- Read a run of a generic struct formatter over a class in that formatter's own `ReadRun` (a `Tuple`'s, #348), as #441
  reads a polymorphic base's. Why: in code shared over a class `NinoRuns.ReadLoop<T, TFormatter>` finds the formatter's
  `Deserialize` by a runtime lookup and calls it indirectly for each value; from the formatter's own method the call is
  direct and inlined. Step by `run.Stride`, never by `Unsafe.SizeOf<T>()`: a set's run is its entries. Evidence (local
  Arm64 cycles over main 94bbf9f15, .NET 10 / 11 / 8, 32 `Tuple<int, string>`): an array 0.89 / 0.85 / 0.75, a
  `LinkedList` 0.81 / 0.83 / 0.73, the values of a `ConcurrentDictionary` 0.78 / 0.80 / 0.66. The values of a
  `Dictionary<int, ...>` took 1.02 / 1.22 / 0.94 then, through a call per entry; since #587 the same `ReadRun` reads
  them, each with its key in front (`INinoKeyedRuns`, `NinoKind<TFormatter>.KeyedReadRuns`).
- Make a class that only holds its items (`Tuple`) one more item of the shared run loops (`NinoObjectItem<TItems>`,
  which `NinoObjectPlanEnd` puts in front of the chain): exact item types at places proven at startup (`TupleFields1`
  to `TupleFields7`, classes that mirror the fields, checked against a sample object). Write no loop per arity and
  none generic over the class: code generic over the `Tuple` or its formatter is shared over the class, where each
  item's constrained call stays an indirect call per element, on .NET 11 too. Keep the ends of a plan non-generic, so
  that shared code calls and inlines them directly. Evidence (#587, `Dictionary<int, Tuple<int, string>>` of 1,000,
  local Arm64, instructions per entry of its write): 150 through a call per value, 110 with the value written at a
  cursor through its formatter (which took an array of pairs from 8,397 to 12,259 cycles), 98 as an item of the chain,
  79 with the key's kind asked once (next bullet); 21,084 to 8,562 cycles (LuminPack 12,941). The x64 loop had 357
  instructions, 24 stack accesses and 10 calls and has 144, 8 and 3 (the string's). Loops written out per arity by the
  template wrote in 7,275 cycles but read in 37,258 against 33,405, for 3,000 generated lines and 39.9 KB of IL (all
  of #587's changes now: 25.6 KB): kept for no arity.
- Ask what kind of key a run has once, before the loop, and give each kind its own chain (`NinoKeyedPlanEnd`: four
  bytes, a string, any other memory). Why: as data in the loop the kind took 16 instructions and 4 stack accesses an
  entry, and the key's string encoder beside the items' own used up the JIT's inlining. Evidence (#587, values of
  `Tuple<int, string>`, local Arm64 cycles, the kind as data against one chain per kind): a map of 1,000 written in
  10,222 and 8,562, of one in 56 and 49, an array of 1,000 pairs in 9,806 and 7,821, for 512 bytes of IL. AOT builds
  pay for it: a tuple type whose maps use all three kinds carries 5.0 KB of write loops and 3.8 KB of read loops
  (x64).
- Bind both formatters of a pair in the loop that walks the pairs (`NinoItems.WriteEach`, `ReadMixedItems`), never
  through the entry's or the pair's own formatter: there an entry holding a class is copied (24 bytes) and passed down
  two indirect calls. Evidence (#587, maps of 1,000 with `int` keys, local Arm64): an entry's write went from 150 to
  108 instructions for `Tuple` values, from 88 to 49 and 14.1 to 6.3 cycles for `int[]`, from 80 to 43 and 12.9 to 5.2
  for a fixed-size class; the map's read from 36,829 to 30,774 cycles for `int[]` values, 52,244 to 46,013 for
  `List<int>`, 97,948 to 90,574 for `List<string>`.
- Keep a branch that no caller can take out of a method shared over a class, value tuples and structs that hold a
  reference included (their code is shared too): its test is no JIT-time constant there, and what it guards is
  compiled into every caller. Evidence (#587, x64, `NinoDictionary.WriteEntries` for `<int, (int, string, long)>`):
  1,217 instructions (5,594 bytes) where it called the write of a run of pairs (`NinoItems.TryWriteRun` now), which also
  takes runs with a key of their own in front, 938 (4,316) where it calls `WriteRunLoop`: a map's entries never have
  such a key. The offsets of a pair's items are no constants there either. A test of them in front of the loops, which
  a run never fails (it is there because they are known), compiled every loop behind it: the read of a run of
  `KeyValuePair<int, Base>` had 4,167 bytes with it and has 250 without, the write of a row of
  `KeyValuePair<string, int>` 960 and 269 (`NinoItems.Known`; claude/polymorphic-ahead).
- Move value tuples and pairs that hold a string through that keyed chain too, as a map's values and as its keys. As
  keys the chain is shifted by one item: on the wire the second item of a pair lies in front of the next pair's first,
  so the first item's loop takes it as the key of its run (`WriteShifted` from 8 pairs, `ReadShifted` from 4, runs
  without free entries, no loop of their own). Evidence (#587, 1,000 pairs, local Arm64 cycles; before, after,
  LuminPack): `<int, (int, string)>` write 22,066, 8,100, 11,018, read 45,966, 32,750, 43,714; `<(int, string), int>`
  write 22,339, 8,704, 14,174, read 73,227, 57,674, 67,262. `Tuple<int, string>` keys write in 11,147 instead of
  17,264, `Tuple<int, long>` keys in 3,550 instead of 15,185; their reads take only 5 to 6 % fewer instructions, since
  `Tuple.GetHashCode` boxes each item (about 450 of 600 instructions a pair).
  Do not shift a first item whose loop writes the key by itself (`NinoRun.WriteKey`, `NinoWriteCursor.Key`): lists
  took 97 cycles instead of 84 for 8 pairs, 6,952 instead of 6,124 for 1,000. A hierarchy's loop is the exception for
  keys of 4 or 8 bytes, which cost it one store where any other key is a call (`NinoKind.WordKeyRuns`): a map's 1,000
  `int` values behind such keys in 0.56 of the time, `long`s in 0.62, `MixedPairsPolymorphicKey` 9,562 to 4,519
  (LuminPack 5,988). Strings took 1.2 to 1.5 of the pair loop's cycles there, `Guid`s 1.7.
- Send a tuple or a pair with a polymorphic item through the loops a map's entries have (`NinoItems`: the base's loop
  with the other item as its key, shifted where the base comes first, else `WriteMixed` with both formatters bound),
  never one by one through its own formatter. Evidence (claude/polymorphic-ahead, 1,000 `(Base, X)` each, cycles over
  those of the base's tuple formatter, local M4): with an `int` written in 0.44 (20 types) and 0.52 (44 types), a `long`
  0.42, a `Guid` 0.63, a string 0.77; `int`s read in 0.70 and 0.83, over the objects already there in 0.43, as
  `KeyValuePair` in 0.62 and 0.22. Still one by one: `(string, Base)` and `(long, Base)` reads (the generated read loop
  takes an `int` in front only), tuples of three or more items with a base among them.
- Open no loop for a short run in code shared over a class: every step to it is a look-up and a call there. Ask the
  count first and move the pairs where they stand (`NinoItems.TryWriteRun`: 8 pairs written, 4 read), and keep the call
  of the loop itself in the composite's own method, since a generic method that is inlined looks up what its calls need
  where it is inlined, on the short path too. Evidence (as above, `(Base, int)[]`): one pair 68.2 cycles through the
  steps to the loop, 34.5 in place, 34.1 before; the row's write 687 and 156 instructions. Hand the items' offsets down
  as numbers: a member of a struct nested in the composite's formatter is a look-up and a call through a pointer too.
- Keep two loops that one run-time test chooses between in two methods, and share no inlined helper between them whose
  branch goes the other way. Why: Tier1 lays out as cold code the one that had not run when the profile was taken.
  Evidence (#587, local Arm64): keyed and plain runs of value tuples behind one test in one method took 18 to 46 %
  more cycles at 2 to 3 % more instructions, one of them moved out of line 10 to 20 % more for small arrays, separate
  methods (`NinoItems.WriteFirst` with a key in front, `Write` without) none. Still open: `NinoRun.Skips` is inlined in
  the loops for runs with and without free entries, and a map with freed entries takes 12 % more cycles in a process
  that also writes dense runs, none alone or with `DOTNET_TieredPGO=0`. Time such a case alone, after the other one,
  and without the profile. Compare the listings before the times, and list each build twice: the cycles of equal code
  differed by 28 % over three rounds (`SortedListIntLong` write, 645 and 826) and by 1 % over eight (662 to 669).
- Tried for maps and pairs of tuples and not kept (#587, local Arm64 cycles): a rule for one pair (inside `WriteRun` a
  map of one entry went from 68 to 63, but four `(int, (int, string))` from 55 to 68; in the map itself 64 to 59, but
  eight entries 121 to 137); the items' offsets as data into one loop out of line (3 more instructions an entry); the
  keyed read loop for tuples whose items all have a fixed size (a map of 1,000 `Tuple<int, long>` 21,579 to 26,812).
- Write the deep path of a generated write dispatch through the registry (`NinoSubtypes<T>.SerializeDeep`, the
  writer by reference with a local copy, `NoInlining`), never as a second generated chain (`__WriteSubtypeDeep`): it is cold, and the second
  chain was a copy of every subtype per base. Evidence (#355 switch step): same Tier1 code for every hot method
  (PolymorphicFooBase `WriteRun` 5,021 against 5,017 bytes), time on par. Keep the chain written twice, in
  `__WriteSubtype` and in the run loop: one shared `AggressiveInlining` chain (returning whether it wrote, or ending in
  the registry) stayed a call per element in PolymorphicFooBase's run loop at Tier1 ("too many locals"; `WriteRun`
  2,620 to 1,391 bytes plus the call) and was a root of its own at FullOpts; serialize 1.06-1.15x as long (FooList
  random 1.12-1.15x, PolymorphicClass grouped 1.13-1.17x; local, three rounds). The run loops themselves live in
  Nino.Core (`NinoDispatch.WriteRow` and `WriteEntries`, which hand the shared write loop the base's generated
  `__WriteCases` as its item, and `ReadItems` over `__ReadCases`), called from the generated `WriteRun` and `__ReadRun`:
  the cases inline into the Core loop (PolymorphicFooBase's Tier1 `WriteRun` 3,144 bytes, all 20 cases inline;
  `asm.py compare --filter Polymorphic`: 606 methods, none worse) and `Dispatch.g.cs` lost a sixth (11,516 to 9,598
  lines). Keep the single-value dispatch cursor-free and its read cases `AggressiveInlining`: through the cursor, single
  writes went from 45-49 to 55-57 stack accesses, and the case methods became calls. Never mark `WriteRun` `NoInlining`
  to silence the "too many locals" a body holding the collection reports: callers inline it for small hierarchies
  (ProbeBase, CardAction, Shape, AoiEvent), which then became calls. Nor loop over a run of one subtype inside its case
  (`while (next.GetType() == typeof(Sub))`, arrays and lists only): grouped order wrote no faster (FooArray 1.015x,
  FooList 0.99x, PolymorphicClass 1.03x), random order up to 1.06x, PolymorphicFooBase's `WriteRun` 2,620 to 6,679 bytes
  and 126 to 466 stack accesses: the chain's position costs nothing (#305), so the run saves nothing; a read-side run
  (peek the next id) would save only the switch's predicted compares, which grouped order already predicts. What still
  fails is the FullOpts code of the run loop: PolymorphicFooBase's `WriteRun` runs out of locals (57 inlines given up,
  `Reserve`, `WriteRawBody`, `SameType` left calls for FooL to FooZ; 2x Tier1's time at TC=0) because each raw subtype's
  `WriteRawBody` keeps both sides of its layout test (`__FieldBlock`, `__Check.Write` since #461) and its layout's
  padding checks when the classes were not initialized at JIT time: the fix is in the raw body (#436, #355's seam), not
  in the chain.

- Inline a base's whole compare chain, bodies included, into the loop over its run: a step that stays a call for each
  value loses on large hierarchies. Nino.Core owns the loop over a run (the cursor `NinoRun`, its steps, the in-use
  test, the key's write, the count, the depth checked once, the deep path `NinoRun.WriteEach`) and the generator writes
  the chain it calls (`INinoWriteCases`), selected in one non-generic member per polymorphic base
  (`INinoFormatter.WriteRun` where `HasRunLoop`, read once into `NinoKind<TFormatter>.Runs`;
  `DispatchEmitter.EmitWriteRun`), which every contiguous collection of the base reaches through `NinoRuns`. What lets
  the JIT inline 20 and more bodies there is in "The run loops of a base" (below). Why: the first Core kernel over a
  generated step struct lost, and a Core-generic pair step over a class value is shared code, an indirect call
  (`call rax`) per pair. Evidence (#355's probe, `claude/step-probe`
  1ca26846, `StepProbe`/`StepDictProbe`, run 44379569172, 3 rounds; median time against the per-base generated loop
  then, 1.00, Xeon 6975P-C / Neoverse-N2): Foo20 (20 subtypes) array and list of 1,000, step with the bodies out of
  line 1.48 / 1.80, step with the bodies inline 1.40 / 1.44 (the JIT refused to inline it, #305's limit: RyuJIT sizes
  the budget from the root), per-value `Serialize` 1.38 / 1.47; Foo20 dictionary of 12, 32 and 100 pairs, step
  1.73-1.79 / 1.62-1.65, composed pair step 2.18-2.35 / 1.96-2.13; Small3 (3 subtypes) array and list, step inline
  0.99 / 1.27, dictionary 0.95-1.02 / 0.84-0.85. The listings: the chain inlined into the kernel but each body cost a
  call, the kernel's writer on the stack and its address passed to every body (the cursor back in memory per element).
  The run loop's stride is read from the run once; the key and the in-use test only in the loop of a set's or a
  dictionary's entries (next bullet), and the pieces take them as arguments: through the run (a struct the writer's
  stores may alias) each would be a load per element. A dictionary's key is written by `NinoRun.WriteKey` where its
  memory is its wire form (raw without padding, a block that is its memory) or it is a string (`NinoRuns.KeyOf`); any
  other key goes value by value, since a generic member would trip Unity 2022.3's IL2CPP (#405).
- Keep the writer's cursor and free bytes in two locals in the run loop, as one `NinoWriteCursor` local
  (Nino.Core, #460: taken from the writer once, given back by its pieces around anything else that writes: a key, a
  body that is not one raw block, the registry; the grow out of line where a raw body or a null does not fit), each
  raw subtype's id and block written at the cursor after one check of the free bytes; generate the loop and
  `__WriteSubtype` as calls of its pieces only (`Null`, `Raw`, `Body`, `Other`, `Key`; `__WriteSubtype` takes the
  forms over the writer alone), one text per subtype for both, never the hand-offs, grows and raw writes as emitted
  statements. Why the pieces: one place for the cursor's protocol and any later per-CPU choice (#342), and less text
  (the benchmark project's `NinoGen.Dispatch.g.cs` 243 to 192 KB) at the same machine code: every piece is
  `AggressiveInlining`, the cursor's address reaches no call that is not inlined (the grow takes its values), and
  `ref struct` fields promote at Tier1 and FullOpts alike (#460, `asm.py compare` against `feat/storage-layer`
  79e607a0: every `WriteRun` and `__WriteSubtype` within a few bytes, stack accesses equal; TC=0 PolymorphicFooBase's
  `WriteRun` 56,321 to 52,331 bytes and 1,872 to 1,656 stack accesses; write times on par locally). Smaller IL let the
  JIT inline PolymorphicFooBase's 20-subtype `WriteRun` into `ArrayFormatter.Serialize` and the dictionary's pair run
  (314 to 1,961 bytes), with no change in time measured. The cursor is a `ref struct` with a reference field on
  .NET 8+ and an empty span over the next byte on netstandard2.1 (no reference fields before .NET 7); its constructor
  takes the writer `scoped`, or C# rejects passing the cursor and the writer together (CS8350); and give an array's or a list's run, which has no keys and no free
  entries, a loop without either test, a set's or a dictionary's entries a loop of their own
  (`NinoDispatch.WriteEntries`, `NoInlining`, selected once per run). Why: a writer copied into the loop's local (`target.CopyTo(ref writer)`) stays
  in memory once its address reaches a call (the registry's fallback), so every element stored the cursor and the
  free bytes and loaded them back; and a loop holding the key and the in-use test, even behind one test of a local,
  kept them in two of x64's six callee-saved registers and spilled the count and the value. Evidence (#305 lead step,
  `claude/storage-lead`, LuminPack 2.0.0-rc.2 in the same processes, local x64, base and head alternated three
  rounds, Tier1, Lumin/Nino time): cursor locals with one test of a local for keys and free entries wrote
  PolymorphicFooArray 0.81 to 0.93, PolymorphicClass 0.82 to 0.90, FooArray in a random order 0.88 to 0.96,
  NonGenericBase 0.93 to 1.12 (`WriteRun` of PolymorphicFooBase 5,012 to 2,912 bytes); the separate entries loop then
  1.15, 1.23, 1.17 and 1.21, PolymorphicClassArray 0.83 to 1.01, the dictionary member (`ClassPart.map`, 12 pairs) 1.00
  to 1.04 (`WriteRun` 1,684 bytes, no stack access in the loop but the value's spill around the non-raw bodies).
  Write 4- and 8-byte raw keys that fit at the same cursor as their values. Route a grow and other key shapes
  through one outlined fallback. Separate grow paths and broader inline key writes added 6–9 stack accesses to
  the Arm64 `WriteRun` instances with runtime modes. The shared fallback removed those spills and cut the loop
  of PolymorphicFooBase's keyed values from 4396 to 3216 bytes and 11 to 9 stack accesses against 13992c10.
  The entry of the run is inline and hands a row over as its first element and its count, in registers; the loop is a
  method of its own for every hierarchy (`NinoItemRuns.WriteItems`). Until #587 the loop of up to eight types was
  marked to inline (`MaxInlinedRunLoop`), because collections of one to five values paid the call and the run's copy
  (local x64: StateSnapshot 1.44x and LockstepFrames 1.21x of base's time outlined, 0.77x and 0.53x inline). With the
  parts in registers and the run's count written under the loop's cursor the call no longer shows (M4: StateSnapshot
  1,818 cycles against 1,817 inlined, LockstepFrames 1,726 against 1,755), so one form is left.
- Test a root's own type first in its generated run loop where the root is a class of its own (not abstract), as
  its `Serialize` does (`DispatchEmitter.EmitWriteRun`, `DispatchEntry.IsTarget`). Why: the chain lists only the
  subtypes, so each value of the root's own type fell through to `NinoSubtypes<T>.Serialize`, a registry lookup and a
  virtual call. Evidence (#355 polymorphic step, local x64, base and head alternated three times; 1,000 values of a
  root with four subtypes, most of its own type): array 0.76-0.80, `List` 0.76-0.82, `Dictionary<int, T>` 0.65-0.71
  of the base's time; found by #355's seam prototype (6.4 against 9.1-12.9 us). Give a class below the root no run
  loop of its own: its collections go value by value (its own type inline, then its dispatch, next bullet). A loop per
  middle class with subtypes here (its own type, then its subtypes, the root's registry as fallback) wrote 1,000 values
  1.14-1.22x as long with three subtypes and 1.04-1.06x with twelve; forwarded to the root's loop, 1.10-1.12x. The
  listing: the loop's writer is a local whose address reaches the inlined registry fallback (262 stack accesses
  against the value-by-value loop's 78, which works through the caller's writer by reference and folds a row's
  stride, key and in-use tests). For the small compare chain, a cached last type needs
  a jump table to reach the cached branch, the indirect jump #305 measured mispredicting (16.0 against 6.5 us in a
  random order), and the chain's position costs nothing measurable (#305: the first against the nineteenth subtype
  differed by its body). Against LuminPack in the same local runs, Nino wrote `PolymorphicFooArray` in 4.1-4.6 us
  against 5.1-5.7 and read it in 15.3-17.1 against 20.4-23.2.
- Give a class below a root a dispatch of its own only where its subtypes are at most half of those of the nearest
  base with one (`DispatchEmitter.ForwardTarget`); any other forwards to that base's. Why: the root's chain tests
  every subtype of the hierarchy, and inlined into a middle class's `Serialize` it spent the caller's budget on types
  that cannot be its values (`CustomerEventFormatter.Serialize`, two of `DomainEvent`'s seven: "inline exceeds
  budget", gone with its own two-type chain); a dispatch for every middle class grows with the square of a chain's
  depth. Evidence (#355 polymorphic step, local x64): a dispatch for every middle class made the benchmark project's
  `NinoGen.Dispatch.g.cs` 312 KB against 170 KB and `GeneratorBenchmark --generics` 55,327 generated lines against
  44,527, analysis 995-1,014 against 642-678 ms, emit 1,157-1,179 against 1,021-1,046 ms, for no measured gain
  (`PolymorphicClass`, `PolymorphicClassArray` 0.99-1.05x, TC=0 0.95-1.03x; `EventStream`, `RpcCall`,
  `CardBattleLog` 0.90-1.09x). With the halving rule the file is 197 KB, `FooA` to `FooH` (12 to 19 of 20) forward
  to the root, and the generator benchmark writes 49,147 lines (IL 1.17 against 1.10 MB) with generate 181-189
  against 175-185 ms and analysis 694-702 against 655-730 ms, on par; `PolymorphicClassFormatter.ReadBody` kept inlining `FooD`'s 20-case switch and running out
  of locals ("too many locals"), which measured nothing; cases that hold only the body fixed it (below).
- Keep each case of a generated read run loop (`__ReadRun`) free of locals: copy a raw body's block with
  `Unsafe.CopyBlockUnaligned` of its constant size (`NinoBlockAt.Read`, static, the reader's `ReadBlock` passed
  straight in), never `NinoUnsafe.Copy`. A case returns the next item's address (#587), so the loop has no advance to
  lose. Why: the JIT stops inlining once a method holds 512 locals ("too many locals"), and `NinoUnsafe.Copy`'s parts
  each brought locals before their branches folded; the loop's increment, imported last, was the first call left out.
  Evidence (#477, PolymorphicFooBase's 20 subtypes, asm.py, Arm64 Tier1): feat inlined 13 cases and called
  `NinoRun.Next` per element (4,044 bytes, 36 stack accesses); the advance at the top inlined it; the static
  two-argument `Read` one case more; the constant-size block copy all 20 (4,616 bytes, 7 stack accesses, as main's
  `ReadEach`). Out-of-line cases (`__ReadRunCaseN`, 1,264 bytes, 5) measured no faster than 13 inline (run
  46290644362).
- Test the depth once in front of the read loop (`NinoDispatch.ReadRun`), a run too deep going to the registry out of
  line. Alone the move measured nothing (#355, local Arm64: 87.3 and 82.6 µs for PolymorphicClassArray against 86.3
  and 82.3, Zoos 55.7 and 55.3 against 55.5 and 55.4); it is what lets the loop hold its cursor in registers (#587).
- Write an array or a list of a polymorphic base through the base's generated loop (since #355 PR 3 the run loop
  above; before it `INinoFormatter<T>.WriteElements`, `DispatchEmitter.EmitWriteElements`): the chain of type checks
  inline in the loop, the writer in a local, the depth checked once before it. Why: written one element at a time through
  `Serialize`, each element called the dispatch (too large to inline into the collection loop) with the writer in
  memory; that call, not the chain or the tag, was LuminPack's whole lead. Evidence (#305, LuminPack's `List<IFoo>`
  of 1,000 values of 20 subtypes, local x64, bytes identical): a hand-written loop 3.85 us, the same chain called per
  element with the writer by reference 4.90-5.05, Nino before e178937c 5.0, after 3.7-3.9 (LuminPack 4.4-4.7). Not
  the tag: a 1-byte tag in place of the 4-byte id wrote in 3.80-3.93 against 3.77-3.99. Not the writer's bookkeeping:
  an end pointer in place of `Writer._avail` (one store fewer per write) left the list at 4.9-5.0, the same.
  A loop in Nino.Core over a generated single-element write marked `AggressiveInlining` is as fast only where the JIT
  does inline the write: it refused a 20-subtype chain then (a call per element again, 4.9 us) and takes it since #587
  ("The run loops of a base", below). Never test for a generic interface per element in a loop over a reference type
  (`default(TFormatter) is INinoElementsFormatter<T>`, removed in #346): shared code looks the interface up and boxes
  each time, 20 us for the same list (a non-generic interface folds). Dictionaries: the next bullet.
  Generic bases kept the element loop out until #587: the same loop in each closed dispatch class (`__NinoDispatch<n>`),
  selected once per collection, wrote GenericSealedClassTupleBase 22 % and GenericOpenClassTupleBase 12 % slower
  (7.2 to 8.8 us, 7.5 to 8.4; two rounds, local x64), their subtypes each holding a class whose nested writes, all
  inlined into one loop, ran out of registers; the other generic bases moved within noise. Measured again with the
  cursor-local loop above (#305 lead step, local x64, three rounds, Tier1): GenericIntBase 2.77 to 2.15 us, but
  GenericUnmanagedTupleBase 4.43 to 5.60, GenericSealedClassTupleBase 6.84 to 7.62, GenericManagedTupleBase 7.94 to 8.78,
  GenericOpenClassTupleBase 6.93 to 7.32. One reservation per item in place of one per piece of a body made it pay
  ("The run loops of a base", below).
- Write a `Dictionary<TKey, Base>` of a polymorphic base through the base's generated loop with the entries walked in
  place and the writer in a local (since #355 PR 3 the run loop above, a key written by `NinoRun.WriteKey`, free entries
  skipped; the measurements below are of its predecessor, the pair loop: `INinoFormatter.HasPairLoop`,
  `DispatchEmitter.EmitWriteElements`, generated for .NET 8+ only): one
  generic loop `__WritePairs<TKey, TKeyFormatter>` in the generated struct, reached through non-generic members of
  the interface per kind of key (`WritePairs32`, `WritePairs64`, `WriteStringPairs`; 4- and 8-byte primitive and enum keys
  are read as `int` and `long`, `WordKey<T>`), the dictionary's entries walked in place
  (`NinoDictionaryEntries.InUse`: a reference and a count, no enumerator), the writer in a local. Why: in Nino.Core
  the loop is shared code over the class value, so each value was a call into the dispatch with the writer in memory,
  and nothing generic can be called on the formatter from there without a lookup. Keep every part, each measured
  (#308, LuminPack's IFoo of 20 subtypes, values FooA-FooD, a class holding the dictionary, local Emerald Rapids,
  alternating processes, `ser` minimum ns at 1 / 4 / 12 / 32 / 100 pairs; LuminPack in the same process):
  base 18 / 31 / 66 / 150 / 460 for int keys, 20 / 36 / 81 / 195 / 590 for string keys; LuminPack 16 / 24 / 51 / 100 /
  290 and 23 / 47 / 128 / 287 / 816. Lost before this form: a generated `WriteFrom<TSource>` over a struct source of
  pairs written by Nino.Core (shared over the value, a lookup per call: 12 pairs 143-147 ns against 58-72), and a
  non-generic `WriteEntries(ref first, count, stride, offsets)` over the entries' memory, raw keys as bytes (the
  layout's static readonly fields in shared code and the interface call: one pair 14.3 to 22.5 ns, 12 pairs 59 to 72).
  (1) A generic interface method (`WritePairs<TKey, TKeyFormatter>(object, ref
  Writer)`) lost: the JIT does not devirtualize a generic virtual method even on a boxed exact struct
  (`CORINFO_HELP_NEWSFAST` then `CORINFO_HELP_VIRTUAL_FUNC_PTR` and `call rax` in the caller, which knew the type):
  35 / 49 / 94 / 215 / 693; keep the interface's methods non-generic and the generic loop behind them. (2) The
  generated loop over `foreach (var pair in dictionary)` kept `Enumerator.MoveNext` a call per pair (shared code over
  the value, not inlined) and the writer in memory: 27 / 43 / 87 / 213 / 682, slower than base. (3) The entries
  through a span (`foreach (ref readonly var pair in span)`): 18 / 26 / 53 / 120 / 355. (4) The chain's fallback for
  a subtype it does not know called the registry with `ref writer`, which exposed the local's address and kept its
  fields in memory; `writer = __WriteSubtypeDeep(value, writer)` (by value, as the deep path already was) put the
  cursor and the free space in registers: 16 / 24 / 44 / 93 / 275. Keep it to the pair loop: in the element loops of
  arrays and lists (`WriteElements`) the same fallback cut PolymorphicFooArray's loop from 295 stack accesses to 59
  and was on par locally, yet runner A/B run 43849791156 (main f7beb993 against 71be18c9, 3 rounds) measured
  `NinoSerializePolymorphicFooArray` (20 subtypes, nine levels deep) 12 % slower on Neoverse-N2 and 5 % on EPYC 9V74,
  `NinoSerializePolymorphicClass` (its 1,000-element list) 4-8 % slower on 7763, 9V74 and N2, and
  `NinoSerializeNonGenericBase` (8 subtypes) 6 % slower on 9V74 though 22-23 % faster on Xeon 8573C and 6975P (a
  guess, not measured: those CPUs forward the writer's stores cheaply, and the loop with it in registers spilled the
  value instead). The element loops went back to main's code (the registry called with `ref writer`); a list loop
  with the writer in registers is a separate experiment, judged per CPU. (5) The enumerator path (removed entries, bodies too
  deep) out of line in `__WritePairsThroughDispatch`: on par, 6,848 bytes of loop against 7,135. (6) A reference and
  a count in place of the span, whose index kept a bounds check and spilled: 15 / 23 / 39-41 / 80-82 / 237-245 for
  int keys, 17-18 / 26-27 / 53-55 / 120-122 / 354-437 for string keys, ahead of LuminPack at every size (at 4 int
  pairs 23.0-23.7 against 24.9). Cost: the loop is instantiated per kind of key (6,783 bytes at Tier1 for `int`, 7,103
  for `string`, against 1,056 and 1,381 for the shared loop plus the 4,806-byte `__WriteSubtype` it called), and
  `NinoGen.Dispatch.g.cs` grew from 24.8 to 34.0 KB for the 20 subtypes; the pair loops are under
  `#if NET8_0_OR_GREATER` in the generated code, since IL2CPP compiles every method of a type and Nino.Core's
  netstandard2.1 build (Unity, Mono) keeps its own loop. Other keys (structs, `short`, `Guid`, UTF-8 strings) keep
  the shared loop. Reads were left as they are: a hand-written exact loop (`TryAdd`, the generated `Deserialize`
  inline) read no faster than Nino's shared one (12 pairs 322 against 321 ns, 100 pairs 2,282 against 2,163), so the
  shared code's lookups are not the read's cost; LuminPack reads 5-10 % faster from about 4 pairs on (100 int pairs
  2,015 against 2,163-2,200) by filling the entries of a new dictionary in the loop and building its buckets after it
  in one pass.


### Small hierarchies and short runs

- Select the write strategy from the number of exact cases and the known body widths. For up to
  eight cases, keep the exact comparisons and constant reservations for single values, nodes,
  keyed entries and variable-width runs. Use the packed word loop for dense runs of at least
  eight items when every candidate writes four bytes. A failed layout proof can use the same
  exact chain as the short run. Wider hierarchies keep the existing table and ordinal plans.
  A closed generic base takes the same strategies as a plain one (#587).
- Inspect the caller as well as its callees. For Shape, #589 inlined the two exact comparisons
  into the dense loop. #590 moved the hash, exact handle check, width and variable copy into
  WriteMappedRun. The hash is imul, shrx and a mask on x64, mul, lsr and and on Arm64. The
  loaded plan feeds the capacity check and the next cursor address. Two early header loads
  help within a pair, but the following pair still waits for both widths. The keyed writer also
  lost the fused key and body reservation. On the local FullOpts listings, the x64 Shape caller
  went from 888 bytes to 700 plus a 4,656-byte mapped loop. Arm64 went from 1,136 to 820 plus
  4,644. The keyed loop grew from 689 to 1,804 bytes on x64 and 672 to 1,584 on Arm64.
- Check small runs separately from wide runs. In the local Arm64 crossover probe with one,
  two, three, four, five and eight subtypes, a direct chain for four variable-width items
  took 0.37–0.48 of the table time. With four-byte bodies, the chain won at four items
  and lost at 16. At 50,000 shuffled variable-width items the chain could lose even for
  two cases. The full-size scattered fixture has a different allocation order and a different
  cost for a dependent lookup. Use all four suites listed in the benchmark skill. The
  runner A/B 51441125605 caught the regression missed by the PolymorphicTest-only checks.

- Keep the counted collection writer for a dispatch body consisting of a single raw sequence.
  In StateSnapshot, the five-case component loop still paid for the bounded sequence snapshot
  and its fallback in the BuffsComponent case after restoring direct comparisons. This also
  changed inlining for the other cases. In three local Arm64 loop.sh pairs, the median of the
  direct-chain runs was 1,493 ns against #589's 1,167. Keeping the single-member writer brought
  the median to 1,162 ns against 1,158. The cases with several fields still share a reservation.

### Wide dispatch follow-up (#587)

- Take the room check out of the uniform word copy loop. Reserve room for a bounded block, commit only the
  written prefix, and return to the ordinary writer at the first null or exact-type miss. Load the table
  base, multiplier, shift and mask once. On local Arm64 FullOpts the two-element inner loop has no spill,
  grow or bounds check. WideArray write went from 1.53 to 0.61 µs and WideShuffled from 90.33 to 41.93 µs
  against round four. The source of the Haswell probe already supplies a fixed destination and has a
  constant shift. The generated run still has a variable shift, stride and verified field offset.
- In a mixed run, resolve one element and enter its generated body switch directly. A delegate per ordinal
  cost 17.86 / 640.16 µs on the cyclic / shuffled mixed runs versus 5.39 / 510.87 µs for the inlined switch
  on local Arm64. Keep a loop for copies alone when the first eight values of a long run all have plans:
  without it the fixed shuffled write went from about 200 to 361 µs.
- For fixed refill, look up the destination object's exact type before examining the source bytes. The width
  then depends on the next slot and can be computed independently of the input cursor. Check remaining bytes
  and the on-wire id before any store, then fall back to the generated reader on a miss. Fixed ordered and
  shuffled refill took 101.04 / 304.78 µs on local Arm64 versus 277.85 / 349.15 µs for round four. Constant
  word copies also improved after specializing the width. Fresh objects use the normal constructor path.


### Bounded collection bodies

- Dispatch a complete, bounded sequence body at the held cursor with the tag in its bound. On local Arm64,
  adding raw sequences to non-dispatch member runs alone took the ordered mixed write from 5.40 to 5.30 µs.
  Giving the tag to the same bounded body took it to 4.09 µs in the first comparison. The shuffled gain
  was smaller, where the cost of selecting the generated case remains.
- Reuse the proved 8–16-byte overlapping copy for refill when every plan has a width in that interval.
  Keep the exact slot type, id and byte-count checks. The general size dispatcher branches on widths
  already ruled out at table construction.
- Handle null as a generated read case through the same recycler. A middle class can read its own known
  flat id through its typed slot, with the depth guard. Keep the root dispatch and assignability check
  for other ids. The keyed-loop prefix specialization and fresh-slot guard removal trial showed no
  repeatable gain for PolymorphicClass or WideMixedShuffled on local Arm64, so the existing paths stayed.


### Branches in mixed write runs

- Count unpredictable decisions per element. On Haswell the copy-plan test, the copy size class,
  and the body target together explained the gap in the shuffled mixed run. The outlined and
  `delegate*` candidates lost, 1,383 → 1,439 µs for the shuffled case with the outlined bodies.
  The function pointer still crossed a method-entry thunk, which accounted for 6% of the owner's
  samples. In a loop that inlines dozens of bodies, read `run.Stride` once before it (the JIT leaves the property a
  call, 3 % of the samples), but leave the table's multiplier, shift and mask where they are: five more values
  held across the bodies cost the cyclic run 11.4 to 13.3 µs (local x64 Haswell).
- Prefer a dense ordinal switch when at least two cases need generated bodies and fewer than half
  can copy. This path has one subtype jump even when the selected case could copy. Retain the copy
  loop for the other hierarchies and for long fixed runs drawn from a mixed hierarchy. The
  all-ordinal experiment raised local Arm64 shuffled writes for 40 fixed plus 3 other cases from
  3.71 to 14.00 ns per element. It also raised the fixed-only sample of the mixed base from 193 to
  688 µs per call. Keep the short copy-plan sample for this latter run. The ordinals lie in
  a copy of the table's entries, in the plan's place; in an array of their own they cost a second load an element.
- Find the type of the next element while the current one is written, in the one loop of every wide base
  (`NinoDispatch.WriteMapped`: rows, sets and dictionaries of any length). Why: the jump to a body otherwise waits for
  the object, its header, the hash, the entry and the jump table in turn. Where the types come in no order the CPU
  guesses that jump, and learns that it was wrong only at the end of the chain: 55 to 57 cycles a wrong guess, 28 in
  LuminPack's loop, which knows the type early. Hold only the address of the entry the next object hashes to, and read
  the object and its type again when its turn comes: a growth or a user's formatter may have replaced it, and a wrong
  entry then means an ordinary lookup, never the body of another type. Evidence (claude/polymorphic-ahead, local M4,
  44 types, best cycles an element before and after): random order, 1,024 elements 47.8 and 32.0, 32,768 54.2 and
  39.8, 131,072 54.5 and 41.9, a million, out of every cache, 74.6 and 72.6; a dictionary of 131,072 64.8 and 47.2;
  0.96 to 1.02 of the time in a cyclic order and for one type. It replaced a second loop for long runs, which looked
  up 32 elements ahead into a buffer on the stack (local M4, 50,000 elements in random order: 793 µs without it, 758,
  720 and 758 with 16, 32 and 64 ahead; 1,000 in a cyclic order 3.70 and 4.97 µs). Runners (run 53251282146,
  `PolymorphicWideMixedShuffled`, 32,768 objects, µs before and after): EPYC 7763 761 and 564, 9V45 623 and 507, Xeon
  8370C 778 and 590, but Neoverse-N2 606 and 677: the next bullet.
- Warm the objects of a long scattered row in batches beside the look one element ahead, not with a load an element
  (`NinoDispatch.WarmObjects`, in `WriteMapped` from 4,096 elements on: 16 objects, 32 elements ahead). Why: the
  header has one element's time to arrive. Where the last-level cache is far (the case's 2.5 MB leave the N2's own 1
  MB) and the types come in no order, every wrong jump waits for a miss of its own, and the N2's window of 160
  instructions holds no second element of 90 meanwhile. Loads in a tight loop fit that window and overlap. Hang the
  batch on the loop's one end test (`offset <= stop`), so a row that is not warmed runs no instruction more an
  element. Evidence: llvm-mca's N2 model of both listings with a latency for the header's miss (`LLVM-MCA-LATENCY`,
  [SKILL.md](../SKILL.md), "Reading the listings"), cycles an element with every jump guessed wrong, for a miss of 0,
  60 and 150 cycles: 32 lookups ahead 37, 40, 49; one element ahead 25, 47, 92; with one load an element besides 25,
  35, 80; with a batch of 8 26, 30, 41, of 16 26, 28, 34, of 32 26, 28, 34. Local M4, random order, cycles an element
  with one element ahead and with the batches: a million elements 76.0 and 58.5, 131,072 on efficiency cores 138 and
  113; where the objects still fit the near cache it costs 3 to 6 % (32,768 elements 38.8 and 39.8, efficiency cores
  45.2 and 47.8, x64 under Rosetta 54.3 and 56.5); rows below 4,096 elements and rows in allocation order run the same
  instructions. The N2 itself has not timed it yet. The runs of 16 that `NinoPrefetch.Chunks` hands to other loops
  lost to it here (local M4, 32,768 elements 41.1 and 39.3 cycles, efficiency cores 50.0 and 46.4): a call and a
  prolog a chunk, and no look ahead at each chunk's start.
- Keep what a loop over bodies holds from element to element down to what the registers a call saves can take, five on
  x64 Linux: the writer, the table, the last entry, one offset that is zero there, both place and count, and the entry
  found ahead. Keep the room an element asks for a constant, with one check where the table is taken
  (`NinoDispatch.Mapped`'s constructor: a copy longer than the generated room is refused), and the hash's multiplier
  and mask in front of the table's entries, one address for both. Why: as the larger of the two the room was a value in
  the sixth register, and the entry went to the stack. Together they took single values to 0.93 of the time and linked
  nodes to 0.84, which do not look ahead.
- Do not look ahead in the reads of a wide base. The refill from the table (`NinoDispatch.ReadMappedRun`) has no jump
  on the type, and the other reads jump on the id in the data, which is known only once the item before it is read. A
  refill that staged its lookups lost at both lengths.
- Do not warm headers ahead for a chain of compares: for 20 cases it helped 50,000 elements in random order (316 to
  254 µs) and cost ordered runs and runs of 1,000.
- Match the probe flags before timing the uniform copy case: two loads of the same binary took 2,679 and 622 ns for
  `WideArray` with and without probing.

### The run loops of a base (#587)

Local Arm64 (M4), best cycles per 1,000 values unless a bullet says otherwise; a ratio is the time before over the
time after, above 1 where the change is faster; x64 counts are AVX2 listings with a profile.

- Take the cursor and the free bytes once per item, test the types in a row with the bodies behind labels
  (`DispatchEmitter.EmitWriteCases`), write the id and all fixed fields in one room (`INinoWriteCases.WriteSpace`, a
  constant) and step the cursor once. Bodies of a fixed size that are no raw block take the same room
  (`DispatchEntry.FixedBody`), and a value tuple in a field is taken apart into the body's own chain
  (`FlatRules.TakeApart`). Why: bodies written as
  several pieces each tested and stepped the cursor, and with six of them in one loop it lived on the stack.
  `SerializeGenericUnmanagedTupleBase` went from 79.9k to 41.1k instructions and from 18,870 to 5,160 cycles, an array
  of a plain base whose subtypes hold value tuples from 18,077 to 4,427, `PolymorphicWideMixedArray` from 12,981 to
  10,069. Let the write of a member that is no item (an object of another type than declared, a union) go through the
  member's formatter at the cursor and come back: the element is then written
  once. An item that left its window was written again from its start: 1,000 values with two such members each took
  28,247 cycles and take 22,521, 14,459 and 10,650 where every other value has them, five values 145 and 123 (local M4).
- Let a case return where its bytes end and the loop step the cursor by it, in rows, entries, pairs and members alike.
  A `bool` with the cursor stepped inside the case was 2 to 4 % faster for chains of fixed-size bodies on .NET 10 and
  11 (`PolymorphicFooArray` 7,021 against 7,304 cycles, `PolymorphicClass` 7,426 against 7,592; the JIT copies the test
  of a constant into each case's end) and slower on .NET 8 (0.95 against 1.16 for chains of 8 and 12 subtypes of a
  string and an `int?`), and it needs a second form for a value behind a key or inside a member.
  Nor let only the raw cases step the cursor by their own constants and return 0 (`NinoDispatch.WriteRaw`): the loop's
  shared end still adds the 0, two instructions more an element, and `PolymorphicFooArray` went from 1.03 to 1.06 of
  the time before #631 on a local M4 and from 1.01 to 1.06 under Rosetta.
- Give each run loop a method of its own that calls the generated cases itself (`NinoItemRuns.WriteItems` for each shape
  of the run and kind of key, `NinoDispatch.WriteNodes` for linked nodes; `NoInlining`). The JIT weighs an inlined loop
  by its call site: a `HashSet` of 20 subtypes written after a dictionary of them ran as cold code for the rest of the
  process, 7,801 to 19,510 cycles. Over its time budget, which grows with the compiled method's IL
  (`inline exceeds budget`, [jit.md](jit.md)), it inlines only what that method calls itself: behind a method that only
  forwarded, a chain of 32 types (16 on .NET 8) stayed a call an element, 0.80 to 0.91 against 1.005 to 1.05, and one of
  64 types 0.885 against 1.025. And a body's chain takes up to 12 of the JIT's 20 inlining levels
  (`FlatRules.MaxItems`): below the nine of an array's write its last members became calls
  (`SerializeGenericUnmanagedTupleBase` 5,232 against 15,372 cycles). So the loops share their parts, never a helper
  that holds the case's call. Where one loop must be inlined at one place and a method of its own at another, mark it
  `AggressiveInlining` and enter it at the other through its address in a `static readonly` field
  (`NinoItemRuns.Outlined`): the loop is then what the JIT compiles, with its own budget. A `NoInlining` forwarder to it
  brought the calls back, 1.4 times as long for 16 and 32 types of a string and an `int?` on .NET 8 (9.4 to 13.2 us
  for 1,000 values, local M4; by address 7.2 against 7.2) and nothing in the benchmarks showed it: none has such a base,
  so time one by hand after any change to these loops.
- Keep tests in a row up to 64 types with bodies of their own (`MaxDistinctWriteBodies`), though a Mac says otherwise. The
  table (`NinoDispatch.Mapped`) above 32 types took 0.65 to 0.85 of the time on an M4 and 2.0, 1.8 and 1.5 times as long
  for 40, 48 and 64 types on EPYC 7763 (values of random types, a string and an `int?` each: 10.5 to 21.7 ns a value;
  Neoverse-N2 0.92 to 0.76, Xeon 8573C 0.72 to 0.65), and lists of two values 1.07 to 1.9 times as long everywhere. Tests
  for short runs beside the table for long ones (`DirectForShortRuns`) was slower than the tests alone on all of them,
  1.05 to 1.19. (#587, three CPUs, six runners, `.github/workflows/chain.yml` on `bench/ab`: no benchmark has such a base.)
  On .NET 8, out of support, 64 types are past what the JIT inlines into the loop: one call a value, 6 to 10 % (M4).
- Bring a base's loop into the collection's write only where every raw body has a constant size (`IsSmall`,
  `DispatchEntry.CopyPlan`). A size that formatters add up (`NinoBlocks.ItemSize<(int, long), ...>`) comes with generic
  helpers that write it, and past the budget they stay calls with the cursor in memory: `GenericUnmanagedTupleBase` wrote
  at 3.0 to 3.9 times the time on EPYC 9V45, 9V74 and Neoverse-N2, `AoiUpdate` at 1.07 to 1.11 (run 52436957791); in a loop
  of their own 1.04 and 0.83 (M4). Found only by the A/B over every write: the one before had the twelve cases near the
  change. Ask a change to a shared loop's inlining for all of them (`*Test.NinoSerialize*`).
- Count the stack of one level of a tree when a layer is added to a recursive path: in code that is not optimized (Debug,
  Tier0) nothing inlines, and each helper is a frame. One item loop took a tree of lists from 440 to more than 512 KB for
  its 128 inline levels (`DeepNestingTests`, #631). What brought it back: evaluate a call's arguments into locals first (an
  argument that waits for a call among the others is copied: `NinoItemRuns.Write` 352 to 208 bytes a level on Arm64),
  no method that only forwards between the loop and its cases, and the generated `WriteRow` straight into the loop on
  every runtime (three methods, 256 bytes, for code compiled against netstandard2.1). What did not: two calls made one by a
  conditional argument (336 to 352), and reading a shared value once (`NinoRuns.Write` stayed at 736: in code shared over
  classes each generic call takes slots for its lookup, whether its arm runs or not). Read the frames from
  `DOTNET_JitDisasm='*Write*'` of a Debug run of the test: the `sub rsp` or `stp fp, lr` of each method of one level.
- Keep only the loop out of line, not the run's entry: with the whole hook a call, sets of one to four values wrote at
  0.93 and lists of a closed base at 0.94, with the entry inline at 1.15 and 1.15 to 1.75. The loop of a small hierarchy
  of raw bodies was inside the collection's write (`WriteRowInline`) as long as the entry built a `NinoRun`: outlined,
  the one to five components of `StateSnapshot` took 1,411 to 2,045 ns on Haswell.
  How the outlined loop caught up is said above, at the entry of the run.
- Make such a loop generic over structs only, its values `object`s, and its stride an `nint`. With the base as a type
  argument it is shared code that looks the class up for each value (0.95 to 0.97); an `int` stride is widened for each
  (`PolymorphicFooShuffled` 0.95).
- Count the locals the bodies bring into a run loop and call the heaviest ones (`DispatchEmitter.CallBodies`: 448
  locals a loop, counted from the table the flat chains use, `FlatRules.WriteLocals`; a type test is 8 and a fixed-size
  body, which is never called, 16; the lightest others inline first).
  Past 512 locals the JIT stops inlining without a word: the last bodies become calls that take the cursor's address,
  and the cursor stays in memory for all of them. Kept below it, PolymorphicFooBase's int-keyed loop went from 819
  instructions and 281 stack accesses to 503 and 23 on x64, and its sorted, concurrent and immutable dictionaries wrote
  at 1.34 to 1.46. A called body gets the window and returns the bytes, about 7 instructions and 4 cycles: with every
  body called, four subtypes of a string and an int took 1.27 times as long. Decide it in the pipeline before the
  models are compared (`NinoGenerator.RegisterDispatch`), so that a member added to one subtype does not emit the
  dispatch file again.
- Write a hot loop without any call and return what it could not do (`WriteMap.Table.WriteWordBlock`,
  `WriteCopyBlock`): a call in the loop, even one that is never taken, leaves x64 five registers (Linux) for the values
  that live across it. The loop of copies wrote at 1.5 to 2.0, with the calls inside at 1.15 to 1.35.
  Where an element the loop cannot do has its turn in the order of the data, as in a read, end the loop in front of the
  call: an outer loop makes it and defines the loop's variables anew behind it, so that only what the call and the rest
  of the run need lives across it (`NinoDispatch.ReadMappedRun`: the table, the slot, the stride, the count and the
  reader, five; the cursor goes in and comes back, and the bytes left are its distance from the end). Why: with the two
  calls inside, the refill of a wide base had its cursor, the bytes left and the count on the stack, each loaded and
  stored once an element, and every element waited for the one before. Twelve types in a fixed order took 1.39 of main's
  time on EPYC 9V45 and 1.26 on 9V74, though 0.64 to 0.86 on four other CPUs (`PolymorphicWideFixedOrderedRefill`, run
  52997252078); why those two alone lost is not known. From 47 x64 instructions and 8 stack accesses an element to 34
  and none, in llvm-mca's Zen 4 model, which leaves out the waits for the stack, from 9.9 cycles to 6.6 (main's loop 8.0
  to 8.5). On the runners (run
  53070754226, over the loop with the calls inside; EPYC 7763, 9V45 and 9V74, Xeon 6975P, Neoverse-N2), refills of
  twelve types of several widths take 0.75 to 0.87 and refills of 65 types with one `int` 0.59 to 0.75, in a fixed
  order and shuffled alike, and the other polymorphic reads stayed level.
  Step the count last in the `for`, so that its flags are the branch's, and let an inlined lookup return whether it
  found the entry and its offset, not a reference that is null on a miss, which every hit then tests again: 36 to 34.
- Let a loop chosen by a run's first values hand over when the rest differs (`NinoDispatch.WriteCopyRun`: the loop of
  copies returns once more than one value in four had another body). After 16 copies, nothing but strings wrote at 1.64
  (0.55 without the hand-over), a string at every third value at 1.22, at every sixth at 1.25, none at 1.60. At one in
  eight every sixth fell to 1.09.
  Such a refill needs no hand-over: an item the table cannot copy takes one call and the loop goes on
  (`NinoDispatch.ReadUnmapped`). Reading a rest that doubled with each miss through `ReadItems` before the table was
  asked again took up to 1.25 times the old loop's time with a fifth to half of the items missing (1.42 under Rosetta)
  and gained only where all of them missed; one call a miss takes 0.70 to 0.73 of it without misses, 0.80 to 0.97 up to
  half of them and 1.08 where all of them miss (a program of the loops alone, local M4, .NET 11).
- Around a body written through the writer, put the id at the cursor and then set the writer's cursor
  (`NinoWriteCursor.Body`): the id written through the writer read its fields back (0.87 at 16 to 32 types). Where a
  body does not fit, call a method that writes it and returns; growing and rejoining the path cost 2 %.
- Read every hierarchy through one loop (`NinoDispatch.ReadItems`) and one generated switch (`INinoReadCases`). The
  loop holds the cursor and the end; a case makes or checks its object, fills it, stores it when it is full and
  returns the next item's address; the reader follows behind the run. Slots are typed `object`, so plain and closed
  bases share the code. x64: 65 types 2,000 to 1,629 instructions, 20 types 972 to 420, eight types 777 to 200; stack
  accesses an item 15 to 2; 28 instructions an item at eight types and 36 to 38 at 65, beside the allocation and the
  write barrier. Cycles main / before / after: `DeserializePolymorphicWideArray` 21,886 / 23,389 / 20,169,
  `PolymorphicFooArray` 23,746 / 23,820 / 21,941, `GenericUnmanagedTupleBase` 25,282 / 24,074 / 21,475,
  `PolymorphicClass` 25,322 / 24,849 / 23,470.
- Keep two forms of a case's read: made and filled at constant offsets behind one length check where the body has one
  size (`__New`, `__ReadItem`), through the chain where the data decides the size (`NinoFlat.ReadDispatchBody`). With
  the raw classes read through their chains too, so that one form was left, 44 types took 35,351 -> 45,020 cycles (1.33
  times the instructions), 20 types in random order 1.07, wide bases of fixed-size types 1.01 to 1.09, and the
  benchmark's DLL grew by 97 KB (local M4, .NET 11). Nor has every raw body a chain: value tuples taken apart and
  members reached by a cast or an accessor have none.
- Set the reader from the item where a case needs it (`NinoObject.ReadRunItem`), never step it from its own fields: a
  load of two fields that were just stored one by one waits for both stores (8 to 21 % of generic leaves' reads).
  Setting its position through a span, not from the start and an offset (`Reader.GiveCursor`), gained nothing: the
  same instructions, 1.01 to 1.04 of the cycles (medians of eight placements).
- Make a nested sealed object whose body has one size in the loop, behind one length check (`NinoFlat.ReadObject`,
  where `FixedBytes` is all of `WriteSpace`): a subtype that nests costs the run's case a call already, and its small
  object's own call was a second frame (class-tuple reads 261.8k to 239.0k instructions, with the check still per item
  of the chain). What was left there against a hand-written loop was 26 to 32 instructions an item: those checks, the
  running rest, two sign tests and six saved registers.
- Two forms of the read loop that did not pay: collecting the new objects in a stack buffer and storing them in one
  copy (no gain; the barrier per object is cheap), and a small loop per type entered at each change of type (15 %
  faster on runs of one type, 99 against 117 instructions an item, but a second path per type; not taken).
- Emit the exact-type table for refills only from eight proved layouts on (`MinMappedReads`, the count
  `NinoDispatch.ReadMap` asks for): below it the generated test never passed and only cost the read of every small
  hierarchy.
- Pass a run's parts in registers to an out-of-line loop, never `in NinoRun`: the caller then builds the struct in
  memory. With it and the loop inlined where it is small, `DeserializeLockstepFrames` (runs of one or two commands)
  went from 45.2k to 43.1k instructions and 7,470 to 7,137 cycles. That case is at its limit: allocating the same
  objects and writing no field takes 30.9k and 6,062 to 6,181.
- Make a mark that can be added survive addition. "This member leaves the window" was `long.MinValue`; two of them in
  one item sum to 0, and a valid object with two members holding subtypes was refused as changed during serialization.
  It became `-(1L << 50)`, and went with the sizing pass: an item says
  what it may do in flags (`NinoLeaves`). Test a reservation that may hold a mark for its sign and its room together:
  `(uint)(max + 4) > available` accepts -1 to -4 and writes past the buffer.
- Compare allocated bytes and collections before timing a read that allocates megabytes, then compare medians with the
  GC pauses taken out: 41 to 53 % of the shuffled reads of 32,768 to 50,000 values is pause, at LuminPack's same bytes
  and collections. The best round is the one with the fewest collections, not the fastest code: on native x64
  `DeserializePolymorphicWideMixedShuffled` stood at 0.94 of LuminPack by the best rounds and 1.04 by the medians.
- Do not judge the table write in random order on an M4: it learns a repeated order of 32,768 values, so the compare
  chain looks free there (`SerializePolymorphicWideMixedShuffled` took twice main's time) while on Haswell the table
  is 1.42 times as fast as the chain.
- Time a class's cases in one process and in two orders, and chains of 2 to 64 types on .NET 8 and 10 as well as 11: a
  loop's profile, the inlining budget and the limit of 512 locals show only there. The JIT's
  `MethodJitInliningFailed` events name the reason ([jit.md](jit.md)).
