#!/usr/bin/env python3
"""Make the WinGet manifests for a new DAQiFi release from the checked-in ones (#481).

Why this exists: winget-releaser and `komac update` rebuild the installer list from an
analysis of the new MSI, and that analysis returns ONE installer. The checked-in manifests
have TWO installers that point at the same MSI: Scope machine with `ALLUSERS=1`, and Scope
user. An automatic update through those tools would drop the machine entry and its switch,
so `winget install --scope machine` would silently install for the current user only.

So this script copies the checked-in manifests and changes only what changes per release:
the version, the installer URL, its SHA-256 and the MSI ProductCode. Then it checks that
the result still has both installers and the machine switch, and fails if it does not.

It also checks the AppsAndFeaturesEntries item, which must describe the Apps entry that
Windows shows (#746). Velopack's MSI hides its own Windows Installer entry
(ARPSYSTEMCOMPONENT=1) and writes a visible entry with the key `MSI:Daqifi.App` and no
WindowsInstaller value, so WinGet reads that entry as an `exe` install. The item must say
`ProductCode: MSI:Daqifi.App` and `InstallerType: exe`: otherwise WinGet does not match the
installed copy, or refuses to upgrade it with an MSI. These values are the same in every
version, so the script does not change them; only the top-level ProductCode (the MSI's) does.

With --excluded-markets, it adds a top-level `Markets: ExcludedMarkets:` list. WinGet then does
not choose either installer on a PC whose Windows region is in that list. The release workflow
passes the markets that the download host does not serve, so WinGet does not offer an install
or upgrade there that would fail at the download.

Usage:
  make_winget_manifests.py --template DIR --version 4.0.0 --url https://.../x.msi \
      --sha256 HEX --product-code '{GUID}' --out ROOT [--excluded-markets AF RU]

The manifests are written to ROOT/manifests/d/DAQiFi/DAQiFi/<version>/, the layout of
microsoft/winget-pkgs. The script prints that folder on success.

Standard library only, like the other scripts in this folder.
"""

from __future__ import annotations

import argparse
import os
import re
import sys

IDENTIFIER = "DAQiFi.DAQiFi"
INSTALLER_FILE = f"{IDENTIFIER}.installer.yaml"
MACHINE_SWITCH = "ALLUSERS=1"
# The visible Apps entry that Velopack's MSI writes, as WinGet sees it (#746).
ARP_PRODUCT_CODE = "MSI:Daqifi.App"
ARP_INSTALLER_TYPE = "exe"

VERSION_RE = re.compile(r"^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$")
SHA256_RE = re.compile(r"^[0-9A-F]{64}$")
MARKET_RE = re.compile(r"^[A-Z]{2}$")
GUID_RE = re.compile(r"^\{[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}\}$")


class ManifestError(Exception):
    """The input or the generated manifests are not what a release needs."""


def _field(text: str, name: str) -> list[str]:
    """Every value of a `Name: value` line, at any indent, with quotes removed."""
    pattern = re.compile(rf"^\s*-?\s*{re.escape(name)}:\s*(.+?)\s*$", re.MULTILINE)
    return [value.strip("'\"") for value in pattern.findall(text)]


def _one(text: str, name: str) -> str:
    values = sorted(set(_field(text, name)))
    if len(values) != 1:
        raise ManifestError(f"expected one value for {name} in the template, found {values}")
    return values[0]


def _top(text: str, name: str) -> list[str]:
    """Every value of a top-level (not indented) `Name: value` line, with quotes removed."""
    pattern = re.compile(rf"^{re.escape(name)}:\s*(.+?)\s*$", re.MULTILINE)
    return [value.strip("'\"") for value in pattern.findall(text)]


def _list_entries(text: str, key: str) -> list[str]:
    """The text of each entry of a top-level list, one string per entry."""
    # The list ends at the next top-level key: a line that starts with neither a space nor "-".
    match = re.search(rf"^{re.escape(key)}:[ \t]*\n(.*?)(?=^[^\s-])", text, re.MULTILINE | re.DOTALL)
    if not match:
        raise ManifestError(f"no {key}: list")
    entries = re.split(r"^- ", match.group(1), flags=re.MULTILINE)
    return [entry for entry in entries if entry.strip()]


def split_installers(text: str) -> list[str]:
    """The text of each entry under `Installers:`, one string per entry."""
    return _list_entries(text, "Installers")


