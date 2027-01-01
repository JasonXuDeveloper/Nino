---
name: audit-security
description: "Audit and extend Nino's defenses against hostile input in every runtime (.NET, Go, Rust, TypeScript and the code nino-gen writes) - NinoDataException through NinoThrow, lengths checked before allocating, depth limits, canonical bytes only, hash-flooding limits, the Untrusted settings - and run the fuzzers, hostile-input tests and the malicious corpus. Use for any change to a read path, a new type or collection, a new setting, or a security review. Triggers: NinoDataException, NinoThrow, NinoLimits, TryReadLength, MaxDepth, MaxHashCollisions, Untrusted, EnterStruct, HashTables, runtimes/csharp/tests/Nino.Fuzz, fuzz, malicious, hostile input, hash flooding, OOM, DoS, untrusted data, 安全性, 安全审查, 恶意, 不可信输入, 模糊测试, 哈希碰撞."
metadata:
  internal: true
---

# Security (hostile input)

Nino reads untrusted data (network messages, files, request bodies): crafted bytes must never crash the process, read
outside the input, allocate out of proportion to it, recurse without a bound or take time out of proportion to it.
These rules hold in .NET; each runtime's own form of them is in `runtimes/*/AGENTS.md`, and generated code follows
the runtime it targets.

## Rules

- Every check of the data throws `NinoDataException`, through a `NinoThrow` helper (out of line). The caller's
  mistakes and the write side (a graph nested too deep or holding itself, a collection changed while written) keep
  `InvalidOperationException`. Tests assert the exact type (`Assert.ThrowsExactly`).
- Check a length against the bytes left (`TryReadLength`, `NinoLimits.TooLong`) before allocating; grow, never
  presize, what an element larger in memory than on the wire claims. Every recursive path counts depth: class bodies
  through `Depth`, structs and collections that can hold themselves through `EnterStruct`/`ExitStruct` on both the
  reader and the writer, against `NinoSettings.MaxDepth`.
