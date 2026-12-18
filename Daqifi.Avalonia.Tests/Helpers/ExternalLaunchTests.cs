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

    private static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsUnder(string path, string folder) =>
        (Normal(path) + Path.DirectorySeparatorChar).StartsWith(Normal(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
