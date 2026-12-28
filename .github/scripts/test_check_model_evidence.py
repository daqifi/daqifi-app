#!/usr/bin/env python3
"""Self-test of check_model_evidence.py: each kind of fault must fail, and a right table must pass."""

import tempfile
import unittest
from pathlib import Path

from check_model_evidence import check

SLICE = "## Invariants\n\n- INV-AAA-1 — One.\n- INV-AAA-2 — Two.\n"
ROWS = "| INV-AAA-1 | Yes | `FirstTests.Works` |\n| INV-AAA-2 | No | Finding 1. |\n"
SOURCE = """
public sealed class FirstTests : IDisposable
{
    [Fact]
    public async Task Works() { }
    private void Helper() { }
}

public class SecondTests
{
    public void Other() { }
}
"""


class CheckModelEvidenceTests(unittest.TestCase):
    def problems(self, slice_text=SLICE, rows=ROWS, source=SOURCE):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "model/slices").mkdir(parents=True)
            (root / "App.Tests/obj").mkdir(parents=True)
            (root / "model/slices/a.md").write_text(slice_text, encoding="utf-8")
            (root / "model/evidence.md").write_text(rows, encoding="utf-8")
            (root / "App.Tests/FirstTests.cs").write_text(source, encoding="utf-8")
            (root / "App.Tests/obj/Old.cs").write_text("public class OldTests { public void Gone() { } }", encoding="utf-8")
            return check(root)[0]

    def test_a_right_table_passes(self):
        self.assertEqual([], self.problems())

    def test_a_rule_with_no_row_fails(self):
        self.assertEqual(["INV-AAA-2 has no row in evidence.md"], self.problems(rows=ROWS.splitlines()[0] + "\n"))

    def test_a_row_with_no_rule_fails(self):
        self.assertEqual(
            ["evidence.md has INV-BBB-1, which no slice defines"], self.problems(rows=ROWS + "| INV-BBB-1 | No | x |\n"))

    def test_a_rule_or_a_row_two_times_fails(self):
        self.assertEqual(["INV-AAA-2 is defined twice"], self.problems(slice_text=SLICE + "- INV-AAA-2 — Again.\n"))
        self.assertEqual(
            ["INV-AAA-2 has two rows in evidence.md"], self.problems(rows=ROWS + "| INV-AAA-2 | No | x |\n"))

    def test_a_test_that_does_not_exist_fails(self):
        for name in ("FirstTests.Renamed", "FirstTests.Helper", "FirstTests.Other", "OldTests.Gone"):
            self.assertEqual([f"no test {name}"], self.problems(rows=ROWS.replace("FirstTests.Works", name)))

    def test_a_yes_with_no_test_fails(self):
        rows = "| INV-AAA-1 | Yes | Trust me. |\n| INV-AAA-2 | Partly | `FirstTests.Works` |\n"
        self.assertEqual(["INV-AAA-1 says Yes and names no test"], self.problems(rows=rows))

    def test_an_unknown_verdict_fails(self):
        self.assertEqual(
            ["INV-AAA-2 says 'Maybe', not one of Yes, Partly, No"], self.problems(rows=ROWS.replace("| No |", "| Maybe |")))

    def test_an_empty_model_fails(self):
        self.assertIn("found no rules or no tests to check", self.problems(slice_text="", rows=""))


if __name__ == "__main__":
    unittest.main()
