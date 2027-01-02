---
name: storage-layer
description: "How Nino.Core reads and writes every collection through one layer - the kind of an element decided once, a collection described as a run, entries, nodes or segments, one loop per kind and direction, whole tables, trees and node chains built in bulk - and the steps to add a collection, an element kind, a composite or a kernel without a loop of its own. Use when adding or changing a collection or its formatter, when a collection is read or written element by element, when a type is about to get a loop or a path of its own, or when two loops do one job. Triggers: storage layer, collection, collections, NinoRuns, NinoKind, NinoItems, NinoEntries, NinoGather, NinoFill, element kind, run loop, element by element, bulk, 统一底层, 集合, 字典, 哈希表, 树结构, 链表, 批量, 逐个添加, 建表, 专用循环, 单独写."
metadata:
  internal: true
  triggers: "重复的循环, 合并循环, 统一循环, 共用循环, 短列表, NinoGathered, NinoTreeWalk, HashTables, BclCollections, INinoGatherSource, INinoTreeNodes, per type loop, 统一去重, 统一化, 每个类型, 单独写一个循环, 数组拷贝, 快速建表, 多套逻辑, 两条路径, 自定义集合, 用户自己的集合, 队列, 不连续"
---

# The storage layer

Every collection is read and written by the same few loops. A collection says where its elements are; the element's
kind picks the kernel; the loops live in one place. Dozens of loops, each with its own checks, fast paths and bugs,
became these (#345 to #355), and each new collection or type is a chance to grow another one.

This skill is the way in: which piece a change belongs to, and in what order to do it. The measured rules behind each
piece, with their numbers and what lost, are in `optimize` ("One storage layer for every collection" and
[jit-collections.md](../optimize/references/jit-collections.md)); paths through a runtime's own fields are
`runtime-internals`'; the standard is `audit-code`'s ("One logic", "Do in bulk").

## Three questions, each answered in one place

| Question | Answered by | Never by |
|---|---|---|
| What kind of element is it? | `NinoKind<TFormatter>` and `NinoKind<T, TFormatter>`: raw, slot (`T?`), block, string, flat class, polymorphic base, or value by value | a `typeof`, `unmanaged` or formatter test in a collection |
| Where are the elements? | the collection's formatter, as one of the storage shapes below | a loop in the formatter |
| How is a run of them moved? | the kernels behind `NinoRuns.Write` and `NinoRuns.Read` | a second entry beside them |

## Storage shapes

| Shape | Collections | Write | Read |
|---|---|---|---|
| Dense run | arrays, `List<T>`, spans, `Memory<T>`, `ImmutableArray<T>`, `SortedList`'s two arrays | `NinoRuns.Write` | `NinoRuns.Read` into the final storage |
| Ring | `Queue<T>` | one run of two segments | a dense run from 0 |
| Entries with a stride | `HashSet<T>`, `Dictionary<K, V>`, `OrderedDictionary`, a `PriorityQueue`'s heap | a run over the entry, its hash and link skipped | `NinoEntries`: fill every entry, then link them in one pass under `NinoFill` |
| Nodes and trees | `LinkedList<T>`, `SortedSet<T>`, `SortedDictionary`, the concurrent and immutable collections | walked into a chunk by the gather (`NinoGather`, `NinoGathered`; trees through `NinoTreeWalk`), each chunk a dense run | the nodes linked, or the tree built, whole, from the elements read |
| Segments | `ReadOnlySequence<T>` | a dense run each | |
| Only a public API | user collections, comparers with user code, a layout the startup check did not prove | its struct enumerator, through the gather | a chunk at a time into its own bulk member, else `Add` |

## Adding or changing something

1. **A collection**: write only what is its own: reaching the storage, its count, null, fresh or reused, publishing the
   result, and building its structure in one go. Pick the shape above; a shape none covers is a change to this layer,
   not a loop in the formatter. A path through its fields has a startup check and the public API as fallback.
2. **An element type**: give its formatter the traits of an existing kind (its size, its block map, its items). Every
   collection then moves it, with nothing to do per collection. A new kind needs a kernel no existing one can be, and
   takes its place in `NinoRuns`' order (`optimize`, "Keep `NinoRuns`' kernel order").
3. **A composite** (a pair, a tuple, a generic struct, a class of plain members): compose it from its items at their
   offsets (`NinoItems`, `NinoItemAt`, `NinoBlocks.ItemSize`). No loop per arity, and none for a pair.
4. **A kernel**: one loop form (whole groups from the first value, one more that ends with the run, an aligned pass only
   where a long run gains), with the platform's part as a small transform inside it. The scalar or portable form stays
   beside it as the fallback.
5. **A type Nino can describe but not move yet**: refuse it with a message; never write part of it.

Before writing any of it, search for the loop that already does the job; there usually is one.

## In bulk, and what that must keep

- One length check and one reservation for a run; storage at its final size once the data bounds it; one publication;
  one change notification for a batch (`ObservableCollection`).
- A table is filled from its first entry, at any count, then linked. Keep what `Add` would have checked: repeated and
  null keys, `MaxHashCollisions`, the seeded comparer of `Untrusted` reads.
- A read that fails leaves nothing half made in reach: fresh storage is published only when it is complete, and a
  reachable table is emptied in a `finally` (`NinoFill`), never in a `catch` that rethrows (`audit-security`).
- End a run by its count, never by an address past its last element: an address inside the next object moves without the
  run when the collector compacts (#610, `audit-core`).
- Step by the run's stride, not by the size of the element: a set's entries are wider than its values (#606).
- Where an item may leave its loop to the formatter (a subtype; null over the object an element holds), pass the loop
  what reads on from there (`INinoRunRest`), and compare such a run with its elements read one by one, over new and over
  existing ones. Evidence: `(int, SealedClass)[]` and `KeyValuePair<int, SealedClass>[]` read over their elements took
  the loop of two items without one and threw at a null from four elements on
  (`CompositionTests.CompositesInRunsDoWhatEachDoesAlone`; never released).
- Ask a formatter for the capability the call needs (`HasKeyedRunLoop` for a run with keys), never for a trait that
  most formatters with it share. Evidence: the shifted pair loop took a run loop that dispatches for one that writes
  keys; a flat class that is not sealed and has no known subtype has the first only, so eight `(OpenFlat, int)` were
  written without the `int`s (the same test; `NinoKind.WordKeyRuns`, never released).
- Leave one element at a time only where bulk changes the result or a user's code runs in between, and say so in a
  comment. Example: a `PriorityQueue` whose data is not a heap keeps an `Enqueue` per pair, since a heapify would order
  equal priorities differently (#604).
- Gather into a chunk only where the elements are not already in a row and cannot be built where they belong. Staging
  every run before it is stored cost 12 % on polymorphic values (#604).

## When the shared path is slower

Compare the listings of the two forms on each architecture, find what keeps the state out of registers or adds a call
per element, and fix it in the shared path; the old one goes. The usual causes, in the order to look: the reader's or
writer's position loaded and stored through the caller's, or through the stack because the loop keeps more than x64's
five registers across a call; a call per list where the lists are short; a call per element in code shared over classes;
a budget spent by an inlined dispatch; a method past 512 locals; a trait read from a class that was not initialized yet
(`optimize`, [jit.md](../optimize/references/jit.md)). Two trials are kept written down even when they lose.

## Proof

- `RunTests` (every collection with every kind of run), `ElementKindTests`, `StorageMatrixTests`, `CompositionTests`,
  `GatherTests` and the `FastPaths` folder in `runtimes/csharp/tests/Nino.UnitTests/Collections`: at 0, 1, a few and many
  elements, new and refilled, valid and cut short. `runtimes/csharp/tests/Nino.RuntimeTests` has a `FastPaths` row for
  each layout check.
- The same bytes with hardware intrinsics off and in the netstandard2.1 build (`verify`), and a fuzz run for a read path.
- `asm.py compare` for the cases that reach the changed loop, then an A/B on runners (`benchmark`). A shared loop is
  judged on every kind of element that takes it, not on the one that prompted the change, and on short runs as well:
  many lists of one or two values (`LockstepFrames`, `StateSnapshot`) show what 1,000 values in one list hide.
- Count the loops: a change that unifies ends with fewer of them, and the report names those that went.
- The Go, Rust and TypeScript runtimes follow the same two rules in their own terms (one block path for raw elements,
  tables sized and filled for a run): `optimize-runtimes`, references/blocks.md and sets-and-keys.md.
