using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>Places a table and two pictures above each other, in the room that there is.</summary>
internal static class LevelsLayout
{
    private const double WidthForSide = 620;

    /// <summary>With less, the two pictures would be too low to read, so the first one has all of it.</summary>
    private const double HeightForTrend = 210;

    /// <summary>With less, there is no place for the table below the pictures.</summary>
    private const double HeightForTable = 330;

    /// <param name="width">The width of the table at the right side.</param>
    public static void Place(Size room, Border table, double width, Grid pictures, Control title, Control trend)
    {
        var isWide = room.Width >= WidthForSide;
        DockPanel.SetDock(table, isWide ? Dock.Right : Dock.Bottom);
        table.BorderThickness = isWide ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
        table.Width = isWide ? width : double.NaN;
        table.Height = isWide ? double.NaN : room.Height * 0.36;
        table.IsVisible = isWide || room.Height >= HeightForTable;
        var height = table.IsVisible && !isWide ? room.Height * 0.64 : room.Height;
        trend.IsVisible = title.IsVisible = height >= HeightForTrend;
        pictures.RowDefinitions[2].Height = trend.IsVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }
}
