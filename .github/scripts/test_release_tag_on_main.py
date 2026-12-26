#!/usr/bin/env python3
"""Self-test for the step in release.yml that refuses a tag on a commit that is not on main.

A signed release must hold code that was reviewed and merged. It is easy to tag the wrong commit:
the branch of the version bump still has the right version number after its pull request was
squash-merged, but not the other pull requests that were merged since.

The step is run as it is in the workflow, in a new clone of a small repository.

Exit codes match the other guards in this directory:

    0  every case passed
    1  the step misbehaved, or the workflow has no such step
    2  the test could not run
"""

from __future__ import annotations

import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import textwrap

WORKFLOW = pathlib.Path(__file__).resolve().parents[1] / "workflows" / "release.yml"
NAME = "Refuse a commit that is not on main"


def step_script() -> str | None:
    text = WORKFLOW.read_text(encoding="utf-8")
    match = re.search(rf"- name: {NAME}\n.*?\n +run: \|\n(.*?)(?=\n\n|\n +- )", text, re.DOTALL)
    return textwrap.dedent(match.group(1)) if match else None


def git(root: pathlib.Path, *args: str) -> str:
    return subprocess.run(
        ["git", "-c", "user.name=test", "-c", "user.email=test@example.invalid", *args],
        cwd=root, check=True, capture_output=True, text=True).stdout.strip()


def commit(root: pathlib.Path, name: str) -> str:
    (root / name).write_text(name, encoding="utf-8")
    git(root, "add", ".")
    git(root, "commit", "-q", "-m", name)
    return git(root, "rev-parse", "HEAD")


def main() -> int:
    bash = shutil.which("bash")
    if bash is None:
        print("::error::This test needs bash.")
        return 2
    script = step_script()
    if script is None:
        print(f"::error::release.yml has no step \"{NAME}\": it signs a tag on any commit.")
        return 1

    failed = 0
    with tempfile.TemporaryDirectory() as directory:
        base = pathlib.Path(directory)
        origin, clone = base / "origin", base / "clone"
        origin.mkdir()
        git(origin, "init", "-q", "-b", "main")
        first = commit(origin, "first")
        git(origin, "checkout", "-q", "-b", "bump")
        bump = commit(origin, "bump")
        git(origin, "checkout", "-q", "main")
        newest = commit(origin, "newest")
        git(base, "clone", "-q", str(origin), str(clone))

        cases = [
            ("the newest commit of main", newest, "false", True),
            ("an older commit of main", first, "false", True),
            ("a branch that was squash-merged", bump, "false", False),
            ("a branch, allowed by hand", bump, "true", True),
            ("a branch, on a tag push (no input)", bump, "", False),
        ]
        for name, sha, allow, accepted in cases:
            git(clone, "checkout", "-q", "--detach", sha)
            result = subprocess.run(
                [bash, "-c", script], cwd=clone, capture_output=True, text=True, timeout=60,
                env={**os.environ, "TAG": "v9.9.9", "ALLOW": allow})
            if (result.returncode == 0) != accepted:
                failed += 1
                print(f"::error::{name}: exit {result.returncode}. {(result.stdout + result.stderr).strip()}")
    if failed:
        return 1
    print(f"release.yml tag check: all {len(cases)} cases passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
