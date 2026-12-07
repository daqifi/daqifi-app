using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The run controls the Channels pane needs from the shell, which owns the run (#859). The phone's
/// Profiles pane uses them too (#898).
/// </summary>
/// <remarks>
/// The device refuses a channel change while it streams. In a live preview the pane therefore
/// asks the shell to stop the stream, apply the change and start the preview again. While a run
/// records, the channel set stays locked, and the pane offers to stop the recording. On the phone,
/// a stream with no recording is the live preview.
/// </remarks>
// Downstream-only: no upstream counterpart.
public interface IChannelSelectionHost
{
    /// <summary>
    /// Stops the live preview, runs <paramref name="applyChange"/>, and starts the preview
    /// again. Does nothing when the run is not a preview. Does not run the change when a device
    /// refuses the stop, and does not start again when the change leaves no input selected.
    /// The device drawer uses the same path for a rate change (#876).
    /// </summary>
    void RestartPreview(Action applyChange);

    /// <summary>
    /// True while a live preview runs, so a change must go through <see cref="RestartPreview"/>.
    /// The default reads the desktop run from <see cref="LoggingManager"/>. The phone shell does not
    /// set <see cref="LoggingManager.Active"/> for a stream with no recording, so it gives its own
    /// answer (#898).
    /// </summary>
    bool IsPreviewRunning => LoggingManager.Instance.Active && LoggingManager.Instance.IsPreview;

    /// <summary>Ends the recording, as the REC switch does when it goes off.</summary>
    void StopRecording();

    /// <summary>
    /// True while a start waits for the devices (#871). The pane takes no channel change then,
    /// because <see cref="RestartPreview"/> cannot stop a run that is still starting. A host that
    /// raises <c>PropertyChanged</c> for it lets the pane enable its tiles again when it ends.
    /// </summary>
    bool IsStartingRun => false;
}
