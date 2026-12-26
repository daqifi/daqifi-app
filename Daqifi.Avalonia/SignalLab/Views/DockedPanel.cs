using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Daqifi.SignalLab.Views;

/// <summary>A panel in a row of a grid, below a plot. The user drags its top edge to change the height.</summary>
public abstract class DockedPanel : UserControl
{
    private const double LeastHeight = 150;

    /// <summary>The height that the panel leaves for the plot.</summary>
    private const double LeastPlotHeight = 140;

    private double _wantedHeight = 280;
    private double _room = double.PositiveInfinity;

    protected DockedPanel() => LayoutUpdated += (_, _) =>
    {
        // The other rows of the grid can change while this one does not.
        if (!IsVisible || Math.Abs(Room() - _room) < 1) { return; }
        _room = Room();
        InvalidateMeasure();
    };

    protected void DragFrom(Thumb topEdge) => topEdge.DragDelta += (_, e) =>
    {
        _wantedHeight = Fit(Bounds.Height - e.Vector.Y);
        InvalidateMeasure();
    };

    // The row has no height of its own, so the panel says how high it is: what the user chose, or less in a
    // small window, so the plot always keeps some room.
    protected override Size MeasureOverride(Size availableSize)
    {
        var height = Fit(_wantedHeight);
        base.MeasureOverride(new Size(availableSize.Width, height));
        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, height);
    }

    /// <summary>
    /// The room for the name of a channel in the header of a panel. It is small at each width where the header
    /// gets more in it, because the buttons after the name must not go out of the panel.
    /// </summary>
    protected static double RoomForName(double width, params ReadOnlySpan<double> widthsOfMore)
    {
        const double least = 90, most = 180;
        var spare = width;
        foreach (var step in widthsOfMore) { spare = width >= step ? width - step : spare; }
        return width < widthsOfMore[0] ? least : Math.Min(least + spare, most);
    }

    private double Fit(double height) => Math.Clamp(height, LeastHeight, Math.Max(LeastHeight, Room()));

    /// <summary>The height that the plot and the other rows do not need.</summary>
    private double Room()
    {
        if (Parent is not Control { Bounds.Height: > 0 and var height }) { return _wantedHeight; }
        var others = Parent is Grid grid
            ? grid.RowDefinitions.Where((row, n) => row.Height.IsAuto && n != Grid.GetRow(this)).Sum(row => row.ActualHeight)
            : 0;
        return height - others - LeastPlotHeight;
    }
}
