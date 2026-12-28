# Unity in CI

The license seat, launches that hang or are killed, the game-ci actions, and the signed package. `audit-ci`'s SKILL.md
has the rule in short; what a Unity test covers is `platforms`.

- **Unity**: `unity.yml` runs one Unity version at a time (`max-parallel: 1`) and is never cancelled while running, so
  CI holds at most one license seat; `report.yml`'s Unity section the same. Its matrix has one row per Burst major
  the package supports (2022.3.62f2 for Burst 1.8, 6000.6.9f1 for the editor's built-in Burst 2.0; the owner chose
  two rows over keeping 6000.3), since Burst versions compile the kernels differently (`platforms`,
  references/mono-unity.md); a new Burst major gets a row first. `unity.yml` also builds a WebGL player per
  version after the tests (`webgl` job, `max-parallel: 1`) and runs it in headless Chrome (playwright-core with the
  runner's Chrome, `.github/scripts/webgl_run.mjs`, which must exit as soon as the player reports done: a pending
  `setTimeout` kept Node, and with it the run that holds the `unity-license` group, for 40 more minutes). An agent
  session's GitHub integration cannot `workflow_dispatch` (403 "Resource not accessible by integration", also after
  `add_repo` with push access; the response's `X-Accepted-GitHub-Permissions: actions=write` names the token's missing
  permission, not the workflow: ab-bench.yml is active with `workflow_dispatch` and no environment, round 124): to run unity.yml on an experiment, push a branch whose own unity.yml adds it to
  `on.push.branches`, check first that no Unity run is queued (a newer pending run in the `unity-license` group replaces
  an older pending one: a Dependabot pull request's run, whose jobs all skip, cancelled report.yml's waiting Unity
  call for rc.9, so runs that cannot take the license get a group of their own; push nothing that triggers unity.yml
  between a release and its report's Unity jobs starting), and name the branch in the report: the session cannot delete it either (`git push --delete`
  returned 403). Pin `cliVersion` on every game-ci action that runs the game-ci CLI (unity-test-runner 4.4+,
  unity-builder 6+; all to one release): its default `latest` asks the GitHub API on every run, and a 403 from the rate
  limit failed a job. Dependabot bumps the action, never that input: on a game-ci major, read its `action.yml` at the
  new SHA for inputs it ignores (unity-builder 6.0.0's `action.yml` calls `unityVersion` ignored, yet it reaches the
  CLI as `--engineVersion`) and keep the editor chosen by `customImage`; prove it from the job's log
  (`Initialize engine version: 6000.3.27f1` in the 6000.3 WebGL job of 4db6bcc4). Compare the pin with the CLI's newest
  tag (`git ls-remote --tags https://github.com/game-ci/cli`; v0.1.72 was the newest in round 103). A custom `buildMethod` under unity-builder 6 prints the CLI's build summary
  (a `# Build results #` banner, `Errors: 0`, then a `Size:` line, as `WebGLBenchBuild` does): the CLI parses the log
  for it and failed the WebGL job of a build Unity reported as succeeded (4.8.2 never looked).
