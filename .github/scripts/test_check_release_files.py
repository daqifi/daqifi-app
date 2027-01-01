#!/usr/bin/env python3
"""Self-test for check_release_files.py: a good release passes, and each fault that it is for is found.

Run directly; exits 0 if every case behaves.
"""

from __future__ import annotations

import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from check_release_files import CHANNELS, expected, faults, package  # noqa: E402

VERSION = "4.4.0-beta.1"


class Release:
    def __init__(self):
        self.texts = {}
        for number, (channel, (_, old_feed)) in enumerate(CHANNELS.items()):
            name, digest = package(VERSION, channel), f"{number:064x}"
            self.texts[f"releases.{channel}.json"] = json.dumps({"Assets": [{
                "PackageId": "Daqifi.App", "Version": VERSION, "Type": "Full", "FileName": name,
                "SHA256": digest.upper(), "Size": 100 + number}]})
            self.texts[old_feed] = f"\ufeff{'A' * 40} {name} {100 + number}"
        self.assets = [{"name": name, "state": "uploaded", "size": 5, "digest": "sha256:" + "f" * 64}
                       for name in sorted(expected(VERSION))]
        for number, channel in enumerate(CHANNELS):
            self.asset(package(VERSION, channel)).update(size=100 + number, digest=f"sha256:{number:064x}")

    def asset(self, name: str) -> dict:
        return next(a for a in self.assets if a["name"] == name)

    def faults(self) -> list[str]:
        return faults(VERSION, self.assets, lambda asset: self.texts[asset["name"]])


def good(_):
    return None


def no_mac_zip(r):
    r.assets.remove(r.asset(f"DAQiFi-{VERSION}-osx-x64.zip"))
    return f"DAQiFi-{VERSION}-osx-x64.zip is missing"


def file_of_another_version(r):
    r.assets.append({"name": "DAQiFi-4.3.0-win-x64.msi", "state": "uploaded", "size": 1})
    return "DAQiFi-4.3.0-win-x64.msi does not belong"


def upload_cut_off(r):
    r.asset("RELEASES")["state"] = "starter"
    return "RELEASES is not uploaded completely"


def package_replaced_and_feed_not(r):
    r.asset(package(VERSION, "linux"))["digest"] = "sha256:" + "9" * 64
    return "releases.linux.json names"


def feed_of_another_channel(r):
    r.texts["releases.osx-x64.json"] = r.texts["releases.osx-arm64.json"]
    return "releases.osx-x64.json names"


def old_feed_with_another_size(r):
    r.texts["RELEASES-win-arm64"] = r.texts["RELEASES-win-arm64"].replace(" 101", " 102")
    return "RELEASES-win-arm64 names"


def main() -> int:
    failed = 0
    if len(expected(VERSION)) != 20:
        print(f"FAIL: {len(expected(VERSION))} files expected, not 20")
        failed = 1
    for case in (good, no_mac_zip, file_of_another_version, upload_cut_off, package_replaced_and_feed_not,
                 feed_of_another_channel, old_feed_with_another_size):
        release = Release()
        wanted = case(release)
        found = release.faults()
        ok = found == [] if wanted is None else len(found) == 1 and found[0].startswith(wanted)
        print(f"{'ok' if ok else 'FAIL'}: {case.__name__}{'' if ok else f': {found}'}")
        failed |= not ok
    return int(failed)


if __name__ == "__main__":
    sys.exit(main())
