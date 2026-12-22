using System.Globalization;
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
    /// <summary>
    /// The widest name, in device-independent pixels, that the axis draws in full. The user can give a
    /// channel a name of any length, and the plot must keep its width; the legend has the full name.
    /// </summary>
    public const double MAX_LABEL_WIDTH = 96;

    /// <summary>The widest name as a share of the plot's width, for a phone.</summary>
    private const double MAX_LABEL_SHARE = 0.2;

    /// <summary>The largest and the smallest text size of a name. It gets smaller with the lanes.</summary>
    private const double MAX_FONT_SIZE = 12;
    private const double MIN_FONT_SIZE = 9;

    /// <summary>The lane height, in font sizes, that a name gets where there is room for it.</summary>
    private const double LINE_HEIGHT = 1.25;

    /// <summary>The height of a name, in font sizes, below which two names touch.</summary>
    private const double MIN_LINE_HEIGHT = 1.12;

    private IReadOnlyList<string> _names = [];

    /// <summary>The names as drawn, cut to <see cref="_labelFit"/>.</summary>
    private IReadOnlyList<string> _labels = [];

    /// <summary>The width that <see cref="_labels"/> are cut to and their text size; NaN when the names are new.</summary>
    private (double Width, double FontSize) _labelFit = (double.NaN, double.NaN);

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
        _names = _labels = names;
        _labelFit = (double.NaN, double.NaN);
        IsAxisVisible = names.Count > 0;

        // Lane i is centred on the value i. The axis runs down, so lane 0 is at the top.
        StartPosition = top;
        EndPosition = 0;
        Minimum = -0.5;
        Maximum = Math.Max(1, names.Count) - 0.5;
        ExtraGridlines = [.. Enumerable.Range(0, names.Count).Select(lane => lane - 0.5)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// Sets the text size too, which OxyPlot reads after this. Each lane of 10.1 pixels or more has its
    /// name. Lower ones, such as 16 beside analog channels in a small window, have a name on each second
    /// or third lane, so that none overlap; the legend has them all.
    /// </remarks>
    protected override double CalculateActualInterval(
        double availableSize, double maxIntervalSize, double minIntervalCount, double maxIntervalCount)
    {
        if (availableSize <= 0 || _names.Count == 0)
        {
            return 1;
        }

        var laneHeight = availableSize / _names.Count;
        FontSize = Math.Clamp(laneHeight / LINE_HEIGHT, MIN_FONT_SIZE, MAX_FONT_SIZE);
        return Math.Ceiling(FontSize * MIN_LINE_HEIGHT / laneHeight);
    }

    /// <inheritdoc />
    public override void Measure(IRenderContext rc)
    {
        var width = Math.Min(MAX_LABEL_WIDTH, PlotModel.Width * MAX_LABEL_SHARE);
        if ((width, ActualFontSize) != _labelFit)
        {
            _labels = [.. _names.Select(name => Cut(name, text =>
                rc.MeasureText(text, ActualFont, ActualFontSize, ActualFontWeight).Width <= width))];
            _labelFit = (width, ActualFontSize);
        }

        base.Measure(rc);
    }

    /// <summary>
    /// The name, or its longest start with an ellipsis that <paramref name="fits"/>. The cut is never
    /// inside a character, such as an emoji, a flag or a letter with a separate accent.
    /// </summary>
    internal static string Cut(string name, Func<string, bool> fits)
    {
        if (fits(name))
        {
            return name;
        }

        var characters = new StringInfo(name);
        string Label(int length) => characters.SubstringByTextElements(0, length) + "…";

        // Double the length until it does not fit, then halve the range. The name has no length limit,
        // and one measurement for each character of a long one would stop the user interface.
        var tooLong = 1;
        while (tooLong < characters.LengthInTextElements && fits(Label(tooLong)))
        {
            tooLong *= 2;
        }

        var length = tooLong / 2;
        tooLong = Math.Min(tooLong, characters.LengthInTextElements);
        while (tooLong - length > 1)
        {
            var middle = (length + tooLong) / 2;
            if (fits(Label(middle)))
            {
                length = middle;
            }
            else
            {
                tooLong = middle;
            }
        }

        return length > 0 ? Label(length) : "…";
    }

    /// <inheritdoc />
    protected override string FormatValueOverride(double x)
    {
        var lane = (int)Math.Round(x);
        return lane >= 0 && lane < _labels.Count ? _labels[lane] : string.Empty;
    }
}
