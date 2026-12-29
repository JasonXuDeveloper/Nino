---
name: audit
description: "Run an audit round of Nino with parallel agents in worktrees - layout, redundancy, code, core, security, performance, machine code, generator, generated code, analyzer, runtimes, CI, naming, docs - code first, docs last, then triage, land and verify. Use when asked to review the whole codebase, to clean up everything, to find what is left, or to \"do another round\"; a review of one area is that area's audit skill. Triggers: \"another round\", \"review everything\", audit round, full audit, \"what is left\", 再来一轮, 全面审查, 扫一遍, 全部审一遍, 检查整个项目, 还剩什么, 代码质量扫描."
metadata:
  internal: true
---

# Audit round

One round = parallel audits, each in its own worktree and branch off `origin/main`, then triage and landing.

## Scopes (one agent each, never two on the same files)

| Skill | Owns | Looks for |
|---|---|---|
| `audit-layout` | directory structure, project split, file placement, every `AGENTS.md` file map | misplaced or dead files, folders that mix concerns, maps out of date |
| `audit-code` | `tools/`, `tests/` structure, `runtimes/csharp/benchmarks/` scripts, `.github/` scripts, `runtimes/csharp/src/Nino.Unity`, the seams between projects | non-DRY code, coupling, dead code, god files, two ways to do one thing |
| `audit-core` | `runtimes/csharp/src/Nino.Core`, `runtimes/csharp/src/Nino.Immutable`, `runtimes/csharp/src/Nino.AspNetCore`, `runtimes/csharp/src/Nino.UnityTypes` | correctness, redundancy, coupling, lifecycle, threads, platform fallbacks |
| `audit-security` | every read path (.NET and the runtimes), `runtimes/csharp/tests/Nino.Fuzz`, the malicious corpus | hostile input that crashes, over-allocates, recurses or reads outside |
| `audit-perf` | no files: research, prototypes, A/B on runners | the next win, gaps against MemoryPack and each runtime's competitors |
| `optimize` | .NET and Unity read and write paths' machine code (with the owners of the files) | budget overruns, spills, calls in loops, per-ISA problems |
| `storage-layer` | the collections' loops in `Nino.Core` and `Nino.Immutable` (with `audit-core`) | a loop, a kind test or an `Add` per element that belongs to the shared layer |
| `optimize-runtimes` | the Go, Rust and TypeScript hot paths and nino-gen's generated loops (with the owners) | calls through func values or closures, bounds checks, GC and allocation, kernels per target |
| `audit-generator` | `runtimes/csharp/src/Nino.Generator` pipeline, models, `runtimes/csharp/src/Nino.Generator.Roslyn*` | incremental rules, IDE cost, shapes that do not compile |
| `audit-generated-code` | the templates and emitters of `runtimes/csharp/src/Nino.Generator/Generation/Emit`, nino-gen's templates | generated text and its machine code |
| `audit-analyzer` | `runtimes/csharp/src/Nino.Generator/Analysis`, `runtimes/csharp/src/Nino.Generator.CodeFixes` | missing rules, false positives, code fixes, tests per rule |
| `audit-runtimes` | `runtimes/*`, `runtimes/csharp/src/Nino.Codegen` | safety, speed, SIMD, parity with .NET |
| `benchmark-cases` | the cases and adapters of every platform's benchmark: `Nino.Benchmark` (`Cases/`, `Adapters/`, `Fixtures/`), `runtimes/csharp/tools/BenchGen`, `runtimes/*/bench` | a case or a competitor one platform lacks, a case left out without its reason, adapters that drift |
| `audit-ci` | `.github/workflows`, `.github/actions` | slow or serial jobs, red risks, pinning |
| `audit-redundancy` | no files of its own: the sweep across every layer; fixes go to the owners | duplicated or dead code, unused files, overlapping stages, rules, APIs, generated code, skills and docs |
| `debug` | no files: the way from a failure to its cause | a fix without its cause or its regression test |
| `track-work`, `housekeeping` | no files: the issues and milestones, the branches and worktrees a round leaves | follow-ups without an issue, issues that are done, branches and builds nobody needs |
| `audit-naming` | every name: a report; internal renames in their own commit | ambiguous or inconsistent names, Chinese terms |
| `audit-docs` | README, README.zh.md, `docs/`, .github/CONTRIBUTING.md, runtime READMEs, `skills/nino-serialization`, nino.docs | docs that disagree with the code or each other, duplication, gaps |

