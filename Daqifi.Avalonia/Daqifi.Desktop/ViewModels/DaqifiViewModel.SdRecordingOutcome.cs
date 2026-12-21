using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;

// Downstream-only (#1318): no upstream counterpart, so no @port markers.

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The Live Graph's notice after a recording to the SD card (#1318). The notice itself, its close
/// button and its OPEN button are in <c>DaqifiViewModel.RecordingOutcome.cs</c>.
/// </summary>
public partial class DaqifiViewModel
{
    /// <summary>The notice while the device closes its log on the SD card (#1318).</summary>
    internal const string SavingOnSdCardNotice = "Saving the recording on the SD card…";

    /// <summary>
    /// The notice when the device did not confirm the end of its log. It names the place as the
    /// phone's status line does after such a log.
    /// </summary>
    internal const string SdCardNotConfirmedNotice =
        "The recording on the SD card could not be confirmed as saved. " +
        "To check it, open Logged Data, DAQiFi SD CARD.";

    /// <summary>SD card logs that a stop is about to end, read before the stop.</summary>
    /// <param name="Devices">The devices that log to their cards.</param>
    /// <param name="Duration">
    /// The run's time, or null when this app did not start the run: a device that already logged
    /// when it connected started at a time the app does not know.
    /// </param>
    private sealed record ClosingSdRecording(IReadOnlyList<IStreamingDevice> Devices, TimeSpan? Duration);

    /// <summary>
    /// The SD card logs that the stop which follows ends. Call it before the stop. A device that
    /// already ended its own log is not in it, and neither is one that the stop does not tell to end
    /// its log (<see cref="LoggingFleet.Stop"/> reads the mode).
    /// </summary>
    private ClosingSdRecording SdRecordingAboutToClose() => new(
        ConnectedDevices.Where(d => d.Mode == DeviceMode.LogToDevice && IsKnownToBeSdLogging(d)).ToList(),
        _isLogging && _loggingStartedAt is { } start ? LoggingClock.GetElapsedTime(start) : null);

    /// <summary>
    /// Shows the notice for the SD card logs that a stop just ended (#1318). Only for a stop that no
    /// device refused. The stop does not prove that a device got it, so the notice says "saved" only
    /// after each device confirms it (<see cref="IStreamingDevice.ConfirmSdCardLoggingStoppedAsync"/>).
    /// </summary>
    private void ReportClosedSdRecording(ClosingSdRecording closed)
    {
        // A quit closes the window, and a question to the device would only delay its disconnect.
        if (closed.Devices.Count == 0 || _isQuitting)
        {
            return;
        }

        var generation = ++_recordingOutcomeGeneration;
        SetRecordingOutcome(SavingOnSdCardNotice, warning: false, session: null);

        // The next run, or the notice's close button, ends the question: see DismissRecordingOutcome.
        _sdRecordingConfirmation?.Cancel();
        var cancellation = _sdRecordingConfirmation = new CancellationTokenSource();
        _ = FollowSdRecordingAsync(closed.Devices, cancellation.Token, confirmed =>
        {
            if (generation != _recordingOutcomeGeneration)
            {
                return;
            }

            SetRecordingOutcome(
                confirmed ? SavedOnSdCardNotice(closed.Devices.Count, closed.Duration) : SdCardNotConfirmedNotice,
                warning: !confirmed,
                session: null);
            RecordingOutcomeDevice = closed.Devices[0];
        });
    }

    /// <summary>Ends the question to the device when its answer has no notice to go to.</summary>
    private CancellationTokenSource? _sdRecordingConfirmation;

    /// <summary>What the notice says when each device confirmed its log.</summary>
    internal static string SavedOnSdCardNotice(int devices, TimeSpan? duration)
    {
        var saved = devices == 1 ? "Recording saved on the SD card" : $"Recording saved on {devices} SD cards";
        return duration is { } time ? $"{saved} ({LoggingSession.FormatDuration(time)})." : $"{saved}.";
    }

    /// <summary>
    /// Hands <paramref name="onAnswer"/> whether every device confirmed the end of its log. Never
    /// throws: it runs unawaited. As in <see cref="FollowRecordingSaveAsync"/>, the continuation
    /// comes back to the caller's thread.
    /// </summary>
    private static async Task FollowSdRecordingAsync(
        IReadOnlyList<IStreamingDevice> devices, CancellationToken cancellationToken, Action<bool> onAnswer)
    {
        bool confirmed;
        try
        {
            var answers = await Task.WhenAll(devices.Select(d => d.ConfirmSdCardLoggingStoppedAsync(cancellationToken)));
            confirmed = answers.All(answer => answer);
        }
        catch (Exception)
        {
            confirmed = false;
        }

        onAnswer(confirmed);
    }

    /// <summary>
    /// The OPEN button after a recording to the SD card: the DAQiFi SD CARD tab, for
    /// <paramref name="device"/>, with the card read again.
    /// </summary>
    private void OpenSdCardLogs(IStreamingDevice device)
    {
        // A device that is gone since leaves the tab as it is: the tab says what is connected.
        if (DeviceLogsViewModel is { } logs)
        {
            if (logs.ConnectedDevices.Contains(device))
            {
                logs.SelectedDevice = device;
            }

            logs.MarkFilesStale();
        }

        IsDeviceLogsTabSelected = true;
        SelectedIndex = LoggedDataTabIndex;
    }
}
