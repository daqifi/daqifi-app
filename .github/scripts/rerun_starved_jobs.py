#!/usr/bin/env python3
"""Re-run a Build whose only failure is a macOS job that never got a runner.

Why this exists. GitHub sometimes never assigns a runner to a macOS job: it sits queued,
then GitHub cancels it with no runner name and no steps ("The job was not acquired by
Runner of type hosted even after multiple attempts"). Nothing in the diff causes it, and
a re-run of the same commit passes. Over 2026-11-23..12-07 that happened on 20 of 319
green pull-request runs. Each then waited for a person to press re-run: a median of
18 min, at worst 122 min. Those waits were most of the p90 time to green (13.1 min
overall; 9.4 min over first attempts only).

What it decides. `decide` re-runs the failed jobs ONLY when every one of these holds:
  * the run is for a pull request, or it is the nightly run or one started by hand (a
    cancelled merge_group job has already ejected the PR from the queue, and re-running
    cannot undo that);
  * the run concluded `failure`, not `cancelled` (a superseded or hand-cancelled run
    concludes `cancelled`);
  * it is attempt 1 or 2, so one commit is re-run at most twice by this script;
  * at least one job is starved: a MACOS job, cancelled, with no runner name and no
    steps. Only macOS runners have shown this; a Linux job with the same shape is not
    the failure this script knows, so it is left for a person;
  * every other job concluded `success` or `skipped`. An allowlist, not a list of bad
    conclusions: a real failure (re-running it only hides a flake, and autofix handles
    it), a job cancelled after it got a runner, an `action_required` that a re-run cannot
    approve, and any conclusion GitHub adds later are all refusals;
  * no newer Build run of the same kind exists for the same branch (the commit was superseded, so a
    re-run would spend a macOS slot on a stale tree).
Anything else, including an unexpected API shape, is a refusal: this script exists to
save a person a click, never to change a verdict.

Exit codes: 0 when a decision was made (re-run or not), 1 when the re-run request itself
failed, 2 when the run could not be read at all. 2 never reads as a pass: it fails the
job, so a broken script is visible rather than silently never re-running anything.

Usage (in .github/workflows/rerun-starved-jobs.yml):
    rerun_starved_jobs.py --repo OWNER/NAME --run-id N [--dry-run]
Reads GH_TOKEN from the environment.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import urllib.parse
import urllib.request
from typing import Any, Callable

EVENTS = ("pull_request", "schedule", "workflow_dispatch")
MAX_ATTEMPT = 2  # re-run after attempt 1 or 2; a third starve is worth a person's look

Get = Callable[[str], Any]
Post = Callable[[str], None]


def is_starved(job: dict) -> bool:
    return (job.get("conclusion") == "cancelled"
            and not job.get("runner_name")
            and not job.get("steps"))


def is_macos(job: dict) -> bool:
    # The label the job asked for (runs-on), which a starved job still carries even
    # though it never got a runner. Read on starved jobs in runs 47908928603 and
    # 47911809513: ["macos-latest"].
    return any(str(label).startswith("macos") for label in job.get("labels") or [])


def decide(run: dict, jobs: list[dict], newer_runs: list[dict]) -> tuple[bool, str]:
    if run.get("event") not in EVENTS:
        return False, f"event is {run.get('event')!r}, not one of {', '.join(EVENTS)}"
    if run.get("status") != "completed" or run.get("conclusion") != "failure":
        return False, (f"run is {run.get('status')}/{run.get('conclusion')}, "
                       "not completed/failure")
    attempt = run.get("run_attempt")
    if not isinstance(attempt, int) or attempt < 1:
        return False, f"run_attempt is {attempt!r}, not a positive integer"
    if attempt > MAX_ATTEMPT:
        return False, f"already on attempt {attempt}; not re-running past {MAX_ATTEMPT + 1}"
    if not jobs:
        return False, "the run lists no jobs"
    starved = [j for j in jobs if is_starved(j) and is_macos(j)]
    if not starved:
        return False, "no macOS job was starved of a runner"
    others = [j for j in jobs if j not in starved
              and j.get("conclusion") not in ("success", "skipped")]
    if others:
        named = ", ".join(f"{j.get('name')} {j.get('conclusion')}" for j in others)
        return False, f"another job did not succeed or skip ({named})"
    newer = [r.get("id") for r in newer_runs
             if r.get("id") != run.get("id") and r.get("created_at", "") > run.get("created_at", "")]
    if newer:
        return False, f"superseded by a newer run on the same branch ({newer[0]})"
    return True, f"never got a runner: {', '.join(str(j.get('name')) for j in starved)}"


def github(token: str) -> tuple[Get, Post]:
    headers = {"Authorization": f"Bearer {token}",
               "Accept": "application/vnd.github+json",
               "X-GitHub-Api-Version": "2022-11-28"}

    def get(path: str) -> Any:
        request = urllib.request.Request("https://api.github.com" + path, headers=headers)
        with urllib.request.urlopen(request, timeout=30) as response:
            return json.load(response)

    def post(path: str) -> None:
        request = urllib.request.Request("https://api.github.com" + path, data=b"{}",
                                         headers=headers, method="POST")
        with urllib.request.urlopen(request, timeout=30):
            pass

    return get, post


def main(argv: list[str] | None = None, get: Get | None = None,
         post: Post | None = None) -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--repo", required=True)
    parser.add_argument("--run-id", required=True, type=int)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args(argv)

    if get is None or post is None:
        token = os.environ.get("GH_TOKEN", "")
        if not token:
            print("::error::GH_TOKEN is not set, so the run cannot be read")
            return 2
        get, post = github(token)

    base = f"/repos/{args.repo}/actions/runs/{args.run_id}"
    try:
        run = get(base)
        jobs = get(f"{base}/attempts/{run['run_attempt']}/jobs?per_page=100")["jobs"]
        branch = urllib.parse.quote(str(run.get("head_branch", "")), safe="")
        newer = get(f"/repos/{args.repo}/actions/workflows/{run['workflow_id']}/runs"
                    f"?branch={branch}&event={run['event']}&per_page=10")["workflow_runs"]
    except Exception as error:  # noqa: BLE001 — cannot run is exit 2, never a pass
        print(f"::error::could not read run {args.run_id}: {type(error).__name__}: {error}")
        return 2

    rerun, reason = decide(run, jobs, newer)
    print(f"run {args.run_id} attempt {run.get('run_attempt')}: "
          f"{'RE-RUN' if rerun else 'leave'} - {reason}")
    if not rerun or args.dry_run:
        return 0
    try:
        post(f"{base}/rerun-failed-jobs")
    except Exception as error:  # noqa: BLE001
        print(f"::error::the re-run request failed: {type(error).__name__}: {error}")
        return 1
    print("re-run of the failed jobs requested")
    return 0


if __name__ == "__main__":
    sys.exit(main())
