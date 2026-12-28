using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.DiskSpace;
using BreadcrumbLevel = Daqifi.Desktop.Common.Loggers.BreadcrumbLevel;

namespace Daqifi.Avalonia.Views;

// The free storage during a recording. Without this check a full phone gave no sign: the database
// refused every write, the samples stayed only in memory, and the screen went on showing REC.
public partial class MobileShellViewModel
{
    /// <summary>
    /// Makes the monitor of one recording. A seam, so that a test sets the free storage.
    /// </summary>
    internal Func<IDiskSpaceMonitor> CreateStorageMonitor { get; set; } =
        static () => new DiskSpaceMonitor(AppDataPaths.DataDirectory);

    /// <summary>The monitor of the recording that runs now, or null.</summary>
    private IDiskSpaceMonitor? _storageMonitor;

    /// <summary>
    /// Opens the recording, unless the storage is almost full. Returns why it did not start, or null.
    /// </summary>
    /// <param name="channels">The channels to record.</param>
    /// <param name="lowStorage">The notice for a recording that starts with little storage, or null.</param>
    private string? StartRecorder(IReadOnlyList<Daqifi.Desktop.Channel.IChannel> channels, out string? lowStorage)
    {
        lowStorage = null;
        var monitor = CreateStorageMonitor();
        var check = monitor.CheckPreLoggingSpace();
        if (check.Level == DiskSpaceLevel.Critical)
        {
            monitor.Dispose();
            return $"Recording could not start: only {check.AvailableMegabytes} MB of storage is free. "
                + "Free some storage space and try again.";
        }

        var failure = Recorder.Start(channels);
        if (failure is not null)
        {
            monitor.Dispose();
            return failure;
        }

        if (check.Level != DiskSpaceLevel.Ok) { lowStorage = LowStorageNotice(check.AvailableMegabytes); }

        StopStorageMonitor();
        _storageMonitor = monitor;
        // The events come on a timer thread. The reference check drops one of an earlier recording.
        monitor.LowSpaceWarning += (_, e) => PostToUiThread(() =>
        {
            if (IsRecording && ReferenceEquals(_storageMonitor, monitor))
            {
                RecordingOutcome = LowStorageNotice(e.AvailableMegabytes);
            }
        });
        monitor.CriticalSpaceReached += (_, e) => PostToUiThread(() =>
        {
            if (IsRecording && ReferenceEquals(_storageMonitor, monitor))
            {
                AppLogger.Instance.AddBreadcrumb(
                    "logging", $"Mobile recording stopped: {e.AvailableMegabytes} MB of storage free", BreadcrumbLevel.Warning);
                StopRecordingKeepStreaming("The storage is almost full, so the recording stopped.");
            }
        });
        return null;
    }

    /// <summary>
    /// Starts the checks. Called when <see cref="IsRecording"/> is set, because the first check comes at once.
    /// </summary>
    private void WatchStorage(bool alreadyWarned) =>
        _storageMonitor?.StartMonitoring(suppressInitialWarning: alreadyWarned);

    private void StopStorageMonitor()
    {
        _storageMonitor?.Dispose();
        _storageMonitor = null;
    }

    private static string LowStorageNotice(long megabytes) =>
        $"Only {megabytes} MB of storage is free. The recording stops at "
        + $"{DiskSpaceMonitor.CRITICAL_THRESHOLD_BYTES / (1024 * 1024)} MB.";
}
