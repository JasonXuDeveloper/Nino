---
name: feature
description: "The definition of done for a Nino change - runtime, generator, diagnostics and code fixes, wire format, runtimes in other languages, tests, security, machine code, benchmarks, docs and commits. Use when building, fixing or reviewing any change before it lands; a fresh session working on a new request follows it. Triggers: add, implement, support, bug fix, new attribute, new option, new API, new built-in type, regression test, definition of done, 加功能, 加个, 实现, 支持, 修复, 改一下, 做完了吗."
metadata:
  internal: true
  triggers: "怎么修, 修一下, 修复一下, 怎么改, 单元测试, unit test, 加测试, 用标签, 加个标签, 标签标识, 标签识别"
---

# Shipping a change

A change lands only with every part below that applies to it. Each part names the skill that owns its rules; read
that skill when the part applies, not only this list.

## 1. Runtime (`audit-core`, `optimize`, `audit-security`)

- The code standard (`audit-code`): one implementation with thin typed wrappers, one way per job, dependencies in
  the allowed direction; families (tuples, multi-dimensional arrays) come from `runtimes/csharp/tools/CodeGen` templates, never by
  hand.
- The read and write paths stay as fast on every platform (`platforms`): rare or large paths out of line, small
  helpers `AggressiveInlining`, no `ref reader` / `ref writer` passed to a call that is not inlined; the machine code
  is checked with `python3 runtimes/csharp/benchmarks/asm/asm.py compare origin/main` and every method it lists is explained or fixed.
- Every check of the data throws `NinoDataException`; lengths are checked before allocating; recursion counts depth;
  hash tables Nino fills count collisions (`audit-security`).
- A collection, an element kind or a loop over elements goes through `storage-layer`: no loop, kind test or per-element
  `Add` of its own.
- A path through a runtime's internals follows `runtime-internals` (startup check, public API fallback, a
  `FastPaths` row in `runtimes/csharp/tests/Nino.RuntimeTests`).
- Public API: XML docs, trim/AOT annotations where reflection is involved, no break without the owner.

## 2. Generator (`audit-generator`, `audit-generated-code`)

- Incremental rules: equatable symbol-free models, a tracking name and caching assertion per stage, no diagnostics
  from the generator (the analyzer reports).
- A new way to declare a type (kind, attribute option, place) adds a dimension to
  `runtimes/csharp/tests/Nino.UnitTests/Corner/Modeling/ShapeMatrixTests.cs`.
- Names the model may leave empty go through `TypeModel.Need`; what a type gets is decided by the model's rules.
- The generated text reads like hand-written code and compiles to the same machine code as before unless the change
  is meant to change it (`audit-generated-code`).

## 3. Diagnostics and code fixes (`audit-analyzer`)

Every misuse that compiles and every declaration that costs gets a NINO rule with a message naming the member and the
fix; a mechanical fix gets a code fix; tests for each (positive, negative, false-positive guard, fix output);
`AnalyzerReleases.Unshipped.md`, `docs/diagnostics.md`.

## 4. Wire format (`wire-format`)

Anything that changes the bytes: the spec, the conformance corpus, the Go, Rust and TypeScript runtimes, nino-gen's
templates, every golden-bytes test (Unity's too), a `Wire-Format:` trailer.

## 5. Other runtimes and nino-gen (`audit-runtimes`)

A feature users can declare in C# is read and written by the Go, Rust and TypeScript runtimes and by nino-gen's
generated code, in the same change. NINOGEN002 is for a form a language cannot hold, not for work left for later: "refused for
now" needs an issue and its reason in the report (the owner's rule: the languages keep up with .NET). Their own rules are in `runtimes/*/AGENTS.md` and
`runtimes/csharp/src/Nino.Codegen/AGENTS.md`.

## 6. Tests

- A path that took over from several others is tested with every kind of element each of them had, at 0, 1, a few and
  many, new and refilled, in every collection that reaches it: #606's sets of lists were written and could not be
  read back, because the shared read stepped by the element where a set's entries are wider.
- Behavior, in the folder of `runtimes/csharp/tests/Nino.UnitTests` that owns the area (`runtimes/csharp/tests/AGENTS.md`); a regression test that
  fails before each fix.
- Hostile input for every new read path (`StrictReadTests`, `HashFloodingTests`, `UntrustedModeTests`, the nesting
  tests) and a fuzz target or probe when it reads new shapes (`runtimes/csharp/tests/Nino.Fuzz`).
- The matrix of `verify`: the netstandard builds, interceptors off, the Roslyn 4.8 generator, no SIMD, Mono, Arm.
- Tests assert exact exception types (`Assert.ThrowsExactly`).

## 7. Benchmarks (`benchmark`, `benchmark-cases`)

A hot-path change is measured on GitHub runners (the A/B workflows), never published from a local run; a new
type or feature users will compare gets a benchmark case (and a MemoryPack / MessagePack / protobuf-net column where
those can express it), declared once in C# so every platform times it (`benchmark-cases`).

## 8. Docs (`audit-docs`)

Nino's README, README.zh.md, `docs/` and the nino.docs site (English and Chinese pages, the changelog), the public
skill `skills/nino-serialization/SKILL.md`, the file map of each directory the change touches (`audit-layout`). Numbers only
through the synced benchmark data.

## 9. Commits and landing (`verify`)

Conventional Commits with a body that says why; the release-note trailer a user-facing change needs (AGENTS.md,
Rules); logic, docs and CI in separate commits; `verify` before anything reaches `main`. What the change taught (a
rule, a technique, a trap) goes into the skill that owns it.
