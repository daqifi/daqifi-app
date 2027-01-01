using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;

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

    /// <summary><see cref="SdCardNotConfirmedNotice"/> after a disconnect.</summary>
    internal const string SdCardNotConfirmedOnDisconnectNotice =
        "The device did not confirm that the log on the SD card is closed. " +
        "To check it, connect the device again, then open Logged Data, DAQiFi SD CARD.";

    /// <summary>What the notice says when OPEN is pressed and the device that recorded is gone.</summary>
    internal const string SdCardDeviceGoneNotice =
        "The device that recorded is not connected. Connect it, then open its SD card logs.";

    /// <summary>SD card logs that a stop is about to end, read before the stop.</summary>
    /// <param name="Devices">The devices that log to their cards.</param>
    /// <param name="Duration">
    /// The run's time, or null when this app did not start the run: a device that already logged
    /// when it connected started at a time the app does not know.
    /// </param>
    internal sealed record ClosingSdRecording(IReadOnlyList<IStreamingDevice> Devices, TimeSpan? Duration);

    /// <summary>
    /// The SD card logs that the stop which follows ends. Call it before the stop. A device that
    /// already ended its own log is not in it, and neither is one that the stop does not tell to end
    /// its log (<see cref="LoggingFleet.Stop"/> reads the mode).
    /// </summary>
    private ClosingSdRecording SdRecordingAboutToClose() => new(
        ConnectedDevices.Where(d => d.Mode == DeviceMode.LogToDevice && _loggingDevices.IsKnownToBeSdLogging(d)).ToList(),
        Run.IsOn ? _runClock?.Elapsed : null);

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
        _ = FollowSdRecordingAsync(closed.Devices, cancellation.Token, (confirmed, shortLog) =>
        {
            if (generation != _recordingOutcomeGeneration)
            {
                return;
            }

            SetRecordingOutcome(
                !confirmed ? SdCardNotConfirmedNotice
                : shortLog is { } log ? ShortSdCardLogNotice(log.Log, closed.Devices.Count > 1 ? log.Device.DeviceDisplayName : null)
                : SdCardLogStoppedNotice(closed.Devices.Count, closed.Duration),
                warning: !confirmed || shortLog is not null,
                session: null);
            RecordingOutcomeDevice = shortLog?.Device ?? closed.Devices[0];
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
    /// What the desktop's notice and the phone's status line say when the log on the card is, or can
    /// be, shorter than the recording. The time is at most what the log holds: the device waits 60 s
    /// for a card that it can write to, and counts that time too. It has an "if", because the device
    /// does not say whose log it counted. A log with gaps gets its own sentence. See <see cref="SdLogRun"/>.
    /// </summary>
    /// <param name="device">Its name, when more than one device logged.</param>
    /// <param name="disconnected">Whether the device must be connected again before its card can be read.</param>
    internal static string ShortSdCardLogNotice(ShortSdLog log, string? device = null, bool disconnected = false)
    {
        var where = disconnected ? "connect the device again, then open Logged Data, DAQiFi SD CARD." : "open Logged Data, DAQiFi SD CARD.";
        if (log.Loss is { } loss)
        {
            const string next = "If this happens again, record with Stream to App.";
            var card = device is null ? "the SD card" : $"the SD card of {device}";
            if (loss.IsAll) { return $"The log is not on {card}: the device could not write to it. {next} To check the card, {where}"; }

            var part = loss.Share switch
            {
                null => "all of it",
                < 0.01 => "less than 1 % of it",
                { } share => $"about {Math.Min(99, Math.Round(share * 100))} % of it"
            };
            return $"A part of the log on {card} is missing: the device could not write {part}. {next} To get the rest, {where}";
        }

        return log.AtMost is { } atMost
            ? $"The log on the SD card of {device ?? "the device"} ended before the stop. If no other program used the device, " +
              $"the log holds at most the first {LoggingSession.FormatDuration(atMost)}: check that the card is in the device and has " +
              $"free space. To get the log, {where}"
            : $"The log on the SD card{(device is null ? "" : $" of {device}")} can be shorter than the recording: another program used the " +
              $"device during that time, or the device could not write to the card. To check it, {where}";
    }

    /// <summary>
    /// Ends the log of <paramref name="device"/> for a disconnect, and asks the device about it while it still can answer.
    /// Without the question, a disconnect ended a log with gaps and said nothing. Never throws.
    /// </summary>
    /// <returns>What is wrong with the log, or null when it is complete.</returns>
    internal static async Task<string?> EndSdCardLogBeforeDisconnectAsync(AbstractStreamingDevice device)
    {
        // A refused stop: the disconnect tries it again, and the device does not confirm it.
        try { device.StopSdCardLogging(); }
        catch (Exception) { return SdCardNotConfirmedOnDisconnectNotice; }

        if (!await device.ConfirmSdCardLoggingStoppedAsync(CancellationToken.None)) { return SdCardNotConfirmedOnDisconnectNotice; }

        return await device.FindShortSdLogAsync(CancellationToken.None) is { } log
            ? ShortSdCardLogNotice(log, disconnected: true)
            : null;
    }

    /// <summary>
    /// Hands <paramref name="onAnswer"/> whether every device confirmed the end of its log, and the
    /// device whose log can be the shortest, if one can be shorter than the recording. Never
    /// throws: it runs unawaited. As in <see cref="FollowRecordingSaveAsync"/>, the continuation
    /// comes back to the caller's thread.
    /// </summary>
    private static async Task FollowSdRecordingAsync(
        IReadOnlyList<IStreamingDevice> devices, CancellationToken cancellationToken,
        Action<bool, (IStreamingDevice Device, ShortSdLog Log)?> onAnswer)
    {
        bool confirmed;
        (IStreamingDevice Device, ShortSdLog Log)? shortest = null;
        try
        {
            var answers = await Task.WhenAll(devices.Select(d => d.ConfirmSdCardLoggingStoppedAsync(cancellationToken)));
            confirmed = answers.All(answer => answer);
            if (confirmed)
            {
                var logs = await Task.WhenAll(devices.Select(d => d.FindShortSdLogAsync(cancellationToken)));
                shortest = devices.Zip(logs)
                    .Where(pair => pair.Second is not null)
                    .Select(pair => ((IStreamingDevice Device, ShortSdLog Log)?)(pair.First, pair.Second!.Value))
                    .OrderBy(pair => pair!.Value.Log.AtMost ?? (pair.Value.Log.Loss is null ? TimeSpan.Zero : TimeSpan.MaxValue))
                    .ThenByDescending(pair => pair!.Value.Log.Loss is { } loss ? loss.IsAll ? 1 : loss.Share ?? 0 : 0)
                    .FirstOrDefault();
            }
        }
        catch (Exception)
        {
            confirmed = false;
        }

        onAnswer(confirmed, shortest);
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
