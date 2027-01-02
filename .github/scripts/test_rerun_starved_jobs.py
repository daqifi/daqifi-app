#!/usr/bin/env python3
"""Self-test for rerun_starved_jobs.py.

The script's value is in re-running ONLY the runs that failed for no reason in the diff.
A wrong "re-run" hides a flaky test behind a second attempt or spends a scarce macOS slot
on a superseded commit, and a passing CI run would show neither, so every refusal is a
case here. The starved-job shape (cancelled, runner_name '', no steps) is copied from
real runs, e.g. 47911809513 and 47908928603.

Run directly (`python3 test_rerun_starved_jobs.py`); no test framework needed.
Exits 0 if every case behaves, 1 otherwise.
"""

from __future__ import annotations

import contextlib
import copy
import io
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import rerun_starved_jobs as rsj  # noqa: E402

REPO = "daqifi/daqifi-app"
RUN_ID = 47908928603

failures: list[str] = []


def check(name: str, expected: bool, result: tuple[bool, str]) -> None:
    ok = result[0] == expected
    print(f"{'ok  ' if ok else 'FAIL'} {name}: {result[1]}")
    if not ok:
        failures.append(name)


MACOS = ["macos-latest"]
LINUX = ["ubuntu-latest"]


def ran(name: str, conclusion: str = "success", labels: list[str] = LINUX) -> dict:
    return {"name": name, "conclusion": conclusion, "runner_name": "GitHub Actions 1000034323",
            "steps": [{"name": "Set up job"}], "labels": labels}


def starved(name: str = "Desktop head on macOS", labels: list[str] = MACOS) -> dict:
    return {"name": name, "conclusion": "cancelled", "runner_name": "", "steps": [],
            "labels": labels}


def skipped(name: str) -> dict:
    return {"name": name, "conclusion": "skipped", "runner_name": None, "steps": [],
            "labels": LINUX}


def good_run() -> dict:
    return {"id": RUN_ID, "event": "pull_request", "status": "completed",
            "conclusion": "failure", "run_attempt": 1, "workflow_id": 7,
            "head_branch": "claude/some-branch", "created_at": "2026-12-06T20:13:53Z"}


def good_jobs() -> list[dict]:
    return [ran("CI script self-tests"), skipped("Merge-queue reuse check"),
            ran("Library + Desktop head + capture harness"), ran("HeadlessBench scripted states"),
            ran("Android head"), ran("iOS head", labels=MACOS), ran("Avalonia version lockstep"),
            starved(), skipped("Record the green tree")]


