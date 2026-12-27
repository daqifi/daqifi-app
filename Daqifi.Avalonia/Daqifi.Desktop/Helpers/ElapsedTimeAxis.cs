using OxyPlot;
using OxyPlot.Axes;

namespace Daqifi.Desktop.Helpers;

/// <summary>What the time axis labels read (issue #499).</summary>
public enum TimeLabelMode
{
    /// <summary>Time before the newest sample: <c>-0:10</c> … <c>0:00</c>. The labels hold still while live.</summary>
    TimeAgo,

    /// <summary>Time since the stream started: <c>0:00</c>, <c>0:05</c> …</summary>
    Elapsed,

    /// <summary>The PC's time of day: <c>14:03:20</c> …</summary>
    Clock
}

/// <summary>
/// The horizontal time axis of the Live Graph and the Logged Data plot. X is milliseconds since the
/// first sample, as before; the labels read as a clock (<c>0:00</c> … <c>16:40</c>, or
/// <c>0:00:00</c> … <c>10:00:00</c> once the range reaches an hour) on clock-friendly tick spacings,
/// and the title names the format in use: <c>Elapsed time (m:ss)</c> or <c>Elapsed time (h:mm:ss)</c>.
/// </summary>
/// <remarks>
/// <para>Issue #585: a plain <c>LinearAxis</c> labelled these values <c>2e+06 … 3.6e+07</c> for any
/// session or stream longer than about 17 minutes. The arithmetic lives in
/// <see cref="ElapsedTimeFormat"/>; this class only wires it into OxyPlot's layout pass.</para>
/// <para>Both <c>PlotModelFactory</c> and <c>PlotLogger</c> build their time axis from this one type,
/// so the two plots cannot disagree on how time reads.</para>
/// </remarks>
public sealed class ElapsedTimeAxis : LinearAxis
{
    public const string TITLE = "Elapsed time";
    public const string MINUTES_UNIT = "m:ss";
    public const string HOURS_UNIT = "h:mm:ss";

    /// <summary>
    /// The range drawn before there is any data: one minute, so an empty frame reads
    /// <c>0:00 … 1:00</c> rather than OxyPlot's default 0 to 100, which here would be a tenth of a
    /// second.
    /// </summary>
    public const double EMPTY_RANGE_MS = ElapsedTimeFormat.MS_PER_MINUTE;

    /// <summary>
    /// The narrowest window a zoom can reach: 1 µs, twenty times finer than the 50 µs between samples
    /// of a 20 kHz recording, so single samples stay inspectable. At this width the axis still draws
    /// ticks 0.1 µs apart (<see cref="ElapsedTimeFormat.FINEST_STEP_MS"/>), the timestamp resolution,
    /// so the labels always differ from each other.
    /// </summary>
    public const double MINIMUM_RANGE_MS = 0.001;

    public ElapsedTimeAxis()
    {
        Position = AxisPosition.Bottom;
        TickStyle = TickStyle.None;
        MajorGridlineStyle = LineStyle.Solid;
        MinorGridlineStyle = LineStyle.Solid;
        TitleFontSize = 12;
        TitleFontWeight = FontWeights.Bold;
        Title = TITLE;
        TitleFormatString = "{0} ({1})";
        Unit = MINUTES_UNIT;
        // The default 4 px left the title touching the label above it.
        AxisTitleDistance = 8;
        MinimumRange = MINIMUM_RANGE_MS;
        // A clock label (10:00:00) is wider than the number it replaces; 80 px per interval keeps a
        // gap between neighbours at the plot's narrowest (the 720 px minimum window).
        IntervalLength = 80;
    }

    /// <summary>The title in <see cref="TimeLabelMode.TimeAgo"/>: labels count back from the newest sample.</summary>
    public const string TIME_AGO_TITLE = "Time ago";

    /// <summary>The title in <see cref="TimeLabelMode.Clock"/>: labels are the PC's time of day.</summary>
    public const string CLOCK_TITLE = "Time of day";

    /// <summary>The Live Graph's title in Sweep mode (issue #499): labels count from the left edge, 0 to the window.</summary>
    public const string SWEEP_TITLE = "Time in sweep";

    private TimeLabelMode _labelMode = TimeLabelMode.Elapsed;

    /// <summary>
    /// What the labels read (issue #499). X itself is always milliseconds since the first sample;
    /// only the labels, the ticks and the title follow the mode. The Logged Data plot keeps
    /// <see cref="TimeLabelMode.Elapsed"/>.
    /// </summary>
    public TimeLabelMode LabelMode
    {
        get => _labelMode;
        set
        {
            _labelMode = value;
            Title = value switch
            {
                TimeLabelMode.TimeAgo => TIME_AGO_TITLE,
                TimeLabelMode.Clock => CLOCK_TITLE,
                _ => TITLE
            };
        }
    }

