#!/usr/bin/env python3
"""Self-test for run_unit_tests.py.

A test that no group selects, or a group that finds nothing, would leave the run green, so those
two are the cases here. Run directly; exits 0 if every case behaves, 1 otherwise.
"""

from __future__ import annotations

import contextlib
import io
import os
import pathlib
import re
import sys
import tempfile
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import run_unit_tests as rut  # noqa: E402

failures: list[str] = []


def check(name: str, ok: bool) -> None:
    print(f"{'ok  ' if ok else 'FAIL'} {name}")
    if not ok:
        failures.append(name)


def selects(chosen: str, test: str) -> bool:
    """What `dotnet test --filter` does with the operators that the groups use. "&" binds before "|"."""
    def every(part: str) -> bool:
        terms = re.findall(r"FullyQualifiedName(!?)~([^&]+)", part)
        return bool(terms) and all((text in test) != bool(negated) for negated, text in terms)

    return any(every(part) for part in chosen.split("|"))


TESTS = {
    "Daqifi.Avalonia.Tests.Device.BoardTests.A": "Device",
    "Daqifi.Avalonia.Tests.Device.StartTests.A": "Device S",
    "Daqifi.Avalonia.Tests.Device.WifiTests.A": "Device F, T, U, W",
    "Daqifi.Avalonia.Tests.Device.Firmware.FlashTests.A": "Device F, T, U, W",
    "Daqifi.Avalonia.Tests.Views.MobileTests.A": "Views",
    "Daqifi.Avalonia.Tests.ViewModels.ExportTests.A": "ViewModels",
    "Daqifi.Avalonia.Tests.Loggers.PlotTests.A": "Loggers",
    "Daqifi.Avalonia.Tests.Loggers.RecordTests.A": "Loggers R, S",
    "Daqifi.Avalonia.Tests.SignalLab.LabTests.A": "the rest",
    "Daqifi.Avalonia.Tests.DeviceNameTests.A": "the rest",
    "Daqifi.Avalonia.Tests.AppHostCollectionTests.A": "the rest",
}
for test, group in TESTS.items():
    check(f"{test} is in one group, {group}", [g for g, f in rut.groups().items() if selects(f, test)] == [group])


def main_with(code: int, trx: str | None) -> int:
    """Runs main() with a dotnet that ends with this code and writes this results file."""
    def dotnet(command: list[str], **_: object) -> mock.Mock:
        if command[1] == "build":
            return mock.Mock(returncode=0)
        if trx is not None:
            pathlib.Path(command[-1].split("LogFileName=")[1]).write_text(trx, encoding="utf-8")
        return mock.Mock(returncode=code)

    # Hidden, because GitHub would show each expected ::error:: as an error of the run.
    with mock.patch.object(rut.subprocess, "run", dotnet), contextlib.redirect_stdout(io.StringIO()):
        return rut.main([])


def results(total: int) -> str:
    return (f'<TestRun xmlns="{rut.TRX["t"]}"><ResultSummary><Counters total="{total}" passed="{total}" />'
            "</ResultSummary></TestRun>")


check("groups that pass are a success", main_with(0, results(3)) == 0)
check("a failed test fails the run", main_with(1, results(3)) == 1)
check("zero tests fail the run", main_with(0, results(0)) == 1)
check("no results file fails the run", main_with(0, None) == 1)
check("results without counters fail the run", main_with(0, f'<TestRun xmlns="{rut.TRX["t"]}" />') == 1)
with mock.patch.object(rut.subprocess, "run", return_value=mock.Mock(returncode=7)):
    check("a build that fails ends the run", rut.main([]) == 7)

with tempfile.TemporaryDirectory() as supplied, mock.patch.dict(os.environ, DAQIFI_DATA_DIR=supplied):
    folders: list[str] = []
    with mock.patch.object(rut.subprocess, "run", side_effect=lambda command, env=None, **_: (
            folders.append(env["DAQIFI_DATA_DIR"]) if env else None, mock.Mock(returncode=0))[1]), \
            contextlib.redirect_stdout(io.StringIO()):
        rut.main([])
    check("each group gets a folder of its own in the caller's",
          len(set(folders)) == len(rut.groups()) and all(os.path.dirname(f) == supplied for f in folders))

if failures:
    print(f"{len(failures)} case(s) failed: {', '.join(failures)}")
sys.exit(1 if failures else 0)
