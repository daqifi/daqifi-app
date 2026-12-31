#!/usr/bin/env python3
"""Self-test of mac_jobs_needed.py. A job that is skipped by mistake reports as passed, so each
rule that skips has a case here, and so does what must never skip."""

import os
import pathlib
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import mac_jobs_needed as script  # noqa: E402

NAMES = {"AppLogger", "IFileSharer"}


class Rules(unittest.TestCase):
    def expect(self, macos: bool, ios: bool, *paths: str) -> None:
        self.assertEqual((macos, ios), script.decide(list(paths), NAMES), paths)

    def test_no_mac_job_sees_documents_tests_or_the_android_head(self):
        for path in ("README.md", "docs/RUNBOOK-release.md", "docs/a.png", "model/app.em",
                     "store/play/en-US/title.txt", "Daqifi.Avalonia/Daqifi.Desktop/notes.md",
                     "Daqifi.Avalonia.Tests/Views/ATests.cs", "Daqifi.Avalonia.Android/MainActivity.cs",
                     "Daqifi.Avalonia.Android/packages.lock.json", ".github/workflows/release.yml",
                     ".github/scripts/check_docs_map.py", "tools/system-test/HeadlessBench/Program.cs"):
            self.expect(False, False, path)

    def test_a_screen_or_view_model_runs_macos_only(self):
        self.expect(True, False, "Daqifi.Avalonia/Views/Mobile/MobileMainView.axaml",
                    "Daqifi.Avalonia/Views/Mobile/MobileMainView.axaml.cs")
        self.expect(True, False, "Daqifi.Avalonia.Desktop/Program.cs")
        self.expect(True, False, "tools/parity-audit/baselines/macos-arm64.sha256")

    def test_what_the_ios_head_uses_runs_ios(self):
        self.expect(True, True, "Daqifi.Avalonia/Daqifi.Desktop.Common/Loggers/AppLogger.cs")
        self.expect(True, True, "Daqifi.Avalonia/Services/NewThing.cs")
        self.expect(True, True, "Daqifi.Avalonia/App.axaml.cs")
        self.expect(False, True, "Daqifi.Avalonia.iOS/AppDelegate.cs")

    def test_projects_packages_and_the_build_itself_run_both(self):
        for path in ("Daqifi.Avalonia/Daqifi.Avalonia.csproj", "Daqifi.Avalonia/packages.lock.json",
                     "Directory.Build.props", "global.json", ".github/workflows/build.yml",
                     ".github/scripts/mac_jobs_needed.py", ".github/scripts/select_xcode.py",
                     "third_party/oxyplot-avalonia/A.cs", "Daqifi.Avalonia/Assets/logo.png"):
            self.expect(True, True, path)

    def test_a_folder_without_a_rule_runs_both(self):
        self.expect(True, True, "a-new-folder/file.cs")
        self.expect(True, True, "tools/new-tool/run.sh")

    def test_one_file_that_counts_is_enough(self):
        self.expect(True, True, "README.md", "global.json")

    def test_no_answer_runs_both(self):
        self.expect(True, True)
        self.assertEqual((True, True), script.decide(["README.md"], set()))

    def test_every_rule_names_something_that_exists(self):
        root = pathlib.Path(__file__).resolve().parents[2]
        for path in (*script.UNSEEN, *script.MAC_SCRIPTS, script.IOS_HEAD, script.LIBRARY + "Services/"):
            self.assertTrue((root / path).exists(), f"{path} is gone: correct the rule")


class InARepository(unittest.TestCase):
    def run_in(self, change: str | None, text: str = "x") -> str:
        with tempfile.TemporaryDirectory() as name:
            def git(*arguments):
                subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.com",
                                "-c", "commit.gpgsign=false", *arguments],
                               cwd=name, check=True, capture_output=True)
            head = pathlib.Path(name, "Daqifi.Avalonia.iOS")
            head.mkdir()
            (head / "AppDelegate.cs").write_text("class AppDelegate { IFileSharer s; }")
            git("init", "-q")
            git("add", ".")
            git("commit", "-qm", "one")
            if change:
                file = pathlib.Path(name, change)
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_text(text)
                git("add", ".")
                git("commit", "-qm", "two")
            output = pathlib.Path(name, "output")
            done = subprocess.run([sys.executable, script.__file__], cwd=name, capture_output=True,
                                  env={**os.environ, "GITHUB_OUTPUT": str(output)}, check=False)
            self.assertEqual(0, done.returncode)
            return output.read_text()

    def test_the_last_commit_is_compared_with_its_parent(self):
        self.assertEqual("macos=true\nios=false\n", self.run_in("Daqifi.Avalonia/Views/Ä view.cs"))
        self.assertEqual("macos=true\nios=true\n", self.run_in("Daqifi.Avalonia/IFileSharer.cs"))
        self.assertEqual("macos=false\nios=false\n", self.run_in("docs/a.md"))

    def test_a_library_file_that_calls_into_the_system_runs_ios(self):
        self.assertEqual("macos=true\nios=true\n",
                         self.run_in("Daqifi.Avalonia/Clock.cs", '[DllImport("libSystem.dylib")]'))

    def test_a_commit_without_a_parent_runs_both(self):
        self.assertEqual("macos=true\nios=true\n", self.run_in(None))


if __name__ == "__main__":
    unittest.main()
