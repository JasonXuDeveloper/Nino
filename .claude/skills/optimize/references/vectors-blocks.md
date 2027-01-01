# Blocks of padded structs (.NET)

Part of the `optimize` skill ([vectors.md](vectors.md) holds the general loop rules): moving blocks of padded structs
and runtime entries with permutes and lane groups, the ISA gates and Ice Lake measurements, when an array may be allocated
uninitialized, reservations, and the scalar block read and write paths measured on `BlockWaypoint`.

Platform scope: a bullet that names a GitHub runner run (or "runners") was measured on every runner CPU. The others
were timed on a local Apple M4 (Arm64, default JIT) or, where they say so, on an emulated x64 AVX2 guest; their x64
evidence is listings only (Crossgen2, cross-JIT), and the rules lists mark them "M4". Measure on native x64 before
carrying such a threshold or verdict there (`benchmark`).

Contents: [Rules](#rules), [Permutes and lane groups](#permutes-and-lane-groups), [Per-CPU gates and Ice
Lake](#per-cpu-gates-and-ice-lake), [Reservations and allocation](#reservations-and-allocation), [Scalar block
reads](#scalar-block-reads), [Block writes](#block-writes).

## Rules

- Write a runtime's strided entries through the block path (runners).
- On Arm64 move values over 8 bytes in partial lane groups on the 16-byte grid; read values over 16 bytes in groups
  that fill whole memory vectors and check their bools as those are stored (runners).
- On Arm64 count the store instructions of a write's plan beside its loads and lookups: two vectors 16 bytes apart, the
  first on a multiple of 16, are one `stp` (runners; the plans so chosen owe a run of their own).
- Give a value of up to 16 bytes a vector of its own of 16 bytes, never of 32 (EPYC 7763; the plan so chosen owes a run
  of its own).
- Describe a new shape to the one solver as windows, lookups and stores; it gives the one loop over groups a plan at
  every width. Never write a loop for a shape (runners).
- Select the width by hardware acceleration and the permute by VBMI support. Compare the same cases
  across runners and source placements, especially the 8370C.
- Allocate uninitialized only where every byte, padding included, is written; add nothing to `ArrayFormatter` or
  `ListFormatter.Deserialize` (runners).
- Reserve a fixed-size queue's count and segments, and a raw sorted list's count and pairs, together; patch an exact
  concurrent queue's count from the items written; skip the initial clear for large canonical raw results; keep empty
  fixed-stride writes on the shared reservation.
- Treat the `BlockWaypoint` scalar read-tail variants (dual cursors, fewer zero stores, exact-map stores) as
  code-generation results: none gained repeatably with SIMD on (M4).
- Specialize the one-item block write only through an 8- to 16-byte prefix of two word stores plus one mapped byte;
  keep the write countdown (M4 timings; offline x64 listings).
- Start the groups of a run on a boundary only from 1,024 bytes on and search for the step to it (M4; x64 unmeasured).
- End a run of groups with one that always moves; in a run of 6 KB and more it too goes by the loop's own instructions
  (M4; x64 unmeasured).
- Move a short run whole in one method, the values after its last group included, and test a checked read's
  accumulators before anything that may call (M4 timings; x64 listings).
- On Arm64 write 128 or more 32-byte values with a 17- to 31-byte prefix as whole wire vectors on the 16-byte grid (M4;
  runner numbers owed).

## Permutes and lane groups

- Give values whose block is their first bytes vectors of their own, none of them shuffled, where packed vectors would
  be no fewer (`NinoLanes.Apart`, a plan like the others): four 25- to 31-byte blocks of 32-byte values are four
  32-byte vectors on AVX2, two are four 16-byte ones on Arm64 and SSSE3; a read clears the bytes past the block with an
  AND. What a vector stores past its value the next value's vectors store again: groups go in ascending order, and at
  least one value is left to the plan of one value, whose second vector ends with the block (`LanePlan.MovesOne`). Why:
  one store more costs less than the lookups or the lane blend of a packed vector. On a tie take the closed group on
  Arm64, where a one-register lookup costs what the AND does and no value is left alone (eight reads of eight 15-byte
  blocks 106 cycles against 123, M4), and the values apart on x64, where shuffles wait for one port (not timed).
  Evidence: one rule in place of three loops for this shape (#587). M4 cycles before → after: `FiveTuples1000` read
  2,656 → 2,439, 200 29-byte blocks read 2,934 → 2,748 (eight reads) with 0.85 of the instructions, 100 written level
  with 0.76 of them, 39-byte blocks of 40-byte values, which had no plan, 5,754 → 3,647. x64 listings: 12 instructions
  for four values both ways, no stack access. On Haswell eight loads before eight overlapping stores wrote
  `FiveTuples1000` in 1.41 µs against 1.51-1.57 by packed lane groups (`eba6fe25f`), and two 128-bit stores a value
  lost on `FiveTuples32`. Four loads and four stores take the time of those eight on the EPYC 7763: 696 → 687 ns
  written, 1,470 → 1,485 read (run 53070754226). Never by 32-byte vectors where 16 bytes hold a value: they make no
  store fewer, and of stores 5 bytes apart 31 of 32 cross a 32-byte boundary, 15 of 32 by 16 bytes. `IdleSave`, whose
  `Dictionary<int, byte>` of 120 is 5-byte blocks in 16-byte entries, took 308 to 325 ns so on the EPYC 7763, 228 to
  260 by a 16-byte load, shuffle and store a value (run 53070754226). llvm-mca's znver3, which knows no such access,
  says the opposite: 1.00 cycles a value against 1.18. The plan that is now left owes a run of its own.

- Check the actual short read loop before adding an array fast path. For `FiveTuples32` on Arm64 a separate block-array
  entry regressed, passing the checked count in place of recovering the array's length gave mixed results, and inlining
  the loop removed a call without a repeatable gain (M4, alternating processes). The LuminPack format copies 32-byte
  values there while Nino expands 29-byte records.

- Move every block map through one plan and one loop: `NinoLanes` gives for a group of values the windows to load, the
  lookups of each vector and the places to store (1 to 4 vectors of 16, 32 or 64 bytes), `LanePlan` makes JIT-time
  constants of them, and `NinoBlockCollections.Lanes` with `NinoGroupPass.Run` is the loop; what a type needs beside it
  is a policy of the store (its bools' check, a signed field: vectors-checks.md). Why: the AVX-512 groups, the
  three-window word plans, the pair permutes, the lane groups, the short runs and the blocks that are their values'
  first bytes had twelve loops and three kinds of plan, and each new shape added one. A plan with 64-byte vectors is
  made of whole words where it can (`vpermd`, `vpermt2d`), of any bytes with VBMI. Evidence: `Internal/Blocks` 1,200
  lines shorter; the solver and the 64-byte rules it replaced give the same group and vector count for 583 layouts, and
  24-byte values with 12- or 20-byte blocks newly get a word plan without VBMI; on the M4 runs of 1,000 written and
  read in 0.54 to 1.01 of the cycles (#587). The 64-byte plans against the loops before, 1,000 values on EPYC 9V74 /
  Xeon 6975P / 8370C (run 53070754226): `Waypoint` written in 0.95 / 0.99 / 0.98 of the time and read in 0.98 / 1.00 /
  0.99, `DateTimeOffset` 0.98 / 0.94 / 1.08 and 0.64 / 1.06 / 0.85, `KeyValuePair<int, (int, bool)>` 1.00 / 1.00 / 1.03
  and 0.79 / 0.88 / 0.85, `HashSet<int>` 1.00 / 0.98 / 0.93 and 0.99 / 1.01 / 0.94.
- Do not align a run of lane groups below 1,024 bytes (`NinoGroupPass.AlignedRun`); from there on search for the
  step to the boundary (`PastBoundary`), never compute it from the address. Why: a store across two cache lines costs about
  a cycle, the way to the boundary 10 to 20: every load and store after a computed step waits for the writer's position
  (a modular inverse in #355 slowed the 32 int/long pairs the same way), a searched one mispredicts a branch where
  positions vary. Evidence (M4, `(int, long)` writes through `Serialize` at another address each call, cycles
  unaligned / computed / searched): 32 values 31.8 / 41.4 / 35.5, 48 40.0 / 60.8 / 51.6, 64 49.9 / 60.1 / 56.4, 150
  102.6 / 99.8 / 106.8, 400 268 / 253 / 262; at one address 200 values took 137-141 unaligned and 107 aligned. x64 is
  unmeasured: check 32 to 100 pairs there first. Time such a choice through the public entry that computes the address:
  a probe that knew its addresses early showed 1.3 times the speed where `Serialize` took up to 1.8 times as long.
- Move every group of a run of 6 KB and more by the loop's own instructions, the first one before the boundary and the
  last one, which ends with the run, included (`NinoGroupPass.Run`; `NinoUnsafe.MinUninitializedArrayBytes`: a new
  array of that size is memory nobody has written). Why (not understood, only measured): on the M4 one 16-byte store to
  the destination by another instruction made the loop 40 % slower into memory outside L1 (718 → 1,004-1,031 cycles per
  16 KB over 512 buffers); loads there cost nothing. Evidence, the first group (1,000 values through the public entry,
  beside the loop → in it): `(int, long)` reads 1,114 → 1,005 cycles over 512 arrays and 905 → 817 over 64, writes of
  1,001 767 → 715, `(byte, int)` reads of 1,001 1.21 times as fast; the last group (eight reads into new arrays): 200
  29-byte blocks 7,168 → 5,941, 1,000 15-byte ones 13,888 → 12,426, 1,000 `(int, long)` 13,620 → 12,209, nothing where
  it overlaps the group before it. Under 6 KB a last group in the loop is 3 % slower, a group beside it reuses the
  masks the loop keeps in registers. Into one array all forms are level: time a loop also into memory outside L1 and
  into new arrays, every build writing the same buffers (with a set of buffers each, two copies of one build differed
  by 3 to 27 %).
- End a run with a group that always moves, never behind a test whether the groups before it reached the end. Why: runs
  of changing lengths mispredict that test, a value moved twice costs 1 to 1.6 cycles. Evidence (M4, eight reads of one
  to eight 29-byte blocks): 354 cycles with the test, 301 without. A plan that leaves values to be moved alone anyway
  leaves the rest to them (`LanePlan.LeavesRest`). Dropped (M4, eight writes or reads): values apart in groups that
  step back for the last ones, four 25-byte blocks 157 → 170 cycles; two values always alone, one of them stored twice,
  three 29-byte blocks 150 → 158; the odd value of a closed group alone, 199 to 203 blocks 6,231/5,987/6,145 →
  6,622/6,517/6,567.
- For a block map that selects one aligned word from a 12-byte stride (a `HashSet<int>`'s entries), use three whole
  loads and two two-source dword permutes (a plan's third window, `Avx512F.IsSupported`), as LuminPack 2.0.0-rc.3 does;
  two loads cannot fill 64 bytes. Keep the shared lane writer on AVX2: the rejected eight-word AVX2 loop used three
  full-width `vpermd` and two blends against one `vperm2i128` with two lane-local `vpshufb` in the 13-instruction steady
  loop per eight values. In run 48845041860, the AVX2-only EPYC 7763 had base/head ratios of 0.58 and 0.59 for HashSet
  and RandomIntSet, while AVX-512 runners ranged from 1.25 to 1.82. Keep the existing Arm64 lane kernel: the `ld3` and
  four-way scalar trials both lost to it in alternating Arm64 runs.
- Keep the existing top-level writer for fixed-width arrays. The #355 trial reserved the final buffer slice with
  the sized formatter and advanced the buffer after writing. On local Arm64 the 1,000 byte/int pairs were mixed
  and the 1,000 int/long pairs slowed in both rounds, with identical wire bytes.
  Skipping the alignment search for writes up to 512 bytes helped the 32 int/long pairs locally, but the byte/int
  control lost ground against LuminPack in both Arm64 rounds. The bytes matched. Since then every run under 1,024
  bytes skips it (`AlignedRun`, above).
- Compare record widths before comparing the array kernels. LuminPack's generated byte/int and int/long writers
  select a native storage tag on local Arm64 and copy 8 and 16 bytes per item respectively. Its five-tuple writer
  selects the unmanaged array path and copies 32. Nino's corresponding strides on the wire are 5, 12 and 29.
  On local Arm64, squeezing the final compact byte/int lookup store to eight bytes lost to the existing loop.
- On Arm64 write a run of 128 or more 32-byte values whose blocks are their first 17 to 31 bytes as whole wire vectors
  on the 16-byte grid (`NinoWireVectors`, a group of sixteen values under the shared loop; .NET 10+ on CoreCLR).
  Sixteen blocks are as many 16-byte vectors as a block has bytes, each a load inside one value or an `ext` of one
  value's end and the next one's start: a store per vector, none overlapping, in `stp` pairs. Why: the gain is the
  grid, not the instructions (29-byte values, 1,000 of them, cycles a value: 1.15-1.35 on the grid, 1.45-1.54 off it,
  lane groups 1.50-1.55, memmove of the same bytes 1.25-1.30). Evidence (M4, .NET 11, 8 placements): `FiveTuples1000`
  writes 1,625 → 1,199 cycles (1.36 times main's speed), `FiveTuples100000` 278,200 → 250,735 (1.11); 65 to 96 values
  lose or break even, 128 gain 3 to 11 %. llvm-mca, cycles a value: Neoverse-N2 2.03 → 1.50, V2 and V3 2.02 → 1.25, N1
  3.02 → 3.19; the runners owe the gain over lane groups (the shared loop and the hand-written one before it are level
  on V3, 485 and 497 ns, the rounds overlapping, run 53070754226). Address a round from its middle: an unaligned vector
  access more than 255 bytes ahead costs a `mov`.
- Do not write `(int, long)` runs through one two-register lookup per store or as five whole vectors on Arm64 before an
  N2 runner says so: llvm-mca gives 8.65 / 4.39 / 6.52 / 4.39 and 7.22 / 4.02 / 5.22 / 4.02 cycles per 64 bytes on
  N1 / N2 / V1 / V2 against the lane groups' 8.05 / 5.64 / 6.44 / 5.64, but on the M4 1,000 pairs were level with main
  and 100,000 are bound by memory (the bytes read and written, copied alone, take the same time). Not built.
- Give a short run one method that moves all of it with the plan's constants, the values after the last group included,
  instead of a driver, a shuffle per value and a scalar rest with a test and a call each. Close the group for that: its
  last window ends with its last value and its last store with the last target, so any run from one group on is whole
  groups, the last one ending with the run. Evidence (M4, .NET 11, public entry, geometric mean of the speed against the
  branch before it, runs of 1-3 / 4-8 / 9-24 / 25-64 values; 0.98 to 1.07 from 200 values on), first with a plan of its
  own for up to 64 small values:

  | Values | Reads | Writes |
  |---|---|---|
  | (byte, int) | 1.30 / 1.70 / 1.63 / 1.47 | 1.13 / 1.49 / 1.14 / 1.12 |
  | (byte, short) | 1.28 / 1.70 / 2.13 / 1.12 | 1.11 / 1.37 / 1.48 / 1.00 |
  | (int, bool) | 1.35 / 1.43 / 1.53 / 1.34 | 1.12 / 1.31 / 1.30 / 1.21 |
  | (int, long) | 1.11 / 1.07 / 1.48 / 1.10 | 1.07 / 1.03 / 1.23 / 1.06 |
  | (long, bool, long) | 1.29 / 1.31 / 1.19 / 1.08 | 1.20 / 1.17 / 1.16 / 1.05 |

  On x64 (listings only) the AVX2 `(int, long)` driver went from 162 to 94 instructions for writes and from 113 to 67
  for reads, `WriteEach` from 65 to 48. One closed plan for every length then replaced the two (#587; cycles against
  them, 8 / 16 / 32 / 100 values): `(byte, int)` written 0.98 / 0.97 / 0.97 / 0.95 and read 0.94 / 0.96 / 0.98 / 0.96,
  `(int, long)` written 0.85 / 0.94 / 0.95 / 0.98 and read 0.87 / 0.96 / 0.99 / 1.00, `(long, bool, long)` written
  0.83 / 0.91 / 0.87 / 0.94 and read 0.72 / 0.77 / 0.80 / 0.85; only `(byte, short)` writes lose, 1.5 cycles a call at
  8. Dropped there: groups of eight `(byte, short)` instead of six, which cost no store more: eight took 0.91 of the
  cycles, six and seven 1.3 to 1.4 times, as they no longer filled a group and moved one at a time.
  On Arm64 a long run is written by an open group again where that takes fewer store instructions (`(byte, int)`,
  `DateTimeOffset`, 9-, 10- and 15-byte blocks, `(long, bool, long)`: "Count three", below), from about five values past
  its group on, as by the loops before #587. A shorter one takes the group of the fewest values or, where that has no
  plan, the closed group long runs had (`NinoLanes.Closed`: `Waypoint`, `(long, bool, long)`, the entry of a short and a
  long); one at a time go only values set apart below their reach and the first four `DateTimeOffset`s, as before. On
  the M4 the open group gives back at 32 values part of what the closed one had gained (cycles over the loops before
  #587, closed → open: `(byte, int)` 0.94 → 1.02, a short and a long 0.88 → 0.96, 9-byte blocks 0.90 → 0.97,
  `(long, bool, long)` 0.93 → 0.96); up to 6 values the two read alike.
- Let a run too short for the plan of 32-byte vectors take the one of 16-byte ones, and only a run below that one's
  group go value by value (`TryLanes` asks for 64-byte groups, 32- or 16-byte ones, one 64-byte vector of few values,
  16-byte ones). Each question is a constant or one compare in the condition itself, or the paths a type never takes
  cost its collections their inlining budget (`jit.md`, "Fold what is dead for a type") (#587).
- Test a checked read's vector accumulators right after its last group, before anything that may call. Why: no vector
  register survives a call on x64, so one test at the end of the method keeps them on the stack around every cold
  call. Evidence (x64 listings of the `(int, bool)` read driver): AVX2 129 instructions with 2 stack accesses → 93 with
  none, AVX-512 87 with 8 → 70 with none.

- Write a runtime's strided entries (a `HashSet<T>`'s or `Dictionary<K, V>`'s entry array) through the block path
  (the storage elements, `NinoEntryFormatter` / `NinoMapEntryFormatter`: a block map of the value, or the key and value,
  at their offsets in the
  entry; `NinoMemoryItem` for slots moved as their memory; `NinoRuns.Write`, read by `NinoEntries`), never one
  `Write` per entry: the permutes pack them like any padded struct. Evidence (GitHub runners, runs 40842440261 and
  40865180098, n=12-48 a CPU, floors 0.99-1.01): 1,000-entry `HashSet<int>` serialize 0.34-0.49 times the time,
  `Dictionary<int, int>` 0.29-0.56, the polymorphic class array holding both 0.69-0.84.
- On Arm64, move values over 8 bytes in partial lane groups (`NinoLanes.Solve` with `partial`), as x64 without VBMI
  does: one at a time they took 1.44 µs for 1,000 `Waypoint`s on Neoverse-N2, in lane groups 0.43 (MemoryPack's copy
  of their memory 0.39). Take the partial groups' windows on the 16-byte grid there (the grid pass first, kept on a
  tie): two `Waypoint`s a step from `ldp` + `ldr` at 0, 16 and 32 and two 2-register lookups, against loads anywhere
  (0, 9, 25; a 2- and a 1-register lookup) at the same `Cost`, wrote 1,000 in 0.757 of the time (430 to 325 ns, floor
  1.002, .NET A/B run 41164356389; every other case on par). A register move may have been part of that loss: 9 and 25
  lie 16 bytes apart in two lookups (`NinoLanes.Spread`, [vectors.md](vectors.md)). Measured and not taken
  (`WaypointPackProbe`, run 41159851472, against the old groups on Neoverse-N2): four values a step from six grid loads
  with a 3-register lookup 0.62-0.67 and the grid pair twice a step 0.61-0.66 (no clear gain over the pair's 0.66-0.70,
  and two groups a step cost `HashSet<int>` writes before), a scalar pair of 8-byte loads with the bool put in by `bfi`
  1.34, a 16-byte load with the bool loaded into lane 14 (`ld1` lane) 1.20.
- Count three for each store instruction when two plans of an Arm64 write are compared (`NinoLanes.CostOver`), and on a
  tie take the one with fewer of them a value. Why: two vectors 16 bytes apart, the first on a multiple of 16, are
  stored by one `stp`; a closed group, whose last store ends with its last byte, has its vectors elsewhere and takes a
  `str` for each. llvm-mca sees a part of it: on Neoverse-V3 1.12 of the cycles for both cases below, an operation more
  to dispatch, and nothing on N2. Evidence (V3, run 53070754226, 1,000 values, medians): `Waypoint`s by two a group and
  the same loads and lookups took 263 ns stored at 0 and 16, 312 at 0 and 14; `DateTimeOffset`s 176 by three a group at
  0 and 16, 242 by four at 0, 14 and 24. Seven loops of that run fit within 3 % to the larger of (lookups + register
  moves + vectors stored) / 2, with 0.17 more for each vector stored alone, and (loads + vectors stored) / 3 cycles a
  round at 3.8 GHz; where the two are equal (`HashSet<int>`, `IntDictionary`) a round takes 15 to 30 % more. By it the
  1,250 block shapes that had a lookup loop before #587 are written in 0.75 of its cycles on average and 1.01 at most;
  without the count and `Spread` it was 0.80, and up to 1.32. On N2 (the same without the 0.17) 0.77 and at most 1.07,
  in 19 shapes, none a layout of a benchmark. The plans so chosen owe a run of their own, and so does Neoverse-N2, where
  no run timed a closed group. What lost (by the model):
  - the tie alone, a count of one or two: `(long, bool, long)` keeps three single stores for two values (1.45 of the
    cycles before); four and more: 13-byte blocks of 16 bytes lose the plan of values apart (0.67 → 1.00), at six
    29-byte ones too (1.33 → 1.75)
  - the count in the plan of the fewest values (`Few`), which then leaves its last value open, where `LanePlan.MovesOne`
    needs it closed, or in reads, whose stores are whole memory vectors by any plan
  - a lookup in two registers counted as dearer than one in one: `Waypoint`s go off the 16-byte grid, which Neoverse-N2
    refutes (the bullet above)
- Take a benchmark type's map from its listing or its `NinoBlockPlan`, never from a tuple of its fields. Why: the
  runtime lays a tuple out its own way, and another layout is another plan. `Waypoint` keeps its bool at 16 and has a
  closed group of two, `(float, float, (int, short), bool)` keeps it at 8 and has none: a test and a timing of the tuple
  passed and said nothing of the case that was slower (#587).
- Read values over 16 bytes whose blocks never fill whole vectors in four of memory in groups that fill whole memory
  vectors (8 24-byte values in three vectors, each one `vpermt2b` of two 64-byte loads, aligned stores), and check their
  bools in the same pass (vectors-checks.md, "Bools"; the strided scan only names the bad one). Evidence (GitHub
  runners, run 40935400095, n=12): 1,000 `Waypoint`s deserialize in 0.77-0.85 times the time on EPYC 7763 and 9V74, Xeon
  8370C and Neoverse-N2. Rejected: one 64-byte load permuted into 128 bytes of memory per four values (`vpermb` twice,
  overlapping stores), 1.3 to 1.4 times the time of lane groups on a local AVX-512 Xeon.
- Rust's fixed-size blocks: `optimize-runtimes`, references/blocks.md.

## Per-CPU gates and Ice Lake

- Select 64-byte vectors by hardware acceleration and two-source byte permutes by AVX-512 VBMI.
  Use the same group loop at all source placements. The older model-dependent gates masked differences
  that now need runner verification. For 1,000 Waypoints the pair permute took 0.64 times the lane
  groups on Xeon 8573C, 0.74 on EPYC 9V45, 0.97 on 9V74 and 1.44 on Xeon 8370C. Azure's Xeon 8573C
  (Emerald Rapids) hides AVX512-FP16 and AMX from its guests (lscpu in the job log), so the first gate, on FP16 (CPUID
  7.0 EDX bit 23), turned the 64-byte masks off there and wrote 1,000 padded 8-byte structs in 92 ns instead of 60
  (.NET A/B run 41020623184); gated by model, 8573C wrote them in 0.80 times the time of the FP16 gate and 1,000
  `Waypoint`s in 0.81 (pair permutes, 336 to 259 ns), the 8370C unchanged (run 41079230729). Include `Xeon` in the A/B
  line's CPU regex for any AVX-512 path, or Ice Lake goes unmeasured.
- Compare the 64-byte masks against the old 32-byte path on Ice Lake. GitHub's Xeon Platinum 8370C wrote 1,000 8-byte structs with a padding byte in 116 ns
  with 64-byte vectors and 83 with 32-byte ones (MemoryPack 88). Its 64-byte kernels on 8,000 bytes (aligned stores
  145 ns, a zero-masking load `Avx512BW.MaskLoad` instead of the `vpand` 147, unaligned 167-287) ran no faster than
  32-byte ones (144) and slower than Memmove (122) (`MaskKernelProbe`, run 40935400095): a zero-masking load buys
  nothing there, nor locally on Emerald Rapids (1.06 against 1.07 of Memmove). Keep the 64-byte write groups
  (`NinoVectors512.PermuteTwo`, vpermt2d) on Ice Lake: 32-byte ones (vpermt2d ymm, AVX-512VL) took 0.76-0.79 of their
  time in a native-buffer probe there (`TuplePackProbe`, run 41159851472: 167-173 ns against 220-226), yet in the
  benchmark 1,000 `(int, long)` serialized 4.5 % slower on the 8370C (234 to 245 ns, n=12, every round above 1.0; run
  41164356389). Ice Lake's VM there pays heavily for loads across cache lines (a 32-byte copy loop of 16,000 bytes
  from 8 bytes past a line: 430 ns, aligned 222, Memmove 160; 64-byte: 377 and 190): a probe kernel with fixed
  alignments does not predict the case, whose list and buffer land where the process puts them. MemoryPack's copy
  there is bimodal by alignment (117 or 250 ns in the probe, 112 in the case).
- Judge a group-write case that is bimodal across processes by the source array's alignment before suspecting the
  code: 64-byte write groups align the destination and load the source wherever the array lies, so a 1,000-entry
  `HashSet<NinoNullable<int>>` or `Dictionary<int, int>` (16-byte entries, 8-byte blocks) took 85-93 ns with the
  entries' data on a 64-byte boundary and 106-121 ns elsewhere, the same in base and head (the 1.2 times of #426 and
  #429; local, Emerald Rapids, pinned arrays bucketed by `address % 64`). Aligning the source first where it can be
  (address a multiple of 16) took those to 69-77 ns and `(byte, int)[]` 106-125 to 83-86, but `(int, long)[]`
  (12-byte blocks) 74-100 to 136-146: which side to align depends on block against value size, open in #430. Every
  round of one machine can read the same way and still say nothing of the code: 1,000 `DateTimeOffset`s wrote in 383 →
  415 ns on one Xeon 8370C and read in 858 → 910 on one 6975P (run 53070754226), with the same loads, one `vpermb` and
  one 64-byte store for four values on both sides, and in 0.91 to 0.98 and 0.64 to 1.00 on the other x64 CPUs. More
  machines of that CPU decide, not more rounds.
- Before probing kernels for a gap on one CPU, research that microarchitecture (Intel's optimization manual,
  uops.info, Agner Fog, Travis Downs, Chips and Cheese) and read the code both sides run, IL and asm, instruction by
  instruction: a probe then confirms a cost model instead of searching (the owner: "you keep guessing"). The Ice Lake
  TupleList gap (round 103): MemoryPack writes the raw 16-byte `(int, long)`s with one `CopyBlockUnaligned`, which
  .NET hands to glibc past 2 KB and glibc runs as one `rep movsb` past 2,112 bytes on FSRM CPUs (destination aligned,
  so its time depends on the source's offset to it: 117 or 247 ns); Nino packs 16 to 12 bytes with 4 loads, 3
  `vpermt2d` and 3 destination-aligned 64-byte stores per 16 values, and its loads split two lines unless the list's
  group starts on one: the 234 / 162 ns modes. On a Xeon 8573C (run 41180010041, `TupleCostProbe`): 188 split 64-byte
  stores 142 ns against 59 aligned, 250 split loads 97 against 80, 188 `vpermt2d` 59, the clock 4.0 GHz scalar and 3.1
  under zmm code; Nino's own write 74 to 144 ns by the list's place (identical code both sides). On Ice Lake (Xeon
  8370C) Nino's write groups therefore load from the line below each group (`NinoBlockCollections.WriteAligned` at the time,
  tables per place in the line, a second `vpermt2d` for the vector of blocks that spans three lines): 1,000 `(int,
  long)` serialized in 0.917 of the time (235 to 221 ns, every round 0.85-0.96, n=24, run 41181295487) and the
  `Dictionary<int, int>` entries in 0.809 (250 to 200 ns); other CPUs fold the gate (listings identical to main). Less
  than the 0.65 the model gave: the rest is the stores and the clock. Confirmed against main before it with a floor
  (run 41203402942, two 8370C jobs, n=24, base round against base round in the same jobs as the floor, `benchmark`):
  TupleList 0.925 (235 to 222 ns, every round 0.84-0.97; floor 1.001, 0.93-1.08), the dictionary 0.797 (every round
  below 0.93; floor 0.994), MemoryPack (same code both sides) 0.998.
- Do not retry the remaining Ice Lake TupleList gap (Nino 222 ns, MemoryPack 114 on the 8370C) with these; each loses
  by the model, so none was built (round 104). The gap is the store path: 12 bytes a value (the wire format) are at
  least 188 64-byte lines, and the 8370C writes lines with vector stores at about 0.76 ns each (16,000 bytes copied
  with aligned 64-byte vectors in 190 ns, r102) but with `rep movsb` at about 0.46 (MemoryPack's 16,000 bytes in
  112-117): 188 lines cost about 143 ns before any permute. 256-bit aligned groups (vpermt2d ymm): `vpermt2d zmm` and
  512-bit loads and stores are light AVX-512, which costs Ice Lake server parts at most about 200 MHz all-core (Intel
  in golang.org/issue/43925; Phoronix measured about 175 MHz on a Xeon 8380 under heavy AVX-512), so 256-bit code wins
  back at most about 6 %, while it needs 375 stores and about 525 permutes against 188 and 235, and the 8370C's
  32-byte aligned copy already lost to the 64-byte one (222 against 190 ns); locally (Emerald Rapids,
  `TupleGroupProbe`) they took 1.7-1.9 times the time at every source shift. Non-temporal stores: they evict the
  reused buffer and run at memory bandwidth (188 64-byte ones 757 ns locally against 68 cached; on Arm64 `stnp` pairs
  took 8.2-8.3 cycles per 29-byte value on the 16-byte grid and 11.1-11.4 off it against 2.5-2.6 for ordinary stores,
  for 290 KB and 2.9 MB, and gained nothing in a plain copy: M4). `rep movsb` with
  packing, either way round (pack into scratch then `rep movsb` it, or `rep movsb` the raw values then compact): two
  passes, at least the current pass plus about 85 ns.

## Reservations and allocation

- Reserve a fixed-size queue's count and both ring segments together. Keep the variable-size element loop separate so
  it does not repeat the fixed-size check for each segment. A stack's backing span can use the existing counted span
  writer.
- Reserve a raw sorted list's count and pairs together, then walk its checked key and value arrays by reference. Use
  `WriteValueIn` for both fields so the raw path retains the padding masks.
- For an exact concurrent queue with variable-size elements, write its snapshot enumerator and patch the count from
  the items written. Reading `Count` separately can observe a different snapshot. Retain bulk writes for fixed-size
  elements and the existing snapshot semantics for derived types, stacks and bags. A pooled chunk loop and direct raw
  snapshot writes both saved the snapshot array but regressed several fixed queue sizes in a local A/B. Compare
  fixed-size cases separately before replacing their bulk path.
- Allocate a new array uninitialized only where the operation writes every byte of it, padding included
  (`NinoElements.CopiedWhole`), or it hands stale heap memory to `MemoryMarshal.AsBytes` or a raw re-serializer: block
  reads write a padded value's padding as zero (`NinoBlockCollections.ReadOne` clears a value before `ReadBlock`;
  AVX-512's `vpermb`/`vpermt2b` read only an index's low bits, so their padding bytes are masked with a `vpand` per
  vector, `NinoLanes.Pads`; pshufb, tbl and Arm64's lookups write 0 for index 0x80 by themselves), and the tests read
  into 0xFF-filled and recycled 0xCC memory and compare every byte (`BlockStructTests.ReadsWriteEveryByte`, and
  `LanePlanTests` for every plan at every width on any host; without the masks they fail). A software form of such a
  permute must drop the index's high bits too, or the tests pass without a mask that AVX-512 needs (a 64-byte read of
  `DateTimeOffset`s missed one for a while, #587). Values read a field at a time (Untrusted mode, `ReadSize` -1) keep a
  zeroed array. Evidence: rejected first with the padding unwritten (Waypoints 0.68-0.76 times main's time);
  landed with it written, together with the read groups above (run 40935400095). Where the read can still reject the
  data after the allocation (a bool of a block: `NinoBlockPlan<T, TFormatter>.Rejects`), `NinoBlockCollections.ReadAll`
  reads them out of line under a try/finally that clears the values when it throws (`ReadRejecting`; `audit-security`).
  Never allocate those arrays zeroed instead: 1,000 Waypoints read into a new array took 1.15 to 1.27 times as long (A/B
  run 41110873514, every CPU). Add nothing to `ArrayFormatter` or `ListFormatter.Deserialize`, not even a test that
  folds in Release: they recurse through collections nested in themselves, and Debug builds (CI's Windows unit tests, 1
  MB stacks) compile every branch and keep a temp per call. A test of a static field and an out-of-line call there grew
  the two frames from 672 + 448 to 768 + 576 bytes (`DOTNET_JitDisasm` under Debug, `sub rsp`) and 400 nested
  `List<SelfArrays[]>` ran out of stack on Windows (`SelfNestingCollectionTests`, main e2e28fe7). In Release the same
  test through an inlined method returning a constant, though it folded, made `ArrayFormatter<int, ...>` stop inlining
  `NinoElements.Read` into the ImmutableHashSet, ImmutableDictionary, ReadOnlyCollection and Memory<int> reads (1 stack
  access to 15, `asm.py`).
- Skip the initial clear for large canonical raw serialization results (ad425fcc). The layout write fills the entire
  array and clears padding. Keep the small direct allocation and use the shared 6 KiB cutoff.
- Keep empty fixed-stride writes on the shared counted reservation. The Arm64 caller already combines the element-byte
  multiplication and length addition in one `umaddl`. Emitting `WriteLength(0)` before the reservation grew
  `WriteSpan` from 63 to 69 IL bytes, the Arm64 Tier 1 caller from 524 to 608 bytes, and the offline x64 array
  formatter from 2,257 to 2,345. Four empty-weighted A/B rounds varied from 16.7% faster to 0.9% slower. The other
  profiles varied in both directions. All wire outputs matched at offsets 0, 1 and 7 and all timed writes allocated 0
  B. Avoid duplicating the reservation path for an empty array.

## Scalar block reads

- Keep the `BlockWaypoint` scalar block-read tail (`ReadEach`, `ReadOne`) cursor variants as code-generation probes,
  not throughput wins: stepping byrefs removed stride multiplies and shrank the scalar listings, but no variant gained
  repeatably with SIMD, and byte-identical A/A controls varied by up to 32-42% on short batches. Measure the case with
  the separate-process protocol (`benchmark`). M4 timings; x64 cross listings only.
  - Keep the dual-cursor scalar block-read tail as a candidate while diagnosing JIT code generation. On the local
    `BlockWaypoint` probe, two bumped cursors removed the two loop multiplications but grew `ReadEach` by 33 IL bytes
    and did not consistently improve the direct or public read paths. Moving the same two-cursor loop to a no-inline
    tail helper improved 1,025-element reads with SIMD enabled by 6–11% across four local rounds, but the one-element
    cases paid for the new call. Keep the long-run candidate and measure a short-tail route separately.
  - A single-element early return inside `ReadEach` sped up that isolated case, but erased the long-run gain. Moving
    it to `ReadUnchecked` grew the inlined rejecting caller from 176 to 304 Arm64 Tier 1 bytes and showed no
    consistent gain at the public entry. Check the generated interceptor path before tuning further.
  - The same probe rebuilt with the generated `NinoDirect.Deserialize` interceptor also showed no repeatable
    1,025-element gain for either helper placement. Warm the generated caller before measuring so that the Tier 1
    listings are available. In the Arm64 replay, both cursors stayed in registers with no hot-loop calls or spills,
    and the public caller stayed at 644 bytes. Splitting the loop changed 240 bytes of `ReadEach` into 152 bytes plus
    a 136-byte tail, with two stride multiplications at the tail boundary. The caller-side single-item dispatch
    enlarged `ReadRejecting` from 176 to 304 bytes even on the long case. All variants allocated 0 B per read and
    timings varied across rounds. Compare short-tail call placement while keeping the cursor loop fixed. Dispatching
    the actual remainder after SIMD directly to `ReadOne` when it is one increased `ReadEach` from 459 to 481 IL bytes
    and from 240 to 272 Arm64 Tier 1 bytes. The x64 FullOpts cross listing grew from 240 to 260 bytes. With 64 items
    and a one-byte unaligned start, the direct tail was consistently slower with hardware intrinsics enabled and
    within noise with them disabled. The 1,025-item result was within noise with either setting. The probe verified
    equal wire bytes and 0 B per read. Keep the dual-cursor helper available and isolate the SIMD-side dispatch from
    the pure scalar path before testing another tail shape. A gate on `Vector128.IsHardwareAccelerated` folded away on
    the SIMD path and kept its Arm64 Tier 1 instructions identical, although the 64-item timing difference persisted.
    With hardware intrinsics disabled, cursor stepping removed the loop multiplications and reduced Tier 1 from 172 to
    148 Arm64 bytes and the x64 FullOpts cross listing from 140 to 113 bytes. Reads of 1,025 items and the
    1,640/1,700-item pair straddling a 64 KiB source-plus-destination budget were within 0.5% across four rounds. The
    two sides emitted identical wire bytes and allocations matched. Keep this as evidence of smaller scalar machine
    code. The extra branch and duplicate loop raised `ReadEach` from 459 to 503 IL bytes. A byte-identical A/A control
    reproduced a timing gap across load contexts. With a process per build and offsets 0, 1, and 7, the 64-item SIMD
    result showed no repeatable regression across four rounds per offset. Use the separate-process protocol from
    `benchmark` for this case.
  - Stepping only the source byref in the shared tail removed its 15-byte stride multiply on Arm64 Tier 1 while
    leaving the 24-byte destination multiply. This kept the SIMD dispatch and avoided duplicating the tail. `ReadEach`
    grew from 459 to 470 IL bytes. Arm64 Tier 1 went from 240 to 244 bytes with SIMD and from 172 to 160 without it.
    The x64 FullOpts cross listing went from 186 to 192 bytes with SIMD. At a one-byte offset, four default-tiering
    process-per-build A/B rounds showed no repeatable gain with SIMD, and scalar reads of 1,025, 1,640 and 1,700 items
    differed by at most 0.22%. All timed reads allocated 0 B. The full-value zero stores before the field writes
    remained in the loop. Check those stores independently of cursor stepping in the next variant, preserving zero
    padding and bool validation.
  - Compare the loop entry as well as its exit condition. Replacing the dual-cursor countdown with an equality check
    against the last valid destination byref removed the decrement, but both loops cloned the first element's field
    reads on Arm64 scalar Tier 1. In baseline, countdown, and end-byref order, `ReadEach` was 459/493/503 IL bytes,
    164/204/220 Arm64 scalar Tier 1 bytes, and 135/106/122 x64 scalar FullOpts cross-JIT bytes. With SIMD those
    machine-code sizes were 232/244/260 on Arm64 and 180/190/209 in the x64 listing. Four default-tiering
    process-per-build rounds through the generated array interceptor at offset 1 showed no repeatable gain at 1, 65,
    1,640 or 1,700 elements. Identical binaries varied by up to 32% on the 65-element SIMD case. Reads allocated 0 B
    and hashes matched at offsets 0, 1 and 7. The end-byref candidate passed 21 targeted tests on .NET 10. Keep both
    patches and try a pretested loop with the same cursor steps to isolate the first-iteration cloning.
  - Testing `remaining > 0` before the body and removing the separate empty-tail guard kept a single field-read body
    in Arm64 scalar Tier 1. Compared with the original indexed loop, IL went from 459 to 492 bytes, Arm64 scalar Tier
    1 from 164 to 140, and the x64 scalar FullOpts cross listing from 135 to 108. With SIMD, the listings grew from
    232 to 248 and from 180 to 191 bytes. Scalar timing stayed within 5% in all four default-tiering rounds. At 1,700
    items with SIMD, all four initial rounds favored the pretested loop, but an alternating replay with an identical
    baseline control showed up to 40% A/A variation. Keep the patch as a code-generation result and measure the tail
    separately before attributing a throughput gain. Wire bytes matched at offsets 0, 1 and 7, reads allocated 0 B,
    and the block, versioning, reference, and deferred-body checks passed on the tested .NET targets.
  - Keep the original index as the pretested loop condition while advancing both byrefs. This removes the
    remaining-count subtraction from the SIMD tail entry and still avoids first-iteration cloning on Arm64 scalar Tier
    1. Against the indexed-address baseline, IL was 459 versus 484 bytes, Arm64 Tier 1 was 164 versus 136 bytes
    without SIMD and 232 versus 244 with SIMD, and the x64 FullOpts cross listings were 135 versus 106 and 180 versus
    191. The 7-element case stayed below the SIMD entry threshold. At 65 and 1,700 elements, extending each timed
    batch and alternating with a byte-identical control reduced the worst A/A spread from about 42% in the short
    65-element batches to 12.2% at 65 and 6.4% at 1,700. The candidate did not show a repeatable throughput gain. Keep
    the patch for code-generation comparisons. Both sides allocated 0 B per read and produced identical wire bytes at
    offsets 0, 1 and 7. The candidate passed 22 targeted tests on each of .NET 8 and .NET 10.
- Count zeroing stores as well as bytes before specializing a padded scalar read. The `BlockWaypoint` 15-byte wire /
  24-byte memory probe used the validated map to narrow its two zero stores from 24 bytes to 10, including the bool
  byte overwritten by the formatter. `ReadOne` grew from 37 to 77 IL bytes and `ReadEach` stayed at 459. Arm64 Tier 1
  stayed at 240 bytes with SIMD and 172 without it, and the x64 FullOpts SIMD cross listing went from 186 to 185. Four
  separate-process A/B rounds at offset 1 allocated 0 B per read. The 1,700-item scalar case stayed within 0.11% and
  with SIMD it improved by 0.48–3.14%, within the local noise for this case. Sizes 1 and 65 varied in both directions.
  The probe compared wire bytes at offsets 0, 1 and 7, checked zero padding on reused arrays prefilled with 0xCD, and
  rejected truncated input and a final bool of 2, with SIMD on and off. Keep the layout-specific variant as a probe.
  Reducing the number of stores would require combining padding zeroing with a field store while preserving field
  validation.
  - A little-endian, exact-map `BlockWaypoint` probe fused the padding into the short and bool stores and paired the
    floats in one 8-byte move. The JIT emitted four stores instead of seven. With intrinsics off, 65 items read
    37.4–37.9% faster and 1,700 items 33.0–34.8% faster across four process-per-build rounds at offset 1. With SIMD
    on, small cases varied and 1,700 items were slower in three rounds. Allocation stayed at 0 B. `ReadOne` grew from
    37 to 134 IL bytes while `ReadEach` Arm64 Tier 1 shrank from 172 to 148 bytes without SIMD and 240 to 220 with it.
    The x64 FullOpts cross listing shrank from 140 to 107 and 186 to 153 bytes respectively. The same byte, padding,
    truncation and invalid-bool checks passed. Keep the probe for the scalar path. A general implementation needs an
    explicit generated-formatter guarantee before replacing its field reads. An exact byte map alone does not preserve
    a custom formatter's validation.
  - Gating the same probe on `!Vector128.IsHardwareAccelerated` restored the original SIMD Arm64 Tier 1 instruction
    stream after normalizing call addresses. The x64 FullOpts cross listing returned to 186 bytes with SIMD and stayed
    at 107 without it. `ReadOne` reached 141 IL bytes. Four default-tiering A/B rounds at offset 1 retained 37.5–39.7%
    faster scalar reads at 65 items and 34.3–35.0% at 1,700, with 0 B allocated. One item varied, including a 24%
    scalar regression in one round. SIMD timings varied in both directions. Repeat the byte, dirty-padding, truncation
    and invalid-bool checks on both paths before trying a general implementation.

## Block writes

- Specialize the one-item block write in `WriteAll` only through a 64-bit 8- to 16-byte contiguous prefix written as
  two word stores plus one mapped final byte (`d2688fac`, `fe927629`); keep per-value padding stores inline on the
  ordinary tuple path, and any further isolation local to the one-item specialization. M4 timings; offline x64
  listings only.
  - Measure one-item block writes through the public serializer before choosing the branch placement. In the
    `BlockWaypoint[]` probe, bypassing `WriteEach` from `WriteAll` improved the single-item median in all eight
    default-tiering rounds, by 12–40%. Larger inputs varied, including large differences in the identical-binary A/A
    control. Wire bytes matched at offsets 0, 1 and 7 for zero, one, two, 65 and 1,700 items, and timed writes
    allocated 0 B. `WriteAll` grew from 32 to 44 IL bytes and the Arm64 Tier 1 caller from 484 to 548. The x64 cross
    listing showed the same caller and larger-input loop sizes, but the array formatter reached only MinOpts there.
    Moving the condition inside `WriteEach` kept the Arm64 caller at 484 bytes, enlarged its 65-item loop from 196 to
    260 bytes, and lost the repeatable single-item gain. A no-inline single-item helper limited the Arm64 caller to
    520 bytes, but had variable timings. Keep the inline outer candidate for comparison. Four mixed-profile rounds
    with five one-item writes per eight calls improved by 2.6–10.6%. The profile containing one 1,700-item write per
    eight varied from flat to 33% slower. A byte-identical A/A control was 4–10% apart on that profile. The
    large-weighted mix varied in both directions. Allocations stayed at 0 B and the wire comparison passed. Use
    `crossgen2 -O` to get an optimized offline x64 listing. With this specialization, `ArrayFormatter.Serialize` grew
    from 2,117 to 3,232 bytes and `WriteAll` from 356 to 1,241 bytes. The added branch inlined layout initialization,
    padding clearing, and layout conversion paths that were absent from the baseline caller. Keep the prototype
    separate until the scalar store can be inlined without pulling those paths into the caller.
  - A primitive-only layout bypass cut the candidate's offline x64 `WriteAll` from 1,241 to 556 bytes and
    `ArrayFormatter.Serialize` from 3,232 to 2,459. Explicit type comparisons grew `NinoLayout<T>.Write` from 30 to
    383 IL bytes. `Type.IsPrimitive` with both native pointer types excluded produced the same code sizes with 109 IL
    bytes. Both candidates kept the Arm64 mixed-profile caller and loop at 548 and 196 Tier 1 bytes, and matched wire
    output and 0 B allocations. The explicit comparisons kept the small mix gain and had mixed large-run results. The
    property version was 7–17% faster in the mixed profile but 9–12% slower across all four large-profile rounds. Keep
    both as probes and check code layout under the large-run profile before adding a broad primitive branch to the
    shared layout writer.
  - Marking only `WriteConverted` no-inline removed its two conversion bodies from offline x64 `WriteAll`, reducing
    that listing from 1,241 to 1,159 bytes, but the inlined array formatter grew from 3,232 to 3,431. Arm64 Tier 1
    still emitted the 548-byte caller and 196-byte loop. The small-weighted profile remained faster in all four rounds
    versus the production baseline, with variable mixed and large profiles. Wire bytes matched at offsets 0, 1 and 7,
    and allocations stayed at 0 B. Isolate the padding paths next if revisiting this shape, since they still expand
    inside the x64 caller after removing the conversion bodies.
  - Moving only padding clearing behind a no-inline call reduced the outer candidate's offline x64 `WriteAll` from
    1,241 to 720 bytes and `ArrayFormatter.Serialize` from 3,232 to 2,807. `NinoLayout<T>.Write` grew from 30 to 36 IL
    bytes plus an 8-byte helper. The non-padded `BlockWaypoint` Arm64 caller and loop stayed at 548 and 196 bytes. A
    tuple containing `PaddedPlain` from the padding tests used the helper once per element, enlarging Arm64
    `WriteEach` from 72 to 112 bytes plus the 28-byte helper. Against the same outer branch with inline padding, the
    padded large-weighted workload slowed by 43–48% in every round. Both probes wrote identical bytes at offsets 0, 1
    and 7 and allocated 0 B. Keep per-value padding stores inline on the ordinary tuple path. Any further isolation
    must be local to the one-item specialization.
  - For a 15-byte block with an identity-mapped 14-byte prefix, the one-item branch can use two overlapping 8-byte
    stores and one mapped final byte. The validated map keeps the source and destination accesses within the value and
    the block. Restrict the probe to 64-bit runtimes. It kept the Arm64 multi-item loop at 196 bytes and reduced the
    outer candidate's caller from 548 to 520. Offline x64 `WriteAll` went from 1,241 to 406 bytes and
    `ArrayFormatter.Serialize` from 3,232 to 2,217. `WriteAll` grew from 32 to 114 IL bytes versus production. The
    small mix improved in three of four rounds, with variable larger mixes, byte-identical output at offsets 0, 1 and
    7, and 0 B allocations. Keep the shape-specific probe for comparison with a general contiguous-prefix plan.
  - Generalize this to an 8- to 16-byte prefix and one mapped final byte. The 13- and 15-byte qualifying shapes
    improved 8.9–13.1% and 4.5–11.2% in four small-weighted Arm64 rounds. The 11-byte nonqualifying control kept its
    caller and loop sizes and had no consistent slowdown. Larger profiles varied. The general `WriteAll` is 121 IL
    bytes. Arm64 stayed at 520 bytes for the mixed-profile caller and 196 for the 15-byte loop, while optimized
    offline x64 used 440 bytes in `WriteAll` and 2,257 in `ArrayFormatter.Serialize`. All probes allocated 0 B and
    matched wire bytes at offsets 0, 1 and 7. Targeted .NET 8/10 tests passed with and without hardware intrinsics
    (`d2688fac`).
  - Keep the two explicit word stores for the variable prefix length. Replacing them with `Unsafe.CopyBlockUnaligned`
    reduced `WriteAll` from 121 to 89 IL bytes, with the same Arm64 Tier 1 sizes for both shapes. Offline x64 shrank
    from 440 to 434 bytes in `WriteAll`, and from 2,257 to 2,245 in the array formatter, but introduced a
    `CORINFO_HELP_MEMCPY` call in the single-item path. Four local rounds for each shape had no stable timing gain, 0
    B allocations, and byte-identical writes at offsets 0, 1 and 7.
  - Write those stores as `Unsafe.ReadUnaligned<ulong>` and `WriteUnaligned`. The `NinoUnsafe` helpers saved 9 IL bytes
    and gave the same machine code (`fe927629`), but every collection that inlines `WriteAll` pays for each helper out
    of its inlining budget, also where the path is dead (#587; `jit.md`, "Inlining budget").
- Keep the write countdown when Tier 1 already emits a single cursor loop. On `BlockWaypoint[]`, a pretested index
  with the same byrefs reduced `WriteEach` from 424 to 414 IL bytes and reduced Arm64 Tier 0 by 60 bytes. Scalar Tier
  1 stayed at 92 bytes and SIMD Tier 1 grew from 196 to 200. The sampled x64 FullOpts cross listings went from 244 to
  245 and stayed at 276 bytes for the second compilation. Small and mixed timings showed no repeatable gain. A large
  SIMD mix initially favored the candidate, but four replay rounds with a byte-identical control did not reproduce it.
  Wire bytes matched at offsets 0, 1 and 7, writes allocated 0 B, and 22 targeted tests passed on each of .NET 8 and
  .NET 10.

- Find a field that generated code cannot name (a `KeyValuePair`'s, an auto-property's) by marks that each tell their
  own place, from a cleared local (`NinoBlocks.Find`, #587), never by an unbroken run of one marker byte: a copy of a
  value can leave its padding out, then a field with padding is not found and its type moves value by value. Whether it
  does depends on the tier that runs the search, not on the OS: optimized code from startup lost the value of a
  `KeyValuePair` of blocks and an auto-property of type `(int, byte)`, normal tiering kept both. A field whose bytes are
  not all there counts only where one place alone has any of them, so the answer is the right place or none. Before
  #587 a second search measured the private field in a boxed pair (`CollectionFields.cs`). What the lost offset costs:
  with it the 1,000-element KeyValuePairsOfBlocks array has the 9-byte block map for a 16-byte value and its bool check;
  Arm64 reads went from 1,337 to 485 ns and writes from 879 to 146 ns, and the Haswell listings take the AVX2 lanes in
  both directions. The matching ordinary dictionary's entry map already worked, so its dense write reservation and
  scatter-then-link path needed no duplicate kernel.
  A separate local probe of 1,000 items confirmed the shared plan for the list of those pairs (1,311/884 ns read/write to 562/146), and for concurrent dictionaries of block keys and values (20.2/3.4 to 17.8/2.1 µs). The ordinary block dictionary's scatter and second-pass linking were unchanged. SortedDictionary reads gained from its rented block decode (9.9 to 7.8 µs), while writes continue through the one-reservation tree walk and stayed at 2.13 µs in a same-process alternating check. A scratch LuminPack adapter that reads the same nested pairs back measured about 323/149 ns; the checked-in benchmark intentionally exposes only Nino for this case.

- For a checked AVX2 read of a 9–15-byte block into a 16-byte value, unpack two lanes at once and accumulate their bool bytes while shuffling. Validate the accumulated bits once, check the final scalar values through the formatter, and leave rejection cleanup with ReadRejecting. The separate packed-bool scan is part of the gap against a raw padded copy. Keep the existing grouped writes. The overlapping two-lane write experiment was slower on Haswell. In the final same-process FullOpts comparison, the 1,000-pair read took 1,755 ns on f3416783, 1,479 ns with paired validation, and 1,539 ns with the padded prototype.
