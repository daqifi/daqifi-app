using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.DiskSpace;
using Daqifi.Desktop.Logger;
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

    /// <summary>The names of the channels that the recording stores as raw values, or an empty text.</summary>
    private string _rawChannels = "";

    /// <inheritdoc cref="RecordingResultNotice.RecordingOutcomeDetails"/>
    public string RecordingOutcomeDetails => _result.RecordingOutcomeDetails;

    /// <inheritdoc cref="RecordingResultNotice.CanTapRecordingOutcome"/>
    public bool CanTapRecordingOutcome => _result.CanTapRecordingOutcome;

    /// <inheritdoc cref="RecordingResultNotice.RecordingOutcomeTapHelp"/>
    public string RecordingOutcomeTapHelp => _result.RecordingOutcomeTapHelp;

    /// <summary>
    /// Opens the recording, unless the storage is almost full. Returns why it did not start, or null.
    /// </summary>
    /// <param name="channels">The channels to record.</param>
    /// <param name="notice">What the user must know about a recording that started, or an empty text.</param>
    /// <param name="isStorageLow">Whether <paramref name="notice"/> says that little storage is free.</param>
    private string? StartRecorder(
        IReadOnlyList<Daqifi.Desktop.Channel.IChannel> channels, out string notice, out bool isStorageLow)
    {
        notice = "";
        isStorageLow = false;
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

        _rawChannels = LoggingManager.RefusedScalingNames(channels);
        isStorageLow = check.Level != DiskSpaceLevel.Ok;
        notice = isStorageLow ? LowStorageNotice(check.AvailableMegabytes) : LoggingManager.RefusedScalingNotice(channels) ?? "";
        if (!isStorageLow) { _result.SetNotice(notice, notice); }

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
                StopRecordingKeepStreaming(RecordingResultNotice.StorageAlmostFull);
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

    /// <summary>
    /// Low storage, and the channels that are not scaled: one must not hide the other. With both, the
    /// notice starts with a short form of each, which one line in landscape has room for.
    /// </summary>
    private string LowStorageNotice(long megabytes)
    {
        const long stopsAt = DiskSpaceMonitor.CRITICAL_THRESHOLD_BYTES / (1024 * 1024);
        var storage = $"Only {megabytes} MB of storage is free. The recording stops at {stopsAt} MB.";
        if (_rawChannels.Length == 0) { return _result.SetNotice(storage, storage); }

        return _result.SetNotice(
            $"{megabytes} MB free. Not scaled: {_rawChannels}.",
            $"{storage}\n\n{LoggingManager.RefusedScalingText(_rawChannels)}");
    }
}
