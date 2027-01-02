using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>A triggered capture of one signal, with its measurements.</summary>
public partial class CaptureView : UserControl
{
    private const double SideWidth = 200;

    /// <summary>A narrower view would have more numbers than plot.</summary>
    private const double WidthForSide = 420;

    /// <summary>
    /// The most of a high view that the measurements take, and they scroll. In a small window or with a large text
    /// they left no room for the plot.
    /// </summary>
    internal const double MostOfTheHeight = 0.45;

    public CaptureView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        var isHigh = Bounds.Width < WidthForSide || Bounds.Height > Bounds.Width * 0.7;
        DockPanel.SetDock(Statistics, isHigh ? Dock.Bottom : Dock.Right);
        Statistics.BorderThickness = isHigh ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
        Statistics.Width = isHigh ? double.NaN : SideWidth;
        Statistics.MaxHeight = isHigh ? Bounds.Height * MostOfTheHeight : double.PositiveInfinity;
        SummaryGrid.Columns = CursorGrid.Columns = isHigh ? 3 : 2;
    }
}
