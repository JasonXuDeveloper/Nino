# The JIT: inlining budget, registers, folding

Part of the `optimize` skill. The rules about what RyuJIT inlines, keeps in registers and folds, each with the
evidence that set it. Read it before changing a read or write path of Nino.Core, Nino.Immutable or the emitted code,
and when `asm.py compare` lists methods the change did not touch.

The general rules are here. The experiment logs behind them, one bullet per measured change with its numbers, are
split by the code they touch; read the one for the code you change:

- [jit-io.md](jit-io.md): `Reader` and `Writer` helpers, `NinoArrayBufferWriter` and its short copies, streams,
  `ReadOnlySequence` input and output (the multi-segment copy, `WriteSegments`, split headers).
- [jit-arrays.md](jit-arrays.md): raw arrays, `ArraySegment<T>`, `Memory<T>`, multidimensional arrays, and writing
  them straight into a caller's `IBufferWriter<byte>`.
- [jit-formatters.md](jit-formatters.md): `BitArray`, `BigInteger`, `StringBuilder`, the seeded string hash, single
  tuples and pairs and runs of `Tuple` objects, caches.
- [jit-collections.md](jit-collections.md): dictionaries, hash sets, queues, stacks, `SortedList`, `PriorityQueue`,
  lookups, the shared enumerable loop and the dictionary refill.
- [nodes.md](nodes.md): linked lists, chains, trees and the concurrent collections, read and written in their nodes and
  slots.

Most of those experiments were timed only on a local Apple M4 (Arm64); a bullet says "Arm64 only; x64 unmeasured"
where that is so, and its x64 sizes are listings, not throughput.

## Inlining budget

