using System.Diagnostics;
using Daqifi.Desktop.Helpers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Helpers;

/// <summary>
/// A program that DAQiFi starts must not get the install folder as its working directory (#1165).
/// On Windows the browser that Help opened kept <c>%LOCALAPPDATA%\Daqifi.App\current</c> open, and
/// "Restart to update" then failed until the user closed the browser.
/// </summary>
public class ExternalLaunchTests
{
    private static readonly string InstallRoot = Path.Combine(Path.GetTempPath(), "daqifi-1165", "Daqifi.App");

    /// <summary>
    /// The child process itself reports where it runs, so this proves what the child gets, not
    /// only what the start info says. The caller asks for the folder this test runs from, as the
    /// install folder would be, and the launch puts the child somewhere else.
    /// </summary>
    [Fact]
    public void A_started_program_runs_in_the_neutral_directory_not_in_the_app_folder()
    {
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c cd")
            : new ProcessStartInfo("/bin/sh", "-c pwd");
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.WorkingDirectory = AppContext.BaseDirectory;

        using var child = ExternalLaunch.Start(startInfo);

        Assert.NotNull(child);
        var workingDirectory = child.StandardOutput.ReadToEnd().Trim();
        Assert.True(child.WaitForExit(30_000));
        Assert.Equal(Normal(ExternalLaunch.NeutralDirectory), Normal(workingDirectory));
        Assert.False(IsUnder(workingDirectory, AppContext.BaseDirectory));
    }

    [Fact]
    public void The_neutral_directory_exists_and_is_outside_the_app_folder()
    {
        Assert.True(Directory.Exists(ExternalLaunch.NeutralDirectory));
        Assert.False(IsUnder(ExternalLaunch.NeutralDirectory, AppContext.BaseDirectory));
    }

    /// <summary>The Start menu shortcut starts DAQiFi in <c>{root}\current</c>; the app must leave it.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("current")]
    [InlineData("current/runtimes")]
    [InlineData("packages")]
    public void A_working_directory_in_the_install_folder_moves_to_the_neutral_directory(string below)
    {
        var current = Path.Combine(InstallRoot, below.Replace('/', Path.DirectorySeparatorChar));

        Assert.Equal(ExternalLaunch.NeutralDirectory, ExternalLaunch.WorkingDirectoryOutside(current, InstallRoot));
    }

    [Fact]
    public void The_install_folder_matches_with_a_trailing_separator_and_in_any_case()
    {
        var current = Path.Combine(InstallRoot.ToUpperInvariant(), "current");

        Assert.NotNull(ExternalLaunch.WorkingDirectoryOutside(current, InstallRoot + Path.DirectorySeparatorChar));
    }

