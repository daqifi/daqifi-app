using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Two rules for every tooltip in the app: it never takes the pointer, and it never opens on top
/// of it (#1460).
///
/// Avalonia opens a tooltip 20 px below the pointer. Where there is no space below, it flips the
/// tooltip up, but it adds the same 20 px down again. A tooltip of one line is 29 px high, so it
/// covers the pointer. On the desktop a tooltip is a window of its own, and that window took the
/// click: a button near the lower edge of the screen did nothing after its tooltip opened.
///
/// The rules apply to each control that opens a tooltip, so a new one needs nothing. The cost is that
/// a tooltip cannot hold a control to click. The app has none.
/// </summary>
internal static class ToolTipRules
{
    /// <summary>Clear of the arrow of the pointer, which points up. The same as Avalonia's default.</summary>
    internal const double GapBelow = 20;

    internal const double GapAbove = 4;

    // In screen pixels, because one tooltip can belong to the main window and the next one to a dialog.
    private static PixelPoint? _pointer;

    static ToolTipRules()
    {
        // The popup that a tooltip makes for itself is private, but it is the tooltip's parent. The
        // popup hands this value to the platform (X11, Windows and macOS), which then sends the
        // pointer to the window below.
        StyledElement.ParentProperty.Changed.AddClassHandler<ToolTip>((tip, _) =>
        {
            if (tip.Parent is Popup popup) { popup.IsHitTestVisible = false; }
        });

        // Avalonia knows the pointer position but does not give it to a placement callback.
        InputElement.PointerMovedEvent.AddClassHandler<TopLevel>(
            (top, e) => _pointer = top.PointToScreen(e.GetPosition(top)),
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        // The event comes on the control just before its tooltip opens. The defaults of these two
        // properties are fixed: Avalonia refuses an override for Control.
        ToolTip.ToolTipOpeningEvent.AddClassHandler<Control>((control, _) =>
        {
            control.SetCurrentValue(ToolTip.CustomPopupPlacementCallbackProperty, Place);
            control.SetCurrentValue(ToolTip.PlacementProperty, PlacementMode.Custom);
        });
    }

    /// <summary>Applies the rules. A second call does nothing.</summary>
    public static void Apply()
    {
        // The static constructor did the work.
    }

    /// <summary>
    /// Puts the tooltip below a rectangle that holds the pointer and the two gaps. A flip then puts
    /// it above that rectangle.
    /// </summary>
    private static void Place(CustomPopupPlacement placement)
    {
        // Without a pointer on the control, the tooltip stays clear of the whole control.
        if (_pointer is { } onScreen
            && TopLevel.GetTopLevel(placement.Target) is { } top
            && top.PointToClient(onScreen) is var pointer
            && placement.AnchorRectangle.Contains(pointer))
        {
            placement.AnchorRectangle = new Rect(pointer.X, pointer.Y - GapAbove, 1, GapAbove + GapBelow);
        }

        placement.Anchor = PopupAnchor.BottomLeft;
        placement.Gravity = PopupGravity.BottomRight;
        placement.Offset = default;
    }
}
