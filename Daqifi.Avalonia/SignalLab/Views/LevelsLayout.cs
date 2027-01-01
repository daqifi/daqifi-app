using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Places two graphs, the line of words between them and a table, in the room that the view has. Where the table has no
/// place beside the graphs or below them, a button in the line changes between the two.
/// </summary>
internal sealed class LevelsLayout
{
    private const double WidthForSide = 620;

    /// <summary>With less, the two graphs would be too low to read, so the first one has all of it.</summary>
    private const double HeightForTrend = 210;

    /// <summary>With less, there is no place for the table below the graphs.</summary>
    private const double HeightForTable = 330;

    private readonly Grid _all;
    private readonly LabPlot _plot;
    private readonly LabPlot _trend;
    private readonly Border _table;
    private readonly Button _choice;
    private readonly double _tableWidth;
    private bool _isTableChosen;

    /// <param name="all">It has the plot, the line, the trend and the table in its four rows, and a column for the table at the right side.</param>
    /// <param name="tableWidth">The width of the table at the right side.</param>
    public LevelsLayout(Control view, Grid all, LabPlot plot, LabPlot trend, Border table, Button choice, double tableWidth)
    {
        (_all, _plot, _trend, _table, _choice, _tableWidth) = (all, plot, trend, table, choice, tableWidth);
        choice.Click += (_, _) =>
        {
            _isTableChosen = !_isTableChosen;
            plot.ForgetPointer();
            Place(view.Bounds.Size);
        };
        view.PropertyChanged += (_, change) =>
        {
            if (change.Property == Visual.BoundsProperty) { Place(view.Bounds.Size); }
            // The finger was there before the user left the tool.
            if (change.Property == Visual.IsVisibleProperty) { plot.ForgetPointer(); }
        };
    }

    private void Place(Size room)
    {
        var isWide = room.Width >= WidthForSide;
        var isBelow = !isWide && room.Height >= HeightForTable;
        _choice.IsVisible = !isWide && !isBelow;
        var isOnlyTable = _choice.IsVisible && _isTableChosen;
        _choice.Content = isOnlyTable ? "GRAPHS" : "TABLE";
        AutomationProperties.SetName(_choice, isOnlyTable ? "Show the graphs" : "Show the table");

        _table.IsVisible = isWide || isBelow || isOnlyTable;
        _table.BorderThickness = isWide ? new Thickness(1, 0, 0, 0) : isBelow ? new Thickness(0, 1, 0, 0) : default;
        _table.Width = isWide ? _tableWidth : double.NaN;
        _table.Height = isBelow ? room.Height * 0.36 : double.NaN;
        Grid.SetColumn(_table, isWide ? 1 : 0);
        Grid.SetColumnSpan(_table, isWide ? 1 : 2);
        Grid.SetRow(_table, isBelow ? 3 : 0);
        Grid.SetRowSpan(_table, isWide ? 4 : 1);

        _plot.IsVisible = !isOnlyTable;
        _trend.IsVisible = !isOnlyTable && (isBelow ? room.Height * 0.64 : room.Height) >= HeightForTrend;
        _all.RowDefinitions[2].Height = _trend.IsVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }
}
