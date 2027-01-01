# Bounds checks and blocks of fixed-size values (Go, Rust, TypeScript)

Part of the `optimize-runtimes` skill: one bounds check per run in each language, Rust's fixed-size block path,
and Go's checks over blocks of range-limited values and bools. Read it before writing a loop over elements or a
value check in a runtime or a template.

## Bounds checks

- Go has no unchecked access outside `unsafe`; slice once and index with constants
  (`d := dst[j : j+4 : j+4]; d[0] = ...`, `_ = b[n-1]`), checked with `go build -gcflags=-d=ssa/check_bce/debug=1`.
  Rust keeps `unsafe` in `src/simd.rs`: take a fixed array (`r.array::<N>()`, `try_into`, `chunks_exact`) so one
  check covers a run. TypeScript: index typed arrays inside a loop whose bound is the array's `length`, read multi-byte
  values through one `DataView` call, not byte by byte.
- Let a plain raw struct (no padding, no bool, nothing in it to check) join the run of fixed-size members beside it in
  nino-gen's Go (`GoRawBlock.Plain`): `FixedClass` (int, Vector3, long, Guid) is one `Take(40)` and one `Extend(40)`,
  where it was three of each. 83 of the 84 raw struct members of the benchmark model have such a neighbor. A read
  that ends in the run is then reported at the run's start, not at the member. Together with the next rule, in
  cycles: `FixedClass` -15 % to write and -19 % to read, `FixedClasses` -41 and -21 %, `PolymorphicFooArray` -56 and
  -33 % (local Apple M4, go 1.26.7, GC off; not yet on runners).
- Show Go's compiler a small constant length before `clear` or `copy`: `clear(b)` of a slice whose length it does not
  know is a call of `runtime.memclrNoHeapPointers` even for 12 bytes, and behind `len(b) == n` with a constant `n` it is
  one or two stores (`Writer.ExtendZero`; nino-gen passes constants).
- Test bytes that must be zero in words in TypeScript where their offset and size are multiples of four
  (`Reader.nullablePresentAt`): byte by byte, at 16 instructions each, that was half the time of reading an `int?[]`.
  The first word has to be 0 or 1 (the presence byte with zeros above it), each one after it, up to the value or, where
  that is absent, to the slot's end, 0. Arrays of 1,000 read in 50 % less time for `int?`, 36 % for `long?`, 34 % for
  `Vector3?` and 38 % for raw structs with nullable fields (local Apple M4, Node 22; not yet on runners).

## Fixed-size blocks in Rust

- Write fixed-size Rust sets through `extend_fixed_iter`, reserving the count and payload together in iteration order.
  In runtime A/B 44329792122, the median write time for 1,000 `i32` hash-set elements fell 33–43 % across EPYC
  7763, 9V74, 9V45 and Xeon 8573C, and 58 % on Neoverse-N2. The GUID hash-set case fell 26–44 % on the same
  x64 CPUs and 58 % on Neoverse-N2. The ordered `i32` case fell 37 % on Neoverse-N2 and ranged from on par
  to 20 % lower on x64. The comparison used the same block benchmark harness on both sides.

- In Rust, give every fixed-size shape `FIXED_SIZE` with `decode_fixed` / `encode_fixed` and let `read_fixed` /
  `extend_fixed` run it over `chunks_exact`; write no shuffle kernel. LLVM already turns a block whose wire bytes
  equal its memory ((i32, i32), a raw struct, a derived plain `{i32, f32}`) into vector copies (`vmovups ymm` on
  AVX2, `movups` on baseline x86-64, `ldp`/`stp q` on aarch64), and a padded or mixed shape into one bounds check
  and a scalar loop (writes unrolled 4x) that is store-bound, so a gather would not pay. What was missing was the
  block path itself: derived plain structs (derive and nino-gen) had no `FIXED_SIZE`, and giving them one took
  `Vec<{i32, f32}>` 80-91 % and `Vec<{i64, bool, i32}>` 61-88 % faster on every runner CPU (runtime A/B run
  40868354821). Keep tuples on their own macro and `bool::decode_fixed` as `match`: routing tuples through
  `decode_member` and testing a bool as `b <= 1` made `(i64, bool)` reads 2-29 % slower (Xeon 8573C +29 %, EPYC 7763
  +11 %, run 40829803604); with both kept, tuples were on par.
