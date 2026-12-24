using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The histogram and the statistics of one signal.</summary>
public partial class HistogramView : UserControl
{
    private const double SideWidth = 200;

    /// <summary>A narrower view would have more statistics than histogram.</summary>
    private const double WidthForSide = 420;

    public HistogramView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        var isHigh = Bounds.Width < WidthForSide || Bounds.Height > Bounds.Width * 0.7;
        DockPanel.SetDock(Statistics, isHigh ? Dock.Bottom : Dock.Right);
        Statistics.BorderThickness = isHigh ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
        Statistics.Width = isHigh ? double.NaN : SideWidth;
        StatisticsGrid.Columns = isHigh ? 3 : 2;
    }
}
