# Collections of nodes and slots

Part of the `optimize` skill: how Nino.Core and Nino.Immutable read and write the collections that keep each element in
a node or a slot of its own. That is linked lists, chains (`ConcurrentStack`, `ImmutableStack`, `ImmutableQueue`), trees
(`SortedSet`, `SortedDictionary`, the immutable lists, sets and dictionaries), the segments of a `ConcurrentQueue` and
the queues of a `ConcurrentBag`, and the buckets of a `ConcurrentDictionary`. One piece each: `NinoNodes` writes them
all over a walk that says only where the next element lies, `NinoTreeWalk` describes the trees, `NinoNodes.Chains.cs`
reads and writes the chains, `NinoReads` is the source every element-by-element read pulls from. How a collection's
fields are found and proven is `runtime-internals`; runs of entries and hash tables are
[jit-collections.md](jit-collections.md).

Numbers are local Arm64 cycles (Apple M4, .NET 11, claude/lead-hashes) unless a bullet says otherwise, before and after,
then LuminPack 2.0.0-rc.3 where it was timed. x64 sizes and stack accesses are listings; x64 timings are owed.

## Reads

- Read into the collection's own storage, whatever the element, never into a rented array that a constructor then
  copies. Why: the array costs a second copy, a clear, and two more write barriers per reference. Evidence, 100 strings:
  `ConcurrentQueue` 4,599 to 2,693 (4,801), `ConcurrentBag` 4,216 to 2,254 (4,817), `ConcurrentStack` 3,731 to 3,122
  (4,060), `ImmutableStack` 3,696 to 3,135 (4,121), `ImmutableQueue` 3,749 to 3,183 (4,122). A chain node Nino makes is
  its own class of the same layout (`NinoChainNode<T>`), given the runtime's type before it is published
  (`ObjectTypes.Retype`) and proven at startup by reading it back through the public API.
- Read each part of a pair straight into its final place, not a pair that is then split. Why: a pair on the stack takes
  a checked write barrier, a load and a second barrier for each reference, and store-to-load forwarding for each value.
  Evidence: `SortedList` of 100 with `int` keys, string values 3,163 to 2,270 (2,970), `(int, int?)` values 2,523 to 689
  (1,859), `(int, string)` 6,214 to 3,157 (4,096); `ConcurrentDictionary`, each pair into the node that keeps it, 100
  strings 6,545 to 4,721 (10,234), 1,000 `(int, string)` 95,454 to 59,240 (134,402).
- Read a value of several parts straight into its node too (`LinkedListNode<T>.ValueRef`, .NET 8 and later): 100
  `(int, int?)` 3,304 to 2,799, small classes 4,337 to 3,283 (3,271), a generated struct of an `int` and a `string`
  4,811 to 4,194 and into a `ConcurrentStack` 4,108 to 3,202. Many tuples with strings are the exception (below).
- Check the length of a run of fixed-size elements once, then read each at `index * size` without the reader
  (`NinoReads`, `NinoPairReads`). Why: a reader alive over the loop holds registers across the formatter's cold call
  and pushes the loop's own values into the stack. Evidence: 100 pairs of `int` and `DateTimeOffset` into a
  `SortedList` 677 cycles with a check for each half (x64 253 instructions, 27 stack accesses), 652 with one a pair,
  541 with one for all (x64 234 and 13), 633 on the base; values of a `ConcurrentDictionary` 6 to 8 % on top,
  `DateTimeOffset` into stacks and queues 6 to 7 %, 1,000 `int`s into an `ImmutableStack` or `ImmutableQueue` 8 to 9 %
  (12,046 and 12,137; LuminPack 12,094 and 12,368).
- Keep the loop over the elements in the collection and let it pull each one from the source
  (`NinoReads<T, TFormatter>`); never put the collection behind a target type parameter of a shared loop where that
  target is generic over the element. Why: in code shared over a class the target's `Add` is a call through an
  instantiating stub. Evidence: 100 strings into a `LinkedList` 5,220 through such a target, 3,872 with the loop in the
  collection; a `ConcurrentDictionary` of 100 small classes 7,373 and 5,772.
- Keep nothing alive in a loop that links nodes over a call or an allocation, not even over a call few elements make.
  Why: the JIT gives a value that lives across any call a saved register or a place in the stack, and on x64 the few
  saved ones are taken. So allocate the node before its item is loaded, store the item into it first, and let the rare
  search of a bucket's chain take the key and the hash from the node; inline the constructor of the struct that holds
  the table's fields, or the loop loads them from the stack; and find the head's address again from the array for the
  store, since an address in a local takes the write barrier that first checks whether it is in the heap. Evidence: a
  `ConcurrentDictionary<int, int>` of 1,000 took 52 Arm64 instructions a pair, 38 so, and its loop on x64 132
  instructions and 24 stack accesses, 104 and 17 so; cycles against the base 1.04 and 0.98, with polymorphic values
  1.00 and 0.94, with small classes 0.65 and 0.59.
