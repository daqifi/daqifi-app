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
MSBuild file that names it, explicitly or by a glob such as `../docs/**/*` or
`../docs/RUNBOOK-*.md`. So the script reads every MSBuild file at the head revision
(equal to the base's whenever the diff is markdown only), resolves each path entry to
the repo, expanding `$(MSBuildThisFileDirectory)` and, in a project file,
`$(MSBuildProjectDirectory)` before normalizing `..`, and builds when a changed file
matches one, using MSBuild's own `*`, `?` and `**` rules, case-insensitively. A
property defined once in the repo as plain text is substituted, so `../docs/$(GuideName)`
resolves. Item includes and Exists() targets are read strictly: an entry there that it
cannot resolve, such as `$(SomeRoot)/**`, `../docs/$(Undefined)` or a `..` path in a
.props, makes every markdown file a possible input, and the run builds.

What it does not follow: a task parameter outside an item include built only from
properties (`<Copy SourceFiles="$(A)$(B)" />`), and a property set outside the repo
(the command line or the environment). Reading every such attribute strictly would
make error messages like `Text="... '$(Path)' ..."` unresolvable and switch the skip
off for every PR; MSBuild evaluation would need the SDK on every run and still not see
what a target does when it executes.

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

# Properties that expand to the evaluating project's own directory. In a project file
# that is the file's directory; in an imported .props/.targets it is the importer's.
PROJECT_DIR_PROPS = ("$(MSBuildProjectDirectory)", "$(ProjectDir)")
THIS_FILE_DIR = "$(MSBuildThisFileDirectory)"
# Properties that expand to a build-output directory, which by default is under the
# project directory and holds no source a PR changes. `$(PublishDir)**/*` in
# MacAppBundle.targets is the case in this repo. With `..` after one, the target
# depends on where the output went, so it cannot be resolved here.
OUTPUT_DIR_PROPS = ("$(PublishDir)", "$(OutDir)", "$(OutputPath)", "$(TargetDir)",
                    "$(IntermediateOutputPath)", "$(BaseIntermediateOutputPath)",
                    "$(BaseOutputPath)")
UNEXPANDED = re.compile(r"[$@%]\(")
PROPERTY_REF = re.compile(r"\$\(([A-Za-z_][A-Za-z0-9_.-]*)\)")
RESERVED_PROPS = {p[2:-1] for p in (THIS_FILE_DIR, *PROJECT_DIR_PROPS, *OUTPUT_DIR_PROPS)}

# Item types whose Include is a name, not a file path. Every OTHER item's Include and
# Update are read strictly: an entry with a reference this script cannot resolve
# builds, even when nothing in it looks like markdown, because `../docs/$(GuideName)`
# can name any file (review on #765).
NON_FILE_ITEMS = {
    "PackageReference", "PackageVersion", "GlobalPackageReference", "PackageDownload",
    "FrameworkReference", "ProjectCapability", "Using", "InternalsVisibleTo",
    "AssemblyAttribute", "SupportedPlatform", "TrimmerRootAssembly",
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


def glob_regex(pattern: str) -> re.Pattern[str]:
    """An MSBuild item glob as a regex over repo-relative posix paths: `**` is any number
    of directories, `*` any run of characters within one name, `?` one character.
    Case-insensitive, because Windows and macOS file systems are."""
    segs = pattern.split("/")
    out = ""
    for i, seg in enumerate(segs):
        last = i == len(segs) - 1
        if seg == "**":
            out += "(?:[^/]+/)*" + ("[^/]+" if last else "")
            continue
        piece = "".join("[^/]*" if c == "*" else "[^/]" if c == "?" else re.escape(c)
                        for c in seg)
        out += piece + ("" if last else "/")
    return re.compile(out, re.IGNORECASE)


@dataclass
class MdInputs:
    """What MSBuild files name outside the repo's project directories."""
    files: dict[str, str] = field(default_factory=dict)  # lower-cased path -> origin
    globs: list[tuple[re.Pattern[str], str]] = field(default_factory=list)
    unknown: list[str] = field(default_factory=list)     # entries it cannot resolve

    def covering(self, path: str) -> str | None:
        """Where `path` is named, or None if no MSBuild file can read it."""
        if path.lower() in self.files:
            return self.files[path.lower()]
        for regex, origin in self.globs:
            if regex.fullmatch(path):
                return origin
        return None


def _could_name_md(entry: str) -> bool:
    """A cheap filter: an entry that could name a .md file. Any wildcard in the last
    name keeps it; the changed paths are matched against the full glob later."""
    last = entry.replace("\\", "/").rstrip("/").rsplit("/", 1)[-1]
    return any(c in last for c in "*?") or last.lower().endswith(".md")


def _resolve(entry: str, msbuild_file: str, inputs: MdInputs,
             shown: str | None = None) -> None:
    where = f"{msbuild_file}: {shown or entry}"
    e = entry.replace("\\", "/")
    is_project = msbuild_file.endswith(PROJECT_SUFFIXES)
    file_dir = posixpath.dirname(msbuild_file)
    # base: the directory `e` is relative to, or None for "the importing project".
    if e.startswith(THIS_FILE_DIR):
        e, base = e[len(THIS_FILE_DIR):], file_dir
    elif e.startswith(PROJECT_DIR_PROPS):
        prop = next(p for p in PROJECT_DIR_PROPS if e.startswith(p))
        e, base = e[len(prop):], (file_dir if is_project else None)
    elif e.startswith(OUTPUT_DIR_PROPS):
        prop = next(p for p in OUTPUT_DIR_PROPS if e.startswith(p))
        rest = e[len(prop):]
        if ".." in rest.split("/") or UNEXPANDED.search(rest):
            inputs.unknown.append(where)
        return
    elif e.startswith("/") or re.match(r"[A-Za-z]:", e):
        inputs.unknown.append(where)  # absolute
        return
    else:
        base = file_dir if is_project else None
    e = e.lstrip("/")
    if UNEXPANDED.search(e):
        inputs.unknown.append(where)
        return
    if base is None:
        # Relative to whichever project imports this file. Without `..` that stays
        # inside that project; with it, the target depends on the importer.
        if ".." in e.split("/"):
            inputs.unknown.append(where)
        return
    target = posixpath.normpath(posixpath.join(base, e))
    if target == ".." or target.startswith("../"):
        return  # outside the repository, so it names no file a PR can change
    if target == ".":
        target = ""
    if any(c in target for c in "*?"):
        inputs.globs.append((glob_regex(target), where))
    else:
        inputs.files.setdefault(target.lower(), where)


def _tag(el: ET.Element) -> str:
    return el.tag.rsplit("}", 1)[-1] if isinstance(el.tag, str) else ""


# A bare path-building property function: `$([MSBuild]::NormalizePath(...))` or
# `$([System.IO.Path]::Combine(...))`, with arguments that may hold `$(X)` references but
# no further call or method chain.
PATH_FUNCTION = re.compile(
    r"\$\(\[(?:MSBuild|System\.IO\.Path)\]::(?:NormalizePath|Combine)"
    r"\((?P<args>(?:[^()]|\$\([A-Za-z_][A-Za-z0-9_.-]*\))*)\)\)")


def _names_non_md_file(definition: str) -> bool:
    """True when a property definition can only be one file that is not markdown: its
    last path name is a literal with no wildcard and no reference. That holds for a
    plain path (`$(Dir)/App.axaml`) and for a bare PATH_FUNCTION whose last argument is
    a quoted literal, such as
    `$([MSBuild]::NormalizePath('$(MSBuildThisFileDirectory)', '..', 'App.axaml'))`.
    Any other property function, a method chain like `.Replace('axaml', 'md')`
    included, could produce any name, so it is False."""
    t = definition.strip()
    if not t or any(c in t for c in "*?;"):
        return False
    m = PATH_FUNCTION.fullmatch(t)
    if m:
        last_arg = m.group("args").rsplit(",", 1)[-1].strip()
        if len(last_arg) < 2 or last_arg[0] != "'" or last_arg[-1] != "'":
            return False
        literal = last_arg[1:-1]
    elif t.startswith("$(["):
        return False
    else:
        literal = t
    last = literal.replace("\\", "/").rstrip("/").rsplit("/", 1)[-1]
    return bool(last) and not UNEXPANDED.search(last) and not last.lower().endswith(".md")


def _expand(entry: str, defs: dict[str, list[str]]) -> str | None:
    """Substitute properties defined in this repo. A property with exactly one plain
    definition (no reference, no `;`) is replaced by its text. An entry that is a single
    property whose every definition names one non-markdown file returns None: it cannot
    name markdown. Anything else is left as written, and _resolve calls it unknown."""
    whole = PROPERTY_REF.fullmatch(entry)
    if whole and whole.group(1) not in RESERVED_PROPS:
        values = defs.get(whole.group(1), [])
        if values and all(_names_non_md_file(v) for v in values):
            return None

    def sub(m: re.Match[str]) -> str:
        values = defs.get(m.group(1), [])
        if (m.group(1) in RESERVED_PROPS or len(values) != 1
                or UNEXPANDED.search(values[0]) or ";" in values[0]):
            return m.group(0)
        return values[0].strip()

    return PROPERTY_REF.sub(sub, entry)


def _scan_list(value: str, msbuild_file: str, inputs: MdInputs,
               defs: dict[str, list[str]], strict: bool = False) -> None:
    for entry in value.split(";"):
        entry = entry.strip()
        if not entry:
            continue
        if not strict:
            if _could_name_md(entry):
                _resolve(entry, msbuild_file, inputs)
            continue
        expanded = _expand(entry, defs)
        if expanded is not None and (_could_name_md(expanded)
                                     or UNEXPANDED.search(expanded)):
            _resolve(expanded, msbuild_file, inputs, shown=entry)


def md_inputs(git: Git, rev: str) -> MdInputs:
    """Scan every MSBuild file at `rev` for anything that could name a markdown file.

    Item Include/Update (other than NON_FILE_ITEMS) and Exists() targets in conditions
    are file paths, so they are read strictly: an unresolvable reference there builds.
    Every other attribute value and element text, one `;`-separated entry at a time,
    is read only where it visibly ends in `.md` or a wildcard. Paths inside a project
    directory are collected too; they never decide anything, because a changed file
    there builds anyway."""
    inputs = MdInputs()
    paths = split_z(git(["ls-tree", "-r", "-z", "--name-only", rev]))
    roots: list[tuple[str, ET.Element]] = []
    for path in sorted(p for p in paths if p.endswith(MSBUILD_SUFFIXES)):
        try:
            roots.append((path, ET.fromstring(git(["show", f"{rev}:{path}"]))))
        except ET.ParseError as e:
            inputs.unknown.append(f"{path}: not XML ({e})")

    defs: dict[str, list[str]] = {}
    for _, root in roots:
        for group in root.iter():
            if _tag(group) == "PropertyGroup":
                for prop in group:
                    defs.setdefault(_tag(prop), []).append(prop.text or "")

    for path, root in roots:
        for el in root.iter():
            for key, value in el.attrib.items():
                if key == "Condition":
                    # A boolean expression, not a path list: it can hold a regex with
                    # `*`. A condition reads a file only through Exists('...').
                    for m in re.finditer(r"exists\s*\(\s*'([^']*)'\s*\)", value, re.I):
                        _scan_list(m.group(1), path, inputs, defs, strict=True)
                    continue
                strict = key in ("Include", "Update") and _tag(el) not in NON_FILE_ITEMS
                _scan_list(value, path, inputs, defs, strict=strict)
            _scan_list(el.text or "", path, inputs, defs)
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
        inputs = md_inputs(git, head)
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
