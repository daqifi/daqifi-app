using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The levels of a recorded signal in bands of frequencies.</summary>
public partial class BandsView : UserControl
{
    private const double TableWidth = 290;
    private const double WidthForSide = 620;

    /// <summary>With less, the two pictures would be too low to read, so the bars have all of it.</summary>
    private const double HeightForTrend = 210;

    /// <summary>With less, there is no place for the table below the pictures.</summary>
    private const double HeightForTable = 330;

    public BandsView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        var isWide = Bounds.Width >= WidthForSide;
        DockPanel.SetDock(Table, isWide ? Dock.Right : Dock.Bottom);
        Table.BorderThickness = isWide ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
        Table.Width = isWide ? TableWidth : double.NaN;
        Table.Height = isWide ? double.NaN : Bounds.Height * 0.36;
        Table.IsVisible = isWide || Bounds.Height >= HeightForTable;
        var room = Table.IsVisible && !isWide ? Bounds.Height * 0.64 : Bounds.Height;
        Trend.IsVisible = TrendTitle.IsVisible = room >= HeightForTrend;
        Pictures.RowDefinitions[2].Height = Trend.IsVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }
}
