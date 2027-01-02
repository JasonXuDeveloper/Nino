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

- On Arm64 copy 65-128 bytes as a fixed head and tail of two constant 64-byte `CopyBlockUnaligned` calls
  (`NinoUnsafe.CopyArm64Short`), tested with the one predicate `NinoUnsafe.IsArm64Short(size)` (its range constants
  are the only place the band is written) at the specific caller (raw array reads and fresh writes, one-byte lists,
  byte `Memory<T>`, `BitArray`), never in a shared dispatcher (M4 only). The reads started at
  81 bytes until the review round that unified the six call sites (each had its own range and gate); 65-80-byte
  reads on Arm64 are unmeasured since.
- Copy payloads of data-dependent size through `NinoUnsafe.Copy`, `CopyOver64`, `CopyToNew`. On GitHub EPYC runners glibc's rep movsb took 2–30 times as long as the vector
  loop up to 16 KB. Test `Overlaps` first where source and destination could overlap and use the BCL move for
  that case. Keep the measured BCL moves for BCL types that hide their storage (`StringBuilder.CopyTo` before .NET 8,
  `BitArray.CopyTo` before .NET 10).
- Copy a raw array or list of up to 64 bytes inline whatever its size, and call for a longer one; compute its bytes in
  the width of an address, never from the storage that is filled ("Short copies" below; M4).
- Keep the existing copies for raw arrays of zero to two elements, the overlap-safe span copy where a caller-owned
  buffer overlaps the source (skip ClearPadding without padding) and the raw list writer (M4).
- Choose long copies by vector width, size and destination. Measure across source and destination phases.
- Skip the copy of an empty growing writer; copy byte writer results up to 64 bytes inline (M4).
- Keep per-segment reservations and the per-segment Writer for `ReadOnlySequence` writes (M4).
- In the masked copy: full words in the scalar tail with the indexed loop and the predictable wrap branch; paired
  loads for one-, two- and three-word periods; 512/256/128-bit adapters; head and tail for one to two vectors; above
  that rounds of whole elements with every mask in a register and an overlapping last round; mask tables built by
  doubling with the modulo loop (M4 timings; x64 listings).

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

