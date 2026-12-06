// Avalonia-only: no upstream counterpart, so no @port marker.

namespace Daqifi.Desktop;

/// <summary>
/// The words of the notice the desktop shows when a device drops (issue #888): what went away, what
/// happened to the run, and what to do next.
/// </summary>
public static class DeviceLostNotice
{
    /// <summary>The window title of the notice. It used to be the generic "Error".</summary>
    public const string Title = "Device disconnected";

    /// <summary>The window title after the reconnector connected the same board again.</summary>
    public const string ReconnectedTitle = "Device connected again";

    /// <summary>What the drop did to the stream that was running.</summary>
    public enum RunOutcome
    {
        /// <summary>Nothing was streaming, or the run is not one this notice describes (SD card).</summary>
        None,

        /// <summary>The last device went away during a live preview, so the preview stopped.</summary>
        PreviewStopped,

        /// <summary>The last device went away during a recording, and the session was saved.</summary>
        RecordingSaved,

        /// <summary>The last device went away during a recording that had no samples yet.</summary>
        RecordingNotSaved,

        /// <summary>Other devices are still connected, and the live preview continues on them.</summary>
        PreviewContinues,

        /// <summary>Other devices are still connected, and the recording continues on them.</summary>
        RecordingContinues,
    }

    /// <summary>The text of the notice.</summary>
    /// <param name="reason">
    /// The sentence that names the device and the cause, from
    /// <see cref="ConnectionManager.LastDisconnectReason"/>. Empty gives a generic sentence.
    /// </param>
    /// <param name="outcome">What the drop did to the run.</param>
    /// <param name="sessionName">The name of the saved session, for <see cref="RunOutcome.RecordingSaved"/>.</param>
    /// <param name="reconnectsOnReplug">True when the app connects the device again when its cable comes back.</param>
    public static string Compose(string reason, RunOutcome outcome, string? sessionName, bool reconnectsOnReplug)
    {
        var lines = new List<string>
        {
            string.IsNullOrWhiteSpace(reason) ? "Device disconnected unexpectedly." : reason,
        };

        var run = outcome switch
        {
            RunOutcome.PreviewStopped => "The live view stopped. Nothing was recorded.",
            RunOutcome.RecordingSaved => $"The recording \"{sessionName}\" was saved. Open it in Logged Data.",
            RunOutcome.RecordingNotSaved => "The recording stopped before it got samples. Nothing was saved.",
            RunOutcome.PreviewContinues => "The live view continues on the other connected devices.",
            RunOutcome.RecordingContinues => "The recording continues on the other connected devices.",
            _ => null,
        };
        if (run is not null)
        {
            lines.Add(run);
        }

        lines.Add(reconnectsOnReplug
            ? "Plug the cable in again. The app then connects the device again."
            : "To use the device again, connect it from the Devices tab.");

        return string.Join(Environment.NewLine + Environment.NewLine, lines);
    }

    /// <summary>The text of the notice after the same board was connected again.</summary>
    /// <param name="deviceLabel">The board's label (<see cref="Device.DeviceLabels.For"/>).</param>
    public static string Reconnected(string deviceLabel) =>
        $"{deviceLabel} is connected again." + Environment.NewLine + Environment.NewLine
        + "The app does not start a stream. Push START when you are ready.";
}
