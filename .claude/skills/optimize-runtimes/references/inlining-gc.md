# The inlining budget and GC outside .NET

Part of the `optimize-runtimes` skill: V8's and LLVM's inlining limits, what a field or a nesting count on Rust's
`Writer` costs, and what V8's GC and typed arrays cost. Read it before growing a TypeScript or Rust hot helper or
Rust's `Writer`, or when a TypeScript case got slower in a large heap.

- Outside .NET the same budget exists: V8 inlines only functions under 460 bytes of bytecode, so a TypeScript read
  helper that grows past it (`otherString` at 574 bytes) becomes a call on every use; split the rare path out. Rust:
  when a shape helps one target and hurts another, put it behind `cfg(target_arch)` and keep the generic loop for
  every other target (the map read taking one check per entry is x86/x86_64 only: on Arm64 it held the key/value pair
  in a SIMD register across the hash call and Neoverse-N2 ran 3 to 4 % slower). Test both paths (`platforms`).
- Flatten the TypeScript runtime modules into one lexical scope for npm and nino-gen. On Node 22.23.4, #247's
  single-file output kept the bytecode lengths and TurboFan inlining of the monolith's string and Latin-1 paths,
  numeric blocks, and generated IntArray, BoolArray and ByteArray readers, both with and without `Buffer`.
  Compare `--print-bytecode` lengths and `--trace-turbo-inlining` call edges after warming both paths of each build.
  The MixedStrings runner A/B and same-revision controls (44329792122) put the modular bundle within 5 %
  by per-CPU median on every measured x64 CPU and Neoverse-N2. On Neoverse-N2 the medians moved −1.13 % for
  serialize, −1.17 % for serializeInto and −0.11 % for deserialize.
- TypeScript output is the bytes it writes: a slower serialize in a large heap is often GC, not the loop. Before changing
  a write loop for a case that got slower, run it with `--trace-gc` and read whose pauses land in its task. Every new
  `ArrayBuffer` counts as external memory, and Node 24 starts a full GC for each 64 MB of them that no scavenge
  freed (`benchmark`, "Keep only the running serializer's data live"). Its cost grows with the live heap, and no
  code in `nino.ts` avoids it while each result is new memory. Two Mesh write loops measured no faster on runners
  (test branch ef4917d, run 40815167424, against Nino's own loop in the same job):
  writing each `Vec3` into a `Float32Array` scratch, then one `set` into the output, measured 0.455-0.53 against
  0.49-0.51 ms in Chromium (a wash within the 0.93-1.03 floor), and in Node 1.1-1.3 ms against 0.50-0.62 ms
  because its task met more of the GC pauses. Loading element i+8's `x` to start its miss early measured 0.49-0.55
  against 0.49-0.51 ms. Reading the same graph without writing took only 0.11-0.17 ms. Gains there come from fewer
  objects and less GC, not from the loop.
- Count a typed array's backing store as an allocation in V8: give each typed array over 64 bytes one of its own only
  when it must outlive the call, and never touch `.buffer` of one of 64 bytes or less. Those V8 keeps on its heap, and
  `.buffer` moves it off-heap: copying 4 int64s through it read Event 9-32 times slower than an element loop (test
  branch 97deeca, run 40817550027). Above 64 bytes a fresh `ArrayBuffer` per array cost more than the copy: views of a
  shared 64 KB slab (as Node pools small `Buffer`s) read Samples 0.31-0.78x the time of an own buffer each (f85f4e7),
  and locally `slice()`, `set()` into `new Float64Array(n)` and a DataView loop into one were all 2x the slab in
  Chromium and 4-5x in Node. Even with the slab, Chromium read 3 x 1,000 numbers 2.0-3.3 times slower into typed arrays
  than into `number[]` (Node 0.55-0.85x; run 40865735513, d07506b), so typed arrays are nino-gen's opt-in
  `--numeric-arrays typed`, not its default: serialize was faster in both engines (Samples 0.35-0.77x).
- Keep a Go helper that generated code calls per collection under the inliner's budget of 80 by writing its rare
  branch inline rather than as a call to a `//go:noinline` function: a call costs 57, so `Reader.capacity` with the
  budget's spill-over in `overBudget` cost 86-94 and was no longer inlined; with the division written in the branch
  it costs 38 (`go build -gcflags=-m=2`, review/runtimes on 2e952477).
- Mark the small Rust functions that every top-level call runs `#[inline]`, first of all one that takes the `Writer` by
  value. By itself rustc makes only tiny functions that call nothing inlinable in other crates, and a destructor counts
  as a call: `Writer::from_vec` was inlined, `Writer::into_vec(self)` was not, so every `serialize_into` copied the
  whole writer to pass it. One more `u32` on `Writer` (40 to 48 bytes) made that copy longer, by a 16-byte load over
  counts just stored in smaller pieces, which no single store can forward, and with it the small writes on Neoverse-N2:
  `RawNullable` +11 %, `FixedStruct` +10 %, `NullableManagedStruct` +8 %, `NullableObject` +6 %, 0.6 to 1.5 ns each
  (run 52720054279, n=10, the floors' medians within 2.3 %). Inlined, against the time before the
  field, on EPYC 9V45, 9V74 and Neoverse-N2 (run 52779252387): `RawNullable` -8, -6 and -21 %, `FixedStruct` -9, -10
  and -19 %, `NullableManagedStruct` -12, -14 and -16 %, `NullableObject` -23, -26 and -29 %.
- Put a new count into a word Rust's `Writer` already has before giving it a field of its own. Every top-level call sets
  the whole struct up, so a larger one makes each of them longer, and it moves the loops behind the setup: with
  `structs: u32` the x64 prologue of a list's `serialize_into` grew by 11 bytes, and its element loop went from one
  64-byte line into two. `structs` and `regions` are two `u16`s in one word now (the comments at the fields say why 16
  bits are enough): the writer is 40 bytes again and the loop is back in its line.
- Count nesting with one load a level: compare the loaded count with the limit, store it plus one, and on the way out
  store the loaded value again from its register (`Writer::enter_struct` returns it, `exit_struct` takes it). A count
  that goes up and down in memory is two read-modify-writes of one word a level, each waiting for the one before, so
  lists that the CPU wrote side by side wait in one chain: `SelfTree`'s write took +46 % on EPYC 7763, +45 % on 9V74 and
  +35 % on Neoverse-N2, about 1 ns a list, with every call still inlined and the `Result` in registers (run
  52720054279). Check a level that has nothing below it and leave the count alone. A narrower count does not help the
  chain: as a `u16` it took 19.0 µs instead of 10.5 on an Apple core.
- Say where a Rust recursion is cut: `#[inline(never)]` on the part that has items, so that an empty or null leaf is
  written in its parent's loop. Left alone LLVM cut the cycle at its first function (`write_option`), and each of
  `SelfTree`'s 4,096 empty leaves among 5,461 lists was a call. With the cut at `Writer::write_self_items` the case
  takes 17 % less time on EPYC 9V45, 18 % on 9V74 and 31 % on Neoverse-N2 than before it was counted (run 52779252387);
  the cheaper count alone only brought back the old time (local Arm64).
