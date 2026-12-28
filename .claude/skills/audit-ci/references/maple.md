# maple, the self-hosted runner

What may run on it, how a job leaves it clean, its hooks, and its two runner processes. `audit-ci`'s SKILL.md has the
rule in short.

- **maple, the self-hosted runner** (`[self-hosted, Linux, X64, maple]`: Ubuntu, the .NET SDKs runtimes/csharp/global.json and
  the jobs ask for, installed there by hand, rustup, gh, jq, python3; no sudo, so no apt, no Docker of ours, no
  Chrome; about 7.7 GB of RAM, 72 GB of disk with some 44 GB free, no AVX-512 VBMI; a shared host that also runs
  some 13 Docker containers and an rclone mount) runs release.yml, unity-sign.yml, report.yml's jobs that are no
  matrix, and CI's short jobs of trusted runs: ci.yml's plan, "Build and Test" and benchmark plan, fuzz.yml's plan,
  the plans of runtimes.yml and codeql.yml, and agents.yml. A CI job goes there only through the one condition in
  its `runs-on` (a push, `workflow_dispatch`, `schedule`, or a `pull_request` whose head repository is this one,
  Dependabot's included (the owner's choice), while the repository variable `NINO_MAPLE` is not `false`), with a GitHub-hosted
  fallback for everything else; `NINO_MAPLE=false` sends CI back to GitHub's runners when maple is offline (a job for
  an absent self-hosted runner waits a day). The condition routes honest runs only: a fork's pull request runs its
  own copy of the workflow and can name maple itself, so the guard is on maple (a job-started hook that refuses a
  pull request from another repository: `ACTIONS_RUNNER_HOOK_JOB_STARTED`) and the repository's
  approval of fork runs (GitHub: "self-hosted runners should almost never be used for public repositories").
  Keep off it: jobs that install with apt (libFuzzer's clang, Mono, qemu) or run Docker (Unity), the CodeQL analyses
  (a bundle of about 1.5 GB per version), the unit test configurations (three processes of about 3.5 GB each), the
  mutational fuzzers (without VBMI its "SIMD" and "without AVX-512" runs take the same paths, where GitHub's x64
  runners have AVX-512 about half the time, and the nightly two 30-minute configurations would hold a runner for an
  hour beside the other job's memory), the benchmark matrices (published numbers come from GitHub's runners), and anything a fork
  started.
- **Leave nothing on maple after a job.** Every job there starts with "Prepare maple" and ends with "Free maple's
  disk" (each workflow's first maple job defines them as the anchors `&maple-prepare` and `&free-maple`, the others
  use them; inline steps, not a local action, since release.yml and report.yml check out tags that lack one). Prepare
  fails at once below 10 GB free under the work directory (the largest job, release's build and pack with its own
  NuGet packages, needs a few GB; a full disk would show as an odd build error), then points every cache into
  `$RUNNER_TEMP/home`: `NUGET_PACKAGES`, `NUGET_HTTP_CACHE_PATH`, `NUGET_PLUGINS_CACHE_PATH`, `DOTNET_CLI_HOME`,
  `npm_config_cache`, `CARGO_HOME`, `GOMODCACHE`, `GOCACHE` and `TMPDIR`. Free (`if: always()`, after the uploads)
  deletes only what no post step reads: `$RUNNER_TEMP/home` and the checkout's untracked files (`git clean -fdx`).
  Never the checkout itself or the rest of RUNNER_TEMP: post steps run after every step of the job, and the runner
  reads `.github/actions/setup-dotnet/action.yml` again then for the post steps of the actions inside it (run
  43847416342: a Free step that deleted the workspace failed the job with "Can't find 'action.yml' ... under
  .../.github/actions/setup-dotnet"); checkout's post step reads `.git`. maple's job-completed hook, which runs after
  the post steps, deletes the rest; it must hold at least this (`ACTIONS_RUNNER_HOOK_JOB_COMPLETED` in the runner's
  `.env`, the script outside the runner's folder):

  ```bash
  #!/usr/bin/env bash
  # After every job and its post steps: the job's checkouts (_work/<repo>/*) and RUNNER_TEMP (_work/_temp).
  set -u
  repo_dir=$(dirname "${GITHUB_WORKSPACE:?}")
  find "$repo_dir" "${RUNNER_TEMP:?}" -mindepth 1 -maxdepth 1 -exec rm -rf {} + || true
  df -h "$repo_dir" | tail -n 1
  exit 0
  ```

  Its job-started hook (`ACTIONS_RUNNER_HOOK_JOB_STARTED`), the guard against forks the maple bullet names; a
  non-zero exit fails the job before any step:

  ```bash
  #!/usr/bin/env bash
  set -euo pipefail
  case "$GITHUB_EVENT_NAME" in
    push|workflow_dispatch|schedule|release|workflow_call) exit 0 ;;
    pull_request) ;;
    *) echo "maple refuses $GITHUB_EVENT_NAME"; exit 1 ;;
  esac
  head=$(jq -r '.pull_request.head.repo.full_name' "$GITHUB_EVENT_PATH")
  [[ "$head" == "$GITHUB_REPOSITORY" ]] || { echo "maple refuses a pull request from $head"; exit 1; }
  ```

  No `actions/cache` there (setup-dotnet skips its `cache` input on a self-hosted runner): the job's caches are its
  own and go with it, and a cache action's post step would read paths Free deleted. Only the toolchains stay: the .NET SDKs (`.github/actions/setup-dotnet`
  names a missing one on a self-hosted runner instead of installing into `/usr/share/dotnet`), rustup's toolchains in
  `RUSTUP_HOME`, and the Node.js of the tool cache. Whatever a release needs is fetched per run: the UPM CLI and npm
  into RUNNER_TEMP, credentials as OIDC tokens or repository secrets. A new maple job gets both steps; a step that
  installs something else installs it under RUNNER_TEMP.
- **Two runner processes on maple, light jobs only** (`maple-nino` and `maple-nino-2`). A runner runs one job at a
  time, so two processes run two maple jobs side by side in about 7.7 GB of RAM: light jobs only (plans, checks,
  publishing, the release's build and pack); no heavy one (a unit test configuration, a fuzzer), which would swap
  beside another. More processes need a larger host: each runner is its own folder (a copy of the runner package)
  with its own `./config.sh --url https://github.com/JasonXuDeveloper/Nino --token <registration token> --name
  maple-nino-N --labels maple` and its own service (`sudo ./svc.sh install <user>`, then `sudo ./svc.sh start`), and
  the host runs about one heavy job per 4 cores and 8 GB.
- **The build-time benchmark waits for maple to be quiet, and never fails a release over it.** report.yml's
  `generator` step finds its own `Runner.Worker` (the first ancestor of its shell with that name; each running job
  is one Worker, an idle runner keeps only its `Runner.Listener`), waits until no other Worker runs on the host
  (polling every 15 s, up to 30 minutes), watches for one every 5 s while it measures, and measures once more if one
  started; still not quiet, it publishes with a warning in the step summary. Counting runners refused every release
  once the second runner came; a repository variable such as `NINO_MAPLE` cannot be set from a workflow without an
  admin token, and a concurrency group shared by every maple job would cancel all but one waiting job. The host's own
  containers are the noise left. Tested with fake Workers (a copy of bash named `Runner.Worker`, running each command
  with `; :` so it does not exec and rename itself): a busy start, a job during the first measurement only, and jobs
  during both. A test's own Worker must run the step as a child `bash`, as the runner does: subshells of a renamed
  bash keep its name and read as other jobs.