`benchmark-cases` shares `runtimes/*/bench` with `audit-runtimes` and the benchmark scripts with `audit-code`: give
those files to one of them per round. `audit-generator`, `audit-generated-code` and `audit-analyzer` share `runtimes/csharp/src/Nino.Generator`: give the shared files
(`NinoSymbols.cs`, `Model*.cs`) to one of them, or run them in different rounds. `optimize`, `optimize-runtimes` and
`audit-perf` report findings to the owner of the file unless the round gives them the file. `audit-naming` reports only, so it
runs beside any of them; `audit-redundancy` reports its findings to each owner, or fixes them itself in a round where
the owners are not running.

## Order

Code audits first; then `audit-docs` once over everything with the collected docs to-dos (agents do not edit doc
pages while code still changes: they list what each page must now say). Every agent also reports what it left undone,
which goes on the same list: nothing is dropped silently.

## Starting an agent

- `git -C /workspace/Nino worktree add <scratchpad>/<branch> -b <branch> origin/main`; the agent reads AGENTS.md,
  its skill, `feature`, and the AGENTS.md of each directory it owns.
- Give it: its skill, the paths it owns and must not touch, the commit command (AGENTS.md), "commit on your branch,
  do not push or merge", the shell rules (lock, PATH), and that it must wait for its own background commands instead
  of ending its turn.
- Scratch files carry the branch name as prefix: agents share the scratchpad.
- A/B runs on runners go through the test branch: tell agents to merge the latest test branch before pushing and to
  batch requests (`benchmark`).
- At most about five agents at once; agents that run heavy builds or benchmarks share `/tmp/nino-heavy.lock`.

## Delegating a long task

What held over the many tasks of #355, whichever agent or CLI does the work:

- **Cut the work by files, not by theme**, so that no two agents edit the same ones; where two must, the brief says who
  owns the file and that the other keeps its hunks small and moves nothing. Shared documents (`optimize`'s
  references, the file maps) are merged by whoever lands second.
- **The brief states the goal, what the owner decided, what was already tried, the files, the gates and the shape of
  the report**, and names paths instead of copying text. It asks for a map first (every loop or path of the area, with
  merge, keep or delete and why), then steps, each with a patch and a note, so a stopped task loses nothing.
- **Give the agent its skills.** `python3 .claude/hooks/skill-hint.py --brief <task file>` prints the skills and the
  `AGENTS.md` files the task's words and paths call for: put that at the top of the brief. Copilot's CLI picks skills by
  their descriptions, and runs this hook only in a folder its user trusts; in any other it skips it with one warning.
  Check that it can load them all (`copilot skill list`). The rules have to be there while the code is written; found at review, they cost a
  second round. A skill that is not in that list is read as a file.
- **A delegated agent never commits, pushes or posts.** The session that wrote the brief reads the whole diff against
  the skills, runs the gates itself, measures on runners (`benchmark`) and commits; a report is a claim until then.
  Read the lines the diff removes as well: a comment with a number that goes is a rule somebody measured
  (`audit-redundancy`, "Carry over the measured reasons"). Keep the patch of every step until the work has landed; a
  slowdown is found by comparing them (`benchmark`, "Find the step and the method").
- **Do not take a merge that is slower.** The task goes on until the unified path is level (`optimize`, "Fix a slower
  unified path"), with every trial that lost written down.
- **Change the scope early**: stop the task and resume it with a second brief that says which sentences of the first no
  longer hold; an agent that is running does not see a changed file.

## Triage and landing

1. Read each report and its diff. Reject changes that widen the API without need, weaken a check, or move a number
   the wrong way; read every test an agent changed: assertions stay.
2. Land one branch at a time on `origin/main` (cherry-pick, fix the messages), with `verify` for what it touched; a
   hot-path branch lands only with runner numbers against main.
3. After the code lands, run `audit-docs` with the to-do list, then `verify`, then the pull request to `main` (AGENTS.md, Rules, Landing).
4. Update the skills with what the round taught and cross-check them (AGENTS.md, Workflows).
5. Remove finished worktrees and landed branches (`housekeeping`), and file what is left (`track-work`).
