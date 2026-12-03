# Merge queue

The point of a merge queue is the failure that no amount of per-PR CI can catch: two
pull requests that each pass against `main` and break once both are in. Instead of
merging a PR's own (already-stale) head, GitHub builds a **merge group** — `main` plus
the queued PRs in order — and merges only if that tentative result is green. It also
means you can queue a stack of PRs and walk away, rather than babysitting
rebase-and-wait for each one.

**Status: live.** The ruleset on `main` is active and every merge goes through the
queue. See [How it is configured](#how-it-is-configured) for the settings actually in
force, and [What it cost](#what-it-cost) for the one workflow change that depended on
it.

## What is already done

`.github/workflows/build.yml` triggers on `merge_group`. That trigger is not optional:
a queue entry is built on a synthetic `refs/heads/gh-readonly-queue/main/pr-N-<sha>`
ref, and **a required check that lacks a `merge_group` trigger never reports on that
ref**. The entry does not fail fast — it sits until the queue's status-check timeout
expires and is then ejected, which looks like a broken queue rather than a missing
line of YAML.

Two properties of `build.yml` make it safe to build this way, and both are worth
preserving:

- **No job reads pull-request context.** Nothing references
  `github.event.pull_request`, `github.head_ref`, or `github.base_ref`, so every job
  behaves identically on a merge group. A new step that needs any of them must be
  gated on `github.event_name`.
- **`cancel-in-progress` is keyed on `pull_request` only.** A cancelled `merge_group`
  run reports as a *failed* required check, which ejects that PR from the queue and
  forces everything behind it to rebuild. Never broaden that condition to `true`.
- **There is no `push: branches: [main]` trigger, and that is load-bearing on the
  queue.** The `merge_group` run builds main-plus-one-PR squashed, which is exactly the
  commit that lands, so a push-triggered run rebuilt an already-built tree. It was
  removed. This is only safe while nothing can reach `main` outside the queue — see the
  `bypass_actors` note below. If that ever changes, the trigger must come back.

## Checks that are safe to require

Require only checks that run on `merge_group`. From `build.yml`:

| Check name | |
| --- | --- |
| `CI script self-tests` | guards' own tests |
| `Library + Desktop head + capture harness` | |
| `Desktop head on macOS` | macOS runner |
| `Android head` | |
| `iOS head` | macOS runner |
| `Avalonia version lockstep` | needs the three head jobs |

Three more jobs in `build.yml` are **not** to be required, and none needs to be:
`Merge-queue reuse check` runs on `merge_group` only, and `Record the green tree` runs on
`pull_request` only. Both report as skipped (a pass) on the other event. `Docs-only change
check` only decides whether the heavy jobs skip. See below.

## Reusing a green PR run of the same tree

A queue entry builds `main` plus one PR, squashed. When `main` has not moved since that
PR's last green run, the entry is byte-for-byte the tree the PR run already built. Over
2026-11-07..16 that was **18 of 53 queue entries (34%)**. Each one was a full rebuild,
with two macOS jobs and about 4 minutes added to the time to merge.

So on `merge_group`, the `Merge-queue reuse check` job looks for a green PR run of the
entry's exact git tree. If it finds and verifies one, it skips the four heavy jobs. The
required checks still report: a job skipped by its `if:` counts as Success. The
mechanism:

- A PR run in which **every** job passed uploads an artifact `green-tree-<tree>`, kept 1
  day. That is the `Record the green tree` job. `<tree>` is the tree of the commit that
  run checked out, which on `pull_request` is the test merge with `main`.
- `.github/scripts/merge_queue_reuse.py` accepts a candidate only if all of these hold:
  it is the same workflow file; the event is `pull_request`; the run is
  completed/success; it ran from a branch of this repository (never a fork, because a
  fork's run executes the fork's workflow and could name an artifact after someone
  else's tree); it finished within 24 h; and every job succeeded, other than the reuse
  check itself. Its self-test (`test_merge_queue_reuse.py`, run by `CI script
  self-tests`) has one case per refusal.
- **Every failure mode gives a full build.** That covers a script error, an API error, a
  timeout and a missing token. The heavy jobs use `!cancelled() && reuse != 'true'`,
  not the implicit `success()`. With `success()`, a failed reuse check would skip them,
  and skipped required checks pass, so the queue would merge an unbuilt tree. Keep
  that condition as it is.
- **Kill switch:** set the repository variable `CI_QUEUE_REUSE` to `off`.

If you add a required check, add it to the `--required` list in the `queue-reuse` job
too. The script already refuses any run in which some job did not succeed, so a missed
entry costs nothing in safety. The list makes the check say which job was missing.

**Do not require `Claimed bumps are actually applied`** (`dependabot-claims-check.yml`).
It verifies a Dependabot PR's description against its diff, and a merge group has no
single PR body to verify — it cannot be made merge-queue-aware, so it stays a
pull-request-time check. Requiring it would hang every queue entry until timeout. The
same reasoning applies to any future check whose input is the PR itself rather than
the resulting tree.

## Skipping docs-only changes

A change that touches only markdown cannot change what the heavy jobs build, but it still
held 2 of the org's 5 concurrent macOS runners for 3-4 minutes. Over 2026-11-21..12-02 that
was **5 of 60 merged PRs**, all from release work. So the `Docs-only change check` job
compares the tree being built with `main` and skips the four heavy jobs when the change is
only markdown. The required checks still report, for the same reason as above.

- **What counts as docs:** every changed path, on both sides of the diff (a rename counts
  as a delete plus an add), is a `.md` file **outside every MSBuild project directory**.
  Inside a project, a glob can make any file a build or test input: the test project
  copies `Fixtures/**` to its output, for example. Outside every project, a file reaches a
  build only through an MSBuild file that names it, explicitly or by a glob such as
  `../docs/**/*`. So `.github/scripts/docs_only_change.py` reads every MSBuild file,
  resolves each path entry (expanding `$(MSBuildThisFileDirectory)` and
  `$(MSBuildProjectDirectory)` before normalizing `..`), and builds when a changed file
  matches one by MSBuild's own glob rules. Those rules were checked against
  `dotnet msbuild -getItem` on 15 patterns. A property defined once in the repo as plain
  text is substituted, so `../docs/$(GuideName)` resolves. In an item include or an
  `Exists()` target, an entry it cannot resolve (`$(SomeRoot)/**`, `../docs/$(Undefined)`,
  or a `..` path in a `.props`) makes every markdown file a possible input, and the run
  builds. The script's docstring names what it does not follow and why. Today the scan finds one such name: OxyPlot's
  pack-only `third_party/README.md`.
- **Why it is safe:** the shortcut runs **only when the base is `main`**: the test merge's
  first parent on a `pull_request` whose base ref is `main`, and `merge_group.base_sha` on
  a queue for `main`. `main` is always a built tree, because nothing reaches it except
  through this queue, and every entry is either built or differs from a built `main` only
  in markdown. A PR stacked on a feature branch always builds: that branch has no checked
  build result, so a skip would report the platform checks green over unbuilt code.
- **Every failure mode gives a full build,** as with the reuse check: an empty diff, a
  missing base, a git error, or this job failing. The heavy jobs skip only on a literal
  `docs_only == 'true'`.
- **The job never skips itself.** `merge_queue_reuse.py` refuses a PR run in which any
  job but the reuse check was skipped, so a skipped docs-only job would silently turn off
  queue reuse. That is why the kill switch is read inside the step and not in an `if:`.
- **A docs-only PR run records no green tree,** because its heads did not build. Its
  queue entry skips on its own docs-only check instead.
- **Kill switch:** set the repository variable `CI_DOCS_SKIP` to `off`.

## How it is configured

Settled in **Settings → Rules → Rulesets** on `main` (ruleset `main`, enforcement
`active`). The settings in force, which are the ones the notes above reason about:

| Setting | Value |
| --- | --- |
| Merge method | `SQUASH` |
| Max entries to build concurrently | `2` |
| Min / max entries to merge | `1` / `1` |
| Min wait before merging | 5 minutes |
| Grouping strategy | `ALLGREEN` |
| Status-check timeout | 60 minutes |
| Required checks | the six in the table above |
| `bypass_actors` | **empty** |

Two of those rows are relied on elsewhere and should not be changed casually:

- **`max_entries_to_merge: 1`** keeps a queue entry equal to one PR. Batching merges a
  group as one unit, so one bad PR fails the whole batch and everything re-forms. It is
  also what makes the entry's build identical to the commit that lands, which is the
  premise of dropping the `push` trigger.
- **`bypass_actors: []`** is what makes `main` fully covered without a `push` trigger.
  Adding a bypass actor — an admin, an app, a deploy key — reopens the hole that trigger
  used to close. Add the trigger back in the same change, or do not add the actor.

Alongside the ruleset, the repository also forbids `non_fast_forward` on `main` and
requires a pull request (0 approvals, squash only).

## What it cost

Before the queue existed, every merge produced three full runs of `build.yml`: the PR's
own, then — once the queue arrived — the `merge_group` entry, then a `push` run on
`main`. Measured over one week: 58 `pull_request`, 13 `merge_group`, 13 `push`. The last
two are perfectly paired because they are the same tree.

That mattered because `build.yml` has two `macos-latest` jobs (`Desktop head on macOS`,
`iOS head`). At the time the repository was private, and macOS runners billed at **10×**
there. Each redundant run was about 10 minutes of wall clock at 10×, roughly a third of
this workflow's spend, for no new information. Dropping the `push` trigger removed it.

The queue still rebuilds *per entry*, so N queued PRs cost roughly N full builds. That
is why concurrency is 2 rather than the default 5.

**Update, 2026-11-17: the repository is public now, so the money argument is gone.**
GitHub-hosted minutes cost nothing on a public repository. What is still scarce is
**macOS capacity**. The `daqifi` org is on the Free plan, which allows 5 concurrent
macOS jobs across all of its repositories. Each `build.yml` run takes 2 of them. Two
building queue entries therefore hold 4, which leaves 1 for every open PR. Over
2026-11-07..16, 68 of 402 macOS jobs waited more than a minute for a runner, and the PR
p90 time to green (9.0 min) was double the p50 (4.5 min). So concurrency 2 is still
right, now for capacity reasons. Measure before you change it:
`python3 tools/ci-metrics/ci_metrics.py --since <date>` prints these numbers.
