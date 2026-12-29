---
name: track-work
description: "How Nino's follow-ups are kept on GitHub - when to open an issue, its type, area and kind labels, milestone, body and checklist, what triage.yml sets by itself, closing with a result, and the gh api commands. Use when creating, extending, labeling, moving or closing an issue or milestone, when something found in passing is not fixed now, or when an issue landed in the wrong milestone. Triggers: open an issue, file an issue, new issue, follow-up, milestone, label, kind:, area:, sub-issue, triage, close the issue, 开个 issue, 开 issue, 提 issue, 记成 issue, 记个 issue, 里程碑, issue 标签, 后续, 跟进, 待办, 关闭 issue."
metadata:
  internal: true
  triggers: "issue, 哪个版本的里程碑"
---

# Tracking work (issues, milestones, labels)

Work that outlives the session is tracked on GitHub so a fresh session finds it: open the issue yourself, without
asking, and give the owner its link.

- **When**: every follow-up not finished now (a measurement still owed, a bug found in passing, a gap between
  runtimes, a decision for the owner, a user's report), one issue per concern. Search the open issues first and
  extend a match rather than opening a second (`gh api -X GET search/issues -f q='repo:JasonXuDeveloper/Nino is:issue
  is:open <words>'`). Several steps toward one goal: a parent issue with sub-issues, or a checklist in one.
- **Milestone**: leave it to `triage.yml`, which sets it when the issue opens, by the owner's rule from the latest
  release tag and the `kind:` label (`milestone_title` in `.github/scripts/triage/triage.py`: during an rc, a bug, perf
  or docs issue goes to that version, a feature or any other kind to the next minor). Set the `kind:` label when
  creating the issue so the rule has it; set a milestone yourself only to move an issue the owner moved, or when
  triage gave none (a question, an unknown kind), and then take an open one (`gh api
  'repos/JasonXuDeveloper/Nino/milestones?state=open'`), never a name typed from memory. An issue has one milestone,
  so a theme inside a release (.NET 11) is a label, never a second milestone (the owner's choice).
- **Type** (issue types, not labels): `Bug` (wrong bytes or behavior, a crash, a regression), `Feature` (a new
  capability), `Task` (a measurement, decision, cleanup or refactor).
- **Labels**: one or more `area: <part>` (core, generator, analyzer, codegen, benchmarks, docs, go, rust,
  typescript, unity, or a theme such as `area: dotnet-11`) and one or more `kind: <work>` (bug, feature, perf, docs,
  question, platform, refactor, simd, test; every kind label has the prefix, GitHub's `enhancement`,
  `documentation` and `question` are gone). A new label only when none fits, created with a color and a description in the same
  family (areas: one hue per part, languages in their brand color; kinds: bug red, perf green, simd teal, the rest
  light). Dependabot's labels (`dependencies`, `.NET`, `github_actions`) stay its own.
- **Voice**: issues, pull requests and comments are posted under the owner's GitHub account, so write them as the
  project speaks, never about "the owner" in the third person ("Not planned: ...", not "Not planned, the owner's
  decision"); a decision is stated as made, with its reason.
- **Body**: the title is imperative and says what done is ("Measure X on Y", "Fix Z"). The body says what and why
  with the evidence (commit, run id, per-CPU numbers, stack trace), a checklist of what done means, `Due before
  rc.N.` when it blocks a release. A milestone's description says what the
  release is for, its groups of issues and when it is done; update it when issues move in or out.
- **Triage**: `triage.yml` runs on every issue opened or reopened (`.github/scripts/triage/triage.py`): it adds
  the `area: *` labels picked in an issue form, a milestone computed from the latest release tag (only when the issue
  has none), and asks Claude Haiku once for the kind, areas, a duplicate, a parent and a suggested split. It never
  overrides a label or milestone a person set, never closes or edits an issue, never creates an issue or a label: a
  duplicate gets the `duplicate` label and a comment, a split only a comment, and an issue no `area:` label fits a
  comment naming the area it suggests (a maintainer creates it, as above, with its option in the forms); on a
  maintainer's own issue that comment goes to the run's summary instead, since a comment emails the issue's author.
  It reads every `kind:` label for the milestone rule (`KIND_ALIASES`: `simd` counts as perf; platform, refactor and
  test as other). The forms in `.github/ISSUE_TEMPLATE` carry the kind label and the type; a new `area:` label also
  gets an option in each form's Area dropdown (the label without its prefix).
- **Closing**: `Closes #N` in the fixing commit's body, or a comment with the result (runner numbers, the commit)
  and close with a reason (`completed`, `not_planned`, `duplicate`).

The commands (REST through `gh api`; GraphQL is blocked in cloud sessions; the GitHub MCP `issue_write` takes
`type`, `milestone` and `labels` too). `R=repos/JasonXuDeveloper/Nino`:

```bash
gh api $R/issues -f title='...' -f type=Task -f 'labels[]=area: core' -f 'labels[]=kind: perf' -f body="$BODY"  # triage adds the milestone
gh api -X PATCH $R/issues/<n> -f type=Bug -F milestone=<number>                     # retype, move to a milestone
gh api $R/issues/<n>/labels -f 'labels[]=area: unity'                               # add labels (keeps the others)
gh api -X PATCH $R/issues/<n> -f state=closed -f state_reason=completed            # close
gh api $R/labels -f name='area: x' -f color=1f6feb -f description='...'            # new label
gh api -X PATCH "$R/labels/$(python3 -c 'import urllib.parse,sys;print(urllib.parse.quote(sys.argv[1]))' 'area: x')" -f color=8250df -f description='...'
gh api $R/milestones -f title='v4.1.0' -f description="$DESC"                       # new milestone
gh api -X PATCH $R/milestones/<number> -F description=@desc.md                     # edit (title, state, due_on too)
gh api -X DELETE $R/milestones/<number>                                            # delete (move its issues first)
```