def main() -> int:
    check("a run whose only problem is a starved macOS job is re-run", True,
          rsj.decide(good_run(), good_jobs(), [good_run()]))

    jobs = good_jobs()
    jobs[5] = starved("iOS head")
    check("two starved jobs are re-run together", True, rsj.decide(good_run(), jobs, []))

    run = good_run(); run["run_attempt"] = 2
    check("attempt 2 is re-run once more", True, rsj.decide(run, good_jobs(), []))

    run = good_run(); run["run_attempt"] = 3
    check("attempt 3 is left for a person", False, rsj.decide(run, good_jobs(), []))

    for event in ("schedule", "workflow_dispatch"):
        run = good_run(); run["event"] = event; run["head_branch"] = "main"
        check(f"a starved {event} run is re-run", True, rsj.decide(run, good_jobs(), [run]))

    run = good_run(); run["event"] = "merge_group"
    check("a merge_group run is never re-run", False, rsj.decide(run, good_jobs(), []))

    run = good_run(); run["conclusion"] = "cancelled"
    check("a cancelled (superseded) run is never re-run", False, rsj.decide(run, good_jobs(), []))

    run = good_run(); run["status"] = "in_progress"
    check("a run still in progress is left alone", False, rsj.decide(run, good_jobs(), []))

    jobs = good_jobs(); jobs[2] = ran("Library + Desktop head + capture harness", "failure")
    check("a real failure beside a starved job is NOT re-run", False,
          rsj.decide(good_run(), jobs, []))

    jobs = good_jobs(); jobs[4] = ran("Android head", "timed_out")
    check("a timed-out job counts as a real failure", False, rsj.decide(good_run(), jobs, []))

    jobs = good_jobs(); jobs[2] = ran("Library + Desktop head + capture harness", "cancelled")
    check("a job cancelled after it got a runner is NOT re-run", False,
          rsj.decide(good_run(), jobs, []))

    jobs = good_jobs(); jobs[7] = ran("Desktop head on macOS", "failure")
    check("a run with no starved job is not re-run", False, rsj.decide(good_run(), jobs, []))

    # The run failed, yet no job failed, was cancelled or was starved — the shape a
    # startup_failure or an odd conclusion leaves. Nothing here is this script's to fix.
    jobs = good_jobs(); jobs[7] = ran("Desktop head on macOS", "startup_failure")
    check("a failure with no starved job and no failed job is not re-run", False,
          rsj.decide(good_run(), jobs, []))

    # A run that concluded failure with every job green or skipped: GitHub's word
    # against its own jobs. Nothing was starved, so nothing here is this script's.
    jobs = good_jobs(); jobs[7] = ran("Desktop head on macOS", labels=MACOS)
    check("a failed run whose jobs all passed is not re-run", False,
          rsj.decide(good_run(), jobs, []))

    # Review round 1 on #942: both of these were approved before the macOS and
    # allowlist rules.
    jobs = good_jobs(); jobs[7] = ran("Desktop head on macOS", labels=MACOS)
    jobs[3] = starved("HeadlessBench scripted states", labels=LINUX)
    check("a starved LINUX job is not this script's to re-run", False,
          rsj.decide(good_run(), jobs, []))

    jobs = good_jobs(); jobs[3] = starved("HeadlessBench scripted states", labels=LINUX)
    check("a starved macOS job beside a starved Linux job is not re-run", False,
          rsj.decide(good_run(), jobs, []))

    jobs = good_jobs(); jobs[5] = starved("iOS head")
    jobs[4] = ran("Android head", "action_required")
    check("a starved macOS job beside an action_required job is not re-run", False,
          rsj.decide(good_run(), jobs, []))

    jobs = good_jobs(); jobs[4] = ran("Android head", "neutral")
    check("an unknown conclusion beside a starved job is not re-run", False,
          rsj.decide(good_run(), jobs, []))

    jobs = good_jobs(); jobs[7] = dict(starved(), labels=None)
    check("a starved job with no labels is not known to be macOS", False,
          rsj.decide(good_run(), jobs, []))

    jobs = good_jobs(); jobs[7] = dict(starved(), runner_name="GitHub Actions 1")
    check("a cancelled job WITH a runner is not starved", False, rsj.decide(good_run(), jobs, []))

    jobs = good_jobs(); jobs[7] = dict(starved(), steps=[{"name": "Set up job"}])
    check("a cancelled job WITH steps is not starved", False, rsj.decide(good_run(), jobs, []))

    newer = dict(good_run(), id=RUN_ID + 1, created_at="2026-12-06T20:20:00Z")
    check("a superseded commit is not re-run", False,
          rsj.decide(good_run(), good_jobs(), [good_run(), newer]))

    older = dict(good_run(), id=RUN_ID - 1, created_at="2026-12-06T20:00:00Z")
    check("an OLDER run on the branch does not count as superseding", True,
          rsj.decide(good_run(), good_jobs(), [older]))

    check("a run with no jobs listed is refused", False, rsj.decide(good_run(), [], []))

    run = good_run(); run["run_attempt"] = None
    check("a missing run_attempt is refused", False, rsj.decide(run, good_jobs(), []))

    # main(): the request goes out only on a re-run decision, and never on --dry-run.
    def make_get(run: dict, jobs: list[dict], newer: list[dict]):
        def get(path: str):
            if path.endswith(f"/runs/{RUN_ID}"):
                return copy.deepcopy(run)
            if "/attempts/" in path:
                return {"jobs": copy.deepcopy(jobs)}
            if "/workflows/" in path and f"event={run['event']}&" in path:
                return {"workflow_runs": copy.deepcopy(newer)}
            raise AssertionError(f"unexpected GET {path}")
        return get

    posts: list[str] = []
    out = io.StringIO()
    with contextlib.redirect_stdout(out):
        code = rsj.main(["--repo", REPO, "--run-id", str(RUN_ID)],
                        get=make_get(good_run(), good_jobs(), []), post=posts.append)
    check("main() requests the re-run", True,
          (code == 0 and posts == [f"/repos/{REPO}/actions/runs/{RUN_ID}/rerun-failed-jobs"],
           f"exit {code}, posts {posts}"))

    posts.clear()
    nightly = dict(good_run(), event="schedule", head_branch="main")
    with contextlib.redirect_stdout(io.StringIO()):
        code = rsj.main(["--repo", REPO, "--run-id", str(RUN_ID)],
                        get=make_get(nightly, good_jobs(), []), post=posts.append)
    check("main() compares a nightly run with nightly runs", True,
          (code == 0 and len(posts) == 1, f"exit {code}, posts {posts}"))

    posts.clear()
    with contextlib.redirect_stdout(io.StringIO()):
        code = rsj.main(["--repo", REPO, "--run-id", str(RUN_ID), "--dry-run"],
                        get=make_get(good_run(), good_jobs(), []), post=posts.append)
    check("--dry-run requests nothing", True, (code == 0 and not posts, f"exit {code}, posts {posts}"))

    jobs = good_jobs(); jobs[2] = ran("Library + Desktop head + capture harness", "failure")
    with contextlib.redirect_stdout(io.StringIO()):
        code = rsj.main(["--repo", REPO, "--run-id", str(RUN_ID)],
                        get=make_get(good_run(), jobs, []), post=posts.append)
    check("main() requests nothing on a refusal", True, (code == 0 and not posts, f"exit {code}"))

    def broken_get(path: str):
        raise OSError("HTTP 502")
    with contextlib.redirect_stdout(io.StringIO()):
        code = rsj.main(["--repo", REPO, "--run-id", str(RUN_ID)], get=broken_get, post=posts.append)
    check("an unreadable run exits 2, never 0", True, (code == 2 and not posts, f"exit {code}"))

    def broken_post(path: str):
        raise OSError("HTTP 403")
    with contextlib.redirect_stdout(io.StringIO()):
        code = rsj.main(["--repo", REPO, "--run-id", str(RUN_ID)],
                        get=make_get(good_run(), good_jobs(), []), post=broken_post)
    check("a refused re-run request exits 1", True, (code == 1, f"exit {code}"))

    saved = os.environ.pop("GH_TOKEN", None)
    try:
        with contextlib.redirect_stdout(io.StringIO()):
            code = rsj.main(["--repo", REPO, "--run-id", str(RUN_ID)])
    finally:
        if saved is not None:
            os.environ["GH_TOKEN"] = saved
    check("no token exits 2", True, (code == 2, f"exit {code}"))

    if failures:
        print(f"\n{len(failures)} case(s) FAILED: {', '.join(failures)}")
        return 1
    print("\nall cases ok")
    return 0


if __name__ == "__main__":
    sys.exit(main())
