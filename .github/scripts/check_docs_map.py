#!/usr/bin/env python3
"""Fail when the maps of the code name something that does not exist.

AGENTS.md and docs/ARCHITECTURE.md send a reader to files, sections and classes by name. The
compiler does not read them, so a rename leaves them wrong and nothing says so. A map that is wrong
costs more than no map: the reader trusts it.

For each page in PAGES this checks, outside code fences:

  1. a link to a file of this repository, and to a section (`#...`) of a Markdown file;
  2. a path in backticks, from the root of the repository or from `Daqifi.Avalonia/`;
  3. each name in backticks that starts with a capital letter, for example `LoggingManager` or
     `UiThread.Invoke`. It must occur as a word in the source, or be the name of a file.

Rule 3 finds a class that is gone. It does not find a class that does something else now.

Usage: check_docs_map.py [repo-root]
Exit codes: 0 all exist, 1 something does not, 2 the check could not run.
"""

from __future__ import annotations

import os
import re
import subprocess
import sys

PAGES = ("AGENTS.md", "docs/ARCHITECTURE.md")
LIBRARY = "Daqifi.Avalonia"
SOURCES = (".cs", ".axaml", ".csproj", ".props", ".py", ".sh", ".yml")

# Not paths of this repository: a file that the app writes on the user's computer, and a git branch.
NOT_IN_REPO = {"Logs/DAQifiAppLog.log", "origin/main"}

FENCE = re.compile(r"^```.*?^```", re.M | re.S)
LINK = re.compile(r"\[[^\]]*\]\(([^)\s]+)\)")
CODE = re.compile(r"`([^`\n]+)`")
PATH = re.compile(r"[\w.-]+(/[\w.-]+)*/?")
NAME = re.compile(r"[A-Z]\w+(\.\w+)*")


def tracked(root: str) -> list[str]:
    out = subprocess.run(["git", "-C", root, "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                         check=True, capture_output=True, text=True).stdout
    return [name for name in out.split("\0") if name and os.path.exists(os.path.join(root, name))]


def read(root: str, name: str) -> str:
    with open(os.path.join(root, name), encoding="utf-8-sig", errors="replace") as handle:
        return handle.read()


def anchors(markdown: str) -> set[str]:
    """The section names that GitHub makes: lower case, no punctuation, a hyphen for each space."""
    found: dict[str, int] = {}
    result = set()
    for title in re.findall(r"^#{1,6}\s+(.+?)\s*$", FENCE.sub("", markdown), re.M):
        slug = re.sub(r"[^\w\- ]", "", title.lower()).replace(" ", "-")
        count = found.get(slug, 0)
        found[slug] = count + 1
        result.add(f"{slug}-{count}" if count else slug)
    return result


def check(root: str) -> list[str]:
    files = tracked(root)
    # git lists files only. A folder exists when a file is in it.
    known = set(files)
    for name in files:
        while name := os.path.dirname(name):
            known.add(name)
    file_names = {os.path.basename(name) for name in files}
    words: set[str] = set()
    for name in files:
        if name.endswith(SOURCES):
            words.update(re.findall(r"\w+", read(root, name)))

    problems = []
    for page in PAGES:
        text = FENCE.sub("", read(root, page))

        for target in LINK.findall(text):
            if re.match(r"[a-z]+:", target):
                continue
            path, _, section = target.partition("#")
            full = os.path.normpath(os.path.join(os.path.dirname(page), path)) if path else page
            if full not in known:
                problems.append(f"{page}: the link {target} goes to a file that does not exist")
            elif section and section not in anchors(read(root, full)):
                problems.append(f"{page}: {full} has no section #{section}")

        for token in sorted(set(CODE.findall(text))):
            if "/" in token and PATH.fullmatch(token):
                path = token.rstrip("/")
                if token not in NOT_IN_REPO and not {path, f"{LIBRARY}/{path}"} & known:
                    problems.append(f"{page}: `{token}` does not exist")
            elif NAME.fullmatch(token) and token not in file_names:
                gone = [part for part in token.split(".") if part not in words]
                if gone:
                    problems.append(f"{page}: `{token}`: no source file has the word {', '.join(gone)}")
    return problems


def main(argv: list[str]) -> int:
    root = argv[1] if len(argv) > 1 else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..")
    try:
        problems = check(root)
    except (OSError, subprocess.CalledProcessError) as error:
        print(f"check_docs_map: could not run: {error}", file=sys.stderr)
        return 2
    for problem in problems:
        print(f"::error::{problem}")
    if not problems:
        print(f"check_docs_map: every file, section and name in {' and '.join(PAGES)} exists")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
