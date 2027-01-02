# The JIT: collection formatters

Part of the `optimize` skill, split from [jit.md](jit.md), whose general rules (the inlining budget, the cursor in
registers, reading a repeating shape into an existing collection with a loop of its own) apply here. These are the
measured experiments on the collection formatters of Nino.Core and Nino.Immutable: dictionaries, hash sets, queues,
stacks, sorted collections, priority queues, lookups, linked lists, the shared enumerable loop, and reading into an
existing dictionary. How the raw paths reach a collection's fields is `runtime-internals`. "Arm64 only; x64
unmeasured" marks a bullet timed only on the local Arm64 host (Apple M4): its x64 sizes come from cross-JIT, emulated
or offline listings and are code-size evidence, not throughput.

Rules in short:

- Keep the one link loop of every hash table (`HashLinks`): sets, dictionaries and ordered dictionaries, their entries
  filled before or decoded in the same pass (`LinkBlock`), two a round where value keys were filled before or are
  integers or nullable integers decoded in the pass. Presize fresh non-raw sets.
  Collisions are counted only in the walk of a bucket that is not empty, so no element count has to prove the limit. In
  the merge of 8422ee43d, native Arm64 medians for
  `HashSet`, `RandomIntSet` and `IntDictionary` stayed within 5% of feat, while `StringSet` moved from
  10.96–11.88 µs to 8.10–8.13 µs.
- For a presized CoreCLR string set with the default comparer, decode into the checked value slots, then hash and link
  them one at a time with the comparer stored in the table. Validate the layout against entries and buckets the
  runtime filled so the startup probe works under a low collision limit. When the data repeats a value, keep the
  linked prefix, clear the remaining slots and reject the read. Strings and classes had been hashed in pairs: one at a
  time a set of 1,000 strings reads in 5 % fewer instructions (219,267 to 208,217) and the same cycles, since a hash
  that is a call puts the other entry's state on the stack. Local Arm64 StringSet medians at bdcc1ee90 were 10.84–11.57
  µs on the base, 8.10–8.25 µs
  on the candidate and 8.86–8.99 µs for LuminPack 2.0.0-rc.3 in the final alternating sample. A separate
  width comparison gave 8.34–8.55 µs for pairs and 8.38–8.65 µs for four hashes, so four were not worth it.
- Split string-set reads with the same values and order in each library's own wire format before tuning string
  allocation or widening. On local Arm64 at a29e8dcf5 with LuminPack 2.0.0-rc.3, pooled medians for the
  1,000-element `StringSet` case (three processes,
  seven warm samples per process) were 4.93/4.95 µs for Nino/LuminPack decoding to an array, 11.94/14.30 µs for
  decoding and public `HashSet.Add`, and 11.58/8.85 µs for the normal read. Arrays allocated 55,224 B and sets
  allocated 69,376 B in both libraries. LuminPack's own entry-slot decode stopped before linking at 5.91 µs,
  leaving about 2.94 µs for linking and integration. Its second pass uses the table's actual comparer and collapses
  duplicate entries. Nino's public add path checks for duplicates and leaves CoreCLR's collision handling intact.
- Keep CoreCLR's guarded `HashSet<string>.Add` until a direct fill wins with the default tiered JIT. A one-pass
  fill decoded into presized entries, linked through `HashTables` with duplicate and collision checks, and installed
  the randomized default comparer through a verified field offset. On local Arm64 at 30e65ac55, the final four
  samples of each process had medians of 11.05–12.35 µs for the base, 14.84–15.54 µs for the fill and
  8.83–8.90 µs for LuminPack 2.0.0-rc.3. Disabling tiering reversed the base/fill result. The candidate was dropped.
- Publish a newly allocated dictionary only after the fill succeeds. Fill and link it without an exception
  region. Keep the unlink on failure for reachable tables, and decode a plain wire block while it is linked
  (`LinkBlock`), whatever its length ("New dictionaries of objects" below).
- Return right after the zero count of an empty collection; do not add a second empty test where the shared loop
  already has one.
- Write fixed-stride runs (queue runs, heap nodes, lookup groups) with a reference and a count into one reservation; the
  nodes of rings, trees and chains too, through `NinoNodes` and `NinoTreeWalk`, at any size: the older node writers'
  size thresholds are gone ([nodes.md](nodes.md)).
- Keep a single loop rather than a separate single-item arm that duplicates the inlined formatter.
- In a dictionary refill, skip the seen-key set only for small, bounded cases, and where the incoming keys are the
  map's own in order: the one ordered loop reads their values into the entries ("Dictionary refill" below). Keep
  ordinal-only loops for other keys out until they win at both tiers.

## Unified run kernels

- Pass an out-of-line cursor kernel the destination reference and available byte count, and return the bytes written.
  Keep the writer and the cursor out of the call's arguments so their fields stay in registers. In the Arm64 Tier1
  listings, Zoos passed the writer to each flat body and paid nine loads and stores per element.
- Hand the cursor back only around a call that cannot inline. Write type ids and fixed parts through the cursor
  before handing it back. Each Back/Take pair adds two stores and a dependent reload to the polymorphic write loop.
- Decide the element kind in the write root with a formatter type test, `IsValueType` or
  `IsReferenceOrContainsReferences<T>()`. A Boolean helper left out of line imports both arms. In the Arm64 Tier1
  listings, `Own` left the string path in SelfTree and `WritesOnLocal` and `ShortFlatValues` took calls in StackOverflowPage.
- Read layout-dependent `NinoKind<T, TFormatter>` statics only in code specialized for the element type. Put
  formatter-only flags on `NinoKind<TFormatter>`, and use `default(TFormatter).HasFlat` or `HasRunLoop` when the
  formatter is exact so the JIT can fold the capability before a static has initialized. SelfTree's shared class
  writer called `GET_NONGCSTATIC_BASE`.
- Compile at most one out-of-line fallback into each write root. Put the alternative paths behind one out-of-line call
  per collection where that root needs a local writer. In the Arm64 Tier1 listings, NullableHashSetInts grew from
  364 to 652 bytes with two paths copying the writer, and Tree imported both `WriteEach` overloads.
  Keep dense fixed-width set entries on the shared block path without that fallback's writer copy. In runner
  48243544929, the outlined set write took 1.35–1.61 times main's time for `HashSet<NinoNullable<int>>`
  on EPYC 9V74 and 9V45.
  Reserve a raw set's payload in the caller and pass its byte reference to one outlined helper. Keep layout
  discovery and the packed loop in that helper. In Arm64 Tier1, `PolymorphicClass.__WriteBody` went from two
  set-related call sites to one against 9492b529, with the dense path still using the shared SIMD kernel.
  For a raw set with an AVX-512 group plan, inline the layout check at the caller and call the existing packed
  dispatcher directly. `SetEntry<NinoNullable<int>>` keeps the same 16-byte stride, 8-byte block and permute
  masks as main 5eeb4560. The new compact 8-to-5 paths and prefix paths do not apply.
  Keep the dense nullable slot reservation in the pack-and-normalize helper. Moving that reservation into the
  caller took `NullableHashSetInts` from 366 ns to 332/319 ns in two isolated local Arm64 rounds (#355), but the
  gain did not repeat in the combined build or in its focused rerun. Arm64 FullOpts grew the benchmark entry
  from 572 to 828 bytes as the layout probe and reservation moved into it. The exported bytes matched.
  Combining the null and empty set heads and taking dense raw entries in the caller did not improve both
  `HashSet` and `RandomIntSet` in the Arm64 repeats. For the EPYC 9V74 gap, trace the generated call from
  `NinoDirect.Write` through `HashSetFormatter.Serialize`, `Writer.ReserveCounted`, `CollectionFields.DenseEntries`,
  `WriteRaw` and `NinoBlockCollections.WritePacked` to the first packed store. Compare LuminPack's
  `WriteReferenceFreeHashSet`, `TryWriteDenseHashSetInt32` and `WriteDenseHashSetInt32` on the same CPU.
  Put the single-write offset on the initialized block plan. A nested lazy static kept a static-base helper
  and the unreachable word-store path in the Tier1 write of dense 8-byte values.
- Pass row entry points a reference to the first element and a count so kind and stride stay constant. Reserve
  `NinoRun` for set and dictionary entries that need an explicit stride, key or in-use test. StackOverflowPage's
  row write exhausted its inlining budget and called the run's accessors. Warm the recursive case separately:
  #355's row and kind experiments improved Tree in Quick runs but slowed warmed SelfTree and were withdrawn.
- Share the short scalar loop through `WriteSpan` for up to two strings on AVX-512BW+VL
  (`NinoRuns.ShortRunLimit`; flat objects took it too until their rows had one loop at every count). With the same
  loop enabled on Arm64, against 13992c10, `WriteSpan<Image>` grew from 256 to 2044 bytes and `WriteSpan<string>` from
  236 to 912, and the MediaContent Quick write went from 26.90 to 28.82 ns.
- Keep the outlined nested write for null items until an inline null bypass shows a gain. Against 03384a01
  on Arm64, a null header emitted ahead of the nested call left StackOverflowPage on par in two Quick runs:
  Nino/MemoryPack averaged 0.5849 on both builds (Nino 8.57–8.70 µs before, 8.53–8.70 µs with the bypass).
- Write a class's body once, behind a check of the depth that takes its values by value (`NinoObject.WriteBody`,
  [jit.md](jit.md), "Registers"), not in an arm of its own for the deep case. Outlining that arm in #355 did not improve
  the StackOverflowPage write in either alternating local Arm64 round and gave mixed results for Zoos. The exported
  bytes matched.
  Outlining the oversized flat dispatch body with the cursor passed by value also gave no repeatable improvement
  for StackOverflowPage or Zoos, and PolymorphicClassArray slowed slightly in both Arm64 rounds.
  Branch on each form's own test (`NinoObject.ReadBody`), never on a flag that both set and one `if` reads: the JIT does
  not thread the jump past what lies between (the zeroed local of a formatter whose instance method is called), so every
  element built the flag and tested it. StateSnapshot read, 64 objects that nest: 7 instructions and 3 stack accesses more
  an element, 1.05 of the cycles over ten placements (1.10 in one process), back at the base with two `if` statements
  (Apple M4, .NET 11).
- Advance the cursor with `Reserve` before an unchecked scalar store. The store can then use the returned reference
  without forcing position and capacity reloads after it. In the local Arm64 comparison with LuminPack, this took
  StackOverflowPage from 0.89 to 0.92–0.94 while the other object cases were near parity with their baselines. Both
  libraries' generated writers already batch the page's fixed fields after the list. The scalar reservation also
  serves the type ids in Nino's dense polymorphic run. The Arm64 FullOpts question body shrank from 8,540 to
  8,480 bytes with the final combined changes.
- Check mixed record boundaries in the generated StackOverflowPage writers. LuminPack combines the bounds of
  adjacent strings into one reservation, including Question's title and body and ShallowUser's enum and two
  URLs. Nino already combines consecutive fixed fields and emits individual writes for the strings and
  nullable members. Both descend through typed list formatters, and LuminPack checks its buffer per list element.
  Check the taken string path before tuning a kernel. The page's long ASCII HTML takes the runtime's
  `Ascii.FromUtf16` path, and the Arm64 Tier 1 capture did not include the long Latin-1 fallback. Grouping
  medium strings into wider narrow passes and replacing the 16-character pack with `uzp1` gave no repeatable
  page win. The generated reservation boundary is in `BodyEmitter.Writes.cs`.
  Capture direct string fields once and test the whole positional or keyed run against the free cursor,
  accounting for each string kernel's header and store slack. Include raw nullable maxima and commit only
  the bytes written. Keep getter calls and custom formatters at their original boundaries. Outline the
  incremental-growth fallback: on Arm64, inlining it made Question's Tier 1 WriteMembers grow from 6,228
  to 7,192 bytes. Outlining it brought the body to 4,324 bytes and ShallowUser's from 3,128 to 2,052.
  In two alternating Arm64 pairs, LuminPack/Nino moved from 0.91–0.92 to 0.95–0.96 for StackOverflowPage
  and from 0.95–0.98 to 1.07–1.08 for MediaContent. All exported bytes matched.
  Prove each nullable payload's runtime layout and width before its direct store. `NinoUnsafe.WriteValue`
  clears padding in the host layout. The ordinary nullable formatter still performs the canonical conversion
  when measured offsets differ, including IL2CPP split layouts. The 2022.3 player in #536 caught the missing
  proof in both layout holders, and the CoreCLR regression simulates the mismatched offsets.
  Empty the string contents while retaining the class graph, list lengths and null fields to separate the
  record loop from string work. On Arm64, the full page took Nino 7.95–8.02 µs and LuminPack 7.64–7.71 µs.
  With strings empty, it took 3.58–3.66 and 4.15–4.28 µs. Making all nullable fields present or absent
  left Nino ahead on that graph. Clearing only strings of at least 64 characters also flipped the lead.
  This includes the list and object-framing costs together. The generated object writers still encode a
  Nino type id where LuminPack writes its object marker.
- Name the exact formatter at generated call sites and keep shared `__Canon` helpers out of the per-element loop.
  GenericIntBase's Arm64 Tier1 loop called `NinoWriteCursor.Raw<__Canon, ...>` for four subtype cases.
- Read references directly into their destination slots. Staging a reference in a temporary entry adds a second
  write barrier per pair.
- Keep incremental growth for variable-size flat class runs unless a full-run reservation wins on scattered
  objects too. #355's sizing prepass left SimpleClasses on par and slowed ScatteredItems by 54% in the local
  alternating probe. The fixed-size sealed path can reserve without that prepass.
