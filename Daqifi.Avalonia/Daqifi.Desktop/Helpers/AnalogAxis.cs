using System.Globalization;
using OxyPlot;
using OxyPlot.Axes;

namespace Daqifi.Desktop.Helpers;

/// <summary>
/// The analog (volts) Y axis of the Live Graph, the Logged Data plot and the mobile session plot. Each
/// label carries exactly the decimals that the tick spacing needs, so two ticks never share a label
/// and all labels on the axis have the same number of decimals (<c>0.0100, 0.0105 … 0.0125</c>).
/// </summary>
/// <remarks>
/// Issue #781: a fixed <c>StringFormat = "0.###"</c> rounded ticks 0.5 mV apart to three decimals, so a
/// signal between 10.0 mV and 12.5 mV read <c>0.012, 0.012, 0.011, 0.011, 0.01</c>.
/// </remarks>
public sealed class AnalogAxis : LinearAxis
{
    /// <summary>The most decimals a label carries (the limit of <see cref="Math.Round(double, int)"/>).</summary>
    public const int MAX_DECIMALS = 15;

    /// <summary>The format used when there is no valid tick spacing yet (before the first layout).</summary>
    private const string FALLBACK_FORMAT = "0.####";

    /// <summary>The fewest major ticks that must stay visible for the axis to show a scale.</summary>
    public const int MIN_VISIBLE_TICKS = 2;

    /// <summary>
    /// The tick spacing the axis prefers not to go below (the Live Graph's "Y-axis decimals" sets it
    /// to <c>10^-decimals</c>), or 0 for none. It gives way to the automatic spacing when it would
    /// leave fewer than <see cref="MIN_VISIBLE_TICKS"/> ticks in view, so a zoom between two of its
    /// multiples still shows a scale. See <see cref="ChooseStep"/>.
    /// </summary>
    public double PreferredMinimumStep { get; set; }

    /// <summary>
    /// The Live Graph's <see cref="MinimumAutoSpan"/>, in volts: about 80 ADC steps of a Nyquist 1
    /// (5 V / 4096), so the noise of a quiet input draws as a thin band (issue #861).
    /// </summary>
    public const double LIVE_MINIMUM_SPAN = 0.1;

    /// <summary>
    /// The smallest span the axis shows while it fits itself to the data, centred on the data, or 0
    /// for none. A zoom, a pan or a fixed <see cref="Axis.Minimum"/>/<see cref="Axis.Maximum"/> is not
    /// limited by it, unlike <see cref="Axis.MinimumRange"/>, so the user can still zoom in below it.
    /// </summary>
    /// <remarks>
    /// Issue #861: without a floor, an unconnected input that moves between three ADC steps (about
    /// 4 mV) filled the whole Live Graph and looked like a loud signal.
    /// </remarks>
    public double MinimumAutoSpan { get; set; }

    /// <inheritdoc />
    protected override double CalculateActualInterval(
        double availableSize, double maxIntervalSize, double minIntervalCount, double maxIntervalCount) =>
        ChooseStep(
            base.CalculateActualInterval(availableSize, maxIntervalSize, minIntervalCount, maxIntervalCount),
            PreferredMinimumStep, ActualMinimum, ActualMaximum);

    /// <inheritdoc />
    protected override void CoerceActualMaxMin()
    {
        base.CoerceActualMaxMin();

        var fitsData = double.IsNaN(ViewMinimum) && double.IsNaN(ViewMaximum)
            && double.IsNaN(Minimum) && double.IsNaN(Maximum);
        if (fitsData && ActualMaximum - ActualMinimum < MinimumAutoSpan)
        {
            var centre = (ActualMinimum + ActualMaximum) / 2;
            ActualMinimum = centre - MinimumAutoSpan / 2;
            ActualMaximum = centre + MinimumAutoSpan / 2;
        }
    }

    /// <summary>The height of one tick label, from the last <see cref="Measure"/>; 0 before the first.</summary>
    private double _labelHeight;

    /// <inheritdoc />
    /// <remarks>OxyPlot measures the axes after it sets the transform and before it draws the labels,
    /// so the label height is known when <see cref="FormatValueOverride"/> runs for the render.</remarks>
    public override void Measure(IRenderContext rc)
    {
        _labelHeight = rc.MeasureText("0", ActualFont, ActualFontSize, ActualFontWeight).Height;
        base.Measure(rc);
    }

    /// <inheritdoc />
    /// <remarks>A tick too near the bottom of the plot gets no label (its grid line stays), see
    /// <see cref="LabelReachesBelowPlot"/>.</remarks>
    protected override string FormatValueOverride(double x) =>
        IsVertical() && LabelReachesBelowPlot(Transform(x), Math.Max(ScreenMin.Y, ScreenMax.Y), _labelHeight)
            ? string.Empty
            : Format(x, ActualMajorStep, ActualCulture);

