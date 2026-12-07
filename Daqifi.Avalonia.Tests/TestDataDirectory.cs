using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Assembly-wide policy: keep the test run out of the developer's (and CI's) real DAQiFi
/// data directory.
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
/// A module initializer, not a fixture: <c>AppDataPaths</c> resolves once per process, into static
/// readonly state, so the override has to be in place before the FIRST touch — which a fixture
/// attached to one collection cannot guarantee. Module initializers run before any other code in
/// this assembly, which does.
/// </para>
/// </summary>
internal static class TestDataDirectory
{
    [ModuleInitializer]
    internal static void RedirectAppDataDirectory()
    {
        // An explicitly supplied value wins: a harness that wants to aim the run somewhere
        // specific should not be overridden by this default.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DAQIFI_DATA_DIR")))
        {
            return;
        }

        // One directory per test process (#900). The suite writes here: DaqifiSettings.Instance
        // keeps DAQifiConfiguration.xml in it, and a run also leaves the profiles file, a database
        // and a Sentry cache. One fixed path for every process let two runs at the same time (in
        // two worktrees) read and write each other's files, so a rate that one run remembered was
        // applied to a device in the other run. The process ID, not a GUID, so that the next run
        // can tell the directory of a process that has stopped, and delete it.
        var root = Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests");
        DeleteDirectoriesOfStoppedRuns(root);
        var directory = Path.Combine(root, RunDirectoryPrefix + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable("DAQIFI_DATA_DIR", directory);
    }

    private const string RunDirectoryPrefix = "run-";

    /// <summary>
    /// Deletes each <c>run-&lt;pid&gt;</c> directory whose process is not running. A directory with
    /// the ID of this process is from an earlier process that had the same ID, so it goes too.
    /// The other entries in <paramref name="root"/> are the throwaway directories of single tests,
    /// which are not touched. Best effort: a directory that cannot be deleted now is deleted by a
    /// later run.
    /// </summary>
    private static void DeleteDirectoriesOfStoppedRuns(string root)
    {
        // A module initializer that throws stops every test in the assembly, so nothing here may.
        try
        {
            if (!Directory.Exists(root)) { return; }

            foreach (var path in Directory.EnumerateDirectories(root, RunDirectoryPrefix + "*"))
            {
                if (!int.TryParse(Path.GetFileName(path).AsSpan(RunDirectoryPrefix.Length), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var pid))
                {
                    continue;
                }

                if (pid != Environment.ProcessId && IsRunning(pid)) { continue; }

                try { Directory.Delete(path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Whether a process with this ID runs. A process that cannot be read counts as running.</summary>
    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return true;
        }
    }
}