- Do not retry immediate-offset addressing in `NinoMask.CopyPeriods`' five-vector period on Arm64 for the plain `T?`
  gap on Neoverse-N2: advancing the bases once per 80-byte period (44 -> 37 instructions) was 5.7% faster on a
  local M4 but 1.02 on N2 (#505, run 46890469991), where RawNullables still write 2.51x MemoryPack's time while M4
  is already ahead of it. The N2 gap is not instruction count; profile on an N2 runner first. A runtime word plan built from
  NinoMask's layout (a scalar `and` per 8-byte word, tiled 64 elements, a call per word) measured 0.92 on N2 (run
  47081600852); only scalar element-major passes that hard-coded the benchmark's 40-byte layout won (1.13-1.47, run
  47065748728, rejected: kernels stay general). The next form to try is that pass emitted by the generator per raw
  struct with `T?` members, which knows the layout at compile time (#305).
- Start a long Arm64 nullable mask period at a row with no value lanes when one exists. Write that row
  with its ordinary byte mask and specialize the period so it skips the second source load and presence
  test on every repetition. Correct the phase through the leading rows before writing whole periods.
  RawNullables has an ordinary int and two 64-bit nullable members. Nino writes the canonical 40-byte
  record and LuminPack writes a 22-byte fixed record. Four isolated Arm64 rounds measured 521–535 ns
  against 572–584 ns for the same 1,000 Nino records. Element-major loops, static scalar word copies,
  and carrying flags between vectors failed to give a repeatable win. The five-vector Tier 1 loop went
  from five presence tests to four. The Neoverse-N2 gain is unmeasured.

## Short copies

- Call the common copy kernel directly after a raw array or list reader has established its layout and source
  bounds. The shared checked payload reader repeated the layout decision on those paths. The converted and
  checked reads still own their own validation before publishing the destination.
- Copy a raw array or list of up to 64 bytes inline whatever its size (`NinoUnsafe.CopyElements`), and call `CopyToNew`
  above that. Why: most arrays and lists inside objects are that short, and the call costs more than the copy. A test
  for exactly 32 and 64 bytes served those two sizes, which are the ones the benchmark reads, and left a call for every
  other. Evidence for lists (#587, M4, .NET 11, main's cycles over ours, 32 objects with a list each read in place, a
  process per size):

  | Ints per list | Exactly 32 or 64 bytes | Memmove to 64 bytes (main) | 16 to 64 inline, Memmove below | Inline |
  |---|---|---|---|---|
  | 0 to 6 | 0.81 to 0.88 | 1.01 to 1.05 | 0.94 to 1.20 | 1.05 to 1.20 |
  | 8, 16 | 1.33, 1.26 | 1.03 | 1.20, 1.19 | 1.20, 1.19 |
  | 10 to 48 | 0.91 to 1.13 | 1.03 to 1.13 | 1.05 to 1.17 | 1.04 to 1.17 |
  | at random, 0 to 3 up to 0 to 64 | 0.86 to 1.04 | 0.96 to 1.04 | 0.98 to 1.09 | 1.03 to 1.10 |

  Arrays were called until they took the same copy: 32 new objects with 1 to 16 arrays of four ints each then took 7 to
  16 % fewer cycles, `Events` and `JaggedInts` 6 %, `MixedArray32` 2 %, and arrays of 100 ints stayed level. It is
  40 x64 instructions more per list member and about 60 per array on both architectures (200 to 290 bytes), with no
  call; x64 is listed, not timed. Inline only these sizes: with `Copy`'s vector loops inlined into every read as well,
  the runners read `LeavesInPlace` 26 % slower on x64 and 41 % on Arm64 (6af50fa, undone in e02d23c96). Go through
  `Copy`, never its parts (`Copy16To32`, `Copy33To64`): they load all before they store any, so storage that aliases
  the input stays right, but only `Copy` asks whether a 32-bit process may move 16 bytes unaligned
  (`UnalignedWide32`), and the wire does not align an array.
- Step past a counted copy by its bytes in the width of an address (`NinoRuns.CopyPrecheckedRaw`,
  `Reader.Skip(nuint)`). Why: the next count is read where these bytes end, so a row of short arrays read into
  existing ones runs as long as the chain from count to count. A size that is an `int` on the way puts two 32-bit
  moves on that chain, which Apple cores do not take for free, and on x64 a load of the size from the stack. Evidence
  (M4, .NET 11, cycles for 32 objects with eight arrays of ints each; llvm-mca for two arrays as compiled: M4 42, 28,
  22; Neoverse-N2 18, 14, 14; three x64 models about 19, 14, 14, the calls left out):

  | Read | Copy called | Inline, `int` | Inline, address width | Inline, size from the array's own length |
  |---|---|---|---|---|
  | in place, 4 ints | 1,699 | 2,078 | 1,151 | 1,151 |
  | in place, 5 to 8 in turn | 2,158 | 2,213 | 1,707 | 1,169 |
  | new, 4 ints | 4,947 | 4,180 | 4,173 | 4,175 |
  | new, 5 to 8 in turn | 5,151 | 4,450 | 4,435 | 6,531 |

  The last column breaks the chain and lost: the length comes back out of the header the allocation has just stored, so
  the next position waits for the allocation. With one length for every array the loss did not show, so time such a
  form with lengths that change. Inline copies of one array an object gained with the `int` too (268 to 204), which hid
  the chain: time a row of them as well.
- Separate the fixed-class body copy from the raw-list copy when investigating CPU-specific changes.
  In 9V45 job 145960925660, FixedClass went from 5.51 to 5.35 ns, from 4.74 to 5.49 ns, and from 4.73
  to 5.35 ns across the three rounds. Its generated read copies a constant 40-byte body with `cpblk`;
  it reaches neither the raw-list width choice nor the UTF-8 or hash-entry decoders. Use same-CPU
  ISA comparisons before attributing this pattern to a vector-width policy.
- Keep the 81–128-byte Arm64 shortcut at the checked raw array reader. An inline branch and a separate helper in the
  shared copy dispatcher both slowed the 1 KiB direct control. Extracting the existing loop's vector group still
  affected that control, even after moving the branch. Leave the shared loop intact and express the short head and
  tail as two constant 64-byte `CopyBlockUnaligned` calls. The Arm64 JIT emitted paired 128-bit loads and stores in 64
  B. Four M4 rounds reduced reuse time by 39–45% and fresh reads by 27–41% at the covered sizes. Both offsets,
  surrounding sizes, wire bytes, sentinels and allocations were checked. Array deserialize IL grew from 102 to 133 B
  and its Arm64 caller from 564 to 608 B. The x64 cross caller stayed 195 B and shared copy listings stayed 580/1,096
  B on Arm64/x64. Both .NET suites, the no-intrinsics case and the netstandard builds passed (`894d6936`).
- Reuse the same short kernel for one-byte raw lists. Keep the array helper and guard unchanged. Loading both blocks
  before the stores or sharing an inline guard changed the array control. For a list with overlapping backing storage,
  use span copy in the outlined list entry. The final M4 byte-list probe improved reuse by 24–32% and fresh reads by
  12–18%, with matched bytes and allocations at offsets zero and one. Int32 timing varied even in A/A and its Arm64
  caller kept 564 B. List deserialize IL moved from 162 to 205 B. The byte-list caller moved from 948 to 992 B on
  Arm64 and stayed 205 B on x64 cross-JIT MinOpts. The list helper was 92 Arm64 bytes. Boundary, overlapping-buffer
  and no-intrinsics cases passed (`9ce599ed`).
- Select the short Arm64 copy inside the existing raw span branch for byte-sized `Memory<T>`. Checking it in the
  formatter duplicated raw dispatch and moved even the `int` control. The final M4 default-JIT probe reduced 81–128
  byte reuse medians by 23–27% across the tested sizes and buffer offsets. A separate per-size A/B with repeated
  same-binary controls put the 129-byte overhead below 5%; near a 64 KiB input-plus-output footprint, the controls
  were noisy. Reuse allocated 0 B, fresh allocations and wire hashes matched, and an overlapping slice kept the next
  field readable. The formatter and shared span reader moved from 119/255 to 120/296 IL bytes. Arm64 FullOpts moved
  from 1,296 to 1,340 bytes for `byte` and stayed at 1,256 bytes for `int`. x64 cross-JIT printed MinOpts, where the
  byte formatter moved from 475 to 480 bytes and emitted no short-copy call. Keep that listing separate from x64
  throughput (`7f4103cf`).
- Use the fixed Arm64 head and tail for fresh one-byte raw array writes at 65–128 bytes. The new output is distinct
  and the four-byte header deliberately offsets the destination. Starting at 81 bytes left an 80-byte slowdown.
  Putting the range check in the shared length-prefixed method also slowed the 64-byte Int32 control. Dispatch in the
  explicit allocating array formatter instead. Four M4 default-JIT A/B rounds with repeated-binary controls lowered
  65, 80, 96 and 128 byte medians by 28–37%; the 32, 64 and 1,024 byte controls and both sides of the 64 KiB
  input-plus-output footprint showed no meaningful regression. Byte output and allocation matched. Formatter IL grew
  from 46 to 110 B; Arm64 FullOpts went from 532 to 588 B and uses the existing 64 B helper. The public caller stayed
  at 660 B on Arm64, and x64 cross-JIT caller/formatter stayed at 501/419 B. The boundary wire checks and both
  frameworks passed (`7939e974`).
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
  overlap-safe copy beside the shared one: a disjoint one takes `CopyToWire` (e7f15a27,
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
- Keep the current raw list writer dispatch. Reusing the overlap-aware Arm64 short copy improved 65–128-byte byte-list
  writes, but the first inline dispatch slowed the 32- and 64-byte controls by about 22%. Moving the long path out of
  line, reserving once, and sharing the existing small-copy split still slowed 32 bytes. The last writer variant also
  slowed 16 Int32 items by about 7%. Trying only the allocating sized path improved 80–128 bytes by about 12–14%, but
  the 32- and 64-byte controls slowed by 19% and 16%. Sized writer IL grew from 55 to 128 bytes, Arm64 FullOpts
  SerializeSized from 764 to 812, and emulated x64 from 592 to 590. Output and allocation matched in all probes. Do
  not move the short array copy into the list writer without a dispatch that preserves the small-list controls.
- Refill a matching-length `BitArray` through its public byte span after validating the payload (cb6e950e). Setting
  its length to the same value clears the unused bits and invalidates existing enumerators. A single copy body for
  fresh and reused instances avoided duplicating the Arm64 copy code.
  - Reuse the fixed Arm64 head and tail for a disjoint 65–128-byte refill, behind the existing overlap check. Four
    default-JIT M4 pairs gave 15–26% lower medians at the tested sizes and offsets. The fresh and 64 KiB controls had
    no stable change. Fresh allocation matched and reuse allocated 0 B. All ten wire comparisons matched; the
    overlapping-buffer tests covered both endpoints. ReadBits grew from 189 to 234 IL bytes and 616 to 660 Arm64
    FullOpts bytes. Linux x64 offline ReadyToRun stayed at 440 B; it was not timed (`6defca8c`).
  - Fill a new BitArray of more than 64 bytes with the same copy (9eec0589): its zeroed storage cannot overlap the
    input, and the span move it took is Memmove (rep movsb on AMD runners). Not timed yet; `BitArrays` round-trips
    200,005 bits through the vector loop.
  - Use the same kernel on writes after the 64-byte split, and mask the final byte as before. Adding a separate
    unsigned range check before the shared copy slowed the 129-byte control. Dispatching larger Arm64 writes directly
    to CopyOver64 removed the repeatable regression. Four M4 pairs gave 21–37% lower medians for 65–128 bytes with
    mixed offsets and tail masks; the 96-byte follow-up also improved in all four pairs. Small and cache-boundary
    controls varied. All 12 wire cases matched with 0 B allocation. Serialize grew from 161 to 210 IL bytes and 828 to
    872 Arm64 FullOpts bytes; its caller stayed 196 B and offline x64 stayed 694 B. Dirty-tail and unaligned writer
    tests passed (`054e6900`).
  - Share the ReadyToRun-friendly Arm64 gate between the two BitArray copy paths. The getter adds 15 IL bytes and each
    caller saves 7. Arm64 FullOpts retained 872/660 bytes and offline x64 retained 694/440 bytes. Four M4 pairs showed
    no slowdown in the 96- and 129-byte writes, with zero allocation and identical wire bytes. Applying the gate to
    string and raw-array callers preserved sampled FullOpts sizes but moved default-JIT controls: 23-character Latin-1
    reuse slowed until both string call sites were restored, and fresh 96-byte array writes slowed by about 5%. Leave
    those gates local (`78f93168`).
- Look for a struct of 17 to 32 bytes stored at a constant offset (`NinoUnsafe.WriteIn`, a raw member inside a body)
  when an Arm64 write takes more cycles at the same instruction count. The JIT splits that copy where the *offset*, not
  the address, is a multiple of 16: 32 bytes at offset 59 become 8 + 16 + 16 bytes that overlap, seven instructions.
  Alone that costs about a cycle. With the writer's count stored and read back in the same call it costs 6 to 8, so
  time the whole call, not only its stores. Two whole `Vector128` loads and stores took
  `NinoNullableSerializeNullableFields` from 76 to 68 instructions and from 27.1 to 18.8 cycles on the M4 (0.78 to 1.13
  of main), the array of 100 objects to 1.12, with the same x64 code in every caller. Not in the tree: Neoverse N2 and
  V3 have not timed it.

## Long copies and writers

- Time a bare copy of the same bytes into the same buffer before working on a case that is one block, and stop where
  the case is within a few percent of it: only the copy itself is left. Evidence (local M4, cycles, Tier1): `Meshes`
  writes in 36,520, 36,156 of them the bare copy (99 %), `SampleSets` 97 %, `SimpleStructs` 93 %. The AVX2 loop has
  nothing to lose either: with 12 instructions as with 15 its store port is full at 4.0 cycles per 128 bytes (OSACA,
  Haswell). What allocating and zeroing the destination costs is no part of the loop: 50-75 % of most reads of classes
  and strings, the same for every library.
- Leave the destination of raw wire copies on Arm64 where the length header put it. Aligning it from
  512 bytes to 64 KiB (first vector as it lies, then both cursors moved to the next 16-byte destination
  boundary) won on Apple M4 at payload phase 4 with tiering off: 1,000 ints 62 to 49 ns, longs 114 to 98,
  Guids 247 to 207. Under default tiering ints were on par, and on Neoverse-N2 `SerializeInts10000` lost 17%
  (runner A/B 49472782373: base/head 0.83; x64 on par). This is the same split as the aligned nullable-slot
  prologue, which also lost on N2. Apple tolerates the extra loop control; N2 does not. The x64 raw copy already
  aligns the destination to 32 or 64 bytes. On the M4 this is the whole gap of writing 1,000 `NinoNullable<T>`
  behind MemoryPack's `SafeNullable<T>` (one copy of 8,000 to 32,000 bytes, seven element types, equal instruction
  counts): 1.37 to 1.48 times its cycles, but 0.93 to 1.11 with aligned stores and 0.95 to 1.04 with `Memmove` from
  1 KB on. The masked copy splits the same way and keeps its aligned loads until an N2 runner says otherwise: with
  aligned stores `PaddedRaws1000` wrote in 663 cycles against 890 on the M4 and `RawNullables` in 1,712 against
  2,176, but `PaddedRaws32` in 42 against 37.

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
- Give every kernel that loads one range and stores another the same two protections against 4K aliasing: load all of a
  round before the first store, and on x64 take the rounds from the end where `NinoUnsafe.Aliases` holds
  (`NinoMask.CopyRounds`). Why: #597 protected the plain copy alone. The masked copy stored each vector before it loaded
  the next, so with the destination less than a vector past the source modulo 4 KB each load waited for the store before
  it and the copy became one chain. The array and the buffer keep their distance for the life of a process, so a case
  takes one of two times by the process: read such a case as addresses first, and look through the logs of earlier runs
  for other CPUs. Evidence: `Inventory` written (1,000 structs of 7 bytes in 8) took 83 or 215 to 228 ns on EPYC 9V74,
  84 to 90 or 189 to 250 on 7763, 38 to 43 or 60 to 87 on 9V45 and 111 to 117 or 241 on Xeon 8370C (rounds of several
  A/B runs, both sides). Grouped loads alone do not do on the 7763 and 9V74: df177383 measured 96 to 332 ns forward at
  4 to 516 bytes. The fix itself has not run on those CPUs yet: `MaskedCopyGapProbe` and the case decide. Under Rosetta
  the new loop took .70 to .92 of the time for structs of 8 to 24 bytes at every distance (`vpand` still takes its
  vector from memory; local).
  - Do not turn the copy round on Arm64. On an M4 from the end, structs of 8 to 24 bytes took 1.05 to 1.1 of the time at
    1 KB, and 1,000 of 72 bytes, whose masks are loaded per vector, 2,100 to 3,000 ns against 1,010, also once the odd
    vector had left the loop of pairs. Forward with the loads grouped is level with pairs (local, three rounds).
  - Open: the plain copy asks `Aliases` for 64-byte vectors only, so a CPU with AVX2 alone copies forward at every
    distance.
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
- Handle one to two native vectors in the masked copy with the head and, when distinct, the tail. The tail starts
  within the first mask period, so it can load the mask at that offset directly. On M4, four default-JIT pairs and a
  repeated series with an identical-binary control improved the 16- and 24-byte writes of padded 8-byte items by about
  3–5% by median. The 128-item and near-64 KiB input/output controls varied. The generic method grew from 687 to 758
  IL bytes, 424 to 456 Arm64 FullOpts bytes, and 292 to 324 emulated x64 AVX2 bytes. Dirty-padding output matched in
  39 M4 cases and five emulated x64 cases, with zero steady-state allocation. The 512-bit specialization passed 57
  software checks for dirty padding and destination bounds. Native AVX-512 throughput was unmeasured.
- Select fixed 512-, 256-, and 128-bit adapters for the managed masked copy in that order. Keep the existing 512-bit
  CPU policy. Repeat the mask over a round of the widest eligible adapter; a run shorter than that round reads the same
  table from its start, at the widest width it fills. The netstandard path keeps its existing native hook and
  numeric-vector adapter. The shared copy loop passed 12,042 forced-width, stride and offset cases. All 48 public wire
  outputs matched with zero steady allocation. An apparent two-element slowdown did not reproduce with isolated longer
  warmup and identical-binary controls. Arm64 throughput and first use were broadly flat. Copy grew from 508 to 559 IL
  bytes while its Arm64 listing fell from 460 to 412 bytes. The loop stayed at 761 IL and 456 Arm64 bytes. The x64 audit
  emitted 325/318/366-byte kernels at the corresponding 128/256/512-bit ceilings. Native x64 throughput remains
  unmeasured.
- Copy a masked run in rounds of whole elements, every mask of a round in a register and one pointer compare a round
  (`NinoMask.CopyRounds`), the last round ending where the run does. A round is the elements' period in vectors,
  repeated to at least four of them, so its vectors have the same masks each time: four to seven stay in registers
  (`Round4` to `Round7`), a longer round loads each where it is used, and a run shorter than a round goes in pairs
  (`CopyPartRound`). Why: the loop before loaded a mask, wrapped its offset and tested its index for every vector, ten
  x64 instructions each; five vectors now take 14, without a stack access or a call. Evidence (M4, .NET 11, the copy
  alone, that loop → this one, median cycles; x64 listed for SSSE3, AVX2 and AVX-512, not timed):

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