- **Read the JIT's reason before fixing a helper that stayed a call**: `asm.py dump --inline` (and `compare
  --inline`) writes, per root, every inline the JIT gave up with its own reason, from the release runtime's
  `MethodJitInliningFailed` events (`runtimes/csharp/benchmarks/README.md`, "What a change did to the code"); with
  `DOTNET_TieredCompilation=0` the FullOpts ones. Why: "the budget ran out" in a listing is often the local limit, and
  the fixes differ; a fix for the wrong reason changes nothing. The reasons that matter:

  | reason | limit | fix |
  |---|---|---|
  | `inline exceeds budget` | the root's time budget, about `(60 + 3 × root IL bytes) × 10`, spent by each inlinee's estimate from its IL size (dead branches included) | move work out of line, or start a new root (a `NoInlining` entry with a local cursor); take IL out of inlinees |
  | `too many locals` | the root's local count, inlinee temporaries included (`MAX_LV_NUM_COUNT_FOR_INLINING`, 512 in the JIT sources, unverified) | fewer temporaries per inlinee (struct arguments, `ref` locals), or split the root; a larger root or smaller IL does not help; a branch the importer cannot fold (a test inside a `bool` helper such as `NinoCursor.Own`) imports both arms' inlines and spends their locals: test `typeof` in the method itself |
  | `too deep` | inline depth | flatten forwarders (`default(F).X` → `X`), use an intrinsic instead of a property around one |
  | `too many il bytes` | a callee without `AggressiveInlining` over the size limit | BCL: fine. A throw helper must stay below the limit, its text built in a method of its own: above it the JIT does not read the body, no longer knows that the call never returns (what `NinoThrow.Cold` is for), and every caller keeps its values across the call. Measured on .NET 8, 10 and 11: a helper of 124 IL bytes is known not to return (`brk` after the call in an Arm64 listing), one of 137 is not, and its caller, one checked array read, saved three registers before the read |
  | `unprofitable inline` | the heuristic said no, and says it to more callees the more locals the root has (below) | a small Nino helper lacks `AggressiveInlining`, or sits in a branch not folded at import (costs a candidate, not budget); a BCL or user method in a hot loop: give the loop a root of its own |

  `DOTNET_JitInlineBudget` is a debug-JIT knob: the release JIT ignores it (20, 400 and the default gave identical
  listings), so the only knobs are the IL's shape. Evidence (#434, .NET 11, x64, local listings): Nino roots over the
  suite gave up, at Tier1, `too many locals` 44 times (distinct root and inlinee), `inline exceeds budget` 18 and `too
  deep` 25; at FullOpts 64, 0 and 24 (`too many basic blocks` 19). A deep tree of `AggressiveInlining` helpers
  stopped at `too many locals`, and padding the root with folded dead IL to raise its budget inlined nothing more.
  Give a keyed body one copy of each member's read, reached in order and out of order (`BodyEmitter.Keyed`: a key that
  is not the next one is looked up once and jumps to that member's read, and the reads go on in order from there). A
  loop of its own for data in another order holds every read a second time, spends the body's locals on both and
  leaves the later ones calls: ProfileV2's `ReadBody` gave up 19 inlines (`ReadBool`, `ReadChecked`, `UnsafeRead`, the
  nullable reads), and ProfileCache, which reads V1 bytes, took 1.34 times main's time; with one copy 0.90 (local M4).
  Data in another order does not pay for it: 8 members reversed 113 -> 114 cycles (main 113), a member in front of them
  116 -> 97 (main 118), 100 structs of three members reversed 6,365 -> 4,256 (main 4,027).
  See which arm the JIT imports in an inline-order trace (a startup hook recording `MethodJitInliningSucceeded` and
  `Failed` in order): it showed a test inside `NinoCursor.Own` importing the arm it should have removed, `NinoKind.Of`
  18 times in one root.
  `PolymorphicClassFormatter.ReadBody` (6.6 KB) was at the local limit (FooD's 20-subtype read switch inlined, then
  `FooZFormatter.ReadBody`, `Create` and even `get_BodyTraits` left calls; fixed by cases holding only the body,
  dispatch.md), `CustomerEventFormatter.Serialize` is a
  budget case (the last subtype's `WriteExactShallow` a shared `__Canon` call), and `NinoUnsafe.Is64Bit` through
  `IntPtr.Size` was `too deep` in top-level writes and left `call IntPtr.get_Size` before 4-byte stores: one level
  fewer through `Unsafe.SizeOf<IntPtr>()` (same IL size) removed it, no other method changed at FullOpts. The
  same fix closed #355's: every Tier1 `too deep` (13 on main, 34 on the storage layer: AppData `Lookups` and `Events`
  and their interceptors) sat at the leaves of the cold growth path `Ensure` -> `Grow` -> `SetBuffer`, its `Span<byte>`
  conversion and `MemoryMarshal.GetReference`; `MemoryMarshal.GetArrayDataReference` with a null test took both levels
  out and left none (13 -> 0), and calling `RuntimeHelpers.IsReferenceOrContainsReferences` directly instead of the
  `NinoUnsafe` forwarder took one level out of every use (TC=0 `too deep` 104 -> 54). In a row of collections the
  deepest chain was the growth in front of a null one's single byte (`TryWriteNullLength` -> `WriteNullLength` ->
  `UnsafeWrite` -> `Reserve` -> `Ensure` -> `Grow` -> `SetBuffer`), and one cold call at its end took the writer's
  address, which kept the writer in memory for the whole loop: with `Ensure` holding the growth itself and the null's
  write one level less, 32 pairs of an `int` and a list in a class's `List<>` went from 63 to 43 ns and from 111 to 11
  stack accesses (.NET 11, local M4), and the suite's writes from 200 distinct `too deep` pairs to 39. Five roots that
  exceed their budget with and without it (two union formatters, the interceptors of a generic polymorphic base, an
  `ImmutableArray<int>` and an `int?[,]`) only swapped which call is left where the budget ends (`Writer.Ensure` or
  `Flush` for a part of the growth or `NinoWriteContext.Return`) and took 0.93 to 1.03 of the time: time such a listing
  before cutting further. Find the chain from the leaf
  that failed: the release runtime's events name the root as the inliner, so look for the helper whose leaves fail. The
  opposite trade measured worse: writing the 64-bit test out in `NinoUnsafe.Read<T>` so the JIT folds it at import
  removed about 4,000 `ReadBytes` candidates (no budget charged for them) but added a byte of IL per `Read`, and five
  Tier1 collection reads then exceeded their budget (`NinoDeserializeNullableMemoryInts` 11 to 29 stack accesses,
  `DeserializeLookup` 14 to 35): an unfolded candidate is cheaper than a byte of IL in a hot inlinee.
- Give a hot loop that calls BCL or user methods a root of its own (`NoInlining`) where the method around it inlines
  much. Why: past 256 locals in the root (a quarter of `JitMaxLocalsToTrack`, inlinees' temporaries counted) the
  heuristic grants a callee without `AggressiveInlining` less and less, nothing at 1,024, and gives up as
  `unprofitable inline` a call it inlines elsewhere. Test it without a build: with `DOTNET_JitMaxLocalsToTrack=2000`
  (hexadecimal; the release JIT reads it) the call goes. Evidence (claude/lead-hashes, M4, .NET 11): the hash of three
  `long`s in a set's fill, 67 values 2,154 cycles and 6,808 instructions inlined into the fill, 1,078 and 4,873 as
  `HashLinks.LinkBlock`; sets and maps of 4 values did not notice the call. Such a root works out what its type
  arguments tell instead of taking it as an argument: a block's size passed in was a register and two instructions a
  value (67 `TimeSpan`s 2,620 and 2,424 instructions), and x64 spilled the bucket multiplier for it.
  The budget does the same where it ends inside the loop: ten structs with an ignored member, written through scratch,
  took 787 instructions and 156 cycles while the loop was inlined and its elements' writes stayed calls, 615 and 78 once
  the budget ended before it and the loop was a call (#267, M4, .NET 11).
- Give a large loop that takes a flag its callers know as a constant a `NoInlining` method of its own in a caller that
  is itself inlined into a large body. Why: where the budget ends between the forwarders and the loop, the loop stays a
  call of the body shared by every type, which tests the flag each round, looks its types up in the generic dictionary
  and keeps its state on the stack; as a root the same forwarders inline to the end. Evidence (claude/lead-hashes, M4,
  .NET 11): `HashTables.Link` inside `NinoLookup`'s constructor inside a `Lookup<int, int>` read called the shared
  `HashLinks.Link` (1,600 bytes of code, ten arguments); behind a one-line `NoInlining` method it is 580 bytes without
  a stack access, the read of 10 groups of 100 1,030 to 986 cycles and 5,009 to 4,854 instructions.
- Mark every method between a root and a kernel `AggressiveInlining`: one-line forwarders, and overrides, which the JIT
  inlines behind a test of the class it saw. Why: a forced inline raises the root's budget by its own cost only where
  each method above it, up to the root, is a forced one as well;
  below one the JIT inlines of its own accord (always, up to 16 bytes of IL) every forced inline is paid from the
  budget. Evidence (claude/lead-hashes, M4, .NET 11): the five `Write` methods of the immutable trees that only call
  `NinoTreeWalk.Write` had no attribute, and an `ImmutableHashSet<DateTimeOffset>` write left
  `NinoUnsafe.Read<short>`, `ObjectFields.At` and four more as calls (`inline exceeds budget`). With it, 4 elements 44
  to 21 cycles and 363 to 173 instructions, `ImmutableDictionary<int, int>` 36 to 25, 1,000 `DateTimeOffset` values of
  one 5,060 to 4,788.
  A 24-byte block struct written to a buffer writer that is not Nino's (#267): 122 instructions became 182 with the
  formatter's `WriteExternal` unmarked (five helpers stayed calls), 163 with it marked and 149 with the helper under it
  marked too. An `int[2, 2]` written there on .NET 8: 235 instructions and 27 cycles with the array formatter's one-line
  `TryWriteExternal` and `MultiDim.TryWriteExternal` unmarked (the reads and writes of both lengths and the `Advance`
  stayed calls), 192 and 21 with the two marked.
  Where what stands below is large for some types, mark only the overrides of the others: a mark forces the large body
  into the caller too, and the budget ends further on, in a hot part. The write of a value into a
  `NinoArrayBufferWriter` (#638, .NET 8, regular calls, M4): with `Write` marked for every registered type a polymorphic
  class ran 236 instructions instead of 204, its string's write no longer inlined. With the mark on the types of a fixed
  size alone (`FixedStructFormatter`), whose value goes in without a `Writer`, that class is as before, and the caller
  of a sealed class of 23 bytes went from 194 instructions and 48 stack accesses to 75 and 6, of a block of 15 from 148
  and 36 to 73 and 13.
- Implement an interface's method that has an `in` parameter explicitly, with the attribute on that implementation,
  where a hot path calls it through a type parameter; a public method with `AggressiveInlining` is not enough. Why: the
  `in` of an interface's method carries a `modreq` that a public method's does not, so the C# compiler writes a bridge
  from one to the other, a few bytes of IL without the attribute, and everything below it is paid from the budget (the
  rule above). The source does not show it: `InterfaceBridgeTests` finds them by reflection, in our assemblies and in
  generated formatters. Keep a public method beside the explicit one only where something calls it by name (a generated
  struct's, for the bodies that hold it), and let the explicit one call it by name. Evidence (M4, .NET 8, instructions
  and cycles; .NET 11 inlined either way): the write of that 24-byte struct 184 and 24.6 through the bridge, 126 and
  19.0 without (#267); an array of five structs that hold another one 435 and 72, then 155 and 20, and to a foreign
  writer 707 and 108, then 395 and 45 (#638; 13 and 45 of those instructions by the raw test in
  [jit-arrays.md](jit-arrays.md)). Dropped: a body that writes itself and its members through `NinoBlocks.WriteItem`. It
  asked the raw test (gone since) of types nothing had asked before, and in a branch that never ran the test does not
  fold: beside the path taken, `NinoDirect.Serialize` of a block struct grew from 64 to 388 instructions (.NET 10).
- **Keep a run loop under the JIT's 512 locals** by giving the heaviest neighboring members of a long body a method of
  their own that takes and returns the position by value, and the object's reference by value too
  (`FlatRules.Calls`, `NinoPartCall<TOwner, TPart>`). Why: past the limit every further helper stays a call, the
  position's address goes to it, and the position then lies in memory for every member, not only the last ones.
  Evidence (local M4, cycles, 100 objects): held objects of 8 and of 12 strings 10,210 -> 5,923 and 16,141 -> 8,527
  (main 9,125 and 13,421), 12 strings written 8,958 -> 7,611 (main 8,739), a keyed class with three strings among its
  8 members 26,441 -> 8,674 (main 9,388). Budget by weight, not by the number of members: a held string is worth 60-65
  locals, a new one 41, a written one 52, a UTF-8 string 23, a nullable about 13, a raw value or block about 5, a
  frame 13, a string property 20 more, the loop itself about 30. So held strings set the budget: 6 of them fit one
  method (5 as properties), 10 new ones, 9 written ones, 18 UTF-8 strings. Never split a body that fits: the call
  costs 2-6 cycles an element. The counts are the Arm64 JIT's (.NET 11). .NET 10's and the x64 JIT's refuse the first
  inlines at the same seventh held string and the same nineteenth UTF-8 one (.NET 11's leaves two accessors of the sixth
  string as calls, neither with the position); the other kinds were not counted there.
  Count a member again after changing what its read inlines: build classes of 8 to 36 members of the kind against both
  trees with the budget off (`MaxLocals` at 100,000), list each root's inlines refused with `too many locals`, and take
  the first class whose loop over held objects has one. Evidence: `Reader.IsShortUtf8` inlined (a string's read 20
  instructions shorter) took the UTF-8 strings that fit from 24 to 18 on .NET 10, 11 and x64 and from 14 to 10 on .NET
  8, as properties from 17 to 14 and from 10 to 7. At the old weight of 15 a class of 19 to 28 of them (11 to 16 on
  .NET 8) would have kept one method and left its last accessors and the position's `Settle` as calls.
  The 20 more of a property are high for UTF-8: 9 of them go into one method (5 before .NET 10), 14 and 7 would fit.
  Count on every JIT a target runs on (`MethodJitInliningFailed`): the ones before .NET 10's make more locals of the
  same code, so there the budget is 255 units, not 430. .NET 8's took 252 and not 265, and what it refused first were
  the position's own small members, while .NET 10.0 and 11.0 refused nothing in the same assembly. Evidence (.NET 8,
  100 held objects): a keyed class of an int and four strings 16,361 -> 4,583 cycles (main 11,076), of 8 members with
  three strings 20,341 -> 4,405 (main 9,813). The price is a call in writes that fitted before: an int, a long and four
  strings 3,143 -> 4,137 (main 3,987). The target is known by its symbols (`TypeFacts.Net10`): .NET 9, not measured,
  and netstandard2.1, which the old JITs run too, take the lower budget.
  A collection's loop inlined into a body counts too, and no budget covers it: on .NET 8 a body of four strings and a
  `List<string>` passes the limit, `NinoReadCursor.Advance` stays a call, and each string of the list costs about 43
  instructions more (`DeserializeArticles` 247,167 -> 258,841 cycles; .NET 11 is level).
  A nested body takes no lower budget: that was needed (300 units, and 175 before .NET 10) while the write loop held an
  element's write twice. Since it holds it once (`NinoItemRuns.WriteItems`), the lower limit only split bodies that fit.
  Evidence: the write of `StackOverflowPage` (`Comment` holds two users) without it, together with the one loop,
  30,531 -> 26,415 cycles, on .NET 8 37,039 -> 30,217 (main 39,806 on .NET 11).
  Give such a part one method for new objects and one for held ones, with that a constant in each
  (`NinoPartCall.ReadNewMembers`, `ReadHeldMembers`): as an argument it was tested before every member, and new
  objects paid for the comparison with held values. Evidence (100 objects read, .NET 11): 8 strings 14,678 -> 13,204
  cycles, 12 strings 20,793 -> 19,470, 11 members with 8 strings 16,102 -> 13,657, held ones 0.89 to 0.95; .NET 8 0.86
  to 1.00. The price is the part's code twice under AOT and IL2CPP.
  Keep calling the heaviest neighbors: the lightest that bring the body under the limit wrote at 0.98 to 1.02 and read
  held objects of 8 strings in 1.24, of 11 mixed members in 1.23 times the time.
- **Step a cursor by its fields behind a body that may use up the locals** (`NinoItemRuns.WriteItems`:
  `cursor.Cur = ref Unsafe.Add(...)`, `cursor.Avail -= written`), never through its methods there. Why: the JIT inlines
  in the order of the code, so past the 512 locals above it is the last small helper that stays a call, and a call on
  the cursor takes its address: it then lies in memory for every element. .NET 8 gets there inside a base's cases
  (`PolymorphicFooBase`, 20 raw subtypes), .NET 10 and later do not. Evidence (.NET 8, local M4, cycles against the
  loops before the one loop): `PolymorphicClass` 1.37 -> 0.94, `PolymorphicFooArray` 1.41 -> 0.95,
  `GenericSealedClassTupleBase` 1.22 -> 0.76, `WideMixedArray` 1.32 -> 1.05. Tried and dropped: the step in front of the
  item, together with the next element's (`for (int written = 0; ; ...)`), which kept the bases as fast but made one
  branch and one merged variable more of each round: strings took 1.19 and `StringDictionary` 1.06 of the time on
  .NET 11.
- **Take what a call returns into a local before storing it in a struct held by reference**
  (`var free = Writer.WriteText(...); Free = free;`, `NinoWriteCursor.WriteText`, `WriteUtf8`,
  `NinoPartCall.UnsafeWrite`). Why: C# evaluates the target of `Free = Call()` first, so the cursor's address lives
  across the call and .NET 8 keeps the cursor in memory: three trips from a store to its load for each text. .NET 11
  compiles both forms to the same instructions. Evidence (.NET 8, as above): `RecordArray1000` 2.50 -> 1.10,
  `StringDictionary` 1.43 -> 0.76, `AsciiWords` 1.73 -> 0.95.
- **Give a formatter that an item calls the bytes, never the cursor, and have it return whether it wrote a value**
  (`INinoFormatter<T>.WriteAt(ref byte cursor, int at, in T value, out int size)` in `NinoSlotItem.UnsafeWrite`: a
  `bool`, the constant size by `out`). Why: .NET 8 does not inline a default interface member, `NinoScalarCursor` has
  this call in an arm that is dead for an `int`, and that JIT drops the arm only after it chose the locals it keeps in
  memory: a call on the cursor kept the cursor there in every run of a value beside a string (`WriteItems` of a
  `Dictionary<int, string>`: 144 instructions with 14 stack accesses -> 172 with 43). Evidence (local M4, cycles
  against the loops before the one loop): .NET 8 `SimpleClasses` 1.25 -> 1.03, `MixedPairsNullableRaw` 2.64 -> 0.88;
  `NullableFieldsArray` 0.80 on .NET 11 either way, 0.83 on .NET 8. Tried and dropped: a copy of the cursor for the
  call (`MixedPairsNullableRaw` 1.49 on .NET 11), the size or 0 returned and tested (`NullableFieldsArray` 1.55 on
  .NET 8, which follows a returned `bool` through its branch and not a number), the branch inside the shared member
  write (`NullableFieldsArray` back at 1.00).
- **Write an element's items at their places behind one check of its room, and step the cursor once, by hand**
  (`NinoNodes.WriteItems`, as `NinoItemRuns` writes a run), and store a raw value through the place itself
  (`NinoStructItem`, not `NinoScalarCursor`). Why: `cursor.Advance(Write(ref cursor, ...))` puts the cursor's address on
  the evaluation stack before the call, and the dispatch of a raw value has arms that take it and are dead for the type.
  The JIT drops both only after it chose the locals it keeps in memory, so the place and the bytes left were loaded and
  stored three times an element, each load waiting for the store before it. Evidence
  (claude/node-walks), 1,000 `<int, string>` pairs of a `ConcurrentDictionary` over the time before #634: 1.08 with a
  check and a step for each item, .82 with one of each, .57 with the `int` stored directly too (x64 .97, .79, .58); of
  a `SortedDictionary` .76, .55 and .48 (.44, .36, .29). Building the cursor from values as well changed nothing.
- **Pick what a loop calls for each element outside it, so that no class is among the loop's type arguments**
  (`NinoNodes.WriteAtCursor` hands `WriteItems` the two items, as `NinoItems.Write` does a pair's). Why: a loop over
  `<TKey, TValue, ...>` is one code for every class, and a generic method it calls over the class needs a lookup there.
  .NET 8 inlines no such call: two lookups and two calls through a pointer an element, the cursor in memory. .NET 11
  does inline it, so nothing but .NET 8 shows the loss. Evidence (claude/node-walks, .NET 8, over the time before #634):
  1,000 strings of a `LinkedList` 1.41 with the items picked in the loop, .78 so, `<int, string>` pairs of a
  `ConcurrentDictionary` 1.25 and .53; on .NET 11 one string .41 and .36, 1,000 .76 and .74.
- **On .NET 8 put a test of the class into the compiled method itself, or behind a member generic over the formatter
  alone** (`NinoItems.TryWriteRun`, `NinoKind<TFormatter>.Raw`). Why: it inlines no method whose code names the class
  that its own code is shared over, `typeof(T).IsValueType` and `IsReferenceOrContainsReferences<T>()` included, so a
  helper that only returns a constant is a look-up and a call there. .NET 11 inlines them all. Evidence (claude/polymorphic-ahead, local M4, .NET 8, a row of
  one element, instructions: three or more such helpers in front of its write, the tests in the method, before both):
  `(Base, int)` 596 (1.22 of the cycles), 505, 499; `(int, Sealed)` 587, 517, 506; `(Base, string)` 569, 522, 515.
  The same intrinsic in front of a branch of `NinoItems.WriteValues` left that a call: `(Base, string)` 723 for 695
  with the field `Raw` in its place, `(Base, Base)` 771 for 748. With that, one method writes rows and sparse runs;
  before, two copies of its tests looked cheaper. Count with an exact caller too: a probe that is generic over a class
  is shared code itself, and hid the writer kept in memory of "The caller's `ref Writer` is such an address" below.
- **Call a generic method of an interface from the out-of-line loop itself, never from a helper that is to be inlined
  into it** (`INinoFixedItem.Write<TWalk>` in `NinoNodes.WriteFixed`). Why: .NET 8 inlines no method whose code makes
  such a call, on an exact struct and marked `AggressiveInlining` too (its inlining events say "generic virtual"), while
  the generic method itself is inlined into the loop. What the helper takes by reference then lies in memory. Evidence
  (as above): 1,000 `int` pairs of a `ConcurrentDictionary` 1.59 with the loop in a helper, .67 without; level on
  .NET 11.
- **Count the levels a wrapper adds to a path that nests**: the JIT inlines at most 20, and a class in a class in a
  class takes the path from a member to its parts three times. Why: two wrappers per class (an entry that only builds
  the cursor, a helper that puts the position back) left the innermost block's copies and checks as calls, about 85
  instructions an element. Evidence (100 objects, local M4, together with the limit above): new objects
  16,975 -> 14,390 cycles (main 15,062), held ones 5,480 -> 4,581 (main 7,085) with the two written out in `NinoFlat`'s
  `Typed` and the generated `Nested`. Probe a change to an item's read with three nested classes, text in the innermost
  one: one nested class shows nothing.
  Take the levels out above, where the path starts, not in the helpers that stay calls: they are the same for every
  caller, and a write to another library's buffer writer starts four levels deeper than one into Nino's. Evidence
  (#638, M4, .NET 10): from `SerializeOther` down to the strings of a `KeyValuePair<int, string>[]` the accessors of
  the run, all marked, were `too deep`; with two forwarders less (`base.WriteExternal`, a one-line helper beside
  `SerializeOther`) an array of one pair went from 604 to 390 instructions and one of five from 777 to 562 (507 and 679
  before #638), 82 kinds of foreign writes from 319 to 308 on average. And one overload more in the interceptors' chain
  made `NestedStringLists` 53,402 instructions instead of 50,199: `Writer.Ensure`, `Writer.Skip` and the span
  constructors became calls per string.
- Evaluate a sum of constants over a chain's parts once per loop and pass it down (`FixedBytes`, the `space` of
  `INinoWriteItem.UnsafeWrite`), never again in each group. Why: the JIT folds the sum, but every evaluation leaves
  about three locals a part behind. Evidence: 100 objects of 8 strings wrote in 7,248 cycles with a sum in every group
  and in 4,968 with one (local M4).
- A branch whose condition is a method call (`RawFormatter.Is`, `NinoBlockCollections.FixedSize`, ...) is compiled and
  inlined even for the types where it is dead, and uses up the budget there. Keep rare or large paths (vector loops,
  element by element loops, string allocation, recycling) out of line (`NoInlining`), with only the common path inline.
  Check that the outlined path is cold for each common input size, compare the caller and helper on Arm64 and x64,
  and measure singleton, short and vector-sized inputs separately: a smaller hot entry does not show that the outlined
  call is cheap. In the packed 32-bit `SortedList<uint, uint>` write probe, outlining the generic scalar fallback
  shrank the Arm64 Tier 1 SIMD entry from 1,268 to 100 bytes, but moved singleton writes across a call boundary and
  slowed them in all four local runs; keeping the two unaligned singleton stores in the entry took 128 bytes (Arm64
  only; x64 unmeasured).
  This holds for a test that folds away too: callers' budgets count an inlinee's whole IL, so a branch for one platform
  goes in the out-of-line part, never in the inline one. Evidence: `Is64Bit || IsX86 || UnalignedWide32` written in
  `NinoUnsafe.Copy` changed the x64 code of an ImmutableSortedDictionary write (`NinoBlockCollections.WriteAll` inlined,
  `Copy` left a call) in an `asm.py` dump with `DOTNET_TieredCompilation=0`; moved into `CopyOver64`, all 990 methods
  were identical to main (`CopyBlock` keeps Arm64's branch out of `Copy` for the same reason). The root's own IL counts
  the other way: the JIT sizes a method's whole inlining budget from its IL size (estimate 60 + 3 per IL byte, times
  10), dead branches included, so a folded test in a root that is otherwise one call (an interceptor) raises the budget
  and changes what is inlined under it. Never add an option to the default path as a run-time branch, not even a `static
  readonly` one: decide it at generation time (from the source, or from an MSBuild property as
  `NinoPrefetchLargeCollections`, now without effect, once did). Evidence: an interceptor `NinoPrefetched.Enabled ? SerializePrefetched(...) :
  Serialize(...)`, folded at Tier1, made PolymorphicClassArray's `Serialize(in PolymorphicClassBase[], IBufferWriter)`
  1,060 bytes instead of main's 770 (single-block inlinees 142 to 155; `DOTNET_TieredPGO=0` dumps), while
  NonGenericBase's 1,112 methods stayed identical.
  A root that loses a branch loses its budget the same way: look again at the largest type that comes through it.
  Evidence (#267, M4, .NET 11): `NinoSerializer.SerializeOther` without its branch for raw arrays went from 60 to 28
  bytes of IL, 2,400 to 1,440 units, and two members' writes of that 24-byte struct became calls (122 to 149
  instructions, 16.5 to 19.5 cycles). A `!typeof(T).IsValueType` behind the type test, whose branch no value type takes,
  took that branch out and brought 17 bytes back: 118 and 16, a `(int, long)` 114 to 106 instructions. The scratch
  fallback moved from the formatter into the root brought the bytes too, but made writes through scratch take 1.13 to
  1.17 times as long, likely because the root is code shared over a class and no longer knows the formatter there.
- Put a test the JIT folds behind the one it cannot fold, never in front of it, in a root whose callees it inlines by
  their profile. Why: Tier 0 of .NET 8 counts no calls of a method that folds to one block (it keeps the class probe
  alone), so Tier 1 finds no counts (`profile data was all zero` in the listing's header) and leaves calls the profile
  would have inlined. Evidence (#267, M4): with the value type test in front, `SerializeOther` was one block for every
  struct, and `ArrayBufferWriter<byte>`'s `Advance` and `CheckAndResizeBuffer` stayed calls on .NET 8: a struct of 12
  bytes took 142 instructions and 17.3 cycles, 115 and 14.8 with the two tests the other way round (120 and 13.7 before
  the change); on .NET 11 the two orders were on par.
- Add nothing to a method whose inlinee sits at the edge of the JIT's inlining budget, not even code that is dead for
  the instantiation at hand: the budget is spent by IL size, before branches fold. A wrapper counts: in `NinoRuns.Write`
  (inlined into every collection's write) call `RuntimeHelpers.IsReferenceOrContainsReferences<T>()` itself, not
  `NinoUnsafe`'s wrapper or a helper of Nino's around it. Evidence: the pairs-are-elements refactor first tested the run
  loop through a helper `RunLoop<T, TFormatter>()`; behind the folded block test it was one inlinee more (36 against
  35 without PGO data) and the top-level write of every block array kept its writer in memory (`ByteIntPairs32` 443 to
  579 bytes, 10 to 38 stack accesses, `NinoWriteContext.Return` a call; 149 methods worse across the suite), all back to
  main's code with the intrinsic in place. `NinoBlockCollections.Lanes16` (three
  inlined copies in `Lanes`) became a call per group on Arm64 when `Lanes` gained a fused bool check (accumulators by
  reference, two groups a step, or groups returned by value), every lane path 1.4 to 5 times as slow on Neoverse-N2
  (TupleList and `HashSet<int>` writes included, run 41035440735), while x64 inlined everything. Put the new path in a
  method of its own and pick it by a `static readonly` (`LanesChecked`, AVX2 only), and check the Tier1 Arm64 listing
  under qemu (`platforms`, with tiering on: `DOTNET_TieredCompilation=0` listings inlined what Tier1 did not) for `blr`
  in such a loop. Two groups a step (a smaller loop share for one-vector groups) measured nothing on AVX2 Zen and lost 3
  to 8 % on `HashSet<int>` writes (run 41052335826): not landed.
  The same holds for a literal `bool` option on a large parser: keep the default parser's signature and IL unchanged
  and pass such knowledge through its caller's existing local instead, because the option changes inlining for every
  other caller. Adding a `compareShortLatin1` bool to `NinoStrings.Read` removed the repeated short miss comparison
  after folding, but changed fresh generated formatter inlining: `PooledSimpleClass.__ReadBodyFresh` stack accesses
  rose from 18 to 81, and its new-object caller from 43 to 107 in the FullOpts pooled comparison. The complete
  string-miss variants and validation are in [vectors-strings.md](vectors-strings.md) (the failed short Latin-1
  comparison carried through the caller's local, `6723d580`).
- Measure a change that takes IL or a level out of a chain as widely as one that adds some: a budget that lasts longer
  may end in the middle of the next helper, which then stands inlined with all it calls left as calls, where it was one
  call before. Sweep single values and short collections, writes to Nino's and to other buffer writers and reads, with
  PGO and without, from callers of several sizes and from generic ones, and each method of the benchmark suite. Take the
  mean over the callers, not the smallest one: it has the smallest budget, and the end falls elsewhere in each. Evidence
  (#638, M4, instructions, both by [jit-arrays.md](jit-arrays.md)'s direct test, which `NinoBlocks.WriteItem`/`ReadItem`
  held then): on .NET 8 a pair with a string read in 336 instead of 288 from the smallest caller
  (`NinoStrings.NewLatin1` inlined now, what it calls no longer) and in 244 instead of 245 on average over nine callers,
  written in 122 instead of 154; on .NET 10 an array of five pairs went from 506 to 389 into Nino's buffer and from 679
  to 777 to a foreign writer until that path lost two levels (above). Tried and dropped: a root of its own
  (`NoInlining`) in front of every foreign write cured the pairs and cost nearly every other type 45 to 150
  instructions; testing the pair's item types first cured that read and made the write 227 instead of 151 and a generic
  caller's read 468 instead of 413.

- Give an out-of-line kernel one out-of-line entry with its loops inlined into it, and keep that entry at Tier1:
  a size dispatch (`NinoUnsafe.CopyOver64`) that called the vector loop (`CopyVectors`) out of line made two calls per
  copy of 129 bytes to 32 KB, three through `CopyToNew`, where rc.7's inlined `Copy` made one: 100 12-byte structs
  serialized in 0.98-1.27 times rc.7's time (.NET A/B run 41413072278). The loops are now `AggressiveInlining` into
  `CopyOver64Inline`, which `CopyOver64` and `CopyToNew` both inline. Never mark such an entry `AggressiveOptimization`
  to keep the loops' layout when it reads `static readonly` fields (a helper that reads none may): fully optimized code
  folds no `static readonly` field (it tested `NinoUnsafe`'s class init
  and loaded `AmdCopy` and `IceLakeMemmove` per copy) and the class-init call made it save four registers in the prolog
  of every copy, the 65-128 byte ones included; that form measured Inventory serialize 1.114 times main on EPYC 7763
  (run 41455371503). With one call per copy at Tier1, 100 12-byte structs serialized in 0.85 of rc.7's time on EPYC
  7763 and on par on Neoverse-N2, but still 1.07-1.09 on Xeon 6973P and 8573C (one job each, run 41534216283; the same
  loop as rc.7, not reproduced on a local AVX-512 Xeon). Round 126 tested that gap and did not close it: 1.077-1.084 on
  three Xeon 8573C jobs, 1.045-1.069 on 6975P, 1.03-1.06 on 6973P, 1.007-1.031 on 8370C, MemoryPack's identical copy
  0.98-1.04 in the same jobs; unchanged with
  `DOTNET_JitAlignLoops=0` (1.084, 1.069) and `DOTNET_TieredPGO=0` (1.061) in the quick jobs, and checking the
  64-byte path first in `CopyOver64Inline` was no faster locally on Emerald Rapids (.NET A/B runs 41621699299,
  41659495441, 41665524359, 41671303527). The gap was in main before round 123's copy changes (main 1.118 on 8573C,
  run 41413072278) and head against main is on par there. Round 127 found the source: where the writer's buffer lands
  in the page, not Nino's code. Judge such a gap by the destination's page offset before touching the path: print it
  per process (`(addr) & 4095` in the benchmark's Setup, A/B only) and run the same probe code in both builds. The
  pooled 320 KB buffer (ArrayPool, LOH) starts at page offset 1352 in every rc.7 process and 1944 in every main
  process, fixed per build by what `SimpleTest`'s static constructor rents first; on Xeon 8573C the case took 11.95-12.12
  ns at destination offset 1356 for every source offset seen and 12.84-13.15 ns at 1948 (20 ABAB rounds a job, run
  41806557589; 6975P 9.45-10.01 against 10.05-10.54). The machine code of the case is the same in both builds but the
  copy target; main's and rc.7's copy shapes measured on par inside one binary (8573C 12.03 against 12.05, run
  41687210928), and one probe calling `NinoSerializer.Serialize` into its own buffer measured 1.004 (8573C) and 1.008
  (6975P) of rc.7 across the two builds' processes, where `NinoSerializeSimpleStructs` measured 1.083 and 1.044 in the
  same jobs (run 41794983604); a null change measured 0.996 (run 41679647486). Within rc.7 alone the writer object's
  placement moved the case from 9.2-9.6 to 10.7-12.0 ns on 6973P (run 41802774827), more than the gap. A local copy
  table on Emerald Rapids took 14.6 to 41.8 ns for 1,200 bytes by (dst - src) mod 4096. A 200-byte or an 85 KB array
  allocated before the writer did not move the buffer. Nino cannot choose where a caller's pooled array lands, so this
  gap is not closable in Nino's code. Check the Tier1 listing on x64 and with the Arm64 cross JIT (`runtimes/csharp/benchmarks/asm/cross-jit.sh`): one
  method, a two-instruction prolog.
- Repeat a difference of 2 to 3 cycles in a call of 25, or of 7 to 20 % at equal instruction counts, with
  `DOTNET_ReadyToRun=0`, `DOTNET_TieredPGO=0` and `DOTNET_TieredCompilation=0` before believing it: each places the
  same code elsewhere, and only what holds at all of them is the code's (#587, M4, base and head cycles):
  `AsciiString32` read 22.7 and 25.4 by default, then 22.5 and 22.0, 26.0 and 24.6, 28.5 and 27.2; `SerializeEvents`
  (55.2k instructions on both sides) 0.93 of the base in one session and 0.99 in the next, then 1.00–1.02; runs of
  classes holding a tuple with a class 0.80–0.88, then 0.97 and 1.03.
- Inlining a small out-of-line method that the JIT left as a call can be a wash: `NinoLookup.Add` inlined into the
  `ILookup` read (one call per grouping instead of two) measured 1.002 and 1.003 times main on EPYC 7763 and
  Neoverse-N2 (run 41455371503); not landed. Forcing `NinoDictionary.Refill` (the merge into an existing dictionary)
  inline, as the JIT chose for rc.7, grew every read into an existing dictionary (PooledSimpleClass `__ReadBody` 2,731
  to 3,514 bytes, 127 to 189 stack accesses) and made `NinoDeserializePooled` no faster in an in-process timing loop
  (`benchmark`); not landed.
- Fill a tuple of three or four vector registers (a table lookup's operand) field by field from locals, never through
  its constructor, and compute those locals first. Why: the JIT always inlines a callee of at most 16 bytes of IL; a
  two-field `ValueTuple` constructor has 15, one of three fields 22, of four 29: a call with its registers in memory
  where the caller's budget or profile says so, and .NET 10 sends a tuple whose fields are assigned from ternaries
  through the stack every round. Evidence (M4, `NinoBlockCollections.Table64`): 100 `(byte, int)` written took 246
  instructions in a process that wrote only such arrays and 308 to 314 in one that wrote others too, main's code the
  same; the ternaries 61 to 63 cycles against 32 on .NET 10. So time a kernel for several types and both directions in
  one process as well as alone.

## Registers

- Pass a full reader or writer by `ref` across an out-of-line boundary. Keep a local cursor only where its address
  stays in inlined code. Before a formatter, grow or dispatch call that needs the full cursor, give the position
  back to the caller's reader or writer, pass that reference, then take the position again. Forwarding helpers
  can pass the caller's reference directly. Prefer a payload reference and byte count when a kernel only needs
  those. In Linux x64 Tier1 at c64ddbf6, the subtype fallback took the address of the local in
  `NinoFlat.WriteTyped<Image>` and `WriteTyped<Comment>` and left the hot cursor in memory (88 and 70 stack
  accesses). Use `NinoWriteCursor.Back` and `Take` at those boundaries. SysV x64 homes a 48-byte by-value
  `Writer` in memory. In #355's Tier1
  MediaContent listing, `NinoRuns.WriteEach` had 94 stack accesses in 1,712 bytes and reloaded and stored
  the cursor through that argument home on each element. The corresponding loop inlined into main's
  `MediaContent.__WriteBody`, with 15 stack accesses in the whole method.
  In an inlined entry point, isolate an outlined, context-free fallback on its own cursor copy when forwarding
  the caller's writer would expose its address before the JIT folds the fast-path test. Forwarding the original
  writer to `NinoDictionary.WriteEntries` made the raw `Dictionary<int,int>` benchmark entry emit
  `NinoWriteContext.Return` and go from 9 to 39 stack accesses. A cursor copy confined to the fallback brought
  it back to 9 in Arm64 Tier1, with the dense `WriteRaw` still at 1.
  Keep the context-aware alternative isolated too. Passing the original writer in that branch alone still spilled
  `SimpleClass`'s top-level writer through its `Dictionary<int,string>` member before the kind test folded.
  Giving that fallback a full state copy restored Arm64 Tier1 stack accesses from 181 to 24 in
  `__SerializeTop` and from 184 to 22 in `__WriteTop`.
  A copy pays only where no other call takes the address, and every call pays for it: with a writer of its own,
  `NinoItems.WriteMixed` of two structs left one `(int?, int)` at 278 instructions on .NET 8 (248 without the call,
  300 with it), whose top-level write hands the address to two more calls, and a row of 8 took 42 more (.NET 11: 34;
  M4, dropped on claude/polymorphic-ahead: the run does not take that loop there at all now).
  A body that reads through a local reader needs the same for every call left out of line, even one that never runs
  there: the JIT marks the address before it folds a property whose body has `||`, or a `static readonly` read
  through an inlined method. Give the call a copy (`CopyTo` both ways), or write its test out in the `if` ("Tests that
  must fold" below). One such call left is as bad as four: on Windows x64 `SimpleClass.__ReadBodyFresh` had 110 stack
  accesses with `DictionaryFormatter.ReadCursor`, `MergeDestination.ReadRefill`, `NinoDictionary.ReadFormattedEntries`
  and `ReadNewStringValues` taking the local (the last two dead there), no fewer with three of them out of the way, and
  40 with all four (main 20, #587). Maps with string keys kept the last two and `ReadKeyedEntries`, each behind the
  property `NinoDictionary.CursorPairs`. With their keys and values asked by type in `NinoDictionary.Read` and
  `MergeDestination.Create` (`NinoKind<TFormatter>.RawOrStrings`, whose one `return` folds from .NET 10 on: "Tests that
  must fold" below), the caller that refills a `Dictionary<string, int>` went from 25 stack accesses to 2, the one that
  reads a `Dictionary<string, string>` from 28 to 7, and an empty map from 169 to 139 instructions, on x64 under Rosetta
  from 314 to 278 (local, .NET 11, Arm64 and x64 Tier1; .NET 10 on Arm64 20 to 2 and 24 to 6; .NET 8 keeps the reader of
  all three in memory either way). The same tests asked once in front of both, in `DictionaryFormatter.ReadPairs`
  (`A && (B || C) || D && E || cursor`), did not fold in time: the empty map's caller had 30 stack accesses in 508 bytes
  instead of 8 in 344 (Arm64 FullOpts).
  Count such a body along the blocks that run, not over the whole method: each copy sits in a cold block. On Linux x64
  that body is 71 instructions longer than when it read through the caller's reader, yet a new value runs 5 more, with
  64 memory operands and 26 stores instead of 75 and 33 (main 65 and 26).
  An instance method of `Reader` or `Writer` left out of line passes `this` the same way: `Reader.ReadString(current)`
  calls `ReadStringOver` with the reader's address whenever `current` may be non-null, so generated code reads a new
  instance's strings with `ReadString()` (`MemberModel.Fresh`): SimpleClass's `__ReadTop` went from 108 stack
  accesses to 10, TolerantClass's from 174 to 10. Look for `Reader:...:this` and `Writer:...:this` calls in a listing.
  So does a cold call beside a loop: the branch of `NinoRuns.WriteEach` for rows too deep to write inline handed over
  the loop's own writer and kept its cursor in memory for every element, though it never ran. Give such a path the
  writer's fields by value and take the position back through the owner (`Writer.WriteDeepRow`), and give a check that
  only throws the values it reads (`NinoCallContext.Allows(context, depth)`, asked by `EnsureInPlace`): on x64 the loops
  of Events and RecordArray went from 59 and 63 stack accesses to 24 and 27, a polymorphic class's body from 22 to 8,
  and Events, 1.35 times the cycles with the writer in memory, back to 1.01. Reads are the same: an array of records
  took 1.06 of the cycles while the check for a body too deep had the loop's reader by reference (its `Depth`, a
  constant there, was loaded and compared for every element), and 1.01 with the check by value (local Arm64, .NET 11).
  Such a check also lets the body stand once behind it (`NinoObject.WriteBody`, `ReadBody`), where an arm for the deep
  case held it a second time.
  Give each branch of a reading method its own local `Reader`: the position and the bytes left stay in registers only
  while no call in any branch takes that local's address. `NinoDictionary.ReadFormattedEntries` hands its reader to
  `NinoEntries.ReadRun` in one branch and walks the pairs itself in the other: a `Dictionary<int, int[]>` of 1,000
  read in 28,954 local Arm64 cycles with one local for both and in 26,473 with one per branch (LuminPack 31,374). A
  second local inside the loop's own method read as fast (26,791) but took maps of one pair from 85 to 93 (#587).
  Give the shared cursor kernels a concrete item selected before the loop (#347). A string formatter supplies the
  item through non-generic constrained members, and a raw value, block or nullable slot uses the checked scalar
  item. A pair composes those same items at their offsets. Keep the formatter's value type out of the kernel's
  generic arguments where the formatter alone describes its operations. On Arm64 Tier1, the guarded
  `Dictionary<string, string>` read retained 2,100 code bytes and 31 stack accesses, and the free-space write
  retained 2,100 code bytes and 19 stack accesses against `ec2da9ad2`. Neither loop gained a runtime-handle lookup.
  Count the values live across the calls of a loop against x64's five callee-saved registers (`rbx`, `r12`–`r15`).
  Drop values needed only after it. Commit a bounded write by its final cursor and buffer end, then grow from the
  stopped element to the last. A writer-free caller can derive its packed remainder from the same loop. Return a
  read's bytes left or give its advanced source back to the reader so the initial length is dead. Pass stores by
  value and keep known strides and occupancy constant. In #355's Articles `WriteStringSpan`, the writer, first,
  count and initial space stayed alive through string calls. The element, last element and buffer end spilled on
  native Haswell. On the matched emulated x64 listings, committing the cursor and passing the unwritten range to
  growth removed all seven stack-reference instructions in the dense loop, including the save and reload of first
  around the 4–7-character pack. Keep these loops behind the established caller boundary: inlining the old driver
  into AppData's Lookups grew stack accesses from 117 to 301. What that leaves the walk of a collection of nodes:
  [nodes.md](nodes.md), "Writes". A call few elements make goes behind the loop, in a second one around it:
  [dispatch.md](dispatch.md), "Write a hot loop without any call".
  Keep the room check inline and only the growth out of line (`NinoWriteCursor.Room`, `Writer.GrowAt`). Evidence:
  when each run's room was reserved in a call, the Arm64 Quick `MediaContent` write (two strings) took 1.09 times the
  baseline's time, 28.40 and 27.45 ns against 26.84 and 26.79; with that sizing inline 26.71 and 26.70 against 26.58
  and 26.68. Short runs had an unrolled write of their own for it, until the one loop took the free space by value.
  Have the dense and sparse loops count their elements and return what is left of the count. Ended by an address, each
  exit divided a byte distance by the stride: twice where that was inlined, in a call where it was not. (Why a count:
  [jit-collections.md](jit-collections.md), "Count the elements of a run that starts inside its entries".)
  Give a collection's loop the free space by value and take what is left as its result, both in registers, and grow
  where the loop stands (`NinoItemRuns.WriteItems`, `WriteLength`; `Writer.UnsafeFree`, `UnsafeSetFree`, `GrowAt`), so
  no call has the writer's address: an item that calls formatters alone gets the writer by reference. Evidence, from
  the first form (a first pass by value, a second loop behind a call for the rest): Players wrote in
  0.95-0.97 times main's time (1.19-1.24 before), IntDictionary 0.89-0.99 (1.01-1.07), StringDictionary 0.75 (0.85),
  a class of one `Dictionary<int, int>` 0.98-0.995 (1.15-1.2; local, alternated). Pass a run to the part out of line as
  its fields, never by `in`: an `in` run that reaches a call is address-exposed and every field stays in memory.
  Not retried: the same loop around a flat class's body (measure, check the free space, grow, measure again) to keep
  its fields loaded once spilled the writer's cursor and bytes left to the stack and still loaded each field twice;
  the JIT reloads a class's fields between a sizing and a write even with no call between them (a class of two
  strings, Tier1 listings).
  The same rule keeps multi-segment input a copy: a `ReadOnlySequence<byte>` read across segments in place would need
  every bounds check to refill the reader out of line instead of throwing (the reader's address in every method that
  reads, or a refill inlined into every check), and regions, sections and deferrals address the data by absolute
  position. So the sequence overloads copy data that spans segments once, out of line (to the stack up to 1,024 bytes,
  else a pooled array: `NinoSequences`), and read one segment in place (Nino `d275a71e`). How that copy is sized,
  shared and looped, and the two-segment fast paths: [jit-io.md](jit-io.md), "ReadOnlySequence input and output".
- Move the writer before the stores of a window whose size is known, store the members behind an array back from the
  window's end, and copy the array last, so that nothing but the writer lives across the copy
  (`BodyEmitter.Writes.cs`; #587). Why: the window's address, its free bytes and a running offset, beside the loop's own
  values, were more than x64's five callee-saved registers. Evidence: an array of `{ long; long; int; long[] }` went
  from 58 to 54 instructions and from 4 stack accesses to none an element, 9,399 to 7,031 ns on Haswell (LuminPack
  9,473), 0.77-0.96 of the time before on the runners (run 52116092951).
- Copy only the cursor into and out of a generated body's local writer or reader (`Writer.CopyCursorTo`,
  `Reader.CopyCursorTo`) where the body touches nothing else: every `TypeModel.LocalWriter` body (flat: raw members
  and `FormatterTraits.Flat` ones) and the local reader of a positional body (a version-tolerant one keeps the full
  `CopyTo`: its regions may read a deferred section through the other fields). Why: the full copy loaded `Depth`,
  the region count and the context per body, held them across it (spilled where registers ran out) and stored them
  back, for every element of a collection of such classes. Evidence (local Xeon, AVX-512, processes alternated):
  `CombatEventLog.__WriteBody` 1,766 to 1,533 bytes and 57 to 25 stack accesses; LuminPack's `CharacterSaveData`
  serialize 0.89-0.92 of the base, a `List<ItemBase>` of 40 subtypes 0.88-0.91, `GuildInfo` 0.89, the whole read
  0.97. A region a flat body opens ends the same with the default fields (nothing was deferred inside it). Declare a formatter `Flat` (`[NinoFormatterTraits]`) only with a runner A/B of a class holding it: a raw value tuple declared Flat made ProbeTupA..H write their bodies inline and `__SerializeTop`, and PolymorphicTest's GenericUnmanagedTupleBase serialized at 0.84-0.90 of the base's speed on 9V74, 7763 and N2 (run 46354325994, #491); value tuples stay PreservesReadContext only.
  Read a run of classes, and an out-of-line body whose members are all raw or flat, through such a local too
  (`NinoRuns.ReadClassElements` for the formatters the generator marks `INinoCursorBody`; `TypeModel.LocalReadBody`),
  and give back the position alone (`Reader.CopyPositionTo`). Why: through the caller's reader every member loads the
  pointer and the bytes left and stores both, and a local whose other fields go back too keeps them alive over the
  loop, which x64 has no registers for (`LeavesInPlace`: 266 instructions and 40 stack accesses, Windows x64). Test
  `Depth` once, before the run: it is 0 in the local, so each body's own test folds away, and a deeper run takes the
  same loop on the caller's reader. Evidence (#587, Linux x64 Tier1 listings, instructions / memory operands / stores
  per element: main, through the caller's reader, through the local): `FixedClasses` 39/16/7, 41/20/9, 39/16/7;
  `NullableFieldsArray` 45/22/10, 46/26/12, 45/22/10; `LeavesInPlace` 65/20/7 and a call to Memmove, 71/36/15,
  77/27/11 with its list copied inline. With Linux's five callee-saved registers and a frame pointer the data pointer
  still takes a stack slot per leaf there, as in main's loop. A Haswell read the second form in 1,513 ns against
  main's 1,368, 2,480 against 2,382 and 976 against 861. Local Arm64, 1,000 `FixedClass` read in place: 1,535,
  2,249 and 1,483 ns. .NET 10 gains the same (37, 45 and 34 Arm64 instructions each). .NET 8 inlines no
  helper that is generic over the class, so write the loops out in the out-of-line method that owns the run
  (`ReadClassElements`): as helpers, each run looked the instantiation up and called it with the local's address, and
  one `FixedClass` read in place at 0.86 of main's speed; written out, 34 -> 24 cycles in place and 69 -> 51 new (local
  M4).
  Fuzz a change to these readers with the targets `Cursor` and `CursorUntrusted`: a planted local reader that saw 4
  bytes too many over a run of classes went unseen by the other 23 targets in 115 s.
- Make a cold helper on a loop's path one that cannot return: the JIT treats code after a call to a method that only
  throws as dead, but a helper that calls such a method has a `ret`, so whatever the loop needs after it stays on the
  stack every round. Write the `throw` in the helper itself (`NinoThrow.NotNull(int)`), and let a helper that does
  return be the last thing its path does (`NinoRecycler.DiscardNullable` stores null first, then recycles the old
  value). Evidence: `Dictionary<int, int?>` stored each pair's slot address for its null path; the Linux x64 read loop
  went from 29 instructions, 10 memory operands and 5 stores to 28, 9 and 4 (main 24, 7 and 4; #587).
- Give a collection loop whose element formatter is a call (a dispatch, a body too large to inline) a generated loop
  of its own with that work inline and the writer or reader in a local, instead of a call per element with the cursor
  in memory. Why: the call and the cursor's round trip through memory cost more than the work they wrap. Evidence:
  arrays and lists of a polymorphic base, 5.0 to 3.7-3.9 us for 1,000 values (`dispatch.md`, e178937c). Check every
  collection loop the generator's types reach this way (`NinoRuns`' loops over a run, both directions, sets).
- Read a gap between a type written whole and the sum of its members written alone as the members' code and data
  mixed, not as waste in the outer body, until a sequence of the members' own top-level calls says otherwise. Why:
  LuminPack's `CharacterSaveData` took 3.3 µs against 2.5 µs summed, but the thirteen holder calls back to back took
  3.3-3.4 µs too, and with a quarter of the elements (all of the data in L1) the gap stayed at 26 %: it is the larger
  hot code (instruction cache, predictors), so shrink the code each element runs. Cumulative types (one member more
  each) charge that cost to whichever member comes last, in either order.
- Mark every small helper a read or write path calls `AggressiveInlining`, even one whose arguments are constants
  and that looks certain to fold: in a large method the JIT's inliner gives up on it. `NinoLanes.Paired`, called
  with constants in the AVX2 group loop, stayed a call per load and spilled the vectors around it: AVX2 writes took
  twice as long as SSSE3's. Look for such calls in the Tier1 listing of every ISA a path takes (`--asm`, with
  `DOTNET_EnableAVX512=0` and `DOTNET_EnableAVX2=0` too). A constructor counts: `NinoRun`'s five-field
  constructor stayed a call in 11 methods of the benchmark suite (`SimpleTest`, ProfileV2's members) until marked
  (#355 PR 3, `asm.py compare`).

- Reuse dictionary values by looking up the key between the cursor reads of the two items.
  `NinoDictionary.RefillEntries` shares that lookup and its collision checks between the cursor and reader paths.
  The original cursor merge in #347 (`NinoDictionary.MergeCursors`) moved every pairing of
  strings, UTF-8 strings, raw values and blocks into an existing `Dictionary`, the position and the end in registers,
  the value read over the current one through `ReadAt` with the compare its only call.
  `Reader.RefillStringPairs` handled raw keys and strings in the earlier measurement. The general merge's
  value formatter read through the caller's reader copy in memory and called `ReadStringOver` and then `SameLatin1`
  per value. In-process timing loop (`benchmark`): a pooled class holding only a 10-entry `Dictionary<int, string>`
  139-162 ns against main's 183-213 and rc.7's 178-198; and store a value read over the current one back only when it
  differs (no write barrier per unchanged string): 123-156 ns. On runners `NinoDeserializePooled` took 0.83-0.92 of
  main's time on every CPU (.NET A/B run 41576130603, 12 rounds a job) and 0.96-1.00 of rc.7's on x64, 1.04 on
  Neoverse-N2, where neither the string compare below nor `CopyPairs` out of line moved it (1.005, 1.007 against a
  1.000 floor, run 41593418245; `CopyPairs` out of line made `NinoNodePooled` 1.033). How the refill
  copies its `Reader` and the refill probes that were withdrawn: [jit-collections.md](jit-collections.md),
  "Dictionary refill".
- Compare an unchanged short string read into an existing object inside the out-of-line `ReadStringOver`, never in
  the inlined `Reader.ReadString(current)` nor in a loop: `NinoStrings.TryReuseShortLatin1` (one-byte Latin-1 header, length, the chars
  widened eight at a time and compared) before `NinoStrings.Read` saves `SameLatin1`'s call (`Ascii.Equals`); 1,000
  objects with a short name read into existing ones took 6.9-7.5 us against main's 11.1-11.5 and rc.7's 9.9-11.4,
  `NinoDeserializePooled` 223-271 ns against main's 251-268 and rc.7's 224-273 (in-process timing, `benchmark`); on
  runners 1,000,000 shuffled items read into existing objects in 0.53-0.86 of main's time and 0.56-0.95 of rc.7's on
  every CPU (runs 41534216283, 41576130603). The
  same test inline in `ReadString(current)` pushed callers past the inlining budget (the `Lazy<string>` read left
  `Reader.Skip` a call, 7 stack accesses to 22) and read the pooled class in 277-295 ns; inlined into
  the former `RefillStringPairs` loop it made that loop slower (a pooled class with only the dictionary 179-206 ns against
  139-162, `NinoDeserializePooled` 275-307); added before `RefillStringPairs` existed, the dictionary merge's general
  loop, which reads each value through `ReadStringOver`, read the pooled class in 284-293 ns against 256-265 without it
  (round 123).

- Store nothing a read into an existing object leaves unchanged: generated code stores a string member only when
  `ReadString(current)` returned another string (fields and auto-properties, `MemberModel.PlainStore`; a setter with a
  body is still called). Each store into an existing (often gen2) object is a write barrier call, and on Neoverse-N2 it
  was the last part of `NinoDeserializePooled`'s gap: 1.04 times rc.7 before, 0.926 times the head without it on that
  CPU (.NET A/B run 41616438646, 20 rounds, MemoryPack 1.000), 0.967 times rc.7 after (Xeon 8573C 0.871, 6975P 0.861;
  run 41621699299). The same run priced `ReadBool`'s 0-or-1 check there: 1.001, nothing to win by weakening it.
  A run's kernels do the same for a property (`NinoPropertyAt`), and only where both accessors are automatic
  (`INinoProperty.Automatic`): a setter with a body must run. 100 held objects of six string properties 7,096 -> 4,796
  cycles (main 7,178; local M4). Such a property needs no second sizing before its write either, as it is the memory
  the first one read; a getter with a body does (#481).
- Never reach a value of its own through an offset the JIT cannot see as a constant while it imports
  (`Unsafe.AddByteOffset` with a member type's `default(...)` offset): a local reached so is address-exposed and stays
  in memory. Give the item that is the whole value a member type without an offset (`NinoWhole`). Evidence: each
  string property read into a run went to the stack through a checked write barrier, was loaded back and stored with
  the real one: 15,827 -> 13,832 cycles for 100 new objects of six string properties, 11 checked barriers -> 1 (main
  14,017; local M4).
- **Write a helper whose result is an argument as one `return` of an expression with no call in it** (the BCL's
  intrinsics are none). Why: the JIT puts such an inlinee's expression where its result is used, so it runs after
  whatever the caller evaluates before it, the allocation of a `new` included. A second `return`, a call that is
  inlined in turn (its `this` is the address of a field) or a call that stays makes statements that run before the
  whole expression, and what they form lives over the allocation, on x64 on the stack. Evidence (claude/node-walks),
  `new LinkedListNode<int>(items.Load(i))` an element on x64: 20 instructions and no stack access where `Load` is one
  `Unsafe.ReadUnaligned` from a reference it keeps, 22 and 2 where it asked its reader for the place.
  `NinoUnsafe.Read<T>` has two returns, so it is not for this use.
- **Let nothing but one object live across a cold call of a method that every write inlines**, and have the call leave
  the rest in that object. Why: a local that lives across any call takes a register the method then saves and restores
  on every path, on x64 with a second push to align the stack. Evidence (#587): the writer's growth (`Writer.Ensure`
  now) kept its position over the call that grows the buffer; left in `NinoArrayBufferWriter.Index` instead, the
  top-level write of a `Version` lost two pushes and two pops, and went from 1.25, 1.33 and 1.09 of the base's time to
  1.11, 1.11 and 1.04 (Xeon 8573C, EPYC 9V45, 9V74; runs 52490327832 and 52501728093). A struct passed by value is such
  a local too: `NinoDirect.WriteFixed` writes a block from where it is, since `Serialize`'s copy was promoted into five
  registers which every write then saved for the growth's sake: a block of 15 bytes took 1.06-1.40 times as long on .NET
  8, and one with a nested block now takes half of the time there and 0.44 on .NET 11 (#638; local M4). The test in
  front is the kind's `static readonly` field: on `default(TFormatter).FixedSize`, a call, both arms were imported.
  Behind such a call read the object's fields again where they are used, not back into the locals the test read: the JIT
  chooses one register for a local from its first store to its last read, a saved one if a call lies between, even where
  the path through the call stores it anew. The array and the index as locals took two saved registers more than both
  fields read twice: 62 instructions and 6 stack accesses against 59 and 4, on x64 55 against 49 (.NET 11).
  A value the call returns takes such a register as well, where the path beside the call makes it too. So let the cold
  call finish the job and return nothing (`NinoDirect.GrowAndWriteNull`). Evidence, the null of a class inlined into
  its top-level write, cycles over main's on Arm64 and on x64 under Rosetta (local): with the growth returning the place
  (`Reserve`) 0.95 and 1.29, and the write of an object that is not null saved two registers more; with the growth
  writing the byte 0.77 and 0.89, no register more. The whole null write in a call, where 911776ed8 had put it for its
  callers' size alone, 0.91 to 1.08 and 1.30 to 1.49, and 1.13 to 1.48 of main's time on three runner CPUs (run
  53030401559): time such a move before it lands.
- **Ask one predicate at every entry point whether a value's size is known before it is written**
  (`NinoSized.Applies`), and write such a value straight into its result array. Why: the thread's buffer costs a small
  value its rent, a copy and a `try`/`finally`. Evidence: an intercepted `DateTimeOffset` went through the buffer
  because `NinoDirect.Serialize` asked only `HasSizedWrite`, where the call that is not intercepted also asked for a
  block; with one predicate its top-level write is 71 bytes of x64 instead of 686, and 0.53 of the time (Rosetta), 0.62
  on a local M4; a closed generic struct 57 bytes instead of 696. Its runner times are still open.
- **Count the taken branches of a small write when its instructions do not explain a time.** With "No PGO data" the JIT
  may leave the blocks in source order. Seen in that buffer path: two forms of the same work, 27 cycles each by
  llvm-mca for Zen 3 and Zen 4, which counts no taken branch, had 1 and 7 taken branches on the way, and the second
  took 1.2 ns longer on EPYC 7763 and 9V74 and the same on Neoverse-N2 and Xeon 6975P (run 53087273356). The branches
  are what was left after the rest was ruled out, not a measured cause.
- Leave the buffer's length in the array, not in a field beside it as well (dropped, #587): one load less at a writer's
  creation and flush measured 0.88 to 1.05 of the smallest writes without a pattern by CPU (run 52501728093), for a
  second field every change of the buffer has to keep right. Telling the position from the cursor took the same load
  away without one.
- **Compare the smallest top-level writes (`Version`, `EmptyIntList`, `NullableStruct`) on x64 runners after any change
  to `Writer`, its flush or its growth.** Why: they are 1.5 to 3 ns, so a push, a pop or a load that waits for another
  shows there first and in every small message, while an M4 showed 0.1 ns.
- **Expect no tail call from a method marked `NoInlining`**: the runtime refuses the implicit one, so
  `return Other(...)` at its end is a call, with a frame around it. Seen in the listings of `Writer.WriteMediumText`:
  the overload without the attribute ended in `tail.jmp`, the one with it in `call`.

## Tests that must fold

- Keep the built-in string formatter type test directly in the inlined collection writer. Widening the
  test to also query the optional reference cursor made Arm64 Tier1 import five dense `WriteEach` calls
  into the LogEvent and SimpleClass collection writers. Restoring the test recovered their 11 stack
  accesses and the 7 and 38 accesses of `LogBatch.WriteMembers` and the SimpleClasses write.

- Test each fixed-size read kind through its readonly `NinoKind<T, TFormatter>.Kind` field in the
  collection reader. Keep optional cursor queries for reference-free values in the outlined fallback.
  With the kind held in a local, the JIT could import fallback branches before folding it. In the
  Linux x64 Tier1 listing for `ImmutableSortedDictionary<int, int>`, the direct tests reduced
  `Deserialize217` from 367 bytes and 18 stack accesses to 232 bytes and one stack access.

- Keep a fresh reference slot's null check a value comparison in `NinoRecycler.Discard`. The by-reference
  `NinoUnsafe.IsNull` introduced by 61694e6bc still serves value types, including nullable slots. Taking a known-null
  reference local's address obscures it during inlining. The #355 SimpleClass listing added `RecycleCore` to
  `__ReadTop`, `__ReadBodyFresh` and `__ReadBodyFreshInline`; check those callers for the fresh-slot fold.
- Skip the generated top-level read's context release where every member proves `PreservesReadContext`, the
  same proof that skips a region's context merge. Keep the release for a context-capable member, collection body
  or tracking type. The #355 listing imported `NinoReadContext.Return` into `SimpleClass.__ReadTop` alongside the
  expanded collection reads; check the whole caller's stack accesses against main.

- Write a platform test that must fold as `A || B || ...` at each site, each operand a branch-free property (a
  constant or one `static readonly` field), never as one property whose body has `||`: the inliner gives a property
  with several returns a temporary, so the branch folds only after struct promotion was decided. Evidence: with
  `NinoUnsafe`'s 32-bit gate as one property (`Is64Bit || X86Base.IsSupported || WideAccess.Unaligned`), x64 read a
  24-byte struct with three `vmovsd` pairs instead of `vmovdqu` + `mov` and a 16-byte one with six `mov`s instead of
  two `vmovups`; written `Is64Bit || IsX86 || Unsafe.SizeOf<T>() <= 4 || UnalignedWide32` at each site, the x64
  listing was identical to main. A `|` of a constant and a field does not fold either: R2R x86 kept the field load
  and its class-init helper call. A `|` of constants alone in one `return` does from .NET 10 on, as the inliner puts its
  value straight into the caller's branch: with `NinoKind<TFormatter>.RawOrStrings` (three type tests) the callers that
  read maps with string keys have the sizes and stack accesses they had with the tests written out (308 bytes and 3, 304
  and 8, 344 and 8, Arm64 FullOpts), and unoptimized code keeps the tests' slots out of the caller's frame
  ([vectors-checks.md](vectors-checks.md), "Keep a path of its own"). Only the budget pays for it: the arm not taken is
  inlined before the branch folds, where a test written out folds while it is imported (16 inlines past the budget in
  the read of a frozen map of string keys instead of 7, Arm64 Tier1; 12 of them in code that never runs).
  .NET 8 folds such a property only after it has marked the locals whose address a call takes, so write the tests out
  where a body's own reader hangs on them: asked through the property for raw keys too, a body holding a
  `Dictionary<int, string>` had 201 stack accesses there instead of 82, and a top-level read of one 95 instead of 37;
  written out in `NinoDictionary.Read` they are back at 83 and 37 (Arm64 Tier1; more tracked locals,
  `DOTNET_JitMaxLocalsToTrack`, changed nothing). List such a change on .NET 8 too: on .NET 11 both forms look alike.
  In an argument of an inlined method, join two constants with `|`, never `&&` or `||`: those compile to branches,
  so the argument is a temporary and the callee's test folds only after loop inversion. The link of raw sets
  (`HashLinks` now) passed `!(typeof(T).IsPrimitive | typeof(T).IsEnum)` at first; with that and an inlined
  `NinoNullable<T>.Equals` its
  Windows x64 loop went from 33-36 instructions and 9-10 stores a value to 28 and 5 (Linux 29 and 5; #587). A literal
  is better still: ask once around the loop and pass `true` or `false` in each.
- Ask `typeof(T).IsPrimitive` in a `static readonly` field read before the loop (`KeyKind<TKey>.Integer`), never in
  the loop or once per collection, and list a loop that gains a question about its type on .NET 8 as well as on
  .NET 11. .NET 11's JIT folds `IsPrimitive` and `IsEnum`; .NET 8's folds `IsEnum` only and calls
  `RuntimeTypeHandle.GetCorElementType` for the other. Evidence (#587, Arm64): the raw sets' link asked per value had
  the right .NET 11 listing and passed every test, and on .NET 8 raw sets of 32 to 1,000 values read at 0.25 to 0.58 of
  main's speed (local). Asked once per set they were back at 1.00 to 1.34, but `int` sets of up to 16 values still lost
  2 to 8 ns; read from the field they lose nothing (the link of `int` sets 283 -> 260 instructions, one call fewer), and
  the .NET 11 listing is the same. Native AOT folds no such field and keeps both loops. The field of a generic class is
  a constant for exact types only: over a type that holds a class the shared code asks the runtime for the class's
  statics at every use. Put `!RuntimeHelpers.IsReferenceOrContainsReferences<T>()` in front of it, both in the branch
  itself and not in a property: what a property answers is known once it is inlined, and by then the arm not taken was
  inlined too (222 inlined calls in the link of a set, 93 with the fields).
  Where an inlined helper asks it so that Native AOT has a constant too (`NinoRuns.KeyOf`), ask under
  `#if NET10_0_OR_GREATER` and let .NET 8 read the field: there each test of the answer was a call, three for a row.
  Evidence (claude/polymorphic-ahead, local M4, .NET 8, instructions an element): four `(Base, int)` read 388 -> 357,
  one entry of a `Dictionary<int, Base>` read 1,349 -> 1,119 and written 789 -> 586.
