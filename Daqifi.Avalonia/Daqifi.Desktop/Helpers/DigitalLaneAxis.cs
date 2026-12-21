using OxyPlot;
using OxyPlot.Axes;

namespace Daqifi.Desktop.Helpers;

/// <summary>
/// The axis that names the lanes of the digital channels, on the right of the Live Graph, the Logged
/// Data plot and the mobile session plot (issue #1278). It only draws the names and the lines between
/// the lanes: each channel has an axis of its own for its values, see
/// <see cref="Daqifi.Desktop.Logger.PlotModelFactory.LayOutValueAxes"/>.
/// </summary>
public sealed class DigitalLaneAxis : LinearAxis
{
    /// <summary>The most characters of a channel name that fit beside the plot; the legend has the full name.</summary>
    public const int MAX_LABEL_LENGTH = 10;

    /// <summary>The height of a label, in font sizes, below which two labels touch.</summary>
    private const double LABEL_LINE_HEIGHT = 1.25;

    private IReadOnlyList<string> _names = [];

    /// <summary>An axis with no lanes yet, which is hidden.</summary>
    public DigitalLaneAxis()
    {
        Position = AxisPosition.Right;
        TickStyle = TickStyle.None;
        MajorGridlineStyle = LineStyle.None;
        MinorGridlineStyle = LineStyle.None;
        ExtraGridlineStyle = LineStyle.Solid;
        AxisDistance = 5;
        // The wheel and a drag over the lanes must change only the time.
        IsZoomEnabled = false;
        IsPanEnabled = false;
        SetLanes([], 1);
    }

    /// <summary>
    /// Names the lanes, first at the top, in the part of the plot from the bottom up to
    /// <paramref name="top"/> (1 is the full height). With no lanes the axis hides.
    /// </summary>
    public void SetLanes(IReadOnlyList<string> names, double top)
    {
        _names = names;
        IsAxisVisible = names.Count > 0;

        // Lane i is centred on the value i. The axis runs down, so lane 0 is at the top.
        StartPosition = top;
        EndPosition = 0;
        Minimum = -0.5;
        Maximum = Math.Max(1, names.Count) - 0.5;
        ExtraGridlines = [.. Enumerable.Range(0, names.Count).Select(lane => lane - 0.5)];
    }

    /// <inheritdoc />
    /// <remarks>Lanes lower than a label get a label on each second or third lane, so none overlap.</remarks>
    protected override double CalculateActualInterval(
        double availableSize, double maxIntervalSize, double minIntervalCount, double maxIntervalCount) =>
        availableSize > 0
            ? Math.Max(1, Math.Ceiling(ActualFontSize * LABEL_LINE_HEIGHT * _names.Count / availableSize))
            : 1;

    /// <inheritdoc />
    protected override string FormatValueOverride(double x)
    {
        var lane = (int)Math.Round(x);
        if (lane < 0 || lane >= _names.Count)
        {
            return string.Empty;
        }

        var name = _names[lane];
        return name.Length <= MAX_LABEL_LENGTH ? name : string.Concat(name.AsSpan(0, MAX_LABEL_LENGTH - 1), "…");
    }
}
