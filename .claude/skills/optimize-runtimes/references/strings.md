# Strings outside .NET

Part of the `optimize-runtimes` skill: the Rust AVX2, AVX-512 and NEON string kernels, the scalar decoders and how
to model them with llvm-mca before spending runner time, which texts and how much of one Go hands to its kernels and
its NEON steps for a run of 2- or 3-byte chars, and what was tried in TypeScript. Read it before touching
`strings_wire`, `simd.rs`, a per-char loop, a string cache, `[NinoUtf8]` text or TypeScript's decimals.

- Keep sizing the Rust AVX2 writer's UTF-16 units by the longest char in the whole 32-byte window: sizing each
  16-byte half by its own longest char (test branch 907b0f7; a lane after a four-byte lead must then count for the
  next half too, `(three >> 16) | (four >> 14)`, or `"xxxxxxxxxxxxxx𐀀"` breaks) made text mixed/16 and /24 5.5 and
  6.6 % faster and strings-mixed-1000 2.3 % on EPYC 7763, but cyrillic/16 3.0 % slower (n=32, floor -0.3 %, runs
  40753062510 and 40756504471): the second computation costs more than it saves when both halves are alike.
- Hand the window a Latin-1 pass stopped at to the UTF-16 pass instead of loading it again. Rust AVX-512
  (`wide_avx512`, 4e5465d): strings-mixed-1000 serialize 8.8 % faster on EPYC 9V45 (n=20), 8.9 % on Xeon 8573C
  (n=14), 6.0 % on Xeon 8370C (n=9), 3.5 % on 9V74 (n=35); text of 16 chars 4-16 % faster, every class (runs
  40753062510, 40756504471, 40761692830).
