#!/usr/bin/env python3
"""Self-test for tools/play/build-release-aab.sh — the commit that it reports.

The last line of the script names the commit that the bundle was built from. tools/play/README.md
records that commit against the versionCode, and nothing else links a Play build to its code. So
a bundle that holds code of no commit must not get one.

Each case runs the real script in a new git repository, with stub `dotnet`, `keytool` and
`unzip`, so it needs no SDK, no key and no network. The stub `dotnet` writes one signed bundle.

Exit codes match the other guards in this directory:

    0  every case passed
    1  the script misbehaved
    2  the test could not run
"""

from __future__ import annotations

import os
import pathlib
import shutil
import stat
import subprocess
import sys
import tempfile

REPO = pathlib.Path(__file__).resolve().parents[2]
SCRIPT = REPO / "tools" / "play" / "build-release-aab.sh"
SOURCE = pathlib.Path("Daqifi.Avalonia") / "App.cs"
LOCK = pathlib.Path("Daqifi.Avalonia.Android") / "packages.lock.json"
BUNDLE = "Daqifi.Avalonia.Android/bin/Release/net10.0-android/com.daqifi-Signed.aab"

DOTNET = f"""#!/usr/bin/env bash
if [ "$1" = "msbuild" ]; then echo 7; exit 0; fi
mkdir -p "$(dirname "{BUNDLE}")"
sleep 1.1   # the script compares times, and some file systems store whole seconds
echo bundle > "{BUNDLE}"
if [ -n "$STUB_BUILD_CHANGES" ]; then echo changed >> "$STUB_BUILD_CHANGES"; fi
"""


def git(root: pathlib.Path, *args: str) -> str:
    return subprocess.run(
        ["git", "-c", "user.name=test", "-c", "user.email=test@example.invalid", *args],
        cwd=root, check=True, capture_output=True, text=True).stdout.strip()


def write(path: pathlib.Path, text: str, executable: bool = False) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")
    if executable:
        path.chmod(path.stat().st_mode | stat.S_IEXEC)


def run(bash: str, change: str | None = None, build_changes: str = "") -> tuple[int, str, str]:
    """Runs the script in a new repository. Gives its exit code, its output and the commit."""
    with tempfile.TemporaryDirectory() as directory:
        base = pathlib.Path(directory)
        root, tools = base / "repo", base / "tools"
        write(root / SOURCE, "// committed\n")
        write(root / LOCK, "{}\n")
        write(root / ".gitignore", "bin/\n")
        write(root / "tools" / "play" / SCRIPT.name, SCRIPT.read_text(encoding="utf-8"))
        write(tools / "dotnet", DOTNET, executable=True)
        write(tools / "unzip", "#!/usr/bin/env bash\necho certificate\n", executable=True)
        write(tools / "keytool", "#!/usr/bin/env bash\ncat > /dev/null\necho 'Owner: CN=DAQiFi'\n", executable=True)
        write(base / "key.jks", "key")
        write(base / "key.pw", "password")
        git(root, "init", "-q")
        git(root, "add", ".")
        git(root, "commit", "-q", "-m", "first")
        if change:
            write(root / change, "// not committed\n")

        result = subprocess.run(
            [bash, str(root / "tools" / "play" / SCRIPT.name)],
            cwd=root, capture_output=True, text=True, timeout=60,
            env={**os.environ,
                 "PATH": f"{tools}{os.pathsep}{os.environ['PATH']}",
                 "DOTNET": str(tools / "dotnet"),
                 "ANDROID_SDK_ROOT": str(tools),
                 "DAQIFI_KEYSTORE": str(base / "key.jks"),
                 "DAQIFI_KEYSTORE_PWFILE": str(base / "key.pw"),
                 "STUB_BUILD_CHANGES": build_changes})
        return result.returncode, result.stdout + result.stderr, git(root, "rev-parse", "--short", "HEAD")


def main() -> int:
    bash = shutil.which("bash")
    version = subprocess.run([bash or "bash", "-c", "echo ${BASH_VERSINFO[0]}"],
                             capture_output=True, text=True).stdout.strip()
    if bash is None or not version.isdigit() or int(version) < 4:
        print("::error::This test needs bash 4 or later: the script uses mapfile.")
        return 2

    failures: list[str] = []

    code, output, commit = run(bash)
    if code != 0 or f"built from commit:   {commit}" not in output:
        failures.append(f"a clean tree must give the commit, but got exit {code}:\n{output}")

    cases = {
        "a changed source file": {"change": str(SOURCE)},
        "a new source file": {"change": "Daqifi.Avalonia/New.cs"},
        "a new source file of the plot project": {
            "change": "third_party/oxyplot-avalonia/OxyPlot.Avalonia/New.cs"},
        "a new build file for all projects": {"change": "Directory.Build.targets"},
        "a lock file that the build changed": {"build_changes": str(LOCK)},
    }
    for name, arguments in cases.items():
        code, output, _ = run(bash, **arguments)
        if code == 0 or "built from commit:" in output:
            failures.append(f"{name}: the script gave a commit that does not have this code "
                            f"(exit {code}):\n{output}")

    # A note or a folder of another tool beside the code does not go into the bundle.
    code, output, _ = run(bash, change="notes.txt")
    if code != 0:
        failures.append(f"a new file outside the projects must not stop the build:\n{output}")

    for failure in failures:
        print(f"::error::{failure}")
    if failures:
        return 1
    print("build-release-aab.sh: all 7 cases passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