- Depth alone does not protect a small stack: every body that can hold others also asks whether the stack has room
  (`NinoDepth`), on reads and writes, and leaves enough for the caller's `catch`, which from .NET 9 on runs on top of
  the frames that threw. Why: legal data about 120 levels deep ended the process on a 256 to 512 KB thread stack
  (macOS threads, IIS, mobile), since bodies asked only past level 128 (#605). Test on such a stack, optimized,
  unoptimized and under NativeAOT.
- Read each type a polymorphic slot allows in a frame of its own where a struct can nest through the slot. Rust has no
  stack check, and a `match` whose arms are inlined takes the stack of all its types at every level: a struct holding
  an `object` needed over 2 MB at the 512 levels it may nest, a Rust thread's whole stack, and overflowed 8 MB
  unoptimized, which aborts the process. `Reader::read_boxed_apart` and its siblings brought it under 512 KB optimized
  and 4 MB unoptimized (`Samples.Locker` in `GenericSamples.DepthLimits`; slots only classes fill keep the inlined arms, as
  those are deferred at 128). Measure with `ulimit -s <KB>` on the generated harness, debug and release.
- Reject bytes no writer writes: a `bool` or presence byte other than 0 or 1 (`ReadBool`, `ReadPresent`,
  `NinoChecks.Bools`), keyed members that do not fill their entry (`EndMember`), sections of deferred bodies that do
  not match their region, headers that are not minimal. A raw block copy of a type with a `bool` in it goes through
  `NinoLayout<T>.CopiesAsIs`, never `IsCanonical` alone.
- A hash table Nino fills counts the keys in each bucket against `NinoSettings.MaxHashCollisions` (`HashTables`:
  `Insert`, `Link` after a read filled a new set's or dictionary's entries through their run (`NinoEntries`, each
  entry the element; a block read keeps Untrusted mode's checks (`NinoBlockPlan.ReadSize`, bools through `NinoLayout`) and
  never writes past the entries array (`EntryBlockTests`); the reader then empties the collection on any exception: `Unlink`), or `Added`/`Walk` after the table's own add, as `HashTables.Plan` says;
  `ConcurrentTables` for `ConcurrentDictionary`). A new path that adds keys from the data to a hash table does one of
  these.
- `NinoSettings.Untrusted` holds the checks that cost time on every read (seeded comparers, value checks of raw
  structs, trailing bytes). It is a constant once frozen (`NinoLimits.Untrusted`): keep each test of it a single
  `if` on the field, with the work out of line, so the default path compiles to what it was; prove it with
  `runtimes/csharp/benchmarks/asm/asm.py compare` (`optimize`).
- A rule the other runtimes must follow goes into `docs/spec/wire-format.md` §9, with malicious cases in the corpus
  (`wire-format`). A check only `Untrusted` makes gets `untrusted` cases (`AddUntrusted`, tests/conformance/AGENTS.md):
  .NET's default mode may read them, its untrusted mode and every other runtime (they always check) must reject them.

## Look for

- A new array allocated uninitialized (`NinoUnsafe.NewArray`, `CopiedWhole`) stored in the caller's slot before a read
  that can still reject the data (bools, presence bytes, Untrusted checks): reading into an existing value then left it
  stale heap memory. Blocks with a bool (`NinoBlockPlan<T, TFormatter>.Rejects`) are read by
  `NinoBlockCollections.ReadRejecting`, a try/finally that clears the values when the read throws; the raw formatters
  (T?[], List<T?>, bool lists, Untrusted checks) store a new array once filled (`NinoElements.NewOrSame`, `Publish`);
  `UntrustedInputTests.ARejectedReadKeepsNewArraysOutOfTheSlot` covers each, over 0xCD-filled freed memory. A new read
  of that kind gets a member in the fuzzer's `Stale` type (below).
- A collection filled through the public API as elements are read (`Add`, `Enqueue`, `AddLast`): a read rejected
  half way leaves the elements read so far in the caller's instance. Where the storage can be reached, read into it
  and publish once whole (`runtime-internals`, "Fill the storage, then publish"); `GatherTests.ARejectedReadLeavesTheCollectionEmpty`
  covers `LinkedList`, `SortedList` and `PriorityQueue`. A chunk of the gather (`NinoGather`) a read threw out of is
  never given back, so the next read never reads into its half-filled values.
- Storage read into before it is published: what a rejected read put there lies past the count, where no `Clear`
  reaches, and must not come out under the next data. Such a read clears an array it keeps, of structs without
  references too (`optimize`, references/nodes.md); `RefReuseTests.ARejectedReadLeavesNothingToTheNextOne` covers
  `Stack`, `Queue`, `SortedList`, `ReadOnlyCollectionBuilder` and `Dictionary`.
- A check or copy that reads a run of strided values as whole strides (vectors over `count * stride` bytes): the
  run's last value need not be followed by the rest of a stride. The values of raw dictionary pairs start a key into
  each pair and end a key before the next, maybe on the data's last byte, so `NinoValueChecks`' vector passes read up
  to a key past the input: `Dictionary<long, DateTime>` in Untrusted mode at the end of a guarded page was an access
  violation (rc.8 to round 129; the fix checks whole strides of all values but the last, the last by the scalar loop).
  Test such a read with its bytes placed against an inaccessible page (`GuardedMemory` in the unit tests,
  `UntrustedModeTests.RawPairsAreCheckedWithinTheData`), and make the input of a fuzz target end with the collection
  (the fuzzer's `RawUntrusted.Dates`): the fuzzer places inputs against such a page, but only a value that ends the
  input shows an over-read. A vector check of values is proven against the types' own constructors over random
  layouts, strides and run lengths, run at every vector width (`ValueCheckLayoutTests`; `DOTNET_MaxVectorTBitWidth=512`,
  `DOTNET_EnableAVX2=0`, `DOTNET_EnableHWIntrinsic=0`); its mutations of `Plan.Joins` and of the bool mask fail it. An assertion that a vector path ran follows the build of Nino.Core, not the test runtime: `#if !NINO_CORE_NETSTANDARD` (the netstandard builds have no vector passes, and `Vector.IsHardwareAccelerated` is true there too); run the netstandard2.1 line of `verify` before landing such a test (round 129: main went red on both netstandard shards, then 2.0 and 2.1).
- A chain of items (#355) that reads on after an item left the element: a leaving item once returned `int.MinValue` as
  its size, and a node that added it to the source and subtracted it from the bytes left handed the next item a pointer
  2 GB away and a negative count that passes unsigned length checks. An item's read returns false for an element it
  leaves (`INinoReadItem.UnsafeRead`), each leaf that can leave declares `INinoItemLeaves.Leaves`, and the nodes stop
  after it (`optimize`, the rule on keyed, version-tolerant and nested bodies). Prove a chain against its
  member-by-member twin on mutated bytes: both reject, or both read values that write the same bytes
  (`FlatTests.Bodies`' `MutationsReadAlike`, which found this as a stray EndOfData).
- A read that allocates from a count before checking it against the bytes left (collections, strings, multi-dim
  arrays, `BigInteger`, `BitArray`, `StringBuilder`, custom formatters' helpers).
- A presize budget per collection instead of per read: each collection nested in another claims the bytes left
  again, so a read that fails at the end of the data has allocated the bytes left times its nesting. Give the read one
  budget that every presized collection spends (Rust `Reader::capacity`, Go `Reader.SliceCap`, TypeScript
  `NinoReader.capacity`, which nino-gen's arrays and `keyGuard`'s tables call; 16 bytes a byte plus a floor), and grow
  past it. Why: Go budgeted each collection, and 120 nested `TreeNode` lists each claiming the bytes left allocated
  959 MB from 1 MB (a Go out-of-memory is fatal); TypeScript's generated `new Array(length)` did the same (200 KB
  raised the RSS by 190 MB, 1 MB aborted Node under a 64 MB heap with a fatal out-of-memory, not a `NinoError`; fixed
  in dad5bb0a). Test it with nested claims and the allocation measured (Go `internal/generated/nesting_test.go`;
  TypeScript `malicious.test.ts` reads 1 MB in a child process under `--max-old-space-size=64`, which a heap limit
  proves where `heapUsed` after a failed read does not).
- A hash table filled from the data whose hash the data can predict. In other runtimes the language's own table may
  be unseeded: V8 hashes number and `bigint` keys of `Map`/`Set` without a seed (8,000 crafted ints took 40 times as
  long as ordinary ones in Node 22), which `NinoKeyGuard` in `nino.ts` bounds by counting the buckets of the table V8 ends with; it is exact for
  V8 only (JavaScriptCore and SpiderMonkey hash their own way). V8 also hashes a string that is an array index
  ("0" to "4294967294", no leading zero) by its value (`MakeArrayIndexHash`), not its seed: 4,000 keys "0", "2048",
  "4096", ... took 117 times as long as other numeric strings in Node 22 (round 103), so string keys take the guard
  too (`NinoKeyGuard.string`, which hashes only such strings). A new collection of number, `bigint` or string keys in
  generated TypeScript takes the guard (`TsShape.Guard`); Go and Rust tables are seeded (maphash, `RandomState`).
- A graph the data can make cyclic in a runtime without a tracing GC must still be freed: memory a read leaves behind
  adds up across reads however small each leak is. Rust's `Shared` was an `Rc`, and every read of a cycle (which .NET
  writes and reads; corpus case `references-shared`) leaked its objects, a failed read too (round 103's cargo-fuzz
  run found it at its first seed). The owner's fix: an arena per read that owns its objects; a `Shared` the reader
  stores inside a tracked object is weak, every other one and every clone holds the arena (`src/shared.rs`). Prove such
  a fix with a count of live objects (`tests/shared.rs`, a `Drop` counter per thread: cycles, deferred bodies, every
  truncation), Miri on its `unsafe`, and the cargo-fuzz targets with LeakSanitizer on.
- A value looked up by a name from the data in a cache the runtime never trims: every distinct name the lookup
  accepts stays in memory for good, so a stream of messages grows the heap without bound although each read is small.
  Accept only a bounded set of names, and test that many distinct names keep nothing. With ICU (.NET 5+),
  `CultureInfo.GetCultureInfo` and `new CultureInfo` accept any well-formed name and keep each (CultureData's cache:
  200,000 names such as `en-x0001` held 160 MB), and `predefinedOnly: true` still keeps names with a singleton subtag
  (`en-US-x-<n>`: 31 MB per 50,000), so `CultureInfoFormatter` reads shipped cultures only, by names without one
  (`CultureNamesFromTheDataCannotGrowTheProcess`, round 103). A check that asks the runtime on every read (`predefinedOnly` asks ICU each call: 544 ns a CultureInfo read against rc.7's 164) gets a cache of the names it accepted, keyed as the runtime compares them (case ignored), filled only after the check, with a hard cap (`CultureInfoFormatter.MaxAccepted`): rejected names never enter it, so the data can grow it no further than the runtime's own cache (round 123). Checked and bounded: `TimeZoneInfo.FindSystemTimeZoneById`
  (keeps found zones only; 20,000 unknown ids and case variants kept under 20 KB), `NinoUnknownIds` (1,024 ids).
- A `catch { clean up; throw; }` on a read that can nest: every level rethrows on top of the last dispatch, and the stack
  runs out before the depth error reaches the caller. Clean up in a `finally` with a flag instead
  (`NinoFill`, the one guard of every hashed collection's fill; `BclCollections.ReadBuilder`). A `HashSet` of itself
  with five entries a level ended the process on a 512 KB stack at 512 levels, while the nesting tests, one entry a
  level, passed: nest hostile levels of several entries too (`HashedLevelsOfSeveralEntriesThrowPastTheLimit`). A
  crashed host still prints `Passed!` for the tests before it: compare the total, and look for "Test Run Aborted".
- A recursive path without depth counting (a struct holding a collection of itself, polymorphic slots, tuples,
  `object` members, reference tracking's back references).
- A loop whose work grows faster than the input (nested lengths, quadratic rehashing, deferred sections re-read).
- A new built-in type or collection without its malicious cases and fuzz shapes.
- An exception other than `NinoDataException` escaping a read (`IndexOutOfRange`, `Overflow`, `OutOfMemory`,
  `ArgumentException` from a BCL constructor fed raw data). Check a limit the target's own setter or constructor
  enforces before allocating and before calling it, and test it where the real type runs: Unity's `Gradient` holds
  at most 8 color and 8 alpha keys, so `GradientFormatter` rejects a count above 8 (round 103; the stub's setters throw
  above 8 too, `UnityTypesTests.GradientKeyCountsAboveUnitysLimitThrow` in .NET and in the Unity project, where
  `HostileValuesReachUnitysSettersWithoutOtherExceptions` feeds Unity's setters zero keys, NaN, unsorted keys and
  enum values no member has). `AnimationCurve` and `RectOffset` have no such limit.
- Settings that weaken a check by default. A `bool` or `Nullable` flag other than 0 or 1 inside a raw struct, which
  the default mode copies unchecked (spec §9.3, §10 item 12), is undefined behavior to the JIT, not only a wrong
  value: a struct with a `long?` whose flag is 2 compared unequal to itself in 1 of 300,000 `Equals(v, v)` once the
  JIT tiered up (boxed as null by one body, as a value by another), and the fuzzer's dictionary invariant failed on it
  (round 104). The owner keeps the default mode unchecked (one block copy, speed first) and documents the risk:
  untrusted data is read with `Untrusted`. Fuzz such flags in an Untrusted target (`RawsUntrusted`), and keep them in
  the corpus as `untrusted` cases (`presence-raw-*`).
- A new conversion between a runtime's layout and the canonical one (`NinoLayout.Convert`) gets a field of that kind
  in the fuzzer's `RawBcl` (Raws, Stale) and a run on the runtime that converts it: `net8.0` converts
  `DateTimeOffset` (short minutes), `DOTNET_EnableHWIntrinsic=0` the SIMD paths; 32-bit and Arm layouts only under
  `Nino.RuntimeTests` (`platforms`).

- **A type check on a value the JIT already believes to have that type.** After a store through a retyped reference
  (`Unsafe.As<TSub, TBase>(ref slot)`), `value is T` on the slot's declared type is folded to true in optimized code,
  also through an `object` local or a `ref` once inlined. `EnsureSubtype` was one: a sibling's type id put a
  `DispatchSibling` into a `DispatchMid` variable, by default after tier-up (v4 previews and rcs), while every test
  passed, since they run Debug builds and a few calls. Keep such a check in a method that is never inlined, clear the
  slot before it throws, and test it in optimized code (`SiblingInAMiddleSlotIsRejectedInOptimizedCode`; the whole
  suite with `-c Release` and `DOTNET_TieredCompilation=0`, which one CI job runs).
- **Check what the data names before the read, not the object after it**: a read stores a new object before its members,
  so data that ends inside the body throws on the way and a check behind the read never runs. A slot declared as a
  class below the root, which forwards to the root's dispatch, kept a sibling that way (#495); the id is now looked up
  in the slot's own registry first, which also took less time than the check that is never inlined. Test such a slot
  with the data cut at every length (`SiblingCutInsideItsBodyIsNotLeftInAMiddleSlot`), and with a class that
  forwards: one with a switch of its own (`DispatchMid`) never had the hole, so its tests did not show it.

## Proof

- `runtimes/csharp/tests/Nino.Fuzz` (`runtimes/csharp/tests/Nino.Fuzz/README.md`): `selftest`, then a timed run with and without
  `DOTNET_EnableHWIntrinsic=0`; a finding becomes a regression test and, when it is about the bytes, a malicious case.
- Catch a bug whose symptom is a valid value with an invariant that makes it invalid: poison what the bug would leak,
  then look for the poison. Stale heap memory left by a rejected read reads as ordinary bools and ints, so the
  fuzzer's plain reuse reads never saw fd9d92f0 / 1f4cdc21; its `Poisoned` targets (`Stale`, `StaleUntrusted`: every
  input read into a value of one-element arrays and null lists) read each rejected input again after filling freed
  memory with an 8-byte pattern tied to the address (`StaleMemory.Poison`), and report `STALE` when an unmanaged
  array the value reaches, private fields included, holds 16 bytes or more of a 64-byte line of it. Make such arrays
  large-object-heap sized (11,000 elements): freed memory there is reused as it is, and with both fixes undone
  every member was found within seconds; the gen0 allocator clears 8 KB ahead, so 8 KB lists were never found in
  120 s and 16 KB ones once in 800 rejected inputs. The selftest plants one (`SelfTestStale`).
- The hostile-input unit tests: `StrictReadTests`, `HashFloodingTests`, `UntrustedModeTests`, `SettingsTests`, the
  nesting tests (`runtimes/csharp/tests/Nino.UnitTests/Security`).
- The conformance corpus in .NET, Go, Rust and TypeScript; the runtimes' own fuzzers (`FuzzReader`, `FuzzDecode`,
  `FuzzTagged`, `FuzzTaggedDecode`; Rust `cargo fuzz` and the corpus fuzz tests; the TypeScript suite).
- A security finding from a reviewer stays open until the owner decides; a weakened check is never the fix for a
  failing test.