- Keep the interface writer's array type test until a replacement wins in the whole caller. Replacing
  `is T[]` with an exact runtime type test for value elements in #355 slowed NullableIListInts by about 7%
  in the local alternating probe.
- Recheck short string runs under an alternating warm probe before changing the growth path. In #355,
  caller-driven string growth with short flat runs sent through the per-value loop looked faster in Quick
  but warmed MediaContent went from 34.1 to 35.8 ns. The string change alone gave no repeatable gain.
- Keep the short-run body behind an out-of-line boundary shared with the other run paths. Inlining both bodies
  grew the Arm64 Tier1 string read root from 244 to 948 bytes and the string list reader from 444 to 2,568.
  Keep the formatter loop out of inlined string and flat write callers too. Inlining that loop grew the
  Arm64 `WriteSpan<Image>` from 256 to 2,460 bytes. A second call site for an outlined short writer still
  grew it to 592 bytes. Select the short path inside the existing outlined string or typed-flat write driver
  and keep its cursor local there. Select short string reads inside the cursor entry. Keep the typed flat
  read's short fallback out of line, shared with the depth fallback. Route sparse flat entries directly to the
  sparse writer: letting the cold branch reach dense dispatch duplicated the Arm64 epilogue in
  `NinoRuns.Write<Image>` (22 stack accesses with it, 14 after).

- Write every run of cursor items through one loop (`NinoItemRuns.WriteItems`), the element and where it lies as type
  arguments, and make that loop the compiled method (`NoInlining`), one for each pair of the two. Why: behind a method
  that only called it, the JIT's time budget ended before a base's cases (a chain of 32 types, 16 on .NET 8, stayed a
  call an element), and one compiled loop for several shapes shares a profile: with the keys told apart inside it, 850
  values of eight subtypes took 5,500 or 12,100 cycles, depending on which dictionary was written first (M4). A shape
  that has no free entries has no test for them either: 10 cycles an entry of two short strings against 12.
- Let a read return the next item's address, never the bytes left that the caller subtracts from the ones before. Why:
  the next address then waits for the length, the length for the stores of the last item, and x64 kept three of these
  on the stack. Evidence: `GenericSealedClassTupleBase` read 34,330 to 32,041 ns on Haswell, its item reader 695 to 599
  bytes.
- Let an element's write be total: it asks for its room once, by a constant, and grows where it stands, by value. The
  loops before it sized an element, tested the room and wrote it, or wrote until the buffer was full and wrote the
  element again: two copies of each body in the method, and a string read twice, which another thread may change
  between the two. One copy halves the locals a body brings (the JIT stops inlining at 512).
- Find the room for a whole row once where every body has one size (`NinoItemRuns.WriteFixedRow`, whose item `Fitting`
  asks for nothing), and send a row that may not fit to the loop that asks per element: growth stays in one place. Why:
  an element then costs no compare, and no count of the free bytes either: what is left is found behind the loop, from
  where it ended, while the cursor holds the element's own room, which a called part of a wide class hands on. Only
  where a body's longest form is its only one: a body that asks for more would use up the room of those behind it. Ask a
  type (the marker `INinoFixedBody`), never two sums over the parts: they took a class of 64 members past the JIT's 512
  locals (rows of 32, .NET 11, local M4: 235 -> 750 ns for raw members, 974 -> 1,215 for ints and strings). Keep the
  first use of another loop's address out of the hot method: it initializes the type that holds it, a call every row
  saved five registers for. Evidence: `BclArray32` (32 classes of 52 raw bytes) took 1.02 to 1.13 of the time before
  #631 on runners with a check an element. What is left are the stores: the presence byte and a first block of 4 bytes
  in one 8-byte store took 0.87 (M4) and 0.89 (x64 under Rosetta) of it in a trial, but that is an item of its own,
  which the generator would have to choose. Not done. Where the stores of a body are the limit already, taking the check
  away gains little, and one CPU took longer: `Box<long>[]`, five stores an element on x64, took 900 ns on EPYC 9V45
  (Zen 5) against 800 with the check, and 898 in the loop before #631, which had none either (runs 52902051269,
  52456111229), while four other CPUs took 0.88 to 0.99. All three loops hold the same five stores, in the same order
  at the same places, and one `add` for the cursor, and the new one takes no more cache lines than the one with the
  check. The cure is fewer stores (vectors-copies.md, "one block copy"), not the check put back.
- Keep such a loop a method of its own, however short it is: inlined into the write that calls it, it starts as deep as
  its caller stands, and the JIT inlines 20 levels. A `byte[]` result or a list in a list puts it 5 to 9 levels further
  in, and the copies in its elements became calls. Evidence (.NET 11, local M4, of its own -> in its caller): a
  `List<FixedClass>` to a `byte[]` 56 -> 356 ns, `List<List<FixedClass>>` 48 -> 214, `FixedClass[][]` 52 -> 150, where
  the top-level write of a short row won 1 to 3 ns. Time a case's `byte[]` form and one in a nested list, never the
  top-level write alone.
- Leave the caller of such a loop nothing but the call: hand over the bare cursor (`Writer.FreeSpace`, `UnsafeSetFree`)
  and let the loop's method write the count. Why: in a list of lists the caller stands where the JIT stops inlining (20
  levels, or the budget), and each small helper left there (`CreateSpan`, `WriteLength`, `UnsafeFree`, a property of the
  writer) is a call for every inner list; a span that a constructor's call builds goes through memory, two stores and
  then one load over both, which waits for them. Evidence (8 lists of 4 `FixedClass`, .NET 11, local M4; count and span
  in the caller -> as now; before #631): `List<List<>>` 58 -> 29 ns (70), `Stack` 57 -> 29 (70), `ObservableCollection`
  50 -> 32 (45), `Queue` 49 -> 31 (42), the last two 43 and 40 while the two seams went through the writer's properties
  instead of its fields. Count the levels below a helper too: with one forwarder less above the wrapper that every item
  shares, `WriteLength` and `UnsafeFree` were inlined and left their own leaves as calls, `List<List<>>` of a class with
  a string 70 -> 77. Read the failures (`too deep`, `inline exceeds budget`: jit.md) in the benchmark method's own
  compile, one level deeper than the interceptor it inlines.
- Send a row through its elements' own loop (`HasRunLoop`) only where that loop is another one (a polymorphic base's, a
  class's of strings, a pair's or a tuple's with a string), never because the elements are collections: a row of lists,
  or of pairs and tuples that hold them, is written value by value where it stands, and lists, arrays and groupings have
  no `HasRunLoop`. Why: such a loop stays in its caller, so every forwarder on the way to it is one of the 20 levels the
  JIT inlines, once more for each collection in another. Over the pair's row, the pair's run, the list's run and the
  nested loop, the copy of an inner list's bytes stood at level 21: two to five calls a list, and those that take the
  writer's address keep all of it in memory. Count the levels before adding one: a class member's collection starts at
  8, a collection in a collection costs 4, one through a hook 6. Evidence (32 of each, before #631 -> with the hooks ->
  without; .NET 11, local M4): `KeyValuePair<int, List<int>>[]` 66 -> 100 -> 42 ns, with `List<string>` 191 -> 297 ->
  127, `List<KeyValuePair<int, List<int>>>` in a class 121 -> 106 -> 43, `List<List<int>>[]` 157 -> 327 -> 86; the first
  one's stack accesses 116 -> 108 -> 9, on x64 149 -> 126 -> 26. The price: a dictionary's lists behind
  `CachedFormatter<T>` (types generated code cannot name) are a virtual call each again, not one a run: 132 -> 67 -> 123.
- Put what a loop does otherwise for some items into an item that wraps theirs, never into the text every item shares: a
  local, a second `return` and 60 bytes of IL in `WriteItemsInline` for rows of one size cost the methods that inline it
  for other items their last inlines (x64: a generic base's body with a `(int, string)` 2,168 -> 2,524 bytes, 91 -> 138
  stack accesses).
- Write a row of bodies that are no items (a record: its constructor makes it, so it has no chain) in one outlined loop
  on a writer of its own (`NinoRuns.WriteEach`, `INinoCursorBody`), put back once behind the loop. Why: through the
  caller's writer each element loads and stores the position and the free bytes three times, every load waiting for the
  store before it. Evidence: `RecordArray1000` 8,832 -> 5,442 cycles, 32 of them 331 -> 189 (local M4). Give that loop
  the row's shape as a type (`Packed<nint>`: no stride, no test for free entries), which is worth 10 % (6,043 against
  5,443), and never a shape over the element's class: a type argument that holds `__Canon` turns the shape's members
  into run-time lookups (6,721).
  The loop of pairs and of dictionary entries whose items no other loop takes (`NinoItems.WriteMixedValues`) is one of
  these too, its type arguments the items' formatters, never the pair's (a class among them makes each write a call
  through a register): a `Dictionary<int, List<int>>` of 32 took 0.84 of the keyed run it had. Two forms lost: the same
  loop inlined into its caller, one level more (1.1 to 1.7 times as long in a class), and one compiled loop for each run
  of a pair's array (a call and a copy of the writer, 3 to 6 ns: three pairs took twice as long).
  Hand back what the loop changed and nothing else (`Writer.ReturnTo`: the position and the context). The depth and the
  regions held the last two registers a call leaves alone, and each list's source and count went to the stack: three
  lists under strings 12.0 -> 9.3 ns. And give a loop no writer of its own where a body ends in a call that takes the
  writer's address (a class's, for the handler of a subtype): it stays in memory (67 stack accesses for 11) and costs
  its moves. Such values take the loop of values on the caller's (`NinoRuns.WriteLoop`, with the key in front):
  `Dictionary<string, SomeClass>` of 3 values 23.4 -> 17.0 ns, of 1,000 3,171 -> 2,841.
- Write text of up to 16 one-byte chars where the element is written, and give the rest leaves: `WriteShortUtf16` for
  short text with a char above U+00FF, `WriteMediumText` up to 63 chars. A leaf takes the destination and the string and
  returns its bytes. Why: the general writer saves ten registers on entry, more than such a text takes to write, and an
  argument more (the free bytes) or a span as the result keeps two registers more across the call. Evidence:
  `NestedStringLists` 5,833 -> 5,206 cycles with the size as the result; one more forwarding method in the inlined path
  took `TaggedUnionArray` from 4,096 to 5,062 (local M4).
- Write a run's count where the loop holds its cursor (`WriteRow(ref first, count, counted, ref writer)`, `counted` a
  constant at each call), never through the writer in front of it. Why: the loop first loads the position that the
  count's write has just stored, and waits for that store; a body of short runs does so for each of them. Evidence:
  `LockstepFrames` write (80 runs of one or two values) 1,863 -> 1,726 cycles, `StateSnapshot` 1,891 -> 1,818 (local
  M4). The first form gained nothing: one shared caller (`NinoCollections.WriteSpan`) still wrote the count itself.
- Let the raw parts of an element move a constant offset and the position itself only what the data decides
  (`NinoReadCursor._at`): one check sets their bytes aside (`Hold`), every load has a displacement, the position moves
  once an element. Why: with a step per part each load waited for the step before it, and the next element for all of
  them. Evidence: held objects of four parts (`ObservableClassRefill`) 4,088 -> 2,623 cycles (local M4). The JIT carries
  no constant through a join or around a loop, so the offset becomes a step where a part's paths took different sizes
  (`Settle`) and at the next element (`Begin`).
- Keep one cursor for all elements of a read loop, and what an element left must give back as a `long`. An `int` the
  JIT merged with the cursor's own field and moved twice an element, and each step of the bytes left waited for the
  moves: `ObservableClassRefill` 3,077 -> 2,457 cycles, with one conversion more an element.
- Check a presence byte (or a type id) together with the raw parts behind it (`NinoFlat.ReadObject`,
  `Typed.UnsafeRead`). With the one cursor above: `SimpleClasses` read 56,147 -> 54,593 cycles, `NullableStrings`
  15,789 -> 14,418, `LockstepFrames` 7,057 -> 6,773 (local M4).
- Pass a struct without fields (a formatter or an item, there for its type) behind the other arguments of an outlined
  method. Why: CoreCLR on Linux x64 passes one on the stack, in front of whatever comes after it; Windows x64 and Arm64
  give each a register of the few the real arguments need.
- Compare a run's depth once (`NinoObject.IsDeep(ref Writer, int)`): the smaller of the two limits, folded to one
  constant, decides that both hold. Two instructions a run instead of six, before a loop of one or two values.

## Empty collections and shared helpers

- Write fixed-width linked rings and immutable hash buckets directly into one reservation. Keep the linked-list
  version check across reservation, and use the same slot bound for a bucket's first value and additional
  immutable-list nodes. The final alternating Arm64 probes had base/candidate ratios of 1.09–1.10 for the linked
  list, 1.11–1.19 for the immutable hash set and 1.11–1.14 for the immutable dictionary. Count a chain's nodes first
  only where it is short or its values are wide: up to 32 values of a stack, and all of them where they are wider than
  16 bytes, are counted and filled in from the last place (4 `int`s 18 cycles, 50 through a chunk), other chains
  followed once ([nodes.md](nodes.md), "Count a chain first only"), since counting first walks every node twice (it
  roughly doubled ImmutableQueue's and ImmutableStack's write times and slowed a concurrent stack of padded pairs by
  15–19%). A chain written forwards needs no count: its values go into the writer's free space and the count is patched
  after (`NinoNodes.WriteFixed`).
