# Nullable slots (.NET)

Part of the `optimize` skill ([vectors.md](vectors.md) holds the general loop rules): the vector loops over nullable
slots: reads, writes and nullable bools. Since #587 each is a pass of the shared driver (`NinoVectorPass`) with a step
from `NinoMaskPass` or `NinoCheckPass`, and `NinoNullables<T>` only chooses. A bullet marked "Before #587" is kept for
its measurements; the loop it describes is gone. Read this before changing a raw `T?` reader or writer, the tables of a
step, or which run takes which pass.

Platform scope: a bullet that names a GitHub runner run (or "runners") was measured on every runner CPU. The others
were timed on a local Apple M4 (Arm64, default JIT) or, where they say so, on an emulated x64 AVX2 guest; their x64
evidence is listings only (Crossgen2, cross-JIT), and the rules lists mark them "M4". Measure on native x64 before
carrying such a threshold or verdict there (`benchmark`).

Contents: [Rules](#rules), [Layout and presence flags](#layout-and-presence-flags), [Fresh reads](#fresh-reads),
[Writes](#writes), [Nullable bool reads](#nullable-bool-reads),
[Four-slot writes and short reads](#four-slot-writes-and-short-reads), [Single values](#single-values).

## Rules

- Check the nullable slot layout before adding type-specific SIMD: the Raw path already bulk-copies matching unmanaged
  values (M4).
- Check the presence flags of a raw `T?` run while it is copied, from one vector on, into new storage and storage in
  use alike, and clear the run before throwing, so every collection allocates its array uninitialized
  (`NinoElements.CopiedWhole`). Runs of 16 to 32 bytes whose stride divides 16 take the inline window, overlapping ones
  and those too short for a pass the shared strided scan ([vectors-checks.md](vectors-checks.md) owns both) (runners
  for new arrays from 128 slots on, the rest M4).
- Keep the indexed scalar conversion for slots that are not their memory (M4).
- Take nullable bools as any two-byte slot, never through the converter: whole vectors from eight slots, 8-byte words
  for four to seven and on hosts without vectors, the netstandard builds included, one or two shorter words for one to
  three; keep the bulk clear for writes that do go through a converter (M4; native x64 and Mono unmeasured).

- Write raw `T?` runs (strides 2, 4, 8, 16, 24) with absent values zeroed in the same single pass as the padding,
  as wide as the masked copy, each byte multiplied by its flag spread over its element (GFNI `vgf2p8mulb`, else
  SSSE3/AVX2 `psignb`; Arm64 `tbl` and `mul`), never a second pass over the elements. Runner A/B 43264755384
  showed the first form of this fix 2x slower than the masked copy (Writes; local only for the multiplication at
  every width, owed a runner A/B). Keep GFNI's multiply on Intel: with every `Gfni.*.IsSupported` gated off, the
  Xeon 6975P wrote `long?[]` 1.47x, `Vec3?[]` 1.38x and `int?` collections 1.16-1.24x slower, while Zen 4/5 were on
  par but `Vec3?[]`, 0.84 (9V45) and 0.91 (9V74) of the `vpsubb` + `vpandq` form; reads and raw structs unchanged
  (run 47243747397, net10.0 build; the old "GFNI moved no T? case", run 43600970932, timed the net8.0 build, #301).
- Read a single present `T?` over 16 bytes as its flag and one copy of T's bytes where T starts below offset 8, take
  T's offset from its address, and keep no value alive across the cold recycle call (M4, .NET 8, 10 and 11; x64
  listings only; Single values).

## Layout and presence flags

- Check the nullable slot layout before adding type-specific SIMD. The shared Raw path already bulk-copies matching
  unmanaged values and uses the shared padding mask. On M4, byte/sbyte, short/ushort/char, int/uint/float,
  long/ulong/double, four enum widths and four custom index structs all took Raw with strides 2/4/8/16. A packed
  five-byte value also took Raw, with stride 6. These 21 nullable cases, including bool, round-tripped from offset one
  and reused their destinations with 0 B measured allocation. Equal value widths alone do not prove equal nullable
  slot offsets or padding. Presence checks and value conversion have separate SIMD gates.
- Check the flags of a run while copying it, from one vector on: a scan of its own loads every vector a second time. One
  accumulator a vector of the round, each masked once after the loop, so a vector costs its load, an OR and its store. A
  rejected run is cleared before the exception, in new storage and storage in use alike. Evidence (#587, M4, .NET 11,
  cycles of 8 reads into storage in use, before → after; runs under 128 slots were checked first, then copied):

  | slots | `long?` | `int?` | `Guid?` | `decimal?` |
  |---|---|---|---|---|
  | 32 | 333 → 229 | | 350 → 270 | 395 → 314 |
  | 64 | 504 → 405 | 392 → 233 | 626 → 462 | 700 → 623 |
  | 100, `Guid?` 150 | 758 → 579 | 580 → 333 | 1,363 → 927 | 1,126 → 850 |
  | 128 | | 433 → 445 | | 1,067 → 1,141 |
  | 1,000 | 8,200 → 7,586 | 3,773 → 3,137 | | 13,953 → 14,261 |

  New arrays of 48: `long?` 1,306 → 971, `decimal?` 1,743 → 1,404; the benchmark cases of 32 new slots 0.81 to 0.93 of
  the time, of 1,000 0.72 to 1.07 (`int?` and `decimal?` level). Runners (run 52863386257), new arrays of `Guid?` and
  `decimal?`: 1,000 in 0.85 to 0.92 of the time on the EPYCs 7763 and 9V74 and Neoverse-N2, 0.95 to 1.00 on the Xeons;
  32 in 0.91 and 0.92 on the 7763, 0.97 to 1.01 elsewhere.
  - Let a round hold up to seven vectors with their masks in registers: the flags of 20-byte slots return to their
    places after five (1,000 `Guid?`: 33,460 instructions, 90,095 with a mask loaded per vector, 41,708 for the scan and
    the copy).
- Ask for a multiply-subtract by name (`AdvSimd.MultiplySubtract`, `INinoVectors.LessTimes`): the JIT makes `mla` and
  `mls` of no sum or difference written with operators. The Untrusted copy of `long?` slots needs what a flag clears,
  value - value * flags; with the product and the difference apart its round of 64 bytes had 24 instructions, with
  `mls` 20, and 32 slots into a new array went from 1.07 of main's cycles to 0.93 to 1.05 in two runs (M4, #587).
- (Before #587: a scan of the flags, then the copy. Kept for what it says about a scan alone, which the checks of
  strided bools and of overlapping runs still are.)
  - 128 bytes a step in two groups of four vectors beat 64 by 19 to 47 % at 4,095 `int?` and 20 to 39 % at 4,096; one
    vector a step lost to the scalar scan at 64 items and at cache size; 256 bytes gained at 16,384 items only and
    slowed 128, 4,095 and 4,096 even out of line (M4). The driver's round is four vectors, 64 bytes on Arm64: two rounds
    a step for a check alone is not tried.
  - Compile the scan optimized from its first call, its helpers inlined: they survived as calls in instrumented Tier 0,
    and 43 to 66 % less time at wire offsets 0, 63 and 127 around a working set of 64 KiB came from that alone. The
    first read of 128 items rose from 1.62 to 1.74 ms.
  - Pass constant offsets to a helper of four loads (a reference moved before adds an instruction on Arm64), and a
    repeated mask as one 128-bit vector: as two scalar words the Arm64 scan grew from 336 to 368 bytes and lost.
  - Only a nullable slot guarantees that its whole last stride may be read; a field in a record ends at its last flag.
  - An overlapping last vector, a tail check of its own (both lost at 4,096 `long?`) and a branchless tail (mixed over
    strides 2 to 16) are not taken: the scalar tail keeps its early exit.
  - Strided bools through the vectors: `List<(byte, bool)>` 30 to 35 % less at 128 items, 90 to 95 % at 16,384.
  - Check two and three flags by hand before any slot is written (`NinoChecks.Together`): nullable bool arrays 19 to
    20 % less, `int?` lists 14 to 18 %. Test the last flag at an unaligned offset, and what storage in use holds after a
    rejection.
- Keep the indexed scalar nullable conversion read. A separate scalar conversion probe replaced the indexed nullable
  read with two cursors. It removed the stride shift and reduced the `bool?` helper from 212 to 196 Arm64 FullOpts
  bytes and 261 to 247 x64 bytes, but short reuse readings often regressed. The wire and generated files matched.

- Read 24-byte raw nullable slots into existing storage in aligned groups of three vectors (#306). The three
  accumulators keep their flag phases across iterations and are masked once after the copy. The first and last
  vectors have their own masks, and each load stays inside the length-checked run. Since #587 it is the driver's round
  of three vectors, which new arrays take too; overlapping buffers are checked first. Local Apple M4, .NET 10, 1,000
  mixed `decimal?` slots: the pinned kernel took 372 ns against 433 ns for validation plus copy (median of five warm,
  alternated pairs), and public array reuse took 382 against 890 ns (median of three alternated processes per build,
  base `925663a67`). The 127-item control took 349 against 341 ns. Arm64 FullOpts emitted 296 B, with three loads,
  stores and ORs per 48-byte group. The x64 cross-listings cover 128/256/512-bit vector bodies. Runners (A/B
  47013570892, a `decimal?[1000]` read into the same array, base/head): 1.42 (EPYC 9V45), 1.09 (9V74), 1.31 (7763), 1.31
  (Xeon 6975P), 1.16 (Neoverse-N2); fresh reads and writes of `decimal?` and `long?` on par.

## Fresh reads

- Read slots over 16 bytes with the pass that checks them while it copies, at every length: never check them first and
  copy them then. Evidence (M4, .NET 11, cycles of eight reads, one pass / check and copy): one `decimal?` 161 / 201, 8
  361 / 415, 32 902 / 1,016, into storage in use 8 164 / 244, 100 843 / 1,128; 8 `Guid?` 291 / 391, 32 into storage in
  use 266 / 376 (#587).
- Check the flags of a raw `T?` run while copying it, into a fresh array too, and on x64 line the stores up with the
  target (the driver does from a round and 256 bytes on); no choice by CPU vendor is needed. Medians of 1,000 values of
  4 to 12 bytes against the version that fused the check on AMD only (f743d6a90):

  | Loop for fresh arrays | EPYC 7763 | 9V45 | 9V74 | Xeon 6973P | 6975P |
  |---|---|---|---|---|---|
  | check, then Memmove (run 51621729218) | 0.88 | 0.84 | 0.92 | | |
  | fused, stores where they fall (51661330168) | 1.02 | 1.02 | | 0.95 | |
  | fused, stores lined up (51669500182) | 1.01 | | 1.05 | 1.00 | 1.10 |

  A fresh array's data starts 16 bytes into its object, so unaligned 64-byte stores each cross a cache line; that costs
  on the Xeons. A local Haswell (no AVX-512) showed 1 to 3 % between the last two rows and hid the loss: decide such a
  loop on runners with AVX-512 Xeons.
- (Older loop, kept for its measurements.) Check a raw `T?` run, then move it with `CopyToNew`; do not fuse the check into a vector copy. Memmove's rep movsb
  writes a new array's lines without reading them first, and the fused loop (`f8d9e34d`, every run of 128 slots or
  more, each group checked before it was stored) read 1,000 int? 5 to 15 % slower into `Memory`, `IList` and grids
  (local Xeon, two interleaved rounds). What `Memory<T?>`, `List<T?>` and `IList<T?>` lost to MemoryPack (7 to 34 %
  on runners, run 43681837258) was zeroing their new arrays: `ReadPrechecked` clears the run when it rejects the data,
  so `CopiedWhole` holds for raw slots and the arrays come uninitialized without ever showing stale memory
  (`9b378a07`: `Memory<int?>` 804-834 ns instead of 879-897, `IList<int?>` 961-982 instead of 1,022-1,029, local;
  runner numbers owed). The fused path below was removed with it.
- (Removed in `9b378a07`, kept for its measurements.) Fuse the flag scan and copy for fresh raw nullable arrays of at
  least 128 slots with strides of eight or sixteen bytes. The destination is unpublished until all flags pass. Reuse the width-specific loads, masks and CPU policy.
  Four-vector groups emit paired loads and stores on Arm64. The single-vector candidate lost on long inputs, and the
  short-stride candidates slowed reuse. Keep those reads on the existing path. The final version's default-JIT
  cache-boundary timings varied alongside A/A. The aligned 4,092 Int32 and 2,044 Int64 cases took less time in all
  four no-GC controls at the same allocations. All 72 wire samples and four generated files matched. The Arm64 entry
  shrank from 528 to 296 B, with a 388 B fresh helper and a 172 B fused loop. Emulated x64 AVX2 emitted a 191 B fused
  loop, and the 512-bit variant passed software checks. Native x64 throughput remains unmeasured (`16dc6de8`).
- (Before #587.) Broadcast a repeated 128-bit mask into the AVX-512 register with a lane shuffle. The low lane is
  initialized and the shuffle selects it four times. The isolated x64 copy-and-check loop went from 257 to 220 B and
  dropped its ZMM stack load. Broadcasting from memory saved less (238 B), and reducing halves to 128 bits took 242 B.
  The 256-bit alternatives grew, so retain its existing mask construction. Arm64 caller and loop sizes matched, with no
  stable timing or allocation change. All 135 software width/stride/offset cases and end-to-end wire outputs matched.
  AVX-512 hardware execution and throughput remain unmeasured (`3ab4e4e9`).
- (Before #587.) Inline the fresh read entry into `ReadNew` and specialize the stride from the raw slot size. Check SIMD
  support there so the scalar build skips the dispatch. The Arm64 entry and helper went from 388 + 124 B to 432 B, or
  332 B with intrinsics disabled. Emulated AVX2 went from 276 + 78 B to 303 B. The fused loops kept their sizes. The
  helper added seven IL bytes and the caller stayed at 47. Four default-JIT M4 comparisons favored the 129-item Int32
  fresh case at offset seven, while long, cold and reused cases varied with A/A. Wire, generated source and typical
  allocation matched. All three targeted suites passed (`b7fb6874`).

## Writes

- Keep the overlapping flag load for eight-byte lanes in Arm64's masked copy. The #355 trial carried the previous
  vector and extracted the flags from it and the current vector with `ext`. In two local Arm64 rounds RawNullables
  took 10% longer than the base despite identical bytes.
  Splitting the masked copy's width dispatch and folding off the foreign ISA table lookup did not reduce
  `RawNullables` write time in either local Arm64 round.
  The generated LuminPack writer uses a native storage tag for this 40-byte layout on Arm64, so its inner path
  copies the lanes. Nino clears the padding and absent payloads. Bumping source and destination references per
  five-vector mask period instead of indexing them gave mixed times in the focused Arm64 rerun.
  Pair the loads and stores for the Arm64 five-vector period with eight-byte lanes and a plain first vector.
  The remaining four vectors still load their flags eight bytes behind their data, now as two load pairs.
  Relative to #543, the emitted loop went from nine loads and five stores to five loads and three stores. The N2
  llvm-mca model for RawNullables fell from 10.8 to 9.0 cycles per 80 bytes, or 5.4 to 4.5 per 40-byte item.
  The Apple medians were 538 and 552 ns for 1,000 items. Confirm the modeled gain on an N2 runner.
  The first rounds of #587 loaded the flags of all five vectors: level on the M4, 1.26 → 1.52 us on Neoverse-V3 (run
  52979455155). `FlagLanesBefore` has this loop's operations again ([vectors-copies.md](vectors-copies.md), "On Arm64
  start the rounds of a masked copy").

- On Arm64, clear 24-byte raw nullable slots two at a time from 64 slots upward. Three NEON table lookups
  distribute both flags over the bytes to keep and zero the padding indices, then three byte multiplies clear
  absent values. The middle lookup uses both adjacent vectors. End on the last complete pair, overlapping a slot
  for odd counts. In focused, longer-warmed local Arm64 runs at 1,000 slots, default-tier writes took 434–445 ns
  against 502–559 ns on a4fe9a7ce. The ratio to the same-process LuminPack control improved 12%. In a run of all
  eight shapes the change was on par, as was the normalized 100,000-slot control. The Neoverse-N2 model estimated
  2.3 cycles per slot against 3.4 for the scalar loop. Taking the vector loop at 32 slots regressed under default
  tiering; the pass, optimized from its first call, takes them from two slots since #587 (M4, cycles of 8 writes: 2
  slots 119 → 119, 8 159 → 166, 32 365 → 374, 150 1,547 → 1,541; the round's instructions: the bullet on its first and
  last vector). Broadcasting a scalar flag into a 128-bit payload mask
  failed to produce a repeatable advantage. All eight nullable cases in A/B 49377091421 used 1,000 entries and their
  pre-sized writers did not grow. Empty writes were typically cheaper in Nino, while the gap grew with payload size.
  The .NET 11.0.1 width policy keeps 512-bit vectors enabled by default on 9V45 and Xeon 6975P-C given the
  runner ISA logs. To distinguish a configured width cap from an ISA cap, log both
  `Vector512.IsHardwareAccelerated` and `Avx512F.IsSupported` alongside the kernel listing.

- On Arm64, look up a round's first and last vector in one register, and take a last vector that lies under one flag by
  element from the vector before it, already cleared (`StepTraits.First`, `Last` and `OneFlag`,
  `INinoVectors.TimesLane`: lane 2 for `decimal?`, 3 for `Guid?`): one `mul` in place of a `tbl` and a `mul`, the lane
  a literal ([jit.md](jit.md), .NET 8: a computed one is a call). A round starts with a slot, so its first vector needs
  nothing before it. Never take the factor from the raw vector: the three bytes behind the flag are padding, which only
  the clearing makes zero. Instructions a round, before #587 / its first form / now: `decimal?` (2 slots) 15 / 17 / 13,
  `Guid?` (4 slots) 27 / 26 / 19; cycles in llvm-mca's N2 model 4.5 / 6.0 / 4.1 and 8.0 / 10.5 / 7.4, most of the first
  form's register moves ([vectors.md](vectors.md#vector-loops), Arm64 `tbl`), which took 1.24 and 1.31 of the time on N2
  (run 52664430690). Now N2 writes 1,000 `decimal?` in 0.75 and 1,000 `Guid?` in 0.81 of the time before #587, 32 in
  0.99 and 1.03 (run 52863386257, equal code up to 1.06), Neoverse-V3 in 0.77, 0.80, 0.79 and 0.76 (run 52979455155);
  M4 0.96, 0.85, 0.99 and 1.00 of the cycles. Left out, as no operation less: the flag by `ld1r` or a scalar load, masks
  by `neg` and `and`.

- Keep the unaligned AVX2 nullable-slot stores on Haswell when the count puts them off the slot grid. With
  output pinned at phase 4 versus phase 0 of a cache line, 1,000 int slots took 182–183 versus 134–137 ns and
  long slots 449–477 versus 367–369 ns. Realigning from two cleaned vectors using `vperm2i128` and `vpalignr`
  spent more than it saved. At phase 4, two alternating trials took 367 ns for int slots versus 184–188 ns,
  and 712–726 ns for long slots versus 488–531 ns. The Haswell steady-state listing has no vector stack
  traffic. The two alignment shuffles join the original byte shuffle on port 5. Four-way unrolling reduced it to
  326 ns for ints and 647 ns for longs, versus 197 and 524 ns on the stock path in that sweep.
  The AVX-512 realigner already uses a single two-source permute. A fixed 4-byte destination phase can use
  `valignd(next, previous, 15)`. The cross-JIT prototype saved the index setup and one address calculation,
  while LLVM-MCA estimated 2.0 cycles per vector for both operations on Granite Rapids and 1.7 against 1.8
  on Zen 5. Keep the variable permute for all supported phases pending native evidence for a specialization.

- Permute the flags into each 128-bit lane before shuffling 24-byte raw nullable slots on AVX2-only hosts (#306,
  `FlagsPermuted`). A 96-byte period uses two `vpermq` and one `vperm2i128`, then one `vpshufb` and `vpsignb` per
  vector. That is three vector operations instead of four per vector, with four source loads instead of six per period
  and the same three stores. The shuffle indices clear both kinds of padding, and the one shifted load stays within the
  period. Faster in the emulated x64 `decimal?[1000]` benchmark with AVX-512 and GFNI disabled. Array and list
  wire bytes matched the scalar slot reference across all adjacent-period flag patterns. Runner A/B 47032325512 on
  EPYC 7763: SerializeNullableDecimals 1.20x faster (now ahead of MemoryPack there, 1.43x LuminPack's time), the
  reads and the `NinoNullable<decimal>` write on par. Since #587 only a run of up to four vectors looks its flags up
  so; a longer one joins a round's flags in one register (`FlagsJoined`,
  [Four-slot writes and short reads](#four-slot-writes-and-short-reads)). Count a 32-byte `vpermq` as two operations on
  Zen 2 and 3, 1.27 cycles each, where `vperm2i128` is one and 1.0 (uops.info; llvm-mca has one for both). By the model
  a period with a `vpermq` a vector was the faster on Zen 3; with nine shuffle operations where the one before #587 had
  eight it wrote 1,000 `decimal?` in 619 → 657 ns and 32 in 17.1 → 19.2 on the EPYC 7763 (run 52863386257; 1.07 and
  0.98 in run 52664430690).

- Read a `NinoNullable<T>` collection's gap to MemoryPack's `T?` against the bytes and the L1 cache before tuning its
  copy: it is a plain copy of 2 x sizeof(T) an element, and once source and buffer pass the core's L1 the copy runs at
  L2 speed. 1,000 `NinoNullable<decimal>` (32 KB) wrote in 822 ns against MemoryPack's 262 on the Xeon 8573C (48 KB
  L1) and on par on Neoverse-N2 (64 KB L1: 377 against 375, run 43681837258); locally a plain `decimal[2000]` (32 KB)
  wrote in 870 ns, 24 KB in 232, 16 KB in 114. The cost is the format's, for the docs, not a kernel to fix. Since
  a7c326c9 such a run is its memory on every ISA, so it needs no pack or unpack kernel: wip/simd-coverage's (vpermd,
  pshufb and tbl packs, windows of a vector for longer slots, #279) were dropped, not ported.
- Clear the absent values of raw `T?` runs in the copy's one pass, at the masked copy's widths, and read the listing
  for the uops a vector costs. Why: the first form (a751e6c2, bb63a255) made `NinoSerializeNullableInts`, `...Longs`
  and `...Decimals` about 2x slower on every runner CPU (A/B 43264755384: 0.29-0.65 of the base's speed) though it
  meant to add one AND. Its listings showed why: the lane loop stopped at 32-byte vectors with no unroll and spent
  six vector uops a vector (`vpand`, `vpcmpeqq`, `vshufpd`, a `vpternlogd` NOT, a `vpternlogd` AND, a zeroing
  `vxorps`) where the masked copy spends one per 64 bytes; on Arm64 a `tbl` plus `cmtst` plus two ANDs per 16 bytes
  with every constant reloaded (`ldr q, [@RWD]`) inside the loop and no `ldp`/`stp`; and `decimal?` (stride 24) took
  the masked copy and then a scalar second pass (`ClearAbsent`: a flag load, a branch and a 16-byte store per element).
  Now: 64-byte vectors where `NinoSimd.Prefer512`, four a step, the present lanes as a mask register
  (`ConditionalSelect(~Equals(flags & mask, 0), value & keep, 0)` compiles to `vpandd`, `vptestmq`,
  `vpandq {k}{z}`; a `Vector512.AndNot` of the compare compiled to `vpmovm2q`/`vpternlogd` instead); for 16 and 24 a
  byte shuffle that puts the flag in every byte of its element (`vpshufb` with index 0 per 16-byte lane for 16;
  `vpermb`/`vpermt2b` over the three vectors of a 24-byte period with AVX-512 VBMI, the qword `vpermq`/`vpermt2q`
  without), so the lanes are tested as they are: three ops a vector instead of four (b0df4364, local QUICK base 14a2d2df /
  7843090a / b0df4364: `...Decimals` 447 / 559 / 429 ns, `...Longs` 163 / 299 / 266, `...Ints` 90 / 145 / 143; stride 8
  is unchanged and still trails the masked copy by its two extra ops); 32-byte the same with AVX-512VL (`vpshufb` for 16 with
  AVX2 alone), a compare and `vpandn` without. On Arm64 (.NET 9+) `Load2xVector128AndUnzip` / `Load3xVector128AndUnzip` put one part of
  every element in a register (the flags in the first), so a step of 32 bytes (48 for 24) is `ld2`, one `cmtst`,
  two ANDs (three for 24), `st2`. Local QUICK run (Xeon Emerald Rapids, shared machine; base 14a2d2df / main /
  this): `NinoSerializeNullableDecimals` 412 / 1,276 / 430 ns, `...Longs` 157 / 379 / 259, `...Ints` 85 / 165 / 147.
  What remains on x64: unaligned stores (the lanes must start at whole elements, so the destination after a 4-byte
  count is never aligned and every 64-byte store splits a cache line; aligned, stride 8 took 109 ns for 8,000 bytes
  against 131-134, the masked copy 77) and the extra uops (port 5 takes `vptestmq` and the shuffle for 16 and 24).
  Measured and not kept (kernel harness, Xeon Emerald Rapids, diagnosis only): loading the vector 8 bytes earlier
  instead of the shuffle (a `vpternlogq`, `vptestmq`, the masked AND) is slower (the extra load splits more lines
  than the shuffle costs); destination-aligned 64-byte stores with the flags from a second load 7 bytes earlier and a
  `vpcmpud` threshold compare into k is slower (stride 8 145 ns against 111-134, 16 238-316 against 214-295: the
  second split load costs more than the aligned store saves); element-aligned results realigned to the destination
  with `vpermt2d` gain nothing (117-136 against 110-137) and need a gap/overrun fix at both ends; a masked AND
  without the folded memory operand gains nothing. Not worth trying: a keep mask from `vpsllq`/`vpsraq` costs the
  same uops and reads a flag byte above 1 as absent where the copy reads it as present; masked stores
  (`vmovdqu8 {k}`) cannot skip absent lanes, the destination holds garbage that must become zeros. The JIT does
  not fold `Equals(x & m, 0)` into a two-operand `vptestmq x, m`. Arm64 timing: runners only (listings under qemu).
  Measured again and not kept (#270 stream, kernel harness, Xeon Emerald Rapids, 1,000 `long?` at a destination 4
  bytes past an 8-byte boundary, minimum of five): the realigning copy (now `NinoLinesPass`) 174-195 ns against a plain
  copy's 118-119; the GFNI multiply with unaligned 64-byte stores 244-257, 32-byte vectors 302-336, the vector loaded 8
  bytes earlier with `vpternlogq` 323-345, destination-aligned stores with the flags permuted from two source loads
  (`vpermt2b`, the next step's load reused) 314-320, general registers a word at a time 658-692. `int?` 86 against
  71 for a copy. Do not retry these on x64: the split loads and stores cost more than the shuffle saves.
- On Arm64, write raw `T?` runs of 8- and 16-byte strides 64 bytes a step, four vectors cleared and stored where
  they lie, not moved onto the destination's 16-byte grid (`FlagsWithin` in a round of four). Why: Neoverse-N2's two
  vector pipes are the bound, and the realignment (two `ext` and a carried vector a pair) added to them more
  than the split stores cost; LLVM's N2 model put the realigned loop at 4.5 cycles per 32 bytes against 3.0. Runner
  A/B 47045769267 on N2, three candidates against c52cbb65: this one wrote `int?[]` and `long?[]` 1.73x and
  NullableStructs 1.78x faster (MemoryPack's lead there from about 2.5x to 1.16x), reads on par;
  general-register `ldp`/`stp` clears instead (no vector pipe) 0.81x for `int?`, 1.20x for `long?`; `ld2`/`st2`
  splitting flags from values at the off-grid phase 1.12x. Strides 2 and 4 realigned until
  #587 and are stored where they lie since (M4: `byte?` 32 slots 133 → 114, 5 and 7 slots 0.70 and 0.60, 8 slots 1.15;
  `short?` 1 slot 0.56, 4 slots 1.16). The realignment was a hypothesis from listings (#270, 7f945a91); RawNullables
  (a struct's members, NinoMask's path) did not move with it.
  A second trial gated EXT at 512 bytes. The Arm64 measurements varied by payload and phase. The N2 model
  estimated 3.5 cycles for two realigned vectors against 4.4 cycles for four on the unaligned path, consistent
  with the earlier physical runner result. Keep all four vectors independent for strides 8 and 16.
- Clear raw `T?` runs by multiplying each byte by its flag spread over its element, two operations a vector, at
  every width: GFNI's `vgf2p8mulb`, else SSSE3/AVX2's `psignb` (a byte keeps its value where the spread byte is 1 and
  becomes 0 where it is 0; the spread is `pshufb` with zero in the padding), where a lane test took three (AVX-512:
  `vpandd`, `vptestm`, masked AND) to five (SSE: a shuffle, an AND, `pcmpeqq`, `pandn`, an AND). For 24 bytes the
  flag of a byte lies in its own 16-byte lane or the one before: two `pshufb` (the vector and the one loaded 16 bytes
  earlier, the vector before it at 16 bytes) and a `por` replace the cross-lane `vpermq` moves; with AVX-512 VBMI the
  flags permuted (`vpermb`/`vpermt2b`) are ANDed with the bytes kept and multiplied; where no 24-byte element starts
  a destination line, each line is gathered instead (`FlagLines`). The raw struct lanes (`FlagsBefore`) take the same
  form: `pshufb` from the vector loaded a lane earlier, `por` 1 into the other kept bytes, `psignb` (Arm64:
  `FlagLanesBefore`, `cmtst`, `orr`, `and`), with the tables of a period of up to five vectors held in registers (up to
  seven since #587). Local
  in-process A/B, each build in its own AssemblyLoadContext, destination phase cycled, 1,000 elements, ns, base 98518d32
  / this, memcpy of the bytes: SSE without GFNI (`DOTNET_EnableAVX2=0 DOTNET_EnableGFNI=0`) `int?` 250 / 194 (memcpy
  76), `long?` 666 / 391 (128), `Vec3?` 666 / 388, `decimal?` 1,132 / 912 (194), `RawNullable` 2,730 / 1,605 (629); AVX2
  without GFNI (Zen 3's ISA) `int?` 192 / 173, `decimal?` 958 / 900, `RawNullable` 2,151 / 1,643; AVX2 with GFNI
  `decimal?` 946 / 866, `RawNullable` 2,145 / 1,637; AVX-512 VBMI `decimal?` 656 / 528, `int?` 108 / 102. `long?` and
  `Vec3?` under AVX2 moved within the placement noise (an identical kernel in another load context read 6-14 % apart);
  the kernel harness (16,000 bytes, destination 4 bytes past a line) put `psignb` at 297-309 ns against the lane test's
  332-342 and GFNI's 303-315. On the line it was 186 against 277 ns for the lane test. Serialization of 1,000 `int?`
  values took 174-179 against 193-196 ns on that Xeon with AVX-512 and GFNI disabled. Arm64 by llvm-mca only
  (`neoverse-n2`, the struct lanes): 2.0 cycles per 16 bytes against 3.0. Byte-identical on 110,080 runs (16 element
  types, lengths 0-79 and 100-1,001, 64 destination offsets, dirty padding and absent values) under every ISA, tiering
  off and qemu Arm64. Not timed on AMD or Arm hardware: decide by runner A/B. What is left to memcpy on x64 is the split
  store (the alignment bullet below).
- Do not scan raw `T?` runs for dirty absent values and padding to take `NinoUnsafe.Copy` when clean (MemoryPack's
  `SafeNullable` is a plain memcpy because its memory is always clean): a read-only AVX-512 pass of the same
  test-and-masked-AND plus an XOR and OR into an accumulator, then the copy, took longer than the one-pass copy on a
  Xeon (Emerald Rapids), clean data: `NinoSerializeNullableLongs` 336 against 283 ns, `...Ints` 154 against 139 (four
  alternated in-process rounds). The pass costs as much as the copy's own ALU work. What bounds the one pass there is
  three 512-bit ALU uops a vector on ports 0 and 5 (`vpandd`, `vptestmq`, `vpandq {k}{z}`) against the copy's one
  store a cycle; .NET 10 exposes no intrinsic for the two-operand `vptestmq x, m` that would make it two, and the
  JIT folds the AND into it in no form (`~Equals(x & m, 0)`, swapped `ConditionalSelect` arms, `CompareNotEqual`,
  `GreaterThan`, `BlendVariable`, the mask in a register or a parameter: always `vpandq` then `vptestmq k, z, z`).
  The test can be one uop without it: load the run again 7 bytes earlier (15 for a 16-byte stride, whose flag-only
  word takes a threshold of 0), so each lane's top byte is its element's flag, and compare unsigned against 2^56
  (`Vector512.GreaterThanOrEqual`, `vpcmpuq` into k). Not landed: it measured 3-8 % faster than the three-uop pass
  (`int?` 1,000: 110-114 against 113-123 ns; `long?` 218-230 against 219-233; kernel harness, Xeon Emerald Rapids,
  destination 4 bytes past a 64-byte boundary as after a count, memcpy 65 and 106-114 ns), and slower with an aligned
  destination (110 against 89 ns): its second load splits cache lines too, so loads bound it. What does bound the
  one pass is the destination: 64-byte aligned, the three-uop pass took 89 and 175 ns against 113-123 and 219-233,
  but after a 4-byte count the elements never start on a line, and realigning in registers costs the uop it saves
  (`valignq`; the realignment bullet above).
- Do not change raw `T?[]`'s wire to a presence bitmap for speed: in L1-sized runs it barely moves. Kernel harness,
  Xeon Emerald Rapids, 1,000 values, every fifth null, against the slot wire (each slot whole, absent and padding
  zero): a bitmap then every value (absent zero; flags and values gathered by `vpermt2q`/`vpermt2d`, the test's mask
  the bitmap byte) wrote `long?` in 228-237 ns against 242-247 and `int?` in 102-110 against 124, and read them in
  203-220 against 193-215 and 99-106 against 92-105; a bitmap then present values only (`CompressStore`, or a
  256-entry permute table) wrote in 223-262 and 106-120 ns and read 30 % slower (257-273, 128-135: `ExpandLoad`
  per group), and `vpcompress` to memory is microcoded on Zen 4. memcpy of the slots (MemoryPack's SafeNullable)
  took 117-125 and 64-79 ns. The bytes halve (`long?` 16 KB to 8.2 KB or 6.6 KB) but the time is the work per
  element: on Intel the compares and cross-lane permutes run only on port 5 (`long?` needs two of them a vector in
  every form), and the slots after a count are never aligned. A bitmap is worth considering for size alone (the
  owner's call, a wire-format change); for Nino class elements and nullable managed structs, whose bodies vary in
  length, the presence byte costs a byte and a branch beside the body and stays.
- Keep the bulk clear for converted nullable writes. Per-slot clearing wrote each slot once but slowed 64 mixed and
  16,384 all-null booleans in four paired runs. Wire bytes matched and Arm64 FullOpts grew from 1,256 to 1,404 bytes.
- Write `bool?` as any two-byte slot (#587): from eight slots the pass every slot size takes; for four to seven, and for
  every count on hosts without vectors and in the netstandard builds, 8-byte words (`CopySlotWords`: each slot kept by
  `(flags << 16) - flags`, its presence bit spread over it, no multiplication for 32-bit x86); a 4- and a 2-byte word
  for one to three. Evidence (M4, .NET 11, cycles of 8 writes): 100 slots 193 → 167, 1,000 1,255 → 843, 8 to 32 slots
  1.09 to 1.13 of the time before; the netstandard2.1 build on .NET 8 100 slots 1,314 → 338, 1,000 12,640 → 2,900. A
  loop a slot with a `bool?` local wrote 1,000 there in 23,755 against 13,043 at equal instructions. Not timed on Mono,
  which turns unaligned 8-byte loads into calls.
- (Before #587.) On Arm64, bypass that converter for nullable bools with the probed two-byte flag/value layout. Expand
  each 0/1 presence bit into a lane mask, clear the null slots and end the final vector at the last complete slot. Use
  64-bit vectors for four to seven elements and 128-bit vectors thereafter. Check the minimum count before hardware and
  layout tests so the single-item control stays flat. Compile the bounded vector loop optimized from its first call.
  The M4 default-JIT 128-item mixed median went from 1.78 us to 38 ns; 16,896 mixed items went from 25.9 to 0.59 us.
  The baseline was still instrumented Tier 0 at 128 items. Offsets zero and one, dirty null slots, and wire output
  matched at 0 B. Write grew from 197 to 346 IL bytes before its shared helpers; Arm64 FullOpts went from 1,256 to
  1,424 bytes plus the 92-byte 128-bit kernel. The x64 FullOpts fallback stayed at 998 bytes. Keep 128/256-bit x64
  candidates out: the shift variant still slowed the emulated 129-item probe by over 30%. The 512-bit cross listing
  showed ZMM loads and stores but did not run on hardware. Both modern suites, the scalar fallback and netstandard
  builds passed (`cc716ba8`).
- (Before #587.) Reuse that write loop for 512/256/128-bit groups on modern .NET. Select the largest complete group
  through NinoSimd and require `Prefer512` (it implies AVX-512BW) for the 16-bit shifts. Four-to-seven-element groups
  take Arm64's `Vector64` or, elsewhere, a `ulong` word. The width adapters contain the shifts and mask; the traversal
  and overlapping tail stay shared. Portable tests directly exercised 64/128/256/512-bit kernels with dirty null slots,
  offsets 0/1/7 and sentinels. The x64 guest selected AVX2 or SSE2 and matched the scalar wire bytes. Offline x64
  emitted XMM/YMM/ZMM bodies of 78/79/99 B; only the audit copy omitted AggressiveOptimization for ReadyToRun. Native
  AVX-512 execution and throughput remain unmeasured. Write IL grew from 499 to 616 B, while the shared loop/group
  stayed 44/48 B. Arm64 bool entry/kernel sizes stayed 1,560/92 B and the raw int entry stayed 1,288 B. The AVX2 guest
  entry grew from 1,093 to 1,205 B plus a 79 B kernel. Four M4 A/B rounds were noisy with 0 B allocation. .NET 8/10
  passed 45 tests each, scalar passed 36 and both netstandard variants passed 32 each (c2c7f291).
- Keep the overlapping final vector (the driver's too). Replacing it with a 64-bit group and up to three scalar slots
  slowed the 16,897-item control by a 12% median. Two-vector unrolling had no repeatable gain and slowed 15,873 items by
  a 4% median. Advancing two byrefs with a signed countdown generated post-index loads and stores, but four default-JIT
  M4 pairs were broadly flat at short sizes and around a 64 KiB input/output footprint. The cursor version grew the
  shared loop from 44 to 81 IL bytes and kept 92 Arm64 FullOpts bytes; emulated x64 remained on the 998-byte fallback.
  All ten wire cases matched at 0 B.
- (Before #587.) Keep the shared loop for four to seven slots. A dedicated one-or-two-group helper removed the loop and
  shrank Arm64 FullOpts from 92 to 76 bytes, but the default JIT used 112-byte Tier 0 code and medians slowed by 10–22%
  in four M4 pairs. Requesting optimization from the first call brought the medians within 1%. Requesting inlining still
  slowed the short cases by 11–24% and grew the Arm64 FullOpts entry from 1,512 to 1,544 bytes. The short helper added
  33 IL bytes beside the shared 44-byte loop. The x64 fallback stayed at 1,091 bytes in all three variants. At offsets
  zero and one, all 26 wire cases matched for each variant and steady allocation was 0 B. Timing around the 64 KiB
  input/output footprint varied. Retain the shared optimized loop.
- (Before #587.) Write one to three bool slots with a single little-endian word store per element. Use typed nullable
  access and zero the entire slot when absent. Four M4 default-JIT pairs improved the present singleton by a 36% median
  and three present values by 23%. Mixed two- and three-item medians improved by 8% and 7%. The null singleton and
  vector controls were broadly flat. The emulated x64 singleton improved 23%; other guest timings were noisy. Nine wire
  comparisons matched at 0 B. Write grew from 346 to 499 IL bytes, from 1,424 to 1,512 Arm64 FullOpts bytes and from
  998 to 1,091 emulated x64 FullOpts bytes. Dirty nulls, disabled intrinsics and portable builds passed (`0e424b38`).

## Nullable bool reads

- Read `bool?` into new storage in one pass that checks flags and values while it copies; check storage in use first and
  then copy, so that a rejected run leaves it with the slots read up to its first invalid value (#587). One to three
  slots go as words read before anything is stored, so the storage may lie over them; four to seven as 8-byte words.
  Return once a netstandard kernel has taken the whole run: those words read and write two bytes even for no slot,
  behind the run and its storage (`KernelHookTests.NullableBoolReadsLeaveWhatLiesBehindTheirRun`).
  Evidence (M4, .NET 11, cycles of 8 reads, before → after):

  | slots | 2 | 4 | 8 | 100 | 1,000 |
  |---|---|---|---|---|---|
  | new array | 203 → 131 | 291 → 163 | 297 → 216 | 752 → 513 | 3,336 → 3,175 |
  | storage in use | 160 → 82 | 245 → 99 | 245 → 166 | 567 → 328 | 1,974 → 1,685 |

  The netstandard2.1 build on .NET 8 read 1,000 into storage in use in 7,205 instead of 26,877.
- (Before #587, and so are the six bullets after it.) Read short nullable bool blocks with the existing checked bool
  primitive after validating every presence flag. The cursor-only trial had no repeatable gain. Inlining the checked
  conversion for every size slowed the above-64-KiB default JIT case despite a smaller OSR loop. Keep blocks beyond
  1,024 elements on the original loop. Four M4 pairs improved mixed 16–1,024-element reads by roughly 10–11%, with zero
  allocation and matching bytes. The 1,025-element control was flat, the cache-boundary cases varied, and emulated x64
  timings were inconclusive. The entry and short helper moved from 163 to 224 plus 76 IL bytes, 212 to 276 plus 132
  Arm64 FullOpts bytes, and 141 to 180 plus 83 emulated x64 FullOpts bytes. Strict bool, fallback and compatibility
  checks passed (`18396f99`).
- Reuse the Arm64 nullable bool slot mask for long reads into disjoint storage. Validate presence bytes first as
  before. Check each masked vector for invalid live values before storing it and use the scalar loop for a rejected
  group to preserve the first exception and earlier writes. Keep dirty null value bytes out of the destination and
  keep overlap and small blocks on their prior paths. Four M4 pairs with default JIT moved 1,025 mixed items from 9.53
  us to 154 ns and 16,897 mixed items from 12.8 to 1.19 us. Short controls were flat, all eight wire comparisons
  matched, and reuse allocated 0 B. Entry IL grew from 224 to 356 bytes with 121 bytes in the two new methods. Arm64
  FullOpts grew from 276 to 356 bytes plus a 252-byte vector loop; the emulated x64 fallback stayed at 180 bytes.
  Dirty-null, invalid-tail and scalar tests passed (`5a9438b9`).
- Start that reader at one full 128-bit group (eight bool slots). Return through the short scalar loop before the ISA
  and layout checks for one to seven elements. Moving the vector test ahead of the old scalar test without that early
  return slowed the singleton. Four M4 pairs with the early return improved the 8-, 9- and 16-item mixed cases by
  medians of 42%, 39% and 57%; 1–7 items, the former threshold's upper neighbor and the cache-boundary control stayed
  broadly flat. Twelve wire cases matched at 0 B. Entry IL fell from 356 to 348 bytes, Arm64 FullOpts moved from 356
  to 364 bytes and the emulated x64 fallback from 180 to 185 bytes. The 252-byte vector loop was unchanged. Test dirty
  null and invalid tail slots at both 9 and 1,031 elements (`c8950716`).
- Handle four to seven elements in the existing short branch using the 64-bit mask and one or two groups. Sharing the
  128-bit loop through a generic read kernel slowed 16,897 items by about 23%. Keep the 128-bit loop and its dispatch
  separate. Four M4 pairs improved mixed 4-, 5- and 7-element medians by 27%, 31% and 35%; one and three elements and
  the 64 KiB control stayed broadly flat. The 128-element control had a 3% slower median. Ten wire cases matched at 0
  B. Entry IL grew from 348 to 369 bytes, and Arm64 FullOpts from 364 to 440 bytes plus a 216-byte short helper. The
  252-byte long loop and 185-byte emulated x64 fallback were unchanged in size. Check the invalid tail in a
  five-element overlapping-vector group (`9bc09098`).
- Check one bool slot with a single scalar helper after the length proof. Validate presence before an active value and
  ignore dirty null value bytes. Inlining the singleton check into the entry slowed the 128-element vector control by
  6%; outlining it brought the follow-up 4- and 128-element differences to about 2%. Four M4 pairs reduced absent and
  present singleton medians by 28% and 32%. Eight wire cases matched at 0 B. Entry IL grew from 369 to 424 bytes plus
  a 56-byte helper. The singleton probe's Arm64 FullOpts entry grew from 600 to 656 bytes plus 128; emulated x64 from
  185 to 220 plus 70 bytes. Both runtime suites and scalar validation passed (`4ee7e0c8`).
- Use the same slot policies for 512/256/128-bit reads and share the checked group with the short 64-bit path. Check
  all presence flags before writing and fall back to scalar order inside an invalid-value group. Keep the existing
  overlap gate. Portable tests covered every invalid-value position around two group boundaries and all four widths,
  including ignored null payloads and partial destination updates. Overlap tests covered both copy directions; the x64
  guest checked invalid presence and values under AVX2, 128-bit and scalar execution. .NET 8/10 passed 62 tests each,
  scalar passed 53 and both netstandard variants passed 49 each. Arm64 entry/kernel stayed 492/252 B. ReadPrechecked
  IL grew from 424 to 496 B; the shared loop/group grew from 36/85 to 44/99 B and replaced the separate 85 B short
  group. Offline x64 128/256/512 kernels were 180/181/207 B, with AggressiveOptimization omitted only in the audit
  copy. The AVX2 guest entry grew from 220 to 334 B plus its 181 B kernel. Four M4 A/B rounds and first-use reads
  varied alongside A/A at 0 B steady allocation. Native AVX-512 throughput remains unmeasured (786c2172).
- Keep the per-vector read until a paired variant preserves cold latency. Sharing the invalid-value exit reduced Arm64
  FullOpts from 252 to 188 B but consistently slowed 1,025-slot reuse. An Arm64-only 16-slot batch reused the 128-bit
  mask and emitted paired loads and stores with one invalid-value reduction. Dispatch inside the existing vector
  method kept `ReadPrechecked` at 496 IL bytes, raised the single-vector method from 44 to 95 IL bytes and added 150
  IL bytes for the batch and its group helper. Arm64 machine code was 292 B for the single-vector method and 300 B for
  the batch. Four warm rounds favored the batch at 1,025 slots across offsets 0/1/7, with 0 B allocated. First reads
  in randomized fresh processes regressed at 9 and 1,025 slots relative to two identical baseline controls. Withdraw
  the batch despite the warm gain. The extracted x64 audit kernels stayed at 178/181/207 B for 128/256/512 bits with
  the Arm64 guard folded. All 27 wire outputs matched. The candidate passed the .NET 8/10, scalar, and netstandard
  2.0/2.1 targeted suites, including first-invalid-value order across the two halves and overlapping tails.
- Do not chase 64-byte-aligned stores for the raw `T?` run on x64, and model an Arm64 kernel with llvm-mca before
  writing it. What bounds the copy, measured for `long?[1000]` (16,000 bytes; local Xeon with AVX-512, decisions
  only; runner numbers from run 43573480826):
  - x64: the kernel (vpshufb, vptestmq, masked vpandq) is 180 ns when source and destination are both 64-byte
    aligned, 193 ns with split loads only, 245 ns with split stores only (the destination is 4 bytes into the buffer,
    after the count, so every 64-byte store crosses a cache line) and 270 ns with both. Three kernels that store
    aligned all lost the gain elsewhere: two more shifted loads for the presence (340 ns: every extra 64-byte load
    splits too), cleaning as before and moving the result to the destination's phase with vpermt2d (255 to 277 ns: a
    third port-5 operation a vector), and loading at the destination's phase with one vpermt2d gathering each
    dword's flag (230 ns with split loads, 187 ns without: four operations, because the JIT does not fold
    `Equals(x & mask, Zero)` into a two-operand vptestm and emits the AND on its own). Source and destination are
    64-byte aligned relative to each other in one case of eight, and Nino controls neither address.
  - Arm64: one 16-byte vector is one element of a 16-byte stride, and its three operations (tbl, cmtst, and) wait
    for the two vector pipes of a Neoverse core: llvm-mca (`-mcpu=neoverse-n2`) gives 4.0 cycles for two elements,
    the structure loads (ld2, st2) 3.5 and a 32-byte copy 1.0, and the runner agreed (the tbl kernel against the
    structure loads: 1.00 in every case over 8 rounds; `long?[1000]` 752 ns against MemoryPack's block copy of
    SafeNullable at 268 ns). Words in general-purpose registers with a conditional select model at 1.9 cycles, but
    the JIT compiles a ternary in a loop to a branch per element, and its branchless form (cmp, cset, zero-extend,
    neg, and) models at 4.5 cycles on Neoverse-N2 and 9.0 on Apple M1 against the vector kernel's 4.0 and 2.5.
  A run that must clear each element cannot reach a block copy; `NinoNullable<T>` (memory that is already the
  wire) is the form that does: its `long` and `int` arrays wrote 1.1 to 1.8 times as fast as MemoryPack's
  SafeNullable on all four runner CPUs.
- Never build a value by writing part of a local and reading the whole back (`T present = default;
  Unsafe.As<T, byte>(ref present) = 1; field = present;`): the load is not covered by one store, so it waits for
  both to retire (a store-forwarding stall for every value). `NinoNullable<T>`'s constructor did, and its single
  values and non-block arrays took 1.3 to 10 times as long as `T?` on the runners; keep such a constant in a
  `static readonly` field per `T`, and fill arrays with stores into the destination, never through a local.
- Align the stores of a slot kernel to the destination, never the loads: write the first step as it lies and go on
  from the first slot that starts a vector of the destination, where whole slots lead to one
  (`NinoUnsafe.BytesToAligned`; for 24 bytes a step is three vectors and one or two slots may lead
  there). Why: the kernels are two or three operations a vector and their stores bound them, and a 64-byte store
  that is not aligned straddles two lines. Evidence (local AVX-512 Xeon with VBMI and GFNI, 1,000 elements, one
  process a build): `long?` 230 ns unaligned, 154 aligned, a copy 115; `int?` 131 and 96; 256-bit vectors slower at
  every position (309 and 216). The GF(2^8) clear itself moved no case on runners (43581721720, 43600970932).
  Where whole slots never lead to a line (a top-level run: 4 bytes of length into an 8-byte aligned array), clear
  each vector where it lies in the source and join the bytes of two consecutive results that fall on one line of
  the destination with one `vpermt2d` (index `j + head / 4`, built once a call; one uop on Ice Lake, Sapphire
  Rapids and Zen 4, where `vpermt2b` is three): `NinoLinesPass`, for slots of 8 and 16 bytes, every store
  but the first and the last two aligned. 1,000 elements, three interleaved processes a build, ns, 68291cde
  (the buffer lead) / c1ccaebf / this, misaligned phases: `long?[]` 250 / 250 / 191, `Vec3?[]` 270 / 270 / 207,
  `List<long?>` 234-250 / 250 / 193, a class with that list second 234-256 / 250 / 195, `int?[,]` 122 / 122 / 114,
  `int?[]` 130 / 130 / 116 (at a 28-byte phase c1ccaebf 139, this 135); where elements start a line all three
  164 / 168 / 102 (`long?`, `Vec3?`, `int?`);
  a copy of the bytes 116 and 62; the 16-byte struct into a writer 3.34-3.40 in all. 24 bytes realigned too at the
  time, their kernel being three operations a vector (the flags permuted, ANDed with the bytes kept, multiplied):
  `decimal?` 656 to 528 ns with both, in-process A/B; at four or five operations (the lane test) the realigned period
  took 513 against 510-560. AVX2 has no one-uop dword shift across a 32-byte vector, so it keeps the
  split stores: a plain 32-byte copy 4 bytes past a line took 288-294 ns for 16,000 bytes against 100-103 on the
  line (memcpy 123-129; local Xeon, `DOTNET_EnableAVX512=0`), and the clear adds only 10-20 ns to it; realigning
  the results (`vperm2i128` and `vpalignr`) lost in L1 (350 against 303-315 ns) and matched memcpy only past it
  (40,000 bytes: 1,055 against 1,314, memcpy 1,070-1,128), not tried in the code. What
  is left to a copy is the kernel's ALU work: four operations a vector on ports 0 and 5 (`vpshufb`, `vgf2p8mulb`,
  `vpermt2d`, and for 8 bytes the masked AND) against none. Short runs (under 256 elements) could not be timed on
  that shared machine: identical processes read 19 or 298 ns for 128 `int?`, so the gate is the alignment
  rule's 8 vectors, not a measured threshold.
- Do not move where Nino's own buffer starts to align a run (`NinoArrayBufferWriter.Start`/`Lead`, 9d97ff20,
  reverted): it puts a top-level collection's slots on a line's start, and runner A/B 43660200531 measured that as
  20 to 36 % on Xeon 8573C / 6975P-C and 8 to 20 % on EPYC 9V74 (`NullableLongs` 191 -> 151 ns), nothing on
  Neoverse-N2; but every tiny top-level write paid its bookkeeping (`SimpleStruct` 0.79 -> 1.16 ns; locally 3.55 ->
  3.9 into a writer), a grid's header is not 4 bytes so its elements left the line (`NullableGridInts` 77 -> 107 ns),
  and a member collection never sits at the lead. Without it a top-level run's slots are 4 bytes off every 8-byte
  boundary, and nothing tried puts their stores on lines for less than the split costs (local, AVX-512 Xeon, 1,000
  elements, led / not led: `int?` 108 / 130 ns, `long?` 174 / 246, `Vec3?` 186 / 264, `decimal?` 452 / 615): the
  two-vector permutation at the destination's phase (`NinoMask.CopyCleared`, five operations a vector) took 143 to
  164, 275 to 350, 280 and 605; on 32-byte vectors a second load 4 bytes back for the flags of an 8-byte stride
  took 213 against 180 with GFNI and 212 to 240 against 204 to 209 without (`DOTNET_EnableAVX512=0`). Arm64 needs
  none: the lead changed nothing on Neoverse-N2. What took back most of it for strides 2 to 16 is the realignment
  of the results (`vpermt2d`, the bullet above). A per-thread pinned scratch buffer with the offset for top-level
  1-D arrays and `List<T>` only (#507, so other values keep the plain writer) did no better: runner A/B 46946020532
  moved no raw `T?` array (SerializeRawNullables 1.00 everywhere) and still slowed single values on every CPU
  (SerializeNullableObject 0.76-0.94, SerializeSimpleStruct 0.78-0.95). Read this bullet before trying a third form.
- Keep 24-byte slots on a round of three whole vectors, not on the permutation of whole elements
  (`NinoMask.CopyCleared`'s overlapping form, 48 bytes a step, so no store is ever aligned): 1,000 `decimal?` 482 to 532 ns against 584 to 715
  at every position, 393 against 583 on a line's start (local); ee3456d4, which moved them, measured 0.999 to 1.027
  on five runner CPUs.
- Write a run over itself only where its slots tile a vector (2, 4, 8, 16 bytes: `NinoNullables<T>.InPlace`).
  The kernels of other strides store a whole vector past their last whole element and read those bytes again from
  the source in the next step: in place they lost data (`HashSet<decimal?>` and a 12-byte struct, caught by
  `NullableSlotTests` when the set's values were packed out of its entries and cleaned where they lay).
- Never read or write slots one at a time through the slot formatter: each goes through its interface and the
  run's kernel (about 7 ns). A collection that takes elements one by one reads the run a chunk at a time (`NinoReads`)
  or, where a slot is its value's memory, moves it as raw elements are
  (`INinoFormatter<T>.SlotsAreMemory`: a `HashSet<int?>` out of and into its entries, write 1,140 -> 225 ns, read
  into a new set 5,848 -> 4,100, local; one at a time it read in 12,174).
- Not taken: a presence bitmap with dense values in place of the slots. Both tuned (4-way unrolled, aligned,
  143,000 round-trip checks), 1,008 elements, local: it halves the bytes and writes 9 to 30 % faster where slots
  cannot be aligned, but reads 60 to 75 % slower than a slot read that checks only its flags (the values go back
  into `T?` memory interleaved), writes 15 to 30 % slower with AVX2 and 8 to 36 % slower without SIMD, and
  `decimal?` slower everywhere (#295). Arm64 not measured.
- Expect nothing from aligned stores in a read of a new `T?[]`: 1,000 `long?` are its allocation (2,560 ns against 236
  into an existing one, local, workstation GC), and an aligned head step changed nothing measurable. The pass lines them
  up since #587 because storage in use gains (150 `long?` 952 → 792 cycles of 8 reads, M4).
- Clear a run whose elements do not tile a vector with `NinoMask.CopyCleared`, one kernel for every mask and every
  set of flags (a `T?` element is its mask and the triplet `(0, alignment, size)`, a raw struct its fields'): AVX-512
  VBMI with GFNI, each byte multiplied by its flag gathered by one permutation, rows of tables per phase (where in
  an element a vector starts). Which loop, by what it measured (local, AVX-512 Xeon, 1,000 elements, serialize):
  - elements under 16 bytes, or that divide 64: a vector's whole elements a step from the vector itself (`vpermb`,
    three operations), the stores overlapping (or, dividing 64, aligned where whole elements lead to a line); 6
    bytes 110 ns against 145 for the aligned loop below, 12 bytes 230 against 250, a 16-byte struct of two `int?`
    258 against 300;
  - longer ones: whole vectors on the destination's 64-byte boundaries at any phase, the flags from the vector
    before and the vector (`vpermt2b`, three uops on Intel: five operations a vector); 20 bytes 343 against 365 for
    the overlapping form, a 40-byte `T?` 1,190 against 2,200 to 2,800 (one element a 64-byte store, 24 bytes into
    the next), a 40-byte struct of an int, a `long?` and a `double?` 1,185 against 2,190 to 2,500, a copy 1,050;
    the rows of a period of 3 or 5 vectors stay in registers (20-byte elements 330 ns against 500 with rows loaded
    per vector: kernel harness), longer periods and nested values load them (a 48-byte `T?` of that struct 2,140
    to 2,260 against 2,500 to 3,400);
  - the last vector ends the run at any phase, so nothing is left to the element-by-element path (five 12-byte
    elements there took 30 ns of 245).
  Keep the tables on 64-byte boundaries (a pinned array): a row loaded across two lines three times a vector took
  2.2 ns a vector against 1.5. Time such kernels end to end, with the source array pinned at one phase in every
  process: a kernel harness whose source and destination shared their low 12 address bits ranked the overlapping
  form 30 % behind the aligned one (4K aliasing), the opposite of the real path, and an array the GC placed
  elsewhere moved `long?` from 128 to 194 ns between two processes of one build.
- Without VBMI, clear a raw struct run's absent values in the masked copy's pass where each is a `Nullable` of a
  primitive (`FlagsBefore`, on Arm64 `FlagLanesBefore`): each vector loaded again its lane width earlier, where every
  value lane finds its flag lane, one lane compare and an AND-NOT. Three traps, each measured: the lane width must be a
  type parameter
  (a `switch` on it per vector, though perfectly predicted, made the loop twice the masked copy's time: 2.5 us
  against 1.2 for 1,000 40-byte structs); the vectors must sit at multiples of the lane width into the run, so align
  them to the source, not to the destination, which follows a 4-byte length (aligned there, every lane compare read
  half a flag lane and half a value: absent values went through uncleared, and only the tests at every offset
  caught it); and a packed struct (`Pack = 1`, an `int?` at offset 1, a 9-byte stride) has no lanes, so the stride
  and every value offset must be multiples of the width. Before, the copy then walked each element's absent table
  (a flag read back, a branch and a variable-length clear per field): 3.3 us on EPYC 7763 and 3.1 on Neoverse-N2
  against 0.8 and 0.6 for MemoryPack (run 43714421476); locally with AVX-512 disabled 3.6 us became 2.1 to 2.4, the
  extra vector load and four ALU operations still a cycle a vector over the plain masked copy (1.2). Not kept: a
  second pass per 2 KB chunk with the offsets as `NinoLayout<T>` constants and branchless clears (2.44 us, the same
  gain for a second mechanism). Runner A/B 43739748813 (56346978): RawNullables serialize 3,293 to 1,299 ns on EPYC
  7763 and 3,091 to 2,396 on Neoverse-N2, unchanged on the VBMI CPUs; still 1.6x and 4.1x MemoryPack's there.
  Since then three operations a vector with the period's tables in registers (the multiplication bullet above).
- With AVX-512 store a run of `int?` or `long?` in whole lines wherever it lies (`NinoLinesPass`): each vector through
  the slots' own step as it lies (`FlagsWithin`: `vpshufb`, `vgf2p8mulb`), then two results joined to a line by one
  `vpermt2d`, four results and then four line stores a round. Never replace that permutation with two unaligned loads a
  vector (the vector at the destination's line and the one 4 bytes before it, whose value dwords give each value its
  flag: a subtraction from zero and one ternary logic, no shuffle). Why: both loads straddle cache lines, which costs
  more than the permutation saves. Evidence (#270, local AVX-512 Xeon, 1,000 `int?`): the kernel alone took 131 to 174
  ns against 122 to 126 for the whole `Serialize` through it (a plain copy of the 8,000 bytes about 96). The gap left on
  the VBMI runners (6975P 86 against MemoryPack's 59 ns, run 43739748813) is the clearing itself.
  - Join results; do not look the flags up across two vectors (`FlagLines`) where slots tile a line. The same
    operations in the other order (`vpermt2d` of two raw vectors first, each result stored as it is made) wrote
    `int?[1000]` in 97 → 107 ns and `long?[1000]` in 189 → 213 on the EPYC 9V74, `int?[1000]` in 76.5 → 81 on the Xeon
    6973P and 113 → 120 on the 8370C (run 52863386257). One operation more, the flag's bit shifted over its lane (two
    shifts and a `vpternlogd` behind the `vpermt2d`), took 1.20 and 1.25 of the time on Zen 4, 1.24 to 1.29 and 1.19 to
    1.21 on the Xeons 6975P and 6973P (run 52664430690). llvm-mca, which spreads operations over the ports ideally,
    gives all three the same cycles: a line's 512-bit operations leave a Zen 4's pipes no spare cycle, so count them and
    keep the order that a runner proved. With the joined results back both are level with the code before #587: 1,000
    `int?` 94.0 → 93.7 and 1,000 `long?` 191 → 193 ns on the 9V74, 51.0 → 50.0 and 103 → 104 on the 9V45, `long?` 149 →
    142 on the Xeon 6975P, where `int?` takes one of two times on both sides (run 52979455155).
  - Take `FlagLines` for slots of 12, 20 and 24 bytes, which tile no line. A step whose slots do not tile a lane loads
    each vector twice and joins two shuffles, a line loads it once: 16 `Guid?` 30 instructions instead of 39 and 7.5
    cycles instead of 10 (llvm-mca, Zen 4 and 5; level on Sapphire Rapids). Below 24 lines such a run starts at its own
    phase, as the vector in front of the first line costs more than aligned stores save (break-even estimated at 12 to
    18). Against the loops before #587 (run 52863386257): `decimal?` 0.83 of the time on the 9V74, 0.90 on the 6973P and
    1.07 on the 8370C for 32 (equal code there up to 1.07), 0.89 to 0.98 for 1,000; `Guid?` 1.00 to 1.05.
  - Keep the way to the first line short: it is the same for 64 slots as for 1,000. Zen 5's whole loss was about 30
    cycles a run (run 52664430690: 8.5 ns on the 125 lines of `int?[1000]`, 9.4 on the 250 of `long?[1000]`). Look a
    phase up in a packed `ulong` and scale it by a constant (the loop's first tables wait for it, and a 32-bit division
    takes 10 to 15 cycles). Choose between two loops in a method without one (`NinoLinesPass.CopyMany`): in front of a
    loop the choice waits for the registers that loop saves, and the loop taken saves them again. With nothing to
    choose, hold the step of the short runs and that of the lines in one object (`NinoRoundPass`' `TFew`): a second pass
    in front took 7 of the 49 cycles of 32 `decimal?` (Zen 4), as the first tables waited for one more pointer. llvm-mca
    over the whole traced run, cycles over the code before #587 on Zen 5, Sapphire Rapids and Ice Lake, first form →
    `FlagLines` for all: 1,000 `int?` 40 → 17, 46 → 13, 92 → 10; 64 `int?` 28 → 11, 32 → 13, 94 → 12; 32 `decimal?` 38 →
    2, 25 → -9, 105 → 4.
- Write a `T?` run that no pass takes (without AVX-512 VBMI and GFNI, since #587 slots of 19, 21 to 23, 25 to 31 and
  from 33 bytes on, whose flags lie further back than the 16 bytes before a vector's lane) an element at a time
  (`NinoNullables.CopyPieces`): its whole vectors of 64, 32 or 16 bytes, then one more vector that runs at most 12 bytes
  into the next element (which writes those bytes again; never the last element, so nothing goes past the run), else
  exact narrower pieces (a vector of 32 or 16 bytes, words of 8, 4, 2, 1). Each vector is multiplied by the flag spread
  from the vector itself (`vpbroadcastb` from a register, `pshufb` with zero, `dup`; then `vgf2p8mulb`, `psignb`, Arm64
  `mul`), ANDed with the bytes kept only up to the element's last cleared byte, the keep rows in registers, up to four
  vectors loaded before the first store; stores in address order, values read from the source. AVX2 took all strides of
  17 to 31 bytes this way (one 32-byte vector an element). Local (Emerald Rapids, 1,000 elements, every fifth null, ns,
  main 8fa416bf / faf9de98): `DOTNET_EnableAVX512=0` 20 bytes 1,170-1,330 / 830-990 (AVX2 used to take the masked copy
  and the pass over the flags), 28 bytes 1,470 / 1,100, 32 bytes 1,380 / 1,230, 48 bytes 2,030-2,190 / 1,680, 56 bytes
  2,680-2,810 / 2,260-2,310, 72 bytes 2,520-2,630 / 2,230-2,250; `DOTNET_EnableAVX2=0` 20 bytes 1,610-1,740 /
  740-940, 28 bytes 2,930 / 1,020, 32 bytes 2,040 / 1,150, 48 bytes 3,100 / 1,730, 64 bytes 3,980 / 2,290, 72 bytes
  4,240 / 3,240. Arm64 by llvm-mca on the qemu listings (cycles an element, main / this): 20 bytes neoverse-n1 6.0 /
  3.5, neoverse-n2 5.8 / 3.0, neoverse-v1 4.8 / 1.4, apple-m1 9.5 / 2.5; 48 bytes 8.0 / 5.0, 6.5 / 4.0, 6.8 / 2.0,
  10.0 / 3.5; owed a runner A/B (Neoverse-N2, EPYC 7763). What lost, so not retried: a vector further than 12 bytes
  past the element (40 bytes as two 32-byte vectors, 24 past, 2,430 against 1,810 for a vector and a word; 48 bytes
  as two, 16 past, 2,520 against 2,050; 72 as three 3,620 against 2,500); the loop before (453b953c: the flag spread
  from a general register through `vmovd`, a loop over the element's vectors and a test per piece of whether it
  keeps every byte, which the JIT compiled to two branches a vector); the flag as `0 - broadcast` and two ANDs a
  vector instead of the multiplication (20 bytes with AVX2 930-1,060), and the keep rows loaded from the array per
  vector (1,000-1,110). The earlier pieces' measurements, against the masked copy and its pass: 72 bytes with
  AVX-512 (the flag over 64 bytes before its value's end) 2,350-2,500 against 2,720-2,870, a copy 2,030; 144 bytes
  4,310-4,600 against 5,550-5,620. Strides under 16 bytes that do not tile a vector take a 16-byte vector's whole
  elements a step (now `FlagsAcross` over whole vectors; pshufb or tbl, then the multiplication): 6 bytes 235 ns against
  740 to 950 with AVX2, 12 bytes 440 to 460 against 950 to 1,650; a 32-byte step there needs a second `pshufb` for the
  bytes whose flag is in the other 16-byte lane, as many port-5 operations an element as now on Intel (not tried; Zen
  3's two shuffle pipes might gain, an A/B question). wip/simd-coverage stored the first vector last and ended with an
  overlapping one: 1.7 to 1.9 times the base for 72 bytes. Use the constant-size element pass
  (`NinoNullables.ClearAbsent`) where the fused word copy or vector kernels do not apply. Iterating the mask's list
  of values took 1.3 to 2 times as long (`int?` 1,820 ns against 1,110, `DOTNET_EnableHWIntrinsic=0`).
  - Slots of whole vectors (32 bytes) take it at every length, and those of 20 bytes in runs below eight slots with
    16-byte vectors (24-byte ones go there by words; four slots with 32-byte vectors and two with 64-byte ones are
    estimates), where a pass's set-up costs more than its lookups save (`NinoNullables.FlaggedFrom`). Evidence (M4,
    .NET 11, cycles of eight writes, the pass / slot by slot): `decimal?` 2 slots 119 / 98, 5 161 / 127, 8 169 / 164,
    16 238 / 252, 100 987 / 1,309; `Guid?` 5 165 / 142, 16 204 / 272; 32-byte slots 3 154 / 114, 8 188 / 164, 32 466 /
    459, 100 1,317 / 1,305; lengths of 1 to 8 at random 166 / 125, 154 / 136 and 196 / 132 (#587).
- On Arm64 multiply by the flag instead of testing it: `tbl` then `mul` (two operations a vector) for strides up
  to 16 bytes, where `tbl`, `cmtst` and `and` were three for the two vector pipes of a Neoverse core, which a
  vector store's data takes too. llvm-mca, 32 bytes a step: neoverse-n2 3.0 cycles against 4.0 (a copy 1.0),
  neoverse-n1 3.0 against 4.0, neoverse-v2 2.0 against 2.3, apple-m1 2.0 against 2.3; unrolled four ways it is the
  same per byte (6.0 for 64). Keep four independent 16-byte vectors and let the stores follow the 8- or 16-byte
  slot phase. The 1 KiB alignment trial improved Apple, but Neoverse-N2 runner 49271269663 gave base/head 0.69–0.71.
  The aligned listing replaces two `ldp` and two `stp` per 64 bytes with four individual loads and stores, carries a
  table register between iterations, and doubles the loop-control frequency. The phase-table lookup and extra
  call run once per collection. The 1,000-item cases are above the threshold, so the steady-state changes are the
  likely cause. The N2 llvm-mca model of the emitted loops puts them at 5.0 versus 7.2 cycles per 64 bytes.
  For 24-byte slots keep the three `tbl`/`mul` pairs for two slots. That listing retains paired loads and stores,
  and runner 49271269663 measured 1.14 on N2 for decimals. Since #587 the driver lines up the array's side of a run (a
  write's loads, a read's stores) from a round and 1,024 bytes on, with its paired loads and stores: on N2 that neither
  won nor lost much, 1,000 `int?` and `long?` in 1.04 and 1.03 of the time for writes and 1.01 and 0.99 for reads (run
  52664430690). Write a round with its four loads first and its four stores last (`NinoRoundPass.Four`, for steps that
  neither look back nor carry): with the first two stores in front of the second two loads the same 16 instructions
  wrote 1,000 `int?` in 191 → 198 ns and 1,000 `long?` in 382 → 394, about 0.17 cycles a 64-byte round at both sizes
  (N2, 1.03 to 1.04 in both runs, 52664430690 and 52863386257). llvm-mca's N2 model gives either order 6.0 cycles with
  both vector pipes full. Stored last, both take the time before #587 on Neoverse-V3 (192 and 388 ns, run 52979455155)
  and less on N2 (191 → 188 and 382 → 373 ns, every round apart, run 53070754226). Leave what is checked in pairs: N2
  reads both level that way. On Apple, the decimal write went from 381 to 339 ns, while the `ld3`/`st3` trial took
  957–975 ns.
- Fuse flag, padding and absent-value handling into the word copy when SIMD is disabled and the little-endian
  8-, 16- or 24-byte slot matches memory. Otherwise the fallback copies or masks the whole span before clearing
  absent values in a second pass. On Apple Arm64 with intrinsics off, the 1,000-item int and decimal writes fell
  from 618/956 ns to 350/378 ns. Keep the conversion fallback for other layouts and nested nullable fields.
- Keep one destination reservation for a ranked array's shape and nullable slots. Use the same `WriteSlots`
  kernel as the contiguous array, list and memory paths or each half of a wrapped queue. Use the aligned
  `Nullable<T>` wire slot size here. The explicit `NinoNullable<T>` formatter keeps its separate `2 * sizeof(T)`
  contract. The grid write stayed within 5% of the Haswell baseline across the pooled medians.
- Keep the single three-vector AVX2 body for 24-byte slots. Unrolling two periods on Haswell raised the
  1,000-item decimal write by 4–6.5%.
- Keep AVX2 `vpshufb` + `vpsignb` for 8- and 16-byte slots. Per 64 bytes it uses two loads, two shuffles,
  two signs and two stores. A dword presence compare needed two shuffles, tests and pairs of masks instead.
  On Haswell the compare loop for int, long and Vec3 was 26–49% slower at the tested nonzero destination phases.
  Splitting each store into two 128-bit stores was 33–62% slower at those phases.
- Count the realignment separately from the AVX-512 GFNI conversion. Int, long and Vec3 need one load,
  `vpshufb`, `vgf2p8mulb` and one store per 64 bytes. `NinoLinesPass` adds `vpermt2d` per line and a register
  move per four lines. The int compare prototype cross-compiled to a load, `vpandq`, `vptestmq`,
  a zero-masked `vpandq` and a store, before any realignment. It substitutes three operations for the two GFNI
  operations. With realignment in both modeled loops, Granite Rapids stayed at 2.0 cycles per 64 bytes, including
  when the GFNI loop used an immediate `valignd` in place of the variable permutation. Keep the existing kernel
  pending a native AVX-512 throughput win. A phase-indexed `vpermt2b` of two raw lines followed by zero-masked
  `vgf2p8mulb` writes the aligned line with four data instructions, including the load and store. Crossgen2
  emitted the masked multiply, but the Granite Rapids llvm-mca model rose to 2.25 cycles per line. The Zen 4
  model fell from 4.3 to 4.0 cycles per four lines. Time that variant on a native Zen 4 before selecting it.
- Keep GFNI for 16-byte nullable slots on AVX-512. In the Granite Rapids llvm-mca model of the realigned
  `long?` loop, both `vpshufb` + `vpcmpneqb` and `vpshufb` + `vptestmb` needed a zero-masked register move
  ahead of the full store and raised throughput cost from 2.0 to 3.0 cycles per 64 bytes. Collecting eight
  qword flags into low mask bits with `vpermb`, then using `vptestmb`, `vpmovm2q` and a ternary AND, also modeled
  at 3.0. A masked memory store leaves old bytes in its off lanes and cannot clear an existing destination.
- Time end to end with one non-generic call site per case and many short rounds that interleave every case and
  destination phase, keeping each one's minimum. Why: through one generic lambda `NinoSerializer.Serialize<T>` ran
  as shared code whose profile depended on the case mix (a 16,000-byte copy read 115 ns in one process and 871 in
  the next), a single destination phase per process left the profile one-sided (1 KB copied in 110 ns, 14-15 with
  ten phases mixed), and back-to-back rounds carried a busy sibling hyperthread into every round of one case. With
  both fixes three processes a build agreed within 2 % at 1,000 elements.

- Check a `T?` slot's padding and absent value under Untrusted in the same pass as the copy, at the widest vector the
  CPU's `TVector`/`TOps` selection gives (`NinoMaskPass.ForSlots<ComparedCopy>`), and on Arm64 with `ldp`/`stp` and
  `uzp1`/`uzp2` splitting flags from values. Why: a fixed Vector128 loop of its own read `long?[1000]` at 0.73-0.83 of
  the flag-only base on 9V74, 7763 and N2 (run 47200862361); the shared selection brought x64 to 0.92-0.98 (run
  47221208132), and the unzip N2 from 0.75 to 0.85 (`ld2`/`st2`: 0.76; run 47231036787). The rest is the absent
  values the flag-only pass never read (N2 model: 8 cycles per 64 bytes against 5). `decimal?[]` reads 2-2.9x
  faster with the 24-byte check (#300).

- Do not add a single reservation per record (LuminPack's snapshot of each reference member, then one
  `ReserveRecord`) on top of one flat body's `Ensure` (`NinoFlat.WriteInline`); a run of bodies checks each
  element's room once instead of sizing it ([jit-collections.md](jit-collections.md), "Check a run's room"). Why:
  SimpleClass, SimpleClasses and NullableObjects writes are within 1.05 of LuminPack 2.0.0-rc.2 on 9V74, 7763, Xeon
  6975P and N2 without it (run 47276801859, #302); LuminPack still led on class reads (EventStream, LockstepFrames,
  RpcCall: #305).

## Four-slot writes and short reads

- Distinguish the earlier Arm64-only gain from native x64. The earlier group of four reduced local Arm64
  `Guid?[]` writes from 13.1 to 10.3 ns (32) and 369 to 253 ns (1,000) with tiering disabled.
  The subsequent native Haswell runs reported 46 → 46 and 1,509 → 1,528 ns, respectively.
- Write 20-byte slots in a round of five vectors whose flags are looked up in their own lane and the 16 bytes before it
  (`FlagsAcross`, #587; a two-register `tbl` on Arm64, two `pshufb` joined on x64), as every slot of up to 18 bytes, of
  20, 24 or 32 that does not tile a vector. The hand-written group below is gone. From eight slots on (the bullet on
  runs no pass takes has the shorter ones). M4, .NET 11, cycles of 8 `Guid?` writes: 8 slots 135 → 156, 16 184 → 204,
  32 310 → 315, 100 863 → 861 (26 instructions for 80 bytes against 27; now 19, "Writes" has the round's first and last
  vector). Runners on that first form, 32 and 1,000 slots (run 52664430690): 1.32 and 1.31 on Neoverse-N2 (the register
  moves, [vectors.md](vectors.md#vector-loops)), 0.98 to 1.04 with AVX-512, 1.12 and 1.06 on the EPYC 7763.
  - With 32-byte vectors join a round's flags in one register and look every vector up in that one (`FlagsJoined`,
    `INinoVectors.Join`: raw slots of 12, 20 and 24 bytes, whose only flag is their first byte). The first bytes of a
    round's slots lie at different dwords modulo 32, so blends by constants (`vpblendd`) put them all in one register;
    `vperm2i128`, a shift and `vpblendw` put those of the other lane 2 bytes behind each; one `vpshufb` a vector then
    finds each byte's flag. No vector is loaded twice, and five tables do where two lookups a vector took ten.
    Instructions a round, before #587 / its first form / now: eight `Guid?` 52 / 39 / 31, four `decimal?` 18 / 19 / 21,
    of which on Zen 3 8 / 9 / 5 take one of the two shuffle pipes (a blend takes any of the four). Cycles a round in
    llvm-mca, Zen 3 and Skylake: `Guid?` 10.1 / 7.6 / 6.6 and 11.1 / 10.1 / 8.1, `decimal?` 5.4 / 5.1 / 3.8 and 6.1 /
    6.1 / 5.3. On the EPYC 7763, the runner without AVX-512, 32 and 1,000 slots take 18.2 → 14.5 and 514 → 458 ns
    (`Guid?`), 17.0 → 14.2 and 594 → 578 (`decimal?`) against the loops before #587 (run 53070754226).
  - Start a run of fewer than ten such rounds with a round, not with a vector up to the first boundary: 32 `Guid?` (640
    bytes, rounds of 160) were that vector, three rounds and a fourth that ended with the run and loaded its ten tables
    again, 18.3 → 21.4 ns on the EPYC 7763 (run 52863386257). Started with a round they take 14.5 (the run above). Ten
    is an estimate.
- (Before #587.) Group four raw 20-byte slots into five 16-byte loads and stores. Arm64 uses a two-register table
  lookup where flags come from different vectors. Use one `vpblendd` on AVX2 or `shufps` on SSSE3
  to put both flags where one `pshufb` can reach them. A 16-byte `palignr` window cannot contain two
  flags 20 bytes apart. Edge vectors use one shuffle. The tail with a four-byte header and full
  payload uses a masked header and a 16-byte AND with the broadcast negated flag, loading two slots
  before their stores. Other layouts keep the general pieces fallback.
  - The old Haswell AVX2 loop loaded and stored 32 bytes per 20-byte slot and replayed 12 bytes in
    the next store. It also had a separate byte probe, a broadcast, a padding AND, and a sign
    instruction. The SSSE3 form used two 16-byte loads and stores, one flag shuffle, and two sign
    instructions. Neither emitted software prefetch. With independent input and output buffers,
    the overlap is between adjacent stores. A 32-byte access on a 20-byte stride crosses a 64-byte
    line at seven or eight of its 16 phases, depending on the base address. Unaligned 16-byte
    accesses on the group's 16-byte grid cross at one in four phases.
  - On `llvm-mca`'s Haswell model, the extracted old AVX2 loop reports 3.5 cycles per slot. The
    shared group reports 7.8 cycles per four slots with `vpblendd`, against 8 with the VEX
    `shufps` candidate. With AVX disabled, the old SSSE3 loop reports 4.5 cycles per slot and
    the group reports 13 per four slots. The AVX2 header and payload pair reports 6 per two slots.
    The model omits cache splits and mispredictions and cannot account for the entire native
    1.5 ns per slot.
    The AVX2 and SSSE3 variants agreed byte for byte under emulated x64.
- Reuse one flag-index map across the tiled widths. A single 8-, 16- or 24-byte slot uses the existing
  word stores. Hoist the AVX2 shuffle mask out of the four-vector loop. Each `vpshufb` formerly
  took the mask from memory. Keep `vpshufb` and `vpsignb` per vector. Replacing the sign with
  subtract and AND costs an extra instruction and changed the
  model from 1.3 to 1.5 cycles per vector in the isolated load/clear/store. Keep the sign form
  pending native measurements.

- Check short tiled runs with the same two-window copy as bools (`NinoChecks.CopyWindow`). Compare both loads before
  storing on reused storage. (Before #587, and gone:) for up to four slots with a 16-byte payload, fuse the flag check
  into the copy only for unpublished storage. The Untrusted copy also accumulates invalid padding and nonzero absent
  values. It can take this path when the layout has no separate payload check, including a raw wrapper with only a
  presence check. Trusted `NinoNullable<T>[]` keeps its existing raw-copy semantics. The local Arm64 short-read probe
  for four `Guid?` values took 11.6 → 9.5 ns before the ownership check was tightened for generic span callers.
  The per-slot fused copy lost at 1,000, and a four-slot fused flag copy also failed to improve 1,000 reliably.
  Keep the existing large-run validators and bulk copies.

## Single values

The top-level `T?`, a nullable member and a nullable element of a formatted collection all end in
`Reader.ReadNullableRaw` / `ReadCursorNullableRaw` and `NullableWords<T>`. Numbers are cycles on an M4.

- Read a present `T?` of more than 16 bytes as a flag store and one unaligned block copy of T's bytes where T starts
  below offset 8, and leave one at offset 8 to the JIT. Why: the JIT read T into a local and copied that; the block goes
  straight to the slot, but a T at offset 8 already had one aligned copy. Evidence (before → after): `Guid?` new
  9.7 → 7.3 and into a slot 5.3 → 4.1 on .NET 11, new 14.7 → 11.0 on .NET 8 and 13.8 → 10.3 on .NET 10; a packed struct
  of 17 bytes 15.4 → 11.5 and 15.4 → 13.5; `decimal?` with the block 6.6 → 7.3, so it keeps its copy.
- Take T's offset in `T?` from the value's address, never from `SizeOf<T?>() - SizeOf<T>()`. Why: a T whose explicit
  size is no multiple of its alignment has the bytes that round `T?` up behind it. Two ints with
  `StructLayout(Size = 9)` lie at offset 4 where the sizes say 7, and single reads and members of such a `T?` came back
  shifted, without an exception (`TopLevelFastPathTests.NullablesRoundTripAsPresenceAndRawBytes`, sizes 9 to 11).
- Keep nothing a single read needs across the cold recycle call: a value or an address needed after a call takes a
  callee-saved register, which every read then saves and loads, also those that never call. Evidence: with the slot
  cleared before the call (#608) a single present `SimpleStruct?` took 6.5 instead of 5.0; a helper that returns the
  null (`value = Recycle(value)`) took 5.0 again. A loop wants the opposite: over a `Dictionary<int, int?>` the slot's
  address must not live past the call ([jit.md](jit.md#registers)). List both when this helper changes.
- Do not read `HasValue` of the caller's local on a read path: it splits the local into its fields, which then join
  through the stack to be returned (30 → 39 to 46 instructions, 5.0 → 8.3). Test the presence byte of the data. Merging
  that test with the recycler's flag behind the size check sent every null at the end of the data to the cold call.
- Time a single value new and into a slot, present, null, random, and null until Tier1 and present after
  ([jit.md](jit.md#tests-that-must-fold)), over six to eight processes, with a type the change does not touch as the
  control: identical code moved by whole cycles between processes, so read the instruction count first.
- Write a nullable member with its presence byte at the body's constant offset and let only a present value move the
  cursor (`Writer.WriteCursorNullableRaw(ref cursor, at, in value)`, which every generated bounded body and the run
  loop's `NinoSlotItem` call): a null costs the byte and a branch. Evidence (.NET 11): an array of a class with eight
  `T?` 9,780 → 8,380 instructions and 1,275 → 1,025 cycles. A form without the branch (the value stored always, the
  cursor moved by its size or 0) is right only where presence does not predict. Cycles an object at 0, 10, 50, 90 and
  100 % present: with the branch 9.1, 9.5, 22.5, 16.9 and 18.8, without 14.2, 15.3, 17.9, 19.9 and 18.4 (1,000 objects,
  whose pattern the predictor learns); at 40,000 objects 11.9 against 21.3 at 10 %, 97.4 against 32.1 at 50 %, 62.5
  against 48.0 at 80 % (#587).
- Raw `T?` arrays written from about 800 bytes on take the time of a bare copy of the same bytes (800 bytes 41.6
  against 41.7, 1,600 bytes 81.3 against 81.0), with 22 % fewer instructions than main's loop at the same cycles: the
  only thing left to win there is runs of a few slots (256 bytes 14.8 against main's 17.2 and a copy's 14.5).