    /// <summary>
    /// True when a label of height <paramref name="labelHeight"/>, centred on the screen position
    /// <paramref name="labelY"/>, reaches below the bottom edge of the plot, <paramref name="plotBottom"/>.
    /// </summary>
    /// <remarks>
    /// Issue #1153: OxyPlot centres each label on its tick. When the bottom of the range is a tick
    /// (a ±1 V sine pads to -1.2 to 1.2), half of the label "-1.2" was below the plot, in the band
    /// of the time labels, and it touched "-0:10".
    /// </remarks>
    public static bool LabelReachesBelowPlot(double labelY, double plotBottom, double labelHeight) =>
        plotBottom - labelY < labelHeight / 2;

    /// <summary>The gap, in device-independent pixels, between the title and the widest tick label.</summary>
    public const double TITLE_GAP = 4;

    /// <summary>Sets <see cref="Axis.AxisTitleDistance"/> so the title stays <see cref="TITLE_GAP"/> clear of the labels.</summary>
    /// <remarks>
    /// Issue #872: OxyPlot draws the title of a left axis <see cref="OxyPlot.PlotModel.AxisTierDistance"/>
    /// (4 by default) inside the margin it measures for it, so the default <see cref="Axis.AxisTitleDistance"/>
    /// of 4 left no gap at all, whatever the label width: "Analog (V)" ran into the label <c>0.010</c>.
    /// </remarks>
    public AnalogAxis()
    {
        AxisTitleDistance = TITLE_GAP + 4;
        // Above digital lanes in a small window the axis is shorter than its title (issue #1278). The
        // margin beside the lanes is empty, so the title can use it.
        ClipTitle = false;
    }

    /// <summary>A new axis with the look and the limits of this one, for another plot above the same time axis.</summary>
    internal AnalogAxis Another(string key)
    {
        var axis = new AnalogAxis
        {
            Key = key,
            Position = Position,
            Title = Title,
            TitleFontSize = TitleFontSize,
            TitleFontWeight = TitleFontWeight,
            TickStyle = TickStyle,
            MajorGridlineStyle = MajorGridlineStyle,
            MinorGridlineStyle = MinorGridlineStyle,
            MajorGridlineThickness = MajorGridlineThickness,
            MinorGridlineThickness = MinorGridlineThickness,
            MinimumPadding = MinimumPadding,
            MaximumPadding = MaximumPadding,
            PreferredMinimumStep = PreferredMinimumStep,
            MinimumAutoSpan = MinimumAutoSpan,
            AxisDistance = AxisDistance,
        };
        OxyPlotDarkTheme.ApplyTo(axis);
        return axis;
    }

    /// <summary>
    /// The major step for the visible range <paramref name="minimum"/> to <paramref name="maximum"/>:
    /// <paramref name="preferredMinimumStep"/> when it is coarser than <paramref name="automaticStep"/>
    /// and still puts at least <see cref="MIN_VISIBLE_TICKS"/> ticks in view, else the automatic step.
    /// </summary>
    public static double ChooseStep(double automaticStep, double preferredMinimumStep, double minimum, double maximum)
    {
        if (!(preferredMinimumStep > automaticStep))
        {
            return automaticStep;
        }

        // The multiples of the step inside the range, with a little slack for binary noise at the ends.
        var first = Math.Ceiling(minimum / preferredMinimumStep - 1e-9);
        var last = Math.Floor(maximum / preferredMinimumStep + 1e-9);
        return last - first + 1 >= MIN_VISIBLE_TICKS ? preferredMinimumStep : automaticStep;
    }

    /// <summary>
    /// The fewest decimals that write every multiple of <paramref name="step"/> exactly: 1 for 0.5,
    /// 2 for 0.05, 4 for 0.0005, 0 for 1 or more.
    /// </summary>
    public static int DecimalsFor(double step)
    {
        if (!double.IsFinite(step) || step <= 0)
        {
            return 0;
        }

        for (var decimals = 0; decimals < MAX_DECIMALS; decimals++)
        {
            var scaled = step * Math.Pow(10, decimals);
            // A relative tolerance absorbs binary noise such as 0.0005 * 10^4 = 5.000000000000001.
            if (Math.Abs(scaled - Math.Round(scaled)) <= 1e-9 * scaled)
            {
                return decimals;
            }
        }

        return MAX_DECIMALS;
    }

    /// <summary>
    /// Writes the tick value <paramref name="value"/> with the decimals that <paramref name="step"/>
    /// needs (see <see cref="DecimalsFor"/>). A value that rounds to zero reads <c>0</c>, never
    /// <c>-0</c>.
    /// </summary>
    public static string Format(double value, double step, IFormatProvider culture)
    {
        if (!double.IsFinite(step) || step <= 0)
        {
            return value.ToString(FALLBACK_FORMAT, culture);
        }

        var decimals = DecimalsFor(step);
        // Adding 0.0 turns -0 into 0, so float noise just below zero does not print "-0.000".
        var rounded = Math.Round(value, decimals) + 0.0;
        return rounded.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), culture);
    }
}
