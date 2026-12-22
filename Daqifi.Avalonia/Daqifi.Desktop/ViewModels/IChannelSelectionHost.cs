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
    /// refuses the stop. When the change leaves no input selected, the preview waits
    /// (<see cref="IsPreviewWaitingForInput"/>), and the next change with an input starts it again.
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

    /// <summary>
    /// True after a change turned the last input off in a live preview, which stopped it (#1340).
    /// A change must then go through <see cref="RestartPreview"/> too: it starts the preview again
    /// when it turns an input on. START, STOP and a disconnect end the wait. Never true for a
    /// recording, which keeps one channel set.
    /// </summary>
    bool IsPreviewWaitingForInput => false;

    /// <summary>Ends the recording, as the REC switch does when it goes off.</summary>
    void StopRecording();

    /// <summary>
    /// True while a start waits for the devices (#871). The pane cannot apply a channel change then,
    /// because <see cref="RestartPreview"/> cannot stop a run that is still starting. During the
    /// start of a preview (<see cref="IsStartingPreview"/>) it keeps the change for later, and
    /// during any other start it locks the tiles. A host that raises <c>PropertyChanged</c> for it
    /// lets the pane apply the kept changes, or enable its tiles again, when it ends.
    /// </summary>
    bool IsStartingRun => false;

    /// <summary>
    /// True while the host starts a live preview, for example after a channel tap restarted it
    /// (#1168 on the phone, #1255 on the desktop). The pane then keeps the taps it gets and applies
    /// them in one restart when the start ends, because <see cref="RestartPreview"/> cannot stop a
    /// run that is still starting. A host that starts a recording or a device log says false: those
    /// runs keep one channel set.
    /// </summary>
    bool IsStartingPreview => false;
}
