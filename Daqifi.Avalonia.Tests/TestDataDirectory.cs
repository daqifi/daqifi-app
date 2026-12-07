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
/// directory, <c>daqifi-avalonia-tests/process-&lt;pid&gt;-&lt;guid&gt;</c> under the temp root (issue
/// #900). With one shared directory, two runs at the same time (two worktrees, for example) read
/// each other's remembered rates, and two saves of one XML file can damage it. The GUID makes the
/// directory new for each run, also when a run gets the process ID of an earlier run; the process
/// ID tells a later run whether the directory can be deleted.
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
    internal static string ProcessDirectory { get; } = NewProcessDirectory(Root, Environment.ProcessId);

    /// <summary>The <c>DAQIFI_DATA_DIR</c> value the caller supplied, or <c>null</c>.</summary>
    internal static string? SuppliedDataDirectory { get; private set; }

    [ModuleInitializer]
    internal static void RedirectAppDataDirectory()
    {
        // A process has no reliable last step to delete its own directory, so a later run does it.
        DeleteDirectoriesOfEndedProcesses(Root, IsRunning);

        SuppliedDataDirectory = Environment.GetEnvironmentVariable("DAQIFI_DATA_DIR");
        Environment.SetEnvironmentVariable("DAQIFI_DATA_DIR", ChooseDataDirectory(SuppliedDataDirectory));
    }

    /// <summary>
    /// An explicitly supplied value wins, wherever it is: a harness that wants to aim the run
    /// somewhere specific should not be overridden by this default.
    /// </summary>
    internal static string ChooseDataDirectory(string? supplied) =>
        string.IsNullOrWhiteSpace(supplied) ? ProcessDirectory : supplied;

    /// <summary>A directory for one run of process <paramref name="processId"/>, new each call.</summary>
    internal static string NewProcessDirectory(string root, int processId) =>
        Path.Combine(root, $"{ProcessDirectoryPrefix}{processId}-{Guid.NewGuid():N}");

    /// <summary>
    /// Deletes each <c>process-&lt;pid&gt;-&lt;guid&gt;</c> directory in <paramref name="root"/> whose process is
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
            var name = Path.GetFileName(directory).AsSpan(ProcessDirectoryPrefix.Length);
            var end = name.IndexOf('-');
            if (!int.TryParse(end < 0 ? name : name[..end], out var processId)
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
