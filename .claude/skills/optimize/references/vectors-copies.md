# Copies (.NET)

Part of the `optimize` skill ([vectors.md](vectors.md) holds the general loop rules): block copies of raw arrays,
lists, `Memory<T>`, `BitArray`, sequences and byte writers, and the masked copy of padded structs (`NinoMask`).

Platform scope: a bullet that names a GitHub runner run (or "runners") was measured on every runner CPU. The others
were timed on a local Apple M4 (Arm64, default JIT) or, where they say so, on an emulated x64 AVX2 guest; their x64
evidence is listings only (Crossgen2, cross-JIT), and the rules lists mark them "M4". Measure on native x64 before
carrying such a threshold or verdict there (`benchmark`).

Contents: [Rules](#rules), [Short copies](#short-copies), [Long copies and
writers](#long-copies-and-writers), [Sequences](#sequences), [Masked copy](#masked-copy).

## Rules

- Copy payloads of data-dependent size through `NinoUnsafe.Copy`, or `CopyToNew` into new storage, and leave the size
  bands, the vector width and runs that share bytes to it: no size, ISA or `Overlaps` test at a call site. The inline
  copy of a short list below is the one exception. Up to 64 bytes are two chunks of 32, 16, 8, 4 or 2 bytes that may
  overlap, 65 to 128 two 32-byte chunks from each end, more a counted loop of four vectors a round, then `cpblk`. Why
  not `cpblk` or the span move at once: on GitHub EPYC runners glibc's rep movsb took 2–30 times as long as the vector
  loop up to 16 KB. Keep the measured BCL moves for BCL types that hide their storage (`StringBuilder.CopyTo` before
  .NET 8, `BitArray.CopyTo` before .NET 10).
- Copy a raw list of up to 64 bytes inline whatever its size, and call for a longer one ("Short copies" below; M4).
- Keep the existing copies for raw arrays of zero to two elements and the raw list writer; where a caller-owned buffer
  overlaps the source only padded elements need the span copy (then ClearPadding), the plain copy takes such runs itself
  (M4).
- Choose long copies by vector width, size and destination. Measure across source and destination phases.
- Skip the copy of an empty growing writer; copy byte writer results up to 64 bytes inline (M4).
- Keep per-segment reservations and the per-segment Writer for `ReadOnlySequence` writes (M4).
- Run every loop that makes something of whole vectors in place through `NinoVectorPass` (`Internal/Simd`), with a step
  (`IVectorStep`: what a vector becomes) and a mode (stored, kept, gathered for a check), never through a loop of
  its own: the masked copy, the nullable slots' reads and writes, the checks of flags and values are policies of that
  one loop. It owns the short runs, the rounds of whole elements with every table in a register, the aligned side, the
  count that ends the loop and the last vector, which overlaps. A mask or slot kernel builds its tables
  (`NinoMaskPass`) and names a step.
- Without vectors the masked copy takes full words with the indexed loop and the predictable wrap branch, and paired
  loads for periods of two and three words (`NinoMask.CopyWords`); 8 to 16 bytes are two words that may overlap. Build
  mask tables by doubling with the modulo loop (M4 timings; x64 listings).

- On x64 copy a run element's raw body (presence byte, then 8 to 64 bytes, so the body lands at every alignment) as
  `NinoBlockAt`'s one block copy, never as 8-byte words. Why: a store takes a slot and an entry of the store queue
  whatever its width, so a 32-byte body and its presence byte are two stores that way and five in words. Evidence,
  `Box<long>[]` in words over `LongBox[]` in one 32-byte store, the same values at the same places by the same loop
  (runs 52456111229, 52902051269): 1.7 to 2.0 on EPYC 9V45, 1.5 on 9V74, 1.4 to 1.5 on 7763, 1.3 to 1.4 on Xeon 8573C
  and 6975P-C, and 1.0 on Neoverse-N2, where both take one copy. Try aligning the destination before another copy
  shape for LongBox on Zen 3.
  - When a form changes, time again what was chosen against it. The block of a closed generic sealed class kept a copy of
    its own in words (`NinoBlockAt<,>.Ordered`) for four weeks after its reason was gone: the words had been timed
    against 8 + 8 + 16 bytes (`Box<long>[]` 1.00-1.61 against 0.82 and 0.69; `LongBox[]` in words 1.32x faster on 7763
    and 1.47x on 8573C, 0.87x / 0.88x on 9V45 / 9V74; #504, runs 46815138228, 46821990908, 46851965107), and
    `c3e0623e4` made the shared copy one store without timing them again.

- Do not retry immediate-offset addressing in the five-vector round of the masked copy (`Round5`; `CopyPeriods` then) on
  Arm64 for the plain `T?` gap on Neoverse-N2: advancing the bases once per 80-byte period (44 -> 37 instructions) was
  5.7% faster on a local M4 but 1.02 on N2 (#505, run 46890469991), where RawNullables still write 2.51x MemoryPack's
  time while M4 is already ahead of it. The N2 gap is not instruction count; profile on an N2 runner first. A runtime
  word plan built from NinoMask's layout (a scalar `and` per 8-byte word, tiled 64 elements, a call per word) measured
  0.92 on N2 (run 47081600852); only scalar element-major passes that hard-coded the benchmark's 40-byte layout won
  (1.13-1.47, run 47065748728, rejected: kernels stay general). The next form to try is that pass emitted by the
  generator per raw struct with `T?` members, which knows the layout at compile time (#305).
- On Arm64 start the rounds of a masked copy at a vector that lies under no flag, wherever every round has one
  (`StepTraits.PlainFirst`, chosen by `PlainStarts` in `NinoMaskPass`): that vector takes no second load, no lookup and
  no product. Never judge this on a Mac. Evidence, 1,000 RawNullables (40 bytes with an `int` and two `long?`, one such
  vector in five): before #587 521 to 535 ns with such a start against 572 to 584 without (M4). The first rounds of
  #587 looked every vector up: 1.00 of the cycles on the M4, but 1.26 → 1.52 us on Neoverse-V3 in all six rounds (run
  52979455155). By the cost fit in [vectors.md](vectors.md#vector-loops) (Arm64 `tbl`) most of that is five products a
  round and one load, not the lookups.
  - Where each value's flag lies in the lane right before it, compare lanes (`FlagLanesBefore`: `cmtst`, `orr`, `and`)
    instead of looking the flags up: a Neoverse-V1 makes two operations of every `tbl`. A round of RawNullables has the
    operations of the loop before #587 again (9 loads, 5 stores, one `and` and four times those three), in 26
    instructions against 28. Cycles in llvm-mca's N2 / V1 / V3 models: before #587 9.0 / 4.5 / 4.5, its first rounds
    10.1 / 7.5 / 5.0, now 9.0 / 4.0 / 4.5. The M4 times them within 2 % of each other. Against the loop before #587
    Neoverse-N2 is level (1.20 us both), as are the EPYC 7763, 9V45 and 9V74 and the Xeon 6975P (run 53070754226, which
    drew V3 for its floor only: V3 is owed a runner A/B).
  - Spare both such vectors of a round of 32-byte elements (`StepTraits.PlainThird`): 18 instructions for 64 bytes
    instead of 22, 6.0 cycles instead of 8.0 in the N2 model and 3.0 instead of 4.0 in V3's, as before #587 (loops
    written by hand; no benchmark case has the layout).
  - What lost in the models: `tbx` into the row of kept bytes, which it overwrites, so that each round loads the rows
    again, and a `tbl` of two registers in place of the second load (6 to 8 register moves a round). Element-major
    loops, static scalar word copies and flags carried between vectors had given no repeatable win before (M4;
    Neoverse-N2 untimed).

## Short copies

- Call the common copy kernel directly after a raw array or list reader has established its layout and source
  bounds. The shared checked payload reader repeated the layout decision on those paths. The converted and
  checked reads still own their own validation before publishing the destination.
- Copy a raw list of up to 64 bytes inline whatever its size (`NinoUnsafe.CopyElements` with `preferShortCopy`, for
  `UnmanagedListFormatter.Read`), and call `CopyToNew` above that. Why: most lists inside objects are that short, and
  the call costs more than the copy. A test for exactly 32 and 64 bytes served those two sizes, which are the ones the
  benchmark reads, and left a call for every other. Evidence (#587, M4, .NET 11, main's cycles over ours, 32 objects
  with a list each read in place, a process per size):

  | Ints per list | Exactly 32 or 64 bytes | Memmove to 64 bytes (main) | 16 to 64 inline, Memmove below | Inline |
  |---|---|---|---|---|
  | 0 to 6 | 0.81 to 0.88 | 1.01 to 1.05 | 0.94 to 1.20 | 1.05 to 1.20 |
  | 8, 16 | 1.33, 1.26 | 1.03 | 1.20, 1.19 | 1.20, 1.19 |
  | 10 to 48 | 0.91 to 1.13 | 1.03 to 1.13 | 1.05 to 1.17 | 1.04 to 1.17 |
  | at random, 0 to 3 up to 0 to 64 | 0.86 to 1.04 | 0.96 to 1.04 | 0.98 to 1.09 | 1.03 to 1.10 |

  It is 40 x64 instructions more per list member, with no stack access and no call; x64 is listed, not timed. Inline
  only these sizes: with `Copy`'s vector loops inlined into every read as well, the runners read `LeavesInPlace` 26 %
  slower on x64 and 41 % on Arm64 (6af50fa, undone in e02d23c96). Go through `Copy`, never its parts (`CopyUpTo64`,
  `CopyTwo`): they load all before they store any, so storage that aliases the input stays right, but only `Copy`
  asks whether a 32-bit process may move 16 bytes unaligned (`UnalignedWide32`), and the wire does not align a list.
- Separate the fixed-class body copy from the raw-list copy when investigating CPU-specific changes.
  In 9V45 job 145960925660, FixedClass went from 5.51 to 5.35 ns, from 4.74 to 5.49 ns, and from 4.73
  to 5.35 ns across the three rounds. Its generated read copies a constant 40-byte body with `cpblk`;
  it reaches neither the raw-list width choice nor the UTF-8 or hash-entry decoders. Use same-CPU
  ISA comparisons before attributing this pattern to a vector-width policy.
- Copy 65 to 128 bytes as two 32-byte chunks from each end in the shared method (`NinoUnsafe.CopyFour`), on every CPU,
  all four loaded before any is stored. Six callers (raw array reads and fresh writes, one-byte lists, `Memory<byte>`,
  `BitArray`, long Latin-1 strings) used to choose two constant 64-byte `cpblk`s for themselves, on Arm64 only, each
  with its own size test: 12 to 45 % faster there than the loop, but in the shared method, the list writer or behind an
  overlap test that form had slowed 32, 64 or 1,024 bytes by 7 to 22 % (`894d6936`, `9ce599ed`, `7f4103cf`, `7939e974`,
  `85c0f052`). With one chunk type for all sizes and one counted loop the shared method has room for it: 9 x64
  instructions instead of 14 for these sizes, 12 instead of 15 a round of the loop, no stack access. Evidence (#587, M4,
  .NET 11, cycles against that form): copies of 65 to 128 bytes 0.81 to 0.96, up to 64 bytes 0.76 to 1.03, larger ones
  0.98 to 1.03; arrays and lists of 100 and 128 bytes written in 0.95 to 0.97, read into new ones in 1.00 to 1.01 and
  into existing ones in 0.89 to 1.04 of the cycles. x64 is listed, not timed.
- Write such a ladder with one chunk type and let its two halves overlap. `Vector256<byte>` is `ldp` and `stp` of two
  registers on Arm64 and two `movups` on x64 without AVX, never the stack; a struct of two `Vector256` went over the
  stack on Arm64. Form the second address of a pair as `(start + last) + width`, which Arm64 folds into `[x, #32]`:
  `start + (last + width)` took three `add`s a copy, `ref` locals two a round of the loop. Test `> 32` before `>= 16`:
  over sizes up to 64 bytes the other order took 1.01 of the former cycles instead of 0.88. Count the whole vectors
  before the last byte rather than compare offsets (#587).
- From 129 bytes on the time follows the bytes stored, not the instructions: two overlapping halves of 128 bytes took
  1.15 to 1.79 times the cycles of the loop (M4, about 17 bytes a cycle with unaligned stores) (#587).
- Leave runs that share bytes to the copy. It loads all of up to 128 bytes before it stores any, and sends longer runs
  that overlap to the span move after one test (six x64 instructions; 1.5 cycles for 200 bytes read into existing
  storage on the M4). Why: the loops store before they have loaded everything. Before #587 only 65 to 128 bytes on Arm64
  were safe, for callers that passed `mayOverlap`, and `Memory<byte>` or a reused `List<byte>` whose storage held the
  input read wrong values from 129 bytes on at nearly every distance
  (`BlockCopyTests.ReadsIntoStorageThatHoldsTheirInput`).
- Time a change of the shared copy four ways: over a mix of sizes, with `DOTNET_TieredPGO=0`, with each size alone in
  its process, and with constant sizes, whose branches fold (exactly 16 bytes keep a test for that,
  [jit-io.md](jit-io.md#ninoarraybufferwriter-and-short-copies)). The method behind it is laid out for the sizes its
  process saw first: 129 to 255 bytes took 1.20 times the former cycles in the mixed probe and 0.98 to 1.00 alone.
  Average raw reads and writes over the eight places in a cache line an array can start at: with one array per case
  equal code moved by 20 to 50 % between processes (#587).
- Put the test of a limit that arrives as a constant into the condition itself (`most > MaxVectorCopy && size >
  MaxVectorCopy`): the JIT does not see from `size <= 6143` that a loop for more than 32 KB is dead once sizes are
  `nuint` (`CopyToNew` on AVX-512 189 instructions instead of 141) (#587).
- Keep the existing allocating raw-array copy for zero to two elements. A fixed-size singleton copy improved that case
  but slowed empty byte arrays in the mixed-size replay. Extending the branch to zero through two fixed-size copies
  improved isolated short cases. It also made eight-element Int32 writes consistently slower in the randomized mixed
  replay, beyond two identical baseline controls. Isolating each length with longer warmup removed much of the general
  slowdown. Moving the short path out of line then slowed isolated Int32 singletons. Measure both mixed and isolated
  workloads and inspect Tier 0 and Tier 1 before interpreting a short-array result. The inline branch grew the byte
  formatter from 110 to 222 IL bytes, from 544 to 636 Arm64 FullOpts bytes and from 416 to 507 x64 composite bytes.
  The outlined entry and helper were 137 plus 86 IL bytes and 471 plus 71 x64 bytes. All 19 serialized outputs and
  allocation counts matched. First-use differences were comparable to the randomized baseline controls. Withdraw all
  three branches.
- Send a raw array written to a caller-owned buffer that overlaps it through scratch (`NinoExternal`), with no
  overlap-safe copy beside the shared one, though that takes overlapping runs without padding itself since #587: a
  disjoint one takes `CopyToWire` (e7f15a27,
  [jit-arrays.md](jit-arrays.md#writing-into-an-external-buffer-writer); the M4 result below is why
  `ExternalBufferTest` needs Arm64 runner lines). Measured on the span move that wrote both before: adding the fixed
  Arm64 head and tail behind an overlap test slowed 65–128-byte writes by 7–21%. Replacing the checked destination
  slice with a prefix check plus byref span construction also slowed 64–1,024 bytes. Skipping the Tier 0 ClearPadding
  call when the layout has no padding helped, as `CopyToWire` does. Outlining the remaining padded path slowed a single
  padded item by about 4%, so keep that path inline. Four default-JIT M4 pairs with mixed offsets showed a 3–7% drop
  at 64, 65 and 80 bytes and a 5% drop for 16 ints. A longer cache-boundary retest varied in both directions, including
  repeated-binary controls. Wire bytes matched at 0 B steady allocation. IL grew from 156 to 167 B, Arm64 Tier 0 grew
  from 696 to 732 B and stopped executing the 296 B padding helper on byte arrays, Arm64 FullOpts stayed at 240 B, and
  x64 cross-JIT MinOpts grew from 706 to 748 B. Both modern frameworks and both netstandard builds passed
  (`85c0f052`).
- Give the raw list writer no size test of its own. The Arm64 short copy chosen there improved byte lists of 65 to 128
  bytes and slowed the 32- and 64-byte controls by 16 to 22 % in every form tried (inline, the long path out of line,
  the allocating path alone), 16 Int32 items by 7 %. The shared copy brings the gain without the loss: 100 bytes from a
  `List<byte>` in 0.95 of the cycles, 25 ints from a `List<int>` in 0.96 (#587, M4).
- Refill a matching-length `BitArray` through its public byte span after validating the payload (cb6e950e). Setting
  its length to the same value clears the unused bits and invalidates existing enumerators. Refills, new arrays of more
  than 64 bytes (9eec0589: their zeroed storage cannot overlap the input, and the span move they took is Memmove, rep
  movsb on AMD runners) and writes after the 64-byte split all call `CopyOver64`; writes mask the final byte behind it.
  Do not put a range check of its own before that call: it slowed the 129-byte write (`054e6900`). The Arm64 choice in
  front of it is a forward to the same copy since #587 (100 bytes read in 1.01 and written in 1.03 of the cycles) and
  can go. `BitArrays` round-trips 200,005 bits through the vector loop.
- Store a struct of 17 to 32 bytes at a constant offset as two whole vectors on Arm64 (`NinoUnsafe.WriteIn`, a raw
  member inside a body), and look for such a store when an Arm64 write takes more cycles at the same instruction count.
  The JIT splits that copy where the *offset*, not the address, is a multiple of 16: 32 bytes at offset 59 become 8 +
  16 + 16 bytes that overlap, seven instructions. Alone that costs about a cycle, but with the writer's count stored
  and read back in the same call it costs 6 to 8, so time the whole call, not only its stores.
  `NinoNullableSerializeNullableFields` went from 75 to 67 instructions and the array of 100 such objects from 880 to
  787 cycles, 0.90 of main's (M4, #587); x64 keeps its code, since the test folds when the call is imported. Neoverse
  N2 and V3 are owed a runner A/B.

## Long copies and writers

- Time a bare copy of the same bytes into the same buffer before working on a case that is one block, and stop where
  the case is within a few percent of it: only the copy itself is left. Evidence (local M4, cycles, Tier1): `Meshes`
  writes in 36,520, 36,156 of them the bare copy (99 %), `SampleSets` 97 %, `SimpleStructs` 93 %. The AVX2 loop has
  nothing to lose either: with 12 instructions as with 15 its store port is full at 4.0 cycles per 128 bytes (OSACA,
  Haswell). What allocating and zeroing the destination costs is no part of the loop: 50-75 % of most reads of classes
  and strings, the same for every library.
- Load four vectors, then store four, in a round of the shared copy (`NinoUnsafe.CopyVectors`), and count what runs once
  around the loop: 512 bytes are three rounds. Why: #587 made copies of more than 128 bytes safe for runs that overlap,
  and the first form of that ran 7 to 13 instructions more a call on x64: `Guid[32]` and `decimal[32]` wrote in 1.02 to
  1.13 of the time there (0.2 to 1.3 ns), on N2 in 0.97, 16,000 bytes level everywhere (run 52664430690).
  - Keep the two forms by width, which only runners tell apart. 32-byte vectors share one index between both runs and
    end in up to three single vectors and the last one. 64-byte vectors, like Arm64's, step an address for each run and
    end in a pair and the last two. With addresses everywhere 512 bytes took 0.94 to 1.02 (`Guid[32]`) and 0.88 to 0.98
    (`decimal[32]`) of the time before #587 on every CPU, longer runs were level with AVX-512, but `bool[1000]` wrote
    in 15.8 → 17.9 ns on the EPYC 7763: one vector more than 1,000 bytes need (run 52863386257). With the index
    everywhere `Guid[32]` wrote in 10.4 → 11.2 ns and `decimal[32]` in 10.6 → 11.1 on the EPYC 9V74, level on the 9V45,
    the Xeon 6975P and Neoverse-V3 (run 52979455155). There the 9V74 took a median of 10.5 ns with addresses (both cases,
    12 rounds of one machine), 11.0 with the index (36 of three) and 10.3 before #587, and half of the 12 were faster
    than the fastest of the 36. The two forms together take the time before #587 (run 53070754226): `Guid[32]` 13.3 →
    13.5 ns on the 7763, 10.6 → 10.6 on the 9V74, 5.0 → 5.0 on the 9V45, 5.1 → 4.9 on the 6975P and 11.1 → 10.6 on
    Neoverse-N2, `decimal[32]` 0.95 to 1.02 of it and `bool[1000]` 0.99 to 1.03.
  - Keep the vectors of an Arm64 round 16 bytes apart, the first on a multiple of 16: two are then stored by one `stp`.
    What a `str` for each costs Neoverse-V3 is in [vectors-blocks.md](vectors-blocks.md), "Count three for each store
    instruction".
  - Do not look for the 9V74's loss in counts: with the index it ran the loop before #587, instruction for instruction,
    2 of its 9 stores across a line as there, 2 taken branches against 6, 57 instructions against 59. With addresses 3
    stores lie across a line. Instructions for 512 bytes before #587 / first form / index / addresses: AVX-512 59 / 72 /
    57 / 53, AVX2 87 / 94 / 89 / 80 (crossgen2).
  - What lost: two loads and two stores twice a round, six instructions fewer and 1.07 to 1.36 of the cycles (Rosetta);
    the first and last two vectors kept in registers and stored last (no better, seven registers); a local that only the
    aliasing path behind a call reads (four instructions in every AVX-512 copy); on Arm64 eight orders of the loads and
    stores around the loop, 1.01 to 1.08 of the cycles of a `Guid[32]` write, and a round of two pairs, 0.985 at 16,000
    bytes and nothing at 512 (M4).
- Leave the destination of raw wire copies on Arm64 where the length header put it. Aligning it from 512 bytes to 64
  KiB (first vector as it lies, then both cursors moved to the next 16-byte destination boundary) won on Apple M4 at
  payload phase 4 with tiering off: 1,000 ints 62 to 49 ns, longs 114 to 98, Guids 247 to 207. Under default tiering
  ints were on par, and on Neoverse-N2 `SerializeInts10000` lost 17% (runner A/B 49472782373: base/head 0.83; x64 on
  par). This is the same split as the aligned nullable-slot prologue, which also lost on N2. Apple tolerates the extra
  loop control; N2 does not. The x64 raw copy already aligns the destination to 32 or 64 bytes. On the M4 this is the
  whole gap of writing 1,000 `NinoNullable<T>` behind MemoryPack's `SafeNullable<T>` (one copy of 8,000 to 32,000
  bytes, seven element types, equal instruction counts): 1.37 to 1.48 times its cycles, but 0.93 to 1.11 with aligned
  stores and 0.95 to 1.04 with `Memmove` from 1 KB on. A 16-byte boundary still leaves every second `stp` of 32 bytes
  across a cache line. Aligned to 64 bytes, as `Memmove` does, `SerializeMeshes` wrote in 34,225 cycles against 35,868
  with 16 bytes and 36,395 with none, but copies of 129 to 1,000 bytes took 1.06 to 1.33 times the 16-byte form's, and
  loads aligned to 32 or 64 bytes gained nothing (#587). The masked copy splits the same way and keeps its aligned
  loads until an N2 runner says otherwise: with aligned stores `PaddedRaws1000` wrote in 663 cycles against 890 on the
  M4 and `RawNullables` in 1,712 against 2,176, but `PaddedRaws32` in 42 against 37.
- Align one side of a pass over whole vectors once it is a round and 1,024 bytes long on Arm64, 256 on x64
  (`NinoVectorPass.Aligned`): on x64 the stores, on Arm64 the array's side, which is the loads of a write and the
  stores of a checking read. Why: an array of 8-byte elements starts at 0 or 8 modulo 16, so half of the vectors of
  the unaligned side cross a cache line. Evidence (#587, M4, .NET 11, cycles of a checking read into storage in use,
  loads → stores aligned): 150 `long?` 1,050 → 792, `decimal?` 1,825 → 1,275, `Guid?` 1,311 → 927; 512 bytes instead of
  1,024 gained nothing clear, and which side is aligned changed no nullable write. Aligned stores also took 18 to 25 %
  from writes of padded structs there; the N2 results above keep them out until an N2 runner times them.

- Leave a case that is one copy alone, and prove such a limit by timing the case and a bare copy of the same bytes
  between the same arrays in turns in one process. Evidence (M4, .NET 11): writing 40,000 and 80,000 bytes
  (`SerializeInts10000`, `SerializeDoubles10000`) runs 18 to 47 instructions more than `Memmove` alone in the same
  cycles, reading them no more than 40; reading 32 or 1,000 padded structs costs an uninitialized array and its copy
  (32: 346 instructions and 85 cycles against 353 and 90). The place of the arrays moves these cases by 10 to 20 %
  from process to process, more than is left to win.

- Use 64-byte vectors through 32 KiB and 32-byte vectors through 1 MiB for existing storage.
  Use Memmove for fresh uninitialized arrays from the allocation threshold. Check the old vendor-specific
  results on runners. At 160,000 bytes the 32-byte loop beat Memmove on Xeon 8370C (3.18 vs 3.51 µs)
  and lost on EPYC 9V45 (1.81 vs 1.67 µs). On fresh uninitialized arrays the loop took 0.93–0.95 times
  Memmove on EPYC 9V45 and 9V74. The old Linux Ice Lake gate used Memmove for 2,112 bytes to 32 KiB.
  glibc runs it as one rep movsb from an aligned destination (FSRM), while the loop's loads split two lines unless
  source and destination sit alike in a line. Xeon 8370C (run 41188054612, n=12): 1,000 `KeyValuePair<int, int>`
  serialize 151 -> 128 ns (median 0.846; head 60 or 128 ns by process, base 106, 151 or 181), a `Queue<int>` of 1,000
  94 -> 74 (0.783; head 43 or 74, base 61 or 94), TupleList (not a copy) 1.015; the floor line drew no 8370C.
  Confirmed with a floor (run 41203402942, n=24, base rounds against each other as the floor): `KeyValuePair<int,
  int>` 0.844 (head 128 ns in 22 of 24 rounds; base 105, 151 or 182; floor median 1.006), `Queue<int>` 0.690 (head 74
  or 43, base 93-109 or 58; floor 0.999). Not on other CPUs: AMD's rep movsb lost to the loop 2-30 times up to 16 KB,
  and other C runtimes' memmove was not measured.
- Test for 4K aliasing only from 1 KB on (`NinoUnsafe.MinAliasing`), on every CPU. #597 took out the vendor check that
  had kept the test to AMD, and reads of 32 values (some 256 to 512 bytes) fell to 0.93 to 0.95 on three Xeons (runs
  51621729218, 51661330168, 51669500182). With the minimum they are back: medians of `T?` and `NinoNullable<T>` reads
  0.98 to 1.01 on Xeon 6975P and a second Xeon, 1.06 and 1.07 on EPYC 9V74, 1.00 on Neoverse-N2, runs of 1,000 level
  (51680843550). The gain below was measured at 8,000 bytes only: measure a test at the sizes that pay for it too.
- Copy downward for 64-byte vectors when the destination lies fewer than 2,048 bytes past the source modulo 4 KB
  (`NinoUnsafe.Aliases`, `CopyVectorsDown`, 64-byte vectors up to 32 KB): copying forward, each load then matches the
  low 12 bits of a store still pending and waits for it (4K aliasing), and where a serializer's buffer falls against the
  array it writes changes from build to build and process to process. CopyGapProbe, run 43823366011, 8,000 bytes: on
  the EPYC 9V45 forward 46-52 ns at distances of 132 to 1,028 bytes against 32-38 elsewhere, downward 32-36 at every
  distance but 4,036 (40 against 33); on the 9V74 downward 70-79 everywhere, forward 76-81. This was the 9V45's
  NinoNullable `Memory<int>` and `Vec3` writes moving by 17-31 % between builds (run 43790865491, 43803558705).
  Source alignment was not it (AlignedCopyProbe, run 43817418473: `NinoUnsafe.Copy` 33-36 ns for 8 KB at every source
  shift, faster than aligned loads, 32-byte loops and Memmove). An earlier downward copy for the 7763 and 9V74
  (df177383, never landed) used a 1 KB window and 32-byte vectors too.
  Allocations in a class initializer move it too: `NinoNullables<T>`'s piece tables, built for every `T?` though only
  strides from 17 bytes use them, made `int?` runs 0.93x against main on the EPYC 7763 with identical machine code
  (run 43887807866, floor 1.00x); built only where `Pieces` holds, 1.00x (run 43894580385). So allocate a kernel's
  tables only for the types that take it, and read a regression with unchanged listings on AMD as a buffer that moved
  before suspecting the code.
- Skip the copy when a growing byte writer is empty, otherwise copy its bounded written span
  (`NinoArrayBufferWriter.Grow`). The local Arm64 probe lowered growth latency with the same allocations, at the cost
  of a larger native helper.
- Copy byte writer results up to 64 bytes with the existing inline copy on 64-bit targets (88315b4c). Keep larger
  copies on `CopyToNew`; an extra out-of-line allocation-and-copy helper lost on the larger local cases. The
  short-string caller listing stayed identical while the copy helper grew.

## Sequences

- Keep per-segment reservations for general fixed-stride ReadOnlySequence writes. One counted reservation followed by
  bounded segment writes saved about 10% on the 2- and 4-segment Int32 probes but slowed a 16-segment small input.
  Outlining and forcing FullOpts made the 2- and 4-segment probes much faster against Tier 0 but almost doubled the
  16-segment case: the original reached PGO Tier 1 (1,544 bytes), while the outlined loop could not. After restoring
  normal tiering, the 4-segment 32-element probe improved by 4–6%, but 2 segments, 16 segments and the cases
  straddling a 64 KiB input/output footprint were flat or noisy. The final trial moved from 118 IL bytes to 137 plus
  121; Arm64 FullOpts from 2,432 to 1,304 plus 1,108 bytes; emulated x64 FullOpts from 2,855 to 1,397 plus 1,041
  bytes. All eight wire comparisons matched at zero steady allocation. Do not trade the mature PGO loop for this
  general reservation split.
- Keep the per-segment Writer local for variable-width value formatters as well. Inlining their element loops into the
  sequence writer helped tiny Int32 nullable segments, but the all-length version slowed 4,096 items in eight segments
  by about 43%. Sharing the element loop also moved the string control. Limiting the byref loop to up to four items
  and selecting it in an outlined method recovered the long cases, and four pairs improved 2 and 16 short segments by
  medians of 11% and 27%. Four eight-item segments still varied, with a 33% slower median and wide same-binary
  controls. On that path instrumented Arm64 Tier 0 grew from 392 to 664 bytes. For 16 segments, Tier 1 moved from
  1,512 to 1,000 plus 1,132 bytes; the emulated x64 FullOpts path grew from 5,852 to 2,919 plus 5,576, excluding the
  unchanged per-segment callee. Shared IL grew from 118 to 160 plus 122 bytes. All 11 wire comparisons matched at 0 B.
  Keep this experiment out of the general path until it avoids perturbing the fallback.

## Masked copy

- Copy whole words in the final partial period of the scalar mask loop, leaving fewer than eight bytes for its byte
  tail. For a padded 12-byte element with SIMD disabled, longer alternating batches improved the 3-element case by
  11–23% and the 17-element case by 11–12%. The byte-identical controls varied by at most 9% for those cases. Two
  elements and SIMD timings had no repeatable gain. `NinoMask.Copy` grew from 259 to 318 IL bytes and by 56 bytes in
  the Arm64 scalar Tier 1 and x64 cross-JIT listings. Dirty-padding wire checks matched at offsets 0, 1 and 7, and
  targeted tests passed (`51e30efb`).
- Share the full-word scalar loop across complete and partial periods. Advancing and wrapping the mask word index
  reduced `Copy` from 318 to 226 IL bytes and by 88 bytes in the Arm64 scalar Tier 1 and x64 cross-JIT listings. For
  12-byte elements with SIMD disabled, both runs straddling 64 KiB of input, output and mask improved by 8–13%, with
  A/A within 5%. Short and SIMD timings varied. Dirty-padding bytes matched at offsets 0, 1 and 7, and targeted and
  scalar tests passed (`a7927d44`).
- Keep the predictable scalar mask wrap branch. Expressing the wrap as a ternary still emitted a branch and did not
  improve timing. A sign-mask expression removed the branch and cut the scalar body from 344 to 336 Arm64 Tier 1 bytes
  and from 284 to 280 in the x64 cross listing, but serialized 2,665 and 2,821 padded 12-byte elements in about three
  times the baseline time with SIMD disabled. Its loop carried an extra arithmetic dependency into the next mask load.
  Four A/A rounds stayed within 6% for those cases. Wire and dirty-padding checks matched, and targeted tests passed.
  Keep both as probes.
- Check both address updates and the loop counter before replacing the scalar mask index with two byref cursors. Arm64
  used post-index loads and stores, but `Copy` grew from 226 to 250 IL bytes and 344 to 348 Arm64 Tier 1 bytes.
  Counting the remaining bytes simplified the tail and used 245 IL bytes, 356 Arm64 bytes and 280 x64 cross-JIT bytes
  versus 284 at baseline. Neither variant improved short or 64 KiB boundary workloads repeatably, and the countdown
  was slower in all four default-SIMD 17-element rounds. Keep the indexed loop. Wire and dirty-padding checks and
  targeted tests passed.
- Unroll the three-word scalar mask period and load all three words before storing. Arm64 paired the first two loads
  and stores as `ldp` and `stp`, using eight fewer bytes than the interleaved variant. Compared with the shared loop,
  IL grew from 226 to 383 bytes, Arm64 scalar Tier 1 from 344 to 432, and the x64 cross listing from 284 to 380. With
  SIMD disabled, the 2,665- and 2,821-element 12-byte probes took 38–56% less time and the 1,420-element 24-byte probe
  44–55% less in four rounds. Default SIMD timings varied. Dirty-padding checks matched, and both targeted suites,
  scalar tests and netstandard builds passed (`7a3cf2c6`).
  These unrolls (and the two- and one-word ones below) run only where no vector mask does: .NET 8+ without SIMD and
  the netstandard builds without accelerated `Vector<byte>` or a registered kernel for the run (IL2CPP, Unity's Mono,
  Mono); keep them as that platform's fast path, never merged into the shared word loop, until a Mono or
  IL2CPP measurement says otherwise (every number here is .NET 10 with SIMD disabled; `NinoMask.Copy` says so).
- Keep indexed addressing for the three-word period. Bumping both byrefs preserved `ldp` and `stp` but left two
  address increments, grew IL from 383 to 399 bytes and Arm64 scalar Tier 1 from 432 to 440, and left the x64 cross
  listing at 380. Moving the paired operations last did not fold the increments and made the 2,821-item scalar case
  63–140% slower across four rounds. The ordinary cursor variant had no repeatable large-input gain. Keep both patches
  as probes. Wire and dirty-padding checks matched, and targeted and scalar tests and netstandard builds passed.
- Keep the three-word path inside `Copy` for now. Outlining only that loop increased the default Arm64 Tier 1 entry
  from 748 to 764 bytes and slowed the 17-element SIMD case by 13–23% in four rounds. Outlining the entire scalar path
  reduced the default entry to 564 bytes, but the scalar entry plus helper grew from 432 to 492 bytes and the x64
  cross listing from 380 to 424 bytes. The apparent 2,665-element SIMD gain did not repeat with an identical-binary
  control. Keep both patches as probes. Wire and dirty-padding checks matched, and the scalar outline passed targeted
  tests.
- Use the same paired shape for the two-word period. With SIMD disabled, the padded 16-byte probe took 23–29% less
  time at 17 elements and 37–67% less across the two sizes straddling 64 KiB. Default-SIMD and existing three-word
  timings varied on replay. `Copy` grew from 383 to 500 IL bytes, 432 to 492 Arm64 scalar Tier 1 bytes, and 380 to 444
  in the x64 cross listing. Dirty-padding bytes matched, and targeted and scalar tests and both netstandard builds
  passed (`f3d6bd81`).
- Reuse the paired loop for one-word periods by applying its mask to both words. A separate one-word loop saved 16–26%
  on the large scalar probes but added another body. Reusing the pair saved 39–48% across the same two sizes and
  11–18% at 17 elements, with no repeatable slowdown on the 16-byte or SIMD probes. `Copy` grew from 500 to 508 IL
  bytes, from 500 to 516 Arm64 scalar Tier 1 bytes and from 444 to 460 in the x64 cross listing. Dirty-padding checks
  and targeted tests passed (`4c8a1e11`).
- Copy a masked run of up to 64 bytes by its ends where the mask is in hand, before any call of the pass
  (`NinoMask.CopyMasked`): two words to 16 bytes, two vectors of 16 bytes to 32, two pairs of them to 64 (`CopyPairs`),
  every load before the first store. Why: a copy this short waits for the chain of loads in front of it, and the
  virtual call, its least length, the pass's own tables and its round were about twelve of them. Test the row alone, not
  the pass as well. Keep 16-byte vectors on x64 too: with one of 32 bytes at each end the method ends in `vzeroupper`,
  which its runs of 8 to 32 bytes then pay for. Write each `And(Load, Load)` as one expression: loads put in an order by
  hand kept x64 from folding the mask into `vpand`, and Arm64 pairs them without that. Evidence (M4, .NET 11, the least
  of four heap places, before #587 → through the pass → now): 3 structs of a `short` and a `long` 13.8 → 17.2 → 13.0
  cycles and 115 → 119 → 95 instructions, 4 of them 14.1 → 17.1 → 12.9 and 111 → 119 → 95. `AoiUpdate`, whose lists
  hold 1 to 5 such structs, took 1.03 of the time before #587 on Neoverse-V3 through the pass (run 53070754226); owed a
  runner A/B on V3 and on x64, where four stores of 16 bytes took the place of two of 32.
- Handle one to two native vectors in the masked copy with the head and, when distinct, the tail. The tail starts
  within the first mask period, so it can load the mask at that offset directly. On M4, four default-JIT pairs and a
  repeated series with an identical-binary control improved the 16- and 24-byte writes of padded 8-byte items by about
  3–5% by median. The 128-item and near-64 KiB input/output controls varied. The generic method grew from 687 to 758
  IL bytes, 424 to 456 Arm64 FullOpts bytes, and 292 to 324 emulated x64 AVX2 bytes. Dirty-padding output matched in
  39 M4 cases and five emulated x64 cases, with zero steady-state allocation. The 512-bit specialization passed 57
  software checks for dirty padding and destination bounds. Native AVX-512 throughput was unmeasured.
- Select fixed 512-, 256-, and 128-bit adapters for the managed masked copy in that order. Keep the existing 512-bit CPU
  policy. Repeat the mask over a round of the widest eligible adapter; a run shorter than that round reads the same
  table from its start, at the widest width it fills, one of up to 64 bytes by 16-byte vectors (above). The netstandard
  path keeps its existing native hook and numeric-vector adapter. The shared copy loop passed 12,042 forced-width,
  stride and offset cases. All 48 public wire outputs matched with zero steady allocation. An apparent two-element
  slowdown did not reproduce with isolated longer warmup and identical-binary controls. Arm64 throughput and first use
  were broadly flat. Copy grew from 508 to 559 IL bytes while its Arm64 listing fell from 460 to 412 bytes. The loop
  stayed at 761 IL and 456 Arm64 bytes. The x64 audit emitted 325/318/366-byte kernels at the corresponding
  128/256/512-bit ceilings. Native x64 throughput remains unmeasured.
- Copy a masked run in rounds of whole elements, every mask of a round in a register and one compare a round
  (`NinoRoundPass`; `NinoMask.CopyRounds` when it was timed), the last vector ending where the run does. A round is the
  elements' period in vectors, repeated to at least four of them, so its vectors have the same masks each time: up to
  seven stay in registers (`Round3` to `Round7`), a longer round loads each where it is used (`NinoPairPass`), and what
  the rounds leave is one more round or its last two vectors (a straight end for more than two lost:
  [vectors-checks.md](vectors-checks.md)). Count the bytes left, never compare with the address
  behind the run (`audit-core`): the subtraction costs one x64 instruction a round (`PaddingCleared`, `Round4`: 13
  instead of 12) and no time that could be measured (`PaddedRaws100000` 1.00 of the cycles). Why rounds: the loop
  before loaded a mask, wrapped its offset and tested its index for every vector, ten x64 instructions each; five
  vectors now take 14, without a stack access or a call. Evidence (M4, .NET 11, the copy alone, that loop → this one,
  median cycles; x64 listed for SSSE3, AVX2 and AVX-512, not timed):

  | Elements | Instructions | 8 pairs of buffers in turn | 512 pairs |
  |---|---|---|---|
  | 8 bytes, 32 / 1,000 | 161 → 127 / 2,097 → 1,579 | 24 → 24 / 607 → 596 | 29 → 31 / 696 → 679 |
  | 12 bytes, 32 / 1,000 | 333 → 150 / 8,077 → 2,086 | 42 → 25 / 1,046 → 810 | 46 → 38 / 1,175 → 917 |
  | 16 bytes, 32 / 1,000 | 225 → 175 / 4,097 → 3,079 | 38 → 38 / 1,011 → 1,035 | 47 → 44 / 1,142 → 1,118 |
  | 24 bytes, 32 / 1,000 | 589 → 214 / 16,078 → 4,087 | 68 → 45 / 2,049 → 1,463 | 77 → 63 / 2,410 → 1,632 |
  | 40 bytes, 32 / 1,000 | 909 → 324 / 26,079 → 7,585 | 102 → 76 / 3,094 → 2,253 | 124 → 101 / 4,173 → 2,645 |
  | 72 bytes, 32 / 1,000 | 1,549 → 1,122 / 46,080 → 32,584 | 188 → 144 / 5,300 → 4,637 | 206 → 186 / 6,437 → 5,795 |

  `PaddedRaws100000` (1.6 MB) takes 25 % fewer instructions in the same cycles, those of a bare copy of its bytes:
  memory bounds it. The old loop's bounds could not be tuned one by one: an exclusive bound, a skipped tail and a
  dropped phase check each won at one size (4 to 33 %) and lost at another (7 to 68 %).
- Time the masked copy in several processes, over changing buffers and with the run lengths drawn at random too. Why:
  100 elements of 8 bytes took 48 to 52 cycles in five processes, as the old loop, and 59 and 68 in two others (about one
  mispredicted loop exit per copy); two elements of 72 to 120 bytes take 18 to 27 cycles in one process and 35 to 45 in
  the next at the same instructions (the old loop 23 to 30 in each). Leave a round of eight or more vectors in its loop
  of pairs. Lost on the M4: pairs with an overlapping end, or four vectors a time (1.25 to 1.8 times the cycles at 1,000
  elements); the start and the end of a run in fours (1.1 to 1.2 times); one round copied as a part round (two or three
  elements at random 0.8 of the old loop's speed against 1.0 to 1.1). The first vector stored behind the rounds instead
  of before them took 0.83 to 1.08 of the cycles, within 3 % in 29 of 36 cases: not worth a second order.
- Build repeated mask tables by doubling a filled prefix. The last copy can be partial, and each earlier copy
  preserves the mask phase. Four M4 default-JIT pairs reduced warmed `NinoMask.Create` medians by 36–51% for 8-, 12-
  and 24-byte masks, with equal allocations. The one-byte repeat and first public write varied within their
  identical-binary controls. `Repeat` grew from 57 to 104 IL bytes, 244 to 396 Arm64 FullOpts bytes, and 129 to 200
  emulated x64 bytes. Checks matched all 1,536 repeated tables across 8-, 16-, 32- and 64-byte widths and all 21
  padded wire outputs at offsets zero, one and seven.
- Keep the temporary byte table for scalar words for now. Filling the final `ulong[]` through its byte view saved
  32–48 B for 8–24-byte masks and 544 B for a 65-byte mask, but four longer M4 pairs without intrinsics slowed 12-byte
  construction by 23–27%. Inlining the shared span filler did not remove that regression. Replacing the span copies
  with disjoint block copies made the 8-, 12- and 24-byte scalar cases slower in all four pairs despite faster SIMD
  construction in several cases. The first public write saved 48 B and had mixed timing. The span and block variants
  used 340 and 347 IL bytes versus 340, and the constructor and emitted helpers went from 1,276 to 948 and 832 Arm64
  bytes and from 820 to 651 and 613 emulated x64 bytes. All 192 mask sizes and 21 wire outputs matched. The candidates
  were withdrawn.
- Keep the modulo loop for the table period. A lowest-set-bit formula and a doubling loop both sped up repeated
  12-byte masks but slowed the 65-byte mask at a 64-byte width by 5–25% across four M4 pairs per variant. Keeping the
  additions and replacing modulo with a bit test still slowed that case by 13–16%, versus 1–6% for the
  identical-binary control. IL was 104 bytes at baseline and 110, 104 and 106 in the trials. Arm64 FullOpts fell from
  396 to 344, 356 and 352 bytes, and emulated x64 went from 200 to 201, 193 and 192. Allocations, 4,096 repeated
  tables and 21 padded wire outputs matched. First-write timings varied. The candidates were withdrawn.
