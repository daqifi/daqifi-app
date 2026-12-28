#!/usr/bin/env python3
"""Self-test for the two scripts of the App stores workflow.

A release sends the app to the stores with no person beside it. So these cases check that a dry run
changes nothing, and that a surprise stops the upload before the store has a half-made submission.

tools/microsoft-store/submit.py runs against a small copy of the Store on localhost.
tools/play/publish.py runs with stubs in place of the Google libraries, so nothing must be installed.

Exits 0 if every case behaves, 1 otherwise.
"""

from __future__ import annotations

import contextlib
import hashlib
import http.server
import importlib.util
import io
import json
import pathlib
import sys
import tempfile
import threading
import types
from unittest import mock

REPO = pathlib.Path(__file__).resolve().parents[2]
sys.dont_write_bytecode = True
failures: list[str] = []


def case(name: str, condition: bool, detail: object = "") -> None:
    print(("PASS " if condition else "FAIL ") + name + (f" ({detail})" if not condition else ""))
    if not condition:
        failures.append(name)


def load(name: str, path: str) -> types.ModuleType:
    spec = importlib.util.spec_from_file_location(name, REPO / path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


# ---- Microsoft Store ----

ms = load("ms_submit", "tools/microsoft-store/submit.py")
MSI = b"an installer"
LISTING = {"listings": [{"language": "en-us", "description": "DAQiFi"}]}
ENV = {"MS_STORE_TENANT_ID": "tenant", "MS_STORE_CLIENT_ID": "client",
       "MS_STORE_CLIENT_SECRET": "secret", "MS_STORE_SELLER_ID": "42"}


class FakeStore(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def answer(self, code: int, body: bytes = b"", **headers: str) -> None:
        self.send_response(code)
        for key, value in headers.items():
            self.send_header(key.replace("_", "-"), value)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def handle_any(self) -> None:
        state = self.server.state
        body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
        if self.path.endswith("/token"):
            self.answer(200, json.dumps({"access_token": "t", "expires_in": 3600}).encode())
            return
        if self.path.startswith("/windows/"):
            state["downloads"] += 1
            if state["redirect"]:
                self.answer(302, Location="/elsewhere")
            elif state["downloads"] == 1:
                self.answer(404)  # not copied yet
            else:
                self.answer(200, MSI)
            return
        if self.headers["Authorization"] != "Bearer t" or self.headers["X-Seller-Account-Id"] != "42":
            self.answer(401)
            return
        call = f"{self.command} {self.path.split('/product/' + ms.PRODUCT_ID + '/')[1]}"
        state["calls"].append(call)
        if state["busy_once"]:
            state["busy_once"] = False
            self.answer(429, Retry_After="0")
            return
        data: dict = {}
        if call == "GET status":
            state["polls"] += "POST packages/commit" in state["calls"]
            data = {"isReady": state["polls"] >= 2, "ongoingSubmissionId": state["ongoing"]}
            if data["isReady"]:
                state["during_wait"](state)
        elif call == "GET packages":
            data = {"packages": state["packages"]}
        elif call == "GET metadata":
            data = state["listing"]
        elif call == "PUT packages":
            state["put"] = json.loads(body)
            # The Store gives new IDs, and here also another order and another case.
            state["packages"] = [{**p, "packageId": f"new{i}", "architectures": [a.title() for a in p["architectures"]]}
                                 for i, p in enumerate(reversed(state["put"]["packages"]))]
        elif call == "POST submit":
            data = {"submissionId": "77"}
        success = call != state["refuse"]
        errors = [] if success else [{"code": "badrequest", "message": "no", "target": "packages"}]
        self.answer(200, json.dumps({"isSuccess": success, "errors": errors, "responseData": data}).encode())

    do_GET = do_POST = do_PUT = handle_any


def package(base: str, architecture: str, version: str = "4.0.2") -> dict:
    return {"packageId": architecture, "languages": ["en-us"], "architectures": [architecture.upper()],
            "packageUrl": f"{base}/{version}/DAQiFi-{version}-win-{architecture}.msi",
            "isSilentInstall": False, "installerParameters": "/qn", "packageType": "msi", "genericDocUrl": None}


def release(sha: str | None = None) -> dict:
    digest = "sha256:" + (sha or hashlib.sha256(MSI).hexdigest())
    return {"assets": [{"name": f"DAQiFi-4.1.1-win-{a}.msi", "digest": digest} for a in ("x64", "arm64")]}


def submit(commit: bool = True, assets: dict | None = None, version: str = "4.1.1", **changes) -> tuple[dict, str]:
    """Runs one submission against a new fake Store. Gives its state and the error, if any."""
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), FakeStore)
    root = f"http://127.0.0.1:{server.server_port}"
    base = f"{root}/windows"
    server.state = {"calls": [], "downloads": 0, "polls": 0, "put": None, "ongoing": "", "busy_once": False,
                    "refuse": "", "redirect": False, "listing": LISTING, "during_wait": lambda state: None,
                    "approve": lambda b: [package(b, "x64"), package(b, "arm64")],
                    "packages": [package(base, "x64"), package(base, "arm64")], **changes}
    if callable(server.state["packages"]):
        server.state["packages"] = server.state["packages"](base)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    error = ""
    try:
        with mock.patch.object(ms, "DOWNLOADS", base), contextlib.redirect_stdout(io.StringIO()):
            ms.submit(ms.Store(root, root, ms.PRODUCT_ID, ENV), version, assets or release(), commit, reviewed(server.state["approve"](base)),
                      download_minutes=0.1, validation_minutes=0.1, pause=0.01)
    except ms.StoreError as caught:
        error = str(caught)
    finally:
        server.shutdown()
        server.server_close()
    return server.state, error


