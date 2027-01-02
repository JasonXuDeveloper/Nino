---
name: optimize
description: "Nino's .NET and Unity optimization techniques, measured and kept, and how to read the machine code - the JIT's inlining budget, keeping the reader and writer in registers, direct calls instead of virtual dispatch, bounds checks, vector loops on x64 AVX-512/AVX2/SSSE3 and Arm64 tbl/ldp/stp, Unity's Burst kernels and IL2CPP's generated C++, the prefetch design of every runtime, asm.py and JitDisasm; Go, Rust and TypeScript are optimize-runtimes. Use when writing or reviewing a .NET hot path, before committing a change to a read or write path, when a .NET or Unity case got slower than main (compare the listings), or when a new trick is found (record it here). Triggers: optimize, hot path, inlining, AggressiveInlining, NoInlining, bounds check, RNGCHKFAIL, Unsafe.Add, Vector128/256/512, AVX-512, spills, asm.py, JitDisasm, Tier1, listing, Rosetta, virtual dispatch, megamorphic, prefetch, Burst kernel, IL2CPP C++, 变慢, 回归, 虚调用, 优化技巧, 性能优化, 边界检查, 机器码, 汇编, 内联, 向量化."
metadata:
  internal: true
  triggers: "x86 机器码, x64 机器码, x64 code, x86 code, cross JIT, GetArrayDataReference, Avx2, AdvSimd, Ice Lake, vpermb, tbl, shuffle, permute, 更快, 太慢, 这么慢, 慢的, 变快, 提速, 继续优化, 优化一下, 能否进一步优化, SIMD, 批量, 建表, 逐个添加, 字典读写, 多态, 循环, 数组拷贝, CPU 型号, cpu型号, 内核, 回退原路径, 预取, bulk, slower, foreign IBufferWriter, foreign writer, external writer, NinoExternal, WriteExternal, inlining budget, exceeds budget, too many locals"
---
# Optimization techniques

The tricks that made Nino fast, the ones that made it slower, and how to see which you have. This skill owns the
techniques for .NET and Unity and the prefetch design of every runtime; how to measure is `benchmark`, where the next
win is `audit-perf`, the platforms each technique must hold on are `platforms`, and the Go, Rust and TypeScript
techniques are `optimize-runtimes`.

## Before committing a read or write path

