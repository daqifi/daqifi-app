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
MSBuild file that names it, explicitly or by a glob such as `../docs/**/*`. So the
script reads every MSBuild file at the head revision (equal to the base's whenever the
diff is markdown only) and builds when a changed file is one that some attribute or
property could name. An entry it cannot resolve, such as `$(SomeRoot)/**`, makes every
markdown file a possible input, and the run builds.

What it never does: say "docs only" on doubt. An empty diff, a missing base, a git
error, or any path it cannot classify gives docs_only=false, and the full build runs.
The script exits 0 in every one of those cases, so a bug in it costs a full build and
never fails the run.

Usage (in the workflow):
    docs_only_change.py --base <rev> --head HEAD
<rev> is the tree the run is compared against, and the workflow passes one only when it
is main: main is always a built tree, because nothing reaches it except through the
merge queue, and every queue entry is either built or differs from a built main only in
docs. Against any other base (a stacked PR's feature branch, say) a skip would vouch for
code nobody built, so the workflow passes no base and this script says false. Writes `docs_only=true|false`
and `reason=...` to $GITHUB_OUTPUT when that is set, and always prints them.
"""

from __future__ import annotations

import argparse
import fnmatch
import os
import posixpath
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass, field
from typing import Callable, Iterable

# A directory holding any of these is an MSBuild project directory.
PROJECT_SUFFIXES = (".csproj", ".fsproj", ".vbproj", ".shproj", ".projitems", ".proj")

MSBUILD_SUFFIXES = PROJECT_SUFFIXES + (".props", ".targets")

# An entry starting with one of these is under the evaluating project's own directory
# (its sources or its build output), which the project-directory rule already covers.
# `$(PublishDir)**/*` in MacAppBundle.targets is the case in this repo.
INSIDE_PROJECT_PREFIXES = (
    "$(MSBuildProjectDirectory)", "$(ProjectDir)", "$(PublishDir)", "$(OutDir)",
    "$(OutputPath)", "$(TargetDir)", "$(IntermediateOutputPath)",
    "$(BaseIntermediateOutputPath)", "$(BaseOutputPath)",
)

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


@dataclass
class MdInputs:
    """Markdown outside every project directory that an MSBuild file could read."""
    files: set[str] = field(default_factory=set)      # explicit paths
    roots: set[str] = field(default_factory=set)      # glob roots ('' is the whole repo)
    unknown: list[str] = field(default_factory=list)  # entries it cannot resolve
    origin: dict[str, str] = field(default_factory=dict)  # path or root -> where named

    def covering(self, path: str) -> str | None:
        """Where `path` is named, or None if no MSBuild file can read it."""
        if path in self.files:
            return self.origin[path]
        for root in self.roots:
            if root == "" or path.startswith(root + "/"):
                return self.origin[root]
        return None


def _could_name_md(entry: str) -> bool:
    last = entry.replace("\\", "/").rstrip("/").rsplit("/", 1)[-1].lower()
    if any(c in last for c in "*?"):
        return fnmatch.fnmatchcase("a.md", last)
    return last.endswith(".md")


def _static_prefix(path: str) -> str:
    """The directory part of a glob before its first wildcard segment."""
    parts = []
    for seg in path.split("/"):
        if any(c in seg for c in "*?"):
            break
        parts.append(seg)
    return "/".join(parts)


def _resolve(entry: str, msbuild_file: str, inputs: MdInputs, dirs: set[str]) -> None:
    where = f"{msbuild_file}: {entry}"
    e = entry.replace("\\", "/")
    if e.startswith(INSIDE_PROJECT_PREFIXES):
        return
    if e.startswith("$(MSBuildThisFileDirectory)"):
        rel, base = e[len("$(MSBuildThisFileDirectory)"):].lstrip("/"), posixpath.dirname(msbuild_file)
    elif re.search(r"[$@%]\(", e) or e.startswith("/") or re.match(r"[A-Za-z]:", e):
        inputs.unknown.append(where)
        return
    elif msbuild_file.endswith(PROJECT_SUFFIXES):
        rel, base = e, posixpath.dirname(msbuild_file)
    else:
        # A relative item path in an imported .props/.targets is relative to whichever
        # project imports it. Without `..` that stays inside that project; with it, the
        # target depends on the importer, so it cannot be resolved here.
        if ".." in e.split("/"):
            inputs.unknown.append(where)
        return
    target = posixpath.normpath(posixpath.join(base, rel))
    if target == ".":
        target = ""
    if target == ".." or target.startswith("../"):
        return  # outside the repository, so it names no file a PR can change
    is_glob = any(c in target for c in "*?")
    anchor = _static_prefix(target) if is_glob else target
    if in_project(anchor, dirs) is not None:
        return  # everything it can match is inside that project
    if is_glob:
        inputs.roots.add(anchor)
    else:
        inputs.files.add(target)
    inputs.origin.setdefault(anchor, where)


def md_inputs(git: Git, rev: str, dirs: set[str]) -> MdInputs:
    """Scan every MSBuild file at `rev`: every attribute value and element text, one
    `;`-separated entry at a time, for anything that could name a markdown file."""
    inputs = MdInputs()
    paths = split_z(git(["ls-tree", "-r", "-z", "--name-only", rev]))
    for path in sorted(p for p in paths if p.endswith(MSBUILD_SUFFIXES)):
        try:
            root = ET.fromstring(git(["show", f"{rev}:{path}"]))
        except ET.ParseError as e:
            inputs.unknown.append(f"{path}: not XML ({e})")
            continue
        for el in root.iter():
            for value in [*el.attrib.values(), el.text or ""]:
                for entry in value.split(";"):
                    entry = entry.strip()
                    if entry and _could_name_md(entry):
                        _resolve(entry, path, inputs, dirs)
    return inputs


def classify(changed: list[str], dirs: set[str],
             inputs: MdInputs | None = None) -> tuple[bool, str]:
    inputs = inputs or MdInputs()
    if not changed:
        return False, "the diff is empty, so there is nothing to call docs-only"
    for path in sorted(changed):
        if not path.endswith(".md"):
            return False, f"{path} is not markdown"
    if inputs.unknown:
        return False, (f"cannot resolve MSBuild entry {inputs.unknown[0]}, so any "
                       "markdown file may be a build input")
    for path in sorted(changed):
        owner = in_project(path, dirs)
        if owner is not None:
            return False, (f"{path} is inside the project directory "
                           f"'{owner or '.'}', where a glob can make it a build input")
        named = inputs.covering(path)
        if named is not None:
            return False, f"{path} can be read by the build ({named})"
    return True, f"all {len(changed)} changed file(s) are markdown outside every project"


def decide(base: str, head: str, git: Git = run_git) -> tuple[bool, str]:
    if not base:
        return False, "no base revision was given"
    try:
        changed = split_z(git(["diff", "--name-only", "--no-renames", "-z",
                               base, head, "--"]))
        dirs = project_dirs(git, base) | project_dirs(git, head)
        inputs = md_inputs(git, head, dirs)
    except (subprocess.CalledProcessError, OSError) as e:
        detail = getattr(e, "stderr", "") or str(e)
        return False, f"git failed: {detail.strip()}"
    return classify(changed, dirs, inputs)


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