def reviewed(packages: list[dict]) -> str:
    """The fingerprint of the draft that a person approved, taken from an older version."""
    store = mock.Mock()
    store.call.return_value = LISTING
    return ms.fingerprint(store, packages, "4.0.2")


def writes(state: dict) -> list[str]:
    return [call for call in state["calls"] if not call.startswith("GET")]


ALL_WRITES = ["PUT packages", "POST packages/commit", "POST submit"]

state, error = submit(busy_once=True)
case("a release is submitted, also when the Store is busy", not error and writes(state) == ALL_WRITES, (error, state))
case("it waits until the Store has checked the packages", state["polls"] == 2, state["polls"])
sent = (state["put"] or {}).get("packages", [])
case("the new packages have the new URLs and keep the rest",
     [p["packageUrl"].rsplit("/", 2)[1:] for p in sent] == [["4.1.1", "DAQiFi-4.1.1-win-x64.msi"],
                                                            ["4.1.1", "DAQiFi-4.1.1-win-arm64.msi"]]
     and all(p["installerParameters"] == "/qn" and "packageId" not in p for p in sent), sent)

state, error = submit(commit=False)
case("a dry run changes nothing", not error and not writes(state) and not state["downloads"], (error, state["calls"]))

for name, arguments, words in [
    ("a submission in review", {"ongoing": "5"}, "still in review"),
    ("a file that is not the one of the release", {"assets": release("0" * 64)}, "SHA-256"),
    ("a release with no MSI", {"assets": {"assets": []}}, "no file"),
    ("a URL that redirects", {"redirect": True}, "redirects"),
    ("a version older than the one in the Store", {"version": "4.0.1"}, "newer than"),
    ("a listing that nobody reviewed", {"listing": {"listings": []}}, "fingerprint"),
    ("an installer parameter that nobody reviewed",
     {"packages": lambda b: [{**package(b, "x64"), "installerParameters": "/qn ALLUSERS=1"}, package(b, "arm64")]},
     "fingerprint"),
    ("a setting that names the new version",
     {"packages": lambda b: [{**package(b, "x64"), "installerParameters": "/qn V=4.1.1"}, package(b, "arm64")],
      "approve": lambda b: [{**package(b, "x64"), "installerParameters": "/qn V=4.0.2"}, package(b, "arm64")]},
     "fingerprint"),
    ("a missing architecture", {"packages": lambda b: [package(b, "x64")]}, "expected"),
    ("a package URL of another form",
     {"packages": lambda b: [{**package(b, "x64"), "packageUrl": f"{b}/setup.exe"}]}, "does not know"),
]:
    state, error = submit(**arguments)
    case(f"{name} stops it before any change", words in error and not writes(state), (error, writes(state)))


