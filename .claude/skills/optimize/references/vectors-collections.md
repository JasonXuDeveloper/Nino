# Sorted lists, pairs and priority queues (.NET)

Part of the `optimize` skill ([vectors.md](vectors.md) holds the general loop rules): the vector loops of
`SortedList<TKey, TValue>` (ordered-key validation, `NinoSimd.KeyOrder.cs`, the split into keys and values), the pair
interleave (`NinoSimd.MovePairs`, `NinoSimd.Pairs.cs`) and `PriorityQueue` heap checks.

Platform scope: a bullet that names a GitHub runner run (or "runners") was measured on every runner CPU. The others
were timed on a local Apple M4 (Arm64, default JIT) or, where they say so, on an emulated x64 AVX2 guest; their x64
evidence is listings only (Crossgen2, cross-JIT), and the rules lists mark them "M4". Measure on native x64 before
carrying such a threshold or verdict there (`benchmark`).

Contents: [Rules](#rules), [Ordered keys](#ordered-keys), [Pair interleave](#pair-interleave), [Priority
queues](#priority-queues).

## Rules

- Validate packed `SortedList<int, int>` keys with two batched Arm64 vectors per reduction; keep the 128-bit dispatch
  on x64 and the indexed Arm64 reuse loop; measure reuse separately from fresh reads (M4 and AVX2 guest; native
  AVX-512 unmeasured).
- Split checked ordered raw input straight into the two arrays (AVX2/AVX-512 for wide batches; Arm64 fuses the order
  check and unzip when both arrays fit); keep the two-pass check when they grow, zeroed arrays, and the paired loads
  on Apple Arm64 (M4 and AVX2 guest).
- Move pairs of every size through one loop of groups, the group a static policy; choose the width once before the loop,
  end with one more group that overlaps, keep one offset (M4 and AVX2 guest; #587's x64 groups listings only).
- Move pairs of two sizes one by one, except where a group of three vectors holds them: Arm64's three-register table,
  AVX-512's permutes of two vectors (runners for the first; listings only for AVX-512).
- Validate four priority-queue children against their parent per vector compare and store the groups straight into the
  backing array; keep the 128-bit check on x64 (M4 and AVX2 guest).

## Ordered keys

- Batch two native Arm64 vectors before reducing ordered-key comparisons (`c377dd97`). The packed `SortedList<int,
  int>` validator still unzips keys and carries the last key across groups, but tests one combined result per eight
  keys. Keep the four-key and scalar tails. Use `NinoSimd.HasArm64` for the outer loop so the x64 ReadyToRun listing
  does not retain the Arm64 batch. The validation method went from 150 to 188 IL bytes and from 172 to 268 Arm64
  FullOpts bytes; the x64 AVX2 cross listing went from 372 to 375 bytes and retained its four-key loop. Four
  default-JIT local rounds improved the isolated long-input validation at offsets 0, 1 and 7, with 0 B allocated.
  Fresh reads through a generated interceptor improved in some long cases and varied in others; allocations and all 24
  wire outputs matched. The source plus destination payloads near 64 KiB were included, without hardware cache-miss
  measurements. Duplicate keys at the batch boundary still take the existing fallback; the targeted .NET 8 and 10
  suites passed, including .NET 10 with intrinsics disabled. Do not replace the Arm64 unzip with two overlapping
  vector loads and an even-lane mask: that processes only two keys per vector and extracts the mask with shifts and a
  horizontal add. A vector-only reduction recovered part of the loss but was still slower on long input. Keep the
  256/512-bit versions as x64 candidates: crossgen emitted `vpcmpgtd` plus `vmovmskps` or `kmovw`, respectively. The
  94/103-byte loop listings are instruction evidence only; measure actual x64 throughput and alignment before changing
  dispatch.
- Keep the 128-bit dispatch after testing the two wider validators through the actual `SortedList<int, int>` entry.
  Unzipping keys and carrying the previous group was 9–11% slower at 4,080 pairs and offset seven in four AVX2 guest
  kernel rounds. Comparing two overlapping packed blocks and reducing only the key lanes was 8–37% slower. Reuse and
  fresh reads did not establish an end-to-end gain. Both retained zero steady kernel allocation and matched wire
  output. Guard-page tests covered duplicate keys at every position, with AVX2 and with the SSSE3 fallback. The second
  candidate's exact 512-bit generic loop also passed the software guard-page tests. Offline v3 listings were 115 B for
  the original vector method and 136/140 B for the candidate wide entries. The v4 candidates were 327/382 B, including
  both width branches, and emitted ZMM compares. Arm64 retained 116 B for the dispatch and 260 B for its Tier 1 vector
  loop. Native AVX-512 throughput remains unmeasured.
- Measure reuse separately from fresh reads. The Arm64 reuse kernel already validates and splits in one pass. Batching
  two of its groups grew the instantiated method from 232 to 392 bytes. Advancing the three byrefs kept it at 232
  bytes and produced a paired load, but slowed the 4,100-pair, offset-1 reuse case in all four local rounds. Both
  variants regressed at that size and offset, allocated 0 B per reuse read, and matched the baseline's 24 serialized
  outputs. Keep the indexed loop. For the separate x64 fused-split probe, reuse the unpacked keys to build their
  predecessors: use a two-source dword permute at 512 bits, a lane permute and byte align at 256 bits, or byte align
  at 128 bits. With the linux-x64 runtime pack as references, Crossgen2 emitted 150/125/101-byte methods for the three
  supported widths. An Arm64 CoreLib reference can emit calls to unsupported-intrinsic stubs instead. Run the fused
  probe natively before selecting dispatch thresholds.
- Split a checked, ordered raw `SortedList<int, int>` input directly into its two arrays on .NET 8+ (since #350 the
  layers of the one SortedList read, `BclDictionaries.SplitInPlace`: every pair whose memory is its wire form
  (`NinoGather.InPlace`) and needs no check splits straight out of the data, the vector deinterleave, Arm64's fused split and order check and the `int` order check over it; the
  arrays are grown before the fused split, which no longer falls back to the gather when they are short). For full wide
  read batches, use AVX2 lane shuffles plus 64-bit reordering or AVX-512 two-source dword permutes. Keep the exact ISA
  test in the existing out-of-line entry so Arm64 Tier 0 drops it. Let the wide helper call that entry for the
  remainder, which is below the wide threshold. Returning the processed count to the narrow entry grew its x64 listing
  to 205 B. Keeping the remainder in the wide helper brought it to 123 B against the 110 B baseline, with Arm64 Tier 0
  and Tier 1 unchanged at 488 and 120 B. The AVX2 guest matched wire bytes, including unaligned inputs and sentinels,
  and the offset-zero 4,095-pair guest control improved in all four rounds. Native x64 throughput and native AVX-512
  execution remain unmeasured. Local M4 fallback timings varied without a repeatable regression (`a07cde43`).
- Keep the order check before publishing the arrays and use the same wire block for out-of-order insertion. Fuse the
  order check and unzip on Arm64 when both arrays already fit. Write only into an empty list and publish the size
  after every key is validated. A rejected block goes through the same comparer fallback, including the indexer
  overwrite before a duplicate is reported. At offsets zero and one, four M4 A/B pairs cut 32-pair reuse latency by
  about a third and 257-, 4,095- and 4,097-pair latency by about half at zero allocation. Fresh growth retained the
  separate order check and allocations. The fused OSR loop was 240 B versus 200 plus 136 B for the two original loops.
  The caller grew from 154 to 204 IL bytes and the x64 v3 cross listing moved from 402 to 401 B. Wire, scalar fallback
  and all 582 generated files matched (`86e4efb7`).
- Share the Arm64 unzip across signed and unsigned integer lanes of 8, 16, 32 and 64 bits. Use the underlying integral
  order for enum keys with the default comparer. Keep the lane constants inside the loop and optimize from the first
  call. The first generic OSR version spilled the predecessor vector. With `AggressiveOptimization`, the sampled Arm64
  loops were 224–236 B and the x64 v3 fallback remained 401 B (`6f64a961`, `bae2d41b`).
- Extract the last lane with `GetElement` in an x64 fused check and split. Taking a byref to the predecessor for the
  scalar tail spilled the vector in every AVX2 iteration. Explicit lane extraction kept it in registers and reduced
  the generic loop from 210 to 206 IL bytes and from 221 to 204 AVX2 FullOpts bytes. Inline the ISA dispatch so the
  Arm64 caller still calls the existing loop directly. The fused candidate was withdrawn after the emulated AVX2 probe
  against `915a8c54` won at 32 pairs with offset zero in all four comparisons but lost at 4,080 pairs with offset
  seven in all four even after removing the spill. The ordered, shuffled, duplicate and truncated probes matched with
  AVX2, SSSE3 and SIMD disabled. Wire and generated source matched and steady reuse allocated 0 B. The AVX-512
  dispatcher was inspected offline only. Repeat the offset sweep on native x64 before changing the two-pass path.
- Keep custom unmanaged keys in their typed comparer. A four-byte `ReverseIndex` sorted in reverse integer order with
  the default comparer and matched the baseline bytes in 1,376 round trips. Split the staged array after typed
  validation, since comparison can run user code and the input is no longer the snapshot. Reuse the unzip of `MovePairs`
  when the shared block plan proves identity layout for two four-byte fields. An unrestricted dispatch slowed the
  4,097-pair aligned probe. Limit it to 64–2,048 pairs, where the wire, pool bucket and exact-size destination are at
  most 48 KiB plus the header. The 64-, 65- and 2,048-pair reuse probes improved in all four M4 rounds at both offsets
  with no steady allocation and identical bytes. The caller grew from 189 to 260 IL bytes and from 456 to 488 Arm64
  Tier 1 bytes. x64 cross-JIT grew from 549 to 649 B (`2d173116`).
- Keep the two-pass check when the arrays need to grow. A speculative fused growth candidate cut ordered M4 reads by
  26–51% at the same allocations and preserved wire bytes and capacity. Checking the two edges avoided extra
  allocations for descending inputs and a swap at the end, but a middle swap still cost about 2.1 KB at 257 pairs or
  32.8 KB at 4,097 pairs and slowed in all four rounds. Untrusted mode retained its original allocations. The
  candidate was withdrawn.
- Put the layout and comparer checks in an out-of-line helper so short reads keep the original rented-pair method's
  IL. The local Arm64 2,047- and 8,193-pair reuse probes cut elapsed time by roughly 35–45%.
- Validate four signed keys at a time for 32 or more pairs. Share the even-lane extraction with deinterleave, align
  the previous last key with the next three, and check the scalar tail. Keep the scalar check inlined for short inputs
  and unsupported instruction sets. Vectorizing every eligible read made the 17-pair unordered case slower. With the
  gate, that case stayed within control variation and the 3,967-, 4,223- and 8,193-pair reuse probes took less time
  across all four local rounds at zero allocation. Check duplicate keys at vector boundaries and in the tail. The
  16-pair probe occasionally stayed slow during short warmup. With a longer warmup, timings varied within the controls
  with SIMD on and off. The generated source and wire samples matched.
- Measure allocation thresholds separately before using uninitialized arrays for this split. The two-array growth
  candidate passed the order and byte checks, but 1,536 pairs crossed the 6 KiB per-array threshold and took over five
  times as long as the paired baseline in all four local rounds. Allocation size stayed at 12,400 bytes per read. The
  cross listing showed calls to the uninitialized allocation worker instead of the usual new-array helper. Larger
  samples varied. Compare a zeroed control with the same publication order and call shape. The zeroed control removed
  the threshold slowdown. At 24,576 and 32,768 pairs, the uninitialized worker also lost in all four paired local
  rounds, with unchanged output bytes and allocation size. Keep zeroed arrays for this path.
- Keep the paired vector loads and unzips for the split on Apple Arm64. The gated and compact `.NET 10` `ld2` probes
  both took longer at 4,223 pairs in four isolated local rounds. The existing Tier 1 loop already uses `ldp`, `uzp1`
  and `uzp2`. The compact replacement grew the entry from 120 to 152 Arm64 bytes and from 169 to 288 IL bytes. Compare
  the kernel alone as well as the public path, whose order check and allocation can hide the split cost.

## Pair interleave

- Zip raw `SortedList<int, int>` key and value vectors straight into the counted reservation (since #350 a layer of the
  one SortedList write, `BclDictionaries.Zip` under `NinoGather.Write`, whose in-place fill hands it the writer's
  buffer where the pairs' memory is their wire form; other pairs zip into chunks for the run loops). The one-source
  permute kernel cannot take the two arrays directly. The local Arm64 2,047- and 8,193-pair probes cut elapsed time by
  56–70%; a loop of its own instead of one inside the writer cut seven-pair write time by about 30%. On netstandard,
  register the same four-byte lane operation through `NinoKernels.Interleave32`. Gate on raw layout and no padding, call
  once for full vectors, and leave the remaining pairs to the scalar loop. Check unaligned output and the untouched
  bytes beyond the vector prefix in the Burst kernel tests.
- Move pairs of every size, both ways, through one loop (`NinoSimd.MoveGroups`) whose group is a static policy
  (`IPairGroup`: how many pairs, how to pack and to split them): `PairZip` for keys and values of one size at any vector
  width, `PairTable` for Arm64's three registers, `PairLines` for three 64-byte vectors. The zip itself is an operation
  of the vector policies
  (`INinoVectors.Zip`, `Unzip`), and one builder (`PairMap`) makes every byte map. It took the place of six width
  structs, a wide and a narrow loop each way and a shuffle walk (#587, 320 lines fewer) in the same or fewer
  instructions a round: AVX2 packs of 8-byte sides 14 to 12, splits of 4-byte ones 14 to 12, AVX-512 13 to 11 for both,
  Arm64 11 to 10 and, for sides of 1:2, 19 to 16. On the M4 32 pairs took 0.97 of the cycles for sides of 4 bytes and
  0.59 to 0.79 for 4+8, 8+4 and 16+8; 1,000 pairs 0.95 to 1.07 (2+4 up to 1.12 in a process whose profile came from runs
  of one group: the loop is then cold and the JIT leaves the tables' loads in it). Splits of 1, 2 and 8 bytes a side and
  packs of 1 byte had no vectors on x64 before; they are not timed there yet. An earlier step of the same kind (static
  lane policies in place of a width switch in the shared loop) had cut its IL from 440 to 193 bytes and 8,193 short
  pairs by about 80%.
- Count a group's place once, in bytes of the smaller side, and pass `ref Unsafe.Add(ref keys, at * key)` straight as
  arguments, every vector of the group computed before the first store. With the refs in locals and a store after each
  vector the M4's JIT emitted `add`, `str` and `str` and reloaded a pack's tables every round (14 instructions a round,
  1.14 to 1.26 of the cycles at 3 to 100 pairs); now 10 with one `stp` (#587). Leave the loop to tiered compilation:
  skipping Tier 0 recovered short 32-bit throughput but slowed the 2,047-pair control by 4–9%.
- Choose the width once, before the loop, and give each width an instantiation of its own. AVX2 dispatch and cursor
  updates inside the narrow method grew its x64 listing from 109 to 216 B. Require two full vectors before the 32- and
  64-byte groups. On AVX2, unpack per lane then merge the 128-bit lanes. With AVX-512, use two-source permutations and
  the shared 512-bit CPU policy; bytes need VBMI. The x64 guest verified AVX2 and its fallback, including unaligned
  writes, for the form before #587, whose zips and unzips are the same instructions. The guest lacks AVX-512 and no
  native x64 throughput was measured. Four M4 A/B pairs gave mixed results with zero allocations and identical output
  around 64 KiB (`3c871bab`).
- Keep the pairs and the Burst bridge in `NinoSimd.Pairs.cs` and the order checks in `NinoSimd.KeyOrder.cs`. Pin both
  buffers to control their actual addresses around 64 KiB. Uncontrolled timings showed large outliers, while the
  fixed-alignment A/B medians stayed within 4% (`c0025a12`). A sorted list's write moves 4 to 10 % between builds whose
  pair code is the same (`SerializeSortedListIntLong`, #587): list the kernel before believing it.
- Move pairs of two sizes one by one, four a step so that the JIT emits copies at fixed offsets, unless Arm64's
  three-register table holds a group (one side twice the other; 1, 2, 4 or 8 bytes the smaller) or, from 4 bytes the
  smaller, AVX-512's permutes do (`PairLines`): 16 pairs of 4 and 8 bytes are 3 loads, 4 `vpermt2d` and 3 stores there,
  one by one 32 loads and 32 stores, 16 cycles at two stores a cycle. #587's loop of four wrote `SortedList<long, int>`
  in 1.12 of the time on the Xeon 6975P for the same loads and stores (run 52664430690); the groups write it in 0.40 on
  the 6973P, 0.41 on the EPYC 9V74 and 0.67 on the 8370C, and read it in 0.73, 0.67 and 0.81 (run 52863386257; level on
  the 7763, which has no AVX-512). A shuffle for any two
  sizes loses nearly everywhere. A/B 48868841939: mixed 4+8 and 8+4 writes with it were 0.39–0.48x on x64 and 2.47–2.49x
  with the table on Neoverse-N2, and a 2+8 write 0.72x there, whose group needs five output vectors. A/B 48924007546:
  the two mixed-width reads lost on AMD, where the plan loads source windows and masks per output lane, runs `pshufb`
  per part and ORs the parts. #587 took it out on Arm64 too. On the M4 the loop of four then ran splits of 100 and 1,000
  pairs in 0.34 to 0.54 of the shuffle's cycles (1+4 and 4+1 in 0.85 to 0.92), packs in 0.90 to 1.02 (8 pairs up to
  1.15, 1.7 cycles a call), 12+12 in 0.28 to 0.47 and 16+16 in 0.15 to 0.26. Only pairs of one odd size lost, 3+3 (1.17
  packed, 1.76 split at 1,000 pairs) and 5+5 (1.14 split), which no primitive has. Keep the separate key-order
  validation. Dump `ReadSortedList`, `SplitInPlace`, `Split.Add` and `MovePairs` to see the direct and gathered paths.
- Keep the three-register table for the packs of Arm64's 1:2 pairs. The first and the last vector of a group need only
  two registers, but with the smaller side between the halves of the larger, .NET 11's JIT pairs the two loads of the
  larger side and moves seven registers a round to line them up again: 0.97 to 1.14 of the cycles at 8 to 100 pairs. For
  splits the two-register lookups need no moves and took the same time on the M4 (#587); Neoverse-N2 is not measured.
- End every width with one more whole group that ends with the last pair and overlaps what is written. #587 made this
  the rule for 16-, 32- and 64-byte groups in place of one or two narrower zips behind the wide loop. For 128-bit
  vectors the final mixed-offset M4 probe improved 15 short, 7 int and 3 long pairs by median 16%, 7% and 5% against a
  scalar rest (`281f03fd`), and for AVX2 a vector rest 17 and 21 int pairs by 4% and 8% in the guest (`85789f51`). A
  helper shared by the loop and its end must be `AggressiveInlining`: a plain one left a Tier 0 call per vector and
  slowed larger cases by 9–24%.
- Do not unroll the zip loop. Two 128-bit groups a round slowed seven- and 33-pair offset-one writes in all four M4
  pairs. A single offset instead of three cursors improved 33 pairs at both offsets and 3,967 pairs at offset one across
  all four pairs. The latter took 17–29% less time, while same-binary repeats varied from 7% faster to 5% slower.
  Seven-pair and above-64-KiB timings were mixed. Bytes matched and steady allocation was zero (`0b90f504`).

## Contiguous block expansion

- For 32-byte values whose wire layout is a contiguous prefix and needs no validation, load and mask two
  values per AVX2 iteration. Leave one or two values for the bounded overlapping tail. A remaining value
  covers both overreads even for a 17-byte prefix, and the mask clears memory padding. On AVX-512 VBMI the solver
  (`NinoLanes.Wide`, #587) loads one window for a vector whose live bytes it holds, and then takes a single-source byte
  shuffle (two 29-byte prefixes in the zero-phase read), and two windows where the output crosses a source boundary.
  Extending the short Arm64 prefix loop to long prefixes gave no repeatable gain. Check x64 throughput on a native
  runner.

## Priority queues

- Validate four priority-queue children against their shared parent in one signed vector compare. Reuse the odd-lane
  unzip for interleaved raw pairs and keep the scalar tail for incomplete groups. The local 8,193-pair heap adoption
  probe cut read time by 54–58%, with unchanged bytes and allocation. Store each validated vector group directly into
  the empty backing array, publishing its size only after every group and the scalar tail pass. The enqueue fallback
  overwrites unpublished raw slots. Keep a single bulk copy without SIMD; scalar per-pair stores regressed. Fusing the
  vector stores saved another 24–25% on the local 8,193-pair probe. Advance the source, destination and parent
  priority cursors by their strides across vector groups. This removed indexed address arithmetic and saved a further
  22–24% in the same local large-heap probe.
- Measure the short-call cost before widening the fused `PriorityQueue<int, int>` heap check. Eight children occupy 64
  bytes. AVX2 compares two vectors and AVX-512 compares one, masking out the even element lanes. Keep the 128-bit and
  scalar tails. Advancing the three byrefs and using `AggressiveOptimization` removed index scaling and three calls
  per group from the default AVX2 listing. Its FullOpts helper went from 138 to 107 B, while the caller grew from 341
  to 475 B against baseline `1ee1b127`. Arm64 stayed at 572 B. In the offline 512-bit probe, selecting between two
  broadcasts avoided the stack spill from composing two 256-bit halves (153 to 126 B). Both production candidates were
  withdrawn. The offset-zero 33-node read lost in all four emulated AVX2 comparisons for each variant, and the
  4,080/4,100-node cases straddling 64 KiB were mixed. Wire, generated files, rejected heap order and truncation
  matched. Steady reuse allocated 0 B. The 512-bit probe passed in software and needs native throughput evidence.
- Go through the storage a collection wraps before its interface: a `Collection<T>` is written and read through
  the `List<T>` it holds (`CollectionViews.Collection`, one field; a new one is made around the list read), for
  every element type. Reading its items runs none of a subclass's code, so writes take any subclass; reads take the
  type itself only, since a subclass may override `InsertItem` (`ObservableCollection` raises its events there).
  Local, 1,000 elements: `Collection<int?>` write 919 -> 144 ns, read into an existing one 4,539 -> 136;
  `Collection<int>` write 95 -> 46, a new one read 3,934 -> 523 (962da24b).
- Read a new `ConcurrentStack` (.NET 8+), `ConcurrentQueue` and `ConcurrentBag` (.NET 10+) into storage of their own
  (`BclCollections.TryCreate`, [nodes.md](nodes.md)); the constructor over the run read for it is what is left where the
  startup check does not know the layout. Write them from there too: a queue's enumerator into a rented array took 4,200
  ns for 1,000 `int?` against 3,760 element by element (`ToArray` 5,000; `CopyTo` does not say how many it copied; not
  sizing by `Count` 4,500), since the queue's own snapshot is the cost; from the snapshot's segments 100 take 282 cycles
  and 1,180 before.
- Measure `ConcurrentStack<T>` writes of strings and of structs with references on native x64 before trusting either
  form. A/B 48868841939 had the node walk through the reverse gather lose 10-13% for strings on AMD and the Xeon
  Platinum 8573C against the public snapshot (`ProducerConsumerFormatter.WriteOtherSnapshot`) and win only on the Xeon
  6975P (Granite Rapids), and 48924007546 had `(string, int)` lose on EPYC 9V45; a CPU-model gate was not kept. The walk
  of today is another one: elements go into rows on the stack, where a reference takes no write barrier, the first 128
  written from there and the rest copied row by row into the gather's chunk ([nodes.md](nodes.md), "Write a chain that
  is stored newest first", "Fill a chunk of elements with references"). Hoisting the old cursor to remove one checked
  write barrier per node had lost on Arm64 for polymorphic elements and pairs with references.
- Count a `ConcurrentStack<T>` of values and fill the reservation backwards in a second walk only up to 32 nodes, where
  the two walks run beside each other, or where the values are wider than 16 bytes; follow longer chains of narrow ones
  once ([nodes.md](nodes.md), "Count a chain first only"). Above about 64 nodes each walk takes 3 cycles a node: 1,000
  `int` took 5,969 local Arm64 cycles in two walks and 3,163 in one (LuminPack 4,739). 22 builds with one walk had been
  timed before, and each lost somewhere, because each tried one form for every count and every width: appending and
  `Span.Reverse()` nearly halved large stacks of small values, but a 40-byte struct took 1.5 times as long and 1 to 10
  `int` 3 to 6 cycles more; a limit on the count put a second compare into its loop, which pushes the walks apart (24 to
  100 `int`: 4 to 19 % slower). Today's count takes four nodes a round and stops at 32 narrow ones, and rows and chunks
  are filled from their end, so nothing is reversed after.
