# Checks of values in a block (.NET)

Part of the `optimize` skill ([vectors.md](vectors.md) holds the general loop rules): checking the bools and value
ranges of a block in vector loops, and where the bool check sits in a block read. Nullable presence flags are
[vectors-nullable.md](vectors-nullable.md).

Platform scope: a bullet that names a GitHub runner run (or "runners") was measured on every runner CPU. The others
were timed on a local Apple M4 (Arm64, default JIT) or, where they say so, on an emulated x64 AVX2 guest; their x64
evidence is listings only (Crossgen2, cross-JIT), and the rules lists mark them "M4". Measure on native x64 before
carrying such a threshold or verdict there (`benchmark`).

Contents: [Rules](#rules), [Bools](#bools), [Bools in block reads](#bools-in-block-reads), [Value
ranges](#value-ranges).

## Rules

- Check a block read's bools in the pass that moves the values on x64; Neoverse-N2 keeps the strided pass (runners).
- Check bytes at a fixed stride eight at a time into four accumulators (runners).
- Check a contiguous bool run with its copy into fresh storage. For a two-vector window, read and check both
  ends before storing, so the same form can reuse an existing array. Use the separate validator only for
  longer reused runs and scalar lengths without a fused store.
- Skip the bool prepass when the read plan only calls `ReadBlock`; reuse the validated bool byte; share the canonical
  validation with `Reader.ReadBool` (M4).
- Check value ranges on x64 with subtract-and-OR under the cost rule, folding bools into a wider pass's lane
  (runners). Keep the periodic scan with its period in a local, its tables taken by `GetArrayDataReference` and the
  Arm64 accumulator reduced straight to zero (M4; x64 listings).
- Fuse a single range pass with the copy into a fresh canonical array under the shared 4 KiB gate, and fold a
  sign-only pass into a preceding pass of the same lane width (M4; x64 listings).

## Bools

- Check a block read's bools in the pass that moves the values, not in a strided pass before it: OR the stored vectors
  (read back from the store buffer) into one accumulator per vector and mask them once after the last group
  (`NinoBlockCollections.LanesChecked`, AVX2 lane groups; AVX-512 groups OR their loads, `ReadPlan.Checks`). 1,000
  `Waypoint`s deserialized in 0.922 times the time on EPYC 7763 (1,360 to 1,240 ns, floor 1.000) and 0.965 on 9V74 VMs
  without AVX-512, writes unchanged (.NET A/B run 41079230729). On Arm64 the same check in `Lanes` cost the inlining
  of `Lanes16` (`jit.md`, "Inlining budget"), so Neoverse-N2 keeps the strided pass (0.967 measured with the check,
  run 41052335826).
- Check bytes spread at a fixed stride (the bools of a block, `NinoChecks.Strided`) eight at a time into four
  accumulators, OR-ed once at the end: one accumulator is a chain of dependent ORs, one cycle per byte. Evidence:
  1,000 bytes 15 apart in 155 ns instead of 535 on a 2.1 GHz AVX-512 Xeon (four a step: 195); on GitHub's runners
  1,000 `Waypoint`s (a bool at offset 14 of 15) deserialized in 0.81 to 0.93 times the time on every CPU (EPYC 7763,
  9V45, 9V74, Xeon 8573C and 8370C, Neoverse-N2). Rejected: a vector check with a periodic mask of the bool positions,
  211 ns with 64-byte vectors and 325 with 32-byte ones against the scalar 155.
- Check a one-byte contiguous bool block directly. Its first byte is also its first possible invalid byte, so it can
  skip the runtime's search without changing the diagnostic. Keep the runtime search for every other length. Eight
  randomized first-read runs per binary, with two identical baseline controls, found a repeatable singleton gain on
  the M4. Warm singleton results favored the fast path at offsets 0 and 7 and varied at offset 1. A 32,800-element
  regression in the unpinned fixture did not reproduce with fixed cache-line positions and randomized A/A/B. The
  checker grew from 33 to 51 IL bytes, 96 to 144 Arm64 FullOpts bytes, and 54 to 77 x64 ReadyToRun bytes across
  SSE4.2, AVX2, and AVX-512 listings. All 24 serialized outputs matched and reuse allocated 0 B.
- Do not reuse the strided flag kernel for contiguous bools without checking first use. A stride-one mask and a
  256-byte gate improved warm 1,025-element reads at all three offsets but added about 0.8 ms to first reads of 1,025
  and 32,752 elements. The shared validator grew from 217 to 244 IL bytes. The x64 audit added 24 bytes at each vector
  width, with `AggressiveOptimization` omitted for cross compilation. Withdraw the long scan.
- Use the checked raw-array entry for fresh bool arrays. Read the length and bound the payload before allocating,
  and publish the new storage only after the checked copy returns. The plain list similarly fills private storage
  before publication. For a reused list, check first so a rejected byte cannot change its contents or count.
  Keep the general checked-layout gate at 4 KiB. Fresh bools can use the existing 128/256/512-bit mask copy from
  16 bytes, with the width capped by the available bytes. A 16–32-byte window validates captured registers before
  either store. For 32 bytes on AVX2, the window is one vector. Counts of one and four use scalar stores from a
  validated load. The guarded-page tests exercise all three widths in software where hardware is unavailable.
  On native Arm64, LuminPack rc.3's actual benchmark calls `LuminPackInputPolicy.CopyBooleans`, which also fuses
  an OR reduction with the copy. The generic generated bool formatter's direct copy is a different entry point.
  In three local Arm64 A/B rounds, the 1,000-element direct array read went from 58.62 to 38.30 ns, against
  37.70 ns for allocation and copy alone. The benchmark entry went from 59.38 to 47.61 ns against LuminPack's
  43.57 ns. At 32 elements the benchmark entry went from 12.05 to 5.78 ns against 6.51 ns. Allocation counts
  stayed equal. Native x64 throughput was not measured in this round.

## Bools in block reads

- Skip the bool prepass when the read plan can only call `ReadBlock`, which already validates each bool. Keep it for
  whole-block copies and vector paths that do not validate. Keep the decision in a read-only nested plan so writes do
  not initialize the read masks. At offset 1, four local `BlockWaypoint` A/B rounds with intrinsics disabled reduced
  time by 32–37% for one item, 7–13% for 65 and about 7.3% for 1,700. SIMD timings varied and allocation stayed at 0
  B. The Arm64 scalar `ReadRejecting` Tier 1 shrank from 176 to 116 bytes, while the x64 FullOpts cross listing grew
  from 385 to 443 bytes with the static field load. `ReadUnchecked` grew from 54 to 61 IL bytes. The wire bytes and
  rejection checks matched, and the targeted .NET 8/10 tests passed with hardware intrinsics both on and off
  (`2916df8b`).
  - Combining the bool presence and copy flags in one static field kept the x64 FullOpts caller at 443 bytes. Reusing
    the active group thresholds instead removed the extra class-init guard and reduced the x64 caller to 360 bytes.
    Arm64 Tier 1 stayed at 116 bytes without SIMD and grew from 176 to 184 with SIMD. The caller/helper IL changed
    from 61/49 to 54/64 bytes. At offset 1 across four local rounds, scalar reads of 65 and 1,700 items stayed within
    0.25%, with 0 B allocated. The SIMD one-item case improved in three rounds but slowed in one. The 1,700-item SIMD
    case varied from 3.4% faster to 13.2% slower. Wire bytes, dirty padding and invalid data checks matched. In six
    further rounds, an identical-binary A/A control for 1,700 items ranged from 3.7% faster to 5.5% slower, while A/B
    ranged from 4.9% faster to 9.8% slower. The single-item A/B improved in all six rounds, by 23.7–36.0%. The Arm64
    caller gained a compare and a branch that skip the prepass below eight items for this plan. Keep the short-input
    improvement and report the long SIMD case separately. The .NET 8 and 10 targeted suites passed with intrinsics on
    and off (`9d51e10a`).
- Reuse the validated local bool byte in raw block reads. After the check rejects values above one, its representation
  is already canonical. Arm64 removed the compare against zero and `cset`: scalar `ReadEach` Tier 1 shrank from 172 to
  164 bytes. The x64 FullOpts cross listing went from 140 to 135 without SIMD and 186 to 180 with it. `ReadBool`
  stayed at 22 IL bytes. Four Arm64 A/B rounds with SIMD enabled and offset 1 were 1.6–3.0% faster for one item and
  1.6–4.6% faster for 65. The 1,700-item and tiny scalar results varied. Scalar results at 65 and 1,700 stayed within
  0.3%. Allocation stayed at 0 B. Wire, dirty-padding, truncation and invalid-bool probes and targeted .NET 8/10 tests
  passed (`5518250c`).
  - Share the canonical validation with `Reader.ReadBool` after its bounds-checked byte load. With individual
    `BlockWaypoint` reads into a reused array, the generated body went from 244 to 236 Arm64 Tier 1 bytes and from 162
    to 156 x64 FullOpts cross-JIT bytes. The reader entry's IL went from 22 to 12 bytes before inlining the shared
    validator. Four alternating rounds and an identical-binary A/A control showed variable timing at offset 1, with 0
    B per read. The 1,700-item case spans about 66 KB of input and output. Wire and rejection checks matched at
    offsets 0, 1 and 7, and .NET 8 and 10 targeted tests passed (`95caf340`).

## Value ranges

- Keep wire fields that must be validated in every mode on a checked lane plan. For a packed
  `DateTimeOffset` run, the write map describes the UTC word and the narrow signed minutes.
  Tuples, pairs and generated blocks merge the byte map and rebase each signed-field descriptor.
  Solve the read windows from that map as it is. Check the ranges and widen the shorts in registers with one
  bias (the next bullet). Use one window loop for both
  layouts. For one whole lane, the map supplies two overlapping loads, or a quartet with VBMI.
  Other blocks use the solver's bounded window offsets. Never advance a destination in check-only
  mode. The last overlapping window must fit both runs. Use the plan's read policy to distinguish
  an unchecked copy, separate validation and a fused private copy. Preflight before changing
  a reused list's count or any published slot. Ticks near either calendar boundary and
  rejected lanes take the exact scalar UTC and local-time checks. Publish new storage only after the
  read succeeds. Validate a refill with the same lane kernel without stores, then expand without
  a second check. Snapshot aliased wire bytes before widening any values in caller storage.
  On local Arm64, the original 1,000-element array benchmark went from
  910 to 585 ns on read and 505 to 154 ns on write. The competitors' payloads use 16 bytes
  per value while this map uses 10.
  - Check and sign-extend a narrow field with one bias, and test the vectors' running maximum once after the loop.
    The shuffle zero-extends the short into its 32-bit lane. Adding the bias to the 16-bit lanes moves every valid
    range down to zero (840 for the minutes; for the ticks the negated lowest top word, so 48 bits need no 64-bit
    compare), and subtracting the same bias from the 32-bit lanes restores the word and leaves the short
    sign-extended. A `max` per vector on top of the widening is the whole check, where the two range checks and the
    variable shift took nine operations. The loop takes four operations of Haswell's shuffle and vector-integer ports
    per two values, which bounds it at one cycle a value; a 16-byte memmove takes half of that. Arm64's 16-byte
    vectors take the same four a value on four pipes: 1,000 dates read in 1,480 local cycles against 1,059 for a bare
    copy of their 16 KB, and 1,000 `(int, DateTimeOffset)` in 2,402 against 1,985 for the table lookups alone and
    1,641 for the copy, each with its allocation. The top word turns
    away the ends of the calendar too (the first 326 days of year 1, the last 51 of 9999), which the exact scalar
    reader then takes, as it takes every rejection. Local Arm64, kernel only, 1,000 values, checked against unchecked:
    `DateTimeOffset` 439 against 195 ns before, 259-284 against 257-285 after; `(int, DateTimeOffset)` 563 against 233
    before, 378 against 289 after. The unchecked copy alone is dearer, since the widening goes through the bias (#587).
  - Give the whole-lane loop its strides as constants, a countdown of pairs, and the second read of an iteration at a
    displacement. The strides fold into the addresses, and the loop needs one compare-and-branch per four values (#587).
  - Work out once per plan what a group reaches past its first value (`LanePlan.Reach`). Where the strides are no
    constants to the JIT, `LanePlan.Last` took two divisions a call, a fixed cost that short arrays of dates pay:
    `DateTimeOffsetArray32` read in 69 ns against LuminPack's 59 on Haswell with them. Local Arm64 cycles are level
    (75 before and after), so the gain is to be measured on x64 (#587).
  - Fill the entries of a set or a dictionary in one checked pass (`NinoBlockCollections.ReadAll`): their storage is
    unlinked or dropped when the data is rejected, so a separate check pass bought nothing. A run the caller can already see
    (`NinoRuns.Read`, a refilled array or list) is still checked before the first store (`ReadReachable`) (#587).
  - Leave a value that already takes one load and one store alone. The five-field tuple (29 bytes on the wire, 32 in
    memory) is read with a load folded into one `vpand` and a store per value, the store count of the competitors'
    memmove: one cycle a value on Haswell, which stores once a cycle. The rest of the case is the allocation and where
    the stores fall: every value of a multiple of 16 bytes lies as its array starts, so a run has no value to start on
    a boundary (`NinoBlockCollections.Aligns` is false). Bare loops of 1,000 on local Arm64, cycles with the allocation: the lane loop 2,591, its strides without
    the masks 2,549, those with the stores on 16-byte boundaries 2,148 and 8 bytes past them 2,579, memmove 2,019. The
    masks are free; the split stores are 17 %. Not built: lane groups that start inside a value, as the AVX-512 reads
    do (`GroupReads`' phase) (#587).
  - Keep the proven private read separate from the refill overlap check. On local Arm64, allocating an
    uninitialized 1,000-element array took about 138 ns, versus 349 ns for a zeroed array. The old code already
    used the uninitialized allocation. At 32 elements, both allocation APIs took about 15 ns.
    The fused shuffle and check took about 440 ns in both versions.
    An independent branch-free scalar expansion and validation took 566–584 ns. Grouping two pairs per
    vector loop eliminated the indexed minimum at the AVX2 tail, but did not move the long Arm64 fresh
    read consistently. In the final local Arm64 A/B, 1,000-element array refill took 965 → 546 ns
    and 1,000 tuples wrote in 479 → 197 ns. The single-element write took 4.81 → 4.24 ns with no
    general lane setup. The 32-element benchmark write took 9.91 → 9.17 ns after skipping alignment
    setup. Fresh reads of 32 and 1,000 stayed level in the benchmark.
  - Compare both levels of an inlining change. The Haswell tuple regression (4,621 → 5,718 ns,
    1,000 elements) moved the scalar tail into the array entry. The emulated AVX2 parent called
    `ReadRejecting` and `ReadEach`, with the destination held in a register across the successful
    field writes. The later loop spills and reloads that address per tuple between the checks and
    the store. Both scalar loops clear the 24-byte slot per element and then write its fields.
    The later entry also switches the large allocation from a zeroed array to an uninitialized
    one, so the destination lines and the first stores can behave differently.
  - For the normal 32-element array, reserve the exact counted size directly on a `NinoArrayBufferWriter`.
    The fast path needs the array's stable length, a capacity check and an index commit after the
    write. It bypasses the general writer, its final cursor flush and the reference-context path.
    For a fresh block array, share the bounded count proof with the raw array path, then allocate
    and fill it directly. The trusted path needs no reader state. Untrusted reads keep their normal
    trailing-data and value checks. The emulated AVX2 wrappers for the DateTimeOffset write and read
    went from 600 to 305 bytes and 475 to 340 bytes. Select the unmanaged-array entry during
    generation when the referenced Core exposes it. The Unity netstandard build uses its existing
    entry points. Testing the shared generic argument with `typeof(T).IsArray` emitted a
    `TypeHandle.GetCorElementType` call and both writer paths in a 911-byte wrapper.
  - Hoist Arm64's narrow validation masks before the group loop. The first composition read those
    constants again for every output vector and was slower than the baseline in the local Arm64
    probe. With the loads hoisted, the no-allocation tuple kernel took 1,699 → 1,346 ns. Two alternating
    local Arm64 A/B pairs gave 3,544 → 2,810 ns for the 1,000-tuple fresh read, 116 → 88 ns for the
    32-value fresh read, and 29.0 → 22.6 ns for the 32-value write. These are local results.
    Composites whose read plan cannot prove the required alignment or whose other fields need
    Untrusted scalar checks use the exact field reader. In the cleanup probe, the Arm64
    whole-lane read compiled to 452 bytes against 456. Inline the mapped window constructor.
    It otherwise materializes the masks on the stack before each run. With a reusable target,
    32 tuples took 45.5 → 21.8 ns and 38.9 → 18.6 ns in opposite load orders, and 1,000
    took 653 → 629 ns and 585 → 564 ns. The plain 32 and 1,000 checks stayed within 1%.
    These are local Arm64 kernel timings. Confirm the full allocation path separately.
  - Inline the whole-lane window constructors and cache the readable array stride once. With AVX2
    under emulation the 32-value read wrapper went from 340 to 368 bytes after the fold, then back
    to 340. The outlined Pair256 constructor cleared a 192-byte frame and reloaded five vectors.
    Move256 went from 415 to 496 to 411 bytes, with no constructor call or stack frame in the last
    listing. Recheck 32 and 1,000 values at each placement on native x64.

- On x64, check ranges of values in a run (Untrusted mode's bool, DateTime, decimal, DateOnly and TimeOnly fields,
  `NinoValueChecks`) with subtraction and OR. Per stride, tables of masks and bounds repeat over lcm(stride, vector
  width), each vector ORs `bound - (v & mask)` into an accumulator (bytes: `v & 0xFE`) and only its sign bits are
  tested at the end. Use the vectors only when they cost less than the branch-free scalar loop (`2 * passes * stride
  <= fields * width`). Evidence (local Xeon, AVX-512, 1,000 values): unsigned `GreaterThan` compares were slower than
  scalar (a bool/DateTime/int/double struct 1,616 ns against 1,526; a 48-byte struct of every kind 9,849 against
  5,658); subtract and OR with the cost rule took 1,535 and 5,644 against main's 3,806 and 12,040 (main branched per
  field), DateTime[] 382 against 1,914; on runners the Untrusted list case (1,000 structs with a DateTime and a bool)
  took 0.47-0.69 times main's time on every CPU. Put a bool in a wider pass's lane where that lane tests only against
  a bound of zero and the bool is not its top byte (`Pass.Joins`: `0 - (v & mask)` has its sign set exactly when a
  masked bit below bit 63 is set), so passes, not fields, set the cost: the Untrusted list's struct (a bool at offset
  20, in the DateTime pass's 8-byte lanes) went from two scalar loops to one vector pass: the Untrusted list case
  11-20 % faster on x64 runners with the over-read fix included (round 129, dotnet-ab runs 42341861781 and
  42365821207). Arm64's 16-byte vectors keep it scalar by the cost rule (48 > 32), on par there. Tried and not kept:
  the loop over whole periods with the tables' offsets from an inner loop instead of the phase wrap, 5-10 % on the
  check alone, inside the noise of the case.
- Keep the existing periodic scan. For strides that divide the vector width, the mask and bound can be loaded once,
  and the overlapping final vector has the same mask phase. An inline version regressed nonuniform layouts. An
  outlined scan with a 256-byte gate preserved the periodic loop, but its 496-byte instrumented Arm64 Tier 0 loop was
  slow before reaching the 156-byte Tier 1 body. Compiling the loop optimized from entry improved warm DateOnly reads,
  while the independent 1,025-item first-read repeat was about 9–11% slower than both identical baseline controls.
  Withdraw the four variants. All 63 wire outputs matched at zero steady read allocation. The x64 Crossgen2 audit
  rooted the same algorithm at 128/256/512 bits. The existing `Vector<T>` scan emitted XMM/YMM/ZMM operations with
  code sizes of 188/190/212 bytes for ulong lanes. The separate fixed-mask loop emitted 116/113/141 bytes. The 512-bit
  listing required the wider vector-width setting. These listings provide width and code-size evidence, with
  throughput measured on Arm64 only.
- Keep the period in a local and reuse the next vector's phase for the overlapping tail. Back up by less than one
  vector and wrap a negative phase once. This removes the period load inside the Arm64 loop and the signed divide in
  the tail. The loop went from 255 to 280 IL bytes and from 272 to 224 Arm64 FullOpts bytes. The offline x64 ulong
  full-range loops went from 215/216/247 to 230/231/263 B at 128/256/512 bits, without `idiv`. Eight DateOnly values
  at offset seven improved in all four isolated M4 comparisons; short mixed and near-64-KiB controls varied alongside
  identical binaries. All 96 wire samples matched and warmed reads allocated 0 B. The guarded-page suite and
  1,500-input fuzz runs passed with SIMD on and off (`fa18a12c`).
- Take the validation table bases with `GetArrayDataReference`. Each pass allocates period plus vector width for both
  tables. The indexed bases retained two length checks in the Arm64 listing. Removing them shrank the scan from 280 to
  278 IL bytes and from 224 to 200 Arm64 bytes. The x64 ulong full-range listings shrank from 230/231/263 to
  207/208/240 B at 128/256/512 bits. Four default-JIT short and large comparisons varied alongside two identical
  baselines, with no repeatable throughput change. All 96 wire samples matched at 0 B steady allocation, and all three
  targeted test runs passed (`44016216`).
- Reduce the Arm64 accumulator directly to zero. The unsigned comparisons already fill the entire failing lane, so a
  separate sign mask repeats work. The scan grew from 278 to 285 IL bytes and shrank from 200 to 192 Arm64 bytes,
  without the 16-byte mask constant. Offline x64 instructions matched at 128/256/512 bits. Four default-JIT
  comparisons and isolated reruns showed no repeatable throughput change on either side of 64 KiB. All 120 wire
  samples matched at 0 B steady allocation. The guarded tests and two 1,500-input fuzz runs passed (`de631c97`).
- Fuse a single vector range pass with the copy into a fresh canonical unmanaged array. Keep the scalar diagnostic
  path on rejection and publish only after success. Keep the general range checks under the 4 KiB byte gate. The vector
  loop's copy mode folds away for check-only calls, retaining the 192 B Arm64 and 207/208/240 B x64 ulong FullOpts
  loops. The copy loop is 204 B on Arm64 and 222/225/262 B offline x64 at 128/256/512 bits. Four focused M4 pairs
  improved fresh DateTime, DateOnly and a 12-byte mixed record at equal allocation. DateTime near 64 KiB took 9–29%
  less time across offsets zero and seven. Reuse varied. All 120 wire samples and three generated files matched; the
  guarded and stale-memory probes passed (`a5812f25`). Give every collection that kernel, never one formatter: it
  is `NinoChecks.CopyValues` (bools through `TryCopyBools`, the rest through `NinoValueChecks.TryCopy`), reached from
  `NinoRuns.Read`'s raw branch, `Reader.ReadUnmanagedRaw` and the raw array and list formatters, with `fresh` passed
  by the caller that knows its storage is unpublished (a new array or list, an empty Queue's or Stack's slots past
  its count, rented and gathered chunks); existing values keep the check-then-copy, so a rejected read leaves them
  as they were. Why: only `T[]` had it, and `List<T>` paid two passes. Evidence (#462): UntrustedTest's
  `List<CheckedSample>` of 1,000 (24 bytes, one pass) read in 2,244-2,795 ns (median 2,423) against the base's
  2,847-3,328 (median 3,014), MemoryPack 2,410-2,886 in the same processes: 1.20 times MemoryPack's time before,
  0.97 after (local Xeon Emerald Rapids, six alternated processes a side, server GC, in-process loop). It gained on
  this Intel CPU too, where Memmove's line writes beat vector stores into a new array for a plain copy
  (`NinoUnsafe.CopyToNew`): the second pass over the data cost more than the stores' line reads.
- Fold a sign-only pass into a preceding pass of the same lane width after the original density check. Reopening
  vector eligibility for formerly scalar TimeOnly layouts regressed first use. On x64, bound the low bits and OR the
  masked value to preserve its sign test. On Arm64, use the native unsigned `cmhi` for every wider lane and keep a run
  of exactly one vector scalar. The latter avoids building a plan on the first short read. In four M4 pairs at offsets
  0/1/7, 1,025 DateOnly items and the mixed 12-byte record improved by 34% and 37% at the median. Isolated
  two-baseline controls reproduced the long wins. The three-DateTime first read fell from about 3.0 to 1.9 ms, while
  the longer cold controls varied. All 72 wire outputs matched with 0 B steady allocation. The Arm64 dispatch and loop
  stayed at 240 and 272 bytes. x64 fused uint loops were 215/216/247 bytes at 128/256/512-bit ceilings.

- Trace `DateOnly[]` writes through the padding policy in `NinoLayout<T>.CopyToWire`. The range check is on the
  Untrusted read. On M4, the 1,000-element `DateOnly[]` and int-backed enum wrappers both compiled to 568 bytes
  with the same call to `CopyOver64`. Crossgen2's x64 AVX2 listings also had matching 170-byte wrappers
  and the same raw-array dispatch. LuminPack's corresponding x64 listing inlined its collection fast path.
  Compare the shared copy and the writer's setup before inferring a `DateOnly`-specific path from a benchmark gap.
  The native Haswell rerun measured Nino at 90 ns, level with the earlier LuminPack and MemoryPack results
  (91 and 96 ns). Close the reported gap as run variation.
- Keep a path of its own for a few element types out of the method that nests: `ListFormatter.Fill` with the
  `DateTimeOffset` branch written into it took 480 KB of stack for `DeepNestingTests.DeepPolymorphicTree` on x64
  instead of 433, since Debug code reserves the locals of every branch at every level, and the test's 512 KB ran out
  on Windows (#594). As a method called from the branch it is back at 433, and Release code inlines it as before.
  Measure such a change with the `stackSize` of `Rt.OnSmallStack`; `DOTNET_DefaultStackSize` does not reach those threads.
  In code shared over classes each generic call and each `typeof` test takes slots for its lookup too, whether its arm
  runs or not. Making a derived list in `Fill` took it from 544 to 672 bytes a level on Arm64 and from 536 to 664 on
  x64; with every way to open the list in an inlined method of its own (`OpenReferences`) it takes 336 and 328. Three
  tests written out took `MergeDestination.Create` from 240 to 368; asked through a property they take 256
  (`NinoKind<TFormatter>.RawOrStrings`; [jit.md](jit.md), "Write a platform test that must fold", says when a property
  folds). `NinoDictionary.Read` would take 336 instead of 480 with every test asked that way, but .NET 8 then keeps the
  reader in memory for raw keys: those tests stay written out, strings alone ask, and it takes 512. Read the frames in
  the unoptimized listings of a Debug Nino.Core.dll: the `sub rsp` or `stp fp, lr` of each method that is on the stack
  during the nested read.
- Fold each group's result into the running one as soon as it is read, field by field through a `ref`, and never
  return the accumulating struct of vectors by value. Why: `peaks = Max(peaks, Max(a, b))` over a struct of four
  vectors held two groups at once and copied the field a three-vector group never uses, which the JIT stored to the
  stack and loaded back every round: with fewer instructions than the old loop, `DateTimeOffsetTupleArray` read in
  2,972 ns against 2,047; folded at once (`NinoSignedLanePlan.Raise`) the loop touches no stack and takes 1,850 (local
  x64 Haswell). Arm64, with 32 registers, showed a gain for both: read the x64 listing of a kernel tuned on Arm64.
