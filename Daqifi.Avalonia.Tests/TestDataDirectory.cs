using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Assembly-wide policy: keep the test run out of the developer's (and CI's) real DAQiFi
/// data directory, and out of the data directory of any other test run on the same machine.
///
/// <para>
/// Several library types resolve <c>Daqifi.Desktop.Common.AppDataPaths.DataDirectory</c> from a
/// static field initializer — <c>LoggingManager</c> is one — and resolving it eagerly creates the
/// directory and write-probes it. Merely referencing such a type from a test is therefore enough
/// to touch <c>~/Library/Application Support/DAQiFi</c> (or <c>%LocalAppData%\DAQiFi</c>), next to
/// the real <c>DAQiFiDatabase.db</c>. <c>AppDataPaths</c> already supports the
/// <c>DAQIFI_DATA_DIR</c> override for exactly this reason, so point it at a throwaway path
/// before any test code runs.
/// </para>
///
/// <para>
/// The suite does write there. <c>DaqifiSettings.Instance</c> reads and saves
/// <c>DAQifiConfiguration.xml</c> (the remembered streaming rates and recent WiFi devices of a shell
/// that has no settings of its own), the profile store writes <c>DAQifiProfilesConfiguration.xml</c>,
/// and <c>LoggingManager</c> creates <c>DAQiFiDatabase.db</c>. So each test process gets its own
/// directory, <c>daqifi-avalonia-tests/process-&lt;pid&gt;</c> under the temp root (issue #900). With
/// one shared directory, two runs at the same time (two worktrees, for example) read each other's
/// remembered rates, and two saves of one XML file can damage it.
/// </para>
///
/// <para>
/// A module initializer, not a fixture: <c>AppDataPaths</c> resolves once per process, into static
/// readonly state, so the override has to be in place before the FIRST touch — which a fixture
/// attached to one collection cannot guarantee. Module initializers run before any other code in
/// this assembly, which does.
/// </para>
/// </summary>
internal static class TestDataDirectory
{
    private const string ProcessDirectoryPrefix = "process-";

    /// <summary>The parent of every test process's directory.</summary>
    internal static string Root { get; } = Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests");

    /// <summary>
    /// This test process's own directory. <c>DAQIFI_DATA_DIR</c> points here unless the caller
    /// supplied one, and <see cref="TestSettings.Private"/> puts its settings files here.
    /// </summary>
    internal static string ProcessDirectory { get; } = ProcessDirectoryFor(Environment.ProcessId);

    [ModuleInitializer]
    internal static void RedirectAppDataDirectory()
    {
        // A process cannot delete its own directory when it ends, so the next run does it.
        DeleteDirectoriesOfEndedProcesses(Root, IsRunning);

        // An explicitly supplied value wins: a harness that wants to aim the run somewhere
        // specific should not be overridden by this default.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DAQIFI_DATA_DIR")))
        {
            return;
        }

        Environment.SetEnvironmentVariable("DAQIFI_DATA_DIR", ProcessDirectory);
    }

    internal static string ProcessDirectoryFor(int processId) =>
        Path.Combine(Root, ProcessDirectoryPrefix + processId);

    /// <summary>
    /// Deletes each <c>process-&lt;pid&gt;</c> directory in <paramref name="root"/> whose process is
    /// not running. A directory of a running process stays, also when the process is not a test
    /// run (its ID was used again): a directory left behind costs nothing, and a directory deleted
    /// under a running test run breaks it. Other directories in <paramref name="root"/> stay.
    /// Best effort: a directory that cannot be deleted stays for the next run.
    /// </summary>
    internal static void DeleteDirectoriesOfEndedProcesses(string root, Func<int, bool> isRunning)
    {
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(root, ProcessDirectoryPrefix + "*");
        }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }

        foreach (var directory in directories)
        {
            var name = Path.GetFileName(directory);
            if (!int.TryParse(name.AsSpan(ProcessDirectoryPrefix.Length), out var processId)
                || processId == Environment.ProcessId
                || isRunning(processId))
            {
                continue;
            }

            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { /* best effort: the next run tries again */ }
            catch (UnauthorizedAccessException) { /* best effort: the next run tries again */ }
        }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return true;
        }
        catch (ArgumentException)
        {
            // No process has this ID.
            return false;
        }
        catch
        {
            // Unknown: keep the directory.
            return true;
        }
    }
}
