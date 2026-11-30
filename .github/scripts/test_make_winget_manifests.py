#!/usr/bin/env python3
"""Self-test for make_winget_manifests.py.

The script exists to stop an automatic WinGet update from losing the machine installer and
its ALLUSERS=1 switch. So most cases here are the failures: a manifest that lost a scope or
the switch, and bad input values, must stop the release rather than open a pull request.

Run directly (`python3 test_make_winget_manifests.py`); no test framework needed.
Exits 0 if every case behaves, 1 otherwise.
"""

from __future__ import annotations

import os
import shutil
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
SCRIPT = os.path.join(HERE, "make_winget_manifests.py")
REPO = os.path.dirname(os.path.dirname(HERE))
TEMPLATE = os.path.join(REPO, "installer", "winget", "manifests", "d", "DAQiFi", "DAQiFi",
                        "4.0.0-beta.1")

sys.path.insert(0, HERE)
import make_winget_manifests as m  # noqa: E402

VERSION = "4.0.0"
URL = "https://github.com/daqifi/daqifi-app/releases/download/v4.0.0/DAQiFi-4.0.0-win-x64.msi"
SHA = "ab" * 32
CODE = "{11111111-2222-3333-4444-555555555555}"

failures: list[str] = []


def case(name: str, condition: bool, detail: str = "") -> None:
    print(("PASS " if condition else "FAIL ") + name + (f" ({detail})" if detail and not condition else ""))
    if not condition:
        failures.append(name)


def raises(func, *args) -> str | None:
    try:
        func(*args)
    except m.ManifestError as error:
        return str(error)
    return None


def mutated_template(old: str, new: str) -> str:
    folder = tempfile.mkdtemp()
    for name in os.listdir(TEMPLATE):
        shutil.copy(os.path.join(TEMPLATE, name), folder)
    path = os.path.join(folder, m.INSTALLER_FILE)
    with open(path, encoding="utf-8") as handle:
        text = handle.read()
    assert old in text, f"test setup: {old!r} not in the template"
    with open(path, "w", encoding="utf-8") as handle:
        handle.write(text.replace(old, new))
    return folder


# ---- the real template, a new stable release ----
files = m.make_manifests(TEMPLATE, VERSION, URL, SHA, CODE)
installer = files[m.INSTALLER_FILE]
entries = m.split_installers(installer)
case("two installers survive", len(entries) == 2, str(len(entries)))
case("machine installer keeps ALLUSERS=1",
     any("Scope: machine" in e and "Custom: ALLUSERS=1" in e for e in entries))
case("user installer has no switch",
     any("Scope: user" in e and "InstallerSwitches" not in e for e in entries))
case("both URLs are the new MSI", installer.count(URL) == 2)
case("SHA-256 is upper case, twice", installer.count(SHA.upper()) == 2)
case("ProductCode replaced at both places", installer.count(CODE) == 2)
case("no beta.1 left in any file",
     not any("4.0.0-beta.1" in t for t in files.values()))
locale = files["DAQiFi.DAQiFi.locale.en-US.yaml"]
case("release notes URL follows the tag",
     "releases/tag/v4.0.0\n" in locale, locale[-200:])
case("unchanged fields are kept",
     "MinimumOSVersion: 10.0.17763.0" in installer
     and "UpgradeCode: '{9D6BF458-920E-5EE5-BEAE-A0524165E85A}'" in installer
     and "DefaultInstallLocation: '%ProgramFiles%\\Daqifi.App'" in installer)
case("same file names as the template",
     sorted(files) == sorted(n for n in os.listdir(TEMPLATE) if n.endswith(".yaml")))

# ---- a later beta whose version starts with the template's (4.0.0-beta.1) ----
for later in ("4.0.0-beta.10", "4.0.0-beta.11", "4.0.0-beta.19"):
    later_url = URL.replace("4.0.0", later)
    error = raises(m.make_manifests, TEMPLATE, later, later_url, SHA, CODE)
    case(f"{later} is accepted", error is None, str(error))
    if error is None:
        made = m.make_manifests(TEMPLATE, later, later_url, SHA, CODE)
        case(f"{later}: every PackageVersion is {later}",
             all(m._field(text, "PackageVersion") == [later] for text in made.values()))
        case(f"{later}: release notes URL is the {later} tag",
             f"releases/tag/v{later}\n" in made["DAQiFi.DAQiFi.locale.en-US.yaml"])

