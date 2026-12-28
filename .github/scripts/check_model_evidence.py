#!/usr/bin/env python3
"""Checks that the rules in model/slices/ and the table in model/evidence.md agree with the tests.

Each rule (INV-...) that a slice document defines needs one row in evidence.md. A row that says "Yes" needs a
test, and each test named there as `Class.Method` has to exist, so that a rename does not leave the table wrong
in silence. Whether a test proves its rule is a question for a reviewer.

The same check runs in daqifi-core (check-model-evidence.py there).
"""

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
RULE = r"INV-[A-Z]+-\d+"
TEST = re.compile(r"`(\w+Tests)\.(\w+)`")
METHOD = re.compile(r"\bpublic\s+(?:async\s+)?(?:void|Task|ValueTask)\s+(\w+)\s*\(")
CLASS = re.compile(r"^public [^\n;{]*?\bclass (\w+)", re.MULTILINE)
VERDICTS = ("Yes", "Partly", "No")


def tests_in_source(root):
    """The public test methods of each class. A partial class has its tests in several files."""
    found = {}
    for path in root.glob("*.Tests/**/*.cs"):
        if {"bin", "obj"} & set(path.relative_to(root).parts):
            continue
        text = path.read_text(encoding="utf-8-sig")
        classes = list(CLASS.finditer(text))
        for index, match in enumerate(classes):
            end = classes[index + 1].start() if index + 1 < len(classes) else len(text)
            found.setdefault(match[1], set()).update(METHOD.findall(text, match.end(), end))
    return found


def check(root):
    """Returns the problems, the rules and the named tests."""
    problems = []

    defined = []
    for path in sorted(root.glob("model/slices/*.md")):
        defined += re.findall(rf"^- ({RULE}) — ", path.read_text(encoding="utf-8"), re.MULTILINE)
    evidence = (root / "model/evidence.md").read_text(encoding="utf-8")
    rows = re.findall(rf"^\| ({RULE}) \| ([^|]*?) \| (.*) \|$", evidence, re.MULTILINE)
    named = [rule for rule, _, _ in rows]

    problems += [f"{rule} is defined twice" for rule in sorted({r for r in defined if defined.count(r) > 1})]
    problems += [f"{rule} has two rows in evidence.md" for rule in sorted({r for r in named if named.count(r) > 1})]
    problems += [f"{rule} has no row in evidence.md" for rule in sorted(set(defined) - set(named))]
    problems += [f"evidence.md has {rule}, which no slice defines" for rule in sorted(set(named) - set(defined))]

    for rule, verdict, text in rows:
        if verdict not in VERDICTS:
            problems.append(f"{rule} says '{verdict}', not one of {', '.join(VERDICTS)}")
        elif verdict == "Yes" and not TEST.search(text):
            problems.append(f"{rule} says Yes and names no test")

    tests = tests_in_source(root)
    cited = sorted(set(TEST.findall(evidence)))
    problems += [f"no test {name}.{test}" for name, test in cited if test not in tests.get(name, ())]

    if not defined or not cited:
        problems.append("found no rules or no tests to check")
    return problems, defined, cited


def main():
    problems, defined, cited = check(ROOT)
    for problem in problems:
        print(f"::error::{problem}")
    if not problems:
        print(f"{len(defined)} rules and {len(cited)} tests are in place")
    return bool(problems)


if __name__ == "__main__":
    sys.exit(main())
