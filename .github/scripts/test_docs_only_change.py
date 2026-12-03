#!/usr/bin/env python3
"""Self-test for docs_only_change.py.

The script's value is entirely in its REFUSALS. A "docs only" verdict skips the four
heavy build.yml jobs, and a skipped required check passes, so every way a change can be
more than documentation has to give a full build: a source file next to the markdown, a
markdown file inside a project directory, a rename from code to markdown, an empty diff,
a missing or unknown base. A passing CI run would never show any of these as broken, so
each one is a case here, built in a real throwaway git repository.

A second group gives the base an MSBuild file that names markdown outside its project,
explicitly, by a glob, through a task attribute, or in a form that cannot be resolved,
and checks that a change to what it names builds.

The last cases check the premise against THIS repository: that docs/ is still outside
every project directory and named by no MSBuild file, so the shortcut can fire at all.

Run directly (`python3 test_docs_only_change.py`); no test framework needed.
Exits 0 if every case behaves, 1 otherwise.
"""

from __future__ import annotations

import contextlib
import io
import os
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import docs_only_change as doc  # noqa: E402

failures: list[str] = []


def check(name: str, cond: bool, detail: str = "") -> None:
    if cond:
        print(f"ok   {name}")
    else:
        print(f"FAIL {name} {detail}")
        failures.append(name)


class Repo:
    """A throwaway git repo with a base commit shaped like this one."""

    BASE_FILES = {
        "README.md": "readme\n",
        "docs/RUNBOOK.md": "runbook\n",
        "store/listing.md": "listing\n",
        "Daqifi.Avalonia/Daqifi.Avalonia.csproj": "<Project />\n",
        "Daqifi.Avalonia/App.cs": "class App {}\n",
        "Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj": "<Project />\n",
        "Daqifi.Avalonia.Tests/Fixtures/sample.md": "fixture\n",
        "third_party/lib/VENDORED.md": "vendored\n",
        "third_party/lib/Lib/Lib.csproj": "<Project />\n",
    }

    def __init__(self, extra: dict[str, str] | None = None) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.path = self.tmp.name
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.email", "test@example.invalid")
        self.git("config", "user.name", "test")
        self.git("config", "commit.gpgsign", "false")
        for rel, text in {**self.BASE_FILES, **(extra or {})}.items():
            self.write(rel, text)
        self.base = self.commit("base")

    def git(self, *args: str) -> str:
        return subprocess.run(["git", "-C", self.path, *args], check=True,
                              capture_output=True, text=True).stdout

    def write(self, rel: str, text: str) -> None:
        full = os.path.join(self.path, rel)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8") as f:
            f.write(text)

    def commit(self, msg: str) -> str:
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", msg)
        return self.git("rev-parse", "HEAD").strip()

    def decide(self, head: str | None = None, base: str | None = None):
        def git(args: list[str]) -> str:
            return self.git(*args)
        return doc.decide(self.base if base is None else base,
                          head or self.git("rev-parse", "HEAD").strip(), git)

    def close(self) -> None:
        self.tmp.cleanup()


def case(name: str, expect: bool, change, extra: dict[str, str] | None = None,
         **kw) -> None:
    repo = Repo(extra)
    try:
        change(repo)
        repo.commit(name)
        got, reason = repo.decide(**kw)
        check(name, got is expect, f"expected {expect}, got {got}: {reason}")
    finally:
        repo.close()


