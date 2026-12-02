#!/usr/bin/env python3
"""Self-test for windows_signing.py.

Every case uses dummy values. The refusals are the point: an earlier revision of the signing step
let a stable tag with no signer pack an unsigned MSI, and the PR checks could not see it. Run
directly; exits 0 if every case behaves.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
SCRIPT = os.path.join(HERE, "windows_signing.py")

failures: list[str] = []


def run(args: list[str], env: dict[str, str]) -> subprocess.CompletedProcess[str]:
    base = {k: v for k, v in os.environ.items()
            if k not in ("TAG", "PRERELEASE", "CLIENT_ID", "SIGN_PARAMS", "PROFILE", "SIGN_METADATA")}
    return subprocess.run([sys.executable, SCRIPT, *args], env={**base, **env},
                          capture_output=True, text=True, check=False)


def check(name: str, ok: bool, detail: str = "") -> None:
    print(("PASS " if ok else "FAIL ") + name)
    if not ok:
        failures.append(f"{name}: {detail}")


def decide(name: str, env: dict[str, str], *, code: int, metadata_profile: str | None = None,
           message: str | None = None) -> None:
    out = os.path.join(tempfile.mkdtemp(prefix="signing-"), "artifact-signing.json")
    r = run(["decide", "--metadata-out", out], {"TAG": "v9.9.9", **env})
    detail = f"exit {r.returncode}, stdout {r.stdout!r}, stderr {r.stderr!r}"
    ok = r.returncode == code
    if metadata_profile is None:
        ok = ok and "SIGN_METADATA=" not in r.stdout and not os.path.exists(out)
    else:
        ok = ok and f"SIGN_METADATA={out}" in r.stdout and os.path.exists(out)
        if ok:
            with open(out, encoding="utf-8") as f:
                meta = json.load(f)
            ok = meta == {"Endpoint": "https://wus.codesigning.azure.net/",
                          "CodeSigningAccountName": "daqifisigning",
                          "CertificateProfileName": metadata_profile}
    if message is not None:
        ok = ok and message in r.stderr
    # decide's stdout goes to $GITHUB_ENV: it may hold NAME=value lines and nothing else.
    ok = ok and all("=" in line and not line.startswith("::") for line in r.stdout.splitlines())
    check(name, ok, detail)


def verify(name: str, env: dict[str, str], status: str, signer: str, *, code: int,
           message: str | None = None) -> None:
    r = run(["verify", "--status", status, "--signer", signer], env)
    ok = r.returncode == code and (message is None or message in r.stderr)
    check(name, ok, f"exit {r.returncode}, stderr {r.stderr!r}")


AZURE = {"CLIENT_ID": "00000000-0000-0000-0000-000000000000"}
STABLE = {"PRERELEASE": "false"}
PRE = {"PRERELEASE": "true"}

# ---- decide -------------------------------------------------------------------------------

decide("stable, no signer at all: refused", {**STABLE}, code=1,
       message="stable release and nothing is configured to sign it")
decide("prerelease, no signer at all: unsigned build allowed", {**PRE}, code=0)
decide("stable, Azure, profile missing: refused", {**STABLE, **AZURE}, code=1,
       message="SIGNING_CERT_PROFILE is unset")
decide("prerelease, Azure, profile missing: refused", {**PRE, **AZURE}, code=1,
       message="SIGNING_CERT_PROFILE is unset")
decide("stable, test profile: refused", {**STABLE, **AZURE, "PROFILE": "daqifi-public-trust-test"},
       code=1, message="must be signed by daqifi-public-trust")
decide("stable, a renamed profile that only contains the name: refused",
       {**STABLE, **AZURE, "PROFILE": "daqifi-public-trust-old"}, code=1)
decide("stable, production profile: metadata written", {**STABLE, **AZURE, "PROFILE": "daqifi-public-trust"},
       code=0, metadata_profile="daqifi-public-trust")
decide("prerelease, test profile: metadata written", {**PRE, **AZURE, "PROFILE": "daqifi-public-trust-test"},
       code=0, metadata_profile="daqifi-public-trust-test")
decide("prerelease, production profile: metadata written", {**PRE, **AZURE, "PROFILE": "daqifi-public-trust"},
       code=0, metadata_profile="daqifi-public-trust")
decide("override set with Azure and no profile: override signs, no Azure metadata",
       {**STABLE, **AZURE, "SIGN_PARAMS": "/f dummy.pfx"}, code=0, message="WINDOWS_SIGN_PARAMS is set")
decide("override set, stable, no Azure: override signs", {**STABLE, "SIGN_PARAMS": "/f dummy.pfx"}, code=0)
decide("PRERELEASE missing is treated as stable", {**AZURE, "PROFILE": "daqifi-public-trust-test"}, code=1)

# ---- verify -------------------------------------------------------------------------------

META = {"SIGN_METADATA": "/tmp/artifact-signing.json"}
OVERRIDE = {"SIGN_PARAMS": "/f dummy.pfx"}

verify("unsigned prerelease, no signer configured: passes", {**PRE}, "NotSigned", "", code=0)
verify("signer configured but MSI unsigned: refused", {**PRE, **META}, "NotSigned", "", code=1,
       message="has no signature")
# The test profile signs under its own publisher name. Every case below that stands for a
# test-profile build uses that name, because asserting "DAQiFi, LLC" here is what let the suite
# pass while the pipeline refused every prerelease it signed.
TEST_NAME = "DAQiFi, LLC(TEST ONLY)"

verify("prerelease, test profile (untrusted root): passes", {**PRE, **META}, "UnknownError", TEST_NAME, code=0)
verify("prerelease, test profile reported NotTrusted: passes", {**PRE, **META}, "NotTrusted", TEST_NAME, code=0)
verify("prerelease, production profile: passes", {**PRE, **META}, "Valid", "DAQiFi, LLC", code=0)
verify("stable, test profile name: refused by name, whatever the status",
       {**STABLE, **META}, "Valid", TEST_NAME, code=1, message="test profile")
verify("stable, test profile (untrusted root): refused", {**STABLE, **META}, "UnknownError", TEST_NAME,
       code=1, message="test profile")
verify("prerelease, test profile, hash mismatch: refused", {**PRE, **META}, "HashMismatch", TEST_NAME, code=1)
verify("stable, production profile but untrusted: refused", {**STABLE, **META}, "UnknownError", "DAQiFi, LLC",
       code=1, message="not Valid")
verify("stable, production profile: passes", {**STABLE, **META}, "Valid", "DAQiFi, LLC", code=0)
verify("stable, override with another publisher: refused", {**STABLE, **OVERRIDE}, "Valid", "Someone Else",
       code=1, message="not 'DAQiFi, LLC'")
verify("prerelease, override with another publisher: refused", {**PRE, **OVERRIDE}, "Valid", "Someone Else", code=1)
verify("stable, override, untrusted: refused", {**STABLE, **OVERRIDE}, "NotTrusted", "DAQiFi, LLC", code=1)
verify("stable, override, trusted DAQiFi: passes", {**STABLE, **OVERRIDE}, "Valid", "DAQiFi, LLC", code=0)
verify("prerelease, production profile reported NotTrusted: passes", {**PRE, **META}, "NotTrusted", "DAQiFi, LLC", code=0)
verify("prerelease, production profile, hash mismatch: refused", {**PRE, **META}, "HashMismatch", "DAQiFi, LLC", code=1)
verify("stable, hash mismatch: refused", {**STABLE, **META}, "HashMismatch", "DAQiFi, LLC", code=1)

if failures:
    print("\n" + "\n".join(failures))
    sys.exit(1)
print("\nall cases behave")