- Store a fixed-size value's bytes into `encode_fixed` / `encode_raw`'s slice a register at a time (`store_words` in
  `types.rs`: eight bytes a copy), never as one copy wider than a register, and test the bytes that must be zero by
  ORing each run whole, never through `iter().chain().any()`. `extend_fixed` encodes each element into a buffer on
  the stack and copies it out; LLVM drops the buffer only when every store into it is a legal integer, so a `Guid`
  (`[u8; 16]`, one 16-byte copy) at offset 4 of a `Guid?` slot or 16 of a `NinoNullable<Guid>` stayed in memory and
  the copy out, split at other offsets, waited on store forwarding for every element (the listing: `movups %xmm,
  3(%rsp)` then `movaps (%rsp)` and `movl 15(%rsp)`). Local Xeon, 10,000 elements, `--bench blocks` (a decision
  only, never published): writing `Vec<NullableSlot<Guid>>` 75 µs to 10.2 µs, `Vec<NinoNullable<Guid>>` 75 µs to
  13.4 µs, plain `Vec<Guid>` unchanged; reading `Vec<NinoNullable<Guid>>` 68 µs to 24 µs and
  `Vec<NinoNullable<i32>>` 20 µs to 11.7 µs with the ORed check. Zeroing each element in place instead of the stack
  buffer (`write_bytes`, then encode into the room) fixed the Guid but wrote `NullableSlot<i32>` 30 %,
  `NullableSlot<i64>` 43 % and `NullableSlot<Decimal>` 64 % slower: not kept. This is what let `RawNullables<T>` go:
  `Vec<NullableSlot<T>>` on the block path reads i32, i64 and Guid slots 1.5, 2.3 and 5 times as fast as its
  per-element loop did and writes them as fast or faster.

## Checking blocks in Go

