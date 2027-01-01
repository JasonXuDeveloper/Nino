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

- Check a block read's bools in the pass that moves the values, at every width (runners).
- Check bytes at a fixed stride eight at a time into four accumulators (runners), and from 64 of them on in a pass
  where a vector holds several and their places repeat within seven vectors (M4).
- Check a contiguous bool run with its copy into fresh storage. For a two-vector window, read and check both
  ends before storing, so the same form can reuse an existing array. Use the separate validator only for
  longer reused runs and scalar lengths without a fused store.
- Skip the bool prepass when the read plan only calls `ReadBlock`; reuse the validated bool byte; share the canonical
  validation with `Reader.ReadBool` (M4).
- Check value ranges with subtract-and-OR on 8-byte numbers, all fields of a value in one pass, under the cost rule
  (runners; the one pass for all M4).
- Check while copying wherever the storage is fresh, from one vector on (#462: a local Xeon; the lower limit M4).

## Bools

- Check a block read's bools in the pass that moves the values, not in a strided pass before it: OR each vector as it
  is stored into the accumulator of its place in the group and mask them once after the last group (the store policy
  `Copied` of the one lane loop, `LanePlan.Checks`; `NinoSeen`), at every width and on every CPU. Evidence: 1,000
  `Waypoint`s deserialized in 0.922 times the time on EPYC 7763 (1,360 to 1,240 ns, floor 1.000) and 0.965 on 9V74 VMs
  without AVX-512, writes unchanged (.NET A/B run 41079230729), 0.967 on Neoverse-N2 (run 41052335826). Arm64 kept the
  strided pass for a while because the check cost the inlining of its loop (`jit.md`, "Inlining budget"); as a policy
  that folds away for other types it does not. Reads of 1,000 there against the strided pass (M4, .NET 11, cycles):
  `(int, bool)` 0.54, `(long, bool)` 0.69, `(long, bool, long)` 0.81, `Waypoint` 0.85, `(int, long)`, which has no
  bool, 1.00 (#587).
- Check bytes spread at a fixed stride (`NinoChecks.Together`: nullable flags, the bools of blocks copied whole) eight
  at a time into four accumulators, OR-ed once at the end: one accumulator is a chain of dependent ORs, one cycle per
  byte. Evidence: 1,000 bytes 15 apart in 155 ns instead of 535 on a 2.1 GHz AVX-512 Xeon (four a step: 195); on
  GitHub's runners 1,000 `Waypoint`s (a bool at offset 14 of 15) deserialized in 0.81 to 0.93 times the time on every
  CPU (EPYC 7763, 9V45, 9V74, Xeon 8573C and 8370C, Neoverse-N2).
  - From 64 flags on take a `NinoCheckPass` where a vector holds at least two of them and their places repeat within
    seven vectors: strides to 8, with 32-byte vectors the even ones to 16 too. Why: a round that short ORs each vector
    into the register of its place and applies the masks once after the loop, so a vector costs a load and an OR; a
    longer one loads a mask with every vector, which lost (1,000 bytes 15 apart: 211 ns with 64-byte vectors and 325
    with 32-byte ones against the 155 above). Evidence (M4, `(int, bool)` reads while they checked their bools first,
    cycles): 0.976 at 48 and at 64, 0.932 at 100, 0.814 at 1,000. x64 is unmeasured (#587).
  - Keep the scan inlined in each of its entries (`Flags`, `ValidFlags`, `Bools`): one more method between the caller
    and the loop cost 40 instructions and 4 to 5 cycles a read (M4) (#587).
- Check one to three flags first and without a branch on how many there are (the first, the one at `count >> 1`, the
  last), and compute a loop's offsets only where the loop runs (`NinoChecks.Together`). Why: a pass asked for first,
  seven offsets and one more saved register pair are most of what a read of two slots does. Evidence (M4, instructions
  of eight reads, main → asking for a pass first → now): one `byte?` 1,641 → 1,666 → 1,456, two into storage in use
  1,157 → 1,157 → 1,125, four 1,725 → 1,780 → 1,628; cycles against main .92 for one, .94 to .96 for four to seven into
  a new array, 1.03 to 1.06 for four to seven into storage in use (#587).
- Check a one-byte contiguous bool block directly. Its first byte is also its first possible invalid byte, so it can
  skip the runtime's search without changing the diagnostic. Keep the runtime search for every other length. Eight
  randomized first-read runs per binary, with two identical baseline controls, found a repeatable singleton gain on
  the M4. Warm singleton results favored the fast path at offsets 0 and 7 and varied at offset 1. A 32,800-element
  regression in the unpinned fixture did not reproduce with fixed cache-line positions and randomized A/A/B. The
  checker grew from 33 to 51 IL bytes, 96 to 144 Arm64 FullOpts bytes, and 54 to 77 x64 ReadyToRun bytes across
  SSE4.2, AVX2, and AVX-512 listings. All 24 serialized outputs matched and reuse allocated 0 B.
- Check a run of bools from 33 bytes on with the pass every other flag takes (`BoolCopy.Pass` into new storage,
  `FlagPasses.Valid` before a copy into storage in use), and time the first read of a process before giving another
  class of runs to a pass. An earlier long scan was withdrawn for the 0.8 ms it added to the first read, and this one
  costs as much (M4, 100 bools: 1.09 → 1.72 ms into a new array, 1.04 → 2.14 ms into storage in use); it is taken now
  because the pass is the one flag kernel and most of its first use could be cut (`jit.md`, "Startup"). Evidence (M4,
  .NET 11, cycles of eight reads against the kernel of its own before): 100 bools into a new array 240 → 276 to 295,
  1,000 1,104 → 1,196; into storage in use 100 318 → 291, 1,000 1,201 → 807 (#587). 1,000 into a new array read in 1.04
  of the time on the EPYCs 7763 and 9V74 (7 cycles a read, with vectors of 32 bytes and of 64) and 1.045 on Neoverse-N2
  (15), level on the Xeons (run 52863386257). It is not the loop, which has the same operations, but what surrounds it,
  about 197 instructions a run against 175 with AVX2 and 148 operations on the vector pipes against 130 on Arm64: what
  the rounds leave takes a whole one more, cleared and gathered again, where single vectors took it before.
- Let a checking pass write its outcome only for a run that is not valid (`NinoRoundPass.CopyMany`). Written behind the
  last vector for every run, the caller loads it and branches on it, and that load waits for the store. 1,000 bools
  read into a new array went from 1.04, 1.04 and 1.045 of the time before #587 (EPYC 7763 and 9V74, Neoverse-N2, run
  52863386257) to 1.02, 1.03 and 1.01 (run 53070754226); an M4 took the same cycles with and without it, 1.02 of those
  before #587.
- Send more than two vectors that the rounds leave through the loop once more, where one mask serves them all too, and
  time a change to a pass's end on reads that allocate, not only on the copy. Ended straight with the round's first two
  and last two vectors, one vector and one join fewer, an M4 read 1,000 `int?` into a new list in 1.12 of the cycles
  and 1,000 `long?` in 1.04 to 1.05, bools level (.NET 11, three processes a side; taken back). Into a list that exists
  the same code was level. The loads and stores are the same in the same order, and moving the code (six places) or the
  data (eight) changed nothing, so the cause is not known. Gathering once for the rounds and the one that closes them,
  where both start with an element, was not worth its condition in the shared loop: 5 instructions fewer with AVX2 in
  one run of four and 9 vector operations on Arm64 (4 of 112 cycles by the model of Neoverse-N2), and an M4 read 1,000
  bools in the same cycles.
- Use the checked raw-array entry for fresh bool arrays. Read the length and bound the payload before allocating,
  and publish the new storage only after the checked copy returns. The plain list similarly fills private storage
  before publication. For a reused list, check first so a rejected byte cannot change its contents or count.
  Fresh bools take the checking copy at every width (`BoolCopy.Pass`) from 33 bytes on. A 16–32-byte window
  (`CopyWindow`) validates captured registers before either store, so it fills storage in use as well. For 32 bytes on
  AVX2, the window is one vector. Counts of one and four use scalar stores from a validated load. The guarded-page tests
  exercise all three widths in software where hardware is unavailable. On native Arm64, LuminPack rc.3's actual
  benchmark calls `LuminPackInputPolicy.CopyBooleans`, which also fuses an OR reduction with the copy. The generic
  generated bool formatter's direct copy is a different entry point. In three local Arm64 A/B rounds, the 1,000-element
  direct array read went from 58.62 to 38.30 ns, against 37.70 ns for allocation and copy alone. The benchmark entry
  went from 59.38 to 47.61 ns against LuminPack's 43.57 ns. At 32 elements the benchmark entry went from 12.05 to 5.78
  ns against 6.51 ns. Allocation counts stayed equal. Native x64 throughput was not measured in this round.
- Give a run of 16 to 32 bytes an inline window of its two ends, not the call of a pass, for every checked element
  whose stride divides 16 (`NinoChecks.CopyWindow`: bools, nullable slots). Why: the call and the pass's set-up cost a
  run of one or two vectors 4 cycles, the window's test costs longer runs 0.7. Evidence (M4, eight reads of a list of
  one `long?` into storage in use, cycles): 76 before, 108 through a pass, 77 through the window. Tried and dropped for
  short runs of bools: the tests that are alike in every vector made once behind the run (5 of 22 instructions fewer,
  150 bools 319 → 316 and 8 bools 277 → 273 cycles for eight reads: noise), and the pass behind a method of its own to
  keep the short runs' tail calls (3 bools 246 → 266, 8 bools 278 → 289) (#587).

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
    do (`NinoPhase8`) (#587).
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
    to 340. The outlined constructor of the window pair cleared a 192-byte frame and reloaded five vectors.
    The AVX2 loop went from 415 to 496 to 411 bytes, with no constructor call or stack frame in the last
    listing. Recheck 32 and 1,000 values at each placement on native x64.

- Check ranges of values in a run (Untrusted mode's bool, DateTime, decimal, DateOnly and TimeOnly fields,
  `NinoValueChecks`) with subtraction and OR, all fields of a value in one pass (`NinoCheckPass.ForFields`). Per stride,
  tables of masks and bounds repeat over lcm(stride, vector width), each vector ORs `(bound - (v & mask)) | (v & mask)`,
  taken as 8-byte numbers, into the accumulator of its place in a round, and the bits a valid value leaves 0 are tested
  once at the end. Several fields can share 8 bytes: one at most its bound takes nothing from those above it, one past
  it sets its own top bit. Use the vectors only when they cost less than the branch-free scalar loop per field: at least
  half a field to 32 bytes of vector (`2 * stride <= fields * min(width, 32)`). Evidence (local Xeon, AVX-512, 1,000
  values): unsigned `GreaterThan` compares were slower than scalar (a bool/DateTime/int/double struct 1,616 ns against
  1,526; a 48-byte struct of every kind 9,849 against 5,658); subtract and OR with the cost rule took 1,535 and 5,644
  against main's 3,806 and 12,040 (main branched per field), DateTime[] 382 against 1,914; on runners the Untrusted list
  case (1,000 structs with a DateTime and a bool) took 0.47-0.69 times main's time on every CPU. Passes, not fields, set
  the cost: when that struct's bool joined the DateTime's 8-byte lanes, the case took 11-20 % less time on x64 runners
  with the over-read fix included (round 129, dotnet-ab runs 42341861781 and 42365821207); since #587 there is only the
  one pass (M4, arrays of 1 to 1,000: `DateTime` read in 0.61 to 0.97 of the cycles, `TimeOnly` in 0.37 to 0.99,
  `DateTime?` in 0.5 to 0.86 up to five values and 0.95 to 1.03 from eight on; x64 unmeasured). Arm64's 16-byte vectors
  keep the struct scalar by the cost rule (48 > 32), on par there.
- Let a plan of check passes say what it leaves to the scalar loops (`Plan.Left`), and give the passes every value
  where values lie end to end; only with a larger stride is the last value checked field by field, since its stride may
  end in another object. Why: after its passes the check walked every pair of fields again and sent the last value
  through all scalar loops, which cost eight `TimeOnly` 53 instructions a read more than the loops alone; without it
  the read takes 0.81 of the old instructions and 0.88 of the cycles (M4, #587).
- Compile a scan optimized from its first call (`AggressiveOptimization`), and keep its tables in registers for a whole
  round (`NinoCheckPass`, rounds of up to seven vectors, #587). Why: the scan before #587 behind a gate of 256 bytes ran
  its 496-byte instrumented Tier 0 loop on Arm64 until it reached the 156-byte Tier 1 body; compiled optimized from
  entry warm `DateOnly` reads improved, while a process's first read of 1,025 items stayed 9 to 11 % slower than two
  identical baselines. The code at 128, 256 and 512 bits was 188 to 212 bytes with the period's tables loaded for every
  vector, 113 to 141 with one mask and bound in registers (x64 listings; timed on Arm64 only).
- Take the bases of tables with `NinoUnsafe.GetArrayDataReference`, not through an index: the indexed bases of two
  tables kept two length checks before the loop (224 → 200 Arm64 bytes, x64 230/231/263 → 207/208/240 at 128/256/512
  bits, no repeatable change of the time; `44016216`).
- Check while copying into fresh storage, from one vector on: the check costs an operation or three per vector the copy
  loads anyway, a pass of its own loads them again. Fused, fresh reads of DateTime, DateOnly and a 12-byte mixed record
  gained at equal allocation, DateTime near 64 KiB 9 to 29 % (M4, `a5812f25`); a limit of 4 KiB before it was dropped
  (#587). Give every collection that kernel, never one formatter: it is `NinoChecks.CopyValues` (bools through `CopyBools`, the
  rest through `NinoValueChecks.TryCopy`), reached from `NinoRuns.Read`'s raw branch, `Reader.ReadUnmanagedRaw` and the
  raw array and list formatters, with `fresh` passed by the caller that knows its storage is unpublished (a new array or
  list, an empty Queue's or Stack's slots past its count, rented and gathered chunks); existing values keep the
  check-then-copy, so a rejected read leaves them as they were. Why: only `T[]` had it, and `List<T>` paid two passes.
  Evidence (#462): UntrustedTest's `List<CheckedSample>` of 1,000 (24 bytes, one pass) read in 2,244-2,795 ns (median
  2,423) against the base's 2,847-3,328 (median 3,014), MemoryPack 2,410-2,886 in the same processes: 1.20 times
  MemoryPack's time before, 0.97 after (local Xeon Emerald Rapids, six alternated processes a side, server GC,
  in-process loop). It gained on this Intel CPU too, where Memmove's line writes beat vector stores into a new array for
  a plain copy (`NinoUnsafe.CopyToNew`): the second pass over the data cost more than the stores' line reads.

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
- Fold each group's result into the running one as soon as it is read, field by field through a `ref`, and never
  return the accumulating struct of vectors by value. Why: `peaks = Max(peaks, Max(a, b))` over a struct of four
  vectors held two groups at once and copied the field a three-vector group never uses, which the JIT stored to the
  stack and loaded back every round: with fewer instructions than the old loop, `DateTimeOffsetTupleArray` read in
  2,972 ns against 2,047; folded at once (now `NinoSeen`, one field per vector of a group) the loop touches no stack and
  takes 1,850 (local x64 Haswell). Arm64, with 32 registers, showed a gain for both: read the x64 listing of a kernel
  tuned on Arm64.
