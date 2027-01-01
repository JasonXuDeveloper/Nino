# Bounds checks and vector loops (.NET)

Part of the `optimize` skill: removing bounds checks, reusing a length proof instead of checking twice, the SIMD
dispatch policy and the rules every vector loop follows on x64 (AVX-512, AVX2, SSSE3), Arm64 (tbl, ldp/stp) and the
netstandard builds. Read it before writing or changing a loop over elements; then read the file for the concern you
touch, with the ISA decisions and runner measurements and the kernels measured and not taken:

- [vectors-checks.md](vectors-checks.md): checks of values in a block: bools, strided bytes, value ranges (Untrusted
  mode), the bool prepass of block reads.
- [vectors-nullable.md](vectors-nullable.md): nullable slots: which step clears absent values at each slot length, the
  read that checks while it copies, `bool?` runs, one object of a few members.
- [vectors-blocks.md](vectors-blocks.md): blocks of padded structs: permutes and lane groups, the per-CPU gates (Ice
  Lake), uninitialized allocation, reservations, the scalar block reads and writes (`BlockWaypoint`).
- [vectors-copies.md](vectors-copies.md): copies: the one ladder of every copy (`NinoUnsafe.Copy`), short copies and
  what a call of it costs, long copies by width and destination, `BitArray`, sequences, byte writers, the masked copy
  (`NinoMask`).
- [vectors-strings.md](vectors-strings.md): strings: Latin-1 comparison, widening and narrowing, UTF-8 and UTF-16
  payloads.
- [vectors-collections.md](vectors-collections.md): `SortedList` ordered keys and split, pair interleave,
  `PriorityQueue` heap checks.
- [vectors-multidim.md](vectors-multidim.md): multidimensional arrays: heavy reads, headers and shape checks.

Platform scope: a bullet that names a GitHub runner run (or "runners") was measured on every runner CPU. The others
were timed on a local Apple M4 (Arm64, default JIT) or, where they say so, on an emulated x64 AVX2 guest; their x64
evidence is listings only (Crossgen2, cross-JIT), and the rules lists mark them "M4". Measure on native x64 before
carrying such a threshold or verdict there (`benchmark`).

