using Daqifi.Desktop.Device;

// Avalonia-only: no upstream counterpart, so no @port marker.

namespace Daqifi.Desktop;

/// <summary>
/// The words of the notice the desktop shows when a device drops (issue #888): what went away, what
/// happened to the run, and what to do next.
/// </summary>
/// <remarks>
/// The notice can change while it is open: a recording's save is confirmed in the background, and a
/// USB board can be connected again. <see cref="State"/> holds what is known now, and the notice is
/// drawn again from it after each change, so neither change hides the other.
/// </remarks>
public static class DeviceLostNotice
{
    /// <summary>The window title of the notice. It used to be the generic "Error".</summary>
    public const string Title = "Device disconnected";

    /// <summary>The window title after the reconnector connected the same board again.</summary>
    public const string ReconnectedTitle = "Device connected again";

    /// <summary>
    /// What the notice says about the log of a device that dropped while it logged to its SD card
    /// (#1439). A board with a battery or a power supply continues to log without its cable. A board
    /// with only USB power goes off with it. The app cannot know which.
    /// </summary>
    internal const string SdCardLogText =
        "The device was logging to its SD card. If it still has power, it can continue to log until the app " +
        "connects to it again. To get the log, connect the device and open Logged Data, DAQiFi SD CARD.";

    /// <summary>
    /// The same after the device is connected again, on the desktop and on the phone. Core stops a
    /// stream that a board still runs when it connects, and that stop closes the log. It does not say
    /// that the log is complete: the board can have lost its power.
    /// </summary>
    public const string SdCardLogEndedText =
        "The log on the SD card ended. To get it, open Logged Data, DAQiFi SD CARD. If the device lost its power, " +
        "the log can stop at that time.";

    /// <summary>What the drop did to the stream that was running.</summary>
    public enum RunOutcome
    {
        /// <summary>Nothing was streaming.</summary>
        None,

        /// <summary>The last device went away during a live preview, so the preview stopped.</summary>
        PreviewStopped,

        /// <summary>The last device went away during a recording with samples; the save is not confirmed yet.</summary>
        RecordingSaving,

        /// <summary>The recording's samples are committed; <see cref="State.SampleCount"/> says how many.</summary>
        RecordingSaved,

        /// <summary>The save of the recording could not be confirmed.</summary>
        RecordingSaveNotConfirmed,

        /// <summary>The last device went away during a recording that had no samples yet.</summary>
        RecordingNotSaved,

        /// <summary>Other devices are still connected, and the live preview continues on them.</summary>
        PreviewContinues,

        /// <summary>Other devices are still connected, and the recording continues on them.</summary>
        RecordingContinues,

        /// <summary>The device logged to its SD card, and no other device logs.</summary>
        SdCardLog,

        /// <summary>The device logged to its SD card, and other devices continue to log to theirs.</summary>
        SdCardLogOthersContinue,
    }

    /// <summary>What the notice knows now.</summary>
    /// <param name="Reason">
    /// The sentence that names the device and the cause, from
    /// <see cref="ConnectionManager.LastDisconnectReason"/>. Empty gives a generic sentence.
    /// </param>
    /// <param name="Outcome">What the drop did to the run.</param>
    /// <param name="SessionName">The name of the recording's session, for the recording outcomes.</param>
    /// <param name="SampleCount">The committed sample count, for <see cref="RunOutcome.RecordingSaved"/>.</param>
    /// <param name="ReconnectsOnReplug">True when the app connects the device again when its cable comes back.</param>
    /// <param name="ReconnectedLabel">The board's label once it is connected again; null before.</param>
    /// <param name="IsWifi">True when the device was connected over WiFi.</param>
    /// <param name="OtherProgram">Whether another program uses the board, or can be using it.</param>
    public sealed record State(
        string Reason,
        RunOutcome Outcome,
        string? SessionName,
        long? SampleCount,
        bool ReconnectsOnReplug,
        string? ReconnectedLabel = null,
        bool IsWifi = false,
        OtherProgramUse OtherProgram = OtherProgramUse.None);

