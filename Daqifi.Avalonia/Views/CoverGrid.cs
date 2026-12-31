using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Desktop.View;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// A <see cref="Grid"/> with pages that open over other pages. While a page covers the others, a screen reader gets
/// only that page.
/// </summary>
/// <remarks>
/// Avalonia gives a screen reader every control that is visible, also one that another control hides. So TalkBack
/// read the list of sessions behind an open session. Set <c>views:CoverGrid.IsCover="True"</c> on a child that
/// covers the ones below it. A <see cref="BusyCover"/> is one without that, and moves the focus itself.
/// When a cover opens, its control with <c>views:CoverGrid.TakesFocus="True"</c> gets the focus, and a screen reader
/// follows it. When the cover closes, the focus goes back.
/// </remarks>
public class CoverGrid : Grid
{
    public static readonly AttachedProperty<bool> IsCoverProperty =
        AvaloniaProperty.RegisterAttached<CoverGrid, Control, bool>("IsCover");

    public static bool GetIsCover(Control child) => child.GetValue(IsCoverProperty);

    public static void SetIsCover(Control child, bool value) => child.SetValue(IsCoverProperty, value);

    public static readonly AttachedProperty<bool> TakesFocusProperty =
        AvaloniaProperty.RegisterAttached<CoverGrid, Control, bool>("TakesFocus");

    public static bool GetTakesFocus(Control control) => control.GetValue(TakesFocusProperty);

    public static void SetTakesFocus(Control control, bool value) => control.SetValue(TakesFocusProperty, value);

    /// <summary>What had the focus when a cover opened.</summary>
    private readonly Dictionary<Control, (Control Control, NavigationMethod Method)> _openers = [];

    static CoverGrid() => IsVisibleProperty.Changed.AddClassHandler<Control>((child, e) =>
    {
        if (GetIsCover(child) && child.Parent is CoverGrid grid) { grid.MoveFocus(child, e.GetNewValue<bool>()); }
    });

    private void MoveFocus(Control cover, bool isOpen)
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager is not { } focus) { return; }

        if (isOpen)
        {
            if (focus.GetFocusedElement() is Control opener) { _openers[cover] = (opener, FocusReturn.MethodFor(opener)); }
            // Later: the bindings of the cover can still have to show its controls.
            Dispatcher.UIThread.Post(() =>
            {
                if (!cover.IsVisible) { return; }
                cover.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => GetTakesFocus(c) && c.IsEffectivelyVisible)
                    ?.Focus(_openers.TryGetValue(cover, out var from) ? from.Method : NavigationMethod.Unspecified);
            });
            return;
        }

        if (!_openers.Remove(cover, out var back)) { return; }
        Dispatcher.UIThread.Post(() =>
        {
            // Not away from a control that got the focus meanwhile, for example of the next page.
            if (focus.GetFocusedElement() is Control { IsEffectivelyVisible: true } now && now is not TopLevel) { return; }
            if (back.Control.IsEffectivelyVisible) { back.Control.Focus(back.Method); }
        });
    }

    protected override Type StyleKeyOverride => typeof(Grid);

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>The children that no visible cover is above.</summary>
    private IEnumerable<Control> Uncovered()
    {
        // As they are drawn: by their ZIndex, and the later one above if it is the same.
        var drawn = Children.Where(c => c.IsVisible).OrderBy(c => c.ZIndex).ToList();
        return drawn.Skip(Math.Max(0, drawn.FindLastIndex(c => GetIsCover(c) || BusyCover.GetIsCover(c) || BusyCover.GetIsQuestion(c))));
    }

    /// <summary>The base class asks again for the children each time that one of them shows or hides.</summary>
    private sealed class Peer(CoverGrid owner) : NoneAutomationPeer(owner)
    {
        protected override IReadOnlyList<AutomationPeer>? GetChildrenCore()
        {
            // A peer of each child, also of one that is hidden: only a child with a peer says when it shows.
            foreach (var child in owner.Children) { GetOrCreate(child); }
            var top = owner.Uncovered().ToHashSet();
            return [.. owner.Children.Where(top.Contains).Select(GetOrCreate)];
        }
    }
}