- **Fix a slower unified path; never route the shape back to the old one** (the owner's rule, 2026-12-19: "不要因为变慢了就回退原路径……不要留两条路径").
  When an A/B shows the new path slower, find the cause in normalized amd64 and Arm64 Tier1 and fix that cause in the
  new path. Then delete the old path and its routing. An ISA difference that is real (a vector width, an instruction
  one target lacks) lives inside the kernel, never as a second traversal chosen per CPU. Why: #355's batches 2-3 and
  its non-contiguous step reverted every slower shape and left 689 source loops in Nino.Core and Nino.Immutable
  against main's 548. Fixing the cause instead was faster everywhere it was tried: the reverted ones measured base/head
  as follows.

  | Case | base/head | Cause that was fixed |
  |---|---|---|
  | `ConcurrentBag` reads | 4.0-11 | one local-queue lookup, then a block copy |
  | `ConcurrentQueue` reads | 1.3-4.8 | |
  | nullable raw pair writes | 1.8-5.2 | |
  | `ConcurrentStack` writes | 1.5-2.0 | |
  | `SortedList` pair writes | 1.3-1.9 | |
  | enumerable writes on Zen 5 9V45 | 0.66, then on par | writing straight into the reserved writer |
  | plain `SortedList` writes | 0.91-0.95, then on par | the cold fallback moved out of line, giving a smaller frame than base's |

  Runs: A/B 50561482240, 50569696160, 50576421142.
- **Compare fresh immutable tree builds with changing payloads.** A deserialize overload can share an immutable
  value even when its destination starts null. Compare two results by reference and check allocation per operation.
  In #355, LuminPack 2.0.0-rc.3 returned the same instances for consecutive reads of the fixed 1,000-element
  `ImmutableHashSet<int>` and `ImmutableSortedSet<int>` payloads. Nino allocated and built both trees on each read.
- **Write a tree whose elements have a fixed size by one recursion into one reservation, at any size** (`NinoTreeWalk`,
  [nodes.md](references/nodes.md)). Moving only the reservation out of the common gather had closed no gap in #355,
  since every node still went through the same chunk walker; replacing that walker did.
- **Isolate before trading a small case for a big one.** When a representative workload gets faster and a narrow
  small-input case slower, keep the small-input path as it was and move the change into the larger loop or its
  dispatch, then retest both; record a tradeoff that remains next to its evidence. Why: one inlining budget covers
  everything a top-level call reaches, so the slowdown usually sits in the caller, not in the loop's extra
  instructions (compare Tier0, Tier1 and the caller first).
- **Time a change to a shared loop on .NET 8 too**, with the benchmark's sources built for net8.0, not only on the
  newest runtime. Why: .NET 8's JIT makes more locals of the same code and keeps in memory whatever a call takes the
  address of, so a form that is level on .NET 11 can take twice as long there. Evidence: the one write loop for
  strings, flat classes and bases took 0.96 of the time over 346 writes on .NET 11, while 25 of them took 1.2 to 2.5
  times as long on .NET 8; three causes, each one statement (references/jit.md, "Step a cursor by its fields", "Take
  what a call returns into a local" and "Give a formatter that an item calls the bytes").
- **Build a fast path for the oldest framework whose APIs it needs, and let a newer one swap only the instruction
  it adds** (the owner's rule). The kernel sits under `#if NET8_0_OR_GREATER`; inside it, a small helper takes the
  newer instruction under `#if NET10_0_OR_GREATER` with the net8.0 form beside it, one implementation either way.
  Why: net8.0 users get the gain, and dropping a framework later (net8.0 once net12.0 ships) is deleting the `#if`
  lines, not merging two kernels. Code that needs a newer API for the whole path stays under that framework's `#if`
  (`CollectionsMarshal.AsBytes(BitArray)`, `PriorityQueue`'s internals). Evidence: `NinoMask.CopyCleared` was
  .NET 10 only for GFNI's `vgf2p8mulb`, so net8.0 cleared a raw struct's absent `T?` values element by element
  (1,000 structs of an int, a long? and a double?: 3.4 µs); with `Multiply` (GFNI on .NET 10, else `vpsubb` and
  `vpandq`) the net8.0 build writes them in 1.25 µs, MemoryPack 1.23-1.27 (local, quick job, #301).
- **Diagnose a flat or failed first result before shelving a sound candidate.** When an experiment removes real
  work and the first A/B shows nothing, find where the cost moved (caller and loop listings: cursor register
  pressure, spills, frame size, helper inlining, tier promotion) and try a materially different variant; a build or
  test infrastructure failure is repaired and rerun, never counted as the candidate's result. Keep the candidate in a
  reproducible patch or experiment commit meanwhile, change one code-generation factor at a time (helper boundary,
  where the cursor is initialized, short-tail dispatch), compare the listings on Arm64 and x64, and remeasure short
  and representative inputs under default tiering. Inconclusive: record the evidence, keep the candidate for the
  next round (the `BlockWaypoint` example in [vectors-blocks.md](references/vectors-blocks.md#scalar-block-reads)).

A change to a read or write path (Nino.Core, Nino.Immutable, the code the generator emits) can slow cases it does not
touch: everything a top-level call reaches is inlined into one method, under one inlining budget. Before committing
one, run `python3 runtimes/csharp/benchmarks/asm/asm.py compare origin/main` (about two minutes, see runtimes/csharp/benchmarks/README.md) and explain or
fix every method it lists; on a branch whose `origin/main` has moved since it started, compare its base instead
(`git merge-base HEAD origin/main`), or the diff holds other commits' changes too (round 129). To prove the code unchanged, dump both sides with `DOTNET_TieredCompilation=0` (the
variable around `asm.py dump [--ref REF] --runs 1 --asm FILE`) and compare the listings per method: FullOpts code
has no profile, so it repeats exactly, while Tier1 listed 7 of 2,356 methods in code a change did not reach.
`--ref REF` builds REF's own benchmarks: when the two sides' cases differ (a new case), the interceptors' numbers
shift and the diff lists unrelated `SerializeNNN`; dump the base from a worktree holding the head's
`runtimes/csharp/benchmarks/Nino.Benchmark`. A listing of several runs or threads can interleave two methods: compare the methods a
case reaches, normalized (addresses, labels, `align [N bytes]` padding, Arm64 `movz`/`movk` address immediates).
For the Arm64 side run `Nino.Benchmark.dll` directly with the cross JIT (runtimes/csharp/benchmarks/README.md), `DOTNET_STARTUP_HOOKS`
set to `jitwarm`'s build and `NINO_JIT_FILTER` to the case: `DOTNET_AltJit` around `asm.py` reaches its `dotnet
build`, which fails (round 105). A dump that aborts with glibc's `free(): invalid pointer`,
`printf_buffer_to_file.c:86 ... assertion failed` or `invalid stdio handle` is the process exiting while the JIT
still prints a listing, not Nino: the runtime's shutdown closes (frees) the `DOTNET_JitStdOutFile` stream under the
background Tier1 compiles still writing to it. Make any program that exits right after warming methods under
`DOTNET_JitDisasm` wait first until `JitInfo.GetCompiledMethodCount()` stands still, as `jitwarm` does, and then
flush the C streams (`fflush(NULL)` of libSystem or libc): the JIT's stream is not flushed at the exit, so the last
listings, often the timed method's own, are missing and nothing says so. Catch such an abort with a kernel core
(`ulimit -c unlimited`), not `DOTNET_DbgEnableMiniDump`, under which it never showed (#413: a program without Nino
that called `Environment.Exit` while the JIT printed aborted in 27 of 1,081 runs, once with `free(): invalid
pointer`, under `libc_malloc_debug` with `invalid stdio handle`, and in 0 of 550 with createdump on; 0 of 400 with
the wait. Its core: two JIT threads inside `vfprintf` on the one stream at once, the main thread in `exit`'s
handlers. Nino.Benchmark's JIT compiled another 902 methods in the 1.7 s after the hook's last round, the window its
`Environment.Exit` fell in; the review of the unsafe cursor, entry and flat-kernel writes found none that reaches
native memory).

## The techniques, by topic

Each line is the rule; the reference file holds it in full with why and the runner numbers that set it. Read the file
for the topic you touch before changing code there: most of these were learned by a slower commit, and the evidence
says which CPUs and cases moved.

- **One storage layer for every collection, reads and writes alike** (the owner's rule, #355; the steps are #345-#355).
  Every collection whose memory is contiguous, or that keeps it inside (arrays, `List<T>`, spans, `Memory<T>`,
  `ArraySegment`, `ImmutableArray`, `Queue` and `Stack` rings, `HashSet` and `Dictionary` entries, the
  `PriorityQueue` heap, `SortedList`'s arrays, multi-dimensional arrays), is read and written by one bottom layer: it
  describes its storage as a view (segments with start, count, stride, an in-use test, ring wrap), and each element
  kind has one loop over the view. What is not contiguous joins the same layer piece by piece:
  `ReadOnlySequence<T>` segment by segment (each is a span), `LinkedList<T>`, `SortedSet` and the immutable trees as
  runs of nodes gathered into a span or walked, whichever measures faster, and a bare `IEnumerable<T>` buffered into a
  span. The element kind is decided once per type and formatter, in one place (a `static readonly` trait the JIT
  folds on .NET 8+ and reads once on netstandard), never again per collection: unmanaged/raw: one block with the SIMD
  kernels; `T?` or `NinoNullable<T>` of raw `T`: the slot kernels; a block formatter: the block path; a class:
  polymorphic dispatch inline and prefetch under `NinoPrefetch`'s gate; else the general formatter. Everything is
  devirtualized on .NET and netstandard (IL2CPP, Mono): capabilities through constrained calls on the formatter's
  struct type parameter, never an interface cast or a virtual call, and the dispatch of a polymorphic base in its
  fastest measured form with no indirect call per element. Every loop aligns its stores (or loads where that measures
  better) to the vector width or cache line, not only the SIMD ones. Gathering into a span goes through `NinoGather`
  (step 6, #355): a chunk of Nino's own per-thread buffer (16 KB, not tuned yet; never `ArrayPool.Shared`, whose
  large rents stay in its buckets), each chunk written or read by the same `NinoRuns` loop, a known count of values
  whose memory is their wire form walked straight into the writer's buffer. Keep a few chunks per element type, not
  one: a gather nested in a gather of the same type (a tree of nodes holding linked lists of nodes) found the one taken
  and allocated a whole chunk per inner collection. A chunk is a `T[]` per element type, not one byte buffer shared by
  every unmanaged type as first planned, because `ICollection<T>.CopyTo` copies only into a `T[]`, and a
  `ReadOnlyCollection<int>` of 1,000 copied in one `Array.Copy` where an enumerator makes two interface calls per
  element. Never wrap a gather in a try/finally to give its chunk back: a write or read that throws leaves its chunk to
  the collector, so a chunk half filled never returns to the buffer. Keep each gather one out-of-line call in the
  collection's write or read, with the writer or reader passed by reference (`NinoGather.Write`, `ReadStaged`), and
  `Take`/`Return` calls
  too: inlined, the walk's setup, the thread-static lookups and a stateful target (a linked list's nodes) took the
  caller's registers (asm.py: `LinkedList<int>`'s read 29 to 62 stack accesses, a `ReadOnlyCollection<int>`'s write 35
  to 76). A copy of the writer around such a call (`CopyTo` in and out) did not help there. A new collection is
  built the fastest way its runtime allows, through its internals where `runtime-internals` proves the layout:
  `Dictionary` fills its entries and links the buckets in one pass after (#390, LuminPack's form), keeping the
  collision count and the repeated- and null-key checks; `SortedSet` builds its tree in one pass; look for the same
  in every other collection a read creates. Why: one loop per element kind is one place to make fast and to keep safe,
  instead of the same decision copied into each collection (the audit behind #345-#355 found dozens). DRY first:
  optimize the shared path, so every type on it gains, then give a type's own faster way (the fresh-build tricks above)
  an extra layer over it that falls back to it, never a branch in the shared loop or a copy of it (`audit-perf`,
  Method). The series lands on the integration branch `feat/storage-layer`, not on `main` (the owner's rule, #346
  step 2): each step is its own pull request into it, merged when CI is green, with `asm.py compare` run locally to
  catch a gross mistake but no runner A/B and no tuning of code a later step replaces; once the layer and its
  per-type layers are in, one pull request takes the branch to `main`, with the full runner A/B against the `main`
  the series started from, and the optimization happens there. Why: `main` stays releasable at its last stable
  state, the A/B budget is spent once on the whole instead of on intermediate shapes, and work is not spent polishing
  code that is replaced. A fix a step needs anyway counts when it is the shape the layer keeps. The once-per-type
  decision lives in `NinoKind` (`Internal/Collections/Traversal/NinoKind.cs`, #355 PR 1): every collection reads it,
  never `RawFormatter.Is`, a slot stride, a `typeof(StringFormatter)` or a loop query of its own. Key a trait on the
  formatter alone wherever the formatter decides it (`NinoKind<TFormatter>`: `Traits` with
  `NinoBodyTraits.Dispatches`, `IsString`, the loops, prefetch, the top-level writes), so it folds in code shared over a
  class element; key it on `<T, TFormatter>` only where the element decides it (`NinoKind<T, TFormatter>`: raw by
  `T`'s layout, slot, block by its memory), which happens only for values without references, whose code is never
  shared, and read it behind `IsReferenceOrContainsReferences<T>()` (`NinoKind.Of`, `NinoKind.Stride`). Raw is
  `RawFormatter`'s layout check (`NinoLayout` canonical on this runtime), never `unmanaged` or a `typeof` that assumes
  .NET's layout (`ValueTuple` and `KeyValuePair` are auto layout on CoreCLR; Mono, IL2CPP and Unity lay some types out
  otherwise): a type laid out otherwise is a block or per value. Compose a composite's kind from its items, never by a rule of
  its own (#348, #355 PR 2): a value tuple, a `KeyValuePair`, a generic `[NinoType]` struct (and the entry blocks of
  sets and dictionaries) read each item's size as `NinoBlocks.ItemSize` (raw by the layout check, else a block's
  `NinoBlockPlan.Size`, else -1) into `static readonly` fields, behind `IsReferenceOrContainsReferences` of the
  composite so shared code reads none; `FixedSize` is their sum or -1, `WriteFixed`/`ReadBlock` move each item at the
  summed offsets through its own formatter's `WriteFixed`/`ReadBlock`, `Serialize` reserves once when fixed, and
  `BlockMap` is `NinoBlockMap.Item` per item with this runtime's memory offsets (`Offset`/`Find`), so whether the block
  is its memory is `NinoBlockPlan.IsMemory` on each runtime, never assumed; a block whose own map is empty
  (`DateTimeOffset`: a read checks the range and widens the minutes) leaves the composite moved value by value. Why:
  `(int, DateTimeOffset)` and `KeyValuePair<int, BlockStruct>` were written element by element because each composite
  tested `RawFormatter.Is` per item and `DateTimeOffset` was a `typeof` in four places. Write every loop over
  `<T, TFormatter>` only, never over the parts of a composite (the owner's rule, #355 comment 6998107680): a pair is an
  element, and a set's or a dictionary's entry is the element of its run: a storage element (`NinoEntryFormatter`,
  `NinoMapEntryFormatter`, `Internal/Collections/Storage/NinoStorageElement.cs`), the struct of a collection's storage whose wire bytes are one
  or two items at offsets measured on this runtime, the rest of its stride (hash code, link) skipped, composed as
  tuples are (block map of the items at their offsets, cursor form, run loop, dispatch bit; the cursor form, run loop
  of every composite once, `NinoItems`, from the items' offsets; recycling per item, `NinoRecycler`), so the block kernels pack
  and scatter a run of entries with no code of their own; `KeyValuePairFormatter` composes a pair's items the same
  way; only a collection's thin top layer (reach the storage, measure its fields at startup, add, merge, link:
  `HashSetFormatter`, `NinoDictionary`, `SetTable`/`MapTable` under the one read `NinoEntries`) knows the collection.
  Why: steps 3-5 carried the key down as its own shape (`NinoRun.Key`, loops over `<TKey, TValue, TKeyFormatter,
  TValueFormatter>`, `NinoCursor.Pair` duplicating `KeyValuePair`), so only `Dictionary` got that loop; then the
  entries were read as `KeyValuePair` where a runtime laid them out so (`PairLayout.InEntries`, a startup branch) and
  composed otherwise, two read branches and a set and a map formatter each (`claude/entry-elements` removed both). Read the
  entry's fields as fields in the entry's own formatter, never through a fields struct type parameter (the generic
  `NinoStorageFormatter<TElement, ..., TFields>` with `INinoStorageFields` and the set's and dictionary's fields
  structs went for two concrete formatters, and `NinoDictionary.Entries`, which duplicated the map one for entries
  holding a class, with them: asm.py found no method worse, #355 step 6). A `Queue`'s ring is the run's two-segment
  write (`NinoRuns.Write(ref first, firstCount, ref second, secondCount, ...)`: one reservation for a block, else the
  count and the one write twice), not a storage element; pass the segments as `ref T` and a count, never as spans:
  slicing checked spans added `ThrowArgumentOutOfRange` paths and spilled the write (`Queue<int>` serialize 5 to 13
  stack accesses, 25 to 33 for a queue of a block struct). In code shared over a class, call no method of a struct type parameter instantiated over a class
  per element: each is an indirect call the JIT never inlines (a struct's method needs the exact type's context), and
  a static of the generic struct a helper call; reach an entry's fields from the concrete entry type in the top layer.
  Make every run of items from a run with `NinoRun.Items(offset, key)` (the one way: a set's values, a dictionary's or
  a pair's values with their keys; it replaced `NinoRun.Values`, `NinoStorage.Items` and `CollectionFields.Values`).
  A set of values with references moves its values at the entries' stride (`HashSet<string>` write 932 to 843 bytes); a set or dictionary whose items hold a string goes
  to the item loops (`NinoItemRuns`, below), which replaced #426's three workarounds for it: an entry
  formatter of its own over `NinoCursor`'s pair overloads (the storage element's fields-struct accessors had cost two
  indirect calls per pair in each of `MaxSize` and `WriteAt`, `Dictionary<string, string>` written 1.9 times as long,
  local, and offsets in its statics a `CORINFO_HELP_GET_NONGCSTATIC_BASE` call each, still 1.2 times), the hash table
  as the cursor loop's store (`INinoHashTable.Adding`, as a store wrapping it made two indirect calls per entry) and an
  inline add loop for a set whose values neither insert nor walk (`HashTables.Plan`: strings; through `NinoEntries`
  1.2 to 1.3 times as long, local); that last one lives on as the read loop over a store that adds (`SetAdds`, below).
  Add through one store per collection where the JIT allows it: a set or dictionary fills and links every eligible
  nonempty run (`NinoEntries`, [jit-collections.md](references/jit-collections.md)). Fallback adds use the table's own
  comparer and walk the bucket where required. A fresh `ConcurrentDictionary` reads each pair into the node that keeps
  it (`ConcurrentTables.Read`; raw pairs from the wire: `ConcurrentTables.Build`); public adds are a loop of the
  collection's own that pulls each element from `NinoReads` (`NinoCollections.AddAll`, `AddPairs`;
  [nodes.md](references/nodes.md)). Tables with string keys keep adds of their own (`NinoStringTables`: `SetAdds`, `GuardedSetAdds`,
  ...: a store generic over the table is an indirect call per entry in code shared over a class, and the set's measured
  1.1 times as long through one). The dictionary's
  out-of-line write computes the key and value offsets from `MapEntry` and calls the loops on its own writer, a
  copy of the caller's cursor (`CopyCursorTo` in and out; the store-forwarding rule below): the shared
  `NinoRuns.WriteEntries` of the time inlined its loop on that method's writer parameter, which then lived in memory
  (`Dictionary<string, int>` WriteEntries 36 to 54 stack accesses; by value 36 to 30). Compute an in-use test from the entry's own fields' distances
  (`CollectionFields.InUse`), never from a static of a generic class: one not initialized when Tier1 compiles the caller
  is a helper call that spilled the set's write (`HashSet<int>` serialize 958 to 1,120 bytes, 40 to 57 stack accesses).
  Decide whether the item loops take a run in the caller, from the item
  formatters (`NinoCursor.Own<T, TFormatter>()`, `CursorPairs`), never inside the shared loop from the element
  formatter (`NinoCursor.Own<TEntry, ...>`: `HashSet<int>` 1,046 bytes and 66 stack accesses, `HashSet<int?>` 1,234
  and 86; reverted). In the read, a shared entry formatter's block test costs nothing more: `NinoKind.Of` is behind
  the no-references guard; the `Dictionary<int, Base>` read shim grew 92 to 167 bytes (a reader copied into the
  out-of-line `NinoEntries.ReadEach`, plus the method's generic lookup) with one copy of the reader instead of two.
  The entries' write (`NinoDictionary.WriteEntries`: the run, then the loop) is out of line on a copy of the cursor,
  one call per dictionary: inlined, its tests (`NinoItems.RunLoop`, the cursor pair test, the run) spent the budget of a
  generated body holding two dictionaries, which then called it with the writer by ref and compiled both loops of the
  other (asm.py: a `Lookup`'s top-level write 107 to 189 stack accesses, 149 out of line, in 27 % less code). Entries
  without references (raw or block items) take the same call (#355's fix: inline they spent generated bodies' budgets,
  SimpleClass's `__WriteTop` 112 to 159 stack accesses with a class-init helper call); `BclTypesTest.NinoSerializeLookup`
  wrote in 0.86 times main's time, `IntDictionary` 0.995 (local, alternated). Compose recycling as the cursor form is: a collection that drops elements recycles them with
  `NinoRecycler.MayRecycle<T, TFormatter>` / `Recycle` / `DiscardAll<T, TFormatter>`, and a composite's items through
  its formatter's internal `RecyclesItems` / `ItemsMayRecycle` / `RecycleItems` (pairs, value tuples, entries), never a
  per-collection pair walk (`DiscardPairs` went). Keep the walk over dropped elements and a composite's may-recycle test
  out of line (`NoInlining`): inlined, `List<(int, long)>` deserialize grew 1,196 to 1,678 bytes. A composite object
  (a `Tuple`) recycles its items through the same members (`NinoRecycler.Recycle`, `Replace` and `Discard` of `<T,
  TFormatter>`: its items where no handler takes the tuple and no pool takes it back), but a collection asks it only as
  itself (`NinoRecycler<T>.MayRecycle`, true for a non-sealed class once a pool exists): asking its items too, even out
  of line, compiled a call into the read of every list of classes (asm.py: 30 `ListFormatter<__Canon, ...>.Deserialize`
  and generated bodies, storage-typed), whose code is shared. Compose every composite's cursor form in `NinoItems`
  (a pair, a value tuple of two to seven, a dictionary's entry) into the one chain of items every composite is
  (`NinoItemAt<TMember, TItem, TNext>`, a generated flat class's too; #355 step A): each item's bottom item picked
  outside the loop, at its offset carried as data (`NinoOffset`, an `int` widened where it is added): an accessor
  generic over the composite would make the kernel code shared over a class item, where each call of it is indirect
  (the rule below). End a chain at its last item (`NinoItemAt<TMember, TItem>`), never at an empty end node: its byte
  and padding made a pair's chain (two `nint` offsets) 24 bytes passed through the stack, then (two `int`s) 12 bytes
  built in memory (asm.py: a `Dictionary<string, string>`'s `WriteEntries` 38 to 45 and 44 stack accesses, its
  `ReadStrings` 14 to 23); two `int`s alone are one register, and the listings match the base's. A tuple of three or
  more is picked through a plan of its items declared last item first (`NinoItemPlan<T, TFormatter, TNext>` ...
  `NinoItemPlanEnd`, `WriteLast` starting the chain, each node putting its item in front of the chain it is given)
  through a generic interface method (`INinoItemPlan.Write<TTail>`, a constrained call on the exact plan), one lookup
  per node and run, none per element; write each node's pick of its bottom item out in the node's own method, never in
  a static helper generic over the item: in a node over a class item that call takes a lookup and is never inlined
  (asm.py, `List<(string, int, string)>` storage-typed: the first node 225 to 371 bytes, a second call per node and
  run), and keep the node's methods generic over one type parameter (a store as a second one cost an instantiating
  stub per node over a class item). A pair keeps a static pick of both items (`NinoItems.Write`, `Read`), the one
  pair-specific piece: code shared over a class item (a `KeyValuePair<string, int>`'s, a `Dictionary<string,
  string>`'s) inlines it whole down to the kernel call, where entering the plan would add a call per node and run.
  Beside a string, a slot's value (a raw `T?`) is an item in its single value's
  bytes (`NinoSlotItem` over two internal non-generic members of `INinoFormatter<T>`, `WriteAt`/`ReadAt`, implemented by
  `UnmanagedNullableFormatter`): `NinoCursor.Item` is the one predicate of what may sit beside a string. A raw run Nino
  checks (bools, Untrusted mode) goes through `NinoChecks.CopyBools` or `NinoChecks.CopyValues` from every collection
  (`NinoRuns.Read`'s raw branch, `Reader.ReadUnmanagedRaw`, the raw array and list formatters), never the per-value
  loop: into fresh storage (new, published only once read: pass `fresh` from the caller that knows) checked while
  copied at the relevant width threshold, into existing values checked before stores, so a rejected read leaves an existing array as it was
  (vectors-checks.md, the fused bullet). Write a collection that keeps each element in a node or a slot of its own from
  there (`NinoNodes.Write`), neither gathered first nor through an enumerator; #355 had sent them all through the gather
  seam. The collection gives only its next node and the element's place in it, an `INinoNodeWalk` struct; the element
  picks the loop: one reservation for a fixed size, rows on the stack for tuples with references, the writer's cursor or
  the formatter for the rest. Describe a tree by its offsets and its empty node (`INinoTreeNodes`, nothing in it
  generic over the element) and hand it to `NinoTreeWalk`; lay the node of a chain out as `NinoChainNode<T>` and hand
  the chain to `NinoGathered.WriteChain` or `WriteChainReversed`, its read to `ReadChain`: Nino.Immutable has no loop
  of its own. The numbers of each choice are in [nodes.md](references/nodes.md). Gather
  (`NinoGather.Write` over an `INinoGatherSource<T>`) only what has nothing but an enumerator or
  `ICollection<T>.CopyTo`, and a long chain written from its end. Walk through the collection's fields where a startup
  check proves them, else its struct enumerator, never `IEnumerable<T>` (two interface calls per element: 1,000 ints of
  an `ImmutableQueue` written in 1.6 times the time, walked into a rented array first 1.2). Never push every node of a
  tree into an object array (a write barrier per push: 1,000 ints of an `ImmutableHashSet` took 1.8 times the time of a
  recursive copy into a rented array, `ImmutableSortedSet` and `ImmutableSortedDictionary` 1.6, `ImmutableDictionary`
  1.5, `SortedSet` 1.2; local, Xeon 2.10 GHz): recurse for values of a fixed size, and for the others keep only the
  ancestors the walk went left from, in a `ref struct` row on the stack. Never make a walk or the description of a node
  generic over the class it gives: that is code shared over every class, each element's take a dictionary lookup and an
  indirect call, and a generic static another lookup (read what the description says once per write: `NinoTreeFields`;
  #434, #436). Keep a struct enumerator in a local for its loop, written back once: a field of the source reached
  through it is read and written in memory each step (`ImmutableStack` 0.75 of the base with the local). Walk linked
  nodes through a checked mirror where the enumerator's steps are calls (`ImmutableQueue`'s and `ImmutableStack`'s
  enumerators call `Pop` and `Peek` per element, another assembly's, not inlined: the queue 1.55 times the base's time
  through them, 0.81 through `StackNodes`, the stack 0.72). Keep each collection's write one out-of-line call with the
  writer by reference, the walk's source built inside it with any enumerator fallback: built inline and passed by value,
  the source and the fallback's setup took every caller's registers (asm.py, a top-level `ImmutableSortedSet<int>` write
  14 to 43 stack accesses, 33 out of line; `ImmutableHashSet<int>` 33 to 47, back under asm.py's threshold). Add no
  generic member to `INinoFormatter<T>`: Unity 2022.3's IL2CPP fails to build a player with a generic default member
  (#405's `WritePairs<TKey, TKeyFormatter>`). The view is one cursor, `NinoRun` (#355 PR 3: the first value, count,
  stride, the in-use test of free entries, whose rule each runtime proves at startup), and the loops are `NinoRuns`, a
  kernel per kind and one loop of values per direction: every contiguous collection builds a run and calls them, never a
  loop of its own. Reads take the same view (#355
  step 4): `NinoRuns.Read` fills a run of values in a row (arrays, a list's backing array before its count is
  published, spans, `Memory`, rings from 0, multi-dimensional arrays, lookups), `NinoEntries` fills the new
  entries of a set or a dictionary (each entry the element: raw items and blocks read in the pass that links them,
  `HashLinks.LinkBlock`, and scattered before it by `ReadAll` through the storage element's block map only where their
  bytes are checked and the block is long, in Untrusted mode too where `ReadSize` keeps the checks; strings through the
  item loops; others value by value), and the one loop of `HashLinks` links them. A polymorphic base's values go
  through its generated `WriteRun`, whose body is Nino.Core's pieces with the base's compare chain inside (a step
  carried into a Core loop lost: dispatch.md). A composite carries `NinoBodyTraits.Dispatches` where an item's
  formatter does (`NinoBlocks.Dispatches`: pairs, tuples, generated generic structs). Strings, UTF-8 strings, composites
  holding them and flat types are a bottom-layer kind with two loops, one per direction (`NinoItemRuns.WriteItems`,
  `ReadItems`), as raw values have the block kernels, never a loop in a top layer: the top layers call them once per run
  (`NinoRuns`, `HashSetFormatter`, `NinoDictionary`, `KeyValuePairFormatter`'s `WriteRun`/`ReadCursorRun`). What differs
  between runs is a type argument the JIT folds: the element (`INinoItem` over `ref byte item`: `NinoUtf16Item`,
  `NinoUtf8Item`, `NinoValueItem`, `NinoSlotItem`, a composite's chain of them (`NinoItemAt` over `NinoOffset`), a flat
  class's `Sealed` or `Typed`, a base's cases), where a write finds the elements (`INinoRunShape`: `Packed`, `Spaced`,
  `Entries`) and what a read does with each (`INinoRunStore`: `InPlace`, `FreshEntries`, a string table's adds). None is
  generic over a class, so the loops are never shared code. Each keeps one position, in a cursor the parts of an element
  move themselves (`NinoWriteCursor`, `NinoReadCursor`), and as few values as it can across the items' calls (x64 has
  five callee-saved registers). The write takes the free space by value and returns what is left; it asks once per
  element for the constant room of all its parts (`INinoWriteItem.WriteSpace`; a long string asks for its own) and grows
  where it stands, so no element is written twice. The read sets an element's raw bytes aside at once
  (`INinoReadItem.FixedBytes`), and every other item checks its lengths against the bytes left before it allocates; the
  run was sized by the data (a byte an element at least), so a rejected read has allocated in proportion to the bytes
  it read. Measured slower, so not
  retried blind: a first pass that measured every length of the run before reading any (`Measure`, out of line, as
  #427 first had it: a chain of dependent loads per string, and for UTF-8 a call per string; without it, local quick
  runs of 1,000 strings: `string[]` read 1.2 to 1.3 times faster, `Utf8MixedStrings` 1.2, `Dictionary<string,
  string>` 1.15, `HashSet<string>` 1.1; inlining the UTF-8 measure's one-byte counts alone only brought
  `Utf8MixedStrings` from 1.14 times the base's time to on par); a first pass that summed the run's longest forms to
  reserve them once (1,000 strings written 1.3 to 1.4 times as long, local quick runs); an offset in each string item (a register more in a run of strings alone:
  `string[]` written 1.2 times as long; a composite places its items, `NinoOffset`s); the measure loop inside
  the read's method and a store whose fields or add were in the loop (its position, count and element on the stack:
  `HashSet<string>` read 1.3 to 1.5 times as long). So a set or dictionary that must walk its buckets as it fills takes
  each element from one local (`NinoItemRuns.ReadEach`), its add out of line (`SetAdds.Stored`), and reads it fresh,
  null too: the local still holds the previous string, and a set read a null after a string as a duplicate. The dispatch
  to the kernels inline in `NinoRuns.Write`/`Read`, inlined into every collection, spent their callers' budgets
  (KeyValuePairs, NullableGridInts, BlockingCollection serialized with their writers in memory): keep it one out-of-line
  call there. Three traps cost iterations (`asm.py`, the listings in references/jit.md): a `static readonly` field of
  `NinoKind<TFormatter>` read in code shared over a class element (`__Canon`) is a constant only when the class was
  initialized before Tier1 compiled the method, and a path that returns before reading it (raw, block) leaves it a
  helper call with the loop compiled in (`HashSet<NinoNullable<int>>` 811 to 1,174 bytes), so gate it behind the kind
  first; in shared code `typeof(T) == typeof(string)` with `T` a class is no constant, `typeof(TFormatter)` is; an
  instance method of a generic struct called from shared code is not inlined (an indirect `call r8` per pair), a
  static generic method is. One write of a run of any stride and one loop per direction (`NinoRuns.Write`,
  `WriteLoop`, `ReadLoop`; #355 step 5) took these, each from `asm.py compare` against the base: pass a run in a row
  as constants (a `row` and `counted` flag, the size of `T`, `NoKey`, `AllInUse`), never read them from the
  `NinoRun`, whose five fields the JIT does not fold (every kind's path compiled into every array's write); the
  import folds only intrinsics (`IsReferenceOrContainsReferences<T>()`, on .NET 8 only once it is inlined:
  references/jit.md), constant arguments and initialized `static readonly` fields read directly, never the result of an
  inlined call (`NinoKind.Stride`, `NinoCursor.Own`, `NinoElements.OutlineWriteEach`), so a branch behind such a call is
  imported and an address of the writer taken there exposes it;
  write the choice between two calls that return the writer, or two arguments of one, as `if`/`else` statements,
  never `?:` (a `KeyValuePair` array's top-level write 5 to 38 stack accesses for a path it never takes); in a
  loop, test each piece against the caller's constants before calling it (`if (key != NoKey) WriteKey(...)`,
  `if (IsReferenceOrContainsReferences<T>()) Serialize(...) else WriteOne(...)`): a call whose test folds inside it
  is still imported and charged to the root's budget (AppData `Events` ran out and called the writer's properties,
  19 to 86 stack accesses); guard a slot path with the intrinsic before the kind and pass the value with `in` (by
  value with a span over it, every `ManagedStruct` array write and every `ReadEach` gained 6 stack accesses); take
  the reader of an inlined loop by `ref` (by value, each caller copied its reader parameter in its prolog); and
  put a row's loop out of line only with a writer of its own ((4) below): on the caller's, a `NoInlining` one left
  `FixedClasses`' writer in memory (8 to 30), and one more level of inlining (`WriteLoop` inside it) spent
  `Events`' budget. Tried and dropped: a call to the full `NinoRuns.Read` from a set's fill (shared code
  read `NinoKind<Entries>.Cursor` as a lookup: `NinoEntries<MapEntry<int, __Canon>>` 450 to 922 bytes; it calls
  `ReadLoop`), `NinoCollections.WriteSpan` as `NinoRuns.Write(values, length)` (classes' array writes inlined every
  path, `List<ICommand>` 343 to 1,289 bytes; it keeps its block test, the type asked first (references/jit.md), and
  ends in `NinoRuns.Write`). A collection's formatter keeps only what is its own (the owner's rule): taking
  its storage (a view of its internal memory through its fields or
  `Unsafe.As`, a set's entries rather than a dictionary's), its count, null, fresh or reused storage and publishing,
  and an optimization no other collection can have; every copy, bounds check, kernel choice and element loop is the
  shared layer's. A fast path that depends only on the data (element kind, byte count, stride, CPU) belongs in the
  kernel; the formatter's own code is the storage view, the semantics only it has (described as a storage shape where
  one fits: a ring as two runs, a stack walked backwards; else shared with its kind, as `NinoEntries` for hash tables),
  and its bulk path: building or reading its internal structure in one go through its fields instead of an `Add`
  or a `Get` per element (a set's or a dictionary's entries filled then linked, `SortedList`'s two arrays split,
  `PriorityQueue`'s heap adopted, `SortedSet`'s tree built in one pass, a `ConcurrentDictionary` built, a ring read in
  place), the only code that should be the collection's own, and little of it,
  and how the kernel is called: the instantiation picked where the JIT needs it (a non-generic entry such as
  `NinoStringTables.ReadSet` in code shared over a class, no extra call level in a top-level read), so an array, a list
  and a ring read raw values through the same `NinoRuns` kernel (the array's, the list's and `NinoRuns`' own short-copy
  choices, each measured apart, were three answers to one question:
  #295). A collection's own fast paths are
  layers inside its one read and one write, never entry points beside them (#350: `SortedList`'s int-only read, its
  `TypeCode` split and its hand zip became `BclDictionaries.SplitInPlace` and `Zip` under the gather); keep that one
  read out of line once it holds every path (inlined into a top-level `SortedList<int, int>`
  read it doubled it, 598 to 1,166 bytes and 17 to 34 stack accesses), and gate a layer on what the kernel needs, never on one
  kind: "memory is the wire form" is `NinoGather.InPlace` (raw without padding, or a block that is its memory), and a
  `KeyValuePair` of raw items is a block, not raw (its formatter is no raw formatter), so the split first gated on
  `Raw` sent `SortedList<int, int>` through the gather's chunk and the comparer's order check: 1,000 pairs read 1.7
  times as long (local quick runs, 1,928 against 1,152 ns) until it took `InPlace` and no bool or Untrusted check. Its write takes the gather's in-place step on the caller's
  writer (through `NinoGather.Write`'s call, the writer's copies made 1,000 pairs 1.1 to 1.15 times as long to write),
  as four lines of its own: that step as a helper inlined into `NinoGather.Write` too kept every enumerated gather's
  source in memory (asm.py: 57 to 65 stack accesses by value, 60 to 65 by reference).
- Keep eligibility for a checked collection storage path independent of the element kind. Let the shared run
  select its kernel after the storage is open. A `ConcurrentStack<T>` snapshot can use the same proved chain
  for references and composite values as for raw values, and the one write of a chain from its end
  (`NinoNodes.WriteChainReversed`).
- **Keep `NinoRuns`' kernel order; a new layer takes its place in it, never a test before it** (#355, item L of the
  unification review). Write (`NinoRuns.Write`): (1) a fixed stride (`NinoKind.Stride`: raw, slot, block, a set's or
  map's entries without references; a row, or no free entry) as one block, one reservation; (2) strings and UTF-8
  strings through the item loop (`NinoItemRuns`); (3) every formatter with a loop of its own
  (`NinoKind<TFormatter>.Runs`: a polymorphic base, a flat class or struct, a pair or a tuple with a string), a row
  through `WriteRow`, entries through `WriteRun`; (4) `OutlineRow` rows and sparse runs out of line (`WriteEach`, on a
  writer of its own where the body only moves the cursor); (5) the general loop (`WriteLoop`), which stays in that
  method. Read (`NinoRuns.Read`): (1) raw, as a block copy or, for values Nino checks, `NinoChecks.CopyValues`; (2)
  slots; (3) a block (`ReadSize > 0`); then empty returns; (4) strings and slots of items through the one loop of a
  row (`NinoItemRuns.ReadValues`), then pairs holding strings and flat structs through their own (`NinoCursor.Own`; a
  flat struct's run shorter than `NinoItemRuns.MinRun` goes on, `ShortFlatValues`); (5) value types through
  `ReadEachValue`, classes through `ReadClassElements`: prefetch for long runs, then the formatter's `ReadRun`
  (`UseReadRun`), then its loop of values. Lists and arrays of references open their slots themselves and enter at
  `ReadReferences`: (4) without the pairs, a base's short run in one call, then `ReadClassElements`. Both ask for (4)
  through the one property `NinoKind<TFormatter>.ItemRows`. Prefetch is a gated layer inside a step and never
  replaces an eligible run loop. Why: each test sits where the measured listings put it, and moving one
  changes which kernel a type reaches. Reading `NinoKind<TFormatter>.Flat` before the string test turned a string
  array's write from 4 to 29 stack accesses and a polymorphic base's from 86 to 234 (asm.py); the flat check placed
  after the local writes left sealed flat classes on the loop, and ScatteredTest's write of a million items took 1.33
  times the base's time.
- **Pass a run by `in` and a writer or reader by `ref`; never copy a struct by value right after storing its fields.**
  Use a local fieldwise copy inside an out-of-line reader or writer helper ([Registers](references/jit.md#registers)).
  A `NinoRun` (a ref and four ints) or a `Writer` passed or returned by value is copied with 16- to 32-byte loads just
  after the narrow stores that built it, which the CPU cannot forward: each copy waits for those stores to retire (a
  store-forwarding stall). #423's string run and dictionary paths did that at every level (the string runs,
  `NinoItems`, `NinoDictionary.WriteEntries`, the flat hooks): Players serialized in 2.03 times main's time, SimpleClass
  1.29, MediaContent 1.48, a top-level `Dictionary<int, string>` of 1 entry 1.51; with the run by `in`, the inline
  entry on the caller's `ref Writer` and a copy of the cursor alone (`CopyCursorTo` in and out) around the one call out
  of line, 1.16, 1.12, 1.05 and 0.87 (local x64, alternated). Copy the cursor, not the whole writer (`CopyTo` of both
  took SimpleClass's `__WriteTop` from 78 to 194 stack accesses). Find it with `perf script -F ip,sym,symoff` against
  `DOTNET_JitDisasmWithCodeBytes` offsets: a hot wide load at a method's entry right after the caller's stores.
- **Reach a generated class's members from a kernel through one accessor struct per member, never through a static
  field or table** (#355, the generator seam; `FlatEmitter`, `NinoFlat<TLayout, TBody>`). A flat class (raw members,
  bools, strings) is one chain of items nested in type arguments, each item's member a `readonly struct` whose
  `ref byte Ref(ref byte item)` returns the field (`NinoMemberAccess.Bytes(in NinoMemberAccess.As<T>(ref item).Field)`:
  the struct in place, or for a class a reference to the object) and whose `Size` is a literal, so the field is a
  constant offset once inlined. Hand a class's chain the object as `ref Unsafe.As<object, byte>(ref local)` (the element
  item's local, `NinoFlat.Sealed`): once inlined the JIT turns the indirections back into the local, and the flat
  kernels' listings matched `object`-based items' (asm.py, ScatteredTest: read 1,066/64 to 1,051/57 bytes/stack
  accesses, write loop 462/12 to 443/12). The members' empty accessor structs as fields of the nodes cost nothing. Give a member generated code cannot reach by reference (a property) a node of its own that runs the same bottom
  item over a local copy (`NinoPropertyAt`, #355 step B), never a second bottom item per kind. Gate a generic flat
  type's run hook on every type argument being a value type (`HasFlat => typeof(T).IsValueType`) and write its one value
  member by member: over a class argument the chain is code shared over it, where each accessor is a call (the rule on
  shared code above). Send a flat struct's runs through the public hooks every generated
  formatter has (`HasRunLoop`/`WriteRun`/`WriteRow`, `HasReadRun`/`ReadRun`), not through the internal
  `HasCursorRun`/`ReadCursorRun`, whose `scoped` parameters generated code for Unity's C# 9 cannot implement. The
  prototype's v1 read each member's offset and size from generic statics (`static readonly`, #436): B's write loop was
  3,708 bytes with 165 stack operands and wrote in 1.08 times the base's time; v2's accessor structs made it 1,056 bytes
  and 31 operands, writes 0.85-0.90 (local, alternated). An item's size follows the same rule: a block's is its
  formatter's `FixedSize` (a generated literal), a raw value's `Unsafe.SizeOf`, a slot's a type argument (`INinoSize`:
  the accessor's literal, or `NinoMemorySize<T>` in Nino.Core's composites), never `NinoKind<T, TFormatter>.Stride` read
  per element, which folds only where Tier1 compiles the loop after the class was initialized (838cf84c: at TC=0
  NullableFields' `MaxSize` became the literal 74; what still calls helpers there is `UnmanagedNullableFormatter`'s
  reads of `NinoLayout<T>` statics). Read the run's startup check (`__Check`, block placement and Untrusted's
  `ReadsAsIs`) once per call in the hook and pick a chain there, never per element. Send every class's run to the
  kernels, one element included (a read of one only where its loop is inlined there, `INinoFixedBody`:
  [jit-collections.md](references/jit-collections.md), "Read a run of one value"), with an entry as cheap as the loop:
  the run by `in` and the writer or reader by `ref` from the hook (`WriteRun`/`ReadRun`) through `NinoFlat` to
  `NinoItemRuns`' drivers (inlined there), never by value; a row as its first element and its count, in registers
  (`WriteRow`). With both by value through each level, a run's fixed cost made a 2-element array 2.2 times as long to
  write and WorkloadTest's `MediaContent` 1.64, so runs under 16 (`MinRun`, now only a flat struct's reads, rule (6)
  below) went element by element; by reference a `List<Image>` of 1, 3, 16 and 32 wrote in 1.05, 1.02, 0.90 and 0.95
  times the time element by element and read in 1.04, 0.99, 0.94 and 0.95 (local, alternated, #355). Forward a run,
  never a value, where a formatter wraps another (#440, #638): `CachedFormatter<T>` (another assembly's types, whose
  generated formatter is internal there) forwarded only Serialize/Deserialize, so their runs went element by element
  with a virtual call each; it now says what the registered struct formatter has (raw values, `RawFormatter`; a size, a
  block map and run loops in one object, `NinoFormatterFacts`, read once into `NinoKind`), so the kernels move raw
  values and blocks over `CachedFormatter<T>` itself, and it hands over the runs that formatter has a loop for and the
  values of a block run no kernel takes (`StructFormatterBase`), one virtual call each. Against the base through it, at
  1 to 1,000 elements (local, alternated): a sealed flat class wrote in 0.74-0.94 and read on par (0.92-1.04), a flat
  class that is not sealed wrote in 0.45-0.92 and read in 0.78-1.01, a flat base wrote in 0.49-0.89 and read in
  0.79-0.93 from two, a non-flat polymorphic base's run loop wrote in 0.18-0.82 from two, and an array of blocks wrote
  in 0.06-0.70 and read in 0.40-0.64, the times of an own type's. Values without a loop of their own keep a virtual
  call each: a shared loop named there is compiled ahead of time for every type
  ([references/dispatch.md](references/dispatch.md), "Name no shared loop"). Tell a single value apart: the run's
  construction, the forward and the kernels' entry cost it 1.06-1.19 times its virtual call (a write of one in
  `CachedFormatter.WriteRow`, a read of one before the run is built, in `NinoRuns.UseReadRun`). A flat base's
  hook hands a run of 16 or more to its own items (`NinoFlat.TakesRun`) unless more than one of its first eight values
  is a subtype, else to its dispatch: against the dispatch, 0.63/0.56/0.80 at 16/32/1,000 for its own objects,
  0.85/0.75/0.77 with one in 13 a subtype, on par below 16 and for runs alternating with subtypes. Three ways it lost
  first: from four values with the call inline (the run by `in` from the loop's method) runs of one to three took
  1.08-1.27; out of line from four, a four-value run took 1.5 (the copy and the probe); and with no probe, each subtype
  leaving the kernels and entering them again, every other value a subtype took 1.6-2.3 times the loop. A read hands the
  rest of a run to the value-by-value loop once more than one in eight elements left it (`NinoItemRuns.ReadLeft`: every
  other element a subtype, 100 of them, 4,730 -> 4,185 cycles new and 3,378 -> 1,747 in place, main 4,004 and 2,078;
  local M4); keep that test out of the driver (inline it grew every flat class's by 220 bytes and 10 stack accesses,
  asm.py). A write leaves nothing: the item writes a subtype through its formatter at the same cursor, so there is no
  second loop to change to. Short runs reaching the
  kernels showed that a class nested in a generic one wrote type id 0 in the typed kernels (its layout printed the
  model's id, not `s_typeId`). One body's write never takes the block chain (a block's copy
  pays off in runs), and a whole payload keeps a method of its own (`NinoFlat.WriteTop`): without it one value wrote in 1.11 times the
  base's time, with it 0.88. Read one body member by member (`BodyEmitter`), never through the chain, a framed one
  too (one keyed class of raw members read in 42 cycles through it, in 21 member by member, a version-tolerant one in
  28 and 17; local M4): through it a body inlined into a polymorphic dispatch kept more on the stack (ChatMessage's
  `ReadBody` 14 to 33 stack accesses, UnionItem 8 to 13), and after three fixes to the chain UnionArray still read in
  1.03-1.16 times the base's time; member by member the listings match the base's. Keep the flat branch out of the
  value-type read loop (`NinoRuns.ReadEachValue`): folded away for a struct, it still made the JIT stop inlining a
  union's `ReadBody` there (TaggedUnionArray, with no flat class at all, read in 1.06-1.09); classes take their own
  path on a constant `typeof` test, and both union reads came back to 1.00-1.03 (local, alternated). What did not move:
  reads of long runs stay on par (0.99-1.00 at 1,000 elements; the read is bound by
  the string allocations, which the member-by-member body pays too), while writes of 1,000 elements took 0.46
  (array) and 0.68 (list) for a class of four primitives and two strings. Six traps `asm.py compare` found in the
  full suite, each fixed: (1) an element that already held an object left the run, two out-of-line calls each:
  ScatteredTest's read into a million items 2.3x; read into it instead. (2) Reading new and existing elements with
  `fresh` a constant on each path of one loop inlined the body twice: 1,736 bytes, 87 stack accesses, still 1.6x; give
  each kind of slot the loop with one copy (`Held`, `Made`, jit-collections.md). (3) The string item compared an
  existing string inline (`NinoStrings.Read` with a current string): one body inlined into a polymorphic dispatch
  went 14 to 61 stack accesses; compare out of line
  (`Reader.ReadStringAt`, as `ReadString(current)` does). (4) Passing the reader by value, then by reference, to the
  run hook from `NinoRuns.Read`, inlined into every collection, kept it in memory even for short runs (8 to 27);
  put the branch in the out-of-line call those runs already make (`ReadClassElements` today). On the write side the
  branch goes after the block and string branches (read first, `NinoKind<TFormatter>.Flat` in code shared over classes
  is no constant: a string array's write 4 to 29 stack accesses, a polymorphic base's `WriteRun` 86 to 234) but before
  the general loops, which sealed flat classes take too (behind it the item loops went unused, the same bytes:
  ScatteredTest's write 1.33x); bytes cannot tell which path ran: `FlatTests.RunsGoThroughTheKernels` looks at the stack
  for frames of the value-by-value path, which must be missing (a pool behind a one-byte buffer records each growth; a
  cut run's exception), and failed with the branch moved back. (5) The chain inlined as one body into a union's or a
  base's dispatch took the caller's budget and left the accessors as calls (UnionArray write 1.08x); one body's write is
  always out of line, a small one's read inline (out of line it read 1.13x). (6) A string item kept the field's address
  and old value live across the string's allocation (UnionItem's inline read 7 to 29 stack accesses, UnionArray read
  1.1-1.15x): store a string read into an empty field as read and take the field's address again after it (12). And the
  cursor write of a UTF-8 string counted a long string's bytes again after its sizing had (1.35x for 100,000 chars):
  pass the bound where both ends of the count take one header size.
- **Compose keyed, version-tolerant and nested flat bodies from leaves of the one chain, never a loop of their own**
  (#355 step C: `NinoRegionItem`, `NinoEntriesItem`, `NinoKeyItem`, `NinoTolerantItem`; a nested type's chain as one
  item, `NinoFlat.Sealed`/`Typed`, `NinoFlatValues.Item`). Eight rules, each from a measurement or a failure: (1) An item
  that may leave the element says so as a constant (`INinoItemLeaves.Leaves`), and a node asks whether it left before
  reading on only after such an item: without the test the next items once read far outside the element with the bytes
  left wrapped negative, which passes every unsigned length check (FlatTests.Bodies' hostile twins caught it as a stray
  EndOfData after a nested subtype; such a read returns false now, then a size of `int.MinValue`); with the test after
  every item a positional flat struct's runs read in 1.08 times the time (a string's size is no constant the JIT can
  prove positive), and with the element items testing their body's size before storing a new object, AppDataTest's
  OrderBooks read in 1.05 (the test now only for a body that may leave). (2) Never let a class reach a chain as a
  type argument: a property of a class type keeps its local copy as `NinoReference`. With `string` as
  `NinoPropertyAt`'s `TValue` the chain, and the kernels over it, became code shared over `__Canon`, every item a call
  through a runtime lookup: a version-tolerant class with one string property wrote 100 elements in 6,052 ns against
  the generated body's 1,444 (after the fix 1,151). (3) A run no element leaves carries nothing for the
  stop: `NinoItemRuns.ReadItems` counts down and packs the count left into what it returns only where an item left
  (with an index for a stop a flat struct's runs read in 1.04 times step B's time, without 0.96). Keep a choice between
  loops out of their driver: such a branch's IL, folded away for classes, still made the JIT judge the class driver "too
  many il bytes" to inline into `NinoFlat.ReadSealed` (asm.py, TC=0: a call more per run, OrderBooks' read 1.08). (4)
  Nest within the JIT's inline depth: a nested item counts its level, its element item for a class and its chain's
  levels against `FlatRules.MaxItems`, and a run whose class bodies would open past `NinoDepth.Inline` goes element by
  element (the depth literal the hook passes is the bodies one element opens). (5) Time generated types from a program
  the generator compiles, each call with its concrete type: through a generic helper (`Serialize<T>(T[])`) the
  formatters are resolved at run time and the generic flat class wrote in 1.26 times its twin's time where the
  intercepted call wrote in 0.70. (6) A flat struct's run shorter than `NinoItemRuns.MinRun` is read one value at a
  time, decided at the branch in `NinoRuns.Read` (`ShortFlatValues`, the count before the static; writes did so too
  until a row reached its loop as a first element and a count, `WriteRow`): through the kernels of then a run of one
  flat struct wrote in 2.1 times main's time (a version-tolerant struct 2.8), with the gate inside the kernels' entry
  still 1.55 (1.78), with it at the branch on par (0.9-1.1 at one and three elements, against main 9540e0bb). Measure
  every new leaf at 1, 3 and 1000 elements against main, not only against the branch it builds on. Local, alternated,
  100 elements, Xeon 2.10 GHz, flat body against the same members with a callback, Tier1 (TC=0): a version-tolerant
  class writes in 0.78-0.82 (0.82-0.86) and reads in 0.89 (1.08, the `NinoLayout` statics a raw `T?` reads when its
  classes are not initialized at compile time); a keyed class 0.80-0.84 (0.79-0.82) and 0.96-1.00 (0.99-1.01); a
  version-tolerant struct 0.75 and 0.91-0.94 (1.00-1.02); a class nesting two classes and two structs 1.00-1.04
  (0.99-1.01) and 0.91-0.92 (0.95). (7) Refer to a nested type's body through a non-generic struct its formatter
  declares (`Nested`, #451), never by spelling its chain into the outer chain's type arguments: the JIT refuses an
  inline as "recursive" when the callee's generic context has more than 64 type arguments and an ancestor in the
  inline tree has the same generic definition (a `NinoGroup` under a `NinoGroup`), not because of depth, and left a
  call per element after a nested class item (FlatOuter: "recursive" inline failures 18 to 0 at Tier1, 8 to 0 at TC=0
  with `Nested`). Build every chain as a balanced tree of `NinoGroup`s of two to four parts (`FlatRules.Tree`), never
  a linear chain, so the levels grow with the log of the items (ShallowUser 7, Comment 12) and stay under
  `NinoDepth.Inline`. (8) A positional class of raw members alone (`FlatModel.NestOnly`, #452: BadgeCount, the Circle
  shapes) has its blocks as its chain, so a class holding it stays flat (its presence byte or type id, then the
  blocks), and a sealed one of fields its runs in the kernels too (`TypeModel.HasFlatHooks`, `INinoFixedBody`): one
  check for the whole run, then stores; one value keeps the generated block copy. Local, alternated, against main
  9540e0bb at 1/3/32/1000 elements, Tier1:
  `List<ShallowUser>` wrote in 0.69/0.86/0.88/0.83 and read in 0.96/0.99/0.90/0.87; Comment wrote in 0.84-0.93
  and read in 0.92-1.00 (its read hits the JIT's "too many locals", #456); FlatOuter wrote in 0.65/0.82/0.81/0.83
  and read in 0.85-0.95; Outer wrote in 0.70-0.75 and read in 0.94-0.99 (guidance; a runner A/B decides). (9) Budget
  a flat body's locals (`FlatRules.PartLocals`, at most `FlatRules.MaxLocals`, lower for targets before .NET 10, whose
  JITs fit less) and give the heaviest neighbors past it methods of their own (`FlatRules.Calls`,
  `NinoPartCall<TOwner, TPart>`; [jit.md](references/jit.md), "Keep a run loop under the JIT's 512 locals"). Comment's
  read had 30 "too many locals" failures at Tier1, none after outlining the nested reads. Outlining the nested writes
  brought the Arm64 write loop of then from 83 to 22 stack accesses against 9492b529 and let the adjacent leaf writes
  inline. Make the outlined write static
  behind the inlined item entry so the caller passes no dummy struct receiver (22 to 20 stack accesses against
  13992c10).
  (10) Never give a node of the chain an empty struct field: the JIT built such a node as a byte and an int in memory
  and loaded it back whole (a store-forwarding stall: `WriteEntries` 5,942 perf samples with an empty `NinoStart`
  first). Rebase a pair's run to its first item instead (`NinoRun.Items(a)`, `NinoItemFirst`, no offset of its own),
  which also frees the offset's register.
- **Let bools, raw structs without padding and `NinoNullable<T>` members join a flat class's blocks, their read
  checks a `TCheck` type argument over the block's bytes, never an item each** (#444: `NinoBlockAt<TMember, TCheck>`,
  `INinoBlockCheck`, the generated `__C_<member>`; `NinoBlockCheck.Bools` ORs the bool bytes and throws once on a bit
  past 0/1). Join only members consecutive in declaration order and in CoreCLR's auto layout (references, then
  primitives by size 8/4/2/1 in declaration order, then structs in declaration order at their alignment:
  `FlatRules.PredictedOffsets`, proven per call by `__Check.Write`, the chain of fields elsewhere: Mono, IL2CPP, 32-bit);
  a padded struct stays a `NinoStructItem` (padding cleared on write), and Untrusted mode keeps the chain of fields for
  checked structs (`NinoBlockCheck.ReadsAsIs`). Over the benchmark and workload models' 167 positional classes this
  took blocks from 35 of 86 members to 50 of 121 (the 21 flat classes: Image's 3 members, now also Order's Paid and
  Status). Declaring raw fields largest first would take the flat classes' chains from 91 to 56 nodes (all classes 524
  to 339, 76 gaining), but it changes the wire order, so a note for it helps only new types: left to the owner, no
  rule. Local, alternated, Xeon 2.10 GHz, median of 3, against main 9540e0bb at 1/3/32/1000 elements, Tier1 (TC=0): a
  class of three blocks with bools, DateTime, Guid, decimal and NinoNullables wrote in 0.79/0.86/0.84/0.82
  (0.83/0.92/0.88/0.94) and read in 0.95-1.01 (0.95-1.01); Order and Comment on par (Order's Tier1 read at 32 ranged
  1,018-1,276 ns against main's 1,037-1,154: noise on a shared machine, a runner A/B decides).
- **Never call the runtime's `Utf8` transcoder for a short ASCII string right after Nino's own 256-bit code.** The
  ReadyToRun CoreLib's `Utf8.FromUtf16`/`ToUtf16` are SSE-encoded, and an inlined AVX2 string kernel before them
  leaves the upper vector state dirty, so each call paid an AVX-SSE transition until the caller tiered up (TC=0, and
  every first call): a class `{ string Name; [NinoUtf8] string Tag; }` wrote in 177 ns, with the members swapped
  25 ns, with `DOTNET_ReadyToRun=0` 28 ns. On .NET 8+ ASCII text takes Nino's own kernels at every length
  (`NinoStrings.NarrowShort` and `NarrowMedium` up to 63 chars, then `NinoSimd.NarrowLong`, the default
  encoding's with another mask; reads `NinoStrings.NewAscii`, #587),
  other text a kernel for its script (`EncodeWideUtf8`) or the transcoder: a seven-member flat class 179 to 26 ns to
  write and 223 to 73 ns to read at TC=0. A
  word-at-a-time scalar loop there was slower than the transcoder at Tier1 (a 32-char read 1.36x, a write 1.21x). Suspect this whenever a TC=0 case is several times its Tier1
  time and the order of members changes it.
- **CPU policy in one place.** Choose by instruction support and vector width. The shared ISA predicates live in
  `NinoSimd`'s properties (`HasArm64`, `Prefer512`), and a size band shared by several call sites is
  one named predicate with its constants and its evidence (`NinoUnsafe.IsArm64Short`); only an intrinsic call checks
  its own ISA's `IsSupported` (`AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b) : Sse2.UnpackLow(a, b)`). Why:
  the codex/nino-audit series wrote the Arm64 short-copy band six times with four ranges and three gates, and spelled
  `!Sse2.IsSupported && AdvSimd.Arm64.IsSupported` by hand beside `HasArm64`.
- **Test a vector width with the BCL's `Vector128/256/512.IsHardwareAccelerated` in place, never through a wrapper
  property.** Why: an `AggressiveInlining` getter is still an inlinee charged to the caller's inlining budget, and the
  checks sit in helpers inlined into every case (copies, strings, masks, checks). Evidence: `9bd3c982` routed them
  through `NinoSimd.Has128/256/512`; on x64 `ScatteredTest.NinoSerializeInOrderShapes` then inlined
  `WriteRawWithId<Rect>` but called `Writer.Skip` and `RectFormatter.WriteRawBody` from it (two calls per element,
  `Skip` an `AggressiveInlining` method), 6-12% slower than main; with the checks in place again the listing called
  `WriteRawWithId` once as on main and measured 2.66/3.01 ms min/median against main's 2.77/3.05 (in-process loop,
  six alternated rounds, Emerald Rapids).
- **The JIT** ([references/jit.md](references/jit.md); the measured experiments by area in
  [jit-io.md](references/jit-io.md) (Reader, Writer, buffer writers, streams, sequences),
  [jit-arrays.md](references/jit-arrays.md) (raw arrays, spans, memory, external buffer writers),
  [jit-formatters.md](references/jit-formatters.md) (BitArray, BigInteger, StringBuilder, hashing, caches),
  [jit-collections.md](references/jit-collections.md) (collections, dictionary refill) and
  [nodes.md](references/nodes.md) (linked lists, chains, trees, concurrent collections)): keep rare or large paths out
  of line (`NoInlining`), platform
  branches in the out-of-line part, and decide options at generation time, never as a run-time branch on the default
  path (the root's budget is sized from its IL); avoid passing `ref reader` / `ref writer` to an out-of-line helper
  when it would force a register-resident cursor to spill. Check the caller and helper when the cursor is already
  held by reference, as in the multidimensional heavy read ([vectors-multidim.md](references/vectors-multidim.md#heavy-reads)). Mark every small
  helper `AggressiveInlining`; add nothing to a method whose inlinee sits at the edge of the budget; write a platform
  test as `A || B` of branch-free operands at
  each site; fold JIT-time checks into one `static readonly`; keep locals few; a smaller listing is not a faster one;
  fast modulo on x64 only; keep a hot field off other threads' cache lines with a padded struct field; code run once
  per type at startup calls nothing generic over the formatter.
- **Dispatch** ([references/dispatch.md](references/dispatch.md)): no virtual dispatch on a serialize or deserialize
  path where a direct form exists (the owner's rule); call a formatter known only at run time through a `static
  readonly` field read directly, never through `??`, and keep it never null; the inventory of the indirect calls that
  stay (another assembly's `[NinoType]`, shared generic code, the netstandard block loops, user-extensible points, one
  per top-level call in shared code) and why.
- **Never box** (the owner's rule): nothing on a read or write path, nor on a branch of one that FullOpts code compiles
  before the field guarding it is set, boxes a value type. Test a value of a type parameter for null with
  `NinoUnsafe.IsNull`, never `== null`. Its design, each part measured: `default(T) != null` first, which optimized
  code folds for every value type, so only a `T?` reads anything (without it `HashTables.Link<NinoNullable<int>>` grew
  486 -> 761 bytes); then one load of the presence byte at the `static readonly` offset `NinoPresence<T>` found, a
  constant once the class is initialized (a static found on first use instead kept a load, a call and the recycling
  of a value known to be default in every top-level read of a `ManagedStruct?`, 657 -> 932 bytes, and
  `Nullable<T>.Equals(object)` boxed nothing but stayed a call, `HashTables.Hash<int?>` 1 -> 6 stack accesses); where the
  class is not yet initialized when the caller compiles, a class-init helper remains, so leave out a test the callee
  makes anyway (`EqualityComparer<T>.Default` hashes null as 0, so `HashTables.Hash` tests only beside another comparer:
  `Link<int?, int?>` 1,176 -> 1,036 bytes on Arm64), and give one on a branch that may not run at Tier0 a read of
  `NinoPresence<T>.Offset` on a branch that does (without it `Link<int?>` went 24 -> 59 stack accesses). In a Debug
  build, which CI's tests run, `default(T) != null` is a real box (24 B per `int` key of a `Dictionary<int, int?>`
  read), so Debug asks the offset (-1 for any other type) instead.
  `== null`: on a `T?` the JIT
  removes that box only where the boxed value has no side effects, and .NET 11's JIT kept it in an inlined call (#449: `HashTables.Hash` boxed every non-null `int?` of a
  `HashSet<int?>` read, 46,152 B against 22,176 per 1,000 and 2.2x main, cc8f4132; the dictionary path of the same
  test still boxed in a `Dictionary<int?, int>` read, and `NinoRecycler.Discard` a `ManagedStruct?` replaced by null
  in `NinoRuns.ReadEach`, 61694e6b; on #355's branch the same box made NullableHashSetInts deserialize in 15 times
  main's time until `HashTables.Hash` tested the constant first, `!set && key == null`).
  .NET 8 and 10 folded every one of them, so measure on .NET 11 too (`AllocationTests` runs on net11.0; a program on
  .NET 10 saw none). Never use the formatter in a default interface member (`GetType()` there kept the struct boxed on
  every unfolded branch that reaches it), never pass a struct as `object` (`Unsafe.As<Array>(value)`) or an interface,
  and hand a constructor that takes an `IEnumerable<T>` a `RentedItems<T>`, never an `ArraySegment<T>`: the
  benchmark's listings went from 10 boxing methods to 0 at Tier1 and from 92 to 0 in FullOpts code (asm.py `dump
  --boxes`, which names the type of each inline box: a listing alone shows it as a `CORINFO_HELP_NEWSFAST` like any
  `new`). By design and listed apart (`BOXES_BY_DESIGN` in asm.py): a C# union's case (the language stores it as
  `object`), the startup checks' `object` keys, registration by reflection, the one `INinoRawArrayFormatter` object
  per type. Not Nino's: .NET 11.0's `Dictionary` boxes a `T?` key in every lookup and insert the JIT inlines into the
  caller (1,000 keys read into an existing `Dictionary<int?, int>`: 24,000 B; none on .NET 10), and a user struct
  without `IEquatable<T>` is boxed by the runtime's comparer as a set's or dictionary's key.
- **Bounds checks and vector loops** ([references/vectors.md](references/vectors.md), the index of the vector files):
  index through a ref to the first element and `Unsafe.Add` behind the one length check, and reuse a length proof
  instead of checking twice; dispatch 512/256/128/scalar from `NinoSimd`; bump `ref` cursors and count down (with the
  measured exceptions); take `Vector128` parts out of the loop on Arm64; consecutive `tbl` registers; `Unsafe.As` for
  `Vector<T>` in the netstandard builds. By concern: [checks](references/vectors-checks.md) of strided bytes, bools
  and value ranges with accumulators and subtract-and-OR; [nullable slots](references/vectors-nullable.md);
  [blocks](references/vectors-blocks.md): strided runtime entries through the block path, ISA and vector-width gates
  (Ice Lake), Arm64 lane groups on the 16-byte grid, allocate uninitialized only when every byte is written, nothing
  added to `ArrayFormatter` / `ListFormatter.Deserialize`, research the microarchitecture before probing a gap on one
  CPU, and the Ice Lake attempts not to retry; [copies](references/vectors-copies.md): long copies by width and destination, the
  Arm64 65-128-byte head and tail, the masked copy; [strings](references/vectors-strings.md);
  [collections](references/vectors-collections.md) (`SortedList`, pair interleave, `PriorityQueue`);
  [multidimensional arrays](references/vectors-multidim.md).
- **Unity, Burst and IL2CPP** ([references/unity.md](references/unity.md)): a generic formatter takes its type
  parameters' formatters as type parameters; never cast `default(TFormatter)` to an interface per value; native
  kernels as function pointers in static fields, each `calli` in its own `NoInlining` helper, called only within their
  contract (`Permute`'s ranges never overlap), checked in Core; thresholds from a sweep;
  build only the mask a call needs; where the WebGL kernels pay; what an IL2CPP class read costs.
- **Prefetch, every runtime** ([references/prefetch.md](references/prefetch.md)): decided at generation time for
  references in contiguous containers, how each platform prefetches, and every attempt in .NET, Go and Rust with why it
  did or did not land (.NET selected per run, Rust gated on the last-level cache, Go not
  landed).

## Recording a technique

A technique found and measured, faster or slower, goes into the reference file of its topic as one bullet, written as
AGENTS.md "Keep what you learn" says (rule, why, evidence: case, CPUs, runner numbers, commit or run). A new topic gets
a file and a line above. Go, Rust and TypeScript techniques go to `optimize-runtimes`.

## Reading the listings

- On an Apple silicon Mac, read x64 code from the x64 .NET runtime under Rosetta (the owner's choice, 2026-12-29):

  ```bash
  X64=$(runtimes/csharp/benchmarks/asm/rosetta.sh)       # once: softwareupdate --install-rosetta
  dotnet build -c Release runtimes/csharp/benchmarks/asm/loop -o <host>
  ROSETTA_ADVERTISE_AVX=1 DOTNET_JitDisasm='Nino*:* NinoGen*:*' DOTNET_JitStdOutFile=<out.asm> "$X64" exec \
    --additionalprobingpath ~/.nuget/packages <host>/loop.dll <Nino.Benchmark.dll> WorkloadTest NinoSerializeRpcCall 5
  ```

  Why: the process runs what the x64 JIT made, so each method has its real Tier1 code with the dynamic PGO's
  decisions. Evidence (`LockstepFrames` write, #587): none of its Tier1 methods was compiled with minopt; the cross JIT
  below compiled that case's loops, which return a `Span<byte>`, and the methods calling them without optimization, and
  the listing read as a slower program. Without `ROSETTA_ADVERTISE_AVX=1` the listing is a machine's with SSE4.2. The
  last `(Tier1)` listing of a method is the one that runs, unless it is inlined: an `AggressiveInlining` loop also gets
  a Tier1 listing of its own, for the calls its caller made while still unoptimized, so read it inside the caller
  (`WriteItemsInline` in `WriteFixedRow`: 19 instructions an element in its own listing, 18 in the one that runs).
  Take times from an x64 runner: Rosetta runs a translation, in which a call costs more than it does there (31 x64
  instructions with one call ran as 99, main's 36 without one as 75). Where two forms differ in their calls, count the
  instructions of the listings.
  Check that the case's method is there as `(Tier1)`: on a busy Mac five seconds were not enough to get there (a
  time a hundred times the usual one says so too), and then give it 15. Too short a run can look sound: an empty
  dictionary read at 1.24 of main's cycles after half a second and at 1.00 after two.
  Warm a whole suite there without the record of the inlines given up (`asm.py --inline`, `NINO_JIT_INLINE`): with it
  the process ended with SIGSEGV after 33 listings in 8 of 8 runs, before and after a change alike; without it 5 of 5
  finished.
  `ReferenceTest.NinoDeserializeGraph` dies there (exit 139) while the JIT of .NET 11 prints, main's too and whatever
  the filter names, and runs without listings: read the methods the file holds (all but the last few of the run), and
  do not look for the fault in Nino.
  Delete `<out.asm>` before each run: `DOTNET_JitStdOutFile` appends, and a method of the build before reads as one of
  this build. In a program of your own that is built against two versions of Nino.Core, build each outside the
  project's folder, delete `obj` between them and `cmp` the two DLLs before believing "no difference": MSBuild takes a
  DLL of that name inside the folder, such as the last build's output, before the `HintPath` (#644: two "identical"
  listings came from one DLL).
  Compare a loop by what it does per element (stack accesses, calls, stores a load waits for), not by the
  method's length.
- Do not read Zen 5's cycles from llvm-mca: `-mcpu=znver5` is its Zen 4 model (LLVM 23.1.2 prints the same for both),
  which stores one 8-byte word a cycle where Zen 5 stores two. It gave three loops 5.01 cycles an element that took
  800, 898 and 900 ns there (`GenericBoxes`).
- Give llvm-mca a cache miss before blaming a runner's core for a loop that is faster everywhere else: it takes every
  load for a hit. `// LLVM-MCA-LATENCY 60` before a load and `// LLVM-MCA-LATENCY` after it set that load's latency (LLVM
  23; the instruction table still prints the old one). Write out a few elements of the executed path, sweep 0 to 150
  cycles, and add a wrong jump by hand: nothing after it starts before its target is known. That showed in minutes why
  a wide base's writes lost on Neoverse-N2 alone, which no timing on an M4 did reliably ([dispatch.md](references/dispatch.md),
  "Warm the objects of a long scattered row").
- For AVX-512, which Rosetta lacks, use the matching cross JIT (`asm/cross-jit.sh`) in a private .NET runtime copy.
  A short-copy change (88315b4c) grew `ToArray` from 205 to 412 x64 bytes, or 478 with AVX2 and AVX-512
  disabled, while the x64 serialization caller's normalized listing stayed identical.
  Look for `; compiling with minopt` in it first. The Linux x64 JIT hosted on macOS asks the runtime how SysV passes a
  struct and gets no answer, so it compiles every method that passes or returns a struct by value without optimization,
  and small ones stay calls in their callers. A wrapper library that answers from the struct's field layout gives the
  Linux listings (#587: none of eleven cases' Tier1 methods fell back). The Windows x64 JIT has no such gap, but eight
  callee-saved registers to Linux's five, so its stack accesses read too low for a runner. Compare two dumps only when
  both hold all their Tier1 methods.
  Leave the profile on (`DOTNET_TieredPGO`) for a loop with a cold call in it. Without one, as in NativeAOT, the
  registers go to the cold path as well: the write of a `LinkedList<string>` read 60 instructions and 7 stack accesses
  an element without a profile and 50 and 2 with it (the loop that is `NinoNodes.WriteItems` now).


- x64: `--asm` of `runtimes/csharp/benchmarks/asm/asm.py`, once per ISA (`DOTNET_EnableAVX512=0`, `DOTNET_EnableAVX2=0`).
- Arm64 listings of any case on an x64 machine: `Nino.Benchmark.dll` run directly with `DOTNET_STARTUP_HOOKS` set to
  `asm/jitwarm`'s build, `NINO_JIT_FILTER` to the case, `DOTNET_AltJit='*'`, `DOTNET_AltJitName` the name
  `asm/cross-jit.sh` prints and `DOTNET_JitDisasm` the methods, stdout to a file, then `members/split-asm.py`; count
  `[fp, ...]`/`[sp, ...]` accesses other than the prolog's `stp`/`ldp`. The .NET 11 cross JIT heads its listings
  "arm64" in lowercase: split-asm.py matched "ARM64" and wrote every listing to the x64 file until #347's check fixed
  it. Arm64 has ten callee-saved registers (x19-x28) to x64's five: a string run's read kept its source,
  bytes left, count, element and stride in x20-x24 with one spill (the new string around the widen call), the UTF-16
  and pair writes none, where x64 spills more (#347, storage-347-350).
- NativeAOT: ILC compiles with the JIT, which takes the same options as `--codegenopt`: publish
  `runtimes/csharp/benchmarks/Nino.Benchmark -r linux-x64` with `PublishAot` set in a props file passed as
  `-p:CustomBeforeMicrosoftCommonProps=` (conditioned on the project name, or the netstandard references get it) and
  `<IlcArg Include="--codegenopt:JitDisasm=*" />`, `--codegenopt:JitStdOutFile=<file>` and `--parallelism:1` in one
  passed as `-p:CustomAfterMicrosoftCommonTargets=`, with `<TrimmerRootAssembly Include="Nino.Benchmark" />` (7
  minutes, 570 MB of listings for `*`; `IlcGenerateMapFile`/`IlcGenerateMstatFile` add the map). Direct calls show as
  `call Name(...)`; `call [rax+0x..]Type:Method` is virtual, `call [r11]Iface:Method` an interface dispatch cell,
  `test reg, 2` before `call [reg-0x02]` a fat pointer of shared generic code, and `lea rax, [(reloc ..)]` then
  `call rax` a helper. Walk the direct calls from each case to find what it reaches. Its `--verify` stops in
  MessagePack's setup (not AOT-safe), so time a scratch program instead.
- Arm64 from an x64 machine: `runtimes/csharp/benchmarks/asm/cross-jit.sh` installs the other architecture's JIT, and
  `DISASM=1 runtimes/csharp/benchmarks/members/run.sh` writes both listings for the member cases (that JIT only lists: with
  `DOTNET_AltJit='*'` around `asm.py`, the build and the benchmark died with SIGSEGV); or build for `linux-arm64` and
  run under `qemu-aarch64-static` with
  `DOTNET_TieredCompilation=0 DOTNET_JitDisasm='<method>' DOTNET_JitStdOutFile=<file>` (the code paths only a type
  outside the benchmark suite takes, such as `(byte, int)` for the 64-byte permutes, need a small program of their own).
  A clean loop is loads (`ldp`), lookups, stores (`stp`) and the cursor adds; `stp`/`ldp` to `[fp, ...]`, `mul` or
  `mov v..` in it are the signs above.
- A box: `CORINFO_HELP_BOX_NULLABLE` (a `T?`), or `CORINFO_HELP_NEWSFAST` of a value type's method table, which only
  `asm.py dump --boxes` can name; read the branch it sits on before calling it dead.
- The signs in any listing: `Reader:Skip`, `Reader:CopyTo` or `NinoUnsafe:Read` as calls (the budget or the local limit ran out: `asm.py --inline` names which, references/jit.md);
  `NinoReadContext:Return` or `NinoWriteContext:Return` calls and `[rbp-0x..]` loads and stores of the cursor (the
  reader or writer was not kept in registers).
- The block order of a Tier1 method varies between dumps of the same code (profile data): `asm.py` dumps of
  `--filter TupleList` showed `NinoBlockCollections.WriteEach<(int, long)>` with its permute loop moved, dumps of
  `--filter SerializeTupleList` the same listing on both sides. Before calling a listing changed, dump both sides
  again with the narrowest filter and compare the instructions with addresses and labels normalized.
- Find where a case spends its time before reading its listing when the hot method is not obvious (EgorBo's
  BlazingFastDotnet skill, MIT, has the full recipes): on Linux, `perf` over the JIT's frames
  (`DOTNET_PerfMapEnabled=1 DOTNET_PerfMapStubGranularity=3 DOTNET_JitFramed=1 DOTNET_EnableWriteXorExecute=0` for
  the profiling run only, `perf record -k 1 -g -F 3999 -p <pid>`, `perf inject --jit`, `perf annotate --stdio2`),
  with BenchmarkDotNet in process (`[InProcess]` or `-i`) and long iterations so one process holds the case; a
  sample lands a few instructions after the stall (skid), so read the instructions before it. Allocations:
  `dotnet-trace collect --providers Microsoft-Windows-DotNETRuntime:0x80000000000:4` (.NET 10's randomized sampling)
  names the types and stacks, which `asm.py dump --boxes` does for boxes only. `DOTNET_JitDisasmDiffable=1` prints
  listings without addresses, for a hand diff outside `asm.py`.
- **Sample both sides before explaining a slower case; do not infer the cause from static counts.**
  `runtimes/csharp/benchmarks/asm/loop.sh <base> <head> <Class.Method>` loops the method in one process per side (±2 %
  on a quiet x64 machine) and prints each side's methods by share. In #355 four rounds that cut calls, stack accesses
  and instructions left MixedPairsStringSealed at 0.82 of main and slowed ScatteredShapesInto; the samples named the
  causes at once: a per-pair add that did not inline into its loop (0.83 to 1.04 once the read and the add were one
  loop), and a class body that kept the reader in memory.
  Count what runs as well, each benchmark method in a process, with PGO and without (`benchmark`, "On a Mac that other
  work shares, count instead of timing"): a listing shows a call but not that it is made once per string. In #638
  `NestedStringLists` stood among 54 methods `asm.py` listed, and counting all 792 showed that it had lost (50,199 to
  53,402 instructions) and so had two arrays of fixed-size classes that `asm.py` did not list (2,816 to 3,016). A Mac
  has no `perf`; where a count and a listing disagree, let a second thread suspend the running one (`thread_suspend`,
  `thread_get_state`, `thread_resume` of `libSystem.dylib`), read its program counter some ten thousand times and
  disassemble the hot addresses: it shows which method really is the root.
- **Fewer instructions can be slower: look for a value updated in memory once per element or member.** Two bodies of
  1,320 bytes, 19 calls each, ran 12 % apart because one advanced `[reader+8]` and `[reader+18]` for every nullable
  member, a chain of store-to-load forwards, where main held both in registers.
- Timings on a shared machine vary by ±15 %: read the code before trusting a local difference, and take the decision
  from runners (`benchmark`). The wire format must not change unless that is the point: compare the bytes. A local
  regression that repeats in every round can still come from one profile: time the case again among other sizes before
  looking for its cause. 100 wide structs of a `ConcurrentStack` took 1.06 to 1.13 of the time in the three rounds of
  one sweep under Rosetta, with 10 % more instructions, and .96 to 1.03 in the four of the next; the loop's Tier1
  listing was the same in both builds.
- **Compile a timing host's own loop `AggressiveOptimization`, as BenchmarkDotNet's is.** Replaced on the stack after
  1,000 calls, the loop inlines a small case through its delegate before the case's classes are initialized and its
  profile is there, and keeps that code however long the warm-up. 24 ints of a `ConcurrentStack` took 643 instructions
  instead of 289 after six seconds, and a change read as 1.15 times the old code's time where it takes .96.

## Owned elsewhere

- `NinoSettings.Untrusted` tests stay a single `if` on a frozen field with the work out of line (`audit-security`).
- Paths through a runtime's internals: `runtime-internals`. Platform matrix and emulators: `platforms`; a vector
  path chosen by `X.IsSupported` uses X's own intrinsics under that test, or NativeAOT runs it in software
  (`platforms`).
- Go, Rust and TypeScript: `optimize-runtimes` (the techniques: inlining and GC, bounds checks, Rust's fixed-size
  blocks, strings, dispatch, Go's block checks); their rules: `audit-runtimes` and `runtimes/*/AGENTS.md`.
- Generated code's listings: `audit-generated-code`.
