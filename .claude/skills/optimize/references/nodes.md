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
then LuminPack 2.0.0-rc.3 where it was timed. x64 sizes and stack accesses are listings; x64 cycles, where a bullet has
them, are the same machine's under Rosetta, a hint until a runner says so.

Runners on claude/node-walks (run 52902051269: EPYC 9V45 and 9V74, Xeon 8573C and 6975P, Neoverse-N2) took this much of
the time of the branch before it and, in brackets, of the code before #634 (that ratio times the ones of runs
52611345057 and 52632514339; no 8573C): writes of 1,000 `int` pairs of a `ConcurrentDictionary` .74 to .85 (.75 to .89)
and of a `SortedDictionary` .83 to .91 (.82 to .92), of 1,000 strings of a `ConcurrentStack` .70 to .94 (.69 to 1.00)
and of 24 `int` .88 to .95 (.94 to 1.01); 32 `int` of an `ImmutableList` read again .78 to .97 (.84 to .96). Still open:
1,000 `int?` read into a `LinkedList`, .89 to 1.02 (.91 to .97, but 1.03 to 1.05 on the EPYC 9V74).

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
  4,811 to 4,194 and into a `ConcurrentStack` 4,108 to 3,202. Many tuples with strings are the exception (below), and so
  is an object, which goes through a local of the loop's method (`BclCollections.ReadNode`): the address of its place
  would be one more value over the object's own allocations, and a store through an address takes the write barrier that
  first asks whether it is in the heap. A `LinkedList` of polymorphic values on x64: 1.04 of the old time by reference,
  1.02 through the local, level on Arm64 (claude/node-walks).
- Give a raw value to its node as the argument of the node's constructor, loaded by one expression with no call in it
  (`NinoReads.Load`; [jit.md](jit.md), "Write a helper whose result is an argument"), not by reference into the node it
  made. Why: the store is then a constant offset from the node that `new` returned, and nothing is formed before the
  allocation that would have to live over it. Evidence (claude/node-walks), a `LinkedList<int>` read an element on x64:
  24 instructions with the place taken by reference, 22 and 2 stack accesses with the source's address formed before the
  allocation, 20 and none so. Of the time before #634, 1,000 `int` took 1.08 after it, 1.04 by reference and 1.02 so,
  1,000 `Guid` 1.04, 1.00 and .96.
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
- Put the loop that links nodes into a method of its own where the method around it makes a value before it, and count
  what it keeps over its allocations: five on x64 (`BclCollections.ReadRest`: the list, the last node, the source, the
  index, the new node; the length is compared in memory). Why: the JIT gives x64's five saved registers to the values
  defined first, which are the ones the loop does not use. For the same reason fill the next part of a chunk when the
  last element of the one before has its place, not when the next element is asked for: that call then lies where only
  the loop's own values live. Evidence (claude/node-walks): a `LinkedList<int?>` read took 30 x64 instructions and 13
  stack accesses an element before #634, 38 to 40 and 16 after it, 26 and 2 so; 1,000 of them 1.03 of the time and .96.
- Hand the source the loop's index instead of keeping a position in it. Why: a position in a struct the JIT leaves in
  memory is loaded and stored for each element. Evidence: the raw read of a `ConcurrentQueue` took 17 x64 instructions
  and 4 stack accesses an element with it, 12 and 1 without; 100 `int`s 720 and 624 cycles. The source widens it as
  unsigned (`(nint)(uint)i`): x64 then has nothing to extend, where a signed one takes a `movsxd` an element.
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
- Compare a cached immutable value's data before anything of the read is set up, in the collection's own entry, and keep
  the read that builds a new one out of line (`ImmutableReadCache.TryRead`: the same count, enough bytes left, the same
  bytes, one advance). Why: a hit is a few nanoseconds, so what the miss needs (the length's checks, zeroed locals, a
  frame) is a tenth of it. Evidence (claude/node-walks): 32 `int`s of an `ImmutableList` read again 213 to 197
  instructions, .97 of the cycles on Arm64 and .93 on x64.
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
- Gather tuples that hold references in rows of 16 on the stack (`NinoNodes.WriteRows`), up to 64 bytes wide, and
  nothing else: 100 `(int, string)` 1,483 to 1,026, but a generated struct 786 from its node and 913 through rows, a
  string or a class 661 and 768. A tuple's own formatter is shared code called per element; a row goes through the run
  loop once. A row in a `ref struct` takes no write barrier: 1,000 strings 13,993 through a chunk and 11,808 through
  rows. Wider ones lose in the copy what the loop gains (claude/node-walks): 8 to 1,000 pairs of an `int` and a tuple of
  80 bytes took 1.2 to 1.5 times as long through rows in a `SortedDictionary` and 1.8 to 2.0 in a
  `ConcurrentDictionary`, x64 2.2 to 2.9; the tuple alone in a `LinkedList` .65 to .96, x64 1.5 to 1.7.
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
  took 2 stack accesses at each empty bucket too, each load waiting for the bucket before: one `<int, string>` pair in
  its 31 buckets 248 x64 cycles, 99 with the local (claude/node-walks), at the same instruction count.