- Hand the source the loop's index instead of keeping a position in it. Why: a position in a struct the JIT leaves in
  memory is loaded and stored for each element. Evidence: the raw read of a `ConcurrentQueue` took 17 x64 instructions
  and 4 stack accesses an element with it, 12 and 1 without; 100 `int`s 720 and 624 cycles.
- Expect a read whose loop has a method of its own to cost a few raw values a fixed 50 to 70 instructions, where the
  read before it was small enough for the profile to inline into the caller. Evidence: `ImmutableStack<long>` of 4 57
  cycles and 312 instructions before, 64 and 386 with `NinoReads`; without a profile (`DOTNET_TieredPGO=0`) 64 both,
  376 and 388 instructions; level from 100 on. Copying the reader's position alone instead of the whole reader changed
  nothing, and without `NoInlining` on the read 4 of those cycles went for `long` and none for `Guid?` (neither
  landed).
- Leave slots (`T?` as flag and value) in a chunk that the slot kernels fill: 100 `Guid?` into a `LinkedList` 2,280
  so, 3,020 one at a time; 1,000 `int?` into a `Collection<T>` 4,552 ns against 10,486. Never read a slot with the
  formatter's `Deserialize`: that is the single value's form, a flag without the slot's padding, so other bytes. A
  reference that passes through a chunk costs a write barrier and a clear more, so what holds references goes to its
  place at once, but for the tuples of the next bullet. Give the source no `Span` over the chunk: 6 instructions fewer
  an element (100 `Guid?` into a `ConcurrentStack` 1,640 to 1,530), but a struct with a span in it is built through a
  temporary, so 4 elements took 1 to 10 % more and a `LinkedList` 5 % (dropped).
- Read pairs and tuples with strings through a chunk from 32 elements on, one at a time below
  (`NinoReads.ManyStrings`). Why: their `Deserialize` is shared code called for each, its position in the reader in
  memory, and its branches on the strings lie between the nodes made here, where the predictor learns them worse; the
  run loop has the position in a register and makes no node. A generated struct has one cursor over all its members
  and is faster one at a time (above). Evidence, `(int, string)` into a `ConcurrentStack`, other data each time, one
  at a time and through a chunk: 32 elements 1,713 and 1,514 cycles (base 1,540), 100 5,517 and 4,899 (4,844), 4 a
  quarter to 40 % slower through the chunk; at 16 one at a time was level with the base, which gathered them (854 and
  844). Calling the run loop for one element at a time took 35 instructions an element more than `Deserialize`
  (dropped). Judge it with other data each time (`benchmark`, the rule on payloads): on one payload read again and
  again `(string, string)` looked 7 to 12 % faster one at a time, on many in turn it was 2 to 9 % slower.
- Read values whose size depends on their data (`(int, int?)`) one at a time, though nulls at random then cost more.
  Why: a mispredicted null refills a loop that also allocates and links, about 19 cycles, against 8 in one that only
  decodes. Evidence, a `ConcurrentStack` against the base, one at a time and through a chunk: 1,000 with a third
  missing at random 1.09 and .99, none missing .87 and 1.02, 4 elements .67 and .91 (an `ImmutableQueue` .92 and
  1.16). Time such values with nulls at random, many payloads in turn, and with none.