- Give the immutable hash bucket walk a static stride and write a verified left leaf without a recursive frame.
  The Haswell Tier1 listing of `WriteBuckets` at 0c096217 already inlined the node's value store. It used
  six saved registers, a 40-byte stack reservation and an inlined recursive step. Bypassing the leaf frame
  reduced the warmed local set from 5.05–5.10 to 4.10–4.11 µs and the dictionary from 5.00–5.11 to
  4.03–4.18 µs, with both faster than feat. The bound still applies to the leaf, the parent and every
  collision-list item. Arm64 stayed on par with 0c096217.
- Do not bring back a tree walk that fills chunks. #355 had carried the count in and out of each recursive frame, saved
  it and the continuation when the chunk filled and taken a left leaf without a frame, which moved SortedSet from
  0.56–0.57 to 0.90 against LuminPack, SortedDictionary from 0.67–0.68 to 1.06–1.07 and ImmutableSortedSet from 0.85 to
  1.30. The recursion into one reservation replaced it for elements of a fixed size (next bullet), the walk that keeps
  its ancestors in a row on the stack for the others ([nodes.md](nodes.md)): there is nothing left to suspend.
- Reserve the full wire span for a fixed-width tree and keep the count check on each output slot. Separate null
  leaves from AVL sentinels so red-black recursion only tests null, and let a node take directly into an in-place
  slot. A whole-tree version that still took each element into a local lost to the chunk walk. With direct stores,
  the final local Arm64 #355 ratios against LuminPack were 1.21–1.23 for SortedSet, 1.35–1.41 for SortedDictionary,
  1.51 for ImmutableSortedSet, and 1.98 for ImmutableSortedDictionary. The exported payloads matched. Check mutable
  tree versions across the reservation and walk, since growing the writer can call a custom pool. A synthetic
  string-set write stayed within 2% of the base; the ImmutableList<int> timing varied between rounds. Every tree is
  written so now, at any size (`NinoTreeWalk.WriteSubtree`; the numbers are in [nodes.md](nodes.md)).
- Bound every red-black output slot, or bound a known group of consecutive slots before writing it. A successful
  left descent proves nothing about the length of the right chain, and a final count or version check comes too
  late to protect the reservation. LuminPack's binary `WalkRedBlackValue` also checks output through its span
  indexer. Its `WriteIntegerTree` belongs to the JSON writer.
  Check a proven left leaf and its parent together, then join the common parent store. In four alternating local
  Arm64 pairs, this moved SortedSet's LuminPack/Nino ratio from 1.216–1.217 to 1.227–1.232; SortedDictionary was
  mixed. Packing the pair into a single scalar store gave no repeatable gain over the shared parent store.
- Keep the left-leaf shortcut in the fixed write. Arm64 FullOpts inlines the node's take into field loads and stores. A
  direct offset walker without the shortcut, including the version that reserves the
  parent slot on descent, lost in both local A/B rounds. A 128-reference inline stack emitted
  `CORINFO_HELP_CHECKED_ASSIGN_REF` for dynamic pushes. Using constant slots for the first 16 depths also lost.
  Keep the tree read-only throughout serialization: Morris traversal temporarily changes child links, which
  concurrent readers can observe.
- Give fixed-width tree writes the verified layout's offsets as individual static readonly scalars. Tier 1 can
  fold them into immediate field displacements. Pass the current and last reserved byte by managed reference,
  and return the advanced cursor. Start at the last byte of the count header so both references stay inside the
  reservation even for an empty tree. Check two slots before storing a left leaf and its parent.
  Inline the item copy into the destination by reference. Returning it by value introduced two stack accesses
  per store in the first Arm64 Tier 1 experiment. Measure recursion inlining separately from frame size.
  For #355, `NoInlining` removed the duplicated loop but slowed the mutable dictionary write, and
  `AggressiveOptimization` also slowed the mutable writes. The four-argument cursor with inlining enabled
  retained immediate offsets and reduced the local Arm64 SortedSet frame from 112 to 64 bytes. With four
  alternating pairs, LuminPack/Nino rose from 1.23–1.24 to 1.38–1.51 for SortedSet, 1.55–1.56 to 1.62–1.63 for
  ImmutableSortedSet, and 1.97–2.03 to 2.14–2.29 for ImmutableSortedDictionary. SortedDictionary was mixed
  (1.40–1.50 to 1.42–1.62), with Tier 1 showing both single and duplicated loops across dumps. Validate the
  Haswell frame and loop separately. The 251 exported files matched `origin/feat/storage-layer`.

- Route ordinary class runs to the shared `NinoRuns.ReadLoop`. Pass large cursor structs by
  reference at outlined boundaries and use a local for the loop. SysV x64 passes structs larger than 16 bytes
  on the stack. Check callers that construct their own reader for address exposure when changing this boundary.
  Check SimpleClass's Arm64 `__ReadTop` when outlining the dictionary formatter's string refill: an earlier
  ref-reader shape moved it from 30 to 98 stack accesses. The #355 x64 listing split the pooled leaf and log-event
  loops out of `ReadClasses` into a second `ReadLoop` call that took the reader by ref and the stride as an argument. Check that
  `ReadClassElements` inlines the loop with a constant stride and that flat and polymorphic runs still take their kernels.
- Make a new list or array of classes in the formatter and call only the run, with the reader by reference
  (`NinoRuns.ReadReferences`, #587). The formatter knows the element type, so both allocations take constant type
  handles. In a method shared over every class they are dictionary lookups, and a reader or a `NinoRun` copied into it
  is zeroed and written back per collection, which a list of one or two items pays in full. Keep one run call per path:
  in the Arm64 Tier1 comparison of `e29ec7f4` to `5eeb4560` an inlined array preparation duplicated it at four sites,
  so reopening an existing collection stays one cold call (`ListFormatter.Reopen`, `NinoElements.Reopen`) before the
  same run call. x64 listings: the class run of a list went from 1,112 to 524 bytes, `ICommandFormatter.__ReadRun` from
  2,317 to 1,881 with nothing zeroed, `LockstepFrameFormatter.ReadBody` from 607 to 426. Local Arm64 minima:
  LockstepFrames 0.94 of the base, polymorphic lists of 0, 1, 2, 8 and 64 items 0.90, 0.94, 0.95, 0.96 and 0.96,
  SimpleClasses and MediaContent on par. On x64 the loop itself then paid for the reference: a Haswell read
  `LeavesInPlace` in 976 ns against main's 861. So the run takes the cursor alone in a local where the bodies allow it
  ([jit.md](jit.md), "Copy only the cursor"), which costs short lists nothing: local Arm64 reads of 1, 3, 32 and 1,000
  leaves in place (each with up to 24 ints) went from 0.99, 0.89, 0.81 and 0.79 of main's speed to 1.06, 1.04, 1.13
  and 1.05, and from 107 instructions a leaf to 71 (main 85).
  Strings go the same way, and say with `fresh` that an array or a list made for the read has only empty slots
  (`NinoKind.ItemRows`, which both entries ask). Before, a new `string[]` took a
  `NinoRun` on the stack, a forwarder and a loop with its stride in a register, and only a list nobody could see yet
  skipped the test of each slot. Local Arm64: 3 instructions a string less (`AsciiStrings` 121,820 to 118,762,
  `Utf8MixedStrings` 347,073 to 345,012, `NestedStringLists` 139,222 to 138,023), the methods of a `string[]` read from
  1,716 to 1,088 bytes, an inner `List<string>` from 410 to 271 instructions; cycles level, since four fifths of such a
  read are the allocator's.
  Make a derived list there too, by its own constructor or factory. One that holds itself is made once a level, most
  levels are leaves without elements, and the struct that nests it is not generic, so it knows both types where a
  method shared over classes looks them up. Evidence: `SelfTree` (5,461 lists, 4,096 of them empty) read through two
  shared calls a list took 1.18 to 1.53 of main's time (run 53030401559). Without them and with the next bullet's
  depth test it runs 992,139 instructions, before 1,511,755, main 1,134,937; on x64 under Rosetta 1,651,904,
  2,854,270 and 2,011,467 (local counts). The ways to open a list stand in an inlined method of their own
  (`ListFormatter.OpenReferences`), for the stack of unoptimized code alone ([vectors-checks.md](vectors-checks.md),
  "Keep a path of its own").
  Open: on EPYC 7763 (Zen 3) that read still takes 1.13 to 1.14 of main's time, and on no other CPU (0.82 to 0.97). Do
  not look for it in the listing again. For AVX2 an empty list runs 62 instructions, 13 conditional branches, 3 calls
  and 23 loads and stores against main's 79, 15, 4 and 30; an inner one 91, 6 calls and 29 against 118, 7 and 41. Both
  test a list's length twice and the end of the loop once, both recurse one call a level (7 levels against a return
  predictor of 32), and neither stores a vector a narrower load reads: what main copies, the reader, this one passes by
  reference. An EPYC 9V74 whose VM hides AVX-512 runs the same code in 96 to 99 us against main's 113 to 120. Its time
  on the 7763 goes by the process (102 to 148 us, main 102 to 123, equal at best), which points to addresses, the
  branch predictor's or the heap's; `SelfTreeProbe` is there to tell them apart, run against main.
- Inline the levels a depth test only counts, and keep the test against the limit and the stack in one cold call
  (`EnterStruct` and `EnterChecked` of `Reader` and `Writer`). Why: a collection that holds itself opens a level for
  each of its lists, and below `NinoDepth.Checked` no level can be refused, as `MaxDepth` is never under 128 and the
  stack is asked only from there on. The cold part stays `NoInlining`, since `StackLeft` measures from its frame.
  Evidence: `SelfTree`'s write, which nothing else changed, went from 408,632 to 301,127 instructions (main 448,187),
  on x64 under Rosetta from 663,738 to 426,440 (main 730,606); its read ran 9 and 15 % fewer. Each place that inlines
  it grows by 40 to 85 bytes (local counts).
- Read the new objects of a flat class in a loop of their own with the body inline (`NinoItemRuns.ReadRun` runs the one
  loop, `ReadItems`, over `Held` for slots that hold an object and over `Made` for empty ones; the loop that meets
  the other kind of slot hands over to the other). Why: one loop had the body inline only for held slots, so every new
  object was a call that saved eight registers and spilled around its strings, and a new list has only empty slots.
  Evidence (`OrderBooks`, #587): a
  Haswell read it in 299 us against main's 267; Linux x64 Tier1 per order now 166 instructions, 54 memory operands, 22
  stores and 6 calls (main 157, 58, 25 and 6), where the one loop called a method of 324 instructions and 53 stack
  accesses per order; local Arm64 cycles, 1,000 orders new from 0.95 to 0.98 of main's speed, 1,000 items in place
  from 1.45 to 1.89. Slots filled and empty at random read 6 to 12 % slower than through the one loop, at main's speed
  or above.
  Tried and dropped: both bodies in one loop (87 stack accesses, 1.6 times the time on scattered items), a third body
  for a run's leading empty slots only; a test of the body's size before the store for a body that never leaves, and a
  branch per run, neither faster.
  Inside the body (`NinoItemChain`), take a string member's slot after its decoder returned (`ReadMember`): named
  before, the address lives across the string's allocation, a store and a load per string on x64 and the last
  callee-saved register on Arm64.
- Move one position through a run's bodies (`NinoReadCursor`: the byte and the bytes left, moved in place by every
  part, a nested body and a frame included), and check the bytes of an element's raw parts once
  (`INinoReadItem.FixedBytes`: set aside before the first part, so a string sees the bytes left without them). Why: a
  sum of the parts' sizes is one value more to keep across each string's call and a test of its sign after it, and every
  raw part had a length check of its own. A cursor per frame inside another passed the 20 levels the JIT inlines, so
  its address went to calls and the position lay in memory. Evidence: `OrderBooks` per order, Linux x64 Tier1, 166 ->
  123 instructions and 54 -> 39 memory operands, 22 -> 15 of them stores (main 157, 58 and 25); 100 keyed structs of
  `{int, string}` read in 1.31 times the time with a cursor per frame and in 0.93 with one (0.82 of main's; local M4).
  Two traps: only the read that sets the raw bytes aside may enter a chain (`NinoReadCursor.Hold`; an unchecked part
  called by the loop read past the end), and the loop returns where an element that left it began, never where its
  read stopped.
- Check a run's room once per element: the constant space of all its parts, a string's at its longest short form, then
  write them at an offset from one position (`NinoItemRuns.WriteItems`, `INinoWriteItem.WriteSpace`); a long string asks
  for its own and moves the position. Why: a size per element before its write walks every string twice, and a check per
  string is a compare, a branch and a position to store. Evidence: 100 `{int, string}` classes with strings of 8 to 16
  characters, x64 AVX2, 46 instructions and 2 stack accesses an element (main 66 and 7); classes of 4 to 12 strings
  0.78-0.89 of main's time, keyed and version-tolerant ones with strings 0.46-0.76, `OrderBooks` 0.86 (1.03 with a check
  per string; local M4).
  Keep the encoder of long text behind a call of its own: one encoder with a compare more made short strings 4-5 %
  slower.
- Count the elements of a run that starts inside its entries (a pair's member, a set's value); never compare with the
  address one entry after its last. Why: an array owns only 8 bytes after its last entry (4 on 32-bit), so from an
  offset of 8 on that address is the next object's, and a collection in the middle of the run (a growing buffer, a
  getter, another thread) moves the two by different distances: the loop stops early or runs past the array.
  Evidence: writes of pairs with a string and of sets under load, a wrong run or a crash in 173 to 1,602 runs, none
  once they counted; the write loop takes as many instructions either way. A row, which starts at its first element, may
  compare with its end. Test it with an object pinned behind the entries and a compacting collection from a getter
  (`FlatTests.ASetsRunEndsAtItsLastEntryWhileTheHeapMoves`).