def main() -> int:
    # The one shape that may skip.
    case("markdown outside every project is docs-only", True,
         lambda r: (r.write("docs/RUNBOOK.md", "edited\n"),
                    r.write("README.md", "edited\n"),
                    r.write("docs/new/GUIDE.md", "new\n")))
    case("deleting a markdown file outside projects is docs-only", True,
         lambda r: r.git("rm", "-q", "store/listing.md"))

    # Everything else must build.
    case("markdown plus a source file builds", False,
         lambda r: (r.write("docs/RUNBOOK.md", "edited\n"),
                    r.write("Daqifi.Avalonia/App.cs", "class App { }\n")))
    case("markdown plus a workflow file builds", False,
         lambda r: (r.write("docs/RUNBOOK.md", "edited\n"),
                    r.write(".github/workflows/build.yml", "on: push\n")))
    case("a test fixture .md inside a project builds", False,
         lambda r: r.write("Daqifi.Avalonia.Tests/Fixtures/sample.md", "edited\n"))
    case("a .md at the top of a project directory builds", False,
         lambda r: r.write("Daqifi.Avalonia/NOTES.md", "new\n"))
    case("a .md in a nested project directory builds", False,
         lambda r: r.write("third_party/lib/Lib/README.md", "new\n"))
    case("a .md next to (not inside) a nested project is docs-only", True,
         lambda r: r.write("third_party/lib/VENDORED.md", "edited\n"))
    case("renaming source to markdown builds (both sides count)", False,
         lambda r: r.git("mv", "Daqifi.Avalonia/App.cs", "docs/App.md"))
    case("a .md beside a newly added project file builds", False,
         lambda r: (r.write("tools/new/New.csproj", "<Project />\n"),
                    r.write("tools/new/README.md", "new\n")))
    case("a project file at the repo root makes every .md a build input", False,
         lambda r: (r.write("Root.proj", "<Project />\n"),
                    r.write("docs/RUNBOOK.md", "edited\n")))
    case("an uppercase .MD is not treated as docs", False,
         lambda r: r.write("docs/OTHER.MD", "new\n"))
    case("a .markdown file is not treated as docs", False,
         lambda r: r.write("docs/other.markdown", "new\n"))
    case("a file merely ending in md is not docs", False,
         lambda r: r.write("docs/cmd", "new\n"))
    case("an empty diff builds", False, lambda r: None)
    case("an empty base builds", False,
         lambda r: r.write("docs/RUNBOOK.md", "edited\n"), base="")
    case("an unknown base builds", False,
         lambda r: r.write("docs/RUNBOOK.md", "edited\n"), base="f" * 40)

    # MSBuild files that name markdown outside their own project.
    def proj(body: str) -> dict[str, str]:
        return {"Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj":
                f"<Project><ItemGroup>{body}</ItemGroup></Project>\n"}
    edit_runbook = lambda r: r.write("docs/RUNBOOK.md", "edited\n")  # noqa: E731
    edit_readme = lambda r: r.write("README.md", "edited\n")  # noqa: E731
    glob = proj('<None Include="../docs/**/*" CopyToOutputDirectory="PreserveNewest" />')
    case("a project glob over ../docs builds a docs edit", False, edit_runbook, glob)
    case("a project glob over ../docs leaves other docs skippable", True, edit_readme, glob)
    case("a backslash glob ending in * builds", False, edit_runbook,
         proj(r'<None Include="..\docs\*" />'))
    case("a glob for non-markdown files leaves docs skippable", True, edit_runbook,
         proj('<None Include="../docs/**/*.png" />'))
    case("an explicit ../docs/RUNBOOK.md item builds", False, edit_runbook,
         proj('<None Include="../docs/RUNBOOK.md" />'))
    case("a $(MSBuildThisFileDirectory) glob builds", False, edit_runbook,
         proj('<Content Include="$(MSBuildThisFileDirectory)../docs/*.md" />'))
    case("a ;-list entry naming markdown builds", False, edit_runbook,
         proj('<None Include="a.txt;../docs/RUNBOOK.md" />'))
    case("a task attribute naming markdown builds", False, edit_runbook,
         {"Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj":
          '<Project><Target Name="T"><ReadLinesFromFile File="../docs/RUNBOOK.md" />'
          '</Target></Project>\n'})
    case("a property naming markdown builds", False, edit_runbook,
         {"Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj":
          '<Project><PropertyGroup><Notes>..\\docs\\RUNBOOK.md</Notes>'
          '</PropertyGroup></Project>\n'})
    case("an unresolvable glob builds any docs edit", False, edit_readme,
         proj('<None Include="$(DocsRoot)/**" />'))
    case("a .props glob with .. builds any docs edit", False, edit_readme,
         {"Directory.Build.props":
          r'<Project><ItemGroup><None Include="..\docs\**" /></ItemGroup></Project>' + "\n"})
    case("a .props glob without .. stays inside each project", True, edit_runbook,
         {"Directory.Build.props":
          '<Project><ItemGroup><None Include="Fixtures/**" /></ItemGroup></Project>\n'})
    case("a $(PublishDir) glob stays inside the project", True, edit_runbook,
         {"Daqifi.Avalonia/Bundle.targets":
          '<Project><ItemGroup><P Include="$(PublishDir)**/*" /></ItemGroup></Project>\n'})
    # Review round 2 on #765: both were measured with `dotnet msbuild -getItem`.
    edit_updates = lambda r: r.write("docs/RUNBOOK-updates.md", "edited\n")  # noqa: E731
    case("a glob with a fixed name prefix builds a file it matches", False, edit_updates,
         proj('<Content Include="../docs/RUNBOOK-*.md" CopyToOutputDirectory="Always" />'))
    case("a glob with a fixed name prefix leaves other docs skippable", True, edit_runbook,
         proj('<Content Include="../docs/RUNBOOK-*.md" />'))
    case("a ? wildcard that can match .md builds", False, edit_runbook,
         proj('<None Include="../docs/RUNBOOK.m?" />'))
    case("a **/name glob builds a nested match", False,
         lambda r: r.write("docs/sub/deep/GUIDE.md", "new\n"),
         proj('<None Include="../docs/**/GUIDE.md" />'))
    case("an include differing only in case builds (Windows and macOS)", False, edit_runbook,
         proj('<None Include="../DOCS/runbook.MD" />'))
    case("a glob differing only in case builds (Windows and macOS)", False, edit_updates,
         proj('<None Include="../DOCS/runbook-*.MD" />'))
    case("$(MSBuildProjectDirectory)/.. is resolved, not assumed inside", False, edit_updates,
         proj('<Content Include="$(MSBuildProjectDirectory)/../docs/RUNBOOK-updates.md" />'))
    case("$(ProjectDir).. is resolved, not assumed inside", False, edit_runbook,
         proj(r'<None Include="$(ProjectDir)..\docs\*.md" />'))
    case("$(MSBuildProjectDirectory) without .. stays inside the project", True, edit_runbook,
         proj('<None Include="$(MSBuildProjectDirectory)/Fixtures/**" />'))
    case("$(MSBuildProjectDirectory)/.. in a .props builds any docs edit", False, edit_readme,
         {"Directory.Build.props": '<Project><ItemGroup><None Include='
          '"$(MSBuildProjectDirectory)/../docs/**" /></ItemGroup></Project>\n'})
    case("$(PublishDir) with .. builds any docs edit", False, edit_readme,
         proj('<None Include="$(PublishDir)../../docs/*" />'))
    case("a project-dir property followed by another property builds", False, edit_readme,
         proj('<None Include="$(MSBuildProjectDirectory)/$(Docs)/*.md" />'))
    case("Exists() on a markdown file in a Condition builds", False, edit_runbook,
         {"Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj":
          "<Project><PropertyGroup Condition=\"Exists('../docs/RUNBOOK.md')\">"
          "<X>1</X></PropertyGroup></Project>\n"})
    case("a regex with * in a Condition is not read as a glob", True, edit_runbook,
         {"Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj":
          "<Project><Target Name=\"T\" Condition=\"$([System.Text.RegularExpressions"
          ".Regex]::IsMatch('$(N)', '^[a-z]*$'))\" /></Project>\n"})
    # Review round 3 on #765: a file name that comes from a property.
    def props_proj(props: str, body: str, xmlns: str = "") -> dict[str, str]:
        return {"Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj":
                f"<Project{xmlns}><PropertyGroup>{props}</PropertyGroup>"
                f"<ItemGroup>{body}</ItemGroup></Project>\n"}
    guide = '<Content Include="../docs/$(GuideName)" CopyToOutputDirectory="PreserveNewest" />'
    case("../docs/$(GuideName) builds the file the property names", False, edit_updates,
         props_proj("<GuideName>RUNBOOK-updates.md</GuideName>", guide))
    case("../docs/$(GuideName) leaves other docs skippable", True, edit_runbook,
         props_proj("<GuideName>RUNBOOK-updates.md</GuideName>", guide))
    case("../docs/$(GuideName) with no definition builds any docs edit", False, edit_readme,
         proj(guide))
    case("../docs/$(GuideName) with two definitions builds any docs edit", False, edit_readme,
         props_proj("<GuideName>A.md</GuideName><GuideName Condition=\"'$(X)'=='1'\">"
                    "B.md</GuideName>", guide))
    case("a property holding the directory is followed", False, edit_runbook,
         props_proj("<DocDir>../docs/</DocDir>", '<None Include="$(DocDir)RUNBOOK.md" />'))
    case("a whole-entry property naming no file extension builds", False, edit_readme,
         proj('<None Include="$(Payload)" />'))
    case("an item reference in an Include builds", False, edit_readme,
         proj('<None Include="@(Docs)" />'))
    case("an old-style namespaced project is expanded too", False, edit_updates,
         props_proj("<GuideName>RUNBOOK-updates.md</GuideName>", guide,
                    ' xmlns="http://schemas.microsoft.com/developer/msbuild/2003"'))
    case("a namespaced project's property still makes other docs skippable", True,
         edit_runbook,
         props_proj("<GuideName>RUNBOOK-updates.md</GuideName>", guide,
                    ' xmlns="http://schemas.microsoft.com/developer/msbuild/2003"'))
    case("a namespaced PackageReference is not a file path", True, edit_readme,
         {"Daqifi.Avalonia.Tests/Daqifi.Avalonia.Tests.csproj":
          '<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003"><ItemGroup>'
          '<PackageReference Include="Foo.$(Suffix)" /></ItemGroup></Project>\n'})
    case("a property holding a ;-list is not substituted", False, edit_updates,
         props_proj("<GuideName>RUNBOOK-updates.md;RUNBOOK.md</GuideName>", guide))
    case("a property defined with $(MSBuildThisFileDirectory) elsewhere is not substituted",
         False, edit_runbook,
         {"Directory.Build.props": "<Project><PropertyGroup><GuideName>"
          "$(MSBuildThisFileDirectory)docs/RUNBOOK.md</GuideName></PropertyGroup></Project>\n"}
         | proj('<Content Include="$(GuideName)" />'))
    case("a PackageReference with a property is not a file path", True, edit_readme,
         proj('<PackageReference Include="Foo.$(Suffix)" Version="1.0.0" />'))
    app_path = ("<AppPath>$([MSBuild]::NormalizePath('$(MSBuildThisFileDirectory)', '..', "
                "'App.axaml'))</AppPath>")
    exists = lambda arg: (  # noqa: E731
        f"<Project><PropertyGroup>{app_path}</PropertyGroup>"
        f"<Target Name=\"T\"><Error Condition=\"!Exists('{arg}')\" Text=\"x\" /></Target>"
        "</Project>\n")
    case("Exists($(P)) where P names a non-markdown file stays skippable", True, edit_readme,
         {"Daqifi.Avalonia.Desktop/Bundle.targets": exists("$(AppPath)"),
          "Daqifi.Avalonia.Desktop/Daqifi.Avalonia.Desktop.csproj": "<Project />\n"})
    case("Exists($(Undefined)) builds any docs edit", False, edit_readme,
         {"Daqifi.Avalonia.Tests/Checks.targets": exists("$(Undefined)")})
    case("Exists(../docs/$(GuideName)) builds the file it names", False, edit_updates,
         props_proj("<GuideName>RUNBOOK-updates.md</GuideName>", "")
         | {"Daqifi.Avalonia.Tests/Checks.targets":
            exists("$(MSBuildThisFileDirectory)../docs/$(GuideName)")})

    for definition, expect in [
            ("Daqifi.Avalonia/App.axaml", True),
            ("$([MSBuild]::NormalizePath('$(X)', '..', 'App.axaml'))", True),
            ("$([MSBuild]::NormalizePath('$(X)', 'GUIDE.md'))", False),
            ("$(Dir)$(Name)", False), ("$(Dir)/App.axaml", True),
            ("docs/*.png", False), ("a.png;b.png", False), ("", False),
            ("$([System.IO.Path]::Combine($(A), $(B)))", False),
            ("$([System.IO.Path]::Combine($(A), 'App.axaml'))", True),
            ("$([MSBuild]::NormalizePath('$(X)', 'App.axaml').Replace('axaml', 'md'))", False),
            ("$([MSBuild]::NormalizePath('$(X)', 'App.axaml').ToLower())", False),
            ("$([System.IO.Path]::GetFileName('x.png'))", False),
            ("$(Name.Replace('a', 'b'))", False),
            ("$([System.String]::Concat('docs/GUIDE', '.md'))", False),
            ("$([MSBuild]::NormalizePath('$(X)', $(Name)))", False),
            ("$([MSBuild]::NormalizePath('$(X)', 'docs/*.png'))", False)]:
        check(f"_names_non_md_file({definition!r}) is {expect}",
              doc._names_non_md_file(definition) is expect)

    case("an MSBuild file that is not XML builds", False, edit_readme,
         {"Directory.Build.targets": "<Project>\n"})
    case("an item outside the repository is ignored", True, edit_runbook,
         proj('<Resource Include="../../../../other-repo/README.md" />'))

    # main(): exits 0 and writes the output even when it cannot decide.
    with tempfile.TemporaryDirectory() as tmp:
        out_file = os.path.join(tmp, "out")
        old_env, old_cwd = os.environ.get("GITHUB_OUTPUT"), os.getcwd()
        os.environ["GITHUB_OUTPUT"] = out_file
        os.chdir(tmp)  # not a git repo, so git fails
        try:
            with contextlib.redirect_stdout(io.StringIO()):
                rc = doc.main(["--base", "HEAD~1"])
        finally:
            os.chdir(old_cwd)
            if old_env is None:
                del os.environ["GITHUB_OUTPUT"]
            else:
                os.environ["GITHUB_OUTPUT"] = old_env
        text = open(out_file, encoding="utf-8").read()
        check("main exits 0 when git fails", rc == 0, f"rc={rc}")
        check("main writes docs_only=false when git fails",
              "docs_only=false\n" in text, repr(text))

    # The premise, checked against this repository.
    root = subprocess.run(["git", "-C", HERE, "rev-parse", "--show-toplevel"],
                          check=True, capture_output=True, text=True).stdout.strip()

    def real_git(args: list[str]) -> str:
        return subprocess.run(["git", "-C", root, *args], check=True,
                              capture_output=True, text=True).stdout

    dirs = doc.project_dirs(real_git, "HEAD")
    inputs = doc.md_inputs(real_git, "HEAD")
    check("every MSBuild entry in this repo that could name markdown resolves",
          not inputs.unknown, f"— until it does, no change can skip: {inputs.unknown}")
    check("the scan finds OxyPlot's pack-only README include",
          inputs.covering("third_party/README.md") is not None, f"files={sorted(inputs.files)}")
    for path in ("docs/RUNBOOK-release.md", "README.md", "store/listing-copy.md"):
        ok, reason = doc.classify([path], dirs, inputs)
        check(f"a change to {path} alone can skip in this repo", ok, reason)

    if failures:
        print(f"\n{len(failures)} case(s) failed")
        return 1
    print("\nall cases passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
