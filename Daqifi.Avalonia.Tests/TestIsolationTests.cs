using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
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
    public void This_process_uses_a_data_directory_of_its_own()
    {
        Assert.Equal(
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", $"process-{Environment.ProcessId}"),
            TestDataDirectory.ProcessDirectory);

        // A harness can supply its own DAQIFI_DATA_DIR; the default is this process's directory.
        var dataDirectory = Environment.GetEnvironmentVariable("DAQIFI_DATA_DIR")!;
        if (dataDirectory.StartsWith(TestDataDirectory.Root, StringComparison.Ordinal))
        {
            Assert.Equal(TestDataDirectory.ProcessDirectory, dataDirectory);
        }
    }

    [Fact]
    public void Only_the_directories_of_ended_processes_are_deleted()
    {
        const int ended = 101;
        const int running = 102;
        var endedDirectory = MakeDirectory($"process-{ended}");
        var runningDirectory = MakeDirectory($"process-{running}");
        var ownDirectory = MakeDirectory($"process-{Environment.ProcessId}");
        var otherDirectory = MakeDirectory("process-not-a-number");
        var testDirectory = MakeDirectory("mobile-rate-0123");

        TestDataDirectory.DeleteDirectoriesOfEndedProcesses(_root, processId => processId != ended);

        Assert.False(Directory.Exists(endedDirectory));
        Assert.True(Directory.Exists(runningDirectory));
        Assert.True(Directory.Exists(ownDirectory));
        Assert.True(Directory.Exists(otherDirectory));
        Assert.True(Directory.Exists(testDirectory));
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