- Write an array of a class whose body has one size into an array of the exact size: count the elements that are not
  null, allocate, store (`ArrayFormatter`; an element lost during the write is rejected). Why: the scratch
  buffer's bytes are copied once more into the result, and every element checks the room. Evidence: `FixedClasses`
  986 -> 702 cycles (LuminPack 758; local M4), x64 25 -> 16 instructions and 6 -> 4 stores an element; the copy was
  18 % of a Haswell's samples. Not for bodies with strings: the count would read every string.
  Search the references for null as numbers, `Unsafe.As<nint[]>(values).AsSpan()`, never as an `object[]`:
  netstandard2.1's span compares the element types and threw `ArrayTypeMismatchException` for every such array, which
  only the netstandard2.1 run of the suite shows.
- Read a run of one value through the single value's read, unless the run's own loop is inlined where it is read
  (sealed classes of raw members, told apart by the marker `INinoFixedBody`). Why: the kernels' entry costs more than
  one element saves. Evidence: one new element 0.85-0.96 of main's time and one held 0.62-0.94 on .NET 11, 0.74-0.95
  and 0.60-0.87 on .NET 8 (local M4). From two on the kernels win for sealed classes: three
  elements through the ordinary loop cost 8-33 % into existing objects.
- Open a list that is read into in place where its element type is known (`ListFormatter.Fill`,
  `ListAccess.SetCountOverwritten` when it shrinks or keeps its count), and compare an array's length before calling
  `NinoElements.Reopen`. Why: the shared opener looks the type up and is a call, for nothing when the count stays.
  Evidence: a held list of one class 1.09 -> 0.71 of main's time on .NET 8, an array of the same length 27
  instructions less (local M4).
- Give a read or write loop with prefetching its own reader or writer, out of line (`NinoRuns.WriteScattered`), never
  the caller's by address. Why: an address that goes to a call keeps the position in memory in the other arm too.
  Evidence: 1,000 events wrote in 1.22 times the time with the arm in the loop's method (local M4).
- Cache exact collection-type comparisons in a readonly field per instantiation. The Arm64 Tier1 listing of
  `e29ec7f4` called `CORINFO_HELP_TYPEHANDLE_TO_RUNTIMETYPE` from shared dictionary and list reads. Keep the
  fresh dictionary block's insertion eligibility and fill behind one call, after the caller takes the bounded
  payload. The old branch exposed the eligibility check and both fill paths in the dictionary formatter.
- Pass the plain-collection fact from the exact formatter. Shared list allocation and dictionary reads at
  `47d641d4` still called `CORINFO_HELP_GET_NONGCSTATIC_BASE` on Haswell. Select an exact list formatter
  after resolving the original registration so an open user formatter keeps its priority. Keep the
  derived-type lookup on the allocation path.
- Keep short reference reads on the existing run path. In runner A/B 48580888958 the short-inline experiment
  `608eaeca` put SimpleClasses at 0.85 of main on 9V74, TolerantClasses at 0.88 on 7763, and MediaContent
  and StackOverflowPage at 0.90–0.92. The branch reverted it in `09e04768`.
- Keep dictionary cursor dispatch on the dictionary's closed formatter type. Use the string type supplied by
  the formatter binding in the fill and link kernels; for a value-type key the kernel can then have a fully
  known instantiation. The Linux x64 listing at `34a1357b` showed 53 stack accesses in `ReadNewStrings`
  for ten int/string pairs, with runtime handle lookups at each step of `FillAndLinkCursor`. A fresh,
  fully sized dictionary with a default comparer can use the cached hash plan; a seeded or clamped table
  still needs an instance eligibility check.
- Use the ordinary reader for typed flat runs shorter than four elements when no generated dispatch loop handles
  them. The two-image list in MediaContent paid setup for both the flat-call wrapper and the typed item chain.
  Keep the flat reader for longer runs and the existing sealed (from two elements, above) and polymorphic paths.
  Retesting a limit of two against `d1e5a66c` on Arm64 Quick gave MediaContent 111.6 ns
  (Nino/MemoryPack 0.663), against a baseline repeat of 106.4 ns (0.632).
- Keep the signed length test before collection preparation. Folding it into the unsigned payload check for
  one-byte minima gave MediaContent 106.9 ns (0.638), against 106.4 ns (0.632) on `d1e5a66c`.
- Give string-list reads the input reference and length. Inline the dense list's existing decoder loop when
  restoring the main read path. At `af22ff40`, MediaContent had a list wrapper and a loop call for Persons.
  Inlining only the wrapper took 116.2 ns versus 116.4 ns in the local Quick run. After inlining the fresh
  string decoder, inlining the shared list loop brought 108.6 ns to 106.4–106.7 ns with MemoryPack at
  167.5–168.1 ns and 952 B allocated throughout. Local Arm64 evidence. Keep the outlined loop for the other
  storage shapes, and check the callers on the runners.
- Write the zero count of an empty raw dictionary without entering its out-of-line pair loop, keeping the reservation
  shared with non-empty dictionaries. Evidence: the Arm64 probe saved about 7–9 ns on empty dictionaries at both output
  offsets, with the non-empty controls on par. Arm64 only; x64 unmeasured.
- Skip entry-view lookup after the same zero reservation for raw hash sets. Evidence: the Arm64 probe saved 5–7 ns,
  with dense and sparse non-empty sets on par. Arm64 only; x64 unmeasured.
- Return once for an empty hash set read after creating or recycling its destination. Why: it keeps reuse and comparer
  setup intact and removes the repeated zero tests before capacity and fill. Evidence: the local Arm64 probe saved 6–8
  ns on empty reads with unchanged allocations; the formatter shrank from 424 to 416 IL bytes. Arm64 only; x64
  unmeasured.
- Ask for no pairs in front of the call that makes and fills a new map, not inside it (`NinoDictionary.ReadNewCursor`),
  and make the empty map in a short call of its own (`CreateEmpty`, `CreateEmptyGuarded`). Why: the filling method
  saves every register its loops need before its first test, while the map's constructors inline are paid a second time
  from the budget of each body that reads a map. Evidence, an empty `Dictionary<string, int>`, cycles over main's on
  Arm64 and on x64 under Rosetta (local): asked inside 1.18 and 1.60 (1.44 to 1.67 of the time on runners, run
  53030401559); made inline 0.96 and 0.98, but the reads of `FrozenStringIntMap32` and `ReadOnlyStringIntMap32` then
  left `MapEntry`'s offsets and `Reader.ReadElements` calls (`asm.py --inline`); made in the short call 1.09 and 1.11
  with the caller's reader on the stack, 0.96 and 1.00 with it in registers ([jit.md](jit.md), "Registers": the calls
  that never run). Return the map from every call that makes or fills one, with the bytes read in an `out`, and never
  hand out the slot's address, not even on the refill's branch (`ReadCursor` in `DictionaryFormatter`): one address
  taken on a block that never runs kept the local slot in memory, six stack accesses on the empty path, a store read
  back among them. Runners had the empty map 2 to 4 ns behind main on every CPU (run 53214501486). Cycles over main's
  before and after, local, x64 under Rosetta: 1.26 and 1.18 in two runs, then 1.05 and 0.99; Arm64 0.95 both times, so
  this Mac does not show the loss there. Removing only one of the two addresses was not enough.
  `Dictionary<int, int>`, made through `MergeDestination.Create`, went from 1.32 to 0.96 on Arm64 with the same change
  (1.03 on x64 both times), maps with pairs and as members stayed level. Keep passing string maps their comparer, for
  no pairs too: letting the constructor choose it was about even with `int` values, but took about 80 instructions
  more with reference values (by reading: shared code looks up the type to cast the chosen comparer to): an empty
  `Dictionary<string, string>` on Arm64 took 1.44 to 1.50 of main's cycles, against 1.04 to 1.07.
- Share the actual presizing clamp in `NinoElements.Capacity` and keep the cheap eligibility tests at the hash set and
  dictionary callers. Why: a shared inline branch shortened the two callers by 10 IL bytes but added a 14-byte helper,
  for nothing measurable. Evidence: the Arm64 listings kept their sizes, only the x64 set listing shrank (6 bytes), and
  the local A/B showed no repeatable throughput gain or allocation change.
- Ask whether a hash set is filled directly in one helper that every read with the elements' bytes in hand calls
  (now `NinoEntries`' one test, `HashTables.CanInsert` through `INinoHashTable`, before the fill: the entries filled
  through their run, then `HashTables.Link`, for new and cleared sets and dictionaries and every element kind;
  before #355 step 4 a raw-only `HashTables.TryFill`/`TryRefill`), never as a condition written again at each path.
  Why: the raw path gained the refill in 6adc0647 while the slot path
  (raw `T?` whose slots are memory) kept its own copy that knew only new sets, so a `HashSet<int?>` read into was added
  one element at a time with its buckets walked. Evidence: with the one helper, 1,000 `int?` read into an existing
  set took 2.22-2.29 us against 4.35-4.58 (local Xeon, AVX-512, processes alternated, three rounds); `ReadSlots` grew
  from 348 to 413 bytes, no other listing changed.
- Keep the element loop inlined in the run write (`NinoRuns.WriteLoop`; `NinoElements.Write` when this was measured),
  never in a helper of its own, and call `NinoRuns.Write` from the queue's variable-size path: the stride
  (`NinoKind.Stride`) is a constant of each instantiation, so the block check folds away. Why: where an
  element writes a collection of its own type (a tree), the JIT did not inline the helper, and every level paid one
  more call. Evidence: e4064404's `WriteItems` showed in the Tier1 listings of `SelfTree` as a call from both `Write`
  and `ListFormatter.Serialize`; the runner A/B of the rc.10 review head against main measured SelfTree serialize at
  0.84 to 0.86x on EPYC 9V74 (both jobs) and about 0.9x on other x64 CPUs; with the loop back in `Write`, asm.py
  showed no method worse than main. The queue's empty-tail test went with the helper (a local guard was on par).
  #355 put the dense recursive path through `NinoRuns.WriteLoop` again (2595830a8 and 54b2b7090).
  Keep the dense reference loop directly in `NinoRuns.Write` and the stride/key/free-entry loop for sparse
  storage. Check the formatter's nesting trait before the sealed-type test. In the follow-up x64 listing,
  `SelfTree`'s list writer still had 28 stack accesses (main 15), with
  `NinoCursor.Own` outside the inline budget and shared generic static-base calls.
- Keep the existing count reservation in the shared enumerable loop until a broader win is measured. Why: writing a
  known count before enumeration avoids carrying its patch position but does not remove a store (`ReserveInt32` itself
  writes no value). Evidence: four default-JIT M4 pairs favored small offset-one integer collections, while larger,
  unknown-count and reference-element cases were mixed; restricting eager counts to the existing local-writer type rule
  did not broaden the win. Allocation stayed at 32 B for the counted wrapper and 48 B for the iterator. Wire and round
  trips matched at offsets zero and one; the first candidate passed 124/123 targeted .NET 10/8 tests including a
  wrong-count probe. Shared loop IL grew from 93 to 109 B, or 125 B with the type gate; the integer helper grew from
  1,116 to 1,220/1,240 Arm64 FullOpts bytes and 890 to 1,074/1,057 emulated x64 bytes. Both candidates were withdrawn.
  Arm64 only; x64 unmeasured.

## Queues, stacks and sorted lists

- Use CoreLib's observation snapshot for a concurrent queue and wait for published slot sequences before
  copying. The final raw single- and multiple-segment Arm64 probes improved 4.3× and 5.6–5.7×, and the padded
  pair queue improved 4.3–4.5×. For a concurrent bag,
  reverse the order of its frozen rings in the destination and copy each ring head first. Keep buffer growth
  and arbitrary block formatter calls outside the freeze. Use the existing block kernels for a complete
  map, with a mapped scalar tail. The warmed raw and padded-pair bag probes improved 10.7–11.7× and
  8.6–8.9× in the final local Arm64 check.
- Write the two fixed-stride queue runs with a reference and count. Why: the validated ring already bounds both runs,
  and their shared reservation covers both destinations. Evidence: four local default-JIT rounds with a duplicate
  baseline showed a gain for one integer and for 64 contiguous or wrapped integers, with zero allocations; wrapped
  `DateTimeOffset` and the integer working sets immediately below and above 64 KiB were on par. The queue formatter
  grew from 205 to 209 IL bytes; the integer caller fell from 3,024 to 3,004 bytes on Arm64 FullOpts and from 2,535 to
  2,445 bytes on x64 cross-JIT; the `DateTimeOffset` caller grew on Arm64 (2,236 to 2,284) and shrank on x64 (1,969 to
  1,934). The wire and 577 generated files matched. Arm64 only; x64 unmeasured.
- Build a `BlockingCollection<T>`'s (and a `ConcurrentQueue<T>`'s) queue from a rented array through
  `RentedItems<T>`, a sealed `ICollection<T>` that is its own enumerator, out of line with a local reader
  (`NinoGather.ReadStaged`);
  never through an `ArraySegment<T>` of it, nor inlined into the formatter. Why: the queue's constructor enumerates its
  argument through `IEnumerable<T>`, and a segment's enumerator is a boxed struct that checks its range per item;
  inlined, the try/finally and the constructor grew every caller. Evidence: 89738283 (segment, inlined) grew the read
  from 932 to 2,291 bytes and 3 to 65 stack accesses and was 0.93x of main on x64 in runs 43041103376 and
  43151569585 (floor 0.98), on par on Neoverse-N2; the run form compiles the caller to 284 bytes and allocated
  8,768 bytes per 1,000 ints where an exact array allocated 12,792 (local, on par in time). Only the fallback now: from
  .NET 10 on a queue's and a bag's elements are read into their own storage ([nodes.md](nodes.md)).