    /// <summary>
    /// Added to X to get the value a label shows, in milliseconds: minus the newest X for
    /// <see cref="TimeLabelMode.TimeAgo"/>, the time of day of X = 0 for
    /// <see cref="TimeLabelMode.Clock"/>, and 0 for <see cref="TimeLabelMode.Elapsed"/>. The ticks
    /// land on round values of the label, so in Time ago they hold still while the data scrolls.
    /// </summary>
    public double LabelOffsetMs { get; set; }

    /// <summary>The value the label shows for <paramref name="x"/>; a time of day wraps at midnight.</summary>
    private double LabelValue(double x)
    {
        var value = x + LabelOffsetMs;
        if (_labelMode != TimeLabelMode.Clock)
        {
            return value;
        }

        value %= ElapsedTimeFormat.MS_PER_DAY;
        return value < 0 ? value + ElapsedTimeFormat.MS_PER_DAY : value;
    }

    /// <inheritdoc />
    /// <remarks>Also settles the title's unit for this layout pass, since both depend on the same
    /// visible range and OxyPlot calls this once per pass, before any label is drawn.</remarks>
    protected override double CalculateActualInterval(
        double availableSize, double maxIntervalSize, double minIntervalCount, double maxIntervalCount)
    {
        Unit = _labelMode == TimeLabelMode.Clock
               || ElapsedTimeFormat.NeedsHours(ActualMinimum + LabelOffsetMs, ActualMaximum + LabelOffsetMs)
            ? HOURS_UNIT
            : MINUTES_UNIT;
        return ElapsedTimeFormat.ChooseMajorStep(
            ActualMaximum - ActualMinimum, availableSize, maxIntervalSize, maxIntervalCount);
    }

    /// <inheritdoc />
    protected override double CalculateMinorInterval(double majorInterval) =>
        ElapsedTimeFormat.MinorStepFor(majorInterval);

    /// <inheritdoc />
    /// <remarks>With no offset, OxyPlot's own ticks are already whole multiples of the step.</remarks>
    public override void GetTickValues(
        out IList<double> majorLabelValues, out IList<double> majorTickValues, out IList<double> minorTickValues)
    {
        if (LabelOffsetMs == 0)
        {
            base.GetTickValues(out majorLabelValues, out majorTickValues, out minorTickValues);
            return;
        }

        majorTickValues = ElapsedTimeFormat.TickValues(ClipMinimum, ClipMaximum, ActualMajorStep, LabelOffsetMs);
        minorTickValues = ElapsedTimeFormat.TickValues(
            ClipMinimum, ClipMaximum, ActualMinorStep, LabelOffsetMs, skipMultiplesOf: ActualMajorStep);
        majorLabelValues = majorTickValues;
    }

    /// <inheritdoc />
    protected override string FormatValueOverride(double x) =>
        ElapsedTimeFormat.Format(LabelValue(x), ActualMajorStep, Unit == HOURS_UNIT, ActualCulture);

    /// <summary>
    /// The value the hover tracker shows for <paramref name="x"/>: the instant to the millisecond or
    /// finer when the sample has it (see <see cref="ElapsedTimeFormat.FormatPrecise"/>), already written as a clock reading (so a tracker format uses it as <c>{2}</c>, with no
    /// numeric format).
    /// </summary>
    public override object GetValue(double x) =>
        ElapsedTimeFormat.FormatPrecise(
            LabelValue(x), ActualCulture, alwaysShowHours: _labelMode == TimeLabelMode.Clock, TrackerSampleIntervalMs);

    /// <summary>
    /// The time between two samples of the plotted session, in milliseconds, when it is known: the
    /// tracker then rounds its time to that resolution (issue #1193). NaN (the default) shows every
    /// digit of the timestamp. The session plots set it from the stored sample rate
    /// (<c>PlotModelFactory.SetTrackerSampleRate</c>); the Live Graph sets it from the samples (#1211).
    /// </summary>
    public double TrackerSampleIntervalMs { get; set; } = double.NaN;

    /// <inheritdoc />
    protected override double CalculateActualMaximum() =>
        double.IsNaN(DataMaximum) ? EMPTY_RANGE_MS : base.CalculateActualMaximum();

    /// <inheritdoc />
    protected override double CalculateActualMinimum() =>
        double.IsNaN(DataMinimum) ? 0 : base.CalculateActualMinimum();
}
