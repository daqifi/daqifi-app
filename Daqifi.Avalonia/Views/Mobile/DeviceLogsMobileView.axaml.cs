// Projected by portomatic from Daqifi.Desktop.View.DeviceLogsView over shared VM Daqifi.Desktop.ViewModels.DeviceLogsViewModel.
//
// SKELETON code-behind for a projected mobile view. The binding contract
// it reproduces is fixed by the projection spec; layout is authored by the
// apply loop from the mobile dialect brief.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Views.Mobile;

public partial class DeviceLogsMobileView : UserControl
{
    /// <summary>Below this the margins of the delete question leave no useful height for its text.</summary>
    private const double ShortPaneHeight = 300;

    /// <summary>The text of the delete question needs this height, or the user cannot read it, not
    /// even with a scroll.</summary>
    private const double MinQuestionTextHeight = 60;

    /// <summary>The result gets at least this height, also when that is all of a small pane.</summary>
    private const double MinOutcomeHeight = 90;

    /// <summary>The same, when the text is below the close button and the heading takes two lines.</summary>
    private const double MinStackedOutcomeHeight = 120;

    /// <summary>Below this the result has smaller margins.</summary>
    private const double NarrowPaneWidth = 240;

    /// <summary>Below this a word of the heading has no room beside the close button.</summary>
    private const double StackedPaneWidth = 200;

    /// <summary>Where the rows start, from the top of this view and without the scroll offset. NaN
    /// when no row shows, and after a change of the size.</summary>
    private double _rowsTop = double.NaN;

    /// <summary>The scroll offset after the last layout. When the page gets higher at the end of the
    /// list, the ScrollViewer corrects its offset itself, before this view sees the change.</summary>
    private double _offset;

    /// <summary>The path of the row whose button the user pressed last.</summary>
    private string? _pressedRow;

    private bool _outcomeShown;
    private Control? _shownPanel;

    public DeviceLogsMobileView()
    {
        InitializeComponent();
        // Refreshes a list that went stale while hidden when it comes back into view (#780).
        ViewVisibility<DeviceLogsViewModel>.Track(this, static (vm, visible) => vm.SetViewVisible(visible));
        SizeChanged += (_, e) =>
        {
            var height = e.NewSize.Height;
            DeleteQuestionCard.Classes.Set("short", height < ShortPaneHeight);
            Outcome.Classes.Set("short", height < ShortPaneHeight);
            Outcome.Classes.Set("narrow", e.NewSize.Width < NarrowPaneWidth);
            var stacked = e.NewSize.Width < StackedPaneWidth;
            Outcome.Classes.Set("stacked", stacked);
            var min = stacked ? MinStackedOutcomeHeight : MinOutcomeHeight;
            Outcome.MaxHeight = Math.Max(0,
                Math.Max(height / 2, Math.Min(height, min)) - Outcome.Margin.Top - Outcome.Margin.Bottom);
            _rowsTop = double.NaN;
        };
        FileRows.AddHandler(Button.ClickEvent, (_, e) =>
            _pressedRow = ((e.Source as Control)?.DataContext as SdCardFile)?.RelativePath);
        // Each question starts at its first line, not where the user scrolled the one before (#1286).
        DeleteQuestion.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) { DeleteQuestionScroll.Offset = default; }
        };
        // So does each result, also when the one before it had the same kind (#1286).
        OutcomeText.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) { OutcomeScroll.Offset = default; }
        };
        LayoutUpdated += (_, _) =>
        {
            ShowQuestionOnlyIfReadable();
            KeepRowsInPlace();
        };
    }

    /// <summary>
    /// Holds the rows at their place on the screen when something above them opens or closes, such as
    /// the result of a delete (#1286, #1347): no button moves under the finger, and a user at the end
    /// of a long list stays there. With no rows there is no place to hold, so a new problem panel
    /// scrolls into view.
    /// </summary>
    private void KeepRowsInPlace()
    {
        var outcomeOpened = Outcome.IsVisible && !_outcomeShown;
        _outcomeShown = Outcome.IsVisible;

        if (!FileRows.IsVisible)
        {
            _rowsTop = double.NaN;
            var panel = new Control[] { NoCardPanel, DeviceBusyPanel, CardErrorPanel }.FirstOrDefault(p => p.IsVisible);
            if (panel is not null && panel != _shownPanel)
            {
                ScrollTo(Math.Min(Math.Max(Page.Offset.Y, EndOf(panel.Bounds)), StartOf(panel.Bounds)));
            }

            _shownPanel = panel;
            return;
        }

        _shownPanel = null;
        var top = Page.Bounds.Top + FileRows.Bounds.Top;
        var offset = double.IsNaN(_rowsTop) || Math.Abs(top - _rowsTop) < 0.5 ? Page.Offset.Y : _offset + top - _rowsTop;
        _rowsTop = top;

        if (outcomeOpened && FileRows.GetRealizedContainers().FirstOrDefault(IsPressedRow) is { } row)
        {
            // The result must not cover the row that it is about. Of a row higher than the page, the
            // end shows, for its buttons are there.
            var bounds = row.Bounds.Translate(new Vector(0, FileRows.Bounds.Top));
            offset = Math.Max(Math.Min(offset, StartOf(bounds)), EndOf(bounds));
        }

        ScrollTo(offset);
        _offset = Page.Offset.Y;
    }

    /// <summary>The offset that puts the start of a part of the page at the top edge.</summary>
    private double StartOf(Rect part) => part.Top + PageContent.Margin.Top;

    /// <summary>The offset that puts the end of a part of the page at the bottom edge.</summary>
    private double EndOf(Rect part) => part.Bottom + PageContent.Margin.Top - Page.Viewport.Height;

    private bool IsPressedRow(Control row) =>
        row.DataContext is SdCardFile file && file.RelativePath == _pressedRow;

    private void ScrollTo(double y)
    {
        y = Math.Clamp(y, 0, Math.Max(0, Page.Extent.Height - Page.Viewport.Height));
        if (Math.Abs(y - Page.Offset.Y) > 0.5) { Page.Offset = new Vector(0, y); }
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