def check_installer_manifest(text: str, version: str, url: str, sha256: str,
                             product_code: str) -> None:
    """Fail unless the installer manifest has both scopes and the values of this release."""
    entries = split_installers(text)
    scopes = sorted(_one(entry, "Scope") for entry in entries)
    if scopes != ["machine", "user"]:
        raise ManifestError(f"expected one machine and one user installer, found {scopes}")
    for entry in entries:
        scope = _one(entry, "Scope")
        if _field(entry, "InstallerUrl") != [url]:
            raise ManifestError(f"{scope} installer: InstallerUrl is not {url}")
        if _field(entry, "InstallerSha256") != [sha256]:
            raise ManifestError(f"{scope} installer: InstallerSha256 is not {sha256}")
        custom = _field(entry, "Custom")
        if scope == "machine" and custom != [MACHINE_SWITCH]:
            raise ManifestError(f"machine installer: Custom switch is {custom}, not {MACHINE_SWITCH}")
        if scope == "user" and custom:
            raise ManifestError(f"user installer: has a Custom switch {custom}; it must have none")
    if _top(text, "ProductCode") != [product_code]:
        raise ManifestError(f"top-level ProductCode is {_top(text, 'ProductCode')}, not {product_code}")
    if _top(text, "InstallerType") != ["msi"]:
        raise ManifestError(f"top-level InstallerType is {_top(text, 'InstallerType')}, not msi")
    arp_entries = _list_entries(text, "AppsAndFeaturesEntries")
    if len(arp_entries) != 1:
        raise ManifestError(f"expected one AppsAndFeaturesEntries item, found {len(arp_entries)}")
    for name, want in (("ProductCode", ARP_PRODUCT_CODE), ("InstallerType", ARP_INSTALLER_TYPE)):
        if _field(arp_entries[0], name) != [want]:
            raise ManifestError(
                f"AppsAndFeaturesEntries {name} is {_field(arp_entries[0], name)}, not {want}: "
                "it must describe the visible Apps entry that Velopack writes (#746)")
    for entry in entries:
        scope = _one(entry, "Scope")
        if _field(entry, "ProductCode"):
            raise ManifestError(f"{scope} installer has its own ProductCode; keep it top-level only")
        # WinGet uses a non-empty installer-level list INSTEAD of the top-level one, so a list
        # here would drop the checked MSI:Daqifi.App / exe entry for this scope (#746).
        if re.search(r"^\s*AppsAndFeaturesEntries:", entry, re.MULTILINE):
            raise ManifestError(
                f"{scope} installer has its own AppsAndFeaturesEntries, which would replace the "
                "top-level item for that scope (#746); keep the list top-level only")
    if _field(text, "PackageVersion") != [version]:
        raise ManifestError(f"PackageVersion is not {version}")


def markets_block(excluded_markets: tuple[str, ...]) -> str:
    """The top-level Markets block for these excluded markets."""
    return "Markets:\n  ExcludedMarkets:\n" + "".join(f"  - {code}\n" for code in excluded_markets)


def check_markets(text: str, excluded_markets: tuple[str, ...]) -> None:
    """Fail unless the manifest excludes exactly these markets, at the top level only."""
    top = re.findall(r"^Markets:", text, re.MULTILINE)
    if excluded_markets:
        if len(top) != 1 or markets_block(excluded_markets) not in text:
            raise ManifestError(f"the top-level Markets block does not exclude exactly {list(excluded_markets)}")
    elif top:
        raise ManifestError("the manifest has a top-level Markets block, but no markets were given")
    for entry in split_installers(text):
        # An installer-level value replaces the top-level one for that installer.
        if re.search(r"^\s*Markets:", entry, re.MULTILINE):
            raise ManifestError(f"{_one(entry, 'Scope')} installer has its own Markets; keep it top-level only")


def validate_inputs(version: str, url: str, sha256: str, product_code: str) -> tuple[str, str]:
    """Return the SHA-256 and ProductCode in upper case, or raise for a bad value."""
    if not VERSION_RE.match(version):
        raise ManifestError(f"version {version!r} is not like 4.0.0 or 4.0.0-beta.2")
    if not (url.startswith("https://") and url.endswith(".msi")):
        raise ManifestError(f"url {url!r} is not an https URL of an .msi")
    # GitHub gives a release asset's digest as "sha256:<hex>"; accept it as it is copied.
    sha256 = sha256.removeprefix("sha256:").upper()
    if not SHA256_RE.match(sha256):
        raise ManifestError(f"sha256 {sha256!r} is not 64 hex digits")
    product_code = product_code.upper()
    if not product_code.startswith("{"):
        product_code = "{" + product_code + "}"
    if not GUID_RE.match(product_code):
        raise ManifestError(f"product code {product_code!r} is not a GUID")
    return sha256, product_code


