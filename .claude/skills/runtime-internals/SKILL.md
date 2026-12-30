---
name: runtime-internals
description: "How Nino reads and builds a runtime's own objects through their fields instead of the public API - CollectionViews (List, HashSet, Dictionary layouts per runtime), mirror classes and ObjectTypes.Retype, ImmutableDictionary/ImmutableHashSet trees (HashTrees), ImmutableStack/ImmutableQueue nodes (StackNodes), SortedSet red-black trees, LinkedList rings, ConcurrentDictionary buckets - with startup checks, public-API fallbacks and the FastPaths tests. Use when adding or changing such a path, when a collection reads or writes wrong on Mono, IL2CPP or 32-bit, or when a startup check fails. Triggers: CollectionViews, HashTrees, SortedSetNodes, ReadLinked, ConcurrentTables, Retype, mirror class, startup check, FastPaths, runtimes/csharp/tests/Nino.RuntimeTests, Mono abort, SortedSet, ConcurrentDictionary, 读错, 启动检查, 运行时内部, 镜像类, 字段布局, 红黑树."
metadata:
  internal: true
  triggers: "建表, 快速建表, 逐个添加, 树结构, 树的读写, 哈希表, 字典读写, 链表, LinkedList, bulk build"
---

# Runtime internals

Reading a collection through its public API (an enumerator) and building one through it (a builder's `Add` per
element, rehashing, rebalancing) cost a call or more per element, while its own fields can be read or filled in one
pass; the price is that every runtime lays those fields out its own way and may change them. So every such path proves its layout at startup and keeps the public API as the fallback, and is
tested on every runtime it can meet.

