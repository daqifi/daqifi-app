using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Daqifi.SignalLab.Views;

/// <summary>The limits of a test, and whether the recording passes it.</summary>
public partial class TestView : UserControl
{
    private const double SideWidth = 290;

    /// <summary>With less than this, the verdict is above the rows.</summary>
    private const double WidthForSide = 560;

    /// <summary>With less than this, what was measured is below the limit and not beside it.</summary>
    private const double WidthForOneLine = 560;

    public TestView()
    {
        InitializeComponent();
        ShowWhenWritten(ProblemNote);
        ShowWhenWritten(SavedNote);
    }

    /// <summary>
    /// The panel in Logged Data is low, so the place of these notes, below the button that writes them, is
    /// often out of view: after a save, nothing seemed to happen.
    /// </summary>
    private static void ShowWhenWritten(TextBlock note) => note.PropertyChanged += (_, change) =>
    {
        if (change.Property != TextBlock.TextProperty || string.IsNullOrEmpty(note.Text)) { return; }
        // After the layout, which gives the note its place.
        Dispatcher.UIThread.Post(() => note.BringIntoView(), DispatcherPriority.Background);
    };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        var isOneColumn = Bounds.Width < WidthForSide;
        DockPanel.SetDock(Side, isOneColumn ? Dock.Top : Dock.Left);
        Side.BorderThickness = isOneColumn ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        Side.Width = isOneColumn ? double.NaN : SideWidth;
        Body.HorizontalAlignment = isOneColumn ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        Body.Width = isOneColumn ? double.NaN : Math.Min(Body.MaxWidth, Math.Max(0, Bounds.Width - SideWidth - Body.Margin.Left - Body.Margin.Right));
        Classes.Set("narrow", Bounds.Width - (isOneColumn ? 0 : SideWidth) < WidthForOneLine);
    }
}