    /// <summary>The window title for <paramref name="state"/>.</summary>
    public static string TitleOf(State state) => state.ReconnectedLabel is null ? Title : ReconnectedTitle;

    /// <summary>The text of the notice for <paramref name="state"/>.</summary>
    public static string Compose(State state)
    {
        var lines = new List<string>
        {
            state.ReconnectedLabel is { } label
                ? $"{label} is connected again."
                : string.IsNullOrWhiteSpace(state.Reason) ? "Device disconnected unexpectedly." : state.Reason,
        };

        var run = state.Outcome switch
        {
            RunOutcome.PreviewStopped => "The live view stopped. Nothing was recorded.",
            RunOutcome.RecordingSaving => $"The app is saving the recording \"{state.SessionName}\".",
            RunOutcome.RecordingSaved =>
                $"The recording \"{state.SessionName}\" was saved with {state.SampleCount:N0} samples. Open it in Logged Data.",
            RunOutcome.RecordingSaveNotConfirmed =>
                $"The app could not confirm that all samples of the recording \"{state.SessionName}\" were saved. Look for it in Logged Data.",
            RunOutcome.RecordingNotSaved => "The recording stopped before it got samples. Nothing was saved.",
            RunOutcome.PreviewContinues => "The live view continues on the other connected devices.",
            RunOutcome.RecordingContinues => "The recording continues on the other connected devices.",
            RunOutcome.SdCardLog or RunOutcome.SdCardLogOthersContinue =>
                (state.ReconnectedLabel is null ? SdCardLogText : SdCardLogEndedText) +
                (state.Outcome == RunOutcome.SdCardLogOthersContinue ? " The other connected devices continue to log." : ""),
            _ => null,
        };
        if (run is not null)
        {
            lines.Add(run);
        }

        lines.Add((state.ReconnectedLabel, state.Outcome) switch
        {
            // A run that continues is still running: START is not the next step. A device that is
            // connected again does not join it, because START is what starts each device's stream.
            (not null, RunOutcome.PreviewContinues) =>
                "It does not join the live view that continues. It streams in the next run that you start.",
            (not null, RunOutcome.RecordingContinues) =>
                "It does not join the recording that continues. It streams in the next run that you start.",
            (not null, RunOutcome.SdCardLogOthersContinue) =>
                "It does not log again now. It logs in the next run that you start.",
            (not null, RunOutcome.SdCardLog) => "The app does not start a new log.",
            (not null, _) => "The app does not start a stream. Push START when you are ready.",
            _ when state.ReconnectsOnReplug => "Plug the cable in again. The app then connects the device again.",
            _ when state.OtherProgram == OtherProgramUse.Known =>
                "Another program gets data from the device, so the app did not connect it again. " +
                "When that program has finished, connect the device from the Devices tab.",
            _ when state.OtherProgram == OtherProgramUse.SdCard =>
                "The device is recording to its SD card, so the app did not connect it again. " +
                "When that recording has ended, connect the device from the Devices tab.",
            _ when state.OtherProgram == OtherProgramUse.Possible =>
                "Another program can be using the device. If you restart it now, that program gets no more " +
                "data. Connect it from the Devices tab. If it does not connect and no other program uses it, " +
                "switch the device off and then on, wait 30 s, and connect again.",
            // A board whose WiFi console stopped answering accepts the next connect and does not
            // answer it either; only switching it off and on brings it back (#1262).
            _ when state.IsWifi =>
                "To use the device again, connect it from the Devices tab. If it does not connect, " +
                "switch the device off and then on, wait 30 s, and connect again.",
            _ => "To use the device again, connect it from the Devices tab.",
        });

        return string.Join(Environment.NewLine + Environment.NewLine, lines);
    }
}
