# Strings (.NET)

Part of the `optimize` skill ([vectors.md](vectors.md) holds the general loop rules): the vector loops of string reads
and writes: reusing an existing string by comparison, Latin-1 widening and narrowing, and the UTF-8 and UTF-16
payloads. Inlining around `NinoStrings.Read` is `jit.md`.

Platform scope: a bullet that names a GitHub runner run (or "runners") was measured on every runner CPU. The others
were timed on a local Apple M4 (Arm64, default JIT) or, where they say so, on an emulated x64 AVX2 guest; their x64
evidence is listings only (Crossgen2, cross-JIT), and the rules lists mark them "M4". Measure on native x64 before
carrying such a threshold or verdict there (`benchmark`).

Contents: [Rules](#rules), [Short reuse](#short-reuse), [Long comparison](#long-comparison), [Widening
(reads)](#widening-reads), [Narrowing (writes)](#narrowing-writes), [UTF-8 and UTF-16](#utf-8-and-utf-16).

## Rules

- Compare Latin-1 with a full-character comparator, never `Ascii.Equals` (correctness: ASCII-only equality silently
  defeats reuse).
- In short reuse, carry a failed comparison into the fallback through the caller's local; widen one vector a block on
  x64 (AVX2, AVX-512BW); keep 24-63 chars on Arm64 in an optimized out-of-line 16-byte batch; test the x64 baseline
  ISA before an Arm64-only path for ReadyToRun; keep non-ASCII UTF-8 reuse separate (M4; native x64 unmeasured).
- Compare long Latin-1 tail first in widened UTF-16 lanes, one loop for the three widths with
  `AggressiveOptimization`; Arm64 batches two 16-char comparisons from 128 chars (M4; x64 listings).
- Widen full vectors then one final vector, with one kernel for Latin-1 text and for UTF-8 text of a byte a char
  (`NinoSimd.WidenText`); keep the tuple form and the 128-bit Arm64 loop; align the middle stores of long Arm64 reads
  behind the 512-char guard; fold the widening loads into `vpmovzxbw` on AVX2 and AVX-512BW (M4 and AVX2 guest; native
  AVX-512 unmeasured).
- Narrow 64 chars and more with one kernel for both encodings (`NinoSimd.NarrowLong`: one range test per 64 chars,
  aligned stores, an overlapping last group), 32-63 chars behind one outlined 256-bit writer; keep the mask-based
  range check (M4; the long kernel's native x64 timing is still to be confirmed).
- Write up to 16 chars inline as one AVX-512BW+VL path (pinned masked load, one plain 16-byte store into a reservation
  12 bytes wider), everything longer behind one call; keep pins out of shared out-of-line entries; never a masked
  store or a masked widening store into a new string (native Emerald Rapids, local).
- Choose a UTF-8 string's decoder by its two counts in the inlined caller; place long UTF-8 at its final offset; keep
  the fixed Arm64 head and tail for the 33-63-char UTF-16 fallback; copy large `StringBuilder` values with `CopyTo`;
  compare bytes with chars eight at a time where no vectors are.

## Short reuse

- Compare Latin-1 with a full-character Latin-1 comparator, never `Ascii.Equals`: ASCII-only equality rejects
  unchanged non-ASCII text and can silently defeat reuse while returning correct decoded values. `804d7185` makes
  `NinoStrings.SameLatin1` use the existing portable comparator on every target. The mixed nine-string array probe at
  1/4/8/16/31/32/63/64/65 chars replaced seven strings on its first read and allocated 456 B per steady reuse before
  the fix, and retained all strings at 0 B after it, with intrinsics on and off. Four alternating M4 default-JIT
  rounds improved the Latin-1 array median by 32%; ASCII controls showed no consistent regression. These local results
  establish the allocation fix and a candidate benefit, not published runner throughput. The helper IL is 8 to 10 B;
  Arm64 FullOpts is 48 to 40 B plus the existing 244 B comparator, offline x64 13 to 15 B. Guarded short comparisons
  cover every mismatch position including equal low bytes with different UTF-16 high bytes.
- Carry a failed short Latin-1 comparison into the fallback through the existing caller local (`6723d580`), without
  changing the default decoder. `TryReuseShortLatin1` clears a by-value reader parameter only after a complete
  same-length short comparison fails; other shapes keep the original value. The inlined ref argument does not expose
  the user field, and the managed source ref retains any aliased object. The original `NinoStrings.Read` signature and
  174 B IL remain byte-identical. Short ASCII/Latin-1 misses in four warmed M4 default-JIT A/B rounds improved roughly
  8–20% for a front edit and 20–38% for a tail edit; equal strings and 64/65-char controls were on par. Match
  allocations stayed 0 B and misses kept the original allocation. The actual `SameLatin1` call disappears from the
  short-miss trace. Reader IL grows 38 to 39 B, helper IL 49 to 57 B; Arm64 FullOpts is 1,240 to 1,244 B. Offline x64
  reader sizes are 968 to 941 B at v2, 987 to 969 B at v3, 985 to 967 B at v4; no native x64 throughput was measured.
  The pooled FullOpts comparison flags no regression among 209 methods, and all 104 generated Nino benchmark files
  remain byte-identical at 523,973 B. Changed 7–63-char reads touch at most 315 payload bytes across input, current
  chars and output, with no temporary buffer; one-char sharing uses the existing cache. Preserve the failed variants:
  directly inlining the checked decode grew the Arm64 entry to 1,764 B; outlining it kept a 1,292 B entry plus a 520 B
  helper. A folded bool on the default decoder produced a 1,208 B entry but broke fresh-formatter inlining (see
  `jit.md`); a caller-side header peek added long-string overhead, and a signed match count added work to some matched
  cases. Keep only the original bool result with local-value clearing. Tests cover all relevant header shapes, changed
  lengths, null/empty, UTF-16 forced by StringBuilder, exact next byte consumption at offsets 0/1/7, truncation,
  high-byte differences and unchanged identity. Exact-name reference tracking and deep-deferred selections add 25
  passing cases per compatibility configuration (`verify`). Warmup pitfalls belong to `benchmark`; do not count the
  early 100 ms per-case logs as steady-state results. The local Strings fuzzer processed 3,516,160 inputs with
  intrinsics and 3,545,024 without them, with no findings; its planted-bug selftest passed. The shipped netstandard
  Core DLL and related selection passed 31 cases.
- Measure the short Latin-1 dispatcher and neighbouring sizes when widening the batch. For x64 short reuse, widen one
  result vector per block: 16 source bytes to 16 UTF-16 chars with AVX2, or 32 to 32 with AVX-512BW. Share
  `SameLatin1Blocks` with the long comparators through two small policies; select 512, 256 and 128 outside the loop,
  gated by `Prefer512` (it implies AVX-512BW). Test the 32-char bound before reading the CPU preference. Keep the x64 dispatch out of
  the Arm64 24–63-char path: its normalized FullOpts reader remains 1,240 B and its medium helper 148 B. Four
  default-JIT A/B rounds with repeated-binary controls were on par across 15/16/17/23/24/31/32/33/47/63/64/65 chars,
  offsets 0 and 7, equal strings and front/tail edits; equal reads allocated 0 B. The short comparator IL grows 309 to
  338 B, plus a 47 B dispatch and 80 B of policies; the shared loop stays 67 B. Offline x64 helpers emit YMM at 78 B
  or YMM/ZMM at 205 B. Reader code stays 968 B on the 128-bit target and grows 963 to 987 B on AVX2, 959 to 985 B on
  AVX-512: coverage, not a code-size win. Native x64 throughput remains unmeasured (`ad78c40f`). Portable guarded
  tests make 20,736 comparisons at both widths, with every tail length, shifted source alignments and high/low-byte
  edits. Source plus compared chars are at most 189 payload bytes, with no table or temporary buffer, within the 64
  KiB budget. The real benchmark's 104 generated Nino files remain byte-identical at 523,973 B; `PooledSimpleClass`
  calls `ReadString(__c)` in its reuse formatter. Each filtered FullOpts comparison flags no regression among 308
  methods.
- For Arm64, keep the 24–63-character 16-byte widening batch in a fully optimized out-of-line helper. Reuse the long
  128-bit kernel's difference operation, accumulating until the final test. In the M4 default-JIT probe that
  alternated offsets 0 and 7 inside the timed loop, 24, 32 and 47 characters improved by 13–26% across four pairs, and
  63 characters by 20–53% with noisier repeated-binary controls. Separate offset-7 processes also improved those
  sizes. A probe timing offsets successively in one process gave conflicting results at the last offset. Keep 15, 23,
  64 and 65 as controls. Wire bytes matched, all mismatch positions were detected, and unchanged reads allocated 0 B.
  The short comparator grew from 277 to 299 IL bytes plus a 57 B helper. Arm64 FullOpts reader grew from 1,208 to
  1,240 B plus a 148 B helper. Offline x64 ReadyToRun grew from 978 to 1,038 B and retained the hardware test as a
  call. It does not measure the optimized x64 JIT or throughput (`573a443f`).
  - Reusing the long comparison kernels inline improved 31–63-character M4 reuse, but the offset-zero 64-character
    control slowed in four pairs. Outlining a 32–63-character helper with 512-, 256- and 128-bit dispatch retained a
    1–66% gain at 63 characters across both offsets, but 31 characters and the offset-zero 64-character control still
    slowed in all four pairs. The short comparator grew from 277 to 292 IL bytes plus a 48 B helper. Arm64 Tier 1
    `ReadStringOver` grew from 1,224 to 1,276 B. The new helper was 148 B on Arm64 and 254 B on cross-JIT x64, where
    the public Tier 1 entry stayed at 159 B. All wire bytes, mismatch probes and steady allocations matched, and the
    eight targeted .NET 10 tests passed. Both candidates were withdrawn.
- Check the x64 baseline ISA before the Arm64-only path when ReadyToRun leaves the foreign ISA check as a call. The
  SSE2 guard let .NET 10 Crossgen2 remove both calls on Linux x64 and return the reader from 1,038 to 978 bytes.
  Normalized Linux Arm64 ReadyToRun stayed identical at 1,220 bytes, and M4 FullOpts reader/helper stayed at 1,240/148
  bytes. Short comparator IL grew from 299 to 309 bytes. Four mixed-offset M4 default-JIT pairs at each of eight sizes
  had median differences within 3%, identical wire bytes, and 0 B steady allocation. x64 throughput was not measured
  (`6ff3bdf2`).
- Keep non-ASCII UTF-8 reuse separate from the short ASCII reader. Decoding to a bounded stack buffer removed
  allocations for unchanged CJK and emoji but penalized changed values that had to copy to a string. Restricting the
  trial to short headers avoided changing the fresh parser. Re-encoding to a byte buffer helped unchanged CJK but
  slowed emoji. Restricting that to exactly three bytes per UTF-16 unit and checking the first and last bytes removed
  the emoji regression, but changed ASCII or same-width CJK still regressed even after reusing the checked short
  header on a miss. Unchanged eight- to 42-character CJK reads went from 40–112 B allocated to zero. The final reader
  grew from 178 to 316 IL bytes plus a 58 B helper, and from 324 to 552 Arm64 bytes plus a 408 B helper. The x64 cross
  JIT only emitted the helper at 470 B in MinOpts. Wire bytes and strict decoding tests matched, with 31 targeted
  tests passing on both .NET 8 and 10. The candidates were withdrawn.

## Long comparison

- Compare long Latin-1 input to an existing string by widening bytes and comparing UTF-16 lanes. Start with the last
  complete vector to reject tail edits early. Keep this out of the short-string comparison, and place boundary tests
  at the end of a guarded page to catch a load past either end of the input.
  - On Arm64, batch two 16-character comparisons into one horizontal reduction for strings of at least 128 chars. Keep
    the tail-first comparison and reuse the existing widened difference operation. The 21,823- and 21,847-char reuse
    cases, which straddle 64 KiB including wire and UTF-16 input, took 14–18% less time in four M4 pairs at offsets
    zero and one, at zero steady allocation. Shorter and mismatched controls varied with A/A. The first read was 2–6%
    slower against the paired baseline and overlapped the range of identical-binary controls. The entry grew from 83
    to 108 IL bytes and 180 to 220 Arm64 FullOpts bytes, with a 93 IL/304 Arm64 byte helper. Emulated x64 kept the 126
    B and 139 B listings with AVX2 off and on. Wire bytes matched and the guarded test covers every mismatch position
    from 127 through 161 chars (`a9ed6912`).
  - Share the tail-first check and remainder loop between both Arm64 sizes and inline them in the already optimized
    entry. Inlining alone left 476 Arm64 FullOpts bytes; sharing the tail brought the original 220 + 304 B down to 328
    B. Combined IL grew from 201 to 214 B. Emulated x64 retained identical instructions at 126 and 139 B. The initial
    65-char offset-zero slowdown did not repeat with a longer warmup, and the near-64-KiB cases showed no repeatable
    change against the existing batched loop. Long-warm reuse allocated 0 B and wire bytes matched. First-use timing
    varied alongside same-binary controls. Both .NET suites passed 44 tests and the scalar suite passed 14
    (`a7849144`).
- Share long Latin-1 equality's tail-first loop across the three native SIMD widths, and compile the entry with
  `AggressiveOptimization`. Without it, the generic loop slowed 65- and 256-character reuse in all four rounds. With
  the same optimization setting, the old and shared loops measured similarly. Against default JIT baselines,
  65-character reuse fell from about 76 to 48–51 ns, and two cases straddling 64 KiB fell from roughly 9–10.5 to
  0.8–1.2 µs at 0 B per reuse. First read rose from 0.75 to 0.98 ms at the median. Arm64 FullOpts fell from 184 to 180
  bytes. x64 cross-JIT compare loops measured 129/135/175 bytes and emitted XMM/YMM/ZMM instructions. The direct probe
  checked equal inputs and every mismatch position at all three widths, including non-Latin-1 chars.

## Widening (reads)

- Return the decoded string and its consumed byte count together as `SizedString`. The #355 x64 string-pair
  listings showed out-of-line item-chain calls and stack traffic around the two decoders. A sized return lets the
  shared decoder return its result without an address-taken size local. Check the pair kernel's inlining and stack
  slots on x64 and Arm64 before drawing throughput conclusions.
- Run the 128-bit Latin-1 widening loop over full vectors, then write the final vector once. This removes the
  per-vector tail choice while preserving the overlapping tail and the AVX2 path. The Arm64 builder probe improved at
  256 and 16,384 characters in most rounds. The 31 character recheck was flat within the A/A variation. A separate
  short-vector branch regressed the 16,384-character control, so keep the shared loop. Wire bytes and allocations
  matched. For x64 listings of this vector method, compile Nino.Core and System.Private.CoreLib in the same Crossgen2
  composite version bubble. A single-assembly compile skips the method because its vector call requires a compatible
  ABI. The retained loop reduced the offline listing from 648 to 539 bytes with the baseline ISA and from 609 to 493
  with AVX2. Replacing the tuple widening call with explicit lower and upper operations removed seven helper IL bytes
  but left the Arm64 Tier 1 and both x64 listing sizes unchanged. It slowed the 256-character local probe in all four
  rounds, so keep the tuple form.
- Keep the existing 128-bit widening loop on Arm64 after the paired-block trials. Two indexed blocks cut loop branches
  but retained per-block address arithmetic. The outlined byref version formed paired stores and left the x64 width
  choices alone, but both versions slowed the 16-character reused builder at offset seven. Moving only the two stores
  to one destination base formed `stp` without widening the loop. That version kept the entry at 177 IL bytes, grew
  the helper from 43 to 48 IL bytes, and reduced Arm64 Tier 1 from 104 to 96 bytes. Offline x64 v2/v3/v4 moved from
  79/184/243 to 83/188/245 bytes and the 156-byte AVX-512BW helper kept its folded memory loads. Near 64 KiB of live
  input and output the kernel's timing overlapped the A/A controls. The 64-character public builder read slowed in all
  four broad sweeps at offset seven and all four isolated comparisons at offsets zero, one and seven. The direct
  kernel did not reproduce that slowdown. The builder caller and the timing wrapper kept their Tier 1 sizes. All
  variants matched the 834 wire, refill and truncation probes, allocated 0 B per timed read, and the shared-address
  version matched all 584 generated files. Retain the scratch patches when revisiting the caller timing or the x64
  AVX2 widen loads.
- Align the middle stores of long Arm64 Latin-1 reads when the UTF-16 destination starts off a 16-byte boundary. Write
  the head once and use its overlap to reach a 32-byte boundary. Keep the 512-character guard: a test in the shared
  entry slowed the 16-character kernel by about 17%, a constant of the one kernel's width (`IWidenWidth.MinAligned`,
  #587) left reads of 8 to 40 chars level. The unconditional paired-store version showed no repeatable gain when the
  source and destination placements were swept independently. With alignment, at 4,096 characters and destination
  offset 2 in a 128-byte region, all four M4 pairs improved by 32–34%. A new string from offset seven improved by
  16–22% at 21,844 characters and 3–21% at 21,846, either side of a 64 KiB live input/output budget. Builder refill
  timings around that boundary varied and its steady allocation stayed zero. The isolated 31-character string
  comparison overlapped the controls. The 177-byte IL and 104-byte Arm64 Tier 1 shared entry stayed the same. The
  guard adds 56 IL bytes and the new loop adds 85 IL and 120 Arm64 Tier 1 bytes. Offline x64 v2/v3/v4 kept the
  widening entry at 79/184/243 bytes and the v4 helper at 156. The 5,598 direct alignment checks and 1,638 public wire
  and truncation checks matched, as did 584 real-project generated files. The .NET 8/10, scalar and both netstandard
  suites passed (`585c22c6`).
- For AVX-512BW, widen two 32-byte loads directly with the ISA's conversion and align the middle stores. A 64-byte
  load and tuple widening emitted a vector copy and half extraction. The direct conversion folds both loads into
  `vpmovzxbw` and reduced the v4 helper from 177 to 158 B. Gate the outlined call with the exact ISA intrinsic, then
  apply shared CPU preference inside. An inlinable wrapper around the hardware test still grew Arm64 instrumented Tier
  0 from 692 to 824 B, while Tier 1 did not grow. The exact ISA test restored Tier 0 size and 31–127-char timings. The
  M4 and AVX2 guest verify the fallback and portable kernel's bytes, including non-aligned inputs and tails. Native
  AVX-512 throughput remains unmeasured (`663b1861`).
- Reuse the folded 32-byte widen load in the 512-bit reuse comparison. Crossgen2 v4 lowered both loads to
  memory-operand `vpmovzxbw`, reducing the compare block from 75 to 57 B and its IL from 73 to 64 B. The widening
  helper retained folded loads and fell from 158 to 156 B. Portable block tests covered every mismatch lane and the
  public wire bytes matched with SIMD on and off. M4 fallback timings varied with process profile, and native AVX-512
  timing was unavailable (`4d10592c`).
- Share the 16-byte widening load between the AVX2 short comparator and both 32-character decode and comparison
  batches. This emits two memory-operand `vpmovzxbw` instructions instead of a YMM load, copy and half extraction.
  Default-JIT x64 guest code fell from 239 to 203 bytes for the widening entry and from 139 to 122 for long
  comparison. The offline v3 entry fell from 184 to 172 bytes. Arm64 Tier 1 instructions, offline v2 instructions and
  the v4 AVX-512BW helper matched. Widening IL went from 177 to 170 bytes, with a shared 39-byte helper, and the long
  comparator adapter fell from 73 to 64 bytes. In four emulated x64 pairs with input offset seven, the 4,096-character
  builder refill was 14–18% faster and string reuse was 11–20% faster, both with zero allocation. The
  21,844/21,846-character cases also improved. Cold first calls, isolated short controls and fixed-placement Arm64
  widening were within or mixed with A/A spread. Guest timing does not establish native x64 throughput. Both guest ISA
  configurations and Arm64 matched all direct and public checks, including same-low-byte mismatches and truncation.
  All 584 generated files and five targeted test configurations matched (`def92685`).
- Do not look for time in string reads beyond the stores' alignment (#587, M4): 1,000 ASCII chars are the allocation
  (176 of 272 cycles) plus one widening (a bare loop with aligned stores 261 in all, unaligned 292, CoreLib 296), 1,000
  CJK chars the allocation plus one copy (298 against 268 with an aligned loop: `CopyVectors` aligns its stores on x64,
  `NinoUnsafe.CopyPairs` on Arm64 does not, and stays so: aligned raw copies lost 17 % on Neoverse-N2,
  [vectors-copies.md](vectors-copies.md), "Leave the destination of raw wire copies"). In runs of short strings
  allocation is 72 to 85 % of the read. Split again over 14 cases of one string or a collection of them: the allocation
  and one copy or widening were 95 % or more of each, but for 1,000 CJK chars (86 %, in a case that varied by half
  between processes) and the UTF-8 run, whose extra call is gone ("Read the two one-byte counts" below).
- In a loop over an allocation (x64: five callee-saved registers) return the rest in a register instead of an `out`,
  take the chars' address after the allocation, and allocate text that needs a call inside that call (#587):
  the read of a string run went from 4 stores and 5 loads of the stack per string to none and from 50 to 45
  instructions; M4
  `SimpleClasses` 1.04, `TolerantClasses` 1.03, runs of 33 to 63 ASCII chars 1.08, the rest level.

## Narrowing (writes)

- Narrow 64 chars and more with one kernel for both encodings (`NinoSimd.NarrowLong`, #587), which returns the chars
  narrowed: Latin-1 text falls back to UTF-16, UTF-8 text goes on with the platform's encoder from there. One range
  test per 64 chars (128 with 512-bit vectors), the first group where the text starts, the next from where the stores
  are aligned, the last one up to the end; CoreLib's `Ascii.FromUtf16` tests once per vector it stores. Local Arm64:
  the kernel alone 62 cycles and 482 instructions for 1,000 chars against 112 and 1,099; `SerializeAsciiString1000`
  143 to 79 cycles (78 or 99 by where the buffers land), `SerializeUtf8AsciiString1000` 157 to 87; by length 65 chars
  0.92, 200 to 500 1.13–1.51, 1,000 to 8,000 1.52–1.68, 100,000 on par. x64 AVX2 listing: 61 instructions, 21 per 64
  chars, no stack access. Confirm it on runners: an all-length candidate with unaligned stores lost at 1,000 chars on
  two AMD runners and at 100,000 on four x64 ones (48956062772), and on Haswell an aligned AVX2 loop of 64 took 69–84
  ns at 1,000 chars where CoreLib took 75–76.
- Keep the AVX-512BW+VL masked path for 1–16 chars. On SSE2, saturating pack is valid for both bounded short load
  shapes (4–7 and 8–16) after the high-byte test, and writes the head and tail at their own offsets. The test admits
  all Latin-1, including non-ASCII. With SSE2 alone a full speculative load is unsafe for the shortest strings, and a
  16-byte store cannot be assumed to fit those shorter reservations.
- Use one string load and one length for the default writer's capacity bound and the encoding. The default
  string-run kernel does the same without a second string getter or span construction. Leave the
  one-byte header and bounded 4–7 and 8–16 char load shapes in place. The checked AsciiWords fixture here
  has 1,000 strings of 8–40 chars and 24,478 chars total. LuminPack emits 28,482 bytes, consistent with a
  4-byte collection header, one 4-byte record header per string and Latin-1 payloads. Nino emits 25,482.
  The Arm64 string-run listing closes over `StringFormatter`; covering only `NinoUtf16Item` missed the list
  case. With both built-in default string items using the same local and length, AsciiWords shortened from
  2.05–2.06 to 2.00–2.01 µs and MixedStrings from 1.72–1.74 to 1.63 µs in two alternating Arm64 pairs.
  Native x64 measurements are still needed for the short path.

- For 32–63 chars, call an outlined 256-bit writer directly. Check the first and last 32-char windows and write the
  header only after both succeed. Inlining the wide work grew the x64 narrow entry from 208 to 363 B and regressed the
  17–31-char controls. Moving only the gate to the narrow entry also regressed the small Arm64 controls despite an
  unchanged FullOpts code size. Dispatch from the caller and keep the narrow entry intact. After the range check, AVX2
  saturating pack needs no input masks. It reduced the new x64 helper from 167 to 142 B and the long writer from 563
  to 546 B. Four local x64 guest A/B pairs favored the wide path for most 32–63-char inputs. The 47-char ASCII case at
  offset one regressed in the guest. Arm64 controls showed no stable regression and the two 64 KiB cases were noisy.
  Wire bytes matched with AVX2 on and off, and all timed loops allocated 0 B. Do not extrapolate guest timings to
  native x64 (`2202f782`).
- What the one kernel replaced (CoreLib's ASCII prefix, then a Latin-1 remainder per width), and what of it still
  holds: check each group before storing it, so that the UTF-16 fallback works; never test the tail first (a
  tail-first vector hurt short writes, a scalar tail test early non-Latin-1 text); eagerly optimize a loop's own
  method, never the dispatcher (`AggressiveOptimization` on it took first use from about 13 to 17 ms and slowed 65
  chars, `c7c82e56`); test the exact ISA before the CPU's preference for 512 bits, which kept the entry's Arm64 Tier 0
  at 776 B instead of 928 (`a74d9910`, `f9ce316e`). Writing the first block before the last char was checked made late
  UTF-16 fallback 43–70 % faster (`5dc7c91e`). An Arm64 entry that wrote the three-byte header first took
  StackOverflowPage from 0.96–0.99 to 0.99–1.00 of LuminPack; a 32-char Latin-1 loop behind it lost at 1,000 and
  100,000 ASCII chars.
- On AVX-512BW+VL (net10.0 build: `Avx512BW.VL.MaskLoad`/`MaskStore` first exist in .NET 10's API), write every
  string of up to 16 chars inline as one path: `fixed` + `MaskLoad` of exactly the chars (mask from
  `Vector256.LessThan(Indices, n)`, one `vpcmpuw` into k1; the load suppresses faults past the string), a `vptest`
  against 0xFF00, and one plain `vpmovwb` 16-byte store after the header, into a reservation `MaxSize` widens by 12
  bytes on that CPU only (no wire change). UTF-16 up to 16 chars and longer text call one entry
  (`Writer.WriteText`: 17-31 chars as two overlapping 16-char halves, no mask needed; 32-63 the 256-bit writer; longer
  the long writer). Why: generated bodies inline the string writer at every member, and the shared form was three
  inline paths (loop, words, two 128-bit vectors) plus three calls. Evidence (local Emerald Rapids, x64 Tier1,
  base and head processes alternated, 3 s alternating warmup): LuminPack's `RelicItem.__WriteBody` 2,619 to 1,471
  bytes, `WeaponItem` 2,048 to 1,196, `CharacterSaveData` 4,399 to 3,697; the whole `CharacterSaveData` written in
  0.87-0.89 of the time (2.6-2.7 against 3.0 µs, LuminPack 2.7-2.8); `string[]` of 9 chars 0.95, 3-7 chars
  0.75-0.9, 17-31 chars 0.82-0.93, `InterfaceStrings` 0.84, `StringDictionary` 0.8, `ScatteredItems` 0.86-0.9,
  `ManagedStructs` 0.86; one-char strings 1.03-1.17 and `SimpleClasses` (ten one-char dictionary values per object)
  1.05, short UTF-16 1.03-1.06; AVX-512 off on par (`8939330f`). Runner numbers still owed. What did not work, so
  nobody retries it blind:
  - A masked store as well (a second pinned slot, `vmovdqu8 {k}` after `vpcmpub`): `CharacterSaveData` 3.1 µs, slower
    than the base; with the load's pin only and a plain store it was 2.7. An unpinned `Unsafe.AsPointer` measured the
    same as the pinned load, but a string can move between taking its address and the load in fully interruptible
    code: never ship it.
  - Pinned helpers inside the shared out-of-line entry (a masked second half for 17-32 chars, the masked UTF-16 copy):
    the pinned slots made the entry zero its frame on every call, 32-63 chars 1.15 times the base. Keep `fixed` only
    where every path through the method needs it.
  - The mask from a sliding table (`vmovups` + `vpmovw2m` instead of `vpbroadcastw` + `vpcmpuw`): 36 bytes more per
    class, no faster. `vpackuswb` of the halves instead of `vpmovwb`: no faster. A separate one-char branch: 236 bytes
    more per class and one char still slower. A 128-bit masked path for up to 8 chars beside the 256-bit one: one char
    on par for fresh strings but not for the runtime's cached digit strings, 1,816 bytes per class. Every rare case
    through one entry that tail-calls the old writers: two calls, 17-100 chars 1.05-1.12.
  - Reads: a masked widening store of up to 16 chars into the new string (one pinned slot, the 16 input bytes loaded
    plainly where 16 are left): `CharacterSaveData` read 1.08 times the base and `RelicItem.__ReadBody` larger (2,085
    to 2,208 bytes); not landed. The read side keeps its shared form.
- Narrow 4 to 7 chars on x64 as one vector of the two overlapping 4-char words (`Vector128.Create(head, tail)`,
  `Narrow`, two 4-byte stores) instead of two shift-and-mask packs: AVX2, local Emerald Rapids, `RelicItem.__WriteBody`
  2,579 to 2,338 bytes, 5 and 7 chars in 0.8 of the time, the rest and the mixed `CharacterSaveData` write on par
  (`bd37cb27`).
- Keep 128-bit vectors for text of 33 to 63 chars on x64 (`NinoSimd.NarrowMedium`). 256-bit ones for the same two halves
  (`NarrowWidth256.TryStore`, one line) were a wash on six runners (#587, four processes a side): `LogBatch` 0.97 to 0.99
  on EPYC 7763, 9V74 and Xeon 8370C and 1.01 on Xeon 6975P, `EventStream` 1.00 to 1.02, `TolerantClasses` and
  `SimpleClass` within 2 % either way.
- Pack the same 4- to 7-character Latin-1 words with Arm64 `UZP1` after the shared range check. Zoos' generated
  dispatch uses the cursor's flat body and reaches this string item for short names. Two local Arm64 repeats
  took LuminPack/Nino from 1.33–1.35 to 1.40–1.42 with matching exported bytes.
- Keep the scalar widening of 4 to 7 Latin-1 chars on Arm64. Widening two overlapping 4-byte loads in one vector
  and storing its halves gave Zoos 53.8 and 57.1 µs in two alternated local probes against 55.5 and 55.4 µs on the
  base. The vector form did not deliver a repeatable whole-read gain (#355). On x64 `NinoStrings.Spread4` widens each
  word with `vpmovzxbw` (#587): 8 instructions for the pair against about 26 and four 64-bit constants, and
  the read loop of a string run went from 1,503 to 1,288 bytes, the read of one string item from 853 to 713. Both forms
  agree on all 2^32 words. The x64 timing is still to be measured.
- Keep the mask-based range check in the narrowing loop. A direct unsigned vector comparison emitted `cmhi` on Arm64
  and slowed the 64-character probe. An Arm64-only maximum reduction emitted `umaxv` and shrank the hot writer from
  836 to 824 bytes, but the ASCII control was slower in all four reversed-order rounds. Its x64 composite helper also
  grew from 280 to 415 bytes. The variants matched the wire bytes and allocated nothing after warmup. Keep the
  mask-based range check.

## UTF-8 and UTF-16

- Choose the decoder of a UTF-8 string by its two counts in the inlined caller (`Reader.DecodeUtf8`, #587): equal
  counts can only be ASCII (`NinoStrings.NewAscii`: the Latin-1 widening kernel, the bytes or'ed into one vector that
  is returned by value and tested once behind the loop, stores aligned after the first group: 1,000 chars 1,702 to
  1,440 instructions), bytes three times the chars only three-byte chars, and the rest is the mixed kernel's or
  CoreLib's. Compare in 64 bits: with `uint`, a count of 1,431,655,766 passes for 2 bytes and allocates. Forms that
  lost: `NewAscii` and the transcoder each behind one more call 0.97 and 0.94; `NewAscii` inlined in the decoder
  0.91–0.96; the transcoder inline and `NewAscii` a call further 0.98.
- Read the two one-byte counts of a UTF-8 string in the loop that reads the run (`Reader.IsShortUtf8`, inlined), move
  the position, then call the decoder; counts that are longer, wrong or cut short go out of line (`ReadUtf8At`). Why:
  with the counts read behind a call, every string paid some 35 instructions for that frame and for handing the
  position back. Evidence: `Utf8MixedStrings` 369,410 -> 347,078 instructions and 45,607 -> 42,733 cycles (main 362,617
  and 45,880; local M4, the least of three processes each); the loop grew from 208 to 404 bytes on Arm64 and from 160
  to 294 on x64 and keeps its state in registers on both. The price is 8 more of the JIT's locals for each UTF-8 member
  of a flat class: 18 instead of 24 fit one method (`jit.md`, the 512 locals). Short non-ASCII strings still use the
  strict runtime transcoder and allocate one string of the declared UTF-16 length after checking the byte count. The
  four-unit shuffle lookup on every eligible short string added about 46% to `Utf8MixedStrings` on local Arm64, and
  replacing the short runtime transcode with a handwritten scalar loop also lost. With direct header reads and the
  selective vector gate, six alternating local Arm64 pairs against `8a97890c8` measured 0.830 for `Utf8MixedStrings`,
  0.980 for `Utf8CjkString1000`, and 0.981/1.036 for `Utf8AsciiString32/1000`.
- Gate the mixed shuffle kernel on a 32-byte prefix of two-byte sequences. Full pair vectors pay for the
  dispatch, and one lookup group bridges a short change in width before returning to uniform blocks.
  Hand sustained irregular text back to the strict runtime transcoder. Uniform-looking prefixes are only a
  dispatch hint: validate the input with the pair masks and packed scalar ranges before storing the units.
  The rejected eight-byte gate sent repeated Cyrillic, CJK and emoji text through the lookup loop and took
  3.9 times the runtime transcoder's time on local Arm64.
- Use the three-byte UTF-8 kernel only when the checked byte count is exactly three times the UTF-16 count. Every
  valid code unit accounts for at most three bytes, so this case contains only three-byte BMP scalars. Validate lead
  and continuation bits, the minimum scalar and the surrogate range while decoding. Arm64 uses two table lookups over
  overlapping 16-byte windows to consume exactly 24 bytes. AVX2 processes two shuffle lanes over the same windows, and
  SSSE3 handles four units while a full load fits. Take it at every length, its last group overlapping, chosen in the
  caller (#587): CJK strings of 1–4 chars read 1.13 times as fast as behind the former gate of 96 bytes, 9–31 1.64,
  32–100 1.10, mixed text level. The test inside the shared transcoder raised the mixed 32-character probe to 1.089
  times the base.
- On .NET 10+ Arm64, deinterleave sixteen three-byte scalars with `ld3` and join their widened bytes with
  two `sli` per eight units. Validate the lead and continuation prefixes and the E0/A0 and ED/A0 boundaries
  in byte lanes. Keep the exact wire length and the checked scalar tail. Two local M4 pairs for 1,000 CJK
  characters took 130–143 ns versus 174–182 ns with the overlapping table loads. The AVX2 alternative
  using multiply-add for the low twelve bits was within run variation on Haswell.
- Use the UTF-16 length already stored in the UTF-8 record. A count of non-continuation bytes plus four-byte
  leads gives the length of valid input, while the strict decoder still has to validate it. On M4 the extra
  count took 81 ns for 3,000 CJK bytes and 5–13 ns for the short mixed samples. The upper-bound stack buffer
  followed by an exact string copy also lost. A short ASCII-word and two-byte scalar decoder with a strict
  fallback made the mixed collection take about 13.8 µs against 11.6 µs locally.
- A combined check for the two overlapping 16-character blocks improved AsciiWords on Haswell, but did not repeat
  across MixedStrings and the M4 page workload.
- From 128 ASCII characters on AVX-512BW, check 128 characters together and write two packed, reordered 64-byte
  vectors. Use an overlapping first and last block and check for non-ASCII before each batch's stores. Both UTF-8 and
  Latin-1 writers can continue at the first unchecked character. CoreLib already uses `vpackuswb` plus `vpermq` for 64
  characters. The separate `vpmovwb` stores modeled worse on Zen 4, Zen 5, and Granite Rapids. The wider loop is
  supported by cross-generated listings and llvm-mca. Native AVX-512 throughput still needs measurement.
- Keep a UTF-8 dispatcher small and its kernels behind calls: inline (#355) they grew the reader's decode from 248 to
  784 bytes, `ReadUtf8At` from 604 to 1,136 and `Writer.EncodeUtf8` from 532 to 868. Short ASCII finishes in a path of
  its own (`EncodeUtf8`, up to 63 chars) and avoids the transcoder's vector-state transition. Verify that a payload
  reaches a path before attributing a timing change to it: SimpleClass's 360-byte description was on the strict
  transcoder while its short path was tuned. Keep the one-pass long-string reservation from b30880b57.
- Two decoders of adjacent short strings that did not pay on Arm64: an outlined adjacent-field decoder with shared
  short-header validation gave MediaContent 109.0 ns (0.649), against `d1e5a66c` at 106.4 ns (0.632). A short-header
  pair specialization in the existing map cursor raised LogBatch from 89.12 µs (0.612) to 101.92 µs (0.701). Keep both
  string items' checked decoder in the shared pair. A later #355 variant prechecked positional runs of two to eight
  short Latin-1 direct fields, then decoded from packed lengths, with the ordinary decoder for other headers and
  truncations. On Arm64 the FullOpts Image class run grew from 2,196 to 3,492 bytes and LogBatch's body from 2,268 to
  3,536. Twelve in-process alternating pairs against `f83f31733` gave MediaContent 0.996 and LogBatch 1.002 times the
  base, with A/A at 1.047 and 0.998. The variant passed 829 intact and truncated run checks and all wire comparisons,
  but did not improve whole reads enough to justify the larger code.
- Compare an AVX2 ASCII reader against the inlined BCL loop on the native CPU. The Haswell .NET 10 Tier1 baseline
  at `f8d554873` already tests and widens each 32-byte vector in one pass, then handles the tail with narrower
  reads and reports the count. The #355 candidate uses bounded overlapping vectors for the tail and loads each
  short vector once for validation and widening. Its Arm64 FullOpts listings for 32 and 1,000 ASCII bytes differ
  only in address relocations. Native x64 timing is pending.
- Use the counted byte length to place long UTF-8 payloads at their final offset. When strict transcoding stops at an
  unpaired surrogate, continue the replacement encoder at the consumed char and written byte offsets, which differ
  after a non-ASCII prefix. Keep the replacement work out of line.
- Encode non-ASCII UTF-16 runs into the existing three-byte-per-unit reservation and report the byte count from
  the encoder. Keep the platform's wider ASCII path for long ASCII prefixes. For three-byte BMP runs use Arm64
  `ST3` over three byte planes, or pack lane-local triples with `vpshufb` on AVX2 and two-source `vpermt2b` on VBMI.
  Hoist the VBMI indices so ReadyToRun does not resolve the static base in the loop. The CoreLib CJK loop uses
  scalar integer operations for two units. The emitted Arm64 loops model at 8.6 cycles per two units before and
  11.0 per sixteen after on N2. The x64 loops model at 7.0 per two and 6.0 per thirty-two on Granite Rapids.
  On Arm64, narrow the middle plane with `shrn`/`shrn2`, insert the continuation bits with `bif`, and advance
  the output pointer by 48 bytes. The first `ST3` loop modeled at 14.0 N2 cycles per sixteen units.
  Use a single shuffle for eight one- and two-byte units and two four-unit shuffles when the group also has
  three-byte units. On Arm64, enter the vector encoder at 32 units, the existing threshold for the `ST3` path.
  The 8-unit entry regressed `Utf8MixedStrings` to 0.87 base/head on N2 in runner 49606899109. The warmed mixed
  paths model at 13.6 and 27.4 N2 cycles per eight units, respectively. The shape masks require horizontal
  reductions before the dependent table loads and `TBL`. Changing the entry comparison from 8 to 32 leaves its
  three instructions and 0.6 modeled cycles intact, and lets short strings bypass the rest of the 2.6-cycle
  vector dispatch. The `ST3` loop still models at 11.0 cycles per sixteen units.
  On x64 keep the 8-unit entry. The earlier trial that used two shuffles for the one- and two-byte group and
  called CoreLib on surrogate blocks and tails regressed `Utf8MixedStrings` on both local hosts.
- Write the ASCII start of long UTF-8 text with `NinoSimd.NarrowLong` and go on with the platform's encoder at the
  first other char (#587): ASCII of 500 to 8,000 chars 1.39–2.03 times as fast on the M4, 100,000 about 0.96 (bound by
  memory); text of one CJK char in the middle of ASCII pays 0.95, at the end 0.97. A prefix by `Ascii.FromUtf16` from
  1,024 chars gave no gain that repeated (#355). Check the competitor's actual record before comparing its loop.
  `Utf8AsciiString100000` calls LuminPack with its default UTF-16-length profile, which chooses a Latin-1 payload. The
  record is 100,005 bytes, with a presence byte and a four-byte Latin-1 header. `TryNarrowLatin1Long` checks and packs
  64 code units on AVX2 and 16 on Arm64. In the separate opt-in UTF-8 profile, LuminPack checks 64 units per AVX2
  batch with `Utf8.FromUtf16` for the suffix and uses the transcoder directly on Arm64. A dedicated Nino loop checking
  32 UTF-16 units per NEON step made the 100,000-character local Arm64 write slower in both rounds, with identical
  bytes.
- For the 100,000-character UTF-8 write, check the buffer and prefix before looking for extra passes. The reused
  benchmark buffer has 1 MiB and the 300,010-byte reservation fits. Both canonical headers are already five bytes,
  so the baseline transcodes once and never moves the payload. Its Arm64 runtime narrows 16 units per iteration.
  Arm64 trials with `UZP1` batches of 64, `LD2`, and the ASCII API followed by the UTF-8 suffix did not repeat a
  gain across the long case and the controls. The x64 candidate narrows 64 units per batch with AVX2 or AVX-512BW,
  starts after an ASCII head that aligns the stores, and writes the two headers after transcoding. The checked
  reservation proves both header widths and bounds the suffix. Native x64 timings are pending.
- Keep the fixed Arm64 head and tail in the 33–63-character UTF-16 fallback with a known one-byte header. Putting the
  range in the shared UTF-16 writer slowed the 65-character control, including after reusing the small-copy
  dispatcher. The one-byte branch reduced M4 default-JIT medians by 27–36% across four pairs with first/last
  non-Latin-1 characters and offsets zero/one. The 32-, 64- and 65-character and ASCII controls were within the local
  spread, as were cases around the 64 KiB working set. All 13 wire comparisons matched at 0 B allocation. WriteLong
  grew from 81 to 131 IL bytes and 256 to 336 Arm64 FullOpts bytes; the caller stayed at 612 B and the two x64
  ReadyToRun listings matched exactly. Both framework suites, scalar string checks and netstandard builds passed
  (`c3fa2df1`).
- Copy large UTF-16 `StringBuilder` values directly into the reserved span with `CopyTo` (1b2e3404). `GetChunks` can
  allocate a chunk index, even for a short but unusually fragmented builder. Keep the modern small-write loop where it
  measured faster, and advance the reader by the exact byte count already checked.
- Compare bytes with chars eight at a time where no vectors are (netstandard `NinoStrings.SameBytes`): widen a ulong
  of bytes to two ulongs of chars (`x = (x | x << 16) & 0x0000FFFF0000FFFF; x = (x | x << 8) & 0x00FF00FF00FF00FF`) on
  little-endian machines, with an overlapping last step, instead of one char a step.
- A shorter path in front of a shared one must keep the registered kernels' thresholds (#587): a path for 32 ASCII
  chars and a probe of the first char skipped the Burst kernels, and only the netstandard2.1 and IL2CPP test lines
  showed it. Measure string changes on that core too (`-p:NinoCoreTfm=netstandard2.1`; at least 21 rounds of 25 ms,
  else code that has not tiered up is timed: 0.13 became 0.97–1.02). A short ASCII path there gave ASCII up to 31
  chars 1.45–1.89 but text with one other char 0.77–0.90, and as a prefix step inside the encoder 1.19–1.26 against
  0.90–0.96: dropped (CoreCLR only, not measured on Mono or IL2CPP).
- **Store the narrowed vectors before the test that may leave for a call**, where what is written may be overwritten.
  Tested first, the loaded vectors were live over the branch to the UTF-16 form, then a call, and the JIT gave them the
  registers Arm64 keeps across calls: `Writer.WriteMediumText` saved and restored d8 to d15 for every text of 17 to 63
  chars (24 stack accesses). Stored first they end before the test: `AsciiString32` from 3.16 to 2.62 ns, `Uri` from
  3.72 to 3.03 (Apple M4, local, alternated processes). Not in a loop that makes no call: long text
  (`NinoSimd.NarrowGroups`) keeps its test first, as its caller goes on from the group with the wide char.
- **Write the UTF-16 form of up to 63 chars behind the text's one call, by overlapping loads from both ends**
  (`NinoStrings.WriteShortUtf16` up to 16 chars, `WriteMediumUtf16` from 17): the text's class of length is known there,
  so two or four vectors, all loaded before the first is stored, need no test of the size. Why: text with a wide char
  went on to a second call, which saved five registers on x64, tested the size for the header and again for the copy
  and used 32-byte vectors, so it paid for `vzeroupper` too. Evidence, over the time before #631: `CjkString32` took
  1.02 with the second call and 0.75 without it on a local M4, 0.88 and 0.62 under Rosetta, `MixedStrings` 0.92 and
  0.72 on the M4.
- **Send short text that is not ASCII straight to its encoder**: `Writer.WriteUtf8` checks the room three bytes a char
  need once and calls `EncodeShortUtf8` itself. Through `WriteAnyUtf8`, which computed the capacity and tested the room
  again, `Utf8MixedStrings` took 8.6 µs, 7.7 so (local).
- **Give a path by 32-byte vectors a method of its own when shorter input shares the caller.** Why: the JIT clears the
  upper halves (`vzeroupper`) at every return of a method that has one 32-byte vector. Evidence, against the base of
  #631: 33 to 63 chars by 16-byte vectors made a `Uri` 1.14 and 1.17 of the time (EPYC 9V45, 9V74); by 32-byte ones in
  the same method it took 0.98, but `AsciiString32` went from 1.05 and 0.96 to 1.18 and 1.04 and `CjkString32` from 1.07
  and 1.09 to 1.17 and 1.15 (runs 52490327832 and 52501728093). So `Writer.WriteWideText` is separate.
