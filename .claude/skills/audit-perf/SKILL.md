---
name: audit-perf
description: "Find the next performance win in Nino (.NET, Unity/Burst, Go, Rust, TypeScript) - gaps against MemoryPack, MessagePack, protobuf-net and each language's competitors per CPU, work that is not needed, SIMD beyond strings, and the plan to prove each; measuring is benchmark, the techniques and the diagnosis of a case that got slower than main are optimize and optimize-runtimes. Use for a performance round, when Nino trails a competitor in a case, or when asked to optimize further. Triggers: performance round, gap, MemoryPack, MessagePack, protobuf-net, rmp-serde, msgpackr, competitor, trails, beat, lead every case, 性能, 反超, 领先, 差距, 输给, 还能优化吗, 还能更快吗."
metadata:
  internal: true
  triggers: "还有什么慢, 慢的, 持平, 继续优化, 更快的做法, LuminPack, 超越, 比它们慢, 落后"
---

# Performance

Performance is a requirement on every platform, and every number that counts comes from a GitHub runner. This skill
owns the search; measuring is `benchmark`, the code-level techniques are `optimize` (.NET, Unity) and
`optimize-runtimes` (Go, Rust, TypeScript), each runtime's rules are in
`runtimes/*/AGENTS.md`, and a finding is built by the skill that owns its files.

## Where wins come from

1. **Gaps**: every case where Nino is not clearly ahead of MemoryPack (and of MessagePack and protobuf-net where they
   can express the case) on x64 and Arm64; for Go, Rust and TypeScript, the competitors in each `bench` module. List
   them per CPU from the latest release's assets (`dotnet-x64.md`, `dotnet-arm64.md`, `runtime-*.md`).
2. **Regressions against the previous main** (a release, or the commit before a wire-format change): nothing gets
   slower than main beyond the floor, and a change that should help must beat it. Diagnosing one case that got slower
   is `optimize` (.NET, Unity: compare the listings first) or `optimize-runtimes`; this skill collects them for the
   round's list.
3. **Work that is not needed**: a length checked twice, a copy where a span would do, a per-element call where a block
   copy or a vector loop would do, a check that could be a `static readonly` field, a generic lookup on a hot path.
4. **SIMD beyond strings**: blocks of primitives, bools (validation), fixed-size structs, transcoding, hash table
   fills; every SIMD path has its Arm64 and no-SIMD forms (`platforms`).
5. **The generator**: code it could emit faster for a shape users write (`audit-generated-code`), and its own speed
   per keystroke (`audit-generator`).

## Method

0. **DRY first, then layers on top of it** (the owner's rule). Build the one shared path a kind of type takes
   (`optimize`, "One storage layer for every collection") and make that path fast: every type on it gains at once.
   Then a type with a faster way of its own (often hacky: `Dictionary` filling its entries and linking the buckets
   after, `SortedSet` building its tree in one pass) gets it as an extra layer over the shared path: one place
   holding only that trick, taken when its condition holds and falling back to the shared path otherwise, never
   written into the shared loop and never a second copy of the whole path. Where the shared path does not exist yet,
   build it first (#355 before the rest of #305), so the extra layers have one base to sit on.
   Look first where #355's gains came from (the techniques are `optimize`'s and
   `storage-layer`'s):
   - work done per element that a run needs once: length and room checks, reservations, layout and type tests, a
     table's growth (#602, #604, #612, #613);
   - the reader's or writer's position kept in registers across a run, not in the caller's struct (#603, #608);
   - neighbouring fields moved as one block, and a check done inside the copy instead of a second pass (#593, #594,
     #598);
   - the final storage at its exact size, filled in place, without a buffer between (#606, #613);
   - a call per element in code shared over classes, and bodies past the JIT's 512 locals, split (#612, #613).
   **Split a read's time before looking in its code**: the same objects made by `new` and the `string` constructors
   with the data at hand (the allocator's part), then with the bytes copied, transcoded and hashed and the collection
   filled as the read must; what is left is Nino's. Leave a case where that is under a tenth. Evidence: of 35 reads
   level with main, allocation took half or more of all but one, and Nino's own part, noise apart, more than a tenth of
   two (`Graph` 47 %, `Utf8MixedStrings` 19 %), which then lost 7 % of their cycles each. Of the others only `Events`
   gained as much (6 %: the copy of each short array is no call any more); a few instructions off an object or a string
   hardly showed (local M4). A floor without the transcoding, the hashing or the fill names the wrong cases: `LogBatch`
   came out at 19 % instead of 0, `PriorityQueueStrings` at 22 instead of 5.
   **Prove that a gap is real before working on it**: the same case on several CPUs (one loss of 10 % existed on
   Haswell alone, which no runner has), with payloads that change (`benchmark`), and in a process of its own.
1. **Read first.** What does the code do now, what would change, which benchmark shows it, what did earlier attempts
   find (commit messages of reverted tries)? Look up the technique in `optimize` or
   `optimize-runtimes` before inventing one.
2. **Choose locally, decide on runners**, as `benchmark` says: local runs only guide, the A/B on runners per CPU
   against the floor decides, and only a net win ships.
3. **Record what you learned** in `optimize` or `optimize-runtimes` (the technique, faster or slower, with the runner numbers).

## Report

A table: idea | where it comes from | what Nino does now | expected gain | benchmark | runner result per CPU | verdict
(land / drop / later), plus the cases still not ahead and why.