def _version_pattern(version: str) -> re.Pattern[str]:
    """The version as a whole token: not after a digit or a dot (so 14.0.0 is not 4.0.0), but
    after the "v" of a tag, yes; and not followed by more of a version (so 4.0.0-beta.10 does
    not contain 4.0.0-beta.1)."""
    return re.compile(rf"(?<![0-9.]){re.escape(version)}(?![0-9A-Za-z])")


def make_manifests(template_dir: str, version: str, url: str, sha256: str,
                   product_code: str, excluded_markets: tuple[str, ...] = ()) -> dict[str, str]:
    """Return {file name: text} for the new release, checked."""
    sha256, product_code = validate_inputs(version, url, sha256, product_code)
    excluded_markets = tuple(excluded_markets)
    for code in excluded_markets:
        if not MARKET_RE.match(code):
            raise ManifestError(f"market {code!r} is not a two-letter upper-case region code like RU")
    if len(set(excluded_markets)) != len(excluded_markets):
        raise ManifestError(f"the excluded markets {list(excluded_markets)} contain a duplicate")
    names = sorted(name for name in os.listdir(template_dir) if name.endswith(".yaml"))
    if INSTALLER_FILE not in names:
        raise ManifestError(f"{INSTALLER_FILE} is not in {template_dir}")
    texts = {}
    for name in names:
        with open(os.path.join(template_dir, name), encoding="utf-8") as handle:
            texts[name] = handle.read()

    installer = texts[INSTALLER_FILE]
    old_version = _one(installer, "PackageVersion")
    old_url = _one(installer, "InstallerUrl")
    old_sha = _one(installer, "InstallerSha256")
    top_codes = _top(installer, "ProductCode")
    if len(top_codes) != 1:
        raise ManifestError(f"expected one top-level ProductCode in the template, found {top_codes}")
    old_code = top_codes[0]
    # The template must itself pass, so a hand edit that already lost a scope is caught here
    # and not blamed on the new release.
    check_installer_manifest(installer, old_version, old_url, old_sha, old_code)
    check_markets(installer, ())

    result = {}
    for name, text in texts.items():
        # URL first: it contains the old version, which the next replace would change.
        text = text.replace(old_url, url)
        text = text.replace(old_sha, sha256).replace(old_code, product_code)
        text = _version_pattern(old_version).sub(version, text)
        result[name] = text

    if excluded_markets:
        installer = result[INSTALLER_FILE]
        if installer.count("\nInstallers:\n") != 1:
            raise ManifestError("expected one top-level Installers: line in the installer manifest")
        result[INSTALLER_FILE] = installer.replace(
            "\nInstallers:\n", "\n" + markets_block(excluded_markets) + "Installers:\n")

    check_installer_manifest(result[INSTALLER_FILE], version, url, sha256, product_code)
    check_markets(result[INSTALLER_FILE], excluded_markets)
    for name, text in result.items():
        if _field(text, "PackageVersion") != [version]:
            raise ManifestError(f"{name}: PackageVersion is not {version}")
        if old_version != version and _version_pattern(old_version).search(text):
            raise ManifestError(f"{name}: still contains the template version {old_version}")
        for old in {old_sha, old_code} - {sha256, product_code}:
            if old in text:
                raise ManifestError(f"{name}: still contains the template value {old}")
    return result


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--template", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--url", required=True)
    parser.add_argument("--sha256", required=True)
    parser.add_argument("--product-code", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--excluded-markets", nargs="*", default=[], metavar="CODE",
                        help="two-letter region codes where WinGet must not choose an installer")
    args = parser.parse_args(argv)
    try:
        files = make_manifests(args.template, args.version, args.url, args.sha256,
                               args.product_code, tuple(args.excluded_markets))
    except ManifestError as error:
        print(f"::error::WinGet manifests: {error}", file=sys.stderr)
        return 1
    folder = os.path.join(args.out, "manifests", "d", "DAQiFi", "DAQiFi", args.version)
    os.makedirs(folder, exist_ok=True)
    for name, text in files.items():
        with open(os.path.join(folder, name), "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)
    print(folder)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
