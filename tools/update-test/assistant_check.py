#!/usr/bin/env python3
"""Checks the AI assistant access of an installed DAQiFi app, without an AI assistant. Needs only Python 3.9 or later.

  python assistant_check.py check     step A7: start the program, list the tools, read one value
  python assistant_check.py update    step A8: stay connected, and install the update in the app meanwhile

It starts the installed program with --assistant, as Claude Desktop does, and speaks MCP with it. The DAQiFi app must run,
with Settings > AI ASSISTANT turned on, and a board or the demo board connected. It switches no output, changes no recording, and never starts an update itself.

The end is PASS (exit code 0), FAIL (1), or NOT RUN (2) when something has to be set up first.
"""
import argparse, json, os, pathlib, queue, subprocess, sys, threading, time

NAME = "Daqifi.Avalonia.Desktop"
MUST_HAVE = {"get_app_status", "list_channels", "read_channel_values", "run_test", "set_digital_output", "list_recordings"}


def say(text):
    print(f"{time.strftime('%H:%M:%S')}  {text}", flush=True)


def installed_program():
    if sys.platform == "win32":
        folders = [os.environ.get(v) for v in ("LOCALAPPDATA", "ProgramW6432", "ProgramFiles")]
        places = [pathlib.Path(f) / "Daqifi.App" / "current" / (NAME + ".exe") for f in folders if f]
    elif sys.platform == "darwin":
        places = [p / "DAQiFi.app/Contents/MacOS" / NAME for p in (pathlib.Path("/Applications"), pathlib.Path.home() / "Applications")]
    else:
        places = []
    return next((str(p) for p in places if p.exists()), None)


class Gone(Exception):
    """The program ended, or gave no answer."""


