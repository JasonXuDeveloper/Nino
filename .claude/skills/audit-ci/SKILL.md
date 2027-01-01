---
name: audit-ci
description: "Audit and change Nino's GitHub Actions (ci.yml, runtimes.yml, unity.yml, fuzz.yml, codeql.yml, release.yml, report.yml, agents.yml, triage.yml, ab-bench.yml and the test branch's A/B workflows) - as fast and parallel as possible, green on main and the test branch, every action pinned to a SHA, path filters that run what a change touches, one Unity license seat, secrets only through Trusted Publishing or repository secrets. Use when changing a workflow, when CI is slow or red, or before a release. Triggers: .github/workflows, .github/actions, actionlint, CI, workflow, matrix, shards, path filter, failed run, slow CI, Unity license, unity.yml, fuzz.yml, ci.yml, triage.yml, issue triage, issue forms, dependabot, maple, self-hosted runner, queued jobs, 工作流, 自托管, 排队, 持续集成, CI 红了, CI 失败, CI 慢, 并行."
metadata:
  internal: true
  triggers: "CI 全绿, 跑 CI, runner 机器, GitHub Actions, Dependabot 的 PR, 依赖更新"
---

# CI audit

The owner reads every failure email: CI stays green, and a red run is fixed at once.

## Rules

- **Fast and parallel**: jobs that do not depend on each other run side by side; long suites are sharded (the unit
  tests' three shards per configuration, `.github/scripts/test_shards.py` checks they ran everything; `report.yml`'s
  ten shards per architecture, balanced by each shard's "Run benchmarks" minutes in the last report, not by case
  counts: rc.8's shard b took 65 minutes against 35 to 45, its million-object ScatteredTest cases over a minute each;
  a class moves by `BenchmarkCategory`, so each part keeps its baseline); builds are cached where the cache is safe; each job installs only what it needs.