- Give a loop that small collections skip no small BCL method to call: .NET compiles what the first calls skipped as
  cold, for good, and in cold code `double.GetHashCode` and `double.Equals` stay calls. Evidence (#587, M4, .NET 11,
  main's cycles over ours, new; in place): `HashSet<double>` linked two values at a time read 32 to 1,000 values at
  1.13 to 1.36 in a process that read only such sets, but 32 at 0.93; 0.86 and 1,000 at 0.80; 0.78 in one that read
  sets of 1 to 8 first (about 55 instructions a value instead of 35). Linked one at a time, from the first value on,
  it is at 1.01 to 1.17, and at 0.95 to 1.14 after small sets. Integers compare without a call and lose nothing. Time
  such a loop in both kinds of process.
- Tell a shared loop what a formatter's body does by a marker interface tested in the `if`
  (`typeof(INinoCursorBody).IsAssignableFrom(typeof(TFormatter))`), not by a new flag in `NinoKind<TFormatter>.Traits`,
  where the path not taken is a loop: Native AOT does not fold that `static readonly`, so it keeps both loops for
  every type. And write a helper with one caller out in that caller when the code is generic over a class: ILC compiles
  each generic method called there once more per type, even one it inlines or one behind a test that folds. The deep
  run's loop as a helper added 50 and 56 KB to the benchmarks' AOT code in two forms, written out 17 KB (1.0 %, #587).
  The same holds for a small arm inlined in many places: a test of the formatter's type in front of the field, per item
  of a composite, took 0.30 MB of 7.36 off a program of 19 types and left the JIT's listings as they were (no test at
  all is better still: [dispatch.md](dispatch.md), "A capability is a member"); and `typeof(T).IsValueType` in front of
  `NinoKind<T, TFormatter>` in `NinoDirect.Write` 33 KB, since ILC reads that test where it does not read
  `IsReferenceOrContainsReferences<T>()`. A lookup over `T` that stays (`typeof(T)` is one) gives each instance shared
  over classes a dictionary entry, for which ILC keeps a body that every caller inlined (24 of `NinoDirect.Write`, 82
  KB; #638).
- Choose a formatter's path on .NET 8+ by a test of its type (`typeof(IMarker).IsAssignableFrom(typeof(TFormatter))`,
  for raw formatters `RawFormatter.IsMarked`; folded while the call is imported), not by a `static readonly` field read
  through an inlined method (`RawFormatter.Is<T, TFormatter>()`), when the path not taken touches a struct's fields: the
  dead path is imported, and its field reads and writes decide struct promotion before the branch folds. Watch
  `Nullable<T>` most: a `T?` local promoted to its fields is joined again through the stack to be returned or copied, a
  store-forwarding stall (a load spanning a byte store and a dword store). Evidence: `NullableFormatter.Deserialize`'s
  non-raw path (`GetValueOrDefault`, `value = item`) kept `NullableTest.NinoDeserializeNullableStruct` (12-byte
  `SimpleStruct`, Pack 4) at 9.2 ns on a Xeon (Emerald Rapids) with the read itself in two registers; with the test
  folded at import, the case is two loads, a shift and `rax`/`rdx` (1.0 ns; MemoryPack 1.3). Any other field access of
  the `T?` promotes it too: a null read passes the value held to an out-of-line recycle helper
  (`NinoRecycler.DiscardNullable` today, which reads `HasValue`) only
  when `NinoRecycler<T?>.Handler` is set, copying it only there (copied before the test, every null `Guid?` field
  was loaded and stored to the stack), and the end-of-data path throws instead of calling the `Nullable` constructor.
  Keep `Reader.ReadNullableRaw` small: inlined into every nullable member, its first form (a `MayRecycle` test of
  three fields, a second null path) used up `ProfileV2Formatter.ReadBody`'s inlining budget, which then called
  `NinoUnsafe.Read` and the word constructor. Find such a cause by removing paths one at a time and dumping the case (a scratch program
  of the same shape stayed clean, so the cause was in Nino's code, not the JIT's handling of `T?` itself).
- Leave `NullableFormatter`'s path for a `T` that is not raw as it is (`TryReadPresent`, `T item =
  value.GetValueOrDefault()`, the body, `value = item`; the write: the flag, then `GetValueOrDefault()` to the
  body): once the body of `T` is inlined (`audit-generated-code`, references/write-paths.md, "The write body's
  methods") the copies are gone from the machine code. Evidence (x64 Tier1, `ManagedStruct?`, a7a4af24): the array
  read loads only the reference it may reuse (`mov r13, [r15+0x08]`) and stores the flag and the three fields into
  the slot, one write barrier an element; the top-level read builds the value in registers and stores it into the
  return buffer field by field, with no load of the whole (no stall). Reading in place through
  `Nullable.GetValueRefOrDefaultRef` would take the address of that local and keep it in memory, so it was not
  built. The cost was the out-of-line body, which took the reader's address: look there first when a `T?` of a
  managed struct is slow.
- A JIT-time check made of several helper calls is one `static readonly` field instead (`NinoElements.Traits`,
  `NinoBlockPlan<T, TFormatter>.Size`): one load, nothing to inline. So is what a virtual property of
  `StructFormatter<T, TFormatter>` answers from a generic method (`IsSized`): in code shared over a class .NET 8 does
  not inline a property that calls one, so each value pays the call and the branch it should have removed is compiled.
  Evidence (#348, local Arm64 cycles over main 94bbf9f15, .NET 8): `NinoSerializer.Serialize` of an
  `(int, string, Guid)` 1.25 with the call in `Sized`, 1.00 with the field.
  Read the field itself in the `if`: .NET 8 drops an arm while importing it only where the condition is a constant
  there (an intrinsic, `BitConverter.IsLittleEndian`, an initialized `static readonly` field), not a property's result
  or a `bool` local. An arm it imports takes the address of the caller's `T?`, which then stays in memory. Evidence
  (M4, .NET 8, a new `decimal?`, a type the test rules out): `NullableWords<T>.Applies` as a property over the sizes
  61.4 → 67.5 instructions and 9.1-9.4 → 11.3 cycles, as a field 61.5 and 9.15; .NET 10 ran 3 to 4 instructions more
  without losing cycles, .NET 11 none. Time such a test on .NET 8 and 10 with the types it rules out.
  A dead arm spends the inlining budget too, and what is then left a call is the code that runs, the last in the
  method: for one `(int?, Base)` .NET 8 inlined 493 calls into `NinoItems.TryWriteRun`, most of them the loop of a key
  that type has not, and called `WriteValues`. Instructions with the test behind an inlined call, with the key's field
  in the `if`, and before there was an arm: 553, 493, 491 (.NET 11: 317, 282, 277; M4, claude/polymorphic-ahead).
  The arm of the cursor form had the same cost for two values: a `Dictionary<int, (int?, int)>` 390 with its test a
  call, 354 with a field over the two formatters in front (`NinoItems.Formatters.HaveItem`). Such a field does not replace
  the tests of the classes: without them `(Base, string)` paid the look-up and the call again, 754 for 699.
  So count a shared loop that takes a new type on .NET 8 too, in rows of 3 and 8: at 1,000 elements and on .NET 11 it
  shows less or nothing. Evidence (reads through `NinoItems.ReadMixed`, instructions an element, .NET 8: the common
  loop before, the pairs' loop with its tests in `bool` locals and a property, then as fields in each `if`): eight
  `(Sealed, int)` 398, 464-475, 356 (at 1,024: 332, 369, 275); eight `(int?, int)` 72, 190, 75, so two values without
  a reference stay in the common loop (`NinoItems.HasReadRun`).
- Read a generic class's `static readonly` on the path every call takes, not only in an arm that may run for the first
  time after Tier1. Why: the JIT folds the field and drops the class-init check only if the class is initialized when
  it compiles the method, and it never compiles a Tier1 method again: the arm keeps a helper call and a load per static
  for good. Have one field hold every fact, too. Evidence (M4, .NET 11; members null until Tier1, then present; main →
  `NullableWords<T>` with one field a direction): a new `DateTime?` 96 → 57 instructions (14.5 → 7.7 cycles), `Guid?`
  73 → 66 (14.9 → 11.6), a class of eight `T?` members 642 → 486 (91 → 69). What is left is that field, still read in
  the present arm only: a trial that read it on every path of `Reader.ReadNullableRaw` took the `DateTime?` in 39 (not
  landed), one that ruled out the 8-byte `T?` by size first the class in 413 (56), but slowed .NET 8 (the bullet
  above). Writes were worse off: `NinoLayout<T>` was asked in the present arm alone, so a process whose first objects
  held only nulls ran the layout's whole plan for every later value, 92 to 98 cycles and about 600 instructions an
  object of eight `T?` instead of 18 and 128, for good. `Writer.WriteCursorNullableRaw` and its neighbor read the class
  first (`EnsureLayout`), which costs nothing once compiled (#587). Time a nullable or optional member this way as well
  as present from the start.
- List and time a kernel on .NET 8 and 10 too: the benchmarks run on .NET 11 only, and none of these showed there (M4,
  the block kernels):
  - .NET 8: `bool write = typeof(TDirection) == typeof(NinoWrites)` in a local is no constant (43 → 189 cycles for a
    run); the `typeof` test inside each ternary folds. Ternaries assigned to `out` parameters became branches with
    stack traffic.
  - .NET 8: `BitOperations.TrailingZeroCount` and `Log2` of constants ran at run time (31 to 49 instructions).
  - .NET 8: a vector intrinsic whose immediate is computed is a call (2 to 3.4 times the time): pass a literal, a
    constant argument, a `static readonly int` read in place, or a `switch` with constant arms.
  - .NET 8: a parameter used as the loop variable kept the loop's test at the top (3 instructions, 6 cycles a round).
  - .NET 10: an empty constant loop with a call in it kept its saved registers. Write `if (Start > 0)` around it (12
    instructions, 26.4 → 21.1 cycles). .NET 8 did the same for a loop of one round with a cold call.
- Put the constants every JIT knows in front of `RuntimeFeature.IsDynamicCodeSupported`: it is a constant to NativeAOT
  only, and with it first x64 kept 18 to 34 instructions of a branch the next operand ruled out (`WritePacked`,
  `AdvSimd.Arm64.IsSupported && Plan.PrefixVectors && RuntimeFeature.IsDynamicCodeSupported`).
- **Ask whether NativeAOT compiled the code through `NinoCompiler.AheadOfTime`, and keep there what a type does not
  need in calls.** ILC folds a `static readonly` field only of a class it can run while it compiles: none of
  `NinoLayout<T>`'s (reflection), so the clearing of padding, the conversion and the checks stood inlined in every raw
  read and write, and in every dead arm with one. Behind `NoInlining` twins `Nino.AotTests` lost 12 % of Nino's
  instructions (3.94 to 3.46 million, 21,000 calls) and 9.5 % of its binary; a struct with padding pays one call (#650).
  It is a field of a class with nothing else, which ILC computes, initialized by `NinoLayout`'s static constructor:
  the property `RuntimeFeature.IsDynamicCodeCompiled` read in the write folded for ILC too, but .NET 8 left the
  getter's calls and a class check in the write of a padded struct (21 instructions and 4 calls more).
- Count what a loop keeps across its calls: x64 (SysV) has five registers for it, Arm64 ten. The owner, the element, the
  count, the position and the room fill them; a sixth value sends the position through the stack for every element, and
  each element then waits for the last one's store. So a loop's method takes the free bytes and the owner and returns
  what is left (`NinoItemRuns.WriteItems`, `NinoRuns.WriteBodies`), never the caller's `ref Writer`, and a body steps the
  cursor between its fixed stores and the copy that may be a call (`BodyEmitter.EmitBoundedStores`): stepped before the
  stores, the old and the new position both live across the call. Evidence (#587, `Events` write, x64 Tier1): 262
  instructions with the position and the room stored and loaded for each element, 158 with no stack access.
- Write a small collection in the one call that finds its storage: a loop behind a second call is paid by every
  collection. A dictionary's pairs of strings and scalars run in `NinoDictionary.WriteItems` itself (`IsPlain`, the
  loop inlined from `NinoItemRuns`); pairs of tuples or structs keep the loop's own method, whose inlining budget they
  need ([dispatch.md](dispatch.md), the item loop by address). Evidence (#587, probes on six x64 runners, four processes a
  side): `LogBatch` write 0.86 to 0.90 of the time with the second call, `TolerantClasses` 0.90 to 0.96, `SimpleClass`
  0.90 to 0.96, `RpcCall` 0.91 to 1.02. An outlined body that takes and returns the free bytes instead of the writer
  (`NinoOutlined.Write`) gave `TolerantClasses` another 1 to 3 % and nothing to the others.
- Do not buy a register with a dependency. Taking the start back from the new position (`start = end - size`) also
  emptied the loop of stack accesses, and was slower than the spill: every store's address then waited for the length
  of the element's array, two loads away. `Events` write took 1.12 times as long on Neoverse-N2 in all six rounds, where
  the spilled version had been level, and 1.07 to 1.11 on three EPYCs. A listing counts instructions, not what they wait
  for: for each store in a loop ask what its address needs, and time every variant, a one-line one too, before it goes
  to the runners.
- Keep the loop over a small base's values in a row inside the collection's write (`INinoWriteCases.IsSmall`: up to eight
  raw bodies). One loop for all is right for its source, but a call to it is paid per list: 80 lists of one or two
  commands (`LockstepFrames` write) took 1.10 to 1.20 times as long on EPYC and Neoverse-N2, a third of the time in that
  loop. `NinoItemRuns` has the loop once, inlined by both ways into it.
- Put the test that removes a branch in the `if` itself and make it ask about a type: `typeof(TFormatter) ==
  typeof(X)`, `typeof(T).IsValueType`, `!RuntimeHelpers.IsReferenceOrContainsReferences<T>()`, in front of any test that
  is a property, a `static readonly` field or a local. Why: only these fold while the branch is imported, in shared
  code too. Behind the others the dead branch's calls are inlined first and take the budget, the locals and the depth
  (20 levels: the write of a tuple in a list held by a class starts at 15) of the path that runs. Evidence (#348, local
  Arm64 cycles over main 94bbf9f15): with only `FixedSize<T, TFormatter>() >= 0` in front of `NinoSized.Serialize`'s
  block branch, `NinoScratch.ToArray` became a call in the regular write of an `(int, string)`, 1.08 on .NET 10 and
  1.13 on .NET 11; with the reference test first, on par. Testing `NinoCursor`'s strings by `typeof` instead of
  `NinoKind<TFormatter>.IsString` took the regular write of a `Tuple<int, List<int>>` from 1.13 to on par, and an array
  of 32 of them on .NET 8 from 403 to 265 cycles. The list's test for string elements behind such a property spent 300
  inlines on the dead loop in a list of a class with two strings (`NinoKind.ItemRows` asks it now, below). Where no
  type tells the arms apart, write the call once and choose its arguments (`NinoPropertyAt.UnsafeRead`): a call in each
  arm counts every method in it twice against the locals. In a path that nests, every level pays for its dead arms
  again: the block arm of `NinoRuns.Write` behind `NinoKind.Stride<T, TFormatter>() > 0` alone, which folds only once
  it is inlined, spent 60 to 75 inlinees a level, and the write of a `List<List<string>>` in a class ended in calls.
  With `typeof(T).IsValueType` in front of it here and in `NinoCollections.WriteSpan` and one level less in front of
  the loop, `NestedStringLists` went from 8,496 to 5,263 cycles (local M4); the levels that were left, a hook for each
  list, went later (jit-collections.md, "Send a row through its elements' own loop").
  An address the dead branch takes counts too: once a branch imported that way calls an instance method of a struct
  out of line, or passes a local by `ref`, that struct or local lives in the stack for every type. Evidence
  (`NinoReads.Next`, claude/lead-hashes, M4, .NET 11): with `NinoKind.Of<T, TFormatter>() == Slot` in front of the
  call of `ReadChunk()` its reader went through the stack for all elements; with
  `!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && NinoKind<T, TFormatter>.Kind == Slot` written out, 1,000
  `(int, int?)` without a null read into a `ConcurrentStack` in 14,493 cycles instead of 15,421, into an
  `ImmutableQueue` in 14,505 instead of 16,004, and x64's chain read of `long` went from 112 instructions and 32 stack
  accesses to 87 and 15. A copy of the reader in a local of the loop changed nothing, and handing it to the call by
  value and back slowed the types that take the branch (1,000 `Guid?` 1.06 to 1.16 of the base).
  .NET 8 does not fold the reference test on import: `RuntimeHelpers.IsReferenceOrContainsReferences<T>()` is a call
  there, constant once it is inlined (.NET 10 and 11 fold it). `!IsReferenceOrContainsReferences<T>() && Kind == Raw`
  still drops the raw arm for every other kind, and keeps all the `else` arms for raw values. Where an `else` follows,
  let the reference test leave in an `if` of its own and test the `static readonly` field alone behind it. Evidence
  (`NinoElements.WriteBlock`, #638, M4, .NET 8 with its default PGO): an `int[1,3]` to a foreign buffer writer ran 218
  instructions with the `&&`, `WriteAll` and `WriteOneByOne` inlined into an arm it never takes, and 177 with the two
  tests apart (25 and 20 cycles). Without PGO both ran 251: check a doubtful case in both modes.
  A property of the formatter that asks the same test is not the test: behind `Fixed`, a pair's and a value tuple's
  block arm was inlined for types that never take it. Written out in the `if`, a `KeyValuePair<int, string>` to a new
  array took 304 instructions instead of 368, an `(int, string)` 303 instead of 378 (#638, .NET 10, the smallest
  caller); the class tuples kept the property: written out, the test cost them 9 to 22 instructions.
  The caller's `ref Writer` is such an address: `NinoFlat.WriteSealedRow` chose between two writes of a row by
  `FixedBytes == WriteSpace`, two inlined getters of one struct, and the arm that never ran kept the whole writer in
  memory: `BclArray32`'s caller had 887 bytes, 64 stack accesses and 8 calls on x64. With the marker in the `if`
  (`typeof(INinoFixedBody).IsAssignableFrom(typeof(TLayout))`, which folds while it is imported) it had 525, 9 and 6.
  An arm that runs only for longer runs costs a lone value as much, so a loop behind a call has to pay for the types it
  takes at 1, 3 and 8 elements too: `NinoItems.WriteMixed(..., ref writer)` took one `(int?, int)` on .NET 8 from 248 to
  300 instructions and three from 99 to 122 each, its caller from 8 to 78 stack accesses, and 1,000 ran no faster
  (29.7 and 30.8 instructions). Two values without a reference therefore stay in the common loop before .NET 10
  (`NinoItems.HasRunLoop`); on .NET 11, where 1,000 take 0.45 of the cycles, one costs 1 % more instructions (M4,
  claude/polymorphic-ahead).
- Decide "copy memory" against "convert" by a `static readonly` computed before Tier1 (`NinoLayout<T>.IsCanonical`,
  `CopiesAsIs`, `HasPadding`, `Size`), so the common platform (64-bit CoreCLR) pays nothing and every other one adapts
  to it (the owner's rule: 32-bit adapts to 64-bit, never the reverse). Prove it with JitDisasm of a scratch program
  that calls the array, list and value paths in a loop until Tier1 (`DOTNET_JitDisasm='P:* Nino*:* NinoGen*:*'`): no
  `NinoLayout` field or call is left (`NinoLayout<T>.Size` compiles to `mov eax, 32`, `CopyToWire` to a tail jump
  into `NinoMask.Copy`), for `Vector<int>[]` and raw structs holding tuples alike (round of the Vector<T> layout).

- Put a rare path of an inlined formatter (a single tuple's or pair's chain write) in a `NoInlining` method that takes
  the value by value, behind tests the JIT folds in every instantiation (`RuntimeHelpers.IsReferenceOrContainsReferences<T>()`,
  `typeof(TFormatter) ==`), with any cached flag read inside that method. Why: where a gate is a static field the JIT
  cannot fold (`Fixed` in some callers), the path is imported whole. Taking `ref value` of the parameter, even on
  that cold path, kept every caller's copy in memory. The test and the call alone took the budget of the top-level
  write. A static read in code shared over a class is a runtime lookup per value. Evidence (#463, asm.py Arm64): an
  inlined `NinoItems.TryWriteInline` took `KeyValuePairs` and `FiveTuples` from 9 to 35-39 stack accesses. Out of
  line with `ref value`, still 9 to 39. By value with a cached flag, still 9 to 39 (19 more inlinees). With the folded
  reference gate, no method worse. A `(T, int)` over a class item called `CORINFO_HELP_GET_NONGCSTATIC_BASE` per
  value until the flag moved into the out-of-line method. Where such a path stays inline, copy the parameter into a
  local inside the branch and pass that by `in`: the value tuples' block branch, `WriteItems(in value, ...)` behind
  `Fixed`, kept every tuple with a string in memory too. With the local (#348, local Arm64 cycles over main 94bbf9f15,
  .NET 10): `(int, string)` 0.82, `(int?, string)` 0.86, five items 0.87, with a `Guid` 0.93; the x64 listing of the
  first went from 11 to 7 stack accesses.
- Name a type test that several methods ask in one property with a single `return` and its parts joined by `|`, and
  write the types out in it. From .NET 10 on the JIT puts such a constant into the caller's branch as it inlines the
  property; a `||`, or a property with one inside (`NinoKind.Strings`), leaves a temporary that folds too late. Evidence
  (`NinoKind.ItemRows`, asked by `NinoRuns.Read` and `ReadReferences`, Arm64 Tier1): with `|` every read of arrays and
  lists on .NET 10 and 11 kept its stack accesses and calls; with `Strings | ...`, with `Strings || ...`, and with the
  test and its loop in one helper that returns whether it read, a `string[]` read into a held one went from 8 to 25
  stack accesses and from 9 to 14 calls. .NET 8 folds none of them in time: there the `|` form has those 27 and 14 as
  well, and local times of 2 and 16 strings moved no more than those of identical .NET 10 listings did.
- Never share a path between two methods by ending the smaller in the larger where reads nest: unoptimized code (Debug,
  and Tier0 in users' processes) keeps the larger one's whole frame at every level. Evidence: with
  `NinoRuns.ReadReferences` ending in `Read`, a `List<SelfArrays[]>` that holds itself reached 352 levels on a 512 KB
  stack instead of `MaxDepth`'s 512 (`SelfNestingCollectionTests`).

## Locals, listing size and arithmetic

- Keep normal setters for ordinary auto-properties. The #355 backing-field variant used `UnsafeAccessor`
  on .NET 8+ for writable compiler-generated fields, after the existing formatter read completed. Against
  `f83f31733`, Arm64 FullOpts kept the same write-barrier count in SimpleClass and grew `__ReadBodyFresh`
  from 2,504 to 2,512 bytes. Twelve alternating in-process pairs gave SimpleClass and NullableObjects
  1.035 and 0.989 times the base, with A/A at 1.047 and 0.941. The existing setters already inlined.
- Keep the slot check in the generated body of a new instance (`__ReadBodyFresh`, or `__ReadBodyFreshInline` where
  that only calls it) even when its forwarder already proved the slot empty.
  In #355, omitting it for callback-free formatters reduced the Arm64 FullOpts SimpleClass body from 2,872 to
  2,868 bytes. In two local alternating runs against `f8d554873`, NullableObjects took 1.112 and 1.181 times
  the base time, with bytes and allocations unchanged. The method that has the statements needs the branch, for the
  profile it gets at Tier 0; one that only calls it needs none (`audit-generated-code`, `read-paths.md`).
- Keep the deferrable allocation inline in `NinoObject.ReadBody` until outlining it improves whole reads. In #355,
  moving it into a `NoInlining` helper that took the reader and slot by reference reduced the Arm64 FullOpts
  `NinoDeserializeMediaContent` entry from 516 to 472 bytes and its formatter body from 1,000 to 944 bytes.
  Two alternating local Release probes against `f8d554873` gave mixed MediaContent times and put LogBatch
  at 1.236 and 1.112 times the base. The candidate was dropped.
- Keep the generated offsets of multi-item tuples until a whole-run check supports removing them. A #348
  cleanup removed the `At2` fields and cached the formatter's size in the block plan. In two local Arm64 Quick
  runs, `DeserializeFiveTuples100000` moved from 444–450 µs to 2,541–2,708 µs. Removing the plan cache alone
  made the read bimodal at 431 and 2,456 µs in targeted runs. Keep the one-item size simplification separate.
- Keep the dictionary entry's existing write boundaries unless both forms measure well. Routing its writer through
  the same public `WriteFixed` method as its block writer took 0.77–0.79 µs for `SerializeDateTimeOffsetTupleDictionary`
  against 0.66–0.68 µs on the base in two local Arm64 Quick runs (#348).
- Scope a captured local inside the branch that needs its closure. Why: the then netstandard2.0 `Lazy<T>` formatter
  (`a792e149`) previously allocated before the presence check; moving the local into the present branch removed that
  null-path allocation on Arm64 and x64 listings. A late helper with a large generic local would move that value onto
  the stack, and changing the Lazy publication mode lost present throughput.
- Pass a present nullable's raw value to a readonly-ref layout writer through `Nullable.GetValueRefOrDefaultRef` on
  .NET 8 and later (`546d8265`). Why: taking a value copy first zeroed and copied a stack temporary in the local Arm64
  listing. Evidence: the 128-byte probe's frame went from 336 to 208 bytes.
- Keep the small raw fallback's typed local in a method separate from the large raw entry, with a single final load
  within each path, and compare trusted packed and wide reads as well as untrusted allocations. Why: a size check in
  the same method does not stop Tier 0 from reserving a stack slot for a large `T` on an untaken branch.
- Check the frozen untrusted setting before the layout branch and return directly from the existing validated reader
  in that mode; keep the byref layout fallback for trusted types that cannot be loaded directly. Why: combining both
  fallbacks into a typed return added a full stack slot and a second copy to the trusted Arm64 caller, and a result
  local with a single return kept both copies. Evidence: testing the setting first restored the 156-byte trusted
  caller; untrusted reads of 1 and 4 KiB saved 1,048 and 4,120 allocated bytes at offsets 1 and 7 and beat the
  identical-binary control in all four local rounds at each offset; the x64 offline entry retained both settings
  branches and tail-jumped into the validated reader with no large stack slot. Arm64 only; x64 unmeasured.
- Past the JIT's tracking limit, locals are zeroed in the prolog: rare paths out of line also keep the local count
  down. A `fixed` (a pinned slot) is such a local too: two stack stores where it is used and frame zeroing in the
  prolog of every call, so keep it in the paths that need it and out of an entry other paths share (the AVX-512
  string writer: a masked helper inside the shared out-of-line entry made 32-63-char writes 1.15 times as long;
  [vectors-strings.md](vectors-strings.md#narrowing-writes)). Make the rare call's arguments behind the fast path, and
  write what only you know into the `if` as a `typeof` test, or the arms it rules out are compiled too. Evidence:
  `NinoItems.ReadMixed` for new `(string, SealedClass)` pairs on x64, 893 bytes with 30 stack accesses before it had a
  path for readers too deep for the loop. That path inlined: 3,050 bytes, 113, a frame of 216 bytes instead of 56 and
  96 of them zeroed for every run. As a call chosen by the depth alone: 1,005, 42 and 24 bytes zeroed, because the
  loops for existing elements took the run's address for a reader that never gets there. With the `typeof` in the
  `if`: 911, 32, nothing zeroed (claude/polymorphic-ahead).
- A smaller listing is not a faster one: measure. Reading TimeZoneInfo's two strings through one out-of-line helper
  with two `out` strings cut the listing but put both on the stack: 7.5 to 12.8 % slower on runners. A constant
  parameter at each call site (`share: false`) let the inliner drop the dead branch per caller instead, with the
  listing as before and the string classes 17 to 21 % faster.
- Move a loop into Nino.Core from generated code as an `AggressiveInlining` helper with its own accumulator and a
  pointer that steps down a count, the shape it had, not as a second loop of the caller: the JIT then compiles the
  caller as before. Round 129 moved `PrefetchMembers`' run loop into `NinoPrefetch.Ahead`: written in `Ahead` with an
  index (`for (int i = 0; i < near; i++)`), it became `movsxd` plus a scaled load, and sharing `Ahead`'s `sum` added a
  dead `xor eax, eax` and 8 bytes of loop alignment (157/141 bytes instead of 144/128); as `Members<TFormatter>(ref
  object first, int count)`, the FullOpts listings were byte for byte main's (`DOTNET_TieredCompilation=0
  DOTNET_JitDisasm=Ahead` over PrefetchTests on both sides; `DOTNET_JitStdOutFile` appends, delete it between runs).
- Replace `%` by the runtime's fast modulo (multiply-high, `HashTables.Bucket`) on x64 only: on Arm64 `udiv`/`msub`
  is cheap and the multiply sequence lost. ConcurrentDictionary's build with fast modulo read 18-23 % faster on EPYC
  7763, on par on Zen 4 (9V45, 9V74), and 1.1 % slower on Neoverse-N2 in two rounds (3d4baf2).

## Memory layout across threads

- Keep a field that a hot path reads off the cache line of anything another thread writes by putting it in a non-generic
  struct with `LayoutKind.Explicit`, 64 bytes of padding on each side (`Size = 64 + fields + 64`), held as a field,
  never as an explicit-layout base class or padding fields of the class itself. The runtime orders a class's fields as
  it likes and packs a derived class's fields right after the base's last byte, and objects are only 8-byte aligned,
  while a struct moves as one block with its padding. `NinoPool<T>` had the base-class form: CoreCLR put the derived
  `_count`, which batch transfers write, at offset 124, on `Filled`'s line (64) whenever the object's fields started on
  a 64-byte boundary, one placement in eight (field offsets read with `ldflda`; locally, 4 threads, the 7 of 40 runs
  placed so took a median 1134 ms against the other 33 runs' 940 ms, though the struct form's own spread was as wide);
  `NinoPoolLine` and `NinoPoolThreadLine` are the struct form. Generic classes cannot take an explicit layout either;
  the struct field works there. Read and write such a field through a local (`count = s.Line.Count` ... `s.Line.Count =
  count + 1`), not with `s.Line.Count++` in an expression: that took the field's address and loaded it a second time in
  `TryTake` and `Add` (one `add` and one load more per call); with the local the listing is main's, one `add` fewer.

## Startup: code run once per type

- **A Nino.Core method that generated code calls once per type (a registration) builds what it needs itself and calls
  only methods that are not generic over the formatter**, rather than calling another per-formatter generic helper.
  Why: for a class `T` its code is shared over `T` (`__Canon`) but compiled per struct formatter, and stays Tier0 (it
  runs once): a call from it to another method generic over the formatter is a second method compiled per type and a
  generic-dictionary lookup at run time, where the registry's exact code resolved it while compiling. Evidence (round
  129, `NinoTypes`, 160 types in fresh processes, local, direction only): `NinoTypes.Register<T, F>` calling
  `NinoFormatterCache<T>.TryRegister<F>()` registered them in a median 46.7 ms against main's 43.6 ms (two calls in the
  registry); building `new StructFormatter<T, F>()` itself and calling the non-generic
  `NinoFormatterCache<T>.TryRegister(NinoFormatterBase<T>)` took 34.3 ms against 37.4 ms, 2,277 methods jitted against
  2,396. Count with `DOTNET_JitStdOutFile=f DOTNET_JitDisasmSummary=1` (one line per compiled method, with its code
  size); time `NinoPolymorphic.TryRegister(typeof(X))` over many types, which registers without compiling formatters.
