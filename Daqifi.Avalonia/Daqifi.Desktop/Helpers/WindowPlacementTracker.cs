using Avalonia;
using Avalonia.Controls;

namespace Daqifi.Desktop.Helpers;

/// <summary>
/// What the main window saves as its placement while it is open: the last normal bounds, and whether
/// it is maximized. A minimized or full-screen window changes neither.
/// </summary>
internal sealed class WindowPlacementTracker
{
    internal PixelPoint NormalPosition { get; private set; }

    internal Size NormalSize { get; private set; }

    internal bool IsMaximized { get; private set; }

    /// <summary>
    /// The window was maximized when it last closed, and it is not maximized yet (#1311). Until it
    /// is, it shows at its normal size, and that is not a choice of the user: nothing is recorded.
    /// </summary>
    internal bool IsMaximizePending { get; private set; }

    /// <summary>Sets the normal bounds that the window opens at.</summary>
    internal void SetNormalBounds(PixelPoint position, Size size)
    {
        NormalPosition = position;
        NormalSize = size;
    }

    /// <summary>The window was maximized when it last closed.</summary>
    /// <param name="isPending">The state is applied later, after the window shows.</param>
    internal void RestoreMaximized(bool isPending)
    {
        IsMaximized = true;
        IsMaximizePending = isPending;
    }

    /// <summary>
    /// Ends the wait when the window is maximized or full screen. Call it on the change itself, so
    /// that a restore immediately after it counts as the user's.
    /// </summary>
    internal void OnWindowStateChanged(WindowState state)
    {
        if (state is WindowState.Maximized or WindowState.FullScreen) { StopWaitingForMaximize(); }
    }

    /// <summary>Ends the wait: from now on, what the window is gets recorded.</summary>
    internal void StopWaitingForMaximize() => IsMaximizePending = false;

    /// <summary>Records the bounds while the window is in its normal state; otherwise keeps the last ones.</summary>
    internal void Capture(WindowState state, PixelPoint position, Size size)
    {
        if (IsMaximizePending) { return; }
        if (state == WindowState.Normal)
        {
            SetNormalBounds(position, size);
            IsMaximized = false;
        }
        else if (state == WindowState.Maximized)
        {
            IsMaximized = true;
        }
    }
}