class Assistant:
    """The installed program, started as an AI assistant starts it."""

    def __init__(self, program):
        self.lines, self.errors, self.last = queue.Queue(), [], 0
        flags = {"creationflags": subprocess.CREATE_NO_WINDOW} if sys.platform == "win32" else {}
        # Not in the folder of the app: a program that works there can hold up the update on Windows.
        self.process = subprocess.Popen([program, "--assistant"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=subprocess.PIPE, cwd=pathlib.Path.home(), **flags)
        threading.Thread(target=self._read, daemon=True).start()
        threading.Thread(target=self._read_errors, daemon=True).start()
        try:
            hello = self.ask("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                            "clientInfo": {"name": "assistant-check", "title": "Assistant check", "version": "1"}}, 30)
            self.version = hello["serverInfo"]["version"]
            self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        except BaseException:
            self.close()
            raise

    def _read(self):
        for line in self.process.stdout:
            self.lines.put(line)
        self.lines.put(None)

    def _read_errors(self):
        for line in self.process.stderr:
            self.errors.append(line.decode("utf-8", "replace").strip())

    def _send(self, message):
        try:
            self.process.stdin.write(json.dumps(message).encode() + b"\n")
            self.process.stdin.flush()
        except (OSError, ValueError) as error:
            raise Gone("The program does not run any more.") from error

    def ask(self, method, params=None, seconds=40):
        self.last += 1
        self._send({"jsonrpc": "2.0", "id": self.last, "method": method, "params": params or {}})
        end = time.monotonic() + seconds
        while True:
            try:
                line = self.lines.get(timeout=max(0.01, end - time.monotonic()))
            except queue.Empty:
                raise Gone(f"No answer to {method} in {seconds} s.") from None
            if line is None:
                self.lines.put(None)
                time.sleep(0.2)
                raise Gone("The program ended. " + " ".join(self.errors[-3:]))
            message = json.loads(line)  # anything else on this output is a fault
            if message.get("id") == self.last and "method" not in message:
                if "error" in message:
                    raise Gone(f"{method}: {message['error']}")
                return message["result"]

    def call(self, tool, **arguments):
        """The answer of a tool, and None or the text of its error."""
        result = self.ask("tools/call", {"name": tool, "arguments": arguments})
        text = result["content"][0]["text"] if result.get("content") else ""
        return (None, text) if result.get("isError") else (result.get("structuredContent") or json.loads(text), None)

    def runs(self):
        return self.process.poll() is None

    def close(self):
        """As an assistant does it: the end of the input ends the program."""
        try:
            self.process.stdin.close()
            self.process.wait(10)
        except (OSError, subprocess.TimeoutExpired):
            self.process.kill()


class NotRun(Exception):
    pass


def read_value(assistant):
    """One live value. Starts the live view when nothing runs, and stops it again."""
    def newest():
        answer, error = assistant.call("read_channel_values")
        values = [v for v in (answer or {}).get("values", []) if v.get("value") is not None]
        return (values[0] if values else None), error or (answer or {}).get("hint")

    value, why = newest()
    started = False
    if value is None:
        answer, error = assistant.call("start_live_view")
        if error:
            raise NotRun(f"No live value: {error}")
        started = answer.get("state") in ("done", "running")
        for _ in range(20):
            value, why = newest()
            if value is not None:
                break
            time.sleep(0.5)
    if started:
        assistant.call("stop_live_view")
    if value is None:
        raise NotRun(f"No live value. Connect a board (or the demo board), and turn an input on. The app says: {why}")
    say(f"Value: {value['channel']} = {value['value']} {value.get('unit') or ''}".rstrip())


def status(assistant):
    answer, error = assistant.call("get_app_status")
    if error:
        raise NotRun(error)
    return answer


def look(assistant, value=True):
    """Tools, state and one value."""
    say(f"The program has version {assistant.version}.")
    tools = {t["name"] for t in assistant.ask("tools/list")["tools"]}
    say(f"Tools ({len(tools)}): {', '.join(sorted(tools))}")
    if MUST_HAVE - tools:
        raise Gone(f"These tools are missing: {', '.join(sorted(MUST_HAVE - tools))}")
    now = status(assistant)
    boards = [b.get("name") or b.get("id") or "?" for b in now.get("boards", [])]
    say(f"The app has version {now.get('appVersion')} and is {now.get('state')}. Boards: {len(boards)}")
    if value:
        read_value(assistant)
    return now.get("appVersion")


def check(program):
    assistant = Assistant(program)
    try:
        look(assistant)
    finally:
        assistant.close()
    if assistant.process.returncode != 0:
        raise Gone(f"The program ended with code {assistant.process.returncode}.")


def update(program, minutes, value=True):
    assistant = Assistant(program)
    try:
        before = look(assistant, value)
        say(f"Connected. NOW install the update in the app. This waits up to {minutes} minutes.")
        end, state, retry, starts = time.monotonic() + minutes * 60, "", 0, 0
        while time.monotonic() < end:
            time.sleep(2)
            if assistant is None:
                # Claude Desktop starts the program again only when the person restarts it, so not at once.
                if time.monotonic() < retry:
                    continue
                starts += 1
                retry = time.monotonic() + 5
                try:
                    assistant = Assistant(program)
                except (Gone, OSError) as error:
                    if str(error) != state:
                        say(f"New start of the program: not yet. {error}")
                    state = str(error)
                    continue
                say(f"The program starts again, with version {assistant.version}.")
            try:
                answer, error = assistant.call("get_app_status")
            except Gone as gone:
                say(f"The program of the assistant is gone: {gone}")
                assistant.close()
                assistant, retry = None, time.monotonic() + 15
                continue
            new = error or answer.get("appVersion")
            if new != state:
                say(f"The app says: {new}")
            state = new
            if error or new == before:
                continue
            say(f"The app was updated from {before} to {new}.")
            if assistant.version != new:
                say(f"The old program ({assistant.version}) still runs and still works. Starting it again.")
                assistant.close()
                assistant = Assistant(program)
            # A new start of the app has no board yet, so there is no value to read.
            if look(assistant, value=False) != new or assistant.version != new:
                raise Gone(f"After a new start the program has version {assistant.version}, and the app {new}.")
            return
        raise Gone(f"No update in {minutes} minutes. The last answer: {state}")
    finally:
        if assistant:
            assistant.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("step", choices=["check", "update"])
    parser.add_argument("--program", help="the installed program, when it is in another place")
    parser.add_argument("--minutes", type=float, default=15, help="how long 'update' waits (15)")
    parser.add_argument("--no-value", action="store_true", help="'update' without a board")
    options = parser.parse_args()
    program = options.program or installed_program()
    if not program or not pathlib.Path(program).exists():
        say("NOT RUN: no installed DAQiFi found. Give its program with --program. Settings > AI ASSISTANT shows the path.")
        return 2
    say(f"Program: {program}")
    try:
        check(program) if options.step == "check" else update(program, options.minutes, not options.no_value)
    except NotRun as error:
        say(f"NOT RUN: {error}")
        return 2
    except (Gone, OSError, ValueError, KeyError) as error:
        say(f"FAIL: {type(error).__name__}: {error}")
        return 1
    say("PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
