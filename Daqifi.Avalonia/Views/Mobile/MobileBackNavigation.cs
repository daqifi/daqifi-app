using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// What the Android Back gesture closes inside one phone pane (#588).
/// </summary>
/// <remarks>
/// <para>
/// Before #588 nothing in the app handled Back, so Avalonia gave the event to Android, and Android
/// moved the whole app to the background, also when a panel was open. The shell
/// (<c>MobileMainView.OnBackRequested</c>) now closes the top-most open item first. It closes its
/// own overlays, then asks the visible pane through these methods, then goes back to Live Graph.
/// On Live Graph with nothing open, it sends the app to the background while a device is connected
/// (<see cref="LeaveLikeHome"/>, #1015). Only with no device does it leave the event to Android.
/// </para>
/// <para>
/// Each method closes ONE item through the same path as the item's own close control, and returns
/// <c>true</c> when it did. A confirm overlay is above its pane's other content, so it closes first.
/// </para>
/// </remarks>
// Downstream-only: upstream has no phone shell.
internal static class MobileBackNavigation
{
    /// <summary>
    /// Back on Live Graph with nothing open (#1015). While a device is connected, the app goes to
    /// the background, as Home does, and returns <c>true</c> when it did. The foreground service
    /// then keeps the stream and the recording alive, and the device stays connected.
    /// </summary>
    /// <remarks>
    /// Without this, Android could finish the activity, and the finish stopped the recording and
    /// disconnected the device with no warning. A question ("Stop the recording?") was not used:
    /// Home and the app switcher already keep the session, iOS has only that behaviour, and the
    /// desktop never stops a stream as a result of navigation. Live Graph has its own Stop and
    /// Disconnect controls for an intentional stop. With no device connected there is nothing to
    /// lose, so <paramref name="enterBackground"/> is not called and Android decides as before.
    /// When the platform cannot go to the background, Back stays unhandled, as before.
    /// </remarks>
    internal static bool LeaveLikeHome(bool deviceConnected, Func<bool> enterBackground) =>
        deviceConnected && enterBackground();

    /// <summary>
    /// The panel of a button, such as the alarms under the bell, or the open list of a box, such as the rate. A tap
    /// outside closes them too. What the user has typed in the panel stays for the next time.
    /// </summary>
    internal static bool CloseFlyoutIn(Visual view)
    {
        foreach (var control in view.GetVisualDescendants())
        {
            switch (control)
            {
                case Button { Flyout: { IsOpen: true } flyout }: flyout.Hide(); return true;
                case ComboBox { IsDropDownOpen: true } box: box.IsDropDownOpen = false; return true;
            }
        }

        return false;
    }

    /// <summary>Cancels an open confirm overlay, as its CANCEL button and its scrim do.</summary>
    internal static bool Close(ConfirmOverlayViewModel overlay)
    {
        if (!overlay.IsOpen) { return false; }
        overlay.Cancel();
        return true;
    }

    /// <summary>
    /// Profiles: the confirm overlay, then the new or edit drawer. The drawer closes through its
    /// close button's command, which saves an open edit first (#541). When that save fails, the
    /// drawer stays open with the reason, and Back is still handled: the user sees why.
    /// </summary>
    internal static bool Close(ProfilesPaneViewModel profiles)
    {
        if (Close(profiles.ConfirmOverlay)) { return true; }
        if (!profiles.IsDrawerOpen) { return false; }
        profiles.CloseDrawerCommand.Execute(null);
        return true;
    }

    /// <summary>Channels: the channel settings drawer, through its close button's command.</summary>
    internal static bool Close(ChannelsPaneViewModel channels)
    {
        if (!channels.IsSettingsOpen) { return false; }
        channels.CloseSettingsCommand.Execute(null);
        return true;
    }

    /// <summary>
    /// Logged Data, APP LOGS half: the confirm overlay or the choice for a spreadsheet, then an export or a share that runs, through
    /// its Cancel button's command (#1327), then the full-screen session plot, through its Close
    /// button's command.
    /// </summary>
    internal static bool Close(LoggedSessionsMobileViewModel sessions)
    {
        if (Close(sessions.ConfirmOverlay)) { return true; }
        if (sessions.SpreadsheetChoice.IsOpen) { sessions.SpreadsheetChoice.Close(); return true; }
        if (sessions.CanCancelBusy) { sessions.CancelBusyCommand.Execute(null); return true; }
        if (!sessions.IsViewerOpen) { return false; }
        if (sessions.IsPickingComparison)
        {
            sessions.CancelPickComparisonCommand.Execute(null);
            return true;
        }

        sessions.CloseViewerCommand.Execute(null);
        return true;
    }
}