- Reserve one checked block for fixed-width Go containers. Use constant wire offsets for padded primitive pairs
  and copy compatible primitive grids as blocks. In runtime A/B
  [44339615693](https://github.com/JasonXuDeveloper/Nino/actions/runs/44339615693), padded-pair read times fell
  66–75 % on the measured x64 CPUs and 72 % on Neoverse-N2. Byte-grid writes fell 92–96 % on both architectures.
  Fixed DateTimeOffset sequence writes fell 52–59 % on x64 and 47 % on Neoverse-N2.
- Encode fixed map entries through their addresses. In the original fixed-stride loop the x64 GUID entry value
  crossed two stack temporaries. The address loop reduced ten `MOVUPS` per entry to two, with the stride guard
  intact. In [44347813411](https://github.com/JasonXuDeveloper/Nino/actions/runs/44347813411) the revised GUID map
  write took 82–85 % less time on x64 and 81 % less on Neoverse-N2. The revised map read took 52–54 % less on
  x64 and 45 % less on Neoverse-N2.
- Keep generated raw fallback loops on direct codecs after the raw-memory attempt. In the
  [prepared-key follow-up](https://github.com/JasonXuDeveloper/Nino/actions/runs/44451141322) both native
  listings call `repeatedBits` directly for padded primitive pairs. The eight-pair read was on par on
  EPYC and Neoverse-N2. Its Xeon 6973P-C sample took 9 % less time, with no same-CPU control.

- Check a block of range-limited 8- or 16-byte values four a step with one compare each (`w[0].Valid() && ... &&
  w[3].Valid()`, then the failing step value by value), each `Valid` a single compare (a signed range from 0 as
  unsigned; a Decimal's flags without the sign, rotated by 16 bits, `<= 28`). Writing 1000 values (runtime A/B runs
  40822228516, 40864042296, 40868383597; floors within 3 %): DateTime 29-38 % faster on every CPU, Decimal 2-24 %,
  TimeOnly up to 26 % (ae414a0). Branch-free forms were slower than the branchy loop on a local Xeon and were not
  kept: `x | (max - x)` sign tests in four accumulators (+5 to +25 %), `max()` through CMOV (+10 %), an OR of all
  values compared once (exact only when the values share a range; twice the time on random dates). Keep 4-byte
  values (DateOnly) one at a time: four compare-branches a step wrote 19 % slower on Xeon 8370C (two rounds, 21 %
  faster on Neoverse-N2), and two words of two lanes with one branch (top bit, or the rest plus `2^31-1-Max` reaching
  it) 8-19 % slower on Xeon 8370C, EPYC 7763 and 9V74.
- Give each type's check over a block a non-generic function of its own (`//go:noinline`), called from the generic
  helper's type switch: inlined into `invalidAt[T]`, every instantiation (one per GC shape) compiled all four loops,
  and the DateOnly loop, its instructions unchanged, moved to an address that ran it 6.8 % slower on Neoverse-N2
  (run 40925188020; out of line, 3.2 % faster, run 40934073630).
- Read a byte at a fixed offset of each element (the bools of raw structs, `rawBools`) four elements a step into four
  accumulators through `unsafe.Add` on the slice's pointer, adding only in-range offsets (a pointer past the end
  fails `-race`'s checkptr): raw structs of 8 bytes with a bool 26-38 % faster writing and 4-14 % reading. A mask of
  eight elements ANDed a word at a time (as `clearPads`) was 2-6 times slower locally for one or three bools.
- Copy UTF-16 units as memory on little-endian hosts (`Reader.UTF16`, `Writer.UTF16`): wide text 60-63 % faster to
  read and 92-96 % to write; narrowing Latin-1 four units a word 40-64 % faster to write. Widening Latin-1 four bytes
  a word on read (`load32`, `widen`, `store64` into a fresh slice) was slower than the byte loop: +86 % on EPYC 7763,
  +56 % on Xeon 6973P, +10 % on Neoverse-N2 (run 40822228516); the byte loop stays.

## Byte block copies

- Confirm copy microbenchmarks in the codec that allocates or reuses the real buffer. Runtime A/B
  [44339615693](https://github.com/JasonXuDeveloper/Nino/actions/runs/44339615693) probed disjoint copies with
  rotated buffers, including a destination offset of four bytes. Go's candidate lowered the Neoverse-N2 time
  by 10–33 % at 2–4 KiB but raised it by 21 % at 256 KiB with that offset. On the x64 runners it lowered the
  hot 1 MiB time by 20–44 %, while the 2–4 KiB results varied by CPU and alignment.
  Keep Go's built-in copy in `Reader.ByteArray`. The Arm64 candidate for fresh 2–4 KiB reads took 5–9 %
  longer with a hot input and 24–26 % longer with a 64 MiB source rotation on Neoverse-N2
  ([44347813411](https://github.com/JasonXuDeveloper/Nino/actions/runs/44347813411), `DeserializeExact`).
  The 128-byte fallback control also took 30 % longer.
  The [1 MiB end-to-end x64 follow-up](https://github.com/JasonXuDeveloper/Nino/actions/runs/44451141322)
  ran the AVX2 candidate through the same fresh `Reader.ByteArray` read. With a 64 MiB source rotation,
  median time rose 17 % on Xeon 6975P-C, 39 % on EPYC 9V45 and 122 % on EPYC 7763. The hot 7763 row
  rose 21 %. The same-revision 9V45 rotation moved 1.5 %. The other two x64 CPU models did not occur
  in the floor jobs. The standard path compiles the allocation and copy to `runtime.makeslicecopy`.
  Keep it for megabyte reads as well.
- Compare Rust's standard copy under the default loader and with
  `GLIBC_TUNABLES=glibc.cpu.x86_rep_movsb_threshold=2112`. In the same run, forcing the historical lower
  threshold made the unaligned 2,113-byte standard copy 7.1× its default time on EPYC 7763 and 5.8× on 9V74.
  AVX2 took about 13–15 % of that tuned time. With the default loader the custom vectors had mixed x64 results
  and the unaligned NEON copies cost 15–25 % more through 64 KiB. The lower threshold reproduces the AMD
  `rep movsb` transition. The current loader still has its own upper stop threshold, so the 1 MiB row does
  not reproduce every historical glibc configuration.
  In real Rust codecs ([44347813411](https://github.com/JasonXuDeveloper/Nino/actions/runs/44347813411)),
  the scoped AVX2 candidate lowered reused writes by 14–33 % at 2,113 and 4,096 bytes on EPYC with the
  forced threshold. The 2,113-byte writes also fell 9–10 % under the default loader on EPYC 7763 and 9V74.
  Ordinary read measurements shifted by about 25–30 % even with the same revision on both sides.
- Keep Rust's standard counted byte copy. A write-only AVX2 candidate gated to AMD family 19h
  ([44443778134](https://github.com/JasonXuDeveloper/Nino/actions/runs/44443778134)) lowered reused
  2,113-byte writes by 31 % on EPYC 7763 and 19 % on 9V74 with the forced historical glibc threshold.
  At 4,096 bytes the apparent gains were 30 % and 26 %, while the same-revision floors themselves
  moved 27 % and 17 % lower by median. With the default loader, the 2,113-byte case improved 13 % on
  9V74 and was on par on 7763. The 4,096-byte 9V45 control took 19 % longer, with no matching same-CPU
  floor. The 2,113-byte legacy gain is repeatable. Evidence for the full range and fallback remains
  inconclusive. A separate [mixed workload](https://github.com/JasonXuDeveloper/Nino/actions/runs/44447481096)
  varied source alignment and payload lengths from 2,113 to 4,096 bytes. The measured AMD writers
  stayed on par under the default loader. Under the forced threshold, EPYC 9V74 fresh and reused times
  fell 9 % and 18 %, respectively, with overlapping same-revision controls that fell 12 % for both.
  Keep the standard writer. Do not infer the effective threshold from the glibc version alone. The
  [glibc 2.39 stable branch](https://sourceware.org/pipermail/glibc-cvs/2024q2/084781.html) backported the
  AMD change, as did [RHEL 9.5](https://docs.redhat.com/en-us/documentation/red_hat_enterprise_linux/9/pdf/9.5_release_notes/Red_Hat_Enterprise_Linux-9-9.5_Release_Notes-en-US.pdf).
- Keep `TypedArray.set` for ordinary TypeScript buffers. In 44339615693, copying through Wasm memory with both
  staging copies took 82–339 % more time than `TypedArray.set` across the default and historical threshold
  runs. For views already backed by Wasm memory, `memory.copy` varied from 8 % lower to 17 % higher by size and
  CPU. These views avoid the staging cost and are timed separately from ordinary arrays.
- Fill a short array of a fixed length in place, in a loop, in TypeScript, and copy as a block only above 64 bytes.
  Why: V8 keeps typed arrays of up to 64 bytes on its heap, and touching `.buffer` moves them off it (`InlineLength` in
  `TypeScriptTarget.Shapes.cs`; #617).
- Expect Rust's `Default` for arrays, and serde's impls, to end at 32 values, and `core::array::try_from_fn` to be
  unstable: a generated type with a longer array writes its `Default` and uses `nino::serde_array`, and reading a
  `[T; N]` needs `T: Default` (#617).
- TypeScript: keep a NaN's bits in a short `float` or `double` array by asking once per array, not once per element:
  sum `value - value` over the elements (0 for every finite number), and copy the whole array as bytes when the sum is
  not 0 (a NaN or an infinity). V8 may quiet a signalling NaN it moves through a `number` (#400). The sum is within the
  spread of the plain loop for 2 to 16 elements; a branch per element took a quarter longer for 16 floats, and always
  copying (`slice`, or `set` through a scratch buffer) up to 2.8 times as long for the smallest (local Arm64, Node, a
  decision only).
