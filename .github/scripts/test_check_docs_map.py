#!/usr/bin/env python3
"""Runs check_docs_map.py on this repository, and self-tests it on a small one.

The first part is the gate: CI runs every .github/scripts/test_*.py, so AGENTS.md and
docs/ARCHITECTURE.md cannot name something that does not exist. The second part shows that the
guard fails when it must.

Run directly (`python3 test_check_docs_map.py`); no test framework needed. Exits 0 if all is as
expected, 1 otherwise.
"""

from __future__ import annotations

import os
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
GUARD = os.path.join(HERE, "check_docs_map.py")

GOOD = """# Start

See [the map](docs/ARCHITECTURE.md#don-t-touch-the--port-markers) and [the web](https://example.com/none).
Go to `Daqifi.Avalonia/Device/`, `Device/Board.cs`, `Board.cs`, `Board` or `Board.Connect`.
The app writes `Logs/DAQifiAppLog.log`. Not a name: `x:Key="Gone"`, `dotnet test`.

```bash
cat Gone/Away.cs   # a code block is not checked: [x](gone.md)
```
"""
MAP = "# Map\n\n### Don-t touch the `// @port:` markers\n"

# What the case adds to AGENTS.md, and what the guard must say about it (None: nothing).
CASES = [
    ("a correct page", "", None),
    ("a link to a file that is gone", "[a](docs/GONE.md)", "goes to a file that does not exist"),
    ("a link to a section that is gone", "[a](docs/ARCHITECTURE.md#gone)", "has no section #gone"),
    ("a link to a section of the page itself", "[a](#start)", None),
    ("a path that is gone", "`Daqifi.Avalonia/Gone/`", "`Daqifi.Avalonia/Gone/` does not exist"),
    ("a path in the text of a link", "[`Device/Gone.cs`](docs/ARCHITECTURE.md)", "`Device/Gone.cs` does not exist"),
    ("a class that is gone", "`GoneManager`", "no source file has the word GoneManager"),
    ("a member that is gone", "`Board.Gone`", "no source file has the word Gone"),
]


def run(root: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run([sys.executable, GUARD, root], capture_output=True, text=True)


def write(root: str, name: str, text: str) -> None:
    path = os.path.join(root, name)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        handle.write(text)


def main() -> int:
    failures = 0

    result = run(os.path.join(HERE, "..", ".."))
    print(result.stdout + result.stderr, end="")
    failures += result.returncode != 0

    with tempfile.TemporaryDirectory() as root:
        subprocess.run(["git", "init", "-q", root], check=True)
        write(root, "docs/ARCHITECTURE.md", MAP)
        write(root, "Daqifi.Avalonia/Device/Board.cs", "class Board { void Connect() { } }")
        for name, extra, expected in CASES:
            write(root, "AGENTS.md", GOOD + "\n" + extra + "\n")
            result = run(root)
            if expected is None:
                ok = result.returncode == 0
            else:
                ok = result.returncode == 1 and expected in result.stdout and result.stdout.count("::error::") == 1
            print(f"{'ok  ' if ok else 'FAIL'} {name}")
            if not ok:
                failures += 1
                print(result.stdout + result.stderr)

        os.remove(os.path.join(root, "AGENTS.md"))
        ok = run(root).returncode == 2
        print(f"{'ok  ' if ok else 'FAIL'} a page that is missing is an error, not a pass")
        failures += not ok

    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
