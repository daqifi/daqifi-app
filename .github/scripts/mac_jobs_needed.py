#!/usr/bin/env python3
"""Decide which of the two Mac jobs of build.yml a change needs.

Why this exists. The organization can run 5 Mac jobs at a time, and each Build run asked for two.
On 2026-12-31 the median wait for a Mac was 16 minutes, and in the week before it 30 merge-queue
runs failed only because GitHub had no Mac for them. In 400 runs (2026-12-25..31) the iOS job never
found a fault alone: it was red 2 times, and the Android job was red in the same runs.

How it decides. It reads the names of the changed files. A file counts for a job unless a rule below
says that the job cannot see it, so a new folder runs both jobs until somebody adds a rule.

* Both jobs ignore documents, the unit tests, the Android head and the tools that they do not run.
* The macOS job also ignores the iOS head. It builds and draws everything else.
* The iOS job also ignores the desktop head and the picture harness. The shared library is one
  net10.0 assembly for all heads. The Linux jobs compile it, so a change in it can break the iOS
  head only through a type that the head uses. So a library file counts when the sources of the
  head name its type, and always when it is in Services/, holds the start of the app, calls into
  the system (DllImport, LibraryImport), or is no C# or XAML source.

What it can miss, and what finds that: a fault of the iOS linker with new library code. The nightly
run of build.yml on main runs every job, and so does a manual run.

Any doubt (no parent commit, a git error, an empty list) runs both jobs.

    mac_jobs_needed.py [--base HEAD^1]

Writes `macos=true|false` and `ios=true|false` to $GITHUB_OUTPUT when that is set, and prints them.
"""

from __future__ import annotations

import argparse
import os
import pathlib
import re
import subprocess
import sys

IOS_HEAD = "Daqifi.Avalonia.iOS/"
LIBRARY = "Daqifi.Avalonia/"

# What neither Mac job builds, runs or reads.
UNSEEN = (
    "docs/", "model/", "store/", "installer/",
    "Daqifi.Avalonia.Tests/", "Daqifi.Avalonia.Android/",
    ".github/images/", ".github/merge-queue/", ".github/dependency-updates/",
    "tools/system-test/", "tools/signal-lab/", "tools/ci-metrics/", "tools/update-test/",
    "tools/android-startup-profile/", "tools/microsoft-store/", "tools/play/",
)
# The other workflows. build.yml itself counts for both jobs.
OTHER_WORKFLOW = re.compile(r"\.github/workflows/(?!build\.yml$)[^/]+$")
NATIVE_CALL = re.compile(r"\b(?:DllImport|LibraryImport)\b")
# The scripts of .github that a Mac job runs. The others have their tests in the Linux jobs.
MAC_SCRIPTS = {".github/scripts/select_xcode.py", ".github/scripts/test_select_xcode.py",
               ".github/scripts/mac_jobs_needed.py"}


def unseen_by_both(path: str) -> bool:
    if path.endswith((".csproj", "packages.lock.json")) and not path.startswith(UNSEEN):
        return False
    if path.startswith(UNSEEN) or path.endswith(".md") or path == "LICENSE":
        return True
    if path.startswith(".github/scripts/"):
        return path not in MAC_SCRIPTS
    return bool(OTHER_WORKFLOW.match(path))


def needs_macos(path: str) -> bool:
    return not unseen_by_both(path) and not path.startswith(IOS_HEAD)


def needs_ios(path: str, names_in_head: set[str]) -> bool:
    if unseen_by_both(path) or path.startswith(("Daqifi.Avalonia.Desktop/", "tools/parity-audit/")):
        return False
    if not path.startswith(LIBRARY) or not path.endswith((".cs", ".axaml")):
        return True
    if path.startswith(LIBRARY + "Services/"):
        return True
    # App.axaml.cs holds App; a partial class can be in Name.Part.cs.
    name = path.rsplit("/", 1)[1].split(".")[0]
    return name in ("App", "GlobalUsings") or name in names_in_head


def calls_native(path: str) -> bool:
    file = pathlib.Path(path)
    return path.startswith(LIBRARY) and path.endswith(".cs") and file.is_file() and bool(
        NATIVE_CALL.search(file.read_text(encoding="utf-8-sig")))


def names_in(sources: list[str]) -> set[str]:
    return {name for text in sources for name in re.findall(r"\b[A-Z]\w+", text)}


def decide(paths: list[str], names_in_head: set[str]) -> tuple[bool, bool]:
    """(macos, ios) for the changed files. No files is a question that was not answered: both."""
    if not paths or not names_in_head:
        return True, True
    return any(map(needs_macos, paths)), any(needs_ios(path, names_in_head) for path in paths)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default="HEAD^1")
    arguments = parser.parse_args(argv)
    try:
        # -z: git quotes an unusual name otherwise. --no-renames: a moved file counts at both places.
        listing = subprocess.run(
            ["git", "diff", "-z", "--name-only", "--no-renames", arguments.base, "HEAD"],
            check=True, capture_output=True, text=True).stdout
        paths = [path for path in listing.split("\0") if path]
        head = [file.read_text(encoding="utf-8") for file in pathlib.Path(IOS_HEAD).rglob("*.cs")
                if "obj" not in file.parts and "bin" not in file.parts]
        macos, ios = decide(paths, names_in(head))
        ios = ios or any(map(calls_native, paths))
    except (OSError, UnicodeError, subprocess.CalledProcessError) as error:
        print(f"::warning::the changed files could not be read ({error}), so both Mac jobs run")
        paths, macos, ios = [], True, True
    lines = [f"macos={str(macos).lower()}", f"ios={str(ios).lower()}"]
    print(f"{len(paths)} changed files", *lines, sep="\n")
    if output := os.environ.get("GITHUB_OUTPUT"):
        with open(output, "a", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