def old_package(state: dict) -> None:
    state["packages"][0]["packageUrl"] = state["packages"][0]["packageUrl"].replace("4.1.1", "4.0.2")


def no_silent_install(state: dict) -> None:
    state["packages"][0]["installerParameters"] = "/other"


def new_text(state: dict) -> None:
    state["listing"] = {"listings": [{"language": "en-us", "description": "not finished"}]}


for name, change in [("a package URL", old_package), ("an installer parameter", no_silent_install),
                     ("the listing", new_text)]:
    state, error = submit(during_wait=change)
    case(f"{name} that changes during the wait is not submitted",
         "Nothing was submitted" in error and "POST submit" not in state["calls"], (error, state["calls"]))

state, error = submit(refuse="PUT packages")
case("packages that the Store refuses are not submitted",
     "badrequest" in error and writes(state) == ["PUT packages"], (error, writes(state)))


# ---- Google Play ----

class HttpError(Exception):
    pass


stubs = {name: types.ModuleType(name) for name in
         ("google", "google.oauth2", "googleapiclient", "googleapiclient.discovery", "googleapiclient.errors")}
stubs["google.oauth2"].service_account = None
stubs["googleapiclient.discovery"].build = None
stubs["googleapiclient.errors"].HttpError = HttpError
with mock.patch.dict(sys.modules, stubs):
    play = load("play_publish", "tools/play/publish.py")


def run_play(notes: str, *arguments: str) -> tuple[mock.MagicMock, object]:
    service = mock.MagicMock()
    with tempfile.TemporaryDirectory() as folder:
        aab, text = pathlib.Path(folder, "a.aab"), pathlib.Path(folder, "notes.txt")
        aab.write_bytes(b"bundle")
        text.write_text(notes, encoding="utf-8")
        argv = ["publish.py", "--key", "k", "--aab", str(aab), "--track", "production",
                "--notes-file", str(text), *arguments]
        code: object = 0
        with mock.patch.object(sys, "argv", argv), mock.patch.object(play, "connect", return_value=service), \
                contextlib.redirect_stdout(io.StringIO()):
            try:
                play.main()
            except SystemExit as stop:
                code = stop.code
    return service.edits.return_value, code


edits, code = run_play("Faster start.\n", "--commit")
body = edits.tracks.return_value.update.call_args.kwargs["body"]
case("the Play upload commits, and does not cancel a review",
     code == 0 and edits.commit.call_args.kwargs["changesInReviewBehavior"] == "ERROR_IF_IN_REVIEW", code)
case("the notes of the file go with it", body["releases"][0]["releaseNotes"][0]["text"] == "Faster start.", body)

edits, code = run_play("Faster start.")
case("a Play dry run validates and discards",
     code == 0 and edits.validate.called and edits.delete.called and not edits.commit.called, code)

edits, code = run_play("x" * 501, "--commit")
case("notes that are too long stop it before the upload", "501" in str(code) and not edits.insert.called, code)

for path in (REPO / "store" / "whats-new").glob("*.txt"):
    length = len(path.read_text(encoding="utf-8").strip())
    case(f"{path.name} fits in Play", 0 < length <= play.MAX_NOTES, length)

sys.exit(1 if failures else 0)
