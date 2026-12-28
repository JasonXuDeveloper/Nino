---
name: housekeeping
description: "Cleaning up after Nino work - which branches, worktrees, temporary builds and caches may go, how to prove a branch holds nothing that is lost, backing up what never landed, and what must stay. Use when a branch has landed, when an experiment is over, when the disk is full, or when asked to delete or clean up branches, worktrees or files under a temporary directory. Triggers: clean up branches, delete branch, stale branch, merged branch, worktree, git worktree, disk space, disk full, temporary files, leftovers, /private/tmp, 清理分支, 删分支, 远程分支, 本地分支, 很多分支, 磁盘, 占用, 缓存, 临时文件, 临时目录, 实验目录, 能清理, 可以删, 能删的, 删掉, 忘记清理."
metadata:
  internal: true
  triggers: "分支, worktrees, 清理, 清一下, tmp"
---

# Cleaning up

Work leaves branches, worktrees and builds behind, and nobody remembers later which of them matter. Clean each up when
its work is over, and prove first that nothing is lost.

## Branches

- **Delete a branch when its pull request has merged**, on GitHub and locally, with its worktree, in the same step. Why:
  after one long task 231 local and 64 remote branches were left, and telling the dead from the needed ones took
  longer than deleting each would have.
- **Prove what a branch holds before deleting it**, by its commits, not its name or age:
  `git merge-base --is-ancestor <branch> origin/<target>` (landed as it is); `git cherry origin/<target> <branch>`
  (`-`: the same patch landed under another id; `+`: it did not). A merge commit's own conflict resolution shows in
  neither. "Target" is `main` or the integration branch that goes into it.
- **Back up what never landed, then delete it**: `git bundle create .git/<name>.bundle <refs> --not origin/main ...`,
  `git bundle verify`, compare the number of refs in it with your list, and write each branch's name and commit to a
  file beside it. An experiment's result belongs in the skill that owns the technique (`optimize`, `benchmark`) before
  its branch goes.
- **Keep**: `main`, `v1`, `v2`, `v3`, `release-notes`, `bench/ab` and the bases an active A/B line names; a branch
  checked out in a worktree or with an open pull request; one an open issue or a skill names (search both); other
  people's branches and Dependabot's (it deletes its own). A branch you cannot tie to finished work of yours is the
  owner's to decide: list it with what it holds.
- `git branch -d` refuses a branch that is not merged into the current one; use `-D` only after the proof above.

## Worktrees, builds and caches

- Before removing a worktree, read `git -C <path> status --short`: uncommitted or untracked source is work, not a
  leftover. Then `git worktree remove <path>`, `git worktree prune`, and check that the path is gone.
- Remove an experiment's builds, emulator images and downloaded tools once its numbers are recorded; keep what a running
  process has open (`lsof +D <dir>`), the inputs of a run in flight, and notes nobody has read yet.
- Write literal, full paths into every `rm`, never a variable or a pattern that could match more, and look at the
  directory first. Delete only what this work made; anything else, name it and its size and ask.
- Report what went, what it freed (`df` before and after, not the sum of `du`: copies on APFS share blocks, and a
  sparse disk image counts far less than its size), and what stayed with the reason.