- Keep the portable stack's reverse write out of line, and any reverse-walk dispatch out of the hot `Serialize` entry.
  The path is one line now, the stack's enumerator gathered from the end of its chunk (`NinoGather.WriteReversed`), the
  fallback where the runtime's array was not found; what follows was measured on the copy, reversed and written, it
  replaced. Why: walking the rented snapshot backwards for variable-size reference elements saved about a fifth of the
  time for 512 and 2,048 strings in the forced fallback, but grew the raw Tier 0 helper from 356 to 408 Arm64 bytes,
  and the 64-integer case slowed by 2–4% across four local rounds even after a value-type gate restored its FullOpts
  listing to 1,572 bytes. Evidence: a separate reverse-walk helper restored the raw Tier 0 helper to 356 bytes, but
  dispatching to it from `Serialize` added 40 IL bytes there, grew the normal-layout Arm64 probe from 4,240 to 4,624
  bytes, and slowed the 64-integer normal-layout control in every round. Replacing the reverse-walk span indexer with
  `Unsafe.Add` removed its range failure in both listings (Arm64 1,172 to 1,164 bytes, x64 920 to 858), but the
  one-string forced-fallback case slowed in all four local rounds, so the bounds-check removal alone does not justify
  reviving that candidate. Arm64 only; x64 unmeasured.
- Walk the checked key and value arrays with `Unsafe.Add` in the variable-size `SortedList` write loop, and keep the one
  loop. Why: it removed range failures and saved 196 Arm64 bytes for `int` keys and string values; single-pair writes
  slowed in four local rounds, and a separate single-pair arm duplicated the inlined formatter. Evidence: that arm grew
  Arm64 from 1,828 to 2,772 bytes and x64 from 1,584 to 2,770. The packed `SortedList<uint, uint>` SIMD entry is in
  [jit.md](jit.md), "Inlining budget" (keep singleton stores in the entry).

- Read an `ImmutableStack` or `ImmutableQueue` element by element into nodes of their own (`NinoNodes.ReadChain`, the
  node type proven at startup through the public API) and use the BCL's `Create` only where that check fails. Why: a run
  decoded first is copied once more, and a reference goes through two more write barriers. Evidence (claude/lead-hashes,
  local Arm64 cycles): 100 strings 3,696 to 3,135 (stack) and 3,749 to 3,183 (queue), 100 small classes 3,229 to 2,668
  and 3,249 to 2,658; raw values level from 100 on and 5 to 11 cycles more at 4. #355 had dropped mirrors because ints
  and strings at 32 and 1,000 varied more between rounds than between builders, and #599 showed why ints cannot win:
  1,000 took about 4.1 µs to allocate as nodes alone, 0.20 µs to decode. x64 unmeasured.
