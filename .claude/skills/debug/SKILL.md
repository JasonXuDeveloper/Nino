---
name: debug
description: "Finding the cause of a Nino failure - wrong or missing values, data that is written but not read back, a crash, access violation, SIGBUS or stack overflow, a test that fails on one CPU, runtime or CI job only, a flaky test - from the first symptom to a test that fails before the fix, with the switches that narrow it down and the causes met before. Use when a test or CI job fails, when a value reads back wrong, when the process ends, or when something fails only sometimes or only on one machine. Triggers: debug, crash, access violation, SIGBUS, SIGSEGV, segfault, stack overflow, flaky, wrong value, does not read back, data loss, reproduce, root cause, test failed, exception, corrupted, only on CI, 调试, 排查, 报错, 崩溃, 闪退, 读错, 读不回来, 丢数据, 为什么会错, 什么导致, 原因, 复现, 偶发, 测试失败."
metadata:
  internal: true
  triggers: "咋回事, 怎么回事, 什么原因, 为什么会慢, 栈溢出, 访问冲突, 定位问题, 根因, 只在, 挂了, 异常, 不稳定, 数据丢失, 路径还会错, tests fail*, service index, test-packages"
---

# Finding the cause

Reproduce it, narrow it, explain it, then fix it. A fix without the explanation tends to move the fault, and here a fault
means somebody's data. The end of the work is a test that fails before the fix and passes after, and a search for the
same mistake elsewhere.

## 1. Read what happened

- Take the failure from the job's own log and the test's own message, never from the summary line. A crashed test host
  still prints `Passed!` for the tests before it: compare the total and look for "Test Run Aborted" (`audit-security`).
  `dotnet test -v q` prints the totals and no name: give a long run `--logger "trx;LogFileName=<absolute path>"`, whose
  file has each failure's name, message and stack, or finding out which test failed takes the whole run again.
- Note where it ran: CPU and its instruction sets, runtime, tiering, target framework, stack size, build. A failure in
  one job of a matrix is a clue about what that job has that the others lack.
- Prove the failing side is the build you think: a stale DLL, a referenced package that brings an older Nino.Core
  (`benchmark`), or a generated file left from an earlier form have each looked like a bug.

## 2. Narrow it with one switch at a time

| Switch | If the failure goes away or comes back |
|---|---|
| `DOTNET_EnableAVX512=0`, `DOTNET_EnableAVX2=0`, `DOTNET_EnableHWIntrinsic=0` | a kernel or a path only that width takes |
| `DOTNET_TieredCompilation=0`; many calls against one | code that only Tier0 or only Tier1 compiles that way |
| `-f net8.0`, `-p:NinoCoreTfm=netstandard2.1`, Mono, NativeAOT | a runtime's layout, a fallback path, a missing `#if` |
| `-p:NinoRegularCalls=true`, `-p:NinoGeneratorBuild=4.8` (delete the tests' DLL first, or nothing is rebuilt: `verify`) | an interceptor, or the older generator build |
| `NinoSettings.Untrusted` | a check, or the copy that skips it |
| one element, then 2, 8, 9, 64, 1,000; new and refilled | the length where another kernel starts, a stride, a stale value |
| the value alone, in an array, a set, a dictionary, a member | the storage shape (`storage-layer`), a wrong stride |

Bisect commits (`git bisect run` with the one test) once the failure is reliable. Where a CPU is missing here, let CI's
runners run the test (`audit-ci`, `platforms`); do not guess from a listing.

To see bytes, `nino-gen inspect` reads any payload with its layout; compare with the spec's example (`wire-format`). When
both sides are ours, a round trip agrees with itself: compare with the bytes .NET pins or with a second path.

## 3. Causes met before

| Symptom | Cause | Where |
|---|---|---|
| Written, but "same key twice" on the read, or only in sets | the loop stepped by the element, not by the wider entry | #606 |
| Values from other objects, or an access violation, seldom and under load | an address past the run's end that a compaction moved by another distance | #610; force compacting collections in the middle of the operation |
| The process ends on deep data, or only on a small thread | no stack check, or a `catch` that rethrows at every level | #605, #602; run it on a 256 KB thread with several entries a level |
| Fails only where AVX-512 exists | a short-run path only that width took, reading a getter twice | #613; the unit suite runs on such a runner in CI |
| Only the first element is there, no error | a layout built from declared fields: `[InlineArray]`, `fixed` | #617 |
| Rejected as "changed during serialization" | a property that answers differently the second time, or a value sized and written by two rules | #612, #613 |
| Bus error on Arm64 | an aligned instruction on an unaligned field, often reflection's, not Nino's | #605 |
| Every case of a class fails | its static constructor threw on one of them | #608 |
| Stale or foreign values after a rejected read | storage published before it was complete | `audit-security`, the poisoned fuzz targets |
| Slower on x64, level on Arm64 | a value too many for the five registers x64 keeps across a call, a call per short list, a store read back wider | #587; `optimize` references/jit.md, listings through `rosetta.sh` |
| Slower on one machine only | that CPU, a repeated payload the predictor learned, or noise | `benchmark`, before touching code |
| Analyzer and code-fix tests fail on net8.0 only: "Unable to load the service index for source https://api.nuget.org" | they compile against a package kept in `$TMPDIR/test-packages`; macOS deletes old files there at night, read lately or not, and a sandbox cannot download it again | `TestReferences.cs`; copy `microsoft.netcore.app.ref` back from another `test-packages`, and run one such class before the whole suite |

## 4. Fix and prove

- Fix the cause in the shared path, for every type and runtime that reaches it, never the one case that showed it. Do
  not weaken a test or a check, and do not route the case back to an older path (`optimize`).
- Write the regression test first and see it fail for the right reason. Make a rare failure certain: a compaction at a
  chosen point, an inaccessible page after the data, a small stack, poisoned memory.
- Search the other languages, the other loops and the generated code for the same mistake, and say in the report what
  was searched.
- Say which releases have it. A bug a release carries gets a `Fixed:` trailer that says what users saw and whether stored
  data is affected; one that never left the branch gets none.
- A cause that is new here becomes a row above, and a rule in the skill that owns the code. What is not fixed now is an
  issue (`track-work`).