    /// <summary>
    /// A working directory outside the install folder stays, so a developer's run and a relative
    /// <c>DAQIFI_DATA_DIR</c> behave as before. A folder whose name only starts with the install
    /// folder's name is outside it.
    /// </summary>
    [Fact]
    public void A_working_directory_outside_the_install_folder_stays()
    {
        Assert.Null(ExternalLaunch.WorkingDirectoryOutside(InstallRoot + "2", InstallRoot));
        Assert.Null(ExternalLaunch.WorkingDirectoryOutside(Path.GetDirectoryName(InstallRoot)!, InstallRoot));
        Assert.Null(ExternalLaunch.WorkingDirectoryOutside(ExternalLaunch.NeutralDirectory, InstallRoot));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void An_unknown_install_folder_changes_nothing(string? installRoot)
    {
        Assert.Null(ExternalLaunch.WorkingDirectoryOutside(InstallRoot, installRoot));
    }

    /// <summary>
    /// A relative <c>DAQIFI_DATA_DIR</c> and <c>DAQIFI_TEST_EXPORT_PATH</c> keep the meaning they
    /// had in the folder the app started in, after the app leaves that folder (Codex on PR #1167).
    /// In a new process, because <c>AppDataPaths</c> reads them once per process. On Linux and
    /// macOS the child's profile folder is a temporary one, so a wrong result cannot write to the
    /// real profile, and a folder made there is seen.
    /// </summary>
    [Fact]
    public void A_relative_data_override_resolves_against_the_folder_the_app_started_in()
    {
        using var install = new ScratchInstall();
        var store = install.Name("qa-store");
        var exports = install.Name("qa-exports");

        var lines = ChildProcess.Run(ChildProcess.LeaveInstallFolder, install.Current, install.Variables(store, exports));

        Assert.Equal(5, lines.Length);
        var (started, after, dataDirectory, fault, exportPath) = (lines[0], lines[1], lines[2], lines[3], lines[4]);
        Assert.False(IsUnder(after, Path.GetDirectoryName(started)!), $"The child stayed in the install folder: {after}");
        Assert.Equal(Path.Combine(started, store), dataDirectory);
        Assert.Equal("no fault", fault);
        Assert.True(Directory.Exists(Path.Combine(install.Current, store)));
        Assert.Equal(Path.Combine(started, exports), exportPath);
        install.AssertProfileUntouched(store);
    }

    /// <summary>
    /// An override that names a file in the start folder stays unusable. Resolved in the profile
    /// folder instead, it would make a new folder there and seem to work.
    /// </summary>
    [Fact]
    public void A_relative_data_override_that_names_a_file_still_fails()
    {
        using var install = new ScratchInstall();
        var blocker = install.Name("blocker");
        File.WriteAllText(Path.Combine(install.Current, blocker), "a file, not a folder");

        var lines = ChildProcess.Run(ChildProcess.LeaveInstallFolder, install.Current, install.Variables(blocker, null));

        Assert.Equal("fault", lines[3]);
        install.AssertProfileUntouched(blocker);
    }

    /// <summary>
    /// <c>open</c> and <c>xdg-open</c> start without an error when there is no browser, and end with an
    /// error code (#1417). One that is still open after the wait shows the browser.
    /// </summary>
    [Theory]
    [InlineData("exit 0", 30_000, true)]
    [InlineData("exit 3", 30_000, false)]
    [InlineData("sleep 5", 100, true)]
    public async Task A_program_that_ends_with_an_error_code_did_not_open_the_link(string script, int waitMs, bool opened)
    {
        if (OperatingSystem.IsWindows()) { return; } // The app does not wait on Windows.

        using var process = ExternalLaunch.Start(new ProcessStartInfo("/bin/sh", ["-c", script]) { UseShellExecute = false });

        Assert.Equal(opened, await ExternalLaunch.EndedWellAsync(process!, TimeSpan.FromMilliseconds(waitMs)));
    }

    /// <summary>
    /// Every program that the app starts goes through <see cref="ExternalLaunch"/>, so a new link or
    /// file-manager call cannot bring #1165 back. The one exception is the serial-port check, which
    /// runs <c>lsof</c> on macOS and Linux only and waits for it to exit.
    /// </summary>
    [Fact]
    public void The_app_starts_programs_only_through_ExternalLaunch()
    {
        var allowed = new[] { "ExternalLaunch.cs", "SerialPortHolderCheck.cs" };
        var root = BindingFacts.RepoRoot();
        var starts = new[] { "Daqifi.Avalonia", "Daqifi.Avalonia.Desktop" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(root, project), "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => BindingFacts.CodeOnly(File.ReadAllText(path)).Contains("Process.Start(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Contains("ExternalLaunch.cs", starts);
        Assert.All(starts, file => Assert.Contains(file, allowed));
    }

    /// <summary>
    /// <c>{root}\current</c> in a new temporary folder, and on Linux and macOS a temporary profile
    /// folder for the child. Windows reads the profile folder from the system, not from a variable,
    /// so there the names are unique and anything made under the real profile is removed.
    /// </summary>
    private sealed class ScratchInstall : IDisposable
    {
        private readonly string _scratch = Path.Combine(Path.GetTempPath(), "daqifi-1165-" + Guid.NewGuid().ToString("N"));
        private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

        public ScratchInstall()
        {
            Directory.CreateDirectory(Current);
            Directory.CreateDirectory(Profile);
        }

        public string Current => Path.Combine(_scratch, "Daqifi.App", "current");

        private string Profile => OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.Combine(_scratch, "home");

        public string Name(string stem) => $"{stem}-{_suffix}";

        public IReadOnlyDictionary<string, string?> Variables(string dataDirectory, string? exportPath)
        {
            var environment = new Dictionary<string, string?>
            {
                ["DAQIFI_DATA_DIR"] = dataDirectory,
                ["DAQIFI_TEST_EXPORT_PATH"] = exportPath,
            };
            if (!OperatingSystem.IsWindows()) { environment["HOME"] = Profile; }
            return environment;
        }

        public void AssertProfileUntouched(string name) =>
            Assert.False(Path.Exists(Path.Combine(Profile, name)), $"The override was resolved in the profile folder: {name}");

        public void Dispose()
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    foreach (var stem in new[] { "qa-store", "qa-exports", "blocker" })
                    {
                        var made = Path.Combine(Profile, Name(stem));
                        if (Directory.Exists(made)) { Directory.Delete(made, recursive: true); }
                    }
                }

                Directory.Delete(_scratch, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: a temporary folder.
            }
        }
    }

    private static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsUnder(string path, string folder) =>
        (Normal(path) + Path.DirectorySeparatorChar).StartsWith(Normal(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