- Pass only the decoded prefix of a rented legacy sequence to a range API. `ArrayList.SetRange` on a same-size
  refill avoids `AddRange`'s temporary array. `StringCollection.AddRange` needs an exact array, not the pooled
  tail. Check what the constructor does: `Stack(ICollection)` enumerates and pushes, taking 7.3 µs for a prefix
  of 1,000 objects against 4.3 µs pushing into a presized stack (local Arm64, #599).

## PriorityQueue

- Reserve the raw `PriorityQueue` count and pairs together inside its existing out-of-line writer helper, and keep the
  public writer's dispatch intact. Why: putting the raw gate in `Serialize` slowed the reference-element loop, while
  moving it into the helper restored the original Arm64 and x64 listings for that loop. Evidence: the local
  257-integer-pair case cut write time by 56–61%, with the enumerator preserving heap order.
- Keep the read experiment isolated, and evaluate heap construction separately from byte loading. Why: checking the
  whole pair block and walking its byref removed both per-pair bounds checks, and using `Peek` and advancing on success
  also avoided the reader copy, but neither variant consistently improved throughput: the `Enqueue` call remained.
- Adopt an already ordered integer heap through checked .NET 10 fields, and keep the public enqueue fallback for any
  wire order or comparer that does not match the checked heap (`runtime-internals`). Evidence: the local 8,193-pair
  reuse time fell by about 74%, with zero steady-state allocation.
- Reuse that checked node array for writes, copying the live count in heap order. Evidence: the local 8,193-pair
  integer case cut write time by about 90% against the counted enumerator path.
- Use the shared tuple block plan to prove identity layout for arbitrary raw element and priority types, and for padded
  or reordered tuples write directly from the typed heap with a constrained `WriteFixed` call. Why: a shared `WriteAll`
  trial was faster on large mixed pairs, but its interface tail allocated up to 48 B per short write before tier
  promotion. Evidence: the retained variant used 0 B in the timed intervals and cut elapsed time in all four M4 rounds
  for 257 and 4,097 pairs of custom index/uint, custom index/ushort and byte/long at both offsets; the int/int control
  at 4,097 pairs was effectively unchanged in the aligned runs. The heap helper grew from 92 to 228 IL bytes, while its
  int/int Arm64 Tier 1 instance moved from 296 to 292 B; the x64 cross instance grew from 222 to 732 B and the
  corresponding raw caller shrank from 643 to 364 B (`ef8e4195`). Arm64 only; x64 unmeasured.
- Batch two quaternary parents in the Arm64 adoption loop for heaps of at least 33 pairs: keep 128-bit NEON loads and
  stores and OR the two comparison masks before one horizontal reduction. Evidence: the 257-pair M4 reads improved in
  all four rounds at offsets zero and one, and 8,193-pair reads improved in every pair; results near 64 KiB of combined
  input and output and for short heaps varied. Wire inputs matched, decoded heap order matched and steady allocation
  was zero. Adoption grew from 397 to 661 IL bytes and from 452 to 572 Arm64 FullOpts bytes; the emulated x64 listing
  stayed identical at 341 B (`d7efda09`). Arm64 only (the path is Arm64's).

- Write `PriorityQueue.UnorderedItems` from the queue's node array, as the queue itself. Evidence: head/base 0.29 and
  0.16 for 32 and 1,000 int pairs, 0.29 and 0.26 with string elements (#355). Local Arm64 only; x64 unmeasured.

## Lookups, sorted sets and linked lists

- Build a validated sorted run through the BCL's typed tree builder on .NET 10 when the private binding passes a
  startup probe. Keep the mirror builder for other runtimes. For 1,000 keys the midpoint mirror makes 2,001 calls,
  including 1,001 empty children, and writes two links per allocated node. The BCL leaf cases cut this to 511 calls
  and 999 non-null links, with one real node allocation per item and no separate color walk. On Arm64 FullOpts,
  both builders use `NEWSFAST`. The mirror reloads offsets from its layout object and calls `CHECKED_ASSIGN_REF`
  twice per node, including null children. The BCL stores to immediate field offsets and calls `ASSIGN_REF` once
  per link. The BCL still bounds-checks the item loads. Use the default value comparer directly on sets and the underlying
  key comparer on dictionaries so order validation inlines. Keep strict order and duplicate handling on both
  paths. In 12 alternating Arm64 FullOpts pairs against `acf9807f`, the 1,000-item set took 0.529x elapsed time
  and the dictionary took 0.504x. With warmed tiering, the same cases took 0.725x and 0.704x, within 3% of
  LuminPack locally. A separate Vector128 ascending pass for the set helped FullOpts but the tiered comparison
  took 1.213x with the same builder. A prototype allocated nodes into a rented reference array and
  linked them by heap index; the builder-only 1,000-item Arm64 test took 1.535x for integers and 1.481x for
  integer pairs compared with the BCL builder. x64 runner measurements pending.
- Write a collection Nino can only reach through an interface from an array, whatever its elements: copy them out with
  `NinoGather.TryCopyOut` (`ICollection<T>.CopyTo` into a gathered chunk) and write them through the run loops; one
  larger than a chunk, or without a count, is enumerated a chunk at a time. `NinoCollections.WriteEnumerable` does it
  for every interface and `Collection<T>`-like formatter, `GroupingFormatter` for groupings (.NET's `Lookup` groupings
  are lists), out of line; a `NinoGrouping` is
  written from its own array for any element type. Elements formatted one by one had been enumerated below 16 (strings
  through a `ReadOnlyCollection` 20% slower copied at 4 elements, 25% faster at 16, 40% at 1,000); with the writer kept
  in the caller's registers the copy wins from the first (4 strings 98 cycles, 154 enumerated, claude/lead-hashes, local
  Arm64 cycles). The runtime's own wrappers of a list or an array, exact types only, are written as what they hold
  (`ListAccess.TryUnwrap`), a list's version checked after. Keep the copy and loop inside the out-of-line helper, and
  the wrappers' check inlined in the formatter that knows it has a wrapper. When
  timing such a pair in one process, the first
  case to take a new path reads slow (tiering): repeat it later in the run before believing it. Why: enumeration cost two
  interface calls per element and an enumerator per collection. Evidence: 45570cc1's `WriteArray(lookup, ref writer)`
  served only deserialized lookups, raised the top-level stack accesses from 75 to 127, and the runner A/B of the
  rc.10 review head measured Lookup serialize (a .NET `Lookup`) at 0.88x on x64; the copied form against main on one
  machine (local Xeon, runner numbers pending): Lookup serialize (10 groupings of 100 ints) 1,868 to 341 ns and 320 B
  to none, ReadOnlyCollection<int> serialize (1,000) 1,673 to 96 ns and 40 B to none.
- Batch writes at the typed lookup boundary: dispatch once from the lookup formatter, write the existing group array
  and reuse the span writer for each group, and return after the zero count to avoid both dispatch and enumeration on
  empty lookups. Why: an array branch in the public grouping formatter removed its enumerator allocation but slowed
  short foreign groupings even after outlining. Evidence: four local M4 pairs at offsets zero and one reduced the 257-
  and 8,193-element int and string lookup timings with byte-identical outputs and 1,064 B fewer allocations per write;
  foreign short-input timings varied. The lookup entry grew from 75 to 99 IL bytes; for int elements it grew from
  1,896 to 2,168 B on Arm64 Tier 1 and from 1,417 to 1,670 B on x64 cross-JIT (`45570cc1`). Arm64 only; x64
  unmeasured.
- Do not give trees packed writers of their own again: one recursion writes every tree of fixed-size elements into one
  reservation at any size (`NinoTreeWalk`, [nodes.md](nodes.md)). The two before it, for sets of 32 or more items
  (`04894a90`: 10–30% on `SortedSet<int>` of 32 to 8,193) and for sorted dictionary pairs of at most eight bytes
  (`cccbcc28`), each had a gate, a small path beside it and a loop of its own, and larger pairs were left out. 100
  `int`s 241 and 252 cycles, 100 `int` pairs 227 and 222, before and after, and pairs of any size take it now.
- Walk a linked list's ring from both ends at once, at any size ([nodes.md](nodes.md)). Two nodes a round from one end,
  for 32 or more items and compiled with `AggressiveOptimization` (`b099fc74`: 5–31% on 127 items), still waited for
  each node's load of the next, and kept the small-list writer beside it: 100 `int`s 283 cycles so, 160 from both ends,
  4 level.
- Do not look for a faster loop to build a linked list of raw values; one allocation of 48 B a node is the time
  ([nodes.md](nodes.md), the last section). Why: separating the first node removed the null
  predecessor tests without a repeatable end-to-end gain; a second trial consumed raw elements from the collection
  entry's already checked payload, then advanced the reader once after publishing the ring, but still allocated 48 B
  per int or long node and timings changed direction across the four M4 pairs at offsets zero and one. Evidence: the
  int Arm64 entry was 436 B before and 120 B plus a 288 B raw helper after; the x64 cross entry was 517 to 538 B in
  MinOpts and the raw helper was 284 B in FullOpts; entry IL was 172 to 177 B with a 104 B helper. Wire bytes and
  allocation matched and the .NET 8/10 targeted suites passed. Both trials were withdrawn. Arm64 only; x64 unmeasured.

- Write every element kind of a .NET `Lookup` from its grouping's own array, not only the kinds copied as a block.
  Evidence (head/base, four groups): 0.82 and 0.61 for 32 and 1,000 ints, 0.52 and 0.86 for strings (#355). Local
  Arm64 only; x64 unmeasured, where the lookup's writes have moved the other way before (the bullets above).
- Read and write an `OrderedDictionary` through its entries, as a `Dictionary` (`OrderedStorage`). Evidence (head/base,
  32 and 1,000 entries): reads 0.39 and 0.19 for int pairs, 0.67 and 0.61 for string keys and values; writes 0.48 and 0.22, 0.39
  and 0.22 (#355). Local Arm64 only; x64 unmeasured.
- Check the order of sorted keys and of sorted pairs with one loop over a byte stride, in a class that is not generic,
  typed by the key and by a marker of the comparer that no generic type nests (`SortedSetTrees.InOrder`). In
  `BclDictionaries<...>`, shared over a class value, the loop took a handle lookup per check. Evidence, before and
  after: 12 and 7 instructions per pair of an `int` key on .NET 8, 11 and 10 per string key, `InOrder` over
  `<int, class>` 508 and 340 bytes on .NET 10. Arm64 only; x64 unmeasured.
- Read an immutable builder as its collection and take `ToBuilder()`, and write it from the root or the array it holds
  (`BuilderFields`), changed or not. Evidence (head/base over the five tree builders, 32 and 1,000 elements): reads
  0.12 to 0.56; writes 0.07 to 0.15 for ints, 0.14 to 0.59 for strings, except the sorted dictionary's string writes,
  0.49 to 1.16 over two noisy runs; the array builder read in 0.13 to 0.76 and written in 0.06 to 0.33 (#355). About
  the same after changes to the builder, where a cached snapshot would be gone. Local Arm64 only; x64 unmeasured.

## New dictionaries of objects

- Treat a concurrent dictionary's per-lock counts as a capacity hint. Nodes can come or go during the
  bucket walk. Commit the slots written and patch the observed count. The direct pair writer improved the
  local Arm64 integer dictionary write about 1.9× against both feat and LuminPack.
  Fill memory-compatible pairs in bounded chunks on x64 using the existing typed bucket walk. In run
  49108569539, the fused per-pair loop took 4.5–5.3× feat's time on x64. On Haswell it spilled the pair into
  two 32-bit stack stores and reloaded it as 64 bits, a store-forwarding hazard. Direct destination stores
  alone reduced the regression without recovering feat. The typed fill held the bucket and count state in
  registers inside the chunk and wrote two 32-bit stores directly to the output. The final Haswell times
  were 2.31–2.61 µs, against 8.67–8.70 µs at 0c096217 and 2.59–2.60 µs at feat. Keep the fused path on Arm64,
  where the typed fill took about 1.36 µs against 0.55 µs fused. BenchmarkDotNet Quick on Haswell measured
  2.67 µs for the fix, 8.73 µs at 0c096217 and 2.65 µs at feat.
  Runner A/B 49143447678 found base/head ratios of 0.88–0.91 on three x64 CPUs with the capacity-estimating wrapper.
  Dispatch to the fused writer only on Arm64, before entering the shared writer, and use feat's original
  gather entry and pair cursor on x64. On Haswell, `WriteConcurrent`, the collection dispatch and the
  benchmark entry had identical Tier 1 instructions to feat with default PGO. With tiered PGO disabled,
  the two shared gather methods also matched. Default-PGO alternating calls measured 2.45 µs against
  feat's 2.58–2.66 µs.
- Reserve a raw dictionary's exact wire bytes at its caller, as main did. 03b36e114 made even a fixed-size
  dictionary probe for free space and fall back through a second writer path. In #355 the `Dictionary<int, int>`
  writer grew from 240 to 384 bytes and 7 to 16 stack accesses. Send the reservation to the existing strided block
  kernel for dense entries and write sparse entries in enumeration order. Keep the free-space probe for
  variable-size string pairs and the shared storage paths for the remaining kinds.

- A raw-pair count check can prove the block read only when it uses the exact stride. The #355
  candidate passed that proof only from the dictionary formatter and left the scatter/add and hash checks
  in `NinoEntries.AddBlock`. #520 uses the shared checked block read and keeps cleanup for published tables.

- Make a fresh concurrent table's nodes as its pairs are read (`ConcurrentTables.Read`), never from a staged array
  when a pair holds references: the array costs each one another barriered store and a load after the whole run, and
  `ConcurrentDictionaryPolymorphic` read 12% slower (34.9 to 39.8 µs, local x64 Haswell, #599). Borrow a bounded wire
  run for primitive or enum keys and native pairs needing no checks. Learn the node type outside the loop (from the
  staged run of the first read), and walk and store
  `_next` only on a collision (`runtime-internals`). For 1,000 int pairs the local Arm64 controls took 4.4 µs
  for allocation and chaining, 4.8 µs with bucket stores instead, 5.0 µs with retyping too; the benchmark read
  went from 9.8 to 8.5 µs over five alternating processes per build (#599). x64 unmeasured.

- Keep the string dictionary's fill outlined to limit locals in string-heavy bodies. Pass the input
  reference and available byte count and return the consumed bytes. Allocate a fresh table in the same
  outlined call that selects its cursor kernel. Keep factory and reuse paths able to merge or use a custom
  comparer. The #355 candidate also passed just the payload for context-preserving refill; #520 keeps
  the by-value reader boundary for factory and reuse paths. The inlined fill took SimpleClass's `__ReadTop` from 29 to 109
  stack accesses (main 13). Passing the cursor alone did not establish a throughput gain in run
  47572269015, and the local 1,000-pair allocation-and-fill control stayed on par. The variant that
  combined eligibility and linking into one guarded block call slowed the short raw dictionary probe.
  Close the fresh, guarded default-string map over the actual string key type. Keep the single-slot cursor
  and guarded add for the fallback. On local Arm64, removing the generic scratch offsets gave LogBatch 91.10 µs
  (0.624), and closing allocation too gave 89.12 µs (0.612), against `d1e5a66c` at 94.03 µs (0.646).
  The final alternating pair was 93.57 to 91.54 µs; MemoryPack moved from 145.57 to 155.18 µs, so use the
  direct times to qualify the size of the observed gain.
  The default-capacity proof for fresh raw block maps did not give a repeatable class-read gain:
  SimpleClasses was 21.64 µs (0.625), and TolerantClasses 23.45 µs (0.532 with a noisy MemoryPack control).
  Keep reset and recycle work out of the caller's frame, where it contributed 19 stack accesses in
  `PooledNode.__ReadBodyShallow` (main 13).

- Give a pair of string leaves a concrete scratch slot in the shared run loop. A pair decoded into an address-taken
  entry in the caller had to store both strings and reload both for `TryAdd`. The 6b5a6b29 Arm64 listing had two
  checked reference write barriers per pair. A generic local over reference types replaced those with an
  indirect `ReadAt` call. With a concrete slot, both decoders and the guarded store inline into the same loop
  and neither barrier remains. The .NET dictionary retains its comparer, insertion and collision handling for
  both string encodings.

- When outlining a collection read loop, check whether Tier 1 inlines the BCL insertion into its new frame.
  `NoInlining` on the loop controls its callers. The JIT can still inline `Dictionary.TryInsert`, including
  resize, array allocation and write barriers, and spill the decoder's locals. After #537, the native Haswell
  listing of `NinoItems.ReadGuardedStrings` (`ReadGuardedPairs` now) grew from 85 to 3,687 bytes and from 8 to 138
  stack accesses.
  Restore the typed scratch pair and the shared run for CoreCLR's default-encoded string dictionary read.
  In AVX2 x64 cross-JIT Tier 1, both 8422ee43d and the restored method are 155 bytes with 18 stack accesses.
  Keeping the standalone loop and outlining `AddUnique` cut that loop to 225 bytes with 36 stack accesses,
  but its Arm64 medians were 17.63–19.50 µs against 17.39–17.93 µs for the base. The restored run took
  17.40–17.62 µs against 17.27–17.62 µs at 8422ee43d, with identical allocations.

- Use the same typed scratch strategy for a string key paired with a value. Arm64 Tier1 kept a checked
  reference store in the old guarded key-add loop. When the runtime guards string keys, select the guarded
  store directly, without the table's fill eligibility call. The 1,000 two-entry inventories took 44–45 µs
  against 52–53 µs in three alternating Arm64 probes. The standalone scratch-slot change was much smaller.
- Take the block of a set's or dictionary's fixed values (raw, blocks, memory slots) in the inlined read
  (`NinoEntries.Read`: `reader.ReadElements`) and pass only the source to the out-of-line fill or add
  (`NinoEntries.AddBlock`), never the reader. Why: with the fill behind a reader copied into an out-of-line call,
  every read of a type holding a `Dictionary<int, int>` kept its reader in memory. Evidence: #355 step 4's first
  shape, `asm.py compare` against feat/storage-layer: `NinoDeserializeIntDictionary` 260 -> 332 bytes and 3 -> 17
  stack accesses, `SimpleClass.__ReadTop` 13 -> 69, `TolerantClass.__ReadBodyFreshInline` 13 -> 101; with the block
  taken inline none of them is listed.
- Decode a plain entry (no `bool`, no `DateTimeOffset` in it) in the `HashTables.Link` pass that links it, whatever the
  length of the block. Fill the entries with the block kernels first only where bytes are checked, which a vector does
  for several at once, and a vector stores over half an entry (`NinoEntries.Scatters`), in blocks over 128 bytes.
  Why: the link loads every entry again after a scatter, which costs more than moving a plain entry one at a time.
  The old rule, two passes for every block over 128 bytes, had `Dictionary<int, int>` read 32 to 300 new pairs at 0.91
  to 0.98 of main's speed. Evidence (#587, whole reads of new maps in local Arm64 cycles; before, after, LuminPack):
  `<int, int>` of 32 pairs 255, 208, 276; of 100 672, 529, 704; of 1,000 6,194, 5,089, 6,731; of 10,000 82,311,
  48,199, 102,720. 1,000 pairs of `<int, (int, long)>` 7,682, 6,396; of `<int, five-tuple>` 9,630, 8,088. By
  llvm-mca's Haswell model a fused `<int, int>` entry takes 5.8 cycles against 5.1 for the link alone plus 2 to 5 for
  the scatter, and a fused `<int, (int, DateTimeOffset)>` 13.3 against 8.3 for the two passes. Native x64 timings are
  owed.
  Integer sets are linked two values at a time (below): #355's trial of one value at a time
  there slowed them on Arm64, with minimum times of 2.60 and 2.72 µs against 1.81 and 2.11 for HashSet and 2.67 and
  2.61 µs against 2.13 and 2.30 for RandomIntSet, and PolymorphicClassArray from 77.8 and 79.6 µs to 84.9 and 89.3.
  Retaining the bucket head in a local through collision validation gave no repeatable whole-read win either.
  PolymorphicClassArray took 87.6 and 84.4 µs against 80.1 and 86.2, while RandomIntSet remained within 3%.
- Move an entry whose key and value lie together as on the wire with one `Unsafe.CopyBlockUnaligned` of
  `Unsafe.SizeOf` bytes (`NinoMapEntryFormatter.Joined`), never as a value of the pair's struct, and never with a size
  kept in a `static readonly`. Why: the JIT splits a small struct into its fields, a load and a store each, and a
  `static readonly` is a constant only where its class was initialized before the loop compiled. Leave out pairs whose
  copy takes two overlapping moves with the second over the end of the key: the link loads the key next, and that load
  waits for both stores. Evidence (#587, x64 listings, instructions per entry of the fused loop as a struct value and
  as bytes): `<int, int>` 26 and 23, `<Guid, int>` 34 and 29. Against two typed reads, Haswell model cycles per entry
  went from 7.06 to 5.81 for `<int, int>` and from 12.06 to 8.06 for `<int, five-tuple>`. The fused pass above paid
  for `<int, int>` only with this move: 1,000 new pairs took 5,738 local Arm64 cycles in two passes, 5,723 fused with
  two typed reads and 5,089 fused with the one move.
- Do not bring back a scalar scatter of the mapped value words in front of the link. #355's loop of four words a round
  for 12-byte entries (`ScatterWords`) had raised local LuminPack/Nino from 0.84–0.85 to 0.88–0.89 for HashSet and
  from about 0.84 to 0.86–0.88 for RandomIntSet against the general scatter, and its `st3` trial, which also wrote
  both zero words, slowed the sequential set. The paired set link and the fused map entry both beat it, so it had no
  caller left and is gone (#587). Keep the ordinary block scatter for layouts requiring validation and keep the shared
  link so duplicate rejection and collision limits apply. LuminPack's generated integer-set reader fuses decode and
  linking. It uses the 64-bit fast modulo and rejects neither duplicate values nor long collision chains in that loop.
  It retains the first equal value.
- For value keys calculate two bucket addresses at a time and link the values in input order (`HashLinks.Link`, which
  every table shares since claude/lead-hashes; what follows was measured on raw sets). Read the second head only after
  linking the first
  value, since both may share a bucket. Count collisions in the same walk as the value comparisons and skip
  that walk for an empty bucket. The Arm64 version that calculated and linked one value at a time lowered
  LuminPack/Nino from 0.87–0.89 to 0.63–0.65. The two-value version with an entry cursor raised it from
  0.86 to 1.02–1.03 for HashSet and from 0.85–0.86 to 1.15–1.16 for RandomIntSet in two alternating pairs.
  Use the default comparer directly for the value hash and equality. A hash-code precheck before equality
  added a load and a branch and reduced RandomIntSet to 1.07–1.09 on local Arm64. The value comparison
  retained the register comparison for `int` and kept the local ratios near 1.02 and 1.15 without a
  type-specific gate. In the 1,000-element synthetic probes, `long` and a small equatable struct improved
  in both pairs. `Guid` and a long-backed enum were mixed.
  That holds for integers and enums (`KeyKind<TKey>.Integer`, a field because .NET 8 does not fold the question,
  [jit.md](jit.md)); for every other key test the hash before the values, as the BCL does. Link two a round where value
  keys were filled before, and where they are integers or nullable integers, Nino's own nullable too, decoded in the
  pass (`KeyKind<TKey>.Plain`): a `HashSet<NinoNullable<int>>` of 1,000 linked one at a time took 5,279 cycles, in
  pairs 4,372 (local Arm64, 5,077 before).
  Link one at a time strings, classes, and what is decoded in the pass and hashed by a call or checked. Two fit x64's
  registers only because each entry takes its hash and an empty link before its bucket is computed and the walk reads
  both back from there: x64 instructions / stack accesses a value were 30/3 for `HashSet<int?>` one at a time and are
  25/0.5 (`Dictionary<int, int>` 23 to 18.5 instructions a pair). One at a time instead of two, the whole link of
  `HashSet<Guid>` went from 134/11 to 88/6 and that of a string set from 409/85 to 132/25. An older pair form kept both
  hashes, buckets and keys in registers, about 17 live values against x64's 15, and the runners read
  `HashSet<NinoNullable<int>>` with it at 0.74-0.89 of main's speed on four CPUs (run 51725228524; instructions / memory
  operands / stores 68-81/33-42/17-22 for two values, main 38/13/7 or 32/9/5 for one, #587). The x64 time of the present
  form is owed. The M4 hides such a loss: there struct values in pairs read 7 to 13 % faster than one at a time in the
  form that lost on x64, so judge this loop by its x64 listing and the runners. `double` and `float` hash and compare
  through small BCL methods, which stay calls where the JIT compiled a pair loop as cold ([jit.md](jit.md), "Give a loop
  that small collections skip").
  Keep the high half of the FastMod products in the native-width bucket calculation. The shifts already
  zero-extend them. Reuse the original bucket head for the dictionary entry's next link so validation and linking
  share the load. The x64 cross-JIT empty-bucket paths dropped from 44 to 40 instructions per pair for
  `LinkRawSet<int>` (`HashLinks` now) and from 39 to 38 per entry for `Link<int, int>`, including loop control.
  The LuminPack benchmark paths also build the tables directly. Their bucket calculation returns
  the hash immediately when it fits the bucket array. Their collision walks have no configured limit, and the
  raw set retains the first duplicate.
  Keep the two-value lookahead in the raw set. Four addresses improved local Arm64 set reads by 2–4%, but the
  x64 cross-JIT spilled values in the empty-bucket path, and the four-value trial with a short-count collision
  specialization grew the method from 563 to 2,045 bytes. The short-count proof alone did not give a repeatable
  gain in the gap cases. Prefetching the current bucket would issue just before its load. Prefetching farther
  ahead would extend the same live ranges that caused the spills.
- Keep the guarded string set's typed scratch and inlined add. LuminPack's generated string-set reader decodes
  into entry values, then rebuilds buckets with the set's comparer, retaining the first duplicate. CoreCLR's
  public add preserves the non-randomized default comparer and its collision-triggered switch. Outlining the
  guarded add, including by-value passing, lost on local Arm64. Calling `Encoding.Latin1.GetString` for short
  payloads lost in both StringSet rounds. Loading directly into a vector register for short widening gave mixed
  timings, as did moving the capacity reservation into the set constructor and bypassing insert eligibility.

- Presize fresh default-comparer sets at construction. Before one loop linked every table and plain entries were decoded
  in it, larger raw sets were scattered first and linked one at a time: `PolymorphicClassArray.Set` contains 100
  default-comparer integers (400 wire bytes).
  Local Arm64 at 4687643a, with only these sets and the fixed outer fields, moved from about 22.0 to 21.4 µs,
  with LuminPack 2.0.0-rc.3 at roughly 18.2 µs. Allocations matched. Moving the scattered blocks to the paired
  hash loop took 24.44–24.63 µs; fusing decode and link up to 512 bytes for integer sets took 30.50–31.69 µs
  (one value at a time, which loses to the paired pass there; map entries are fused, see "Decode a plain entry").
  The straight value-only scatter also lost, at 22.89–22.98 µs. These timings use the same generated graph reads
  with other members set to null. The complete graph remained on par with its base within local variance.

- Inspect the bulk link before tuning `IntDictionary`. The optimized AVX2 x64 Tier 1
  `HashTables.Link<int,int>` at 881f24a88 has array-start checks at setup. Its per-entry bucket and entry
  addressing uses byrefs. The cross-JIT also emitted a per-key `NinoUnsafe.IsNull<int>` call and spills
  around it. A nonempty bucket triggers the configured collision countdown and duplicate checks.
  The scatter already wrote the key and value, so the link writes hash and next before publishing the bucket
  head. The normal LuminPack reader also scatters and links a presized table. It can use an in-range hash
  directly as a bucket index and has a fixed collision threshold in the rebuild, followed by BCL insertion
  on fallback. What paid with every check kept (#587, `<int, int>` of 1,000 pairs, local Arm64 cycles, x64 listings):
  the pair decoded in the same pass as one move ("Decode a plain entry" above, 5,738 to 5,089); no test of the FastMod
  multiplier per entry (the link asks `at.FastMod >= 0`, a JIT-time constant, where the loop had tested the loaded
  multiplier); the bucket count as a `nuint`, so nothing is extended per entry; and the modulo's high half by one
  `MultiplyHigh` on Arm64 but by .NET's shifts and addition on x64, where `mulx` reads `rdx` and the loop kept a hash on
  the stack for it. Those three alone took 6,187 to 5,863 cycles and `ScatterAndLink<int, int>` from 98 to 89 x64
  instructions, with no stack access per entry.

- Compile the decode loop of a map's fill as a method of its own that builds its run (`NinoDictionary.ReadCursorEntries`),
  apart from the allocation and the link. Inlined next to them it lost the constant stride and shared their registers:
  values that are structs with references read 8 to 15 % slower on native x64 (`FlatEntriesManagedMap` 23.2 to 27.3 us).
- Do not skip the modulo of a bucket where the hash is already below the bucket count: it helps keys that count up from
  0, as benchmarks have them, and is a branch no predictor can learn on others. Tried and taken out, not measured on x64.
- Fill every eligible nonempty map or set from its first entry (#587). Check layout, capacity,
  comparer and emptiness once, then decode into the entries and link the buckets. Keep the null-key,
  duplicate and collision checks. Publish a fresh dictionary only on success. On a reachable table,
  clear the entries, the buckets and the count on failure, through the one guard (`NinoFill`). Use the
  collection's own add when direct fill is unavailable.
  A plain block decodes while linking. The per-value run and link share the same caller, without a
  separate insert loop for short counts. The old #320 split cost two calls at one pair (run 44243147222,
  0.91–0.96x on Xeon 6975P-C and Neoverse-N2). Keep the rollback region outside the unpublished fill, and each
  guarded fill in an outlined method without the eligibility check or the add fallback.
- Link the entries of every table with the one loop, `HashLinks<TKey, TValue, TShape>` (its step had five copies before
  #587, and three loops stood around the one step after it). What differs is a type, so nothing is tested per entry: the
  table's shape (`IHashTableShape`: the fields' offsets, set or map, the link in front of the hash code as in an
  `OrderedDictionary`, mask, bias, collision limit) and how its keys hash and compare (the key's type tells, in static
  methods of the loop's own class: a struct by its own `GetHashCode`, a class as `object`, a string by the comparer the
  runtime gave the table). Keep these rules of
  the loop, each of which cost something once: (1) Its order: the hash code and an empty link stored at once, before the
  bucket is computed; the chain walked only where the bucket is not empty; the bucket written last. Stored after the
  walk, both lived on the stack across the comparer's calls. The walk takes the key and the hash code from the entry
  again, so that neither holds a register of the loop. (2) Entries reached through `Unsafe.As` on the mirror, the two
  kinds told apart by the shape's constant. As members of a struct per kind they were not inlined in code shared over a
  class: the link of a `Dictionary<int, string>` grew from 253 to 999 bytes and from 1 to 51 stack accesses. (3) A
  struct key without references hashed as a local, taken from its wire bytes where they lead the block, else copied from
  the entry; a class, or a struct that holds one, hashed where it lies. Through a reference into the entry just stored,
  the hash waits for those stores (0.7 of 2.4 cycles an entry; no forwarding where it loads across two of them), and the
  JIT loads a `long` twice and leaves a tuple's hash a call: a set of 100 `Guid?` 783 to 664 cycles, of 67 tuples of
  three `long`s 1,292 to 972; `Guid` itself, four loads of 4 bytes, .91 with changing payloads and 1.05 on one repeated.
  Copy the bytes, never hand the source to `GetHashCode` by reference: a struct may write to itself there, and the
  source may be read-only. (4) String keys picked by their exact type before the loop: `typeof(T) == typeof(string)`,
  handed to an inlined loop as an argument,
  ran per entry in code shared over a class. (5) The second of two entries walked from the first (`origin`), so that one
  address lives across the comparer's calls (a loop over classes had 81 stack accesses instead of 102). Local Arm64
  counts and cross-JIT sizes; x64 timings unmeasured.
- Let a key's type choose how it hashes in static methods of the loop's own class, never through a comparer or a policy
  passed as a struct type argument, wherever a key can hold a class. Why: in code shared over a class in the key
  (`(string, int)`) such an argument's members, generic methods too, stay calls behind two runtime lookups each, per
  entry and again per collision; for exact types they are inlined, so a test with `int` or `string` shows nothing.
  Evidence, sets of 100 `(string, int)` in local Arm64 cycles: 6,437 before the loops were merged, 7,268 with a comparer
  struct, 6,927 with generic methods, 6,432 with the static ones. The x64 listing had shown the loss as a gain, the link
  of `(int, string)` 769 to 514 instructions, because the hash had become a call: read the calls inside a loop, not its
  method's length.
- Keep the dictionary's loop of guarded adds (`NinoDictionary.ReadPairs`) apart from the set's (`NinoEntries.AddEach`).
  It binds the key's and the value's formatter, where the entry's formatter took a generic lookup and a call per pair in
  code shared over a class: merged, untrusted reads of maps holding references took 3 to 10 % more instructions on
  .NET 8 and 8 to 16 % on .NET 10 (`Dictionary<int, string>` of 100: 52,150 to 60,574). Trusted reads and refills never
  reach the loop and did not move, so count such a merge with the untrusted settings on. Local Arm64 instruction counts.

- Fill a new default string map from one entry on when the startup probe verifies its internal comparer,
  the public comparer and the layout, and the allocation reserved the full count. Pass that comparer into
  the constructor. In #587 the Arm64 Tier1 listing of the two-entry map in Players at da211fc7c showed
  CHKCASTANY in the BCL constructor's implicit comparer conversion. The closed string-key entry in
  `NinoDictionary.ReadNewGuardedPairs` inlined the checked cursor read and link in 1,608 bytes, with no
  cast on the hot path, no call for the pairs left and no per-pair guarded add. Keep the checked insertion for
  unverified layouts, clamped capacity and Untrusted mode. On a collision retry replay the privately
  staged pairs through Add. For a cleared map require the same comparer and enough capacity, and fit the
  whole run under the collision bound so no replay can replace the caller's map. Existing values merge by
  key as before. The native x64 samples for Players put roughly 30% of the time in the dictionary path.
  Keep two string decoders in the outlined cursor loop for runs over 16. With the link in the same method
  the Arm64 listing for the 1,000-pair StringDictionary spilled cursor state across allocations. Using the
  closed entry offsets and the table's stored comparer at link time gave mixed local medians of 18.7 to 19.1,
  20.5 to 19.3 and 19.3 to 21.4 µs. The separate decoder alone still took 13.9 µs against 13.0. The final
  Players pairs were 74.1 to 69.0, 87.9 to 88.3 and 102.4 to 95.8 µs. Check the long case independently
  on a quiet runner. For a string set, reuse the verified comparer and the exact-type proof for the new
  destination. This removed both casts in the Arm64 listing, with local StringSet medians of 8.29 to 8.34 µs.

## Dictionary refill (reading into an existing dictionary)

- Read a refill whose keys are the map's own, in order, through one loop for every built-in number or short Latin-1 key
  and every value of a fixed size (`TryRefillOrdered`, a loop over `OrderedMerge.ReadAt`), at
  any length. Compare the key's bits with the entry's (a string without allocating one), read the value into its entry,
  and leave the map to the ordinary path at the first difference: it reads every pair again, so what the attempt wrote
  is overwritten. Refuse a map with a recycler, a comparer of its own or a freed entry first. Why: neither the hashes
  nor the buckets change, so reset and link, or a lookup per pair, is work without a result. Three loops did this
  before, for raw values up to 1 KiB of payload and for short Latin-1 keys with raw values; every other fixed-size value
  (a tuple with a `bool` or a date, a `T?`) took the merge or the full link. Evidence (#587, 1,000 pairs, local Arm64
  cycles; before, after, LuminPack): `<int, (int, DateTimeOffset)>` 13,803, 3,356, 22,983; four `long`s as the value
  14,015, 1,559, 27,077; `<int, int?>` 5,907, 3,202, 24,494; `<string, (int, DateTimeOffset)>` 86,548, 16,023, 66,064;
  `<int, int>` of 100 pairs 337, 146, 144. On x64 the loop for `<int, int>` is 11 instructions a pair without a stack
  access: hand the key's compare the entry by `ref`, since a 4-byte key passed by value went through the stack.
  From the first form of the string loop: CharacterSaveData's Records stopped allocating 100 keys per reuse, and on
  Canada warmed whole reuse fell from 13.2 µs and 4,800 B to 6.7 µs and 0 B.
- Keep `NinoSettings.MaxHashCollisions` where a refill skips the link. Where the ordinary path links every pair anew and
  so counts each bucket (raw and nullable values under raw keys), read in order only a map proven to keep the limit
  (`HashTables.FewCollisions`: all buckets together hold as many keys beyond their first as there are more pairs than
  buckets in use, one vectorized `Count` of the empty ones); without the proof relink and count. A merge counts only the
  keys it adds, so it needs none. The first form of the ordered refill left this out and
  `SettingsTests.HashCollisionLimit` caught it. Cost (local Arm64 cycles): 0.31 a bucket, so 1,000 keys in sequence take
  1,529 instead of 1,191 (3,768 before the ordered refill). Keys that count up are proven at any size; random keys only
  up to some 270 to 300 pairs, above that they relink (1,000 pairs 4,789 before, 4,310 now, LuminPack, which keeps no
  such limit, 1,257). Not tried, as each is one more loop over the table: a depth per entry through `next`, summing
  `next >= 0`, the scan in blocks.
- Test the bytes left before every key of a run whose pairs have more than one size. The read loop hands an
  item the cursor and tests only the raw bytes the item declares (`FixedBytes`, none for such a pair), and
  `count * MinPairSize <= remaining` proves only pairs of one size to lie in the data: a raw `T?` takes one byte or one
  plus its size, so a later key may start with fewer bytes left than it has. The first form of the ordered refill read
  up to 8 bytes past data cut inside a key (`Dictionary<int, int?>` into an equal map, #587). The suite, whose
  guard-page test cut a single byte, and 120 s of every fuzz target had passed; a fuzz member of that very shape crashed
  after 5.7 million inputs. Cut guard-page tests at every byte and read each cut as new and into an equal value
  (`EntryBlockTests.EntryBlocksAreReadWithinTheData`), and give a new read shape its member in `tests/Nino.Fuzz/Inputs`
  in the same change.
- Compare the first and the last key before a refill in order does anything else (`OrderedMerge.EndsMatch`), where
  their places are known without reading the pairs. Data with other keys mostly differs at an end, and an attempt that
  fails late is paid for twice. Evidence (#587, `<int, int>`, local Arm64, share of the cycles before the ordered
  refill, without and with the test): only the last of 1,000 keys in sequence changed 1.18, 0.86; of 32 and 100 random
  keys 0.78 and 0.79, 0.71 and 0.64. What is left: a key replaced in the middle of a long map costs 8 to 10 % (300 and
  1,000 in sequence).
- Give a refill a loop of its own over its step (`Merge.ReadAt`, `OrderedMerge.ReadAt`, `ReadSortedPair`), never an item
  of the shared read loop. Why: the step holds the map, so the item would be generic over a class, and shared code looks
  the loop's instance up at run time and calls the step for each pair. Evidence: `Pooled` read (a small map refilled)
  496 -> 341 cycles, 390 before both (local M4).
- Keep the short raw-link eligibility and the version-tolerant wrapper boundaries until a whole-object case
  wins. Inlining the block fill into the guarded add, inlining a flat region read, and omitting the flat
  subreader's final cursor update each failed to improve both SimpleClass and TolerantClass consistently.
- Keep the seen keys in a GC-tracked inline array for merges of up to 16 keys of at most 16 bytes on .NET 8+.
  Pass both that array and the rented fallback as a span to the same merge. Four alternating warm PooledSimpleClass
  probes improved from 136–139 ns to 131–134 ns including the pool return. The raw dictionary's reset and link
  are separate from this path.
- Keep the default string comparison in the cursor merge's decoding path. Main's raw-key/string merge performed
  that comparison through the inline decoder. The shared cursor originally sent an occupied value slot to
  `Reader.ReadStringOver` before comparing it. Inline the decoder in the dictionary merge and keep the outlined
  short-reuse handler for ordinary string fields and runs.
- Skip the discard walk for empty dictionaries and skip value-only recycler lookups on reset until a value handler
  is registered, except for formatters that can recycle their component items. The #355 pooled-node x64 listing
  picked up a generic static-base lookup and `DiscardAll` on the raw dictionary path. The registration flag is
  sticky so a handler registered after the first read is still used.
- Skip the seen-key set when the stale dictionary pass removes every entry, preserving removal and recycling order, and
  keep the empty test in the stale pass rather than the refill loop. Why: the refill-loop placement regressed same-key
  reuse in the local A/B, while the stale-pass version saved 64 bytes per empty refill.
- Keep one shared removal loop and no shared empty set. Why: a shared empty set improved partial removal but made the
  16-entry empty refill 5–8% slower across four local rounds, including two with reversed loading order; splitting the
  empty and partial removal loops grew the Arm64 helper from 620 to 924 bytes, with the local partial-removal timing
  within the noise band. Arm64 only; x64 unmeasured.
- Skip the set when one key survives in a dictionary of at most 16 entries on modern .NET and neither element type needs
  recycling: scan with the dictionary's comparer, outline the scan, and retain the existing path for larger
  dictionaries. Why: an unbounded scan slowed the 2,048-entry unaligned case by 25–45%. Evidence: with the bound and an
  outlined scan, the large control varied alongside A/A, and the two-entry unaligned case improved by 12–61% across four
  M4 pairs; eligible cases allocated 32 instead of 208 B. RemoveStale and its helper used 126 plus 80 IL bytes versus
  84, 972 plus 672 Arm64 FullOpts bytes versus 692, and 810 plus 605 emulated x64 bytes versus 560. All 54 wire cases
  matched. Arm64 only; x64 unmeasured.
- Extend the direct scan to two incoming keys only when the dictionary has at most four entries, sharing the
  eligibility checks with the one-key path and using the dictionary's comparer for both keys, including equivalent
  duplicates. Why: a broader scan regressed 16-entry refills. Evidence: the bounded scan allocated 64 instead of 240 B
  and took less time in 15 of 16 M4 pairs; single-key timings varied alongside same-binary controls. The stale pass grew
  from 126 to 158 IL bytes, from 972 to 1,056 Arm64 FullOpts bytes and from 810 to 898 emulated x64 bytes; the new
  two-key helper used 96 IL, 724 Arm64 and 671 x64 bytes. All 54 wire cases matched, including offsets 0, 1 and 7
  (`55550c16`). Arm64 only; x64 unmeasured.
- For three or four read keys and at most four dictionary entries, share four local cached hashes between uniqueness
  and membership checks (hash collisions must still call the dictionary's comparer), keep recycling on the established
  fallback, hold the cache in a local four-int inline array rather than `stackalloc`, and record allocation as the
  repeatable gain. Why: equality-only scans regressed four-key reordering, a default-comparer branch worsened the
  three-key integer case, and separate uniqueness hashing helped reordering but repeated hash work for removals; a
  `stackalloc` cache forced Tier0-FullOpts and raised first string-key reads from 2.1–2.7 to 3.1–3.3 ms. Evidence:
  sharing the cache removed those repetitions; integers saved 168 B on three-key removal and 232 B on four-key
  reordering, strings 176 and 256 B, respectively. The inline array restored ordinary tiering and first reads to
  2.25–2.46 ms, while leaving timing sensitive to promotion and warmup. RemoveStale grew from 158 to 205 IL bytes and
  the new helper used 320 B; for int keys the Arm64 FullOpts entry grew from 816 to 1,076 B plus a 776 B helper, and
  emulated x64 from 619 to 841 + 764 B. Duplicate keys, custom comparers, all-colliding hashes, wire bytes, recycling
  and both netstandard builds passed; .NET 10/8 passed 133/121 targeted tests (`77bfb0ea`).
- Use a struct assignment where a dictionary loop needs a reader snapshot, including the refill boundary where
  passing the caller's local reader would expose it (see [Reader and Writer](jit-io.md#reader-and-writer)).
  Why: the Arm64 JIT emitted redundant zero stores for a default local followed by field-wise `CopyTo`.
  Passing and returning `Reader` by value in those loops grew both callers and both refill listings. In the refill,
  Deserialize IL went from 181 to 171 B and the Arm64 caller from 1,100 to 1,088 B for string keys and 536 to 520 B for
  integer keys, emulated x64 callers from 947 to 935 and 397 to 383 B; four warmed M4 pairs did not reproduce the first
  run's large integer-key swings. In the fresh pair loops `ReadPairs` and `ReadGuarded` each lost 10 IL bytes; the
  string-key `ReadPairs` went from 1,156 to 1,080 Arm64 FullOpts bytes and 932 to 925 emulated x64 bytes, the
  integer-key guarded loop from 520 to 524 Arm64 bytes and 373 to 371 emulated x64 bytes; default-JIT timing varied and
  the 2,048-pair slowdown did not repeat when the measured batches ran without GC. In the outer copy, Read lost 10 IL
  bytes (229 to 219); the string- and integer-key Arm64 callers moved from 960 to 952 and 628 to 616 bytes, and
  emulated x64 from 820 to 807 and 448 to 436; four M4 default-JIT pairs varied alongside the identical-binary
  controls. Allocations and 30 wire comparisons matched each time (at offsets zero, one and seven for the outer copy).
  Arm64 only; x64 unmeasured.
- Keep ordered string-key probing out of the shared refill loop, and keep the existing refill until a prefix loop
  improves both tiers. Why: passing each existing key into StringFormatter until the first mismatch cut same-order
  allocation from 512 and 19,680 B to zero for 16 and 512 entries, and warmed M4 pairs improved those cases, but the
  16-entry unaligned reversed case regressed even after accounting for an identical-binary control; outlining the probe
  improved that control but slowed the custom-comparer case by 35–92%. Evidence: inline Refill grew from 298 to 469 IL
  bytes, 2,484 to 2,916 Arm64 FullOpts bytes and 2,056 to 2,649 emulated x64 bytes; the inline variant matched all 36
  wire cases, and both variants passed the changed-key and reference-comparer regressions. An outlined ordered prefix
  that stops before the first different key (leaving the ordinary merge to read that key) kept 16- and 512-entry
  same-order refills at zero allocation, with 512 entries 35–44% faster in four M4 pairs, but the 1,024-entry result
  reversed with warmup: shorter runs at offset one slowed in every pair, while longer runs at both offsets sped up by
  40–68%; the default JIT produced distinct OSR bodies (2,168 and 1,112 B). Optimizing from the first call preserved
  the 1,024-entry gain but slowed 16-entry same-order reads at both offsets. Refill and its helper used 406 plus 125 IL
  bytes versus 298, 2,636 plus 1,508 Arm64 FullOpts bytes versus 2,484, and 2,243 plus 1,370 emulated x64 bytes versus
  2,056. Both variants matched all 48 wire cases and passed targeted tests. Arm64 only; x64 unmeasured.
- Keep the comparer-based `SameKeys` loop with its rented-key indexer. Why: neither alternative gave a repeatable gain.
  Evidence: a separate ordinal string loop behind an exact default-comparer check improved the isolated 1,024-key
  comparison by less than 1% across four M4 pairs, and the 512-key timings tracked the identical-binary control; IL
  grew from 98 to 151 plus 74 B, Arm64 FullOpts from 780 to 924 plus 428 B, and emulated x64 from 662 to 792 plus 374
  B, while Refill itself kept its code size; allocation and all 36 wire comparisons matched. A byref cursor (the caller
  proves the buffer length) removed the indexer's FullOpts range failure on both architectures but did not produce
  repeatable gains in isolated or end-to-end M4 comparisons: IL grew from 98 to 111 B, Arm64 FullOpts fell from 780 to
  760 B, and emulated x64 grew from 662 to 677 B; Arm64 Tier 1 fell from 1,540 to 1,512 B and still checked the
  dictionary enumerator's entries; all 45 wire cases and allocations matched. Both candidates were withdrawn. Arm64
  only; x64 unmeasured.
- Keep `HashTables.Link`'s collision walk inline in its loop: moving it out of line (`NoInlining`) and making set/map,
  decode and the modulo kind compile-time facts (claude/storage-hash-link, babbb53c6) shrank the x64 Tier1 loop to 195 bytes,
  but the call made the JIT spill the FastMod multiplier and mask and reload them every element (stack accesses 1 to 7).
  Runner A/B 48801645783 against feat 1399c25d (base/head, below 1 = slower): HashSet<int> read 0.59–0.98,
  RandomIntSet 0.72–0.83, IntDictionary 0.63–0.99, NullableHashSetInts 0.64–0.98 (EPYC 9V74 worst); dropped.
  A specialization that splits a hot loop with a call costs more than the runtime flags it removes.

- Measure an x64 class-read change that removes stack spills on runners before keeping it. 222cc9ed advanced the
  cursor before allocating fresh Latin-1 strings, walked polymorphic runs to the last slot, restored depth 0 as a
  constant and passed still-empty fields by reference. It removed spills in the Haswell listings, yet in runner A/B
  48883286500 no class read gained beyond noise, and MediaContent (0.91–1.00) and Zoos (0.94–1.00) leaned slower.
  It was reverted.
- Write a lookup through a direct loop of its own (`NinoRuns.WriteNested`), and a jagged array, a list of lists and a
  dictionary of lists through the loops every element takes (`NinoRuns.Write`, `NinoItems.WriteMixedValues`), never
  through one traversal that all of them share. #355 step 5d had one. The Lookup version first stored each grouping in a
  chunk and then walked the chunk to write it. The generic loop checked a key and a slot per group, and left
  `Writer.Write<int>(int[])` or a list `Serialize` call per inner value on x64. Runner A/B 50219006172 put
  `SerializeLookup` at 0.69–0.81 on every CPU, and `SerializeJaggedInts` and `SerializeNestedLists` at 0.80–0.91 on
  x64. N2 was on par. Base's writes brought them back to 0.99–1.04 (A/B 50234023560). What `Dictionary<int, List<int>>`
  gained in both A/Bs (1.5–2.35× as fast, by a keyed run) was a writer of the loop's own, which the pairs' loop has now
  ("Unified run kernels").