- Clear the slots of a collection that was there before reading into them in place, unless the read overwrites each
  whole (`NinoCollectionViews.ReadInto`, `SortedList`'s `Room`, `PriorityQueueHeap.Adopt`). Why: `Clear` of a collection
  leaves values without references where they were, and reaches only up to the count, past which the objects of a read
  that was rejected half way lie. The next read would continue in both, and a member its data does not hold would keep
  what the rejected data gave it. Where the collection's own `Clear` reaches every value it held
  (`ReadOnlyCollectionBuilder`), clear after the rejected read instead, for every element type: "holds no references"
  says what the collector needs, not what a version-tolerant read leaves alone. Evidence:
  `RefReuseTests.ARejectedReadLeavesNothingToTheNextOne` failed for `Stack` and `Queue`, which had it from the start,
  for `SortedList` once its read filled the list's own arrays, and for the builder of structs without references. A
  collection the read itself made needs no clear.
- Do not stage the fallback read of a growing collection to keep it empty after a rejected read. A `PriorityQueue` of
  large structs staged in an array took 8.4 MB for 262 KB of data, over the amplification limit
  (`UntrustedInputTests.LargeElementsAllocateInProportionToTheData`). Add as you read, and clear in a `finally` with a
  flag.

## Writes

- Write each element from its node or slot, not from a chunk it was gathered into. Why: gathering loads and stores every
  element once more, and a reference takes a write barrier into the chunk and a clear of it. Evidence: 100 small classes
  of a `LinkedList` 1,057 to 413 (466), 100 strings of a `SortedSet` 1,559 to 927 (1,408), of an `ImmutableDictionary`
  2,397 to 1,441 (2,272), 100 `long`s of an `ImmutableDictionary` 666 to 484, 100 `int?` of a `ConcurrentQueue` 1,180 to
  282 (1,256).
- Gather tuples that hold references in rows of 16 on the stack (`NinoNodes.WriteRows`), and nothing else: 100
  `(int, string)` 1,483 to 1,026, but a generated struct 786 from its node and 913 through rows, a string or a class 661
  and 768. A tuple's own formatter is shared code called per element; a row goes through the run loop once. A row in a
  `ref struct` takes no write barrier: 1,000 strings 13,993 through a chunk and 11,808 through rows.
- Copy the writer into a local for the loop only where the elements hold no references: 100 `(int, int?)` 499 to 425
  with the copy, 4 small classes 39 to 55. Take the writer's cursor for strings (100 of a `LinkedList` 709 to 656), not
  for classes (423 to 491).
- Keep a chain's link offset a JIT-time constant (a struct type parameter, `ValueLink<T>`, `ReferenceLink`), never a
  field of the walk: 100 `int`s of an `ImmutableQueue` 473 with the offset in a register, 286 so.
- Write a doubly linked ring of fixed-size values from both ends at once (`LinkedList`). Why: each of the two walks
  waits only for its own load of the next node. Evidence: 100 `int`s 283 to 160 (297), 1,000 with their nodes in random
  order 3,168 to 1,636 (3,224); x64 16 instructions for two nodes against 8 for one, no stack access in either loop. The
  walks must meet and the version must hold, or the list changed during the write.
- Keep what a walk has alive over the loop of a write down to three values, whatever the collection. Why: the call that
  makes room in the middle of the loop leaves x64 five registers ([jit.md](jit.md), "Count the values live across the
  calls"), and the write's place and the walk's own fill them. So fold the offsets, the key's too, through a link type;
  keep an index and read the array's length instead of two addresses; step a local and store it once an element, never
  the field. Evidence: `ConcurrentDictionary<int, int>` took 26 x64 instructions and 5 stack accesses a pair with two
  addresses and the key's offset in a field, 17 and none without (6 more for a new bucket); stepping the field instead
  took 2 stack accesses at each empty bucket too. The key read from a second node reference brought 2 a pair back.
- Put no method of ours between a collection's own write and the out-of-line loop that writes it: what picks the loop
  is inlined. Why: a second frame saves its registers and copies the walk again, 30 to 40 instructions whatever the
  count. Evidence (local Arm64): a `LinkedList` of a few polymorphic values 71 cycles with the generated loop called
  from `WriteEach`, 64 with it called from `NinoNodes.Write` (63 before the walks); an `ObservableCollection` of 32
  strings 166 and 161 (160).
- Give an index that lives over a loop the native size (`nint`). Why: the JIT keeps a walk's field and the local it is
  stepped in as two variables, so the index passes two register moves an element, which Apple's CPUs eliminate only at
  64 bits, and x64 extends its sign for each address. Evidence: 1,000 pairs of a `ConcurrentDictionary` 3,150 to 2,650
  cycles, with the same instructions.
- Read a published node with a plain load, once, into a local; no `Volatile.Read`. Why: .NET orders what is read through
  a reference after the load of that reference, and the acquire takes an address of its own. Evidence: a
  `ConcurrentDictionary` of 4 strings 105 to 93 cycles, of 4 `int`s 71 to 69.
- Write a chain that is stored newest first without copying structs: save the references of classes and strings, the
  nodes of structs with references (why, and how many: "Keep a node's reference" below). Both put 32 into each frame
  of a recursion, and the deepest frame writes them all in one loop (`NinoNodes.WriteChainReversed`); up to 128 stay
  on the stack, the rest is gathered. Values without references are counted and written from the last place up to 32,
  and gathered from the end of their chunk beyond.
- Write a slot in place, its value a few bytes ahead of its flag, and settle the bytes in one pass after
  (`NinoGather.Lead`, `Settle`): 100 `int?` of an `ImmutableList` 474 from a chunk, 332 so.

## Trees

- Write a tree whose elements have a fixed size by one recursion into one reservation, at any size: a leaf and its
  parent with one bound check, the offsets JIT-time constants, everything rare out of line. Evidence, 100 `int`s or
  `int` pairs: `SortedSet` 252 (320), `SortedDictionary` 222 (427), `ImmutableList` 284 (498), `ImmutableHashSet` 402 to
  353 (611), `ImmutableDictionary` 359 to 351 (672), `ImmutableSortedDictionary` 327 to 306 (734); the first three were
  level with the two packed writers and the chunk walk this one replaced. Loops with a stack of their own instead of the
  recursion won from about 200 elements on (.82 to .89 of the time) and lost up to 8 (1.2 to 1.6): their slots must be
  cleared.
- Read the offsets as a `static readonly` field each in the recursion, not as one struct (100 `int` pairs of a
  `SortedDictionary` 238 to 222), and in code shared over a class as one struct with one lookup
  (`NinoTreeFields<TNodes, TMore>.Value`).
- Keep the walk of a hash bucket's further elements out of line: inlined, 100 `int`s of an `ImmutableHashSet` took 731
  cycles, 351 so. Few hashes collide.
- Keep only the ancestors the walk went left from, in a row on the stack, for elements of any size, and the ones deeper
  than 16 in an array. 100 strings of a `SortedSet` 1,559 to 927 (1,408), of an `ImmutableSortedDictionary` 2,378 to
  1,338 (2,356).
- Split a pair in its node into key and value where it holds references or where the cursor takes both, and write it
  whole otherwise: 100 `(int, int?)` values of a `SortedDictionary` 895 whole, 1,208 split.
- Load an item of up to 8 bytes in one expression with its address, and hand it to its write by value
  (`NinoFixedItem.Write(node, offset, ...)`). Why: a `ref` to the key formed first and passed on costs a `lea` each
  (x64, the whole recursion of an `ImmutableSortedDictionary<int, int>` 149 to 131 instructions, of an
  `ImmutableSortedSet<int>` 125 to 119). An `in` of a local instead kept that local on the stack in the Arm64 code (34
  stack accesses against 10, a tree's write 3,011 to 3,581 cycles) and not in the x64 code: list the target the
  benchmark runs on too, not only x64's.
- Build every balanced tree with one builder that makes up to three nodes in their parent's body (0.92 of the time
  against a call per leaf), and describe the node by a struct that names no class. Why: a class as a type argument of
  the policy struct, even one never used, makes it shared code, over `int` too: the hash trees read in 1.15 to 1.41 of
  the base's time until it was gone. Evidence, reads against the base: a hash set of 1,000 random `int`s .32 of the
  cycles, of 100 .65, a hash dictionary .33 and .80, the sorted ones .82 to .91 (128 payloads in turn).

## Where the time cannot go lower

- A list or a stack of raw values is one allocation per node: 1,000 `int`s of a `LinkedList` read in about 20,500
  cycles, LuminPack 20,400. The four write barriers of a `LinkedListNode` are in both.
- A `PriorityQueue` reads straight into its heap; what LuminPack saves on classes (2,140 against 2,494 for 100) is the
  check that the data is in heap order, which hostile data needs.
- **Keep a node's reference, not the node, for a walk back, and only as many on the stack as pay for it.** Why: once a
  chain no longer fits the L1 cache, reading each node a second time is a miss a node, and copying what was saved into a
  rented array and clearing it costs more than a gather. Evidence: strings of a `ConcurrentStack` against the gather
  (local M4): with 512 nodes on the stack and rented arrays after them 1.16 for 1,000 and 1.40 for 4,000 (1.30 for 1,000
  on Neoverse-N2, run 52549312082); with 128 references on the stack and a gather for the rest 1.00 and 0.99, 4 to 100
  still 0.68 to 0.95. Time a chain at 1,000 and 4,000 elements as well as at 4 and 100: the loss only shows there.
- **Copy an item of eight bytes as one `long`**, not as its struct (`NinoFixedItem.Write`). Why: the JIT takes a struct of
  two fields apart, a load and a store for each. Evidence: the `int` pairs of a `SortedDictionary` took 1.06 to 1.14 of
  the time on three EPYCs and 1.01 on Neoverse-N2 (run 52549312082), where a load of two registers hides it.
- **Count what a loop that stores references keeps, its length and `this` included: x64 has five registers over the
  store's write barrier.** Take the next node after the store, step one index instead of an index and a place, and make
  a length that never changes a constant. Compute a constant of a generic class from `Unsafe.SizeOf<T>()` in an inlined
  property, never in a `static readonly` field: code shared over references looks the field up and keeps it in a
  register (`NinoGather<T>.Length`). Evidence: the fill of a string chunk from a chain, x64 Tier1 listing: five stack
  accesses an element with six values live, three with the place gone, none with the length a constant; 1,000 strings of
  a `ConcurrentStack` had been 1.04 to 1.09 of the time on four CPUs (run 52611345057), 1.01 after on an M4.
