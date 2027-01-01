using Avalonia;
using Avalonia.Controls.Primitives;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// The open panels of buttons and lists of boxes, such as the alarms under the bell and the rate, so that the Android
/// Back gesture closes the newest one and not the app.
/// </summary>
/// <remarks>
/// On a Galaxy A16 the panel was closed and the app went away on one Back. Avalonia gives the Back key as Escape too, and
/// it closes such a popup itself when the window loses the focus. So a popup that closed a moment before counts as the
/// item that this Back closed.
/// </remarks>
/// <param name="clock">Gives the time. The tests have their own.</param>
// Downstream-only: upstream has no phone shell.
internal sealed class OpenPopups(TimeProvider clock) : IDisposable
{
    /// <summary>From the press of the Back button to its release, with some room.</summary>
    internal static readonly TimeSpan SamePress = TimeSpan.FromMilliseconds(600);

    private readonly List<Popup> _open = [];
    private IDisposable? _subscription;
    private long? _closedAt;

    /// <summary>Starts to follow the popups of the app.</summary>
    internal void Attach() => _subscription ??= Popup.IsOpenProperty.Changed.AddClassHandler<Popup>((popup, e) =>
    {
        if (e.NewValue is true)
        {
            // A tooltip does not close with a tap outside, and Back is not for it.
            if (!popup.IsLightDismissEnabled || _open.Contains(popup)) { return; }
            _open.Add(popup);

            // The next Back is for this one, not for one that closed before it opened.
            _closedAt = null;
        }
        else if (_open.Remove(popup)) { _closedAt = clock.GetTimestamp(); }
    });

    /// <summary>Closes the newest popup, as a tap outside does. What the user has typed in it stays for the next time.</summary>
    /// <returns>True when a popup closed now, or a moment ago.</returns>
    internal bool CloseNewest()
    {
        // First the one that Avalonia closed on this press: a list in a panel must not take the panel with it.
        var isUsedUp = _closedAt is { } at && clock.GetElapsedTime(at) < SamePress;
        if (!isUsedUp && _open.Count > 0)
        {
            _open[^1].Close();
            isUsedUp = true;
        }

        _closedAt = null;
        return isUsedUp;
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
        _open.Clear();
        _closedAt = null;
    }
}
