using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Daqifi.Desktop.View;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// A <see cref="Grid"/> with pages that open over other pages. While a page covers the others, a screen reader gets
/// only that page.
/// </summary>
/// <remarks>
/// Avalonia gives a screen reader every control that is visible, also one that another control hides. So TalkBack
/// read the list of sessions behind an open session. Set <c>views:CoverGrid.IsCover="True"</c> on a child that
/// covers the ones below it. A <see cref="BusyCover"/> is one without that.
/// </remarks>
public class CoverGrid : Grid
{
    public static readonly AttachedProperty<bool> IsCoverProperty =
        AvaloniaProperty.RegisterAttached<CoverGrid, Control, bool>("IsCover");

    public static bool GetIsCover(Control child) => child.GetValue(IsCoverProperty);

    public static void SetIsCover(Control child, bool value) => child.SetValue(IsCoverProperty, value);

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