- Adopt a priority queue's nodes only after validating the runtime's layout and four-way parent rule.
  Check the entire run against the destination comparer before publishing it. When it is not a heap, enqueue
  in wire order, never heapify: for `(A,2) (B,1) (C,0) (D,2)` successive enqueues dequeue `CBDA`, the bulk
  constructor `CBAD` (#599). The two elements at priority 2 come out in opposite orders.
  For writes, reuse the validated node array and copy only the live count, with a version check around the
  copy. The comparer does not matter on write, because the bytes preserve the existing heap order.

## Reading a runtime's collections through their fields

A path through a runtime's internals (`CollectionViews`: the fields of `List<T>`, `HashSet<T>`,
`Dictionary<TKey, TValue>`, ...) declares a layout for each implementation (.NET 64-bit and 32-bit, Mono and
Unity; some mirrors also match .NET Framework's class library, which Nino no longer runs on), checks it against an instance with known contents at startup and uses the public API when none matches. Keep
the fallback (the enumerator) out of line.

- A field found by a layout may be another field, or one the runtime leaves unset: read its value from an instance with
  known contents before a constant is made of "the field exists". Mono's `Dictionary` matches .NET's 64-bit layout, but
  where .NET keeps the fast-modulo multiplier it has something that is 0, and an `OrderedDictionary` has the field on
  32 bits too. While each bucket tested the multiplier for 0 this did not matter; once the loops trusted the offset,
  every key went to bucket 0, the startup check failed and Mono lost its map paths (#609, `HashTables.WithMultiplier`).
- Capture the published head of an exact CoreCLR `ConcurrentStack<T>` once when writing raw elements. On the
  checked .NET 8 and 10 layouts, popping and clearing replace the head and keep the published chain intact. Count
  that chain, reserve once and walk it again to write bottom to top. Check field shape and offsets before using
  the mirrors, and retain the public snapshot on other runtimes or with other formatters. The local Arm64
  8,192-element cases went from 98,632 B (`int`) and 393,496 B (`Guid`) to zero warmed allocation. See
  `ConcurrentStackNodes` and the compacting GC regression in `CollectionSerializationTests`.
  Its gate is `Environment.Version.Major >= 8` (the owner's call): field checks prove the layout, not the pop
  semantics, which were read in the .NET 8 source; `ConcurrentStack.cs` is the same file byte for byte in
  `release/8.0` to `release/11.0`. A runtime that changes them is caught only by the unit test
  `ConcurrentStackKeepsTheCapturedChainAcrossPopsAndCompaction` running on it, so a new .NET joins the unit tests'
  targets when it ships, and its `ConcurrentStack.cs` is diffed against `release/10.0` then. An explicit list of
  versions (8 or 10) had left .NET 9 and 11 on the allocating snapshot.
  Keep the independently obtained node reference in that probe: public enumeration witnesses values and order,
  and the mirror reference slot must be checked before the GC can see it as a reference. On .NET 10 an
  `UnsafeAccessorType` annotation for a private `Node` field rejects the required translated byref return with
  `NotSupportedException`. An unannotated `ref object` has a different field signature and throws
  `MissingFieldException`. Revisit when CoreCLR offers a type-checked field read that can return the reference by value.

## Building a runtime's objects without its public API

- **Fill the storage, then publish** (#350, #355 step 6): read straight into the collection's own storage
  (`SortedList`'s keys and values, a .NET 10 `PriorityQueue`'s heap, new nodes of a `LinkedList`, a stack or a
  `ConcurrentDictionary`), check what
  its comparer requires (keys strictly ascending, each priority at least its parent's), and only then set its size,
  head and version; out of order, add them through the public API. Until then the collection is empty, so a read
  rejected half way publishes nothing; what it read stays in the slots, so the next read clears an array it keeps
  (`optimize`, references/nodes.md). Grow an existing queue's heap the way enqueuing would
  (`EnsureCapacity(capacity + 1)` until it fits), not to the count: `PriorityQueueReadsRawHeapWithoutChangingInsertionOrder`
  pins the capacity a refill leaves.
- Check closed layouts where typed field accessors are available. `SortedList` compares the closed type's field
  offsets with the verified mirror offsets from its own out-of-line path. `PriorityQueue` checks its typed fields
  after one enqueue, which does not call the priority comparer. The mixed-size probes run in `FastPaths` (#350).
- Check the owner of `PriorityQueue.UnorderedItems` against the queue that produced the view before sharing the
  heap writer (`PriorityQueueHeap.Items`).
- Fill an `OrderedDictionary`'s entries as every map's (`NinoEntries`), link them as every map's (`HashLinks`),
  move the version last (`OrderedStorage`), and guard the fill as every reachable table's (`NinoFill`). Its entry holds
  `Next` before the hash code (a constant of its shape, `OrderedStorage.Shape`), buckets are one-based and -1 ends a
  chain, so check the closed entry's
  offsets per key and value (`OrderedStorage.Plan`), not only one probe type: the `FastPaths` string pair caught a
  probe that assumed the first bucket field at offset zero. Hash a string key with the comparer the map stores, and
  past the collision limit replay the pairs through the public `Add` (`NinoEntries.Replay`), which switches the map to
  randomized hashes.
- Write an immutable builder from the root (or the array) it holds, through mirrors that compare the root's address
  with its collection's before reading it as a reference, and check the version after the write (`BuilderFields`).
  Never call `ToImmutable()` on a write: it freezes the builder's nodes, and every later change of the builder copies
  them. The snapshot a builder caches is no substitute: it is gone after the first change. The nested generic
  builders' `UnsafeAccessorType` accessors threw `MissingFieldException` on local .NET 11, so mirrors it is.
- Validate the inherited list on an actual `ObservableCollection<T>` before filling it. A fresh collection can
  be filled through that list with its normal constructor-initialized event and reentrancy state. Verify the
  protected notification and reentrancy methods against real subscriptions before batching an exact collection.
  Refill through the list, then notify Count, Item[] and Reset within its reentrancy block. Block collection
  mutations while element formatters or recyclers can run user code, and check for subscriptions after that block
  ends. Derived types and unverified layouts use public mutations.
- Fill a layout-checked `ReadOnlyCollectionBuilder<T>` through its backing array and publish the size and
  version after the read succeeds. Clear any partially read references on failure. Keep the chunked public
  fallback when sizing the whole array would exceed the read's allocation budget. On the #305 x64 matrix at
  TC=0, 1,000 integers went from about 10.2 μs to 0.95 μs fresh and 8.1 μs to 0.27 μs reused.

`Nino.Immutable/HashTrees.cs` (an `ImmutableDictionary` or `ImmutableHashSet` built as its tree, instead of one
builder `Add` at a time); `SortedSetNodes` in Nino.Core (a `SortedSet<T>`'s red-black tree); `ReadLinked` (a
`LinkedList<T>`'s ring of nodes); `ConcurrentTables.Builder` (a `ConcurrentDictionary`'s bucket chains);
`ConcurrentStackNodes` (a stack's chain), `StackNodes` in Nino.Immutable (an `ImmutableStack`'s chain and an
`ImmutableQueue`'s two), and on .NET 10+ `ConcurrentQueueSegments` (a queue's segments) and `ConcurrentBagQueues` (a
bag's work-stealing rings), for reads and writes. One way for
every runtime where one works, and a separate way per runtime (behind `#if` or a startup check) only where none does.
What works everywhere so far:

- **Mirror classes** that declare the fields of the real class in its order, read and written through `Unsafe.As`:
  every runtime lays out two classes with the same field list the same way. Check the field lists of every version of
  the library users may have (System.Collections.Immutable 1.5 to 10.0 have the same fields), and check the layout at
  startup against an instance with known contents, through the public API; use the public API when it fails. Run
  every such check through `ObjectTypes.Passes` (a check that throws fails; Nino.Immutable shares Nino.Core's
  probes through its companion assembly access), never a `try`/`catch` of its own: round 129 merged seven copies of that wrapper
  (`HashTables`, `ConcurrentTables`, `CollectionViews`, `SortedSetNodes`, `ValueViews`, `HashTrees`, `SortedTrees`).
- **Never call an instance method on a mirrored object** (a `MemberwiseClone` helper in the mirror class): Mono and
  IL2CPP take a shared generic method's context from `this`'s class, and Mono aborts (an assertion, not an exception,
  so no `catch` helps). Static code only.
- **Allocate a mirror instance with `new` and set its type word** to the real type's (`ObjectTypes.Retype`): the same
  fields mean the same size and the same references for the GC. Faster than `RuntimeHelpers.GetUninitializedObject`
  (13 ns on .NET 10 but 77 on .NET 8, FormatterServices 59 on Mono) and needs nothing IL2CPP may lack. The type word
  sits where the reference points (CoreCLR: method table, one header word; Mono and IL2CPP: vtable or class, then the
  monitor, two words), found at startup; call `GetType()` on a retyped object out of line (`NoInlining`), or the JIT
  folds it to the type it allocated (Arm32 did). The nodes of a chain are made so too (`NinoChainNode<T>`,
  `NinoNodes.ReadChain`): prove them at startup by reading a made collection back through the public API
  (`StackNodes.Usable`).
- **Build a startup check's collections from enumerables, never through a `params` call** (`ImmutableList.Create(a,
  b)`, `ImmutableHashSet.Create(...)`): C# 13 binds it to the `ReadOnlySpan<T>` overload of the System.Collections.Immutable
  the build compiles against, which Mono's lacks, so the check throws `MissingMethodException` there, `Passes` reads it
  as a failed layout and the path is silently off (#355 non-contiguous step: `HashTrees.Usable` and
  `SortedTrees.Usable` were false under Mono until the checks took `CreateRange` of an enumerable; the `FastPaths` row
  caught it).
- **Describe a tree to `NinoTreeWalk`, never walk it in the collection** (#355, `CompilerServices`): every binary tree a
  write walks (a `SortedSet`'s, the immutable trees) is a node class whose children and element, or key and value, lie
  at offsets measured from a mirror instance (`NinoGathered.OffsetOf`; `ObjectFields.OffsetOf` in Nino.Core), and so
  does the tree of a hash bucket's further items (`NinoTreeOffsets.More`). A `readonly struct` that is not generic over
  the element holds them with the node that ends a subtree (`INinoTreeNodes`); which walk an element takes, with the
  numbers: `optimize`, references/nodes.md.
  A tree whose subtrees end at an empty node is walked with that node as the end, so a null child there is a tree
  changed during the write, never a crash.
- **Build trees directly from native-layout wire runs.** Check the count and the formatter's raw layout first.
  Load the node's value with an unaligned read, including at odd payload offsets on 32-bit targets. Sort only when
  the wire order requires it. A hash set collects its hashes once and checks each collision group against the
  configured bound before comparing its elements.
- **Cache a successfully read immutable raw tree by the exact payload.** Keep one value and at most 64 KiB of
  privately owned payload per closed collection type and thread. Compare the bytes, including signed-zero and
  NaN representations. Run the normal length checks on hits and publish only after the complete read succeeds.
- **Never pass a mirror to code that casts it to the real type** (an `[UnsafeAccessor]` with `UnsafeAccessorType`
  parameters, a real constructor or method): the mirror class is sealed and unrelated, so once the JIT inlines the
  call it folds the cast to "always throws", drops what follows and leaves a trap there; the cast then succeeds on the
  real object and the process dies, only in Tier1 and with no message (exit 134, 133 on macOS). `ImmutableSortedSet<T>`
  built its nodes through the runtime's constructor this way: the fuzzer's `Imm` target crashed on Arm64 and x64
  while every unit test passed. Allocate the mirror and `Retype` it, as every other tree does, and test a builder
  after tier-up (`ImmutableTreesBuildTheSameOnceTheirBuildersAreOptimized`). To find such a trap, run the fuzzer's
  `worker` with `DOTNET_JitDisasm=<method>` and look for `brk` / `int3` on the hot path.
- **Hash tables filled this way still count collisions** (`audit-security`: `HashTables`, `ConcurrentTables`).
  Probe the same `ConcurrentTables.Build` that reads use, with a local node type word until the layout decision
  is complete. Insert distinct hashes into the same bucket, remove the new head and look up the old one: a
  duplicate-key probe alone never tests the `_next` store. `Nino.RuntimeTests` also compacts and mutates both
  raw and padded dictionaries (#599).
- **Fill a new hash table's entries through their run, then link them** (#355 step 4): a read of a new `HashSet` or
  `Dictionary` that `HashTables.CanInsert` accepts reads its values into the entries with `NinoEntries` (each entry
  the element, a storage element: raw items and blocks scattered by the block kernels at the offsets
  `CollectionFields.EntryBlocks` proves at startup (a `FastPaths` row),
  others value by value) and `HashLinks` hashes and links them in one pass, plain blocks decoded in it (`LinkBlock`),
  and `NinoFill` empties a table the caller can reach when either ends early; the startup checks
  (`CheckSet`, `CheckMap`) fill and link the same way, so the hashing they find is the one the reads use. Never add a
  fill, a link step or a cleanup of its own for one element kind or table. Why: the raw-only `TryFill`/`TryRefill` and
  `NinoDictionary.ReadEntries` were three fills of one table with the same checks; one fill keeps one place for the
  collision count, the duplicate rejection and the cleanup. Evidence: `HashTableFillTests` (sets of tuples with
  strings, blocks, `DateTimeOffset`; dictionaries of blocks; a bad bool in a scattered block leaves the set or
  dictionary read into empty), `Nino.RuntimeTests` `HashSet<Small>`, `HashSet<(int,str)>` and
  `Dictionary<(int,short),Waypoint>` on .NET and Mono (bytes equal).

## Proof

- Run it on .NET 8 and 10, the `net472` build under Mono (also `MONO_GC_DEBUG=verify-before-collections`), the
  `linux-arm` and `linux-arm64` builds under qemu (`platforms`), with a GC stress (forced compacting collections
  between builds, then every object checked).
- CI's "Runtime internals" job runs `runtimes/csharp/tests/Nino.RuntimeTests` on .NET (x64, Arm64, Arm32 under qemu, Windows x64 and
  x86) and Mono (x64, Arm64; the netstandard2.1 builds): give a new path a case there with known contents, and
  its startup flag a row in its `FastPaths`, so a runtime that falls back to the public API fails. Each runtime must
  write .NET x64's bytes; locally, diff the outputs (.github/CONTRIBUTING.md). CI diffs every line that does not start with `#`, so a case
  only one build has (a .NET-only type such as `PriorityQueue` or `Int128`, absent from the net472 build Mono runs)
  prints its name with a leading `# `, and its result still counts toward `ALL OK`: #421's `PriorityQueue` case failed
  the Mono jobs on its first CI run because its line was missing from Mono's output.
