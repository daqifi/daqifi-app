#!/usr/bin/env python3
"""Submit the MSIs of a release to the Microsoft Store.

The Store installs the version of the last submission, and that copy then updates itself. So
without a new submission each new user starts with an old version. This script takes the packages
of the last submission, changes the version in their URLs, and submits them. The listing text, the
prices and the pictures stay as they are.

It uses the "Microsoft Store submission API for MSI or EXE app":
https://learn.microsoft.com/windows/apps/publish/store-submission-api

Without --commit it only reads: it signs in, and shows the packages and what would change.

The Store submits the whole draft of the app, also a change that a person left there. The API cannot
show the live listing, so this script cannot find such a change by itself. Instead, a person looks at
the draft in Partner Center one time and records its fingerprint, which the dry run prints, as
MS_STORE_DRAFT_FINGERPRINT. With another fingerprint the script submits nothing.

The credentials come from the environment, never from an argument: MS_STORE_TENANT_ID,
MS_STORE_CLIENT_ID, MS_STORE_CLIENT_SECRET and MS_STORE_SELLER_ID. docs/RUNBOOK-release.md says
how to make them.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

PRODUCT_ID = "c7e87986-3149-4714-a99f-4260a7bce8b7"  # store/microsoft-store-listing.md
API = "https://api.store.microsoft.com"
LOGIN = "https://login.microsoftonline.com"
DOWNLOADS = "https://downloads.daqifi.com/windows"
ARCHITECTURES = {"x64", "arm64"}
VERSION = r"\d+\.\d+\.\d+"


class StoreError(Exception):
    """Something that must stop the submission, in words for the log."""


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None  # the redirect then arrives as an HTTPError


OPENER = urllib.request.build_opener(NoRedirect)


class Store:
    def __init__(self, api: str, login: str, product: str, env: dict[str, str]):
        self.api, self.login, self.product, self.env = api, login, product, env
        self.token, self.token_until = "", 0.0

    def _sign_in(self) -> None:
        body = urllib.parse.urlencode({
            "grant_type": "client_credentials",
            "client_id": self.env["MS_STORE_CLIENT_ID"],
            "client_secret": self.env["MS_STORE_CLIENT_SECRET"],
            "scope": f"{API}/.default"}).encode()
        url = f"{self.login}/{self.env['MS_STORE_TENANT_ID']}/oauth2/v2.0/token"
        try:
            with OPENER.open(urllib.request.Request(url, data=body), timeout=60) as response:
                answer = json.load(response)
        except urllib.error.HTTPError as error:
            raise StoreError(f"Microsoft refused the sign-in (HTTP {error.code}). The client secret may have "
                             f"expired: {_text(error)}") from error
        self.token = answer["access_token"]
        self.token_until = time.time() + int(answer.get("expires_in", 3600)) - 300

    def call(self, method: str, path: str, body: dict | None = None) -> dict:
        """One call. Gives the responseData, or stops with the errors of the Store."""
        for attempt in range(5):
            if time.time() >= self.token_until:  # the validation can take longer than a token lives
                self._sign_in()
            request = urllib.request.Request(
                f"{self.api}/submission/v1/product/{self.product}/{path}", method=method,
                data=None if body is None else json.dumps(body).encode(),
                headers={"Authorization": f"Bearer {self.token}",
                         "X-Seller-Account-Id": self.env["MS_STORE_SELLER_ID"],
                         "Content-Type": "application/json"})
            try:
                with OPENER.open(request, timeout=120) as response:
                    answer = json.load(response)
                break
            except urllib.error.HTTPError as error:
                # 429 was not carried out. Another error can come after the Store did the work, so
                # only a read is safe to repeat.
                if attempt < 4 and (error.code == 429 or (error.code >= 500 and method == "GET")):
                    wait = error.headers.get("Retry-After", "")
                    time.sleep(int(wait) if wait.isdigit() else 30)
                    continue
                raise StoreError(f"{method} {path}: HTTP {error.code}: {_text(error)}") from error
        errors = answer.get("errors") or []
        for item in errors:
            print(f"  {item.get('code')}: {item.get('message')} ({item.get('target')})")
        if not answer.get("isSuccess"):
            raise StoreError(f"{method} {path} failed: {json.dumps(errors)}")
        return answer.get("responseData") or {}


def _text(error: urllib.error.HTTPError) -> str:
    return error.read().decode("utf-8", "replace")[:1000]


def new_packages(packages: list[dict], version: str) -> list[dict]:
    """The packages of the last submission, with the URLs of this version. Stops on a surprise."""
    result, seen = [], set()
    for package in packages:
        url = package.get("packageUrl", "")
        match = re.fullmatch(rf"{re.escape(DOWNLOADS)}/({VERSION})/DAQiFi-\1-win-(x64|arm64)\.msi", url)
        if not match:
            raise StoreError(f"The Store has a package URL that this script does not know: {url}")
        architecture = match[2]
        if [a.lower() for a in package.get("architectures", [])] != [architecture]:
            raise StoreError(f"{url} is entered as {package.get('architectures')}, not as {architecture}.")
        if tuple(map(int, match[1].split("."))) > tuple(map(int, version.split("."))):
            raise StoreError(f"The Store already has {match[1]}, which is newer than {version}.")
        seen.add(architecture)
        # The Store gives each package a new ID on a full update.
        changed = {k: v for k, v in package.items() if k != "packageId" and v is not None}
        changed["packageUrl"] = f"{DOWNLOADS}/{version}/DAQiFi-{version}-win-{architecture}.msi"
        result.append(changed)
    if seen != ARCHITECTURES or len(result) != len(ARCHITECTURES):
        raise StoreError(f"The Store has packages for {sorted(seen)} ({len(result)}), expected {sorted(ARCHITECTURES)}.")
    return result


def comparable(packages: list[dict]) -> list[str]:
    """The packages without what the Store may change by itself: the IDs, the order, empty fields."""
    return sorted(json.dumps({k: [i.lower() for i in v] if k in ("architectures", "languages") else v
                              for k, v in package.items() if k != "packageId" and v not in (None, "", [])},
                             sort_keys=True) for package in packages)


def fingerprint(store: Store, packages: list[dict], version: str) -> str:
    """A short name for all of the draft that a release does not change: the listing, the properties,
    the availability, and the packages without their version."""
    # Only in the URL: a version in another setting is a setting that a person must look at.
    settings = comparable([{**p, "packageUrl": p["packageUrl"].replace(version, "VERSION")} for p in packages])
    data = json.dumps([store.call("GET", "metadata"), settings], sort_keys=True)
    return hashlib.sha256(data.encode()).hexdigest()[:16]


def digests(release: dict, names: list[str]) -> dict[str, str]:
    """The SHA-256 that GitHub records for each MSI."""
    found = {a["name"]: a.get("digest") or "" for a in release.get("assets", [])}
    for name in names:
        if not re.fullmatch(r"sha256:[0-9a-f]{64}", found.get(name, "")):
            raise StoreError(f"The release has no file {name} with a SHA-256.")
    return {name: found[name].removeprefix("sha256:") for name in names}


def wait_for_download(url: str, sha256: str, minutes: float, pause: float) -> None:
    """The download host copies a release 10 to 17 minutes after it is published."""
    deadline = time.time() + minutes * 60
    while True:
        try:
            with OPENER.open(url, timeout=600) as response:
                digest = hashlib.sha256()
                while block := response.read(1 << 20):
                    digest.update(block)
            if digest.hexdigest() != sha256:
                raise StoreError(f"{url} has the SHA-256 {digest.hexdigest()}, the release has {sha256}.")
            print(f"{url}: the same file as in the release")
            return
        except urllib.error.HTTPError as error:
            if 300 <= error.code < 400:
                raise StoreError(f"{url} redirects, and the Store refuses that.") from error
            reason = f"HTTP {error.code}"
        except OSError as error:
            reason = str(error)
        if time.time() >= deadline:
            raise StoreError(f"{url} still gives {reason} after {minutes:g} minutes.")
        print(f"{url}: {reason}, waiting", flush=True)
        time.sleep(pause)


def submit(store: Store, version: str, release: dict | None, commit: bool, reviewed: str = "", *,
           download_minutes: float = 30, validation_minutes: float = 180, pause: float = 60) -> None:
    status = store.call("GET", "status")
    ongoing = status.get("ongoingSubmissionId")
    packages = store.call("GET", "packages").get("packages") or []
    changed = new_packages(packages, version)
    for old, new in zip(packages, changed):
        print(f"{old['packageUrl']}\n  -> {new['packageUrl']} {new.get('installerParameters', '')}")
    if ongoing:
        message = f"Submission {ongoing} is still in review."
        if commit:
            raise StoreError(f"{message} Run this again when it is finished, or cancel it in Partner Center.")
        print(message)
    actual = fingerprint(store, changed, version)
    message = f"The draft has the fingerprint {actual}, the reviewed one is {reviewed or 'not set'}."
    print(message)
    if commit and actual != reviewed:
        raise StoreError(f"{message} Look at the draft in Partner Center. If all of it may go live, set "
                         "MS_STORE_DRAFT_FINGERPRINT to the new value and run this again.")
    if not commit:
        print("DRY RUN: nothing was changed in the Store.")
        return

    names = [new["packageUrl"].rsplit("/", 1)[1] for new in changed]
    expected = digests(release or {}, names)
    for new, name in zip(changed, names):
        wait_for_download(new["packageUrl"], expected[name], download_minutes, pause)

    store.call("PUT", "packages", {"packages": changed})
    store.call("POST", "packages/commit")
    deadline = time.time() + validation_minutes * 60
    while not store.call("GET", "status").get("isReady"):
        if time.time() >= deadline:
            raise StoreError(f"The Store did not finish checking the packages in {validation_minutes:g} minutes. "
                             "Look at the draft in Partner Center.")
        print("The Store checks the packages, waiting", flush=True)
        time.sleep(pause)
    # The wait was long, and the Store submits what the draft holds now.
    current = store.call("GET", "packages").get("packages") or []
    if comparable(current) != comparable(changed):
        raise StoreError("The packages in the draft are not the ones that this script checked. Nothing was submitted.")
    if fingerprint(store, current, version) != reviewed:
        raise StoreError("The listing in the draft changed during the wait. Nothing was submitted.")
    answer = store.call("POST", "submit")
    print(f"SUBMITTED {version}: submission {answer.get('submissionId')}. "
          "Certification took about a day for 4.0.2. Partner Center shows the state.")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--version", required=True, help="for example 4.1.1")
    parser.add_argument("--release", help="the release as JSON, from the GitHub API; needed with --commit")
    parser.add_argument("--commit", action="store_true", help="submit; without this nothing changes")
    args = parser.parse_args()
    if not re.fullmatch(VERSION, args.version):
        parser.error("--version must look like 4.1.1")
    if args.commit and not args.release:
        parser.error("--commit needs --release")
    names = ["MS_STORE_TENANT_ID", "MS_STORE_CLIENT_ID", "MS_STORE_CLIENT_SECRET", "MS_STORE_SELLER_ID"]
    missing = [name for name in names if not os.environ.get(name)]
    if missing:
        print(f"::error::Missing: {', '.join(missing)}")
        return 1
    release = None
    if args.release:
        with open(args.release, encoding="utf-8") as file:
            release = json.load(file)
    try:
        submit(Store(API, LOGIN, PRODUCT_ID, {n: os.environ[n] for n in names}), args.version, release, args.commit,
               os.environ.get("MS_STORE_DRAFT_FINGERPRINT", ""))
    except StoreError as error:
        print(f"::error::{error}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