- **Path filters** run a workflow only for the paths its jobs read (ci.yml lists them with a YAML anchor shared by
  push and pull_request); a new folder a job reads is added to its filter. A job whose inputs are committed files
  that another workflow checks runs on those files, not on what produces them: runtimes.yml runs on `runtimes/` and
  `tests/conformance/corpus/` only, because ci.yml's integrations job checks that the corpus and nino-gen's generated files
  are what .NET writes today (its 16 jobs had run for every Nino.Core change). Inside a workflow, jobs of different
  areas are gated by `.github/scripts/changed_paths.py` (a `changes` job diffing against the push's `before` or the
  pull request's base; everything runs when that is unknown, on a schedule and when the workflow changes):
  runtimes.yml per runtime (Miri only for the crate's library code), codeql.yml per language (every language
  weekly). A folder another workflow owns is excluded with `!`, and a file a job links from it is re-included on
  the line after (later patterns win): ci.yml leaves out `runtimes/csharp/src/Nino.Unity/**` (unity.yml's; a Burst or Unity test
  edit had started ci.yml's 16 jobs) but takes `Assets/Test/Runtime/BclFixture*.cs`, which Nino.RuntimeTests links,
  and the package's `Runtime/*.dll`, which `UnityPackageDllTests` reads. ci.yml's `changes` job splits it further:
  the unit tests skip a change that is only under `runtimes/` or `runtimes/csharp/benchmarks/` (they read neither), runtime
  internals one only under `runtimes/`; the integrations job always runs.
- **A push to main repeats nothing its pull request proved.** `main` moves through merge commits of pull requests
  whose branch had main merged in, so the merge's tree is the one the pull request's last run tested:
  `changed_paths.py --tested-in-pr <workflow>` turns every group off when the merge's first parent is in its second
  (compare API, `behind_by` 0) and that workflow passed on a `pull_request` run of the second, and prints the run.
  ci.yml (its "Build and Test" then passes and names the run, so release.yml's "Require ci.yml to have passed" still
  finds a passing run on main) and fuzz.yml (the nightly run fuzzes main) use it; runtimes.yml runs again (only main
  saves the Rust caches pull requests restore) and codeql.yml too (code scanning shows main's alerts from main's own
  analyses). A merge of a branch that was behind main runs as before.
- **An integration branch (`feat/**`) is in the `pull_request` branches of every workflow whose jobs its pull requests
  need**, and before a merge the list of runs is read for the ones that should be there, not only for red ones: a
  workflow that never started looks like a green one. `runtimes.yml` lacked it, so #637, which changed the Go, Rust and
  TypeScript runtimes, was merged into feat/storage-layer without its jobs (386, Arm32, s390x, Windows, Miri), and #642
  showed three green runs without one of them.
- **Green**: never push a change whose workflow was not run locally in its parts (`verify`); `actionlint` (1.7.12 or newer: 1.7.7 and 1.7.8
  reject the YAML anchors of the path filters with "must be sequence node but got alias node"; `go install
  github.com/rhysd/actionlint/cmd/actionlint@latest`) with `.github/actionlint.yaml` after any workflow edit; a step that pipes a command keeps its failure (`bash -eo
  pipefail` by default). Flaky is not a root cause: find it. A step that downloads has a bound: Ubuntu packages go
  through `.github/actions/apt-install` (a time limit per try, three tries, the .deb files cached), never a bare
  `apt-get`.
- **Automatic NuGet dependency submission** is GitHub-managed. If restore succeeds but
  `component-detection` fails immediately with a shell syntax error, inspect the pinned action
  and rerun just that job before changing repository workflows. The action downloads the latest
  scanner and writes the HTTP response as an executable without checking its status. Run
  42566229349 failed to launch the scanner and passed on attempt 2 at the same commit.
- **Scripts only a release runs are checked on push.** `runtimes/csharp/benchmarks/*.py` and `.github/scripts/*.py` run in
  `report.yml` and `release.yml`, so a broken one showed only at a release: agents.yml's job (path filter on
  `runtimes/csharp/benchmarks/**` and `.github/scripts/**`) runs `python3 -m py_compile` over both folders and
  `python3 -m unittest discover -s benchmarks -p 'test_*.py'` (under a second). Give a new release-time script a
  `test_*.py` in `runtimes/csharp/benchmarks/` on its fixtures, and a script in a new folder a line in that step and its path filter.
  In `.github/scripts` name each test file (`-p 'test_changed_paths.py'`, `-p 'test_layout.py'`) instead of discovering `test_*.py`:
  `test_shards.py` there is ci.yml's shard checker, not a test, and unittest exits 5 on "NO TESTS RAN" since
  Python 3.12. The same holds for checks: whatever report.yml runs before measuring
  runs on every push, on each architecture report.yml measures. `Nino.Benchmark --verify` had run only in ci.yml's
  pull-request job (main landed without pull requests then), and v4.0.0-rc.8's failed in all ten Arm64 report shards (a
  probe called x86's CpuId, run 41853674050); it now runs in the integrations job (x64, the Debug build, 15 s) and the
  Arm64 runtime internals job. `DOTNET_EnableHWIntrinsic=0` on x64 is no stand-in for Arm64 (`platforms`).
- **Pinned**: every action by commit SHA with its version in a comment (`uses: actions/checkout@<sha> # v7.0.1`);
  Dependabot updates both, grouped. Give every folder that holds a `uses:` a Dependabot entry: `directory: "/"`
  covers only `.github/workflows`, so the composite actions in `.github/actions` kept setup-dotnet v6.0.0 while
  Dependabot moved the workflows to v6.1.0 (rc.9). After a Dependabot pull request, `git grep 'owner/action@'`
  `.github` shows one SHA per action.
- **Dependabot's pull requests are merged, not left to pile up.** Check that each action's commit is the one its tag
  names (`gh api repos/<owner>/<repo>/commits/<tag> -q .sha`), read a major version's notes, and build, test and run
  `Nino.Benchmark --verify` for a package. A group with one update that does not build holds back all the others: take
  the group's branch into one of ours, set that package to the newest version that builds, add its major to
  `dependabot.yml`'s ignore list with the issue that lifts it, and close the pull requests ours replaces. Evidence:
  #595 and #596 failed over MessagePack 4 alone, and #555 over a job maple refused, while every other update was
  fine (#623).
- **Least privilege**: `permissions: contents: read` unless a job writes; no ref taken from an input runs code in
  a cache scope that is not its own (cache poisoning): a job that checks out an input's ref restores caches with
  `actions/cache/restore` and saves them with `actions/cache/save` only when it runs its own commit, validates the
  ref's form first, and names the input for what it holds (`tag`, not `ref`: CodeQL's
  actions/cache-poisoning/direct-cache counts a checkout `ref` from an input named like `*ref*`, `*head*` or
  `*branch*` as untrusted; unity.yml's `ref` input raised code scanning alert #7); publishing goes through Trusted Publishing (NuGet, crates.io,
  npm), never a stored key in a file.
- **Unity** ([references/unity.md](references/unity.md); read it before changing `unity.yml`, `unity-sign.yml` or a
  game-ci action, and when a Unity job hangs, is killed or is cancelled): one Unity version at a time and one license
  seat; every launch bounded inside its container (`ENGINE_LAUNCH_WRAPPER`), with a step timeout above it; stored
  process IDs deleted before each launch; `cliVersion` pinned on every game-ci action; OpenUPM publishes only the
  package `unity-sign.yml` signs.
- **Releases and reports**: `release.yml` and `report.yml` run only on the owner's action or a release; `report.yml`
  runs only the sections the release's tree has, and skips one whose asset the release already has
  (`release_assets.py has`: the manifest, or the old body's heading). Its publish jobs (publish, publish-runtimes,
  publish-generator, publish-unity) run one after another, since each rewrites the manifest and the body, and each
  checks out this commit with credentials: `release_body.py publish` pushes its charts to the release-notes branch
  (`benchmark-cases`, Adding a case on .NET). A job that checks out the release's tag (report.yml's bench jobs,
  `unity.yml` called with `tag`, ab-bench.yml's `head/`) runs this commit's workflow on that tag's files: it uses
  actions and scripts by their pinned SHA, never `./.github/actions/...` or a script the tag may lack (tags up to
  v4.0.0-rc.7 have no `.github/actions/setup-dotnet`); steps such a workflow repeats across its jobs share one YAML
  anchor instead (`unity.yml`'s `&setup-dotnet` and `&build-dlls`, with the job's `NINO_CONFIG`).
- **A workflow finds every path inside a tree with `.github/scripts/layout.py`, never by naming it**, wherever it
  runs one tree's code with another tree's scripts: report.yml (the tag's projects, this commit's `shards.json` and
  `reports/`), ab-bench.yml (head's benchmark project put under each compared ref's .NET root), and the test branch's
  runtime-ab.yml and dotnet-ab.yml (each side's runtimes, nino-gen, generator and benchmark project). Why: a tag or
  commit may come from either side of a move (rc.7's `src/Nino.Benchmark`, rc.8's `benchmarks/v3`, the .NET projects'
  move into `runtimes/csharp`, #273), and a path typed for one layout fails the other. How: `layout.py --ref <ref>`
  (git ls-tree, no checkout), `layout.py <dir>` (a checkout) or `--list` print `KEY=path` (empty where the tree has
  none; `--prefix`, `--json` for a job output read with `fromJSON(...).KEY`, `--get KEY`, which fails on an empty
  one); `--pathspec KEY` gives every layout's path for `git log --`. report.yml's target job resolves both trees once
  (outputs `layout`, the tag's, and `own`, this commit's); a job checking out only the tag reads them from there. A
  thing that moves gets its candidates in `KEYS`, with a case in `test_layout.py`, which checks rc.7, rc.8, rc.10,
  this commit and a synthetic moved tree (agents.yml fetches the tags).
- **Find a downloaded artifact's files, never assume its folder**: `actions/download-artifact` puts the one artifact
  a `pattern` matches either in a folder of its name or straight in `path`, by version; locate a file with `find`
  under `path`. rc.10's build section was produced but report.yml looked in `path/generator-section/`, so the
  release got no build-x64.md and README no build row (6bc1b819). Check a change to the signing step, or new credentials, by pushing `unity-sign.yml` to the test branch
  (it signs and keeps an artifact, no release touched). "User does not have permission to sign package" means
  the service account's role or organization is wrong, not the secrets' presence (run 43286997093; 43287841461
  signed once the owner fixed the role).
- **maple, the self-hosted runner** ([references/maple.md](references/maple.md); read it before a job goes to maple, when
  one fails there, or when the machine's hooks change): only short jobs of trusted runs, through the one condition
  in `runs-on` with a GitHub-hosted fallback; a fork's pull request is refused by a hook on the machine itself, so a
  change to who may run there changes that hook first and the workflows after; every job starts with "Prepare
  maple", ends with "Free maple's disk" and leaves nothing behind; no matrices, no heavy builds, no published
  benchmark of cases.
- **The pull request benchmark is on request**: ci.yml runs `runtimes/csharp/benchmarks/bench-cases.json`'s quick subset
  (`[BenchCase(Quick = true)]`, Nino and MemoryPack, three shards) only for a pull request labeled `benchmark` (when opened, reopened or pushed to; labeling alone starts nothing), in quick mode
  (`NINO_BENCH_QUICK=1`: a trend, never published), and runtimes.yml's `benchmark` job the Go, Rust and TypeScript
  benches of the runtimes the pull request changed, quick too (each bench reads `NINO_BENCH_QUICK`); report.yml at a
  release runs every case with the full protocol (#333; its runtime jobs took 3, 6 and 11 minutes of their 40 in
  rc.10). ab-bench.yml on the branch gives a comparison with main or the last release.
- **Untrusted text never reaches a shell or a self-hosted runner.** `triage.yml` reads issues anyone can open: it
  runs on `ubuntu-latest` (GitHub-hosted), passes only the issue number to its script through `env`, never
  `${{ github.event.issue.title }}` or the body in a `run:`, and holds only `issues: write`, `contents: read` and
  `id-token: write`. Claude is reached by Workload Identity Federation (the job's OIDC token, audience
  `https://api.anthropic.com`, fetched right before the script since it lives about five minutes), never an API key
  secret; the SDK is installed from `.github/scripts/triage/requirements.txt` with `--require-hashes` (regenerate it
  with the command in its header after changing `requirements.in`). A failed model call leaves the deterministic
  labels and milestone applied and the job green (`triage.py`'s `classify`), so a broken credential never fails or
  spams an issue; check the run's log for `triage: model call failed`, and the reason in the Console's Workload
  identity > Authentication events (the run's log says only HTTP 401). Scope the federation rule to one workspace,
  or set `ANTHROPIC_WORKSPACE_ID` in the job: a rule enabled in all workspaces rejects an exchange that names none
  (`workspace_id_required`; #313 and #320 got no model answer until the rule was scoped to Default on 2026-11-16).
  The "Could not fetch the OIDC token" in the log is the step's echoed script; the step failed only if a
  `::warning::` line follows. Suggestions (a duplicate, a split) are comments only on issues from outside the
  maintainers, since a comment emails the author; a maintainer's own go to the run's summary (`wants_comment`).
- **Concurrency budget**: every matrix that can grow with a request or a file has `max-parallel` (`runtime-ab.yml`
  10, `dotnet-ab.yml` 8, `report.yml`'s bench 12, `ab-bench.yml` 6 (shards.json), ci.yml's labeled pull-request benchmark 3 (the quick shards),
  `unity.yml` 1), and request caps keep a run's job count bounded (8 runtime lines, 3 .NET lines). A push to main
  should start well under the account's 40 concurrent jobs: short checks of one runner share a job, pushes fuzz with
  one libFuzzer runner (three at night), and a job runs only for the area that changed (Path filters).
  How workers share the budget: `benchmark`, "Spend CI as a budget".
- **A/B workflows** live on the test branch: `runtime-ab.yml` reads `.github/ab-request.txt` (Go, Rust,
  TypeScript and generator lines), `dotnet-ab.yml` reads `.github/dotnet-ab-request.txt` (.NET lines); how to write a line is
  `benchmark`. `ab-bench.yml` on main compares a ref with the previous release or its base. An A/B workflow never
  reports a comparison it did not make: a side that cannot be built or measured fails its job with an `::error::`,
  and the summary shows head against base only when every shard that measured head measured base (`ab.py` with one
  report prints head alone, never head against itself). Why: ab-bench fell back to head alone when v4.0.0-rc.7 did not
  build head's benchmarks and printed `ab.py head.md head.md`, a table of 1.00x that read as a comparison (round 124).

## Look for

- Jobs that wait on others without needing their output; steps repeated across jobs that a composite action
  (`.github/actions/setup-dotnet`), a script or a YAML anchor (on a tag's tree, "Releases and reports") would share;
  scripts that run only in `report.yml` or `release.yml` without a test agents.yml runs (Rules, "Scripts only a
  release runs"); caches that never hit; matrix entries that test the same
  thing twice; jobs that run on paths they do not read.
- The slowest job of each workflow (`gh run view --json jobs` or the API): what dominates it, and whether it can be
  sharded or cached.
- Unpinned actions, missing `permissions`, `pull_request_target` or inputs flowing into `run:` unquoted.

- The code standard (`audit-code`: DRY, decoupled, clear) applies to these files, and redundancy in them
  (duplicated logic, dead code, two ways to do one job) is part of this audit; the sweep across layers is
  `audit-redundancy`.

## Proof

`actionlint`, the job's commands run locally, then the pushed run watched to the end; for a speed change, the
before and after durations of the same workflow.
