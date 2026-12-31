#!/usr/bin/env python3
"""Run all unit tests of the app, in several processes at the same time.

Many test classes share a static of the app, such as ConnectionManager.Instance, so xUnit runs
them one after the other, and most of them wait for a simulated board. Another process has
statics of its own. In one process the suite took 18 minutes on GitHub, in four about 4 and a half.
More processes than cores are fine, because a test that waits needs no core.

A test is always in one group: the last group takes everything that the others leave out.
The exit code alone is not trusted. A project whose tests are not DISCOVERED also reports
success, so a group with zero tests fails the run.

    python3 .github/scripts/run_unit_tests.py [--no-restore ...]

Every argument goes to `dotnet build`. The configuration is always Release.
"""

from __future__ import annotations

import concurrent.futures
import os
import pathlib
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

ROOT = pathlib.Path(__file__).resolve().parents[2]
PROJECT = "Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj"
# The start of the test names of each group, after "Daqifi.Avalonia.Tests.". The Device and the Loggers tests are
# split by their first letter, so that each part takes about as long as the other groups.
GROUPS = {
    "Device S": ["Device.S"],
    "Device F, T, U, W": ["Device.F", "Device.T", "Device.U", "Device.W"],
    "Device": ["Device."],
    "Views": ["Views."],
    "ViewModels": ["ViewModels."],
    "Loggers R, S": ["Loggers.R", "Loggers.S"],
    "Loggers": ["Loggers."],
}
TRX = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


def groups() -> dict[str, str]:
    """The filter of each group. Together they select each test one time."""
    name = "FullyQualifiedName{}Daqifi.Avalonia.Tests.{}"
    starts = [start for group in GROUPS.values() for start in group]

    def without(longer: list[str]) -> str:
        return "".join("&" + name.format("!~", start) for start in longer)

    # "&" binds before "|". A longer start of another group takes its tests away from this one.
    chosen = {
        group: "|".join(
            name.format("~", start) + without([s for s in starts if s != start and s.startswith(start)])
            for start in own)
        for group, own in GROUPS.items()}
    chosen["the rest"] = without(starts)[1:]
    return chosen


def counts(trx: pathlib.Path) -> tuple[int, int]:
    """(total, passed) of a results file. (0, 0) if there is none that can be read."""
    try:
        counters = ET.parse(trx).getroot().find("t:ResultSummary/t:Counters", TRX)
    except (OSError, ET.ParseError):
        return 0, 0
    return (0, 0) if counters is None else (int(counters.get("total", "0")), int(counters.get("passed", "0")))


def run(group: str, chosen: str, folder: pathlib.Path) -> tuple[str, int, int, str, float]:
    """Runs one group: (its name, total, passed, what is wrong or "", seconds)."""
    trx, log = folder / f"{group}.trx", folder / f"{group}.log"
    environment = dict(os.environ)
    if supplied := environment.get("DAQIFI_DATA_DIR"):
        # The caller's folder. Two processes in the same one would share a database.
        environment["DAQIFI_DATA_DIR"] = os.path.join(supplied, group.replace(" ", "-"))
        os.makedirs(environment["DAQIFI_DATA_DIR"], exist_ok=True)
    began = time.monotonic()
    with log.open("w", encoding="utf-8") as output:
        code = subprocess.run(
            ["dotnet", "test", PROJECT, "-c", "Release", "--no-build", "--filter", chosen,
             "--logger", f"trx;LogFileName={trx}"],
            cwd=ROOT, env=environment, stdout=output, stderr=subprocess.STDOUT, check=False).returncode
    total, passed = counts(trx)
    wrong = f"dotnet test ended with {code}" if code else "" if total else "it found ZERO tests"
    return group, total, passed, wrong, time.monotonic() - began


def main(arguments: list[str]) -> int:
    build = subprocess.run(["dotnet", "build", PROJECT, "-c", "Release", *arguments], cwd=ROOT, check=False)
    if build.returncode:
        return build.returncode

    chosen = groups()
    failed = []
    all_tests = all_passed = 0
    with tempfile.TemporaryDirectory(prefix="daqifi-unit-tests-") as name:
        folder = pathlib.Path(name)
        with concurrent.futures.ThreadPoolExecutor(len(chosen)) as pool:
            for done in concurrent.futures.as_completed(
                    pool.submit(run, group, test_filter, folder) for group, test_filter in chosen.items()):
                group, total, passed, wrong, seconds = done.result()
                all_tests, all_passed = all_tests + total, all_passed + passed
                print(f"{group}: {passed}/{total} tests passed in {seconds:.0f} s", flush=True)
                if wrong:
                    failed.append(group)
                    print((folder / f"{group}.log").read_text(encoding="utf-8", errors="replace"))
                    print(f"::error::Unit tests, {group}: {wrong}.", flush=True)

    print(f"{all_passed}/{all_tests} tests passed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
