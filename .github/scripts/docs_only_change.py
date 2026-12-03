#!/usr/bin/env python3
"""Decide whether a build.yml run changes documentation and nothing else.

Why this exists. A run of build.yml holds 2 of the org's 5 concurrent macOS runners for
3-4 minutes. A pull request that changes only markdown cannot change what those jobs
build, so building it spends that capacity for no information. Over 2026-11-21..12-02,
5 of 60 merged PRs were docs-only (#751, #752, #754, #756, #758), all from release work.

What counts as docs. Every changed path, on both sides of the diff, must be a `.md` file
OUTSIDE every MSBuild project directory. Inside a project directory the default item
globs, and explicit ones such as `<None Update="Fixtures\\**" CopyToOutputDirectory=...>`
in the test project, can make any file a build or test input, so a `.md` there gives a
full build. Outside every project directory a file only reaches a build through an
explicit include. BUILD_INPUT_MD lists those, and the self-test scans the repo to keep
that list complete.

What it never does: say "docs only" on doubt. An empty diff, a missing base, a git
error, or any path it cannot classify gives docs_only=false, and the full build runs.
The script exits 0 in every one of those cases, so a bug in it costs a full build and
never fails the run.

Usage (in the workflow):
    docs_only_change.py --base <rev> --head HEAD
<rev> is the tree the run is compared against: main, which is always a built tree,
because nothing reaches main except through the merge queue, and every queue entry is
either built or differs from a built main only in docs. Writes `docs_only=true|false`
and `reason=...` to $GITHUB_OUTPUT when that is set, and always prints them.
"""

from __future__ import annotations

import argparse
import os
import posixpath
import subprocess
import sys
from typing import Callable, Iterable

# A directory holding any of these is an MSBuild project directory.
PROJECT_SUFFIXES = (".csproj", ".fsproj", ".vbproj", ".shproj", ".projitems", ".proj")

# Markdown OUTSIDE every project directory that an MSBuild file names as an item anyway,
# resolved to repo paths. A change to one of these builds. test_docs_only_change.py scans
# every MSBuild file in the repo and fails if an item names a .md that is not listed here.
BUILD_INPUT_MD = {
    # OxyPlot.Avalonia.csproj packs `$(MSBuildThisFileDirectory)../../README.md` when
    # GeneratePackageOnBuild is set. This repo never packs it and the file does not
    # exist, but the vendored csproj still names it.
    "third_party/README.md",
}

Git = Callable[[list[str]], str]


def run_git(args: list[str]) -> str:
    return subprocess.run(["git", *args], check=True, capture_output=True,
                          text=True).stdout


def split_z(out: str) -> list[str]:
    return [p for p in out.split("\0") if p]


def project_dirs(git: Git, rev: str) -> set[str]:
    """Directories (posix, '' for the root) that hold a project file at `rev`."""
    paths = split_z(git(["ls-tree", "-r", "-z", "--name-only", rev]))
    return {posixpath.dirname(p) for p in paths if p.endswith(PROJECT_SUFFIXES)}


def in_project(path: str, dirs: Iterable[str]) -> str | None:
    for d in dirs:
        if d == "" or path == d or path.startswith(d + "/"):
            return d
    return None


def classify(changed: list[str], dirs: set[str]) -> tuple[bool, str]:
    if not changed:
        return False, "the diff is empty, so there is nothing to call docs-only"
    for path in sorted(changed):
        if not path.endswith(".md"):
            return False, f"{path} is not markdown"
        if path in BUILD_INPUT_MD:
            return False, f"{path} is named as an item by an MSBuild file"
        owner = in_project(path, dirs)
        if owner is not None:
            return False, (f"{path} is inside the project directory "
                           f"'{owner or '.'}', where a glob can make it a build input")
    return True, f"all {len(changed)} changed file(s) are markdown outside every project"


def decide(base: str, head: str, git: Git = run_git) -> tuple[bool, str]:
    if not base:
        return False, "no base revision was given"
    try:
        changed = split_z(git(["diff", "--name-only", "--no-renames", "-z",
                               base, head, "--"]))
        dirs = project_dirs(git, base) | project_dirs(git, head)
    except (subprocess.CalledProcessError, OSError) as e:
        detail = getattr(e, "stderr", "") or str(e)
        return False, f"git failed: {detail.strip()}"
    return classify(changed, dirs)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--base", required=True,
                        help="revision to compare against; empty gives a full build")
    parser.add_argument("--head", default="HEAD")
    args = parser.parse_args(argv)

    try:
        docs_only, reason = decide(args.base, args.head)
    except Exception as e:  # noqa: BLE001 — any bug must give a full build, not a red run
        docs_only, reason = False, f"unexpected error: {e!r}"

    value = "true" if docs_only else "false"
    print(f"docs_only={value}")
    print(f"reason={reason}")
    out = os.environ.get("GITHUB_OUTPUT")
    if out:
        with open(out, "a", encoding="utf-8") as f:
            f.write(f"docs_only={value}\n")
            f.write(f"reason={reason.replace(chr(10), ' ')}\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