- **Bound every Unity launch inside its container**, with `ENGINE_LAUNCH_WRAPPER: timeout -k 60 <N>m` in the env
  of each game-ci step (CLI v0.1.72 prefixes every `unity-editor` call of activation, tests and builds with it, read
  from the action's environment like `UNITY_EMAIL`; the license return is not wrapped), and give each such step a
  `timeout-minutes` above that bound as the backstop. Why: the Unity 2022.3 editor hangs now and then in batch mode
  right after loading the project (its log ends at `Unloading 3 Unused Serialized files`, where a normal launch goes
  on to `Unloading 45 unused Assets` and quits; licensing had connected and resolved, so it waits on nothing
  external), and a hung launch held the seat for the job's 100 minutes and kept the other Unity jobs from running
  (runs 41082628657, editmode launch, and 41172149972, COMBINE_RESULTS launch). `timeout` lets the container's script
  go on and return the license; a cancelled or timed-out step does not (the script is the container's PID 1 and gets
  no signal it handles). Size bounds from the jobs' step durations (`gh api .../runs/<id>/jobs`, steps'
  `started_at`/`completed_at`) at five to ten times the normal maximum. Run the editor's tests as two steps
  (`testMode: playmode`, then `editmode`), never `testMode: all`: `all` adds a third launch, COMBINE_RESULTS (the
  editor with `-quit`, for the Code Coverage package to merge results), and the project has no such package, so it
  did nothing ("Coverage results directory does not exist") but give the editor another chance to hang. To see where
  a hung launch stopped, read `<platform>.log` in the job's uploaded `test-results-unity-<version>` artifact: the
  job's own log prints the editor's log only after the editor exits. A bare `Killed` before that log and
  `Unexpected exit code 137` mean the editor alone got SIGKILL (xvfb-run's dash prints the bare word; the timeout
  sends SIGTERM to the whole group first, and test.sh's bash would print `line N: PID Killed`), so the wrapper is not
  the cause. Find the sender before blaming memory, `/dev/shm` or a flag: the container is gone once the step ends,
  so trace the host kernel from a step before the launch (tracefs `signal:signal_generate` filtered to `sig == 9`,
  with `record-tgid`, `record-cmd` and a stack trigger; a second instance recording `sched_process_fork`,
  `sched_process_exec`, `task_rename` and `sched_process_exit` maps each thread to its process and to its PID
  inside its container, counted in creation order from runc's `[1:CHILD]`), print it from an `if: always()` step
  with `dmesg` (an OOM kill shows as `Memory cgroup out of memory`), and map every target to its container PID: a
  fixed container PID across containers means a PID stored by an earlier container, since each container hands out
  PIDs in the same order (unity.yml had these steps from 0a6542e3 and c904dcaf until the cause was found). The
  6000.6.9f1 editor killed itself that way: about 2 s after launch, right after `Registered in ... seconds.` in its
  first domain reload, a thread of `/opt/unity/Editor/Unity` called `kill(2)` with SIGKILL (`code=0`) on the PID
  Burst 2.0's compiler stored in `Library/burst.pid`, taking it for a lingering compiler; the Library cache brought
  the file back, so the PID was a thread of the editor itself (exit 137) or of its `Unity.DataStore` (runs
  43324567209, 43349362911; run 43356711660 printed the file: 296 from the cache, then 287, the PID of every kill).
  `Library/ilpp.pid`, the first suspect (decompiled `KillLingeringILPPRunner`), held other PIDs. Ruled out with the
  kills going on: memory (nothing in `dmesg`, 14 GB available), `/dev/shm` (2 GiB as at the CLI's 1025m),
  code coverage and the Data Store's state. unity.yml's `Delete Unity's stored process IDs` runs before every
  launch: it prints `Library/burst.pid`, `Library/ilpp.pid`, `Library/MSBuild/buildhost.pid` and
  `Library/EditorInstance.json` and deletes them and `Temp`, keeping the compiled scripts and imported assets for
  the cache; with it no editor killed itself (run 43361909823, all three launches of 6000.6 green at the first
  attempt). The owner's call: only that step stays, no retry and no trace (a retry with a kernel-trace judge ran
  from 0a8cfb6e to 7c6f6a93). A listing in a step must never stop the step before its action: 553debd6's
  `find | head` under `pipefail` died of SIGPIPE (exit 141) before its `rm`. A passing launch's editor SIGKILLs
  its `Unity.DataStore` at shutdown, and bash SIGKILLs `UnityAutoQuitte` (`code=128`) at the end of each launch:
  both are the usual end, not a bug. Burst 2.0 ships only inside 6000.6 (the registry's `com.unity.burst` stops at
  1.8.31), so the row cannot move to an older 6000.x. Name no variable of your own `GAME_CI_*`: the CLI reads
  each as an option (yargs `.env("GAME_CI")` under `strict`) and rejects one it does not know.
- **The signed Unity package**: release.yml's `unity` job calls `unity-sign.yml`, which signs the package with
  Unity's UPM CLI (pinned version; secrets `UPM_SERVICE_ACCOUNT_KEY_ID`, `UPM_SERVICE_ACCOUNT_KEY_SECRET`,
  `UPM_ORG_ID`: a Unity Cloud service account with the organization-level role "Package Manager Package Signer")
  and attaches `com.jasonxudeveloper.nino-<version>.tgz` to the Unity tag's release; OpenUPM tracks Nino with
  `trackingMode: githubRelease` and publishes only that asset, so a release whose `unity` job failed is missing on
  OpenUPM until it is re-run. A pre-release's `vX.Y.Z-preview.N` release exists only for that asset: report.yml
  skips it, and every "newest v4 release" lookup in report.yml leaves `-preview.` tags out (rc.10's README steps
  saw preview.210, published after rc.10, as the newest release and skipped the README; 4983c151).
