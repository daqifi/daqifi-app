// Projected by portomatic from Daqifi.Desktop.View.DeviceLogsView over shared VM Daqifi.Desktop.ViewModels.DeviceLogsViewModel.
//
// SKELETON code-behind for a projected mobile view. The binding contract
// it reproduces is fixed by the projection spec; layout is authored by the
// apply loop from the mobile dialect brief.
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Daqifi.Desktop.View;

namespace Daqifi.Avalonia.Views.Mobile;

public partial class DeviceLogsMobileView : UserControl
{
    /// <summary>Below this the margins of the delete question leave no useful height for its text.</summary>
    private const double ShortPaneHeight = 300;

    /// <summary>The text of the delete question needs this height, or the user cannot read it, not
    /// even with a scroll.</summary>
    private const double MinQuestionTextHeight = 60;

    public DeviceLogsMobileView()
    {
        InitializeComponent();
        // Refreshes a list that went stale while hidden when it comes back into view (#780).
        DeviceLogsVisibility.Track(this);
        SizeChanged += (_, e) => DeleteQuestionCard.Classes.Set("short", e.NewSize.Height < ShortPaneHeight);
        // Each question starts at its first line, not where the user scrolled the one before (#1286).
        DeleteQuestion.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) { DeleteQuestionScroll.Offset = default; }
        };
        LayoutUpdated += (_, _) => ShowQuestionOnlyIfReadable();
    }

    /// <summary>
    /// A delete is final, so DELETE is on only while the user can read what it deletes (#1286). The
    /// window can become too small while the question is open, so this looks at each layout. The card
    /// stays in the layout when it does not show: its size says when there is room again.
    /// </summary>
    private void ShowQuestionOnlyIfReadable()
    {
        if (!DeleteQuestion.IsVisible) { return; }

        var buttonsWidth = DeleteQuestionButtons.Children.Sum(button => button.DesiredSize.Width) + DeleteQuestionButtons.Spacing;
        var readable = DeleteQuestionScroll.Bounds.Height >= MinQuestionTextHeight
                       && buttonsWidth <= DeleteQuestionButtons.Bounds.Width + 0.5;
        ConfirmDeleteButton.IsEnabled = readable;
        DeleteQuestionCard.IsHitTestVisible = readable;
        DeleteQuestionCard.Opacity = readable ? 1 : 0;
        DeleteQuestionNoRoom.IsVisible = !readable;
    }
}
