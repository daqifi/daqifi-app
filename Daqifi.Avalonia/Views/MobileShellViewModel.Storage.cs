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

    /// <summary>The notice that a recording started with, or that came during it, and all it has to say.</summary>
    private (string Summary, string Details) _recordingNotice = ("", "");

    /// <summary>
    /// The full text of the notice on screen, or an empty text for another result. A stream leaves two
    /// lines for it, and one in landscape, so a tap on the notice shows this.
    /// </summary>
    public string RecordingOutcomeDetails =>
        HasRecordingOutcome && RecordingOutcome == _recordingNotice.Summary ? _recordingNotice.Details : "";

    /// <summary>Whether a tap on the text of the banner does something: it opens Logged Data or the full text.</summary>
    public bool CanTapRecordingOutcome => RecordingSaved || RecordingOutcomeDetails.Length > 0;

    /// <summary>What the tap does, for a screen reader.</summary>
    public string RecordingOutcomeTapHelp =>
        RecordingSaved ? "Tap to open Logged Data"
        : RecordingOutcomeDetails.Length > 0 ? "Tap to read the full message"
        : "Tap to close the message";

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

        Recorder.SavingFaultChanged -= OnSavingFaultChanged;
        Recorder.SavingFaultChanged += OnSavingFaultChanged;
        _rawChannels = LoggingManager.RefusedScalingNames(channels);
        isStorageLow = check.Level != DiskSpaceLevel.Ok;
        notice = isStorageLow ? LowStorageNotice(check.AvailableMegabytes) : LoggingManager.RefusedScalingNotice(channels) ?? "";
        if (!isStorageLow) { _recordingNotice = (notice, notice); }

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
                StopRecordingKeepStreaming(StorageAlmostFull);
            }
        });
        return null;
    }

    /// <summary>
    /// The result of the stop tells it too, but that can be hours later, and the samples are in memory until then.
    /// </summary>
    private void OnSavingFaultChanged(SavingFault? fault) => PostToUiThread(() =>
    {
        if (!IsRecording) { return; }
        _recordingNotice = fault is null
            ? (SavesAgain, SavesAgain)
            : ($"Not saved since {fault.Since:t}. Tap to read more.", fault.Describe(onPhone: true));
        RecordingOutcome = _recordingNotice.Summary;
    });

    private const string SavesAgain = "The recording is being saved again. Nothing was lost.";

    /// <summary>Why the check ended a recording. The stream goes on.</summary>
    private const string StorageAlmostFull = "The storage is almost full, so the recording stopped.";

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
        _recordingNotice = _rawChannels.Length == 0
            ? (storage, storage)
            : ($"{megabytes} MB free. Not scaled: {_rawChannels}.",
                $"{storage}\n\n{LoggingManager.RefusedScalingText(_rawChannels)}");
        return _recordingNotice.Summary;
    }
}
