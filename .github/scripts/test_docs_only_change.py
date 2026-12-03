#!/usr/bin/env python3
"""Self-test for docs_only_change.py.

The script's value is entirely in its REFUSALS. A "docs only" verdict skips the four
heavy build.yml jobs, and a skipped required check passes, so every way a change can be
more than documentation has to give a full build: a source file next to the markdown, a
markdown file inside a project directory, a rename from code to markdown, an empty diff,
a missing or unknown base. A passing CI run would never show any of these as broken, so
each one is a case here, built in a real throwaway git repository.

The last cases check the premise against THIS repository: that docs/ is still outside
every project directory, and that no MSBuild file names a .md as an item, which is the
one way a markdown file outside a project could become a build input.

Run directly (`python3 test_docs_only_change.py`); no test framework needed.
Exits 0 if every case behaves, 1 otherwise.
"""

from __future__ import annotations

import contextlib
import io
import os
import re
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import docs_only_change as doc  # noqa: E402

failures: list[str] = []


def check(name: str, cond: bool, detail: str = "") -> None:
    if cond:
        print(f"ok   {name}")
    else:
        print(f"FAIL {name} {detail}")
        failures.append(name)


class Repo:
    """A throwaway git repo with a base commit shaped like this one."""

    BASE_FILES = {
        "README.md": "readme\n",
        "docs/RUNBOOK.md": "runbook\n",
        "store/listing.md": "listing\n",
        "Daqifi.Avalonia/Daqifi.Avalonia.csproj": "<Project />\n",
        "Daqifi.Avalonia/App.cs": "class App {}\n",
        "Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj": "<Project />\n",
        "Daqifi.Avalonia.Tests/Fixtures/sample.md": "fixture\n",
        "third_party/lib/VENDORED.md": "vendored\n",
        "third_party/lib/Lib/Lib.csproj": "<Project />\n",
    }

    def __init__(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.path = self.tmp.name
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.email", "test@example.invalid")
        self.git("config", "user.name", "test")
        self.git("config", "commit.gpgsign", "false")
        for rel, text in self.BASE_FILES.items():
            self.write(rel, text)
        self.base = self.commit("base")

    def git(self, *args: str) -> str:
        return subprocess.run(["git", "-C", self.path, *args], check=True,
                              capture_output=True, text=True).stdout

    def write(self, rel: str, text: str) -> None:
        full = os.path.join(self.path, rel)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8") as f:
            f.write(text)

    def commit(self, msg: str) -> str:
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", msg)
        return self.git("rev-parse", "HEAD").strip()

    def decide(self, head: str | None = None, base: str | None = None):
        def git(args: list[str]) -> str:
            return self.git(*args)
        return doc.decide(self.base if base is None else base,
                          head or self.git("rev-parse", "HEAD").strip(), git)

    def close(self) -> None:
        self.tmp.cleanup()


def case(name: str, expect: bool, change, **kw) -> None:
    repo = Repo()
    try:
        change(repo)
        repo.commit(name)
        got, reason = repo.decide(**kw)
        check(name, got is expect, f"expected {expect}, got {got}: {reason}")
    finally:
        repo.close()


def main() -> int:
    # The one shape that may skip.
    case("markdown outside every project is docs-only", True,
         lambda r: (r.write("docs/RUNBOOK.md", "edited\n"),
                    r.write("README.md", "edited\n"),
                    r.write("docs/new/GUIDE.md", "new\n")))
    case("deleting a markdown file outside projects is docs-only", True,
         lambda r: r.git("rm", "-q", "store/listing.md"))

    # Everything else must build.
    case("markdown plus a source file builds", False,
         lambda r: (r.write("docs/RUNBOOK.md", "edited\n"),
                    r.write("Daqifi.Avalonia/App.cs", "class App { }\n")))
    case("markdown plus a workflow file builds", False,
         lambda r: (r.write("docs/RUNBOOK.md", "edited\n"),
                    r.write(".github/workflows/build.yml", "on: push\n")))
    case("a test fixture .md inside a project builds", False,
         lambda r: r.write("Daqifi.Avalonia.Tests/Fixtures/sample.md", "edited\n"))
    case("a .md at the top of a project directory builds", False,
         lambda r: r.write("Daqifi.Avalonia/NOTES.md", "new\n"))
    case("a .md in a nested project directory builds", False,
         lambda r: r.write("third_party/lib/Lib/README.md", "new\n"))
    case("a .md next to (not inside) a nested project is docs-only", True,
         lambda r: r.write("third_party/lib/VENDORED.md", "edited\n"))
    case("renaming source to markdown builds (both sides count)", False,
         lambda r: r.git("mv", "Daqifi.Avalonia/App.cs", "docs/App.md"))
    case("a .md beside a newly added project file builds", False,
         lambda r: (r.write("tools/new/New.csproj", "<Project />\n"),
                    r.write("tools/new/README.md", "new\n")))
    case("a project file at the repo root makes every .md a build input", False,
         lambda r: (r.write("Root.proj", "<Project />\n"),
                    r.write("docs/RUNBOOK.md", "edited\n")))
    case("an uppercase .MD is not treated as docs", False,
         lambda r: r.write("docs/OTHER.MD", "new\n"))
    case("a .markdown file is not treated as docs", False,
         lambda r: r.write("docs/other.markdown", "new\n"))
    case("a file merely ending in md is not docs", False,
         lambda r: r.write("docs/cmd", "new\n"))
    case("an empty diff builds", False, lambda r: None)
    case("an empty base builds", False,
         lambda r: r.write("docs/RUNBOOK.md", "edited\n"), base="")
    case("an unknown base builds", False,
         lambda r: r.write("docs/RUNBOOK.md", "edited\n"), base="f" * 40)

    # main(): exits 0 and writes the output even when it cannot decide.
    with tempfile.TemporaryDirectory() as tmp:
        out_file = os.path.join(tmp, "out")
        old_env, old_cwd = os.environ.get("GITHUB_OUTPUT"), os.getcwd()
        os.environ["GITHUB_OUTPUT"] = out_file
        os.chdir(tmp)  # not a git repo, so git fails
        try:
            with contextlib.redirect_stdout(io.StringIO()):
                rc = doc.main(["--base", "HEAD~1"])
        finally:
            os.chdir(old_cwd)
            if old_env is None:
                del os.environ["GITHUB_OUTPUT"]
            else:
                os.environ["GITHUB_OUTPUT"] = old_env
        text = open(out_file, encoding="utf-8").read()
        check("main exits 0 when git fails", rc == 0, f"rc={rc}")
        check("main writes docs_only=false when git fails",
              "docs_only=false\n" in text, repr(text))

    # The premise, checked against this repository.
    root = subprocess.run(["git", "-C", HERE, "rev-parse", "--show-toplevel"],
                          check=True, capture_output=True, text=True).stdout.strip()
    dirs = doc.project_dirs(lambda a: subprocess.run(
        ["git", "-C", root, *a], check=True, capture_output=True, text=True).stdout,
        "HEAD")
    for path in ("docs/RUNBOOK-release.md", "README.md", "store/listing-copy.md"):
        owner = doc.in_project(path, dirs)
        check(f"{path} is outside every project in this repo", owner is None,
              f"(inside '{owner}'); a docs-only change can never skip the build")

    tracked = subprocess.run(["git", "-C", root, "ls-files", "-z"], check=True,
                             capture_output=True, text=True).stdout.split("\0")
    msbuild = [p for p in tracked if p.endswith(doc.PROJECT_SUFFIXES + (".props", ".targets"))]
    check("this repo has MSBuild files to scan", len(msbuild) > 5, f"found {len(msbuild)}")
    # An item attribute value that names a .md, one entry of a `;` list at a time.
    attr = re.compile(r'\b(?:Include|Update)\s*=\s*"([^"]*)"', re.IGNORECASE)
    unlisted, resolved = [], set()
    for p in msbuild:
        with open(os.path.join(root, p), encoding="utf-8", errors="replace") as f:
            text = re.sub(r"<!--.*?-->", "", f.read(), flags=re.DOTALL)
        for m in attr.finditer(text):
            for entry in m.group(1).split(";"):
                entry = entry.strip()
                if not re.search(r"\.md$", entry, re.IGNORECASE):
                    continue
                rel = entry.replace("\\", "/").replace("$(MSBuildThisFileDirectory)", "")
                rel = rel.replace("$(MSBuildProjectDirectory)/", "")
                target = os.path.normpath(os.path.join(os.path.dirname(p), rel)).replace(os.sep, "/")
                if "$(" in rel or "*" in rel:
                    unlisted.append(f"{p}: {entry} (cannot resolve; list what it matches)")
                elif target in doc.BUILD_INPUT_MD or doc.in_project(target, dirs) is not None:
                    resolved.add(target)
                else:
                    unlisted.append(f"{p}: {entry} -> {target}")
    check("every MSBuild item that names a .md is in BUILD_INPUT_MD or inside a project",
          not unlisted, "— add it to BUILD_INPUT_MD so a change to it builds: "
          + "; ".join(unlisted))
    stale = doc.BUILD_INPUT_MD - resolved
    check("every BUILD_INPUT_MD entry is still named by an MSBuild file", not stale,
          f"— remove {sorted(stale)} from BUILD_INPUT_MD")
    check("BUILD_INPUT_MD entries build",
          all(doc.classify([p], dirs)[0] is False for p in doc.BUILD_INPUT_MD))

    if failures:
        print(f"\n{len(failures)} case(s) failed")
        return 1
    print("\nall cases passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