- Rust Arm64 keeps scalar `short_wide_inline` for text up to 64 bytes: routing short non-ASCII text to `neon::wide`
  (test branch 0fced91, dda2c89; run 40734299173, n=15 on Neoverse-N2) made strings-mixed-1000 50 % slower, text
  mixed/16 112 %, cjk/16 75 %, cyrillic/16 18 % and latin1/16 9 %; only latin1/24 (-25 %) and cjk/24 (-12 %) gained. A
  16-byte port of `x86::wide_sse41` inlined in the list loop (`neon::wide16`, as x86's `strings_sse41`; test branch
  182d5123, round 103) was still 13.3 % slower on strings-mixed-1000 serialize on Neoverse-N2 (run 41189492851, n=10,
  floor -0.3 %). Why (llvm-mca 18, `-mcpu=neoverse-n2`, on the compiled loops): the scalar loop costs 2.5 cycles a
  Latin-1 char and 3.0-3.3 a UTF-16 one; a 16-byte window ~11-13 cycles of ASIMD throughput (two 128-bit pipes) plus a
  mask-to-offset chain (`umaxv`, `bits`' `uzp` ladder, `umov`, `ONES`) the next string's stores wait on, so a vector
  step wins only from ~32-48 chars a string. simdutf agrees: its UTF-8→UTF-16 `convert_valid` runs vectors only over
  80 bytes or more and leaves shorter input to scalar code. Before another vector attempt at short text on Arm64, model
  it against the scalar loop over the executed instruction stream (next bullet); the research is in the round's notes
  (arm-strings-research.md).
- Give each arm of a Rust per-char decoder its own end check and back edge, and read bytes as `i8` (ASCII `>= 0`, its
  unit the sign-extended byte; `& 0x1F`-style masks drop the sign bits; class bounds `-0x3C`, `-0x20`, `-0x10`). Why:
  one loop with if/else arms and a shared `p += k; if p == end` tail lets LLVM sink the increments into a phi of
  constants (`mov w, #k; add`) and turns `b < 0x80` into `ldrsb` + `and #0xff` + `tbz`: `short_wide_inline` took 9
  instructions an ASCII char and 15 a two-byte one on aarch64, now 6 and 11. Evidence (runtime A/B run 41206038132,
  Neoverse-N2, n=15, floors within 0.15 %): strings-mixed-1000 serialize -7.7 %, text write 16-24 chars -4 to -13.5 %,
  everything else on par. Modeled first, and the model ranked the candidates right: run the aarch64 build (musl,
  rust-lld) under `qemu-aarch64 -one-insn-per-tb -d nochain,exec`, map the PCs inside the function to `llvm-objdump`
  text, and give a window of that executed stream to `llvm-mca -mcpu=neoverse-n2 -iterations=1` (it then sees the
  loop-carried chains and the overlap between strings, which one loop body's block throughput does not; main
  modeled 29.5 cycles a mixed string against ~31-37 measured). It predicted -23 % for this change (7.7 % measured: a
  ceiling, not a forecast) and ruled out, before any runner time: an 8-byte ASCII shortcut sized by `trailing_zeros`
  of the high bits (simdutf's scalar shortcut made branch-free; +30 % modeled, the next char waits on load, rbit, clz
  and shift where a predicted branch makes it an add), a stack copy with a 0xFF sentinel to drop the end checks
  (+10 %, LLVM merged the tails again and added four induction variables), and Höhrmann/Wellons table decoders (a
  load on every char's chain). Scripts and numbers: round 104's notes (rust-scalar/research.md).
- Rust strings-mixed serialize trails rmp-serde on every CPU by design: the competitors copy UTF-8 with memcpy, and
  Nino's wire format is Latin-1 or UTF-16, so mixed text is transcoded. Narrow it in the kernels; do not expect to
  pass a copy.
- Hand Go's vector kernel the part of a text that surely fits and leave the rest to the loops (`widePart`,
  `latin1Parts`, `utf16Parts`), instead of calling it only where the whole text at its longest fits. Why: a kernel
  stores up to `wireSlack` (64) bytes past what it writes, while a writer's buffer grows by `stringSlack` (16), so a
  buffer reused for the same value ends a few bytes short (CjkString1000's at 6,038 bytes where 6,067 are wanted) and
  every such write went through the loops; a long read, whose string is allocated at its exact length, never reached
  the kernel. The kernel reads only the part it is given, so cut it at a char's start and never between the halves of
  a pair. Evidence (local M4, go 1.26.7, three alternating rounds of the string files alone),
  texts of 200 to 20,000 chars: reads take 61 to 81 % less time for Cyrillic, 67 to 76 % for CJK, 49 to 69 % for mixed
  text, 29 to 71 % for French, 17 to 59 % for English with one dash and 2 to 4 % for emoji; writes into a buffer as
  the runtime grows it take 22 to 74 % less (English within 5 %); buffers with room to spare and texts of 10 chars are
  level. On runners (run 52966128380) CJK text writes in 0.31 to 0.71 of the loops' time on x64 and reads in 0.45 to
  0.47 on Neoverse, where its writes lost until the kernel had a step for runs (next bullet). A short part loses on
  every CPU (the bullet after that).
- Model a kernel for Neoverse N2, V2 and V3 before it takes text from a loop: one that wins on an M4 can lose there.
  Why: an N2 has two vector pipes and a V3 four, so what counts is the vector instructions a char, not the chars a step.
  Go's NEON writer took 3-byte chars by its step for mixed text, 46 vector instructions for 16 bytes (5.3 chars), and
  once `widePart` gave it the text the loops had written, `CjkString32` wrote in 1.16 times their time on N2 and 1.36
  on V3, `CjkString1000` in 0.91 and 1.33 (run 52966128380), against 0.94 and 0.63 on an M4. The loop is what the
  kernel has to beat, in the buffer the benchmark hands it. The cure is a step for a run of chars of one length
  (`runsNEON`, asm/arm64.go; one frame, two bodies): for 3-byte chars `ld3` of 48 bytes, two `sri` that put the marks of
  a char's three bytes into one, `umaxp` to test them all, `st2` of 16 chars. That is 12 vector instructions, with no
  length to compute and the last step over the text's last 16 (or 8) chars; for 2-byte chars it is `ld2` of 32 bytes and
  11. On runners (run 53021626309, with the step for 3-byte chars alone) `CjkString32` writes in 0.71 of the loops' time
  on N2, `CjkString1000` in 0.15 and `CjkString100000` in 0.12, on EPYC and Xeon in 0.29 to 0.69. The executed stream's
  instructions, and its cycles on N2 / V2 / V3 by llvm-mca (23.1.2):

  | 3-byte chars | Go loop | mixed step | step for a run |
  |---|---|---|---|
  | instructions a step (vector ones) | 50 (0), 2 chars | 85 (46), 5.3 chars | 19 (12), 16 chars |
  | a char of a long text | 5.5 / 4.3 / 2.6 | 4.1 / 2.8 / 2.1 | 0.47 / 0.38 / 0.28 |
  | the same, a compare and its branch as one | 4.3 / 3.3 / 2.0 | 4.1 / 2.7 / 2.1 | 0.47 / 0.31 / 0.28 |
  | a write of 8 chars, the benchmark's buffer | 78 / 62 / 37 | 126 / 99 / 68 | left to the loop |
  | a write of 8 chars, room to spare | 78 / 62 / 37 | 89 / 70 / 50 | 58 / 47 / 28 |
  | a write of 32 chars, the benchmark's buffer | 213 / 165 / 99 | 244 / 181 / 125 | 134 / 108 / 64 |
  | a write of 200 chars, the benchmark's buffer | 912 / 700 / 429 | 922 / 635 / 471 | 191 / 152 / 100 |

  | 2-byte chars, no spaces | Go loop | mixed step | step for a run |
  |---|---|---|---|
  | instructions a step (vector ones) | 43 (0), 4 chars | 85 (46), 8 chars | 18 (11), 16 chars |
  | a char of a long text, a compare and its branch as one | 1.9 / 1.4 / 0.85 | 2.7 / 1.8 / 1.4 | 0.41 / 0.31 / 0.25 |
  | a write of 12 chars, room to spare | 65 / 52 / 31 | 94 / 71 / 51 | 62 / 51 / 31 |
  | a write of 30 chars, room to spare | 105 / 82 / 49 | 135 / 100 / 72 | 64 / 53 / 32 |

  In the listings, one of the mixed step's 46 loads the block, 18 check it (3 `ext`, 3 `tbl`), 10 find where its chars
  start (`shrn`, a move to a general register, then 10 scalar instructions to two lengths) and 17 build, pack and store
  the units (2 `zip`, 2 loads of a shuffle, 2 `tbl`); of the run's 12, five are the units (`ld3`, `ushr`, two `sli`,
  `st2`) and seven the checks (two `sri`, `eor`, `cmtst`, `orn`, `umaxp`, a move).

  llvm-mca counts a compare and its branch as two instructions where these cores run them as one: a scalar loop is
  better than it says, so model it both ways (the 0.91 and 1.33 of `CjkString1000` are nearer to the 0.96 and 1.03 with
  the two as one than to the 0.74 and 0.81 without), and ask for more of a margin than the model's error. It also lets
  calls in a row overlap, which those of the mixed step do not on runners: a step whose next load waits for a length
  out of the text's bytes costs what `-iterations=1` gives. Eight texts of 24 to 60 bytes took 1.05 to 1.09 times that
  on N2 and 0.89 to 1.05 on V3 (its clock taken from the loops), 1.2 to 1.5 times what many iterations gave; the loops
  and the step for a run took 0.98 to 1.12 times what many gave, once 1.25 (run 53027404208). On an M4
  (local, medians of 6, the kernel without and with the step) `CjkString32` writes in 43 and 28 ns, `CjkString1000` in
  485 and 82 ns, `CjkString100000` in 45.8 and 6.0 µs, and nine cases of other text in 0.98 to 1.03 of the time. What
  each part of it cost or saved:
  - Start a run on proof, never on one lead: six leads of 3 bytes or eight of 2 in a text's first block, or two blocks
    of 10 units (the fewest 32 bytes of text can have, so 3-byte chars alone). A step that fails is a mispredicted
    branch, and text with a space every few chars took 1.1 to 1.6 times as long on an M4 (Hindi, Korean, Vietnamese).
  - Expect a run of 3-byte chars in real text, and one of 2-byte chars in a benchmark's: Chinese, Japanese and Thai are
    written without spaces, while a Cyrillic, Greek, Hebrew or Arabic sentence has one every few letters and stays with
    the mixed step. One of 36 to 60 bytes takes 0.9 to 1.5 times the loops' cycles on N2 and 1.1 to 2.1 on V3 with it
    (llvm-mca, read as above), in a roomy buffer, as before the step for a run. Letters drawn at random
    (`BenchmarkWriteText`'s `cyrillic`) show the step for a run, its `russian` what a user gets.
  - Look for a run only at the start of a list's short strings. The test after every block and a loop end moved out of
    line cost `MixedStrings` 1.6 % more instructions and 3 % more cycles on an M4, for strings that are nearly over when
    it could say yes; without both the list kernel runs 1.4 % fewer instructions than before the step, and strings of 8
    CJK chars take 0.35 to 0.45 of their cycles.
  - Put all checks of a step into one vector and test it once: the marks by `sri`, the overlong forms by `cmtst` and
    `orn` into the same bytes, `umaxp`. A step takes 7.6 / 6.1 / 4.7 cycles so, 10.6 / 7.1 / 6.1 with compares and
    `uminv` for the marks and the overlong forms gathered in a register of their own.
  - Do not judge an M4 by `-mcpu=apple-m4`, which gives the mixed step 23 cycles where it takes 11: time it. And run
    Neoverse's stream where the code runs: the linux/arm64 test binary in unicorn on a Mac, `(*Writer).String` called
    with a text and a buffer, every instruction written out for llvm-mca (which leaves out mispredicted branches), the
    bytes and the stores past the buffer checked on the way.
- Set the least size of a text for a kernel by the script that gains least, on runners, never by a mean over scripts or
  on an M4 alone. Why: a call costs the same whatever the text, a part of one also a cut and the loops for the rest, and
  the Go loops write a 2-byte char in less than half the cycles of a 3-byte one. In a buffer with room for a text but
  not for the kernel's stores past it (`BenchmarkWriteText`, tight; run 53027404208, against the loops alone), parts
  from 16 bytes on made Cyrillic and Greek of 24 bytes take 1.35 to 1.44 times as long on EPYC 7763, 9V74 and Xeon
  8573C, of 48 bytes 1.12 to 1.29, and CJK of 24 bytes 1.22 to 1.37. Parts from 48 bytes on, where twelve scripts broke
  even in the mean on Arm64, made Cyrillic of 60 bytes take 1.68 times as long on N2 and 2.11 on V3, emoji 1.06 and
  1.43. So a part has 64 bytes at least (`wireMinPart`); on Arm64 one that is no run of 3-byte chars has 256, and emoji
  alone are left to the loops (`wirePart`: a V3 takes 10.3 ns for 16 bytes of them in the kernel, 9.0 in the loops).
  By llvm-mca every part taken then gains, in 21 kinds of text, but one of random letters of Cyrillic of some 80 bytes
  on Sapphire Rapids (1.2 times the loops' cycles, 1.1 at 96 bytes), and what is left to the loops takes 1.00 to 1.05
  of their time (not on runners yet). Hand over all that has the room: a part cut to whole blocks of 32 or 64 bytes
  took 0.71 of the loops' cycles for 0.64 (160 bytes of Cyrillic, Zen 3), 0.46 for 0.38 (Korean).
  - Leave the loops the shortest texts in roomy buffers too, a word or a name (`wireMinText`: 24 bytes on Arm64, 8 on
    x64). Cyrillic of 24 bytes took 1.84 times as long in the kernel as in the loops on N2 and 2.26 on V3 (same run,
    before its step for a run). On x64 the kernel takes 1.1 to 1.4 times the loops' cycles for 6 bytes (llvm-mca;
    Vietnamese 0.9), and Korean and Hindi gain from 10 on; on an M4 (local, thirteen kinds of text) 1.0 to 1.9 times
    their time for 6 bytes and 0.85 to 1.8 for 12, but CJK of 16 bytes 0.87 and emoji 0.70, which that size gives up.
    No least size serves the texts of 24 to 70 bytes that still lose in a roomy buffer on Neoverse, Russian, Greek,
    Arabic and emoji, as Polish and Vietnamese gain there: that takes a cheaper step for blocks of ASCII and 2-byte
    chars (some 23 vector instructions where the mixed one has 46; not built).
  - Do not give the kernel a scratch buffer for a short text and copy the result. With 3 ns for the copy on top of the
    roomy rows, Cyrillic of 24 / 36 / 48 / 60 bytes would take 1.15 / 1.08 / 1.03 / 0.86 of the loops' time on EPYC 7763
    and 1.05 / 1.21 / 1.14 / 0.92 on Xeon 8573C, emoji 1.4 to 1.8 on V3, and it needs a least size as well (an estimate
    from that run, not built).
  - Count what the test costs the texts that take neither path: nineteen instructions more in 315 made tight text of 24
    to 48 bytes take 1.01 to 1.05 times as long on N2 and V3 (same run). Test before the call of `widePart` (inside it,
    1.06 to 1.20 times the loops' cycles), compute nothing before the branch that needs it, and cut the buffer only
    where it grows. Seven are left on Arm64 and fourteen on x64, at most two cycles a call by llvm-mca; a text of 64
    bytes or more that `wirePart` leaves to the loops pays thirty on Arm64, 2 to 6 cycles of 67 to 238 (72 bytes). A
    test of one byte in front of it would take at most one cycle off, for 4 instructions more in CJK text: not kept.
- Time a change to Go's mixed NEON step in a process for each case, with text whose blocks differ and text whose blocks
  are all alike. Why: an M4 predicts the two lengths a block loads (`pairLen`), so a text of two or more equal blocks
  takes 8 to 10 ns less a call than one of unequal blocks, and several cases in one process gave the same code two
  times. Evidence (local M4, texts of 24 to 60 bytes, not landed): both lengths from one multiply of the mask's bits
  instead of the loads took 0.82 to 0.93 of the time in six kinds of text, but 1.20 to 1.63 where the blocks are alike.
- Check a long text for ASCII 64 bytes a test in Go: OR eight words, then branch once (`isASCIILong`), and stop at the
  first step that is not ASCII. Why: with a branch a word the check took longer than the copy it decides on, 90 % of
  the write of a `[NinoUtf8]` string of 100,000 chars and 55 % of one of 1,000, and it runs before the copy of every
  ASCII read; it serves every platform, purego too. Evidence (local M4, go 1.26.7, three alternating rounds, not on
  runners yet): Utf8AsciiString1000 write 70 to 36 ns, read 117 to 79 ns; Utf8AsciiString100000 5.0 to 2.0 µs and 6.1
  to 3.0 µs; AsciiString1000 read 107 to 69 ns, AsciiString100000 read 6.1 to 3.0 µs.
- Measure UTF-16 for Go's reads four units a word (`utf16Size`), with a test of its own for four ASCII units (12
  instructions a step against 36), and count a word that holds surrogates whole too: going on by one unit after such a
  word tested it again for each of its units, and text full of emoji took 16 to 18 % longer to read than with a loop
  over the units (now 2 to 12 % less).
- End a Go path that made a call with a return of its own; do not let it run into the entry of the loops below. Why: a
  call leaves nothing in registers and the loops' entry expects everything there, so the merged path loaded ten values
  it had no use for. `wideString` with the kernel's result handed on to the loops' tail took up to 10 % longer for
  texts of 10 to 40 chars (0.5 to 3 ns; local M4); with a header and a return of its own that is gone.
- TypeScript: a cache of decoded map-key strings (4,096 and 16,384 slots, keyed by a hash of the bytes) made Lookup
  deserialize slower (0.90 to 1.12-1.14 ms locally): hashing bytes in JavaScript costs more than decoding them, and
  the case has 5,000 distinct keys. On Chromium, decoding short strings through a windowed `TextDecoder('latin1')`
  left ASCII unchanged and made mixed strings 30 times slower (0.045 to 1.34 ms). The bench's JSON leads on Lookup and
  ASCII strings deserialize are an artifact of parsing the same text every iteration: V8's JSON.parse reuses
  hidden-class transitions and internalized keys for repeated text (a Lookup-like text took 0.21 ms a parse repeated,
  0.25 with two texts alternating, 7.8-8.4 ms with 200 in turn; string arrays 63 against 112 µs), while building Maps
  from fresh key strings costs the same either way (0.65 against 0.67 ms). Vary the bench data before chasing those
  cases.
- TypeScript: ask Node's `Buffer` whether a text is ASCII, never a regex. For `[NinoUtf8]` text over 24 chars,
  `Buffer.byteLength(value) === value.length` and then `latin1Write`; on a read `utf8Slice`, taken only when it has
  the declared number of chars and no U+FFFD in it (it writes one for bytes that are not UTF-8, which the strict
  `TextDecoder` must refuse). Why: V8 runs `/[^\x00-\x7f]/` over every char, 0.5 ns each around a copy of 0.01, and
  `TextEncoder.encodeInto` goes char by char too. `/[^\x00-\xff]/` stays: V8 answers it at once for a string it stores
  a byte a char (AsciiString100000's write takes 1.4 µs with it). Up to 24 chars JavaScript costs less than a native
  call: four ASCII chars a store (`shortUtf8`), `decodeShortUtf8` for a read. Evidence (local, M4, Node 22.23.4, three
  alternating rounds, not on runners yet): Utf8AsciiString1000 write 541 to 56 ns, read 594 to 125 ns;
  Utf8AsciiString100000 50.8 to 2.7 µs and 52.1 to 5.2 µs; Utf8AsciiString32 66 to 26 ns and 64 to 48 ns;
  Utf8MixedStrings 54.1 to 32.7 µs and 72.3 to 42.4 µs; Utf8CjkString1000 level.
- TypeScript's decimals are text: go digit by digit where the digits fit a number. `shortDecimalAt` reads up to 15
  digits in one loop, where the pattern, its groups and `BigInt` took four times as long; `decimalText` writes units
  below 2^32 from the last digit to the first into a small buffer, where `toString`, `padStart`, two slices and the
  joins made the read of a `decimal?[]` a fifth longer. More digits, a plus sign and white space keep the pattern, so
  what is refused does not change. Evidence (same setup): NullableDecimals write 54.0 to 14.0 µs (-74 %), read 34.5 to
  25.1 µs (-27 %, about half of it the slots checked in words: [blocks.md](blocks.md), Bounds checks).
