using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// The yes/no question over a phone pane, bound to a
/// <see cref="Daqifi.Desktop.ViewModels.ConfirmOverlayViewModel"/>. The text scrolls and the buttons
/// keep their place, so the question works in landscape and in a split screen.
/// </summary>
public partial class ConfirmQuestion : UserControl
{
    /// <summary>Below this the margins of the question leave no useful height for its text.</summary>
    private const double ShortPaneHeight = 300;

    /// <summary>The text needs this height, or the user cannot read it, not even with a scroll.</summary>
    private const double MinTextHeight = 60;

    public ConfirmQuestion()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Card.Classes.Set("short", e.NewSize.Height < ShortPaneHeight);
        // Each question starts at its first line, not where the user scrolled the one before.
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) { TextScroll.Offset = default; }
        };
        LayoutUpdated += (_, _) => ShowOnlyIfReadable();
    }

    /// <summary>
    /// The user can say yes only while the text has room and the buttons are whole. The window can
    /// become too small while the question is open, so this looks at each layout. The card stays in the
    /// layout when it does not show: its size says when there is room again.
    /// </summary>
    private void ShowOnlyIfReadable()
    {
        if (!IsVisible) { return; }

        var shown = Buttons.Children.Where(button => button.IsVisible).ToList();
        var buttonsWidth = Buttons.Orientation == Orientation.Vertical
            ? shown.Max(button => button.DesiredSize.Width)
            : shown.Sum(button => button.DesiredSize.Width) + Buttons.Spacing * (shown.Count - 1);
        // A short text needs less than the least height.
        var textHeight = Math.Min(MinTextHeight, TextScroll.Extent.Height);
        var readable = TextScroll.Bounds.Height >= textHeight - 0.5 && buttonsWidth <= Buttons.Bounds.Width + 0.5;
        Destroy.IsEnabled = Accept.IsEnabled = Alternative.IsEnabled = readable;
        Card.IsHitTestVisible = readable;
        Card.Opacity = readable ? 1 : 0;
        NoRoom.IsVisible = !readable;
    }
}