Contents: [Rules](#rules), [SIMD dispatch](#simd-dispatch), [Bounds checks](#bounds-checks), [Reusing a length
proof](#reusing-a-length-proof), [Vector loops](#vector-loops).

## Rules

- Keep SIMD capabilities and CPU policy in `NinoSimd`; dispatch 512, then 256, then 128, then scalar with foldable
  checks; audit the dispatch with every loop it reaches before calling a width covered.
- Write a kernel over whole vectors as a policy of one of the two drivers, never as a loop of its own: a run whose
  bytes stay in place (copied, masked, cleared by a flag, checked) is a step and a mode of `NinoVectorPass`
  (`Internal/Simd`; vectors-copies.md), values whose bytes move are groups of `NinoGroupPass` (`Internal/Blocks`;
  vectors-blocks.md). The driver owns the end by a count, the short runs, the last vector, the aligned side and the
  tables in registers. The width is a type parameter (`INinoVectors<TVector>`: `NinoVectors128/256/512`,
  `NinoVectors` for `Vector<byte>` in the netstandard builds); add an operation there only when it is the same per
  width for every kernel, and keep a kernel whose per-width work is its own (Latin-1 widening compares) in structs of
  its own. Why: the loop over a run in place was written out about fourteen times and the one over groups about nine
  times, each with its own ends, and a fix or a gain reached one of them. Evidence (#587, M4, .NET 11): with policies
  the writes stayed level, 1,000 `Guid?` read into storage in use took 0.91, 1,000 `long?` 0.93 and 100 `bool?` 0.58
  of the time before, and `Nino.Core` lost about 2,850 lines.
- Fold what a policy does not need out of the loop with constants the JIT knows while it reads the IL (the size of an
  empty traits struct, `typeof(TMode) == typeof(...)`, `X.IsSupported`; never a property of the policy,
  [jit.md](jit.md), "Startup"), and read the listing of each instance: a mode that costs the plain copy an instruction
  a round is not free. The driver's rounds are 12 to 13 instructions for four masked vectors on x64 AVX2 where the loop
  written out had 12.
  - Compare the listings of every case, method by method, after a change to the driver for one step: the tests see the
    same bytes, and a count of calls and stack accesses the same method. Loading a round first for one step (`Ahead`, a
    property) took the memory operand from the `vpor` and `vpand` of all others: x64 folds a load into its use only
    where the test around it is gone when the JIT reads the IL, so the check of bools and of values had four
    instructions more a round and the write of padded structs two to four. The size of the traits beside the property in
    the `if` brought them back (`NinoPairPass.One`; #587, listings of the 5,100 methods of the benchmark's cases).
    On Arm64 not every difference that repeats is the source's: the JIT makes the address of one class's state from
    another's within 4 KB of it (`add x0, x24, #0xC50`, then `ldapr`), so a build with more types moves the code of
    others. Dump both sides with `DOTNET_JitConstCSE=1`, which keeps such addresses apart: 47 methods differed in every
    pair of two dumps a side without it and 4 with it, three of them the change's own and one a `switch` whose jump
    offsets had moved.
- Index through a ref to the first element and `Unsafe.Add` behind the one length check that makes it safe; validate a
  pooled array's exact element type through a span before storing through a byref.
- Reuse a length proof already made (fixed-stride arrays, lists opened at the exact count, the nullable reader,
  `Memory<T>`, queue and stack backing arrays, multidimensional shapes) instead of comparing again (M4).
- Bump `ref` cursors and count down, with everything loop-invariant hoisted. Several loops measured otherwise and keep
  an index: the scalar masked copy (vectors-copies.md), the `SortedList` reuse split and the narrow zip loop
  (vectors-collections.md), the `BlockWaypoint` write countdown (vectors-blocks.md).
- On Arm64 take the `Vector128` parts of wider vectors out of the loop, keep hot state in registers and build `tbl`
  tuples from loads made once per iteration.
- Load and store `Vector<T>` in the netstandard builds with `Unsafe.As`, never `ReadUnaligned`/`WriteUnaligned`.

## SIMD dispatch

- Keep shared managed SIMD capabilities and CPU policy in `Nino.Core/Internal/Simd/NinoSimd.cs`. At kernels with
  equivalent implementations, check 512, then 256, then 128, then scalar. Use inlinable capability checks so the JIT
  can discard unsupported widths. Keep each kernel’s length, alignment, exact ISA requirements and tail beside its
  loop. Unity and WebGL register function pointers through `NinoKernels`; `Internal/Simd/NinoKernelHook.cs` owns their
  dispatch. Generated formatters call Core entry points and leave ISA selection to the runtime. Keep the complete text
  SIMD entry and loop in `NinoSimd.Latin1.cs`, `NinoSimd.Latin1.Legacy.cs` or `NinoSimd.Utf8.cs`, so the exact ISA guard
  can fold in Tier 0.
  Leave string headers, scalar handling and the legacy native hook ordering in `NinoStrings`. Moving the guarded
  methods preserved the sampled Arm64 code sizes and the aligned fallback timings (`2a596daf`).
- Audit the dispatch and every reachable loop together: a 128-bit tail, mask seed or Arm64-only helper does not
  establish the width of the whole operation. Conversely, `System.Numerics.Vector<T>` does not establish an explicit
  512-bit path. The November 11 audit after `ed6b9311` found managed 512/256/128 paths for nullable bool slots, flag
  validation, long Latin-1 text and packed pair interleaving. Short Latin-1 reuse now has dedicated 512/256-bit
  adapters (the short-text entry in [vectors-strings.md](vectors-strings.md)), and the value checks run at every width
  through `NinoCheckPass`, and pairs of one size zip and unzip at every width (`NinoSimd.MoveGroups`); outstanding width
  work remains in ordered-key validation (`NinoTreeInput<T>.CheckVectors`, Arm64-only `SplitOrderedPairs`) and Burst's
  text loops. Keep those findings open until their actual entry points, exact ISA guards and tails have been implemented
  and checked; never report all SIMD covered from one widened kernel.

## Bounds checks

- Index an array or span on a hot path through a ref to its first element and `Unsafe.Add`, never `a[i]` or `span[i]`:
  take `ref MemoryMarshal.GetReference(span)` or `ref NinoUnsafe.GetArrayDataReference(array)` once (the wrapper
  covers netstandard2.1, which lacks `MemoryMarshal.GetArrayDataReference`; on Mono a `ReadOnlySpan` indexer call
  also fails outright, `platforms`), check the length once against what the
  loop will touch, then walk with `Unsafe.Add(ref first, i)` or a bumped cursor. Why: the JIT removes a check only
  when it can prove `i < Length` (a `for` over `0..Length` of the same local); anything else (two arrays, an index
  from the data, a count read earlier, `i + 1`) leaves a compare and a `CORINFO_HELP_RNGCHKFAIL` call per access, and
  the throw block also costs the method its inlining budget. On IL2CPP the gain is larger: it emits its own check on
  every array access unless the project turns it off, and `Unsafe.Add` has none.
- The one check you keep is what makes it safe: on a read path it is the length check against the bytes left
  (`audit-security`), and every `Unsafe.Add` must stay inside what that check covered. Never `ref array[0]` (throws on
  an empty array, and is a bounds check itself); `GetReference` of an empty span is a valid ref that must not be read.
  `ref span.GetPinnableReference()` is the same as `GetReference` but returns a null ref for an empty span: use it
  only with `fixed`.
- Find the checks left: `CORINFO_HELP_RNGCHKFAIL` in the Tier1 listing (`runtimes/csharp/benchmarks/asm/asm.py dump --asm FILE`), counted
  per method; a hot method with one in its loop is a finding, one on a cold path out of line is not.
- Validate a pooled reference array's exact element type with a writable span before obtaining a byref for stores. The
  shared pool checks the returned array's length, and its API expects clients to return their own rentals. In the
  dictionary refill probe, a checked span or its first ref removed the array-store helper and helped 17 string-key
  pairs, but the larger cases stayed on par and the formatter's machine code grew.
- Go, Rust and TypeScript: `optimize-runtimes`, references/blocks.md.

## Reusing a length proof

- Reuse a length check that already proved a fixed-stride payload fits (and opened a destination of exactly that
  count) instead of comparing again before reading it; keep every check that validates content (presence flags,
  bools). M4 timings and offline x64 listings; no x64 throughput was measured.
  - Recheck fixed-stride array reads before bypassing the second bounds check. The length check already proves the
    block fits before allocation, so an array-only probe advanced the reader without repeating the comparison. The
    span-read IL grew from 252 to 255 bytes plus a helper. Arm64 Tier 1 caller code fell from 644 to 620 bytes, and
    offline optimized x64 from 1,071 to 1,017. At offset 1, the 65-item SIMD case was 1.8–5.9% slower in four
    follow-up rounds, while the byte-identical A/A control ranged from 2.8% faster to 9.8% slower. With intrinsics
    disabled it stayed within 1%. The one-item and 1,700-item results varied. Wire, dirty-padding, truncation and
    invalid-bool checks passed at offsets 0, 1 and 7, with 0 B allocated per read. Pin the probe arrays and select
    actual input and output alignments before comparing SIMD timing. `Lanes` matched after normalizing addresses at
    both output alignments. At output alignment zero and input offset one, the four rounds improved 4.2–9.7%; the
    other offsets and output alignment eight were mixed. The original slowdown did not reproduce. Retain the
    array-only path. All Core targets built and 106/107 targeted tests passed on .NET 8/10 with and without hardware
    intrinsics (`b9f1a4be`).
  - A list opened at the exact validated count can use the same path. The reused-list Arm64 hot branch already folded
    the duplicate comparison and the Tier 1 caller stayed at 1,216 bytes. Offline x64 shrank from 1,446 to 1,392, with
    unchanged formatter IL. Pinned-alignment A/B and byte-identical A/A both varied across four rounds, with 0 B
    allocated. Wire output matched at offsets 0, 1 and 7, and 111/112 targeted tests passed on .NET 8/10 with and
    without hardware intrinsics (`d3a36d9a`).
  - Use the same proof for the shared nullable array/list reader. Every caller checks the whole wire stride and opens
    a destination of that exact count. Reuse the byte count for advancing and copying, and keep the presence-flag
    checks. The helper went from 169 to 163 IL bytes. For `int?` and `bool?`, Arm64 FullOpts went from 192/248 to
    148/212 bytes, and x64 cross-JIT from 405/283 to 389/261. Local reuse stayed at 0 B with no repeatable timing
    change against the duplicate baseline, including the 64 KiB boundary. Wire, truncation and invalid-flag checks
    matched at aligned and unaligned offsets.
  - Apply the same rule to `Memory<T>` after the exact-length check and the growing fallback. In the aligned
    reused-memory probe the Arm64 Tier 1 entry went from 828 to 812 bytes and the formatter from 768 to 756. Offline
    x64 formatter code went from 1,015 to 975, and formatter IL stayed at 83 bytes. Four A/B and A/A rounds varied,
    with 0 B allocated and byte-identical writes at offsets 0, 1 and 7. The 98/99 targeted tests passed on .NET 8/10
    with hardware intrinsics on and off (`c82748e0`).
  - For queue and stack backing-array reads, reuse both the capacity proof and the fixed-stride length validation.
    Removing only the payload comparison repeatedly slowed 65 items in the first aligned probe. Creating the span from
    its validated ref and length brought both 65-item timings back within the variable A/A range. Arm64 Tier 1 callers
    shrank by 44 bytes each and offline x64 `ReadInto` went from 780 to 686 bytes. IL went from 127 to 130 bytes. Wire
    bytes matched at offsets 0, 1 and 7, allocations were 0 B, and 111/112 targeted tests passed on .NET 8/10 with
    intrinsics on and off (`ef43854c`).
  - Reuse the shape validation for 2D, 3D and 4D fixed-stride array reads, updating the generator template and
    checked-in output together. In the aligned 2D probe the formatter went from 181 to 182 IL bytes, 1,176 to 1,164
    Arm64 Tier 1 bytes, and 973 to 926 offline x64 bytes. Four A/B and A/A rounds varied, all writes matched at
    offsets 0, 1 and 7, and reads allocated 0 B. The 87 targeted tests passed on each of .NET 8 and 10 with intrinsics
    on and off (`1c1e62df`).

## Vector loops

- Bump `ref` cursors and count down (`at = ref Unsafe.Add(ref at, step)`, `while (--n != 0)`), never `(nuint)i * size`
  per iteration; take everything that does not change per iteration (masks, indices) out of the loop into locals.
  Scalar tails too: `NinoBlockCollections.WriteEach`'s per-value loop with an index scaled twice per value wrote 1,000
  dictionary entries in 658 ns without hardware intrinsics, with cursors 393 (main's per-entry loop: 399).
- End a run with the vectors that have the rest, not with a whole round (the last two of a round for a rest of up to
  two; a run of up to four vectors from both ends without a loop), and judge short runs with lengths no predictor
  learns. Evidence (M4, .NET 11, cycles of eight masked writes, main → a whole last round → now): 5 structs of 20 bytes
  349 → 349 → 270, 3 and 5 of 40 bytes 422 → 356 → 259 and 508 → 424 → 330; 1 to 8 structs of 20 bytes at random 468 →
  301 → 256. What did not gain: the last round through the loop again (100 `bool?` 160 → 169), a virtual call instead
  of two inlined vectors (padded runs of 17 to 32 bytes 3 cycles more a write), tables loaded per vector (2.5 to 3
  cycles more a write of 33 to 64 bytes), and fewer instructions bought with one more overlapping store (#587).
- On Arm64 (and anywhere without AVX-512) `Vector512<T>` and `Vector256<T>` are structs of 16-byte vectors: passed
  into an inlined loop body they are copied through the stack every iteration. Take their `Vector128` parts out once,
  before the loop, and pass those.
- ARM64 is a load/store architecture: what x64 does in one instruction on memory is a load, an operation and a store
  there, and 64-bit constants and addresses take several instructions. Keep hot state in registers.
- Arm64 `tbl` with two to four table registers needs consecutive registers: build the tuples from loads made once per
  iteration, before any lookup (`(w0, w1)`, `(w1, w2)`), never from per-lookup loads, or the JIT adds `mov`s. Each
  table register is a micro-op on Neoverse cores: give each lookup only the registers its bytes come from (the plan's
  `Cost`, `NinoLanes`), and store only the bytes the values fill; check each shape, as types that compile to the
  same code can differ by the data (`(byte, int)` took twice as long as `(short, int)`).
  - Load the whole round first where the loop is written over pairs of vectors too (`NinoRoundPass.Ahead`), and count
    the `mov v` of an Arm64 loop even when a Mac shows no loss: a vector move takes one of Neoverse-N2's two vector
    pipes, an M4 has four. Evidence (#587): loaded pair by pair between the lookups, a round of the `Guid?` write had 6
    moves in 26 instructions, one of `decimal?` 3 in 17; on N2 they took 1.31 and 1.24 times the time of the loops
    before (run 52664430690), on the M4 0.89 and 0.99 of the cycles. Loaded first, with one lookup less, 20 and 14
    instructions and no move: 7.5 and 4.5 cycles a round in llvm-mca's N2 model against 10.5 and 6.0, the loops before
    #587 8.0 and 4.5; N2 took 0.81 and 0.75 of the time of those for 1,000 slots (run 52863386257). A write whose
    vectors share one table loads all four first and stores all four last as well, a read does not
    (`NinoRoundPass.Four`, [vectors-nullable.md](vectors-nullable.md), "On Arm64 multiply by the flag").
  - Keep the windows of different lookups from lying exactly 16 bytes apart (`NinoLanes.Spread` moves one of them by a
    byte). Why: two loads right before the lookup that takes both get registers in a row, but the JIT moves a load up
    beside an earlier one 16 bytes before it, as for an `ldp`, even where no `ldp` can name the place, and then copies
    registers. Packed writes are full of such pairs: a vector's last window ends with its last byte, and the next one's
    first window begins with the byte after it. Evidence (#587, Tier1 listings): seven `KeyValuePair<int, (int, bool)>`
    a round took 23 instructions with 5 moves in the loops before #587, 22 with 3 after, 18 with none so; the entries of
    a `Dictionary<int, double>` lost their one. Neoverse-V3 wrote 1,000 of those pairs in 251 ns with five moves a round
    and in 224 with three (run 53070754226); none owes its run. Of 1,874 block shapes 330 had such a pair and 3 have one
    now, at no load more. Moving every window by a fixed rule (in `NinoLanes.Cover`) lost: it left 9 to 45 and cost 25
    to 27 shapes a load, or 13 to 30 an `ldp`.
  - Count a round's `mul`s and its lookups in two registers for Neoverse-V3 in the nullable loops, not llvm-mca's
    cycles. The times of six of them in run 52979455155 fit, within 1 %, about 0.5 cycles for a vector loaded and
    stored, 0.2 for a `tbl` of one register, 0.6 for one of two and 0.44 for a `mul` (at the 2.96 GHz a plain copy
    suggests). llvm-mca prices both lookups alike and reads those loops 1.2 to 1.8 times too fast. Do not carry the 0.6
    over to the block writes: two `Waypoint`s, three loads, two such lookups and an `stp`, took 0.53 ns there, by these
    prices 0.74 (vectors-blocks.md, "Count three for each store instruction", has the prices that fit those).
- Give an operation whose two results share their work both results at once (`out low, out high`): as two methods that
  each did both AVX2 unpacks, a pair zip relied on the JIT to join them and kept two register copies a round (14
  instructions against 12, `INinoVectors.Zip`, #587).
- Write a 32-byte constant as four numbers. `Vector256.Create(half, half)` over two 16-byte constants was put together
  again every round, with two `vinsertf128` and a stack reload for each shuffle (22 instructions and 4 stack accesses a
  round against 14 and 0, #587).
- Join two 32-byte loads with `low.ToVector512Unsafe().WithUpper(high)`, never `Vector512.Create(low, high)`: in the
  x64 CoreLib of .NET 10 (and 12 alpha) that writes both halves into an uninitialized local, which the JIT keeps on the
  stack over a loop: a load, two inserts and a store a round, each round waiting for the one before. The 64-byte
  `DateTimeOffset` read had it: 28 instructions and four stack accesses for eight values, now 20 and none (crossgen2
  against the linux-x64 CoreLib, not yet timed on AVX-512; #587). `Vector256.Create(low, high)` is one `vinserti128`.
- Load and store a `Vector<T>` in the netstandard builds with `Unsafe.As<byte, Vector<T>>(ref at)` (plain `ldobj` /
  `stobj`), never `Unsafe.ReadUnaligned` / `WriteUnaligned`: classic Mono compiles the `unaligned.` prefix on a struct
  wider than its inline-copy limit to a call to memcpy through a stack slot (`mini_emit_memory_load` in
  mono/mini/memory-access.c), and plain ones to `movups`. RyuJIT never assumes a vector aligned, so its code is the
  same. Evidence: the masked copy on Mono 6.8 serialized 1,000 padded structs in 36 to 40 µs with
  `ReadUnaligned`, 8.4 to 9.2 with `Unsafe.As` (11.8 to 13.4 with ulongs); its .NET 10 listings (netstandard2.0 and
  net10.0 builds) were identical. Which `Vector<T>` operations Mono accelerates at all is `platforms`.
