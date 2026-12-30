using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// Moves an open popup up while the on-screen keyboard covers it and the user types in it.
/// </summary>
/// <remarks>
/// A popup, such as the alarms of the Live Graph, is above the page and not a part of the shell's content
/// area, so the lift of that area (<see cref="KeyboardInset"/>) does not move its boxes. Avalonia places a popup
/// inside the window, and on Android 15 and later the window does not get smaller for the keyboard.
/// </remarks>
// Downstream-only: upstream has no phone shell.
internal sealed class PopupAboveKeyboard
{
    private OverlayPopupHost? _host;
    private Rect _keyboard;
    private double _safeTop;

    /// <summary>Call this when the keyboard or the focus changed.</summary>
    /// <param name="top">The top level with the popup and the keyboard.</param>
    /// <param name="keyboard">The area that the keyboard covers. Empty when it is closed.</param>
    /// <param name="safeTop">The height of the status bar, which the popup must not go under.</param>
    internal void Update(TopLevel top, Rect keyboard, double safeTop)
    {
        (_keyboard, _safeTop) = (keyboard, safeTop);
        var host = keyboard.Height > 0
            ? (top.FocusManager?.GetFocusedElement() as TextBox)?.FindAncestorOfType<OverlayPopupHost>()
            : null;
        if (host != _host)
        {
            Release();
            _host = host;
            // The popup can also move or grow later: its button moves up with the content area.
            if (host is not null) { host.LayoutUpdated += OnLayoutUpdated; }
        }

        Move();
    }

    /// <summary>Puts the popup back in its place.</summary>
    internal void Release()
    {
        if (_host is null) { return; }
        _host.LayoutUpdated -= OnLayoutUpdated;
        _host.RenderTransform = null;
        _host = null;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => Move();

    private void Move()
    {
        if (_host is not { } host) { return; }
        if (TopLevel.GetTopLevel(host) is not { } top) { Release(); return; }
        if (top.FocusManager?.GetFocusedElement() is not TextBox box
            || box.TranslatePoint(new Point(0, box.Bounds.Height), host) is not { } boxBottom
            || host.GetVisualParent() is not { } layer
            || layer.TranslatePoint(host.Bounds.Position, top) is not { } place) { return; }

        // Bounds is the place that the layout gave it, without the move of this class.
        var lift = KeyboardInset.PopupLift(new Rect(place, host.Bounds.Size), place.Y + boxBottom.Y, _keyboard.Top, _safeTop);
        if (host.RenderTransform is TranslateTransform now && Math.Abs(now.Y + lift) < 0.5) { return; }
        host.RenderTransform = new TranslateTransform(0, -lift);
    }
}
