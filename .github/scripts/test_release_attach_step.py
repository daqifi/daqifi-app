#!/usr/bin/env python3
"""Self-test for the step in release.yml that makes the draft release and attaches the Windows files.

The step asks GitHub if the tag has a release, and makes a draft when it has none. "GitHub did
not answer" must not count as "none": the step then makes a second draft for the same tag, and
the files and the notes of one version are in two releases.

The step is run as it is in the workflow, with a stub `gh` that answers and records the calls.

Exit codes match the other guards in this directory:

    0  every case passed
    1  the step misbehaved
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

REPO = pathlib.Path(__file__).resolve().parents[2]
WORKFLOW = REPO / ".github" / "workflows" / "release.yml"

GH = """#!/usr/bin/env bash
echo "$1 $2" >> "$GH_CALLS"
if [ "$1 $2" = "release view" ]; then
  if [ -n "$VIEW_ERROR" ]; then echo "$VIEW_ERROR" >&2; exit 1; fi
  echo "$VIEW_ANSWER"
fi
"""

# name, stderr of `gh release view` (it then exits 1), its answer, what the step must do
CREATE, UPLOAD, STOP = ["release view", "release create", "release upload"], ["release view", "release upload"], ["release view"]
CASES = [
    ("no release", "release not found", "", CREATE),
    ("a draft", "", "true false", UPLOAD),
    ("a published release", "", "false false", STOP),
    ("a draft with the wrong prerelease flag", "", "true true", STOP),
    ("GitHub gives an error", "HTTP 502: Bad Gateway (https://api.github.com/graphql)", "", STOP),
    ("GitHub refuses the token", "HTTP 401: Bad credentials (https://api.github.com/graphql)", "", STOP),
    ("no network", "error connecting to api.github.com", "", STOP),
    ("an empty answer", "", "", STOP),
]


def step_script() -> str:
    """The `run` text of the Windows job's attach step: the only step that creates a release."""
    text = WORKFLOW.read_text(encoding="utf-8")
    steps = re.findall(
        r"- name: Attach to the GitHub Release\n.*?\n +run: \|\n(.*?)(?=\n +- |\n\n  \S|\Z)", text, re.DOTALL)
    creating = [step for step in steps if "gh release create" in step]
    if len(creating) != 1:
        raise LookupError(f"release.yml must have one attach step that creates a release, found {len(creating)}")
    return textwrap.dedent(creating[0])


def run(bash: str, script: str, error: str, answer: str) -> tuple[int, list[str], str]:
    with tempfile.TemporaryDirectory() as directory:
        base = pathlib.Path(directory)
        (base / "gh").write_text(GH, encoding="utf-8")
        (base / "gh").chmod(0o755)
        (base / "upload").mkdir()
        (base / "upload" / "file.msi").write_text("x", encoding="utf-8")
        calls = base / "calls"
        result = subprocess.run(
            [bash, "-c", script], cwd=base, capture_output=True, text=True, timeout=60,
            env={**os.environ, "PATH": f"{base}{os.pathsep}{os.environ['PATH']}", "RUNNER_TEMP": str(base),
                 "TAG": "v9.9.9", "PRERELEASE": "false", "GH_CALLS": str(calls),
                 "VIEW_ERROR": error, "VIEW_ANSWER": answer})
        return result.returncode, calls.read_text(encoding="utf-8").splitlines(), result.stdout + result.stderr


def main() -> int:
    bash = shutil.which("bash")
    if bash is None:
        print("::error::This test needs bash.")
        return 2
    try:
        script = step_script()
    except (OSError, LookupError) as error:
        print(f"::error::{error}")
        return 2

    failed = 0
    for name, error, answer, expected in CASES:
        code, calls, output = run(bash, script, error, answer)
        if calls != expected or (code == 0) == (expected is STOP):
            failed += 1
            print(f"::error::{name}: expected {expected}, got {calls} with exit {code}. {output.strip()}")
        elif error and expected is STOP and error not in output:
            failed += 1
            print(f"::error::{name}: the log does not have the answer of gh. {output.strip()}")
    if failed:
        return 1
    print(f"release.yml attach step: all {len(CASES)} cases passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
