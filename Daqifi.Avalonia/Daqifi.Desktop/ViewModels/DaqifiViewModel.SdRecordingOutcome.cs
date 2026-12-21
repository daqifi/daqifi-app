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
    internal const string StoppingSdCardLogNotice = "Stopping the log on the SD card…";

    /// <summary>
    /// The notice when the device did not confirm the end of its log. It names the place as the
    /// phone's status line does after such a log.
    /// </summary>
    internal const string SdCardNotConfirmedNotice =
        "The device did not confirm that the log on the SD card is closed. " +
        "To check it, open Logged Data, DAQiFi SD CARD.";

    /// <summary>What the notice says when OPEN is pressed and the device that recorded is gone.</summary>
    internal const string SdCardDeviceGoneNotice =
        "The device that recorded is not connected. Connect it, then open its SD card logs.";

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
    /// device refused. The stop does not prove that a device got it, so the notice says "stopped" only
    /// after each device confirms it (<see cref="IStreamingDevice.ConfirmSdCardLoggingStoppedAsync"/>).
    /// It never says "saved": the firmware does not report a write that fails when it closes the file
    /// (review of PR #1334).
    /// </summary>
    private void ReportClosedSdRecording(ClosingSdRecording closed)
    {
        // A quit closes the window, and a question to the device would only delay its disconnect.
        if (closed.Devices.Count == 0 || _isQuitting)
        {
            return;
        }

        var generation = ++_recordingOutcomeGeneration;
        SetRecordingOutcome(StoppingSdCardLogNotice, warning: false, session: null);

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
                confirmed ? SdCardLogStoppedNotice(closed.Devices.Count, closed.Duration) : SdCardNotConfirmedNotice,
                warning: !confirmed,
                session: null);
            RecordingOutcomeDevice = closed.Devices[0];
        });
    }

    /// <summary>Ends the question to the device when its answer has no notice to go to.</summary>
    private CancellationTokenSource? _sdRecordingConfirmation;

    /// <summary>
    /// What the notice says when each device confirmed the end of its log: the phone's sentence, with
    /// the time of the run.
    /// </summary>
    internal static string SdCardLogStoppedNotice(int devices, TimeSpan? duration)
    {
        var (cards, logs) = devices == 1 ? ("the SD card", "log") : ($"{devices} SD cards", "logs");
        var time = duration is { } run ? $" ({LoggingSession.FormatDuration(run)})" : "";
        return $"Logging to {cards} stopped{time}. To get the {logs}, open Logged Data, DAQiFi SD CARD.";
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
    /// <paramref name="device"/>, with the card read again. A board that connected again has a new
    /// object, so the serial number finds it. When the board is not connected, the notice says so and
    /// no other card opens: the user could import or delete the wrong log (review of PR #1334).
    /// </summary>
    private void OpenSdCardLogs(IStreamingDevice device)
    {
        if (DeviceLogsViewModel is { } logs)
        {
            var board = logs.ConnectedDevices.Contains(device)
                ? device
                : logs.ConnectedDevices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.DeviceSerialNo)
                                                            && DeviceSerials.SameDevice(d.DeviceSerialNo, device.DeviceSerialNo));
            if (board is null)
            {
                SetRecordingOutcome(SdCardDeviceGoneNotice, warning: true, session: null);
                RecordingOutcomeDevice = device;
                return;
            }

            logs.SelectedDevice = board;
            logs.MarkFilesStale();
        }

        IsDeviceLogsTabSelected = true;
        SelectedIndex = LoggedDataTabIndex;
    }
}