# ---- GitHub's digest format is accepted as it is copied ----
prefix_error = raises(m.make_manifests, TEMPLATE, VERSION, URL, "sha256:" + SHA, CODE)
case("sha256: prefix is accepted", prefix_error is None, str(prefix_error))
if prefix_error is None:
    case("sha256: prefix is removed from the manifest",
         m.make_manifests(TEMPLATE, VERSION, URL, "sha256:" + SHA, CODE)[m.INSTALLER_FILE].count(SHA.upper()) == 2)

# ---- regenerating the template's own release reproduces it byte for byte ----
with open(os.path.join(TEMPLATE, m.INSTALLER_FILE), encoding="utf-8") as handle:
    original = handle.read()
same = m.make_manifests(
    TEMPLATE, "4.0.0-beta.1",
    "https://github.com/daqifi/daqifi-app/releases/download/v4.0.0-beta.1/DAQiFi-4.0.0-beta.1-win-x64.msi",
    "98aaa82895d2074e845ad362d1ea7432376b1a9bbd8bae6b7cd3a563e46d462b",
    "8afddf3f-348c-46e5-ace9-d56d6197cf6d")
case("identity run reproduces the template", same[m.INSTALLER_FILE] == original)

# ---- templates that already lost what matters ----
no_user = mutated_template("  Scope: user\n", "  Scope: machine\n")
case("template with two machine installers is refused",
     raises(m.make_manifests, no_user, VERSION, URL, SHA, CODE) is not None)
no_switch = mutated_template("    Custom: ALLUSERS=1\n", "    Custom: REBOOT=ReallySuppress\n")
case("template without ALLUSERS=1 is refused",
     raises(m.make_manifests, no_switch, VERSION, URL, SHA, CODE) is not None)
start = original.index("- Architecture: x64\n  Scope: user")
one_entry = mutated_template(original[start:original.index("ManifestType: installer")], "")
case("template with one installer is refused",
     raises(m.make_manifests, one_entry, VERSION, URL, SHA, CODE) is not None)

# ---- bad input values ----
case("bad version is refused", raises(m.make_manifests, TEMPLATE, "v4.0.0", URL, SHA, CODE) is not None)
case("non-https URL is refused",
     raises(m.make_manifests, TEMPLATE, VERSION, URL.replace("https", "http"), SHA, CODE) is not None)
case("short SHA-256 is refused", raises(m.make_manifests, TEMPLATE, VERSION, URL, "abc", CODE) is not None)
case("bad ProductCode is refused", raises(m.make_manifests, TEMPLATE, VERSION, URL, SHA, "{nope}") is not None)

# ---- the command line writes the winget-pkgs layout and prints the folder ----
out = tempfile.mkdtemp()
run = subprocess.run([sys.executable, SCRIPT, "--template", TEMPLATE, "--version", VERSION,
                      "--url", URL, "--sha256", SHA, "--product-code", CODE, "--out", out],
                     capture_output=True, text=True, check=False)
folder = os.path.join(out, "manifests", "d", "DAQiFi", "DAQiFi", VERSION)
case("CLI exits 0", run.returncode == 0, run.stderr)
case("CLI prints the folder", run.stdout.strip() == folder, run.stdout)
case("CLI writes three manifests", os.path.isdir(folder) and len(os.listdir(folder)) == 3)
bad = subprocess.run([sys.executable, SCRIPT, "--template", no_switch, "--version", VERSION,
                      "--url", URL, "--sha256", SHA, "--product-code", CODE, "--out", out],
                     capture_output=True, text=True, check=False)
case("CLI exits 1 on a broken template", bad.returncode == 1 and "::error::" in bad.stderr, bad.stderr)

print()
if failures:
    print(f"{len(failures)} case(s) failed: {', '.join(failures)}")
    sys.exit(1)
print("All cases passed.")