- Let a walk give the node, not the address of the value in it (`INinoNodeWalk.TryTake(out object node)`, then `Value`
  and `Key` of that node). Why: an address formed before the test for the end is an instruction and a register an
  element, and the key's place is then an addition to the value's; from the node both are constant offsets inside the
  load. Scan the buckets by one byte offset, and take the end from the array in the loop, which both JITs hoist: an
  index needs the array's element address formed at each bucket. Evidence (claude/node-walks), 1,000 `int` pairs of a
  `ConcurrentDictionary`: 22.8 to 14.8 Arm64 instructions a pair, no stack access, 2,663 to 2,276 cycles (2,739 before
  #634), x64 2,763 to 2,321 (2,750).
- Make the empty bucket the condition of a scan over buckets and ask for the end inside it
  (`for (; node == null; at += ...) { if (at == end) return false; ... }`), never a `do` that tests the end first. Why:
  the JIT lays the loop out by the profile, and after tables that were mostly full it moved the `do`'s test of the end
  out of the loop: two taken jumps for each empty bucket, about 28 of the 31 in a small dictionary. Evidence
  (claude/node-walks), over the time before #634: one to eight polymorphic values of a `ConcurrentDictionary` 1.11 to
  1.15 with the `do`, .83 to .88 so (x64 1.02 to 1.04, .72 to .83). Tried and dropped: both tests as one condition
  without a branch, which took `int` pairs on x64 to 1.16 to 1.51.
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
- Write a chain that is stored newest first through a row on the stack, filled from its end, and give the row to the
  run's own write (`NinoNodes.WriteChainReversed`). Why: no node is gone back to, and a reference stored on the stack
  takes no write barrier. How long the row is follows from what it costs before it holds anything:
  - A row that can hold references is zeroed first, so those are short, one in each frame of a recursion (how many:
    "Keep only as many rows" below): 32 elements of up to 32 bytes, 16 of up to 96, and wider ones are gathered.
    Evidence (claude/node-walks), over the time before #634, which gathered them: 17 to 129 `(int, string)` .51 to .76
    in rows of 32, .67 to .85 in rows of 16 (x64 .42 to .71, .64 to .90); one struct of 80 bytes 1.87 in a row of 32,
    1.21 in one of 16, but 8 to 129 of them .64 to .82 so; one of 128 bytes 1.62 in a row of 16, .91 gathered.
  - Values without references, up to 16 bytes wide, go in one row of 2 KB, which nothing zeroes: in rows of 32 each
    row's frame and call of the kernel took 60 to 75 cycles, and stacks of 100 to 200 `DateTimeOffset` 1.03 to 1.12 of
    a gather's time on x64; in the one row .96 to 1.03, and stacks of 24 to 64 .67 to .91.
- Fill a chunk of elements with references from a chain by rows on the stack, each copied into the chunk whole
  (`ChainValues.Fill`, 64 elements a row). Why: a store of a reference into an array is a call of the write barrier,
  about 21 instructions; a copy of many has one barrier for all, about 2 each. Evidence (claude/node-walks), over the
  time before #634, one reference at a time and so: 1,000 strings of a `ConcurrentStack` .97 and .81, 4,000 1.00 and
  .92 (x64 .96 and .68, .99 and .78), 1,000 `(int, string)` .97 and .86 (.97 and .74). A row of 128 gains nothing
  over 64.
- Count a chain first only where its elements have a fixed size, and only 32 of them where they are narrow: the walk
  that then fills their reservation from its end runs beside the count, and nothing is copied. Follow a longer one once,
  into the row, and reserve once, at its end. Why: where lengths change, the end of a count is mispredicted, so all of
  the second walk comes after it. Evidence (claude/node-walks), over the two walks before #634: 24 `int` .95, x64 .92,
  in 1.14 and 1.05 through a row; stacks of 24 to 72 `int` in turn .71, x64 .82, of 50 to 150 .59 and .62. A length that
  never changes hides it: 33 `int` still take 1.08 and 1.33, 64 .91 and 1.02.
- Count a chain of values wider than 16 bytes to its end, however long it is. Why: each copy of a wide value takes
  longer than following its node a second time. Evidence (claude/node-walks), over the same two walks: 33 values of 40
  to 96 bytes 1.6 to 2.0 of the time through the gather's chunk, .93 to 1.01 counted; 33 of 24 and 32 bytes 1.24 to
  1.59 through the row, .88 to .94 counted. A `Guid` keeps the row, since lengths change where it is used: stacks of 50
  to 150 in turn .65, x64 .73, counted up to 128 of them .90 and .92, though 33 of one length take 1.31 and 1.71.
- Time a walk over collections of changing lengths too, not of one length only. Why: the branch predictor learns where
  one length ends, and a second walk then starts while the first still runs. Evidence: counting up to 128 nodes looked
  best at each length alone (33 to 80 `int` .93 to .99 of the time before #634) and took 1.34 times a gather's time over
  lengths around 100 and 128 in turn.
- Name a node's field through its mirror class, or add an offset that is a constant when the method is imported, and
  give the place inside a reservation to the store as an argument of its own. Why: the JIT leaves a null check to a load
  only then (else a `cmp [node], reg` a node), and an address formed in a statement of its own is an instruction.
  Evidence: 24 `int` of a `ConcurrentStack` 303 to 287 Arm64 instructions, x64 384 to 373, by the second alone.
- Write a slot in place, its value a few bytes ahead of its flag, and settle the bytes in one pass after
  (`NinoGather.Lead`, `Settle`): 100 `int?` of an `ImmutableList` 474 from a chunk, 332 so.

## Trees

- Write a tree whose elements have a fixed size by one recursion into one reservation, at any size: the leaves with
  their parent, the offsets JIT-time constants, everything rare out of line. Evidence, 100 `int`s or `int` pairs:
  `SortedSet` 252 (320), `SortedDictionary` 222 (427), `ImmutableList` 284 (498), `ImmutableHashSet` 402 to 353 (611),
  `ImmutableDictionary` 359 to 351 (672), `ImmutableSortedDictionary` 327 to 306 (734); the first three were level with
  the two packed writers and the chunk walk this one replaced. Loops with a stack of their own instead of the recursion
  won from about 200 elements on (.82 to .89 of the time) and lost up to 8 (1.2 to 1.6): their slots must be cleared.
- Write a node whose children are both leaves as one piece, three elements behind one bound check
  (`NinoTreeWalk.WriteLeaves`): three quarters of a full tree's nodes lie in such threes. Why: a right leaf took a
  round of the loop with checks of its own. Tell a leaf by one comparison, its left child with its right one: a node
  has no child twice, so equal ones are the empty node, which then needs no register (held for the comparison, it cost
  the small immutable trees more than the threes gave). Look at the hash buckets of all three before the first store:
  a call that may come between two stores keeps everything after it in saved registers. Evidence
  (claude/node-walks), 1,000 `int` pairs of a `SortedDictionary` 2,192 to 1,745 cycles, x64 3,304 to 2,175; `int`s of
  an `ImmutableHashSet` .59 to .80 of the time from 1 to 1,000 elements, x64 .61 to .88.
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
  (`NinoFixedItem.Write<T, TFormatter>(node, offset, ...)`). Why: a `ref` to the key formed first and passed on costs a
  `lea` each (x64, the whole recursion of an `ImmutableSortedDictionary<int, int>` 149 to 131 instructions, of an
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
- **Keep only as many rows of a chain on the stack as pay for it, and the elements in them, not their nodes.** Why: once
  a chain no longer fits the L1 cache, going back to each node is a miss a node, and copying what was saved into a
  rented array and clearing it costs more than a gather. Evidence: strings of a `ConcurrentStack` against the gather
  (local M4): with 512 nodes on the stack and rented arrays after them 1.16 for 1,000 and 1.40 for 4,000 (1.30 for 1,000
  on Neoverse-N2, run 52549312082); with 128 references on the stack and a gather for the rest 1.00 and 0.99, 4 to 100
  still 0.68 to 0.95, and .81 and .92 once rows fill the gather's chunks too (Writes, "Fill a chunk"). Time a chain at
  1,000 and 4,000 elements as well as at 4 and 100: the loss only shows there.
- **Copy an item of eight bytes as one `long`**, not as its struct (`NinoFixedItem.Write`). Why: the JIT takes a struct of
  two fields apart, a load and a store for each. Evidence: the `int` pairs of a `SortedDictionary` took 1.06 to 1.14 of
  the time on three EPYCs and 1.01 on Neoverse-N2 (run 52549312082), where a load of two registers hides it.
- **Count what a loop that stores references keeps, its length and `this` included: x64 has five registers over the
  store's write barrier.** Take the next node after the store, step one index instead of an index and a place, and make
  a length that never changes a constant. Compute a constant of a generic class from `Unsafe.SizeOf<T>()` in an inlined
  property, never in a `static readonly` field: code shared over references looks the field up and keeps it in a
  register (`NinoGather<T>.Length`). Evidence: the fill of a string chunk from a chain, x64 Tier1 listing: five stack
  accesses an element with six values live, three with the place gone, none with the length a constant; 1,000 strings of
  a `ConcurrentStack` had been 1.04 to 1.09 of the time on four CPUs (run 52611345057), 1.01 after on an M4. (That loop
  now fills only what is left of a chunk after its rows.)
