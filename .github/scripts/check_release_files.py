#!/usr/bin/env python3
"""Checks that the GitHub Release of a tag has all its files, and that they belong together.

    python3 check_release_files.py v4.4.0-beta.1

Three jobs attach files to one draft, and a job can run again after a failure. After publication nothing can be
changed: a platform that is missing, or an update feed that names another package than the one beside it, would
need a new version. So this looks at the whole draft, one time, after the last job:

- it has exactly the files that `expected` names;
- each update feed names the package of this version, with the size and the SHA-256 that GitHub has for it.

It needs `gh` with GH_REPO and a token that can write contents, because others do not see a draft. Prints the
files with their digests as a Markdown table. On a fault prints ::error:: lines and exits 1.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys

# The channel of each update package, as in the names of its files. Windows x64 is the first channel, and only its
# package and its feed for old versions have a name without it.
CHANNELS = {
    "win": ("-full.nupkg", "RELEASES"),
    "win-arm64": ("-win-arm64-full.nupkg", "RELEASES-win-arm64"),
    "linux": ("-linux-full.nupkg", "RELEASES-linux"),
    "osx-arm64": ("-osx-arm64-full.nupkg", "RELEASES-osx-arm64"),
    "osx-x64": ("-osx-x64-full.nupkg", "RELEASES-osx-x64"),
}
DOWNLOADS = ("win-x64.msi", "win-arm64.msi", "linux-x64.AppImage", "osx-arm64.zip", "osx-x64.zip")


def package(version: str, channel: str) -> str:
    return f"Daqifi.App-{version}{CHANNELS[channel][0]}"


def expected(version: str) -> set[str]:
    names = {f"DAQiFi-{version}-{end}" for end in DOWNLOADS}
    for channel, (_, old_feed) in CHANNELS.items():
        names |= {package(version, channel), f"releases.{channel}.json", old_feed}
    return names


def faults(version: str, assets: list[dict], read) -> list[str]:
    """What is wrong. `assets` is GitHub's list, `read` gives the text of one of them."""
    files = {asset["name"]: asset for asset in assets}
    wanted = expected(version)
    found = [f"{name} is missing" for name in sorted(wanted - files.keys())]
    found += [f"{name} does not belong to {version}" for name in sorted(files.keys() - wanted)]
    found += [f"{name} is not uploaded completely (state {asset.get('state')})"
              for name, asset in sorted(files.items()) if asset.get("state") != "uploaded"]
    if found:
        return found

    for channel, (_, old_feed) in CHANNELS.items():
        name = package(version, channel)
        size, digest = files[name]["size"], (files[name].get("digest") or "").lower()

        feed = f"releases.{channel}.json"
        entries = json.loads(read(files[feed]))["Assets"]
        named = [(e["Version"], e["FileName"], e["Size"], f"sha256:{e['SHA256'].lower()}") for e in entries]
        if named != [(version, name, size, digest)]:
            found.append(f"{feed} names {named}, but the release has {name}, {size} bytes, {digest}")

        # One line for each package: SHA-1, name, size. GitHub gives no SHA-1 to compare.
        lines = [line.split()[1:] for line in read(files[old_feed]).lstrip("\ufeff").splitlines() if line.strip()]
        if lines != [[name, str(size)]]:
            found.append(f"{old_feed} names {lines}, but the release has {name}, {size} bytes")
    return found


def gh(*args: str) -> str:
    return subprocess.run(["gh", "api", *args], check=True, stdout=subprocess.PIPE, encoding="utf-8").stdout


def main(argv: list[str]) -> int:
    tag, repo = argv[0], os.environ["GH_REPO"]
    # By the list: the address with the tag in it does not find a draft.
    releases = [r for r in json.loads(gh(f"repos/{repo}/releases?per_page=100")) if r["tag_name"] == tag]
    if len(releases) != 1:
        print(f"::error::Expected one release for {tag}, found {len(releases)}.")
        return 1

    assets = json.loads(gh(f"repos/{repo}/releases/{releases[0]['id']}/assets?per_page=100"))
    found = faults(tag.removeprefix("v"), assets, lambda asset: gh(
        "-H", "Accept: application/octet-stream", f"repos/{repo}/releases/assets/{asset['id']}"))
    for fault in found:
        print(f"::error::Release {tag}: {fault}.")
    if found:
        return 1

    print(f"### {tag}: all {len(assets)} files are there, and the update feeds name them\n")
    print("| File | Bytes | Digest |\n| --- | ---: | --- |")
    for asset in sorted(assets, key=lambda a: a["name"]):
        print(f"| {asset['name']} | {asset['size']} | `{asset['digest']}` |")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
