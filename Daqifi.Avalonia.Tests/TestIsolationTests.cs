using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Issue #900: test runs must not share settings. Each process has its own data directory, and a
/// test that sets a rate gives its shell settings of its own.
/// </summary>
public sealed class TestIsolationTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "isolation-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void This_process_uses_the_data_directory_the_rule_chose()
    {
        Assert.StartsWith(
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", $"process-{Environment.ProcessId}-"),
            TestDataDirectory.ProcessDirectory);
        Assert.Equal(
            TestDataDirectory.ChooseDataDirectory(TestDataDirectory.SuppliedDataDirectory),
            Environment.GetEnvironmentVariable("DAQIFI_DATA_DIR"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void With_no_supplied_directory_the_process_directory_is_used(string? supplied) =>
        Assert.Equal(TestDataDirectory.ProcessDirectory, TestDataDirectory.ChooseDataDirectory(supplied));

    [Fact]
    public void A_supplied_directory_wins_also_under_the_test_root()
    {
        var supplied = Path.Combine(TestDataDirectory.Root, "harness");

        Assert.Equal(supplied, TestDataDirectory.ChooseDataDirectory(supplied));
    }

    /// <summary>
    /// A run that gets the process ID of an earlier run must not load that run's settings: each
    /// run has a new directory, and the directory of a running process ID is not deleted.
    /// </summary>
    [Fact]
    public void Two_runs_with_one_process_id_do_not_share_settings()
    {
        const int processId = 103;
        var earlier = TestDataDirectory.NewProcessDirectory(_root, processId);
        new DaqifiSettings(Path.Combine(earlier, "DAQifiConfiguration.xml")).RememberStreamingFrequency("SN-900", 15492);

        var later = TestDataDirectory.NewProcessDirectory(_root, processId);
        TestDataDirectory.DeleteDirectoriesOfEndedProcesses(_root, id => id == processId);

        Assert.NotEqual(earlier, later);
        Assert.True(Directory.Exists(earlier));
        Assert.Null(new DaqifiSettings(Path.Combine(later, "DAQifiConfiguration.xml")).RememberedStreamingFrequency("SN-900"));
    }

    [Fact]
    public void Only_the_directories_of_ended_processes_are_deleted()
    {
        const int ended = 101;
        const int running = 102;
        var endedDirectory = MakeDirectory(Path.GetFileName(TestDataDirectory.NewProcessDirectory(_root, ended)));
        var runningDirectory = MakeDirectory(Path.GetFileName(TestDataDirectory.NewProcessDirectory(_root, running)));
        var otherDirectory = MakeDirectory("process-not-a-number");
        var harnessDirectory = MakeDirectory($"process-{ended}-fixture");
        var legacyDirectory = MakeDirectory($"process-{ended}");
        var testDirectory = MakeDirectory("mobile-rate-0123");

        TestDataDirectory.DeleteDirectoriesOfEndedProcesses(_root, processId => processId != ended);

        Assert.False(Directory.Exists(endedDirectory));
        Assert.False(Directory.Exists(legacyDirectory));
        Assert.True(Directory.Exists(harnessDirectory));
        Assert.True(Directory.Exists(runningDirectory));
        Assert.True(Directory.Exists(otherDirectory));
        Assert.True(Directory.Exists(testDirectory));
    }

    /// <summary>
    /// A directory the caller supplied in <c>DAQIFI_DATA_DIR</c> keeps its files, also when it is,
    /// or is under, a directory with the name of an ended run. With a supplied directory, nothing
    /// is deleted.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("fixture")]
    public void The_supplied_directory_keeps_its_files(string child)
    {
        const int ended = 104;
        var runShaped = TestDataDirectory.NewProcessDirectory(_root, ended);
        var supplied = Path.Combine(runShaped, child);
        Directory.CreateDirectory(supplied);
        var marker = Path.Combine(supplied, "marker.txt");
        File.WriteAllText(marker, "harness");

        var chosen = TestDataDirectory.Initialize(_root, supplied, _ => false);

        Assert.True(File.Exists(marker));
        Assert.Equal(supplied, chosen);
    }

    [Fact]
    public void With_no_supplied_directory_the_directories_of_ended_runs_are_deleted()
    {
        var ended = MakeDirectory(Path.GetFileName(TestDataDirectory.NewProcessDirectory(_root, 105)));

        TestDataDirectory.Initialize(_root, null, _ => false);

        Assert.False(Directory.Exists(ended));
    }

    [Fact]
    public void A_missing_root_is_not_an_error() =>
        TestDataDirectory.DeleteDirectoriesOfEndedProcesses(_root, _ => false);

    [Fact]
    public void Each_private_settings_object_has_its_own_file()
    {
        var first = TestSettings.Private();
        first.RememberStreamingFrequency("SN-900", 15492);

        Assert.Equal(15492, first.RememberedStreamingFrequency("SN-900"));
        Assert.Null(TestSettings.Private().RememberedStreamingFrequency("SN-900"));
    }

    /// <summary>
    /// A test that sets a rate on a shell (<c>SampleRate</c>, <c>SelectedStreamingFrequency</c>) or
    /// through the drawer (<c>FrequencyHz</c>, <c>FrequencySliderPosition</c>) must give the shell
    /// its own <c>StreamingFrequencyMemory</c> (see <see cref="TestSettings.Private"/>). Otherwise
    /// the rate goes into <c>DaqifiSettings.Instance</c>, and a later connect in another test starts
    /// at it. A file-level search, as the issue asks: cheap, and strict enough for this suite.
    /// </summary>
    [Fact]
    public void Every_test_file_that_sets_a_rate_gives_the_shell_its_own_settings()
    {
        var setsRate = new Regex(@"\b(SampleRate|SelectedStreamingFrequency|FrequencyHz|FrequencySliderPosition)\s*=(?![=>])");
        var offenders = Directory
            .EnumerateFiles(TestProjectDirectory(), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path =>
            {
                var text = File.ReadAllText(path);
                return setsRate.IsMatch(text) && !text.Contains("StreamingFrequencyMemory", StringComparison.Ordinal);
            })
            .Select(Path.GetFileName)
            .ToList();

        Assert.Empty(offenders);
    }

    private string MakeDirectory(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string TestProjectDirectory([CallerFilePath] string path = "") =>
        Path.GetDirectoryName(path)!;
}
