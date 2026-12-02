#!/usr/bin/env python3
"""Decides what signs a Windows release build, and checks the signed MSI afterwards (#342).

The release workflow calls it twice. Both halves are here, and not in the workflow's shell, so
that test_windows_signing.py can run every case in PR CI with dummy values: the release run is
the only other place this logic executes, and a regression there is found one tag too late.

    python windows_signing.py decide --metadata-out <path>
        reads TAG, PRERELEASE, CLIENT_ID, SIGN_PARAMS and PROFILE from the environment.

        - WINDOWS_SIGN_PARAMS set: that certificate signs, Artifact Signing does not. Prints a
          notice and nothing else.
        - No Azure identity (CLIENT_ID empty): a prerelease may ship unsigned (a fork must still
          build); a stable release is refused.
        - Azure identity but no profile: refused.
        - A stable release on any profile except daqifi-public-trust: refused. The test profile
          signs under a root Windows does not trust, so a stable release signed by it would look
          signed and not be.
        - Otherwise writes the Artifact Signing metadata to <path>, echoes it, and prints
          SIGN_METADATA=<path> for $GITHUB_ENV.

    python windows_signing.py verify --status <s> --signer <name>
        reads PRERELEASE, SIGN_METADATA and SIGN_PARAMS from the environment. <s> and <name>
        are what Get-AuthenticodeSignature reports for the packed MSI (Status, and the simple
        name of the signer certificate, empty when there is none).

        - Nothing was configured to sign: passes. An unsigned prerelease is allowed; a stable one
          never gets this far, because decide refused it.
        - A signer was configured: the MSI must have a signature from DAQiFi, LLC. This is what
          makes a green run evidence that something was signed.
        - A prerelease may have an untrusted chain (the test profile: UnknownError or NotTrusted),
          but not a broken signature (HashMismatch and the like).
        - The test profile's certificate carries its OWN publisher name, DAQiFi, LLC(TEST ONLY),
          so a prerelease may be signed by either name. A stable release must be DAQiFi, LLC with
          Status Valid, which the test profile cannot reach on either count. This also covers
          WINDOWS_SIGN_PARAMS, which decide cannot check before packing.

Errors are printed as ::error:: lines and exit 1. Nothing here reads a secret's value beyond
whether it is empty.
"""

from __future__ import annotations

import argparse
import json
import os
import sys

ENDPOINT = "https://wus.codesigning.azure.net/"
ACCOUNT = "daqifisigning"
# The one profile whose signature Windows trusts. Named here rather than inferred from the
# profile name, so renaming a test profile cannot quietly satisfy the stable check.
PUBLIC_TRUST_PROFILE = "daqifi-public-trust"
# The simple name of each profile's certificate subject, read from the live profiles on
# 2026-12-02. They are NOT the same string: Artifact Signing appends "(TEST ONLY)" to the CN of a
# PublicTrustTest certificate, so a check that expects one name for both refuses every build the
# test profile signs -- which is every prerelease, until the production profile is selected.
EXPECTED_SIGNER = "DAQiFi, LLC"
TEST_SIGNER = "DAQiFi, LLC(TEST ONLY)"


def _env(name: str) -> str:
    return os.environ.get(name, "").strip()


def _is_prerelease() -> bool:
    return _env("PRERELEASE") == "true"


def _say(line: str) -> None:
    # Everything except SIGN_METADATA= goes to stderr: decide's stdout is appended to
    # $GITHUB_ENV, where any other line would break the file. The runner reads workflow
    # commands (::error:: and ::notice::) from stderr as well.
    sys.stderr.write(line + "\n")


def _fail(message: str) -> int:
    _say(f"::error::{message}")
    return 1


def decide(metadata_out: str) -> int:
    tag = _env("TAG") or "this tag"
    prerelease = _is_prerelease()

    if _env("SIGN_PARAMS"):
        _say("::notice::WINDOWS_SIGN_PARAMS is set; signing with that certificate, not Artifact Signing.")
        return 0

    if not _env("CLIENT_ID"):
        if not prerelease:
            return _fail(
                f"{tag} is a stable release and nothing is configured to sign it. Set the release "
                "environment's AZURE_* secrets (or WINDOWS_SIGN_PARAMS) and re-run, or tag a "
                "prerelease; nothing was packaged.")
        # The pack step emits the unsigned notice.
        return 0

    profile = _env("PROFILE")
    if not profile:
        return _fail("SIGNING_CERT_PROFILE is unset on the release environment; nothing was packaged.")

    if not prerelease and profile != PUBLIC_TRUST_PROFILE:
        return _fail(
            f"{tag} is a stable release, so it must be signed by {PUBLIC_TRUST_PROFILE}, but "
            f"SIGNING_CERT_PROFILE is '{profile}'. Set that variable on the release environment "
            "and re-run; nothing was packaged.")

    metadata = {
        "Endpoint": ENDPOINT,
        "CodeSigningAccountName": ACCOUNT,
        "CertificateProfileName": profile,
    }
    with open(metadata_out, "w", encoding="utf-8") as f:
        json.dump(metadata, f, indent=2)
        f.write("\n")
    # The metadata names an account and a profile, not a secret, so the log may show it.
    _say(json.dumps(metadata, indent=2))
    print(f"SIGN_METADATA={metadata_out}")
    return 0


def verify(status: str, signer: str) -> int:
    status = status.strip()
    signer = signer.strip()
    configured = bool(_env("SIGN_METADATA") or _env("SIGN_PARAMS"))
    _say(f"MSI signature: status={status or '-'} signer={signer or '-'}")

    if not configured:
        _say("::notice::Nothing was configured to sign this build, and the MSI was not checked for a signature.")
        return 0

    if not signer:
        return _fail(
            "A signer was configured, but the packed MSI has no signature. The pack step did not "
            "sign; nothing was uploaded.")

    if signer == TEST_SIGNER and not _is_prerelease():
        return _fail(
            f"The packed MSI is signed by '{TEST_SIGNER}', which is the test profile's "
            f"certificate, and this is a stable release; nothing was uploaded.")

    allowed = {EXPECTED_SIGNER, TEST_SIGNER} if _is_prerelease() else {EXPECTED_SIGNER}
    if signer not in allowed:
        return _fail(
            f"The packed MSI is signed by '{signer}', not '{EXPECTED_SIGNER}'; nothing was uploaded.")

    # A prerelease may carry the test profile's untrusted chain, which Windows reports as
    # UnknownError (root not trusted) or NotTrusted. Anything else, such as HashMismatch, means
    # the file or its signature is broken, and that is refused for prereleases too.
    if _is_prerelease() and status not in ("Valid", "UnknownError", "NotTrusted"):
        return _fail(
            f"The packed MSI is signed by {EXPECTED_SIGNER}, but Windows reports its signature as "
            f"'{status}'; nothing was uploaded.")

    if not _is_prerelease() and status != "Valid":
        return _fail(
            f"The packed MSI is signed by {EXPECTED_SIGNER}, but Windows reports its signature as "
            f"'{status}', not Valid. A stable release needs a trusted signature (is it the test "
            "profile, or an untrusted certificate in WINDOWS_SIGN_PARAMS?); nothing was uploaded.")

    return 0


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    d = sub.add_parser("decide")
    d.add_argument("--metadata-out", required=True)
    v = sub.add_parser("verify")
    v.add_argument("--status", required=True)
    v.add_argument("--signer", required=True)
    args = parser.parse_args(argv)
    if args.command == "decide":
        return decide(args.metadata_out)
    return verify(args.status, args.signer)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
