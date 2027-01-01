using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Minimal live strip-chart: overlays each channel's rolling buffer as an auto-scaled polyline, with
/// a shared value axis, a time axis in seconds since the stream started, and a legend strip that
/// shows each channel's latest value. Each digital input has a lane of its own below the polylines,
/// with its name, as on the desktop (#1313, <see cref="DigitalLanes"/>). Driven by a render timer
/// (see <c>MobileShellView</c>) so the redraw rate is decoupled from the sample rate. A drag, a pinch
/// or a long press holds the drawn window for a closer look (#1230, see LivePlot.Touch.cs).
/// </summary>
public sealed partial class LivePlot : Control
{
    /// <summary>The unit of an unscaled analog input.</summary>
    private const string VoltsUnit = "V";

    /// <summary>The share of the data's span added above and below it (#796).</summary>
    private const double RangePadding = 0.05;

    private const double Inset = 6;
    private const double LegendTop = 5;
    private const double LegendLineHeight = 18;
    private const double LegendColumnGap = 16;
    /// <summary>The designed legend text size, the FontSizeCaption token.</summary>
    private const double DefaultLegendFontSize = 13;
    /// <summary>The designed axis and caption text size, the FontSizeFootnote token.</summary>
    private const double DefaultAxisFontSize = 11;
    /// <summary>The row between the legend and the plot that holds the value axis's unit.</summary>
    private const double UnitRowHeight = 16;
    private const double TimeLabelHeight = 16;
    /// <summary>The bottom strip: the sample count, and the view's REC badge at the right.</summary>
    private const double CaptionHeight = 26;
    private const double MinimumGutter = 28;
    private const double ValueTickSpacing = 32;
    private const double TimeTickSpacing = 64;
    private const int MaximumTicks = 100;
    /// <summary>The fewest legend columns that a long channel name can force (see LegendColumnWidth).</summary>
    private const int MinimumLegendColumns = 3;
    /// <summary>The widest a channel name is drawn in the legend before it ends in an ellipsis.</summary>
    private const double MaximumLegendNameWidth = 90;
    /// <summary>
    /// The longest channel name that the legend does not cut (#1020): "AI15", or a short custom
    /// name. Fewer columns are used before such a name ends in an ellipsis, but never fewer than
    /// <see cref="MinimumShortNameColumns"/>.
    /// </summary>
    private const int ShortLegendNameLength = 6;
    /// <summary>
    /// The fewest legend columns that a short name can force (#1020 review). One column put each
    /// of 16 channels on its own row, and at 1.3x text on a 360 dp phone the legend then took all of
    /// the plot's height, so no trace was drawn.
    /// </summary>
    private const int MinimumShortNameColumns = 2;
    /// <summary>
    /// The lowest lane, in the strip layout, below which the legend leaves out the digital inputs (see
    /// DrawLegend). At 16 analog and 16 digital inputs on a phone, the names took the lanes to 5 px.
    /// </summary>
    private const double MinimumLaneHeight = 8;
    /// <summary>The most columns of names beside the lanes (see DrawLaneNames).</summary>
    private const int MaximumLaneNameColumns = 2;
    /// <summary>
    /// The least width of the traces beside the names of the lanes. The readings go first, and then
    /// the plot asks for a larger window (<see cref="TooNarrow"/>). In a pop-up window of 221 x 220,
    /// the names left 1 px, and each trace was a vertical line (review of PR #1338).
    /// </summary>
    internal const double MinimumTracesWidth = 40;
    /// <summary>
    /// The least height of the traces when the analog legend must take fewer columns or leave names
    /// out: the names give way first (#1351). Three lines of axis text.
    /// </summary>
    private const double LeastTracesBesideNames = 36;
    /// <summary>The least height of the traces with the axis labels; a lower window gets the compact plot.</summary>
    private const double LeastTracesBesideAxes = 28;
    /// <summary>The fewest rows of a legend that leaves names out: one name, and how many more there are.</summary>
    private const int FewestLegendRows = 2;
    private const string TooNarrowText = "Too narrow for the traces. Make the window larger.";
    /// <summary>The largest part of the width that a legend at the side can take (#982).</summary>
    internal const double MaximumSideLegendShare = 0.4;
    /// <summary>The same for a legend that has too many channels for that, and leaves names out.</summary>
    internal const double MaximumCutSideLegendShare = 0.5;
    /// <summary>The most columns of such a legend: three leave a name with no room for its device.</summary>
    private const int MaximumCutSideColumns = 2;
    /// <summary>In landscape, a strip that leaves the traces less than this height goes to the side.</summary>
    private const double LeastTracesUnderStrip = 80;
    /// <summary>
    /// The least name width a legend at the side keeps, at the designed text size: room for "AI15"
    /// (#982 review). Narrower columns put the legend back in the strip.
    /// </summary>
    private const double MinimumSideLegendNameWidth = 36;

    /// <summary>
    /// The longest time between two plotted points, in <see cref="PointPeriod"/>s, that is still
    /// drawn as a line (#799).
    /// </summary>
    private const double GapPeriods = 5;

    /// <summary>
    /// How often the legend values and the sample count are shaped anew, in milliseconds (#1016).
    /// Four times a second is as fast as a person reads a changing number, and the trace itself
    /// still moves on every redraw.
    /// </summary>
    private const double ReadoutIntervalMs = 250;

    /// <summary>The width, in pixels, of one column of <see cref="Decimate"/>.</summary>
    private const double DecimationColumnWidth = 2;

    private static readonly double[] ClockSteps = [10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600];

    // Render runs off the view's render timer while streaming, so anything constructed inside it
    // is allocated ~30x/second — and with 16 channels the per-series brush and pen made that
    // hundreds of allocations/second of pure churn. These are immutable and shared instead.
    //
    // The per-colour caches are plain Dictionaries with no lock: Render is only ever invoked on
    // the UI thread, so there is no second writer to race with.
    internal static readonly Color PlotFillColor = Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF);
    private static readonly IBrush PlotFill = new SolidColorBrush(PlotFillColor);
    /// <summary>What is behind the legend and the names of the lanes: <see cref="PlotFill"/> on the page.</summary>
    internal static readonly Color TextBackground = Color.FromRgb(0x2D, 0x2F, 0x32);
    private static readonly IBrush PlotAreaFill = new SolidColorBrush(Color.FromArgb(0x55, 0x0E, 0x16, 0x1C));
    private static readonly IBrush AxisText = new SolidColorBrush(Color.FromArgb(0xCC, 0xC9, 0xDA, 0xE8));
    /// <summary>The StatusAmber token, for <see cref="Notice"/>.</summary>
    private static readonly IBrush NoticeText = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)), 1);
    /// <summary>The long-press cursor (#1230): its line, and the plate under its time label.</summary>
    private static readonly Pen CursorPen = new(new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)), 1);
    private static readonly IBrush CursorLabelFill = new SolidColorBrush(Color.FromRgb(0x1E, 0x2A, 0x33));
    private static readonly Dictionary<uint, IBrush> SeriesBrushes = [];
    private static readonly Dictionary<uint, IBrush> TextBrushes = [];
    private static readonly Dictionary<uint, Pen> SeriesPens = [];

    private static IBrush BrushFor(uint argb)
    {
        if (!SeriesBrushes.TryGetValue(argb, out var brush))
        {
            brush = new SolidColorBrush(Color.FromUInt32(argb));
            SeriesBrushes[argb] = brush;
        }
        return brush;
    }

    /// <summary>
    /// The brush for the name and the reading of a series. The default colours are bright enough for a
    /// trace, but not all are for small text: DIO4 had a contrast of 2.5:1 (review of PR #1338), and
    /// AI1 3.6:1 (#1351). The traces keep the colours of the channels.
    /// </summary>
    internal static IBrush TextBrushFor(ChannelSeries series)
    {
        if (!TextBrushes.TryGetValue(series.ColorArgb, out var brush))
        {
            brush = new SolidColorBrush(LegibleText(Color.FromUInt32(series.ColorArgb)));
            TextBrushes[series.ColorArgb] = brush;
        }
        return brush;
    }

    /// <summary>
    /// <paramref name="color"/>, with as much white as it needs for a contrast of 4.5:1 (WCAG 2 AA
    /// text) on <see cref="TextBackground"/>.
    /// </summary>
    internal static Color LegibleText(Color color)
    {
        const int steps = 32;
        for (var white = 0; ; white++)
        {
            var mixed = Color.FromRgb(Mix(color.R, white), Mix(color.G, white), Mix(color.B, white));
            if (white == steps || (Luminance(mixed) + 0.05) / (Luminance(TextBackground) + 0.05) >= 4.5) { return mixed; }
        }

        static byte Mix(byte channel, int white) => (byte)(channel + (255 - channel) * white / steps);
        static double Luminance(Color c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
        static double Linear(byte channel)
        {
            var v = channel / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
    }

    private static Pen PenFor(uint argb)
    {
        if (!SeriesPens.TryGetValue(argb, out var pen))
        {
            pen = new Pen(BrushFor(argb), 1.5);
            SeriesPens[argb] = pen;
        }
        return pen;
    }

    // One reusable destination per series for ChannelSeries.CopyTo (values and times), plus how
    // many samples each holds. Render used to take a freshly allocated array per series per redraw
    // — 16 x 600 doubles, ~77 KB a frame, which at 20 redraws a second made this control the app's
    // largest allocator (#122). Same reasoning as the brush and pen caches above: Render only ever
    // runs on the UI thread, so these need no synchronisation of their own.
    private double[][] _samples = [];
    private double[][] _times = [];
    private int[] _sampleCounts = [];
    private bool[] _latestIsScaled = [];
    // The block summaries of each series' samples, and where its first block starts (see
    // ChannelSeries.CopyTo).
    private ChannelSeries.Block[][] _blocks = [];
    private int[] _firstBlockStarts = [];
    // The points the series being drawn keeps after decimation, and which of them start a figure.
    private int[] _kept = [];
    private bool[] _figureStarts = [];
    // Where the plot draws the values of each series: the value axis, or the lane of a digital input.
    private ValueScale[] _valueScales = [];
    // 0, 1, 2, ...: the x keys when every sample has the same time (see DecimateRuns).
    private double[] _indices = [];

    // The texts the last render drew, and the ones this render draws (see Text). UI thread only.
    private Dictionary<(string Text, double Size, IBrush Brush, double MaxWidth), FormattedText> _texts = [];
    private Dictionary<(string Text, double Size, IBrush Brush, double MaxWidth), FormattedText> _usedTexts = [];

    // The glyphs of each of those texts, recorded once (see DrawText).
    private Dictionary<FormattedText, DrawingGroup> _drawings = new(ReferenceEqualityComparer.Instance);
    private Dictionary<FormattedText, DrawingGroup> _usedDrawings = new(ReferenceEqualityComparer.Instance);

    // The legend values and the sample count, as text: renewed at most every ReadoutIntervalMs.
    private string[] _legendValueTexts = [];
    private string? _captionText;
    private long _captionSamples;
    private long _readoutsAt;

    // The legend's column width, which only grows while one series list is shown (see DrawLegend).
    private IReadOnlyList<ChannelSeries>? _legendSeries;
    private int _legendSeriesCount;
    private double _legendColumnWidth;
    private double _legendValueWidth;
    private double _laneLegendColumnWidth;
    private double _laneLegendValueWidth;

    /// <summary>The values from <c>Low</c> to <c>High</c> on the height from <c>Top</c> down.</summary>
    private readonly record struct ValueScale(double Top, double Height, double Low, double High)
    {
        public double Y(double value) => Top + Height * (1 - (value - Low) / (High - Low));
    }

    public IReadOnlyList<ChannelSeries>? Series { get; set; }

    /// <summary>
    /// What the last <see cref="Render"/> cost the UI thread, in milliseconds. The view spaces its
    /// redraws by it, so an expensive plot on a slow phone gets fewer redraws (#1016).
    /// </summary>
    internal double LastRenderMs { get; private set; }

    /// <summary>How many times <see cref="Render"/> has run. Read by the opt-in cadence trace.</summary>
    internal int RenderCount { get; private set; }

    /// <summary>The size of the legend text. The view binds it to a token that follows the Android font size (#865).</summary>
    public static readonly StyledProperty<double> LegendFontSizeProperty =
        AvaloniaProperty.Register<LivePlot, double>(nameof(LegendFontSize), DefaultLegendFontSize);

    /// <summary>The size of the axis labels and the sample count (#865).</summary>
    public static readonly StyledProperty<double> AxisFontSizeProperty =
        AvaloniaProperty.Register<LivePlot, double>(nameof(AxisFontSize), DefaultAxisFontSize);

    /// <summary>
    /// Puts the legend in columns at the right of the traces, not in a strip above them (#982). A
    /// phone in landscape sets it: the screen is short and wide there, and a strip of three rows
    /// took the height that the traces need.
    /// </summary>
    public static readonly StyledProperty<bool> LegendAtSideProperty =
        AvaloniaProperty.Register<LivePlot, bool>(nameof(LegendAtSide));

    static LivePlot() => AffectsRender<LivePlot>(LegendFontSizeProperty, AxisFontSizeProperty, LegendAtSideProperty);

    public double LegendFontSize
    {
        get => GetValue(LegendFontSizeProperty);
        set => SetValue(LegendFontSizeProperty, value);
    }

    public double AxisFontSize
    {
        get => GetValue(AxisFontSizeProperty);
        set => SetValue(AxisFontSizeProperty, value);
    }

    public bool LegendAtSide
    {
        get => GetValue(LegendAtSideProperty);
        set => SetValue(LegendAtSideProperty, value);
    }

    /// <summary>
    /// The height that the last render left for the traces. Zero means that the legend and the axes
    /// took all of it and no trace was drawn. The capture harness reads it (#1020 review).
    /// </summary>
    public double TracesHeight { get; private set; }

    /// <summary>
    /// The height that the legend, the axes and the bottom strip took in the last render: the
    /// control's height less <see cref="TracesHeight"/>. It does not change with the control's
    /// height while traces are drawn. The phone shell keeps it out of the plot's floor (#1194).
    /// </summary>
    public double ChromeHeight { get; private set; }

    /// <summary>The width that the last render left for the traces; 0 when it drew none.</summary>
    public double TracesWidth => _traceWidth;

    /// <summary>
    /// Whether the last render had no width for the traces beside the names of the digital inputs, and
    /// said so in place of the traces (#1313).
    /// </summary>
    public bool TooNarrow { get; private set; }

    /// <summary>
    /// The least height of the control that puts a name on each lane when the legend has no room for
    /// the digital inputs (#1313), and that leaves the traces some height below a legend of many rows
    /// (#1351, not higher than <see cref="WindowHeight"/>); 0 when it does not matter. The shell gives
    /// it to the control. It only grows while the channels, the width and the text sizes stay the
    /// same: a higher plot can have another legend, and the height must not go up and down with it.
    /// </summary>
    public double LeastHeight { get; private set; }
    private (double, double, double, bool, double) _leastHeightFor;

    /// <summary>
    /// The height of the page that the window shows. The shell sets it. The analog legend takes no more
    /// rows than fit in it with the traces and the strip of REC, and then says how many more inputs
    /// there are: the user must be able to see REC and the traces together (#1302, #1351).
    /// </summary>
    public double WindowHeight { get; set; } = double.PositiveInfinity;

    /// <summary>How many analog inputs the last legend left out, as "+12 more".</summary>
    public int UnnamedAnalogInputs { get; private set; }

    /// <summary>Where that text ends, for the capture harness: it must be inside the control.</summary>
    public double UnnamedCountRight { get; private set; }

    /// <summary>
    /// Whether the plot can show REC, the traces and the names that fit in <see cref="WindowHeight"/>.
    /// The shell then does not make it higher than the window.
    /// </summary>
    public bool FitsWindow { get; private set; }

    /// <summary>Whether the last analog legend gave up columns, names or readings.</summary>
    private bool _legendGaveWay;

    /// <summary>
    /// How many digital inputs had a name that the user can read in the last render, in the legend or
    /// at their lane: all of it, or as much as <see cref="LeastNameWidth"/>. The capture harness reads
    /// it (review of PR #1338).
    /// </summary>
    public int NamedLanes { get; private set; }

    /// <summary>How many analog inputs had such a name in the legend (#1351).</summary>
    public int NamedAnalogInputs { get; private set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // The legend's column width only grows while one series list is shown (see DrawLegend),
        // so a smaller text size must measure it again.
        if (change.Property == LegendFontSizeProperty) { _legendSeries = null; }
        // A stopped stream hides the plot; the next one starts live (#1230).
        if (change.Property == IsVisibleProperty && !IsVisible) { ResumeLive(); }
    }

    /// <summary>
    /// Samples acquired since streaming started, summed over every streamed channel.
    /// </summary>
    /// <remarks>
    /// Set from <c>MobileShellViewModel.TotalSamples</c>, which counts every sample the device
    /// delivers at the point the streaming frame is parsed. Until #120 it was incremented by the
    /// 20 Hz render poll instead, so at 16 channels / 100 Hz it showed ~320/s against the ~1,600
    /// the device was actually producing — a fifth of the truth, on a label that says "samples".
    /// <para>
    /// Since #799 every sample is in the series, not one per 20 Hz poll, so a short spike is in the
    /// trace too. The series hold up to five times the points they did, and the cost of a redraw is
    /// rasterising the stroke (#122), so each run is drawn with min/max decimation per 2 px column
    /// (<see cref="Decimate"/>): at most two points per column, and no peak is lost.
    /// </para>
    /// </remarks>
    public long SampleCount
    {
        get => _sampleCount;
        set
        {
            // A new stream counts from zero, and a window held from the old one is no use (#1230).
            if (value < _sampleCount)
            {
                ResumeLive();
                EndPendingTouch();
            }
            _sampleCount = value;
        }
    }

    private long _sampleCount;

    /// <summary>
    /// A warning drawn in amber in the bottom strip in place of the sample count while it is not
    /// empty, for example the no-data warning (#1152). It is one line, and it ends before
    /// <see cref="CaptionEndInset"/>: when the whole text does not fit, the strip draws its first
    /// sentence ("No data for 21 s."), and an ellipsis only when that does not fit either. An
    /// ellipsis in the middle of the time hid how long the stream was silent (review of PR #1191). The sample count and a notice share the strip, so they
    /// are never drawn over each other (review of PR #1162).
    /// </summary>
    public string? Notice { get; set; }

    /// <summary>
    /// The width at the right of the bottom strip that the view covers (REC and the recording
    /// result). The sample count and a <see cref="Notice"/> both end before it.
    /// </summary>
    public double CaptionEndInset { get; set; }

    /// <summary>
    /// The text of the <see cref="Notice"/> that the last render drew: all of it, or its first
    /// sentence. Null when it drew the sample count.
    /// </summary>
    public string? DrawnNotice { get; private set; }

    /// <summary>The last render cut <see cref="DrawnNotice"/> with an ellipsis.</summary>
    public bool DrawnNoticeCut { get; private set; }

    /// <summary>The width of the bottom strip's text in the last render.</summary>
    public double DrawnCaptionWidth { get; private set; }

    /// <summary>
    /// The time between two samples, in seconds (one sample period); 0 (the default) turns the
    /// time-gap rule off. Two points more than 5 of these apart in device time are not joined by a
    /// line (#799), so a real pause in the data shows as a gap, not as a straight line across it.
    /// </summary>
    public double PointPeriod { get; set; }

    public override void Render(DrawingContext ctx)
    {
        var start = Stopwatch.GetTimestamp();
        RenderPlot(ctx);
        // Keep the texts this render used for the next one, and let the others go.
        (_texts, _usedTexts) = (_usedTexts, _texts);
        _usedTexts.Clear();
        (_drawings, _usedDrawings) = (_usedDrawings, _drawings);
        _usedDrawings.Clear();
        LastRenderMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        RenderCount++;
    }

    internal static string FormatReading(double value, bool scaled, CultureInfo culture, int scaledDecimals = 0, string? scaledUnit = null) =>
        scaled ? " " + ChannelValueFormatter.WithUnit(value.ToString(ChannelValueFormatter.ScaledFormat(scaledDecimals), culture), scaledUnit) : $" {value.ToString("F3", culture)} {VoltsUnit}";

    private void RenderPlot(DrawingContext ctx)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        ctx.FillRectangle(PlotFill, new Rect(0, 0, w, h), 8);

        _traceWidth = 0;
        var series = Series;
        if (series == null || series.Count == 0) { return; }
        if (!ReferenceEquals(series, _legendSeries) || series.Count != _legendSeriesCount)
        {
            _legendSeries = series;
            _legendSeriesCount = series.Count;
            _legendColumnWidth = 0;
            _legendValueWidth = 0;
            _laneLegendColumnWidth = 0;
            _laneLegendValueWidth = 0;
            LeastHeight = 0;
            // The held copies are of the old channel set (#1230).
            Unfreeze();
            EndPendingTouch();
        }
        // While frozen, the copies of the last live render stay as they are, and the series go on
        // filling (#1230). The copies are what was on the screen when the finger went down.
        var frozen = IsFrozen;

        var ((min, max, tMin, tMax, showVolts), unitsChanged) = RefreshCopies(series);
        var cursorChanged = TakeCursorChanged();
        var lanes = 0;
        foreach (var s in series) { if (s.IsDigital) { lanes++; } }
        var analogUsed = lanes < series.Count;

        // Nothing is drawn over the traces (#796). The legend is a strip along the top (or columns
        // at the right, #982), the value axis is a gutter at the left, and the time axis and the
        // sample count are strips along the bottom. The readouts this replaces sat on the plot on
        // opaque plates (#117), and at 16 channels the legend's plate covered most of it.
        var culture = CultureInfo.CurrentCulture;
        // The axis rows and the gutter grow with the axis text, so that larger labels do not run
        // into the traces (#865). The tick spacing does not: 32 px still holds a 1.3x label.
        var axisSize = AxisFontSize;
        var (unitRowHeight, timeLabelHeight, captionHeight, minimumGutter) = AxisMetrics(axisSize);
        // The numbers that change on every redraw (the legend values and the sample count) are
        // shaped anew at most every ReadoutIntervalMs, not on every redraw (#1016).
        var now = Stopwatch.GetTimestamp();
        // A new stream (the count went down) shows its own numbers at once.
        var refreshReadouts = unitsChanged || cursorChanged || _captionText == null || SampleCount < _captionSamples
            || Stopwatch.GetElapsedTime(_readoutsAt, now).TotalMilliseconds >= ReadoutIntervalMs;
        if (refreshReadouts) { _readoutsAt = now; }
        // A pop-up window of 220 x 220 shows only about 100 px of the page. The plot then has one row of
        // names and no axis labels, so that REC and the traces are on the screen (#1351).
        var compact = lanes == 0 && WindowHeight < LegendTop + unitRowHeight + timeLabelHeight + captionHeight
            + FewestLegendRows * LegendMetrics(LegendFontSize).LineHeight + LeastTracesBesideAxes;
        // Analog names give way, so the plot can be as low as the window. The names of the lanes cannot.
        FitsWindow = lanes == 0;
        if (compact) { (unitRowHeight, timeLabelHeight) = (0, 0); }
        NamedLanes = 0;
        NamedAnalogInputs = 0;
        UnnamedAnalogInputs = 0;
        UnnamedCountRight = 0;
        _legendGaveWay = false;
        TooNarrow = false;
        var (legendBottom, plotRight, lanesInLegend) = DrawLegend(ctx, series, lanes, w, h - captionHeight, timeLabelHeight + unitRowHeight,
            compact, refreshReadouts);
        var plotTop = legendBottom + (showVolts ? unitRowHeight : 0);
        var plotBottom = Math.Max(plotTop, h - captionHeight - timeLabelHeight);
        var plotHeight = plotBottom - plotTop;
        TracesHeight = plotHeight;
        ChromeHeight = h - plotHeight;
        var band = lanes > 0 ? DigitalLanes.Band(lanes, analogUsed) : 0;
        if (_leastHeightFor != (w, LegendFontSize, axisSize, LegendAtSide, WindowHeight))
        {
            _leastHeightFor = (w, LegendFontSize, axisSize, LegendAtSide, WindowHeight);
            LeastHeight = 0;
        }
        // The rows that a narrow legend adds must not come out of the traces, where the window is high
        // enough for both (#1351).
        if (_legendGaveWay && plotHeight < LeastTracesBesideNames)
        {
            LeastHeight = Math.Max(LeastHeight, Math.Min(WindowHeight,
                Math.Ceiling(plotTop + timeLabelHeight + captionHeight + LeastTracesBesideNames)));
        }
        var laneNameColumns = lanes > 0 && !lanesInLegend ? LaneNameColumns(series, w) : 1;
        if (lanes > 0 && !lanesInLegend)
        {
            LeastHeight = Math.Max(LeastHeight, Math.Ceiling(
                ChromeHeight + DigitalLanes.LeastHeight(lanes, laneNameColumns, axisSize) / band) + 1);
        }

        // Samples acquired — every sample the device has delivered, not the subset this control
        // drew (see the SampleCount remarks, and #120). "acquired" is spelled out because the trace
        // is still decimated, and a bare "samples" over a decimated plot is what made the old
        // figure so easy to misread.
        if (refreshReadouts)
        {
            _captionText = $"{SampleCount:N0} samples acquired";
            _captionSamples = SampleCount;
        }
        DrawnNotice = string.IsNullOrEmpty(Notice) ? null : Notice;
        var captionRoom = Math.Max(1, w - 2 * Inset - CaptionEndInset);
        if (DrawnNotice is not null && Text(DrawnNotice, axisSize, NoticeText).WidthIncludingTrailingWhitespace > captionRoom)
        {
            var firstSentenceEnd = DrawnNotice.IndexOf(". ", StringComparison.Ordinal);
            if (firstSentenceEnd > 0) { DrawnNotice = DrawnNotice[..(firstSentenceEnd + 1)]; }
        }
        FormattedText caption;
        if (DrawnNotice is null)
        {
            caption = Text(_captionText!, axisSize, AxisText);
            // REC with its elapsed time can leave too little room for the whole caption at large
            // text (review of PR #1156). The count stays: "acquired" goes first, then an ellipsis.
            if (caption.WidthIncludingTrailingWhitespace > captionRoom)
            {
                caption = Text($"{_captionSamples:N0} samples", axisSize, AxisText, captionRoom);
            }
        }
        else
        {
            caption = Text(DrawnNotice, axisSize, NoticeText, captionRoom);
        }
        DrawnNoticeCut = DrawnNotice is not null
                         && caption.WidthIncludingTrailingWhitespace + 0.5
                            < Text(DrawnNotice, axisSize, NoticeText).WidthIncludingTrailingWhitespace;
        DrawnCaptionWidth = caption.WidthIncludingTrailingWhitespace;
        DrawText(ctx, caption, new Point(Inset, h - captionHeight + (captionHeight - caption.Height) / 2));

        if (tMin > tMax || (min > max && lanes == 0) || plotHeight < 1)
        {
            return;   // no sample yet, or no room: the legend already shows the channel set
        }
        // The time range on the axis: all of the buffer while live, the user's window while frozen.
        var (viewStart, viewEnd) = frozen ? (_viewStart, _viewEnd) : (tMin, tMax);

        // Value axis: 5 % headroom above and below the data, so a peak is never drawn on the
        // plot's edge and cut in half (#796); ticks about every 32 px, labelled by the analog axis
        // formatter from #785 so that close ticks never share a label.
        // The lanes of the digital inputs are a band at the bottom, or the whole plot when there is no
        // analog input, which then has no axis (#1313).
        var lanesTop = plotBottom - plotHeight * band;
        var laneHeight = lanes > 0 ? plotHeight * band / lanes : 0;
        var analogHeight = lanes > 0 ? plotHeight * Math.Max(0, 1 - band - DigitalLanes.GAP) : plotHeight;
        // Analog inputs with no reading yet have no range, so no ticks.
        var hasRange = min <= max;
        if (hasRange) { (min, max) = PaddedRange(min, max); }
        var valueStep = NiceStep((max - min) / Math.Max(1, Math.Floor(analogHeight / ValueTickSpacing)));
        var valueTicks = new List<(double Y, FormattedText Label)>();
        var gutter = analogUsed ? minimumGutter : Inset;
        foreach (var value in hasRange ? Ticks(min, max, valueStep) : [])
        {
            var label = Text(AnalogAxis.Format(value, valueStep, culture), axisSize, AxisText);
            gutter = Math.Max(gutter, label.Width + 2 * Inset);
            valueTicks.Add((plotTop + analogHeight * (1 - (value - min) / (max - min)), label));
        }

        var plotLeft = gutter;
        if (lanes > 0)
        {
            var namesWidth = DrawLaneNames(ctx, series, lanes, lanesInLegend, laneNameColumns, w, plotLeft, plotRight,
                lanesTop, laneHeight);
            if (namesWidth is null)
            {
                TooNarrow = true;
                var prompt = new FormattedText(TooNarrowText, culture, FlowDirection.LeftToRight, AppFonts.Drawn, axisSize,
                    AxisText) { MaxTextWidth = Math.Max(1, w - 2 * Inset) };
                ctx.DrawText(prompt, new Point(Inset, plotTop));
                LeastHeight = Math.Max(LeastHeight, Math.Ceiling(ChromeHeight + prompt.Height));
                return;
            }
            plotRight -= namesWidth.Value;
        }
        var plotWidth = Math.Max(1, plotRight - plotLeft);
        var plotArea = new Rect(plotLeft, plotTop, plotWidth, plotHeight);
        ctx.FillRectangle(PlotAreaFill, plotArea);
        SetTraceArea(plotLeft, plotWidth);

        if (showVolts && !compact)
        {
            var unit = Text(VoltsUnit, axisSize, AxisText);
            DrawText(ctx, unit, new Point(plotLeft - Inset - unit.Width, legendBottom + (unitRowHeight - unit.Height) / 2));
        }
        foreach (var (y, label) in valueTicks)
        {
            ctx.DrawLine(GridPen, new Point(plotLeft, y), new Point(plotLeft + plotWidth, y));
            DrawText(ctx, label, new Point(plotLeft - Inset - label.Width, y - label.Height / 2));
        }

        if (_valueScales.Length < series.Count) { _valueScales = new ValueScale[series.Count]; }
        for (int si = 0, lane = 0; si < series.Count; si++)
        {
            _valueScales[si] = new ValueScale(plotTop, analogHeight, min, max);
            if (!series[si].IsDigital) { continue; }
            var top = lanesTop + lane++ * laneHeight;
            _valueScales[si] = new ValueScale(top, laneHeight, DigitalLanes.LOWEST, DigitalLanes.HIGHEST);
            ctx.DrawLine(GridPen, new Point(plotLeft, top), new Point(plotLeft + plotWidth, top));
        }

        // Time axis: seconds since the stream started, ticks about every 64 px.
        var span = viewEnd - viewStart;
        if (span > 0)
        {
            var timeStep = NiceTimeStep(span / Math.Max(1, Math.Floor(plotWidth / TimeTickSpacing)));
            foreach (var t in Ticks(viewStart, viewEnd, timeStep))
            {
                var x = plotLeft + plotWidth * (t - viewStart) / span;
                ctx.DrawLine(GridPen, new Point(x, plotTop), new Point(x, plotBottom));
                if (compact) { continue; }
                var label = Text(FormatElapsed(t, timeStep, viewEnd, culture), axisSize, AxisText);
                var labelX = Math.Clamp(x - label.Width / 2, plotLeft, Math.Max(plotLeft, plotRight - label.Width));
                DrawText(ctx, label, new Point(labelX, plotBottom + 2));
            }
        }

        var maxGap = PointPeriod > 0 ? GapPeriods * PointPeriod : double.PositiveInfinity;
        using (ctx.PushClip(plotArea))
        {
            for (var si = 0; si < series.Count; si++)
            {
                var d = _samples[si];
                var times = _times[si];
                var n = _sampleCounts[si];
                if (n < 2) { continue; }
                var pen = PenFor(series[si].ColorArgb);
                if (_kept.Length < n)
                {
                    _kept = new int[d.Length];
                    _figureStarts = new bool[d.Length];
                }
                // x = plotLeft + (key - keyOrigin) * scale, where the key is the sample's time. When
                // every sample has the same time, the samples are spread evenly across the plot.
                var keys = times;
                double keyOrigin = viewStart, scale;
                if (span > 0)
                {
                    scale = plotWidth / span;
                }
                else
                {
                    if (_indices.Length < n)
                    {
                        _indices = new double[d.Length];
                        for (var i = 0; i < _indices.Length; i++) { _indices[i] = i; }
                    }
                    keys = _indices;
                    keyOrigin = 0;
                    scale = plotWidth / (n - 1);
                }
                // While frozen, only the samples in the window and one at each side of it: a zoom
                // into a short window must not put every sample of the buffer in the figure.
                var (first, end) = frozen ? VisibleRange(times, n, viewStart, viewEnd, InOrderAt(si)) : (0, n);
                if (end - first < 2) { continue; }
                var kept = DecimateRuns(d, times, keys, end, maxGap, keyOrigin, plotLeft, scale, _kept, _figureStarts,
                    _blocks[si], _firstBlockStarts[si], first);
                // A digital input holds its level until the next sample, so its edges are vertical.
                var holds = series[si].IsDigital;
                if (holds) { kept = KeepEdges(d, _kept, _figureStarts, kept); }
                // One figure per run of finite samples with no pause between them: a gap of
                // non-finite samples (#797 review) or of device time (#799) stays a gap, and no line
                // is drawn across a time that has no valid reading.
                var geo = new StreamGeometry();
                using (var g = geo.Open())
                {
                    var last = default(Point);
                    for (var k = 0; k < kept; k++)
                    {
                        var i = _kept[k];
                        var pt = new Point(plotLeft + (keys[i] - keyOrigin) * scale,
                            _valueScales[si].Y(d[i]));
                        if (_figureStarts[k]) { g.BeginFigure(pt, false); }
                        else
                        {
                            if (holds) { g.LineTo(new Point(pt.X, last.Y)); }
                            g.LineTo(pt);
                        }
                        last = pt;
                    }
                }
                ctx.DrawGeometry(null, pen, geo);
                // An immediate render (RenderTargetBitmap.Render, as the capture harness does) draws
                // the path inside this call, and nothing else holds the geometry. Without this line
                // the GC can finalize its SKPath while Skia still draws it: a SIGSEGV in
                // SkCanvas::drawPath (#1172). The compositor keeps its own reference in the app.
                GC.KeepAlive(geo);
            }
            if (frozen && span > 0) { DrawCursorLine(ctx, series, plotArea, viewStart, plotWidth / span); }
        }
        if (frozen && span > 0) { DrawCursorLabel(ctx, plotArea, viewStart, plotWidth / span, axisSize, culture); }
    }

    /// <summary>
    /// Copies every series into the plot's own buffers, which the render draws (and a frozen plot
    /// keeps, #1230), and returns the value and time ranges, whether the values are volts, and
    /// whether a series' unit changed.
    /// </summary>
    internal ((double Min, double Max, double TMin, double TMax, bool ShowVolts) Ranges, bool UnitsChanged)
        CopySeries(IReadOnlyList<ChannelSeries> series)
    {
        // Shared Y auto-scale across every series so overlaid traces are comparable, and one time
        // window across every series; copy once per render into the reusable buffers.
        if (_samples.Length < series.Count)
        {
            Array.Resize(ref _samples, series.Count);
            Array.Resize(ref _times, series.Count);
            Array.Resize(ref _sampleCounts, series.Count);
            Array.Resize(ref _latestIsScaled, series.Count);
            Array.Resize(ref _blocks, series.Count);
            Array.Resize(ref _firstBlockStarts, series.Count);
        }
        double min = double.MaxValue, max = double.MinValue, tMin = double.MaxValue, tMax = double.MinValue;
        // A digital input has no unit and no part in the value axis (#1313).
        var showVolts = false;
        foreach (var s in series) { showVolts |= !s.IsDigital; }
        var unitsChanged = false;
        for (var si = 0; si < series.Count; si++)
        {
            var s = series[si];
            var d = _samples[si];
            var t = _times[si];
            var blocks = _blocks[si];
            if (d == null || t == null || blocks == null || d.Length < s.Capacity || blocks.Length < s.BlockCapacity)
            {
                d = new double[s.Capacity];
                t = new double[s.Capacity];
                blocks = new ChannelSeries.Block[s.BlockCapacity];
                _samples[si] = d;
                _times[si] = t;
                _blocks[si] = blocks;
            }
            var n = s.CopyForPlot(d, t, blocks, out var firstBlockStart, out var units);
            showVolts &= s.IsDigital || !units.HasScaledData;
            unitsChanged |= _latestIsScaled[si] != units.LatestIsScaled;
            _latestIsScaled[si] = units.LatestIsScaled;
            _sampleCounts[si] = n;
            _firstBlockStarts[si] = firstBlockStart;
            if (n == 0) { continue; }
            tMin = Math.Min(tMin, t[0]);
            tMax = Math.Max(tMax, t[n - 1]);
            if (!s.IsDigital) { WidenToFiniteRange(d, n, blocks, firstBlockStart, ref min, ref max); }
        }
        _held = (min, max, tMin, tMax, showVolts);
        return (_held, unitsChanged);
    }

    /// <summary>
    /// Draws the name of each lane at the right of the traces, in the colour of the channel, and
    /// returns the width that the names take, or draws nothing and returns null when they leave less
    /// than <see cref="MinimumTracesWidth"/> for the traces. See <see cref="DigitalLanes.FitLabels"/>
    /// for lanes that are lower than a name.
    /// </summary>
    /// <remarks>
    /// When the legend leaves out the digital inputs (not <paramref name="inLegend"/>), nothing else
    /// says which lane is which. Each lane then has its name and its reading here, and the names of low
    /// lanes are in up to <paramref name="mostColumns"/> columns, so that no two overlap (review of PR
    /// #1338).
    /// </remarks>
    private double? DrawLaneNames(DrawingContext ctx, IReadOnlyList<ChannelSeries> series, int lanes, bool inLegend,
        int mostColumns, double width, double left, double right, double top, double laneHeight)
    {
        var (size, every) = DigitalLanes.FitLabels(lanes, lanes * laneHeight, AxisFontSize);
        var columns = Math.Min(every, mostColumns);
        // The most width for one column.
        var most = (right - left - MinimumTracesWidth) / columns - Inset;
        var leastRoom = LeastLaneNameRoom(series, size);
        var reading = inLegend ? 0 : LaneReadingWidth(size);
        // The lane shows the level too, so its name is more important than its reading.
        var showReadings = !inLegend && most >= leastRoom + reading;
        if (!showReadings) { reading = 0; }
        var share = inLegend ? DigitalLanes.MAX_LABEL_SHARE : MaximumSideLegendShare / columns;
        var room = Math.Floor(Math.Min(DigitalLanes.MAX_LABEL_WIDTH, Math.Min(most, width * share) - reading));
        if (!inLegend) { room = Math.Max(room, Math.Ceiling(leastRoom)); }
        var widest = 0.0;
        // First the width of all names, so that it does not change with the names that are drawn.
        foreach (var s in series)
        {
            if (s.IsDigital) { widest = Math.Max(widest, Math.Min(room, Text(s.Name, size, TextBrushFor(s)).Width)); }
        }
        var columnWidth = widest + reading + Inset;
        if (room < 1 || right - left - columns * columnWidth < MinimumTracesWidth - 1) { return null; }
        var lane = 0;
        for (var si = 0; si < series.Count; si++)
        {
            var s = series[si];
            if (!s.IsDigital) { continue; }
            if (lane % every < columns)
            {
                var brush = TextBrushFor(s);
                var name = Text(s.Name, size, brush);
                if (name.Width > room) { name = Text(s.Name, size, brush, room); }
                var at = new Point(right + Inset - (columns - lane % every) * columnWidth,
                    top + (lane + 0.5) * laneHeight - name.Height / 2);
                DrawText(ctx, name, at);
                if (!inLegend)
                {
                    if (showReadings) { DrawText(ctx, Text(_legendValueTexts[si], size, brush), at + new Point(name.Width, 0)); }
                    if (room >= Math.Min(Text(s.Name, size, brush).Width, LeastNameWidth(size))) { NamedLanes++; }
                }
            }
            lane++;
        }
        return columns * columnWidth;
    }

    /// <summary>
    /// Two columns of names beside the lanes, or one where two are too narrow for the names: in a
    /// pop-up window, two columns showed the readings without the names (review of PR #1338).
    /// </summary>
    private int LaneNameColumns(IReadOnlyList<ChannelSeries> series, double width)
    {
        // Low lanes have the smallest text, and only they need two columns.
        var size = DigitalLanes.SmallestText(AxisFontSize);
        return width * MaximumSideLegendShare / MaximumLaneNameColumns - LaneReadingWidth(size) >= LeastLaneNameRoom(series, size)
            ? MaximumLaneNameColumns
            : 1;
    }

    /// <summary>The width that shows each name, or as much of it as <see cref="LeastNameWidth"/>.</summary>
    private double LeastLaneNameRoom(IReadOnlyList<ChannelSeries> series, double size)
    {
        var least = 0.0;
        foreach (var s in series)
        {
            if (s.IsDigital) { least = Math.Max(least, Text(s.Name, size, TextBrushFor(s)).Width); }
        }
        return Math.Min(least, LeastNameWidth(size));
    }

    private double LaneReadingWidth(double size) => Text(" HIGH", size, AxisText).WidthIncludingTrailingWhitespace;

    /// <summary>The name width that still tells the channels apart, for a text size: room for "DIO15".</summary>
    private static double LeastNameWidth(double size) => MinimumSideLegendNameWidth * size / DefaultAxisFontSize;

    /// <summary>
    /// Draws the legend — each channel's name and latest value with its unit, in the trace's
    /// colour. In a strip along the top, in as many columns as fit; with <see cref="LegendAtSide"/>,
    /// in columns at the right, as many rows as <paramref name="height"/> holds. Returns the bottom
    /// of the strip (the top inset for a legend at the side), the right edge that the traces can use,
    /// and whether the digital inputs are in the legend.
    /// </summary>
    /// <remarks>
    /// The widest label sets the column width, which only grows while one series list is shown, so
    /// a value that gains a digit does not change the number of columns, and with it the height of
    /// the plot, from one redraw to the next. <see cref="LegendColumnWidth"/> limits it, so that one
    /// long channel name cannot take the plot's height.
    /// <para>
    /// In the strip, the digital inputs (<paramref name="lanes"/> of them, after the analog ones) have
    /// columns of their own, because "DIO15 HIGH" is narrower than a voltage. The digital inputs are
    /// left out where they leave no room: when the columns at the side fit only without them, or when
    /// their rows and the axes (<paramref name="axisRows"/>) leave lanes lower than
    /// <see cref="MinimumLaneHeight"/>, or when the columns are too narrow for the names. The names at
    /// the lanes then have the readings too, and the analog readings are nowhere else (#1313).
    /// </para>
    /// </remarks>
    private (double Bottom, double PlotRight, bool HasLanes) DrawLegend(DrawingContext ctx, IReadOnlyList<ChannelSeries> series,
        int lanes, double width, double height, double axisRows, bool compact, bool refreshValues)
    {
        var available = Math.Max(1, width - 2 * Inset);
        var size = LegendFontSize;
        var (lineHeight, maximumNameWidth) = LegendMetrics(size);
        var names = new List<FormattedText>(series.Count);
        var values = new List<FormattedText>(series.Count);
        var shortNameWidth = 0.0;
        var shortLaneNameWidth = 0.0;
        if (_legendValueTexts.Length != series.Count)
        {
            _legendValueTexts = new string[series.Count];
            refreshValues = true;
        }
        for (var si = 0; si < series.Count; si++)
        {
            var s = series[si];
            var brush = TextBrushFor(s);
            var name = Text(s.Name, size, brush);
            if (s.Name.Length <= ShortLegendNameLength)
            {
                if (s.IsDigital) { shortLaneNameWidth = Math.Max(shortLaneNameWidth, name.Width); }
                else { shortNameWidth = Math.Max(shortNameWidth, name.Width); }
            }
            if (refreshValues)
            {
                // With the long-press cursor, each channel's value at the cursor (#1230).
                _legendValueTexts[si] = LegendReading(si);
            }
            var value = Text(_legendValueTexts[si], size, brush);
            if (s.IsDigital)
            {
                // Always room for HIGH, the wider level, so the first edge does not move the columns.
                _laneLegendValueWidth = Math.Max(_laneLegendValueWidth, Text(" HIGH", size, brush).Width);
                _laneLegendColumnWidth = Math.Max(_laneLegendColumnWidth, name.Width + _laneLegendValueWidth + LegendColumnGap);
            }
            else
            {
                _legendColumnWidth = Math.Max(_legendColumnWidth, name.Width + value.Width + LegendColumnGap);
                _legendValueWidth = Math.Max(_legendValueWidth, value.Width);
            }
            names.Add(name);
            values.Add(value);
        }

        var analog = series.Count - lanes;
        var analogReadings = true;
        var leastNameWidth = MinimumSideLegendNameWidth * maximumNameWidth / MaximumLegendNameWidth;
        // At the side, all channels, or else only the analog ones.
        for (var count = LegendAtSide ? series.Count : 0; count > 0; count = count > analog ? analog : 0)
        {
            var (columns, rows) = SideLegendGrid(count, height - LegendTop, lineHeight);
            var widest = count > analog ? Math.Max(_legendColumnWidth, _laneLegendColumnWidth) : _legendColumnWidth;
            var widestValue = count > analog ? Math.Max(_legendValueWidth, _laneLegendValueWidth) : _legendValueWidth;
            var columnWidth = Math.Min(
                Math.Min(widest, widestValue + maximumNameWidth + LegendColumnGap),
                width * MaximumSideLegendShare / columns);
            // The last column needs no gap after it.
            var left = width - Inset - columns * columnWidth + LegendColumnGap;
            // A short or narrow plot (large text, a small phone) can leave columns too narrow for a
            // channel's name, value and unit. Every reading must say which input it is (#982
            // review), so the legend goes back to the strip then.
            if (SideLegendFits(columnWidth, widest, widestValue, leastNameWidth))
            {
                // Columns at the side fill from the top down.
                for (var i = 0; i < count; i++)
                {
                    DrawLabel(i, left + i / rows * columnWidth, LegendTop + i % rows * lineHeight, columnWidth);
                }
                return (LegendTop, left - LegendColumnGap, count > analog);
            }
        }

        if (LegendAtSide && analog > 0 && SideLegendOfMany() is { } side) { return side; }

        var bottom = LegendTop;
        var hasLanes = false;
        if (analog > 0)
        {
            var (columns, columnWidth) = LegendStrip(_legendColumnWidth, _legendValueWidth, available, analog,
                maximumNameWidth, shortNameWidth, leastNameWidth);
            // Not even one column holds a name and its reading: the name is what the axis does not say.
            if (!SideLegendFits(columnWidth, _legendColumnWidth, _legendValueWidth, leastNameWidth))
            {
                analogReadings = false;
                var widestName = 0.0;
                for (var i = 0; i < analog; i++) { widestName = Math.Max(widestName, names[i].Width); }
                (columns, columnWidth) = LegendStrip(widestName + LegendColumnGap, 0, available, analog,
                    maximumNameWidth, shortNameWidth, leastNameWidth);
            }
            // From the height of the window and not of the plot, which can follow the legend.
            var room = WindowHeight - LegendTop - axisRows - AxisMetrics(AxisFontSize).Caption;
            var shown = compact
                ? Math.Max(1, ShownInStrip(analog, columns, 1))
                : ShownInStrip(analog, columns, Math.Max(FewestLegendRows, (room - LeastTracesBesideNames) / lineHeight));
            _legendGaveWay = compact || shown < analog || !analogReadings
                || columns < (int)(available / LegendColumnWidth(_legendColumnWidth, _legendValueWidth, available, analog,
                    maximumNameWidth, shortNameWidth));
            var rows = (shown + columns - 1) / columns;
            if (shown < analog)
            {
                UnnamedAnalogInputs = analog - shown;
                rows = compact ? 1 : shown / columns + 1;
                var x = shown % columns * columnWidth;
                var more = Text($"+{UnnamedAnalogInputs} more", size, AxisText);
                var beside = compact && columns == 1;
                if (beside) { x = names[0].Width + (analogReadings ? values[0].Width : 0) + LegendColumnGap; }
                if (x + more.Width > available) { more = Text($"+{UnnamedAnalogInputs}", size, AxisText); }
                if (beside)
                {
                    // One row and one column: the count is beside the only name. It gets its width first,
                    // and then a long name ends in an ellipsis, or the reading goes (review of PR #1357).
                    columnWidth = available - more.Width;
                    analogReadings &= columnWidth - LegendColumnGap - values[0].Width >= Math.Min(names[0].Width, leastNameWidth);
                    x = Math.Min(columnWidth, names[0].Width + (analogReadings ? values[0].Width : 0) + LegendColumnGap);
                }
                UnnamedCountRight = Inset + x + more.Width;
                DrawText(ctx, more, new Point(Inset + x, bottom + (rows - 1) * lineHeight));
            }
            DrawRows(0, shown, columns, columnWidth);
            bottom = LegendTop + rows * lineHeight;
        }
        if (lanes > 0)
        {
            var columnWidth = LegendColumnWidth(_laneLegendColumnWidth, _laneLegendValueWidth, available, lanes,
                maximumNameWidth, shortLaneNameWidth);
            var columns = Math.Max(1, (int)(available / columnWidth));
            var rowsHeight = (lanes + columns - 1) / columns * lineHeight;
            var band = (height - axisRows - bottom - rowsHeight) * DigitalLanes.Band(lanes, analog > 0);
            if (band >= lanes * MinimumLaneHeight
                && SideLegendFits(columnWidth, _laneLegendColumnWidth, _laneLegendValueWidth, leastNameWidth))
            {
                DrawRows(analog, lanes, columns, columnWidth);
                hasLanes = true;
            }
        }
        return (bottom, width - Inset, hasLanes);

        // The channels of two boards, or 16 at large text, do not fit in the columns above, and a strip with all of them
        // left the traces a line. Then the columns take half of the width, and name as many channels as they hold.
        (double, double, bool)? SideLegendOfMany()
        {
            var stripColumns = LegendStrip(_legendColumnWidth, _legendValueWidth, available, analog,
                maximumNameWidth, shortNameWidth, leastNameWidth).Columns;
            if (height - axisRows - LegendTop - (analog + stripColumns - 1) / stripColumns * lineHeight >= LeastTracesUnderStrip) { return null; }
            var rows = (int)((height - LegendTop) / lineHeight);
            for (var columns = MaximumCutSideColumns; columns > 0 && rows >= FewestLegendRows; columns--)
            {
                var columnWidth = Math.Min(
                    Math.Min(_legendColumnWidth, _legendValueWidth + maximumNameWidth + LegendColumnGap),
                    width * MaximumCutSideLegendShare / columns);
                if (!SideLegendFits(columnWidth, _legendColumnWidth, _legendValueWidth, leastNameWidth)) { continue; }
                var left = width - Inset - columns * columnWidth + LegendColumnGap;
                var shown = ShownInStrip(analog, columns, rows);
                for (var i = 0; i < shown; i++)
                {
                    DrawLabel(i, left + i / rows * columnWidth, LegendTop + i % rows * lineHeight, columnWidth);
                }
                if (shown < analog)
                {
                    UnnamedAnalogInputs = analog - shown;
                    var more = Text($"+{UnnamedAnalogInputs} more", size, AxisText);
                    var x = left + (columns - 1) * columnWidth;
                    UnnamedCountRight = x + more.Width;
                    DrawText(ctx, more, new Point(x, LegendTop + (rows - 1) * lineHeight));
                }
                return (LegendTop, left - LegendColumnGap, false);
            }
            return null;
        }

        // A strip fills each row from left to right.
        void DrawRows(int first, int count, int columns, double columnWidth)
        {
            for (var i = 0; i < count; i++)
            {
                DrawLabel(first + i, Inset + i % columns * columnWidth, bottom + i / columns * lineHeight, columnWidth);
            }
            bottom += (count + columns - 1) / columns * lineHeight;
        }

        void DrawLabel(int i, double x, double y, double columnWidth)
        {
            // A name too long for its column ends in an ellipsis; the value and the unit show in full.
            var name = names[i];
            var value = analogReadings || series[i].IsDigital ? values[i] : null;
            var nameWidth = Math.Max(1, columnWidth - LegendColumnGap - (value?.Width ?? 0));
            // The widest name sets the column, so it is as wide as its room but for the rounding.
            if (name.Width > nameWidth + 0.01)
            {
                // Whole pixels, so a value that is a little wider or narrower reuses the text.
                name = Text(series[i].Name, size, TextBrushFor(series[i]), Math.Max(1, Math.Floor(nameWidth)));
            }
            if (nameWidth + 1 >= Math.Min(names[i].Width, leastNameWidth))
            {
                if (series[i].IsDigital) { NamedLanes++; }
                else { NamedAnalogInputs++; }
            }
            DrawText(ctx, name, new Point(x, y));
            if (value is not null) { DrawText(ctx, value, new Point(x + name.Width, y)); }
        }
    }

    /// <summary>
    /// Whether columns of <paramref name="columnWidth"/> hold every channel's value, unit and gap
    /// and at least <paramref name="minimumNameWidth"/> of its name (or the whole label, when the
    /// widest label is shorter than that).
    /// </summary>
    /// <param name="columnWidth">The width of one column at the side.</param>
    /// <param name="widest">The widest label, with the gap after it.</param>
    /// <param name="widestValue">The widest value text (" 1.234 V").</param>
    /// <param name="minimumNameWidth">The least name width that still tells the channels apart.</param>
    public static bool SideLegendFits(double columnWidth, double widest, double widestValue, double minimumNameWidth) =>
        columnWidth >= Math.Min(widest, widestValue + minimumNameWidth + LegendColumnGap);

    /// <summary>
    /// How many of <paramref name="count"/> channels a strip names: all, or, when
    /// <paramref name="rowsThatFit"/> do not hold them, one place less than those rows have. "+12 more"
    /// takes that place (#1351).
    /// </summary>
    internal static int ShownInStrip(int count, int columns, double rowsThatFit)
    {
        var places = columns * Math.Floor(rowsThatFit);
        return count <= places ? count : (int)places - 1;
    }

    /// <summary>
    /// The columns of the analog legend in the strip: as <see cref="LegendColumnWidth"/> gives them, but
    /// fewer when they do not hold a value and enough of its name, down to one (#1351). In a pop-up
    /// window of 326 x 235 at 1.3x text, two columns had room for the values only, and no reading said
    /// which input it was. <see cref="ShownInStrip"/> limits the rows.
    /// </summary>
    internal static (int Columns, double Width) LegendStrip(double widest, double widestValue, double available, int count,
        double maximumNameWidth, double shortNameWidth, double leastNameWidth)
    {
        var width = LegendColumnWidth(widest, widestValue, available, count, maximumNameWidth, shortNameWidth);
        var columns = Math.Max(1, (int)(available / width));
        if (SideLegendFits(width, widest, widestValue, leastNameWidth)) { return (columns, width); }
        for (; columns > 1; columns--)
        {
            // The same number of columns can be wider first.
            width = available / columns;
            if (SideLegendFits(width, widest, widestValue, leastNameWidth)) { return (columns, width); }
        }
        // The last column needs no gap after it.
        return (1, available + LegendColumnGap);
    }

    /// <summary>
    /// The columns and rows of a legend at the side (#982): as many rows as
    /// <paramref name="height"/> holds, as few columns as hold <paramref name="count"/> channels,
    /// and the channels then spread evenly over those columns.
    /// </summary>
    public static (int Columns, int Rows) SideLegendGrid(int count, double height, double lineHeight)
    {
        count = Math.Max(1, count);
        var fit = Math.Max(1, (int)(height / lineHeight));
        var columns = (count + fit - 1) / fit;
        return (columns, (count + columns - 1) / columns);
    }

    /// <summary>
    /// The unit row, time label row and caption strip heights, and the least gutter width, for an
    /// axis text size. They grow with the text, so that larger labels fit their rows (#865).
    /// </summary>
    public static (double UnitRow, double TimeLabel, double Caption, double MinimumGutter) AxisMetrics(double axisFontSize)
    {
        var k = axisFontSize / DefaultAxisFontSize;
        return (UnitRowHeight * k, TimeLabelHeight * k, CaptionHeight * k, MinimumGutter * k);
    }

    /// <summary>
    /// The legend's line pitch and the widest name before the ellipsis, for a legend text size (#865).
    /// </summary>
    public static (double LineHeight, double MaximumNameWidth) LegendMetrics(double legendFontSize)
    {
        var k = legendFontSize / DefaultLegendFontSize;
        return (LegendLineHeight * k, MaximumLegendNameWidth * k);
    }

    /// <summary>
    /// The width of one legend column: the widest label, but with room for a name of at most
    /// <see cref="MaximumLegendNameWidth"/>, and never so wide that fewer than
    /// <see cref="MinimumLegendColumns"/> columns fit (or fewer than <paramref name="count"/>, when
    /// there are fewer channels than that). One long channel name used to widen every column, so 16
    /// channels took 16 rows and left the traces almost no height (#797 review). A longer name now
    /// ends in an ellipsis. A short name (<see cref="ShortLegendNameLength"/> characters or fewer)
    /// does not: when it does not fit beside the value in that width, the column is wider and
    /// fewer columns are used (#1020). At 1.3x text on a 384 dp phone, "AI10 0.000 V" was wider
    /// than one third of the strip, and the legend showed "AI…" for AI10 to AI15. The column is
    /// never wider than <see cref="MinimumShortNameColumns"/> columns allow, so that the legend
    /// keeps room for the traces; a short name that is still too wide ends in an ellipsis.
    /// </summary>
    /// <param name="widest">The widest label, with the gap after it.</param>
    /// <param name="widestValue">The widest value text (" 1.234 V").</param>
    /// <param name="available">The width of the strip.</param>
    /// <param name="count">The number of channels.</param>
    /// <param name="maximumNameWidth">The widest name before the ellipsis; larger with larger text.</param>
    /// <param name="shortNameWidth">The widest short name, which is never cut.</param>
    public static double LegendColumnWidth(double widest, double widestValue, double available, int count,
        double maximumNameWidth = MaximumLegendNameWidth, double shortNameWidth = 0)
    {
        var width = Math.Min(
            Math.Min(widest, widestValue + maximumNameWidth + LegendColumnGap),
            available / Math.Clamp(count, 1, MinimumLegendColumns));
        if (shortNameWidth <= 0) { return width; }
        var shortLabel = Math.Min(widest, widestValue + shortNameWidth + LegendColumnGap);
        return Math.Max(width, Math.Min(shortLabel, available / Math.Clamp(count, 1, MinimumShortNameColumns)));
    }

    /// <summary>
    /// Widens <paramref name="min"/> and <paramref name="max"/> to take in every finite value of the
    /// first <paramref name="count"/> samples. A non-finite sample would make the range infinite,
    /// and the tick loops would never end, so it is left out of the range (and of the trace).
    /// </summary>
    /// <remarks>
    /// Whole blocks are read from their summaries. Only the oldest block, when some of its samples
    /// have left the buffer, is read sample by sample. In the iOS simulator, reading all 240,000
    /// samples of 16 channels at 1 kHz cost 3.3 ms a redraw (#1016).
    /// </remarks>
    public static void WidenToFiniteRange(double[] values, int count, ChannelSeries.Block[] blocks,
        int firstBlockStart, ref double min, ref double max)
    {
        var k = 0;
        if (firstBlockStart < 0)
        {
            for (var i = 0; i < Math.Min(count, firstBlockStart + ChannelSeries.BlockSize); i++)
            {
                var v = values[i];
                if (!double.IsFinite(v)) { continue; }
                if (v < min) { min = v; }
                if (v > max) { max = v; }
            }
            k = 1;
        }
        for (; firstBlockStart + k * ChannelSeries.BlockSize < count; k++)
        {
            if (blocks[k].Min < min) { min = blocks[k].Min; }
            if (blocks[k].Max > max) { max = blocks[k].Max; }
        }
    }

    /// <summary>
    /// Splits the first <paramref name="count"/> samples into runs and decimates each run, in one
    /// pass. A run is a stretch of finite values; it also ends where a sample's time is more than
    /// <paramref name="maxGap"/> seconds after the sample before it. In a run, each column of
    /// <see cref="DecimationColumnWidth"/> pixels keeps its lowest and its highest sample, in time
    /// order. Writes the indices of the kept samples to <paramref name="kept"/>, marks in
    /// <paramref name="figureStarts"/> each one that starts a run, and returns how many it kept.
    /// </summary>
    /// <param name="keys">What sets each sample's x: x = <paramref name="xOrigin"/> +
    /// (key - <paramref name="keyOrigin"/>) x <paramref name="scale"/>.
    /// The plot passes the times, or the indices when every sample has the same time. A key that
    /// goes down (an out-of-order frame) ends the column, as any sample outside it does.</param>
    /// <param name="blocks">The block summaries of the samples (see
    /// <see cref="ChannelSeries.CopyTo(double[], double[], ChannelSeries.Block[], out int)"/>), or
    /// null to read every sample. The result is the same either way.</param>
    /// <param name="firstBlockStart">Where the first block starts in <paramref name="values"/>.</param>
    /// <param name="start">The first sample to read; the samples before it are left out (#1230).</param>
    /// <remarks>
    /// <para>
    /// No peak is lost: inside one column the line only goes between its lowest and its highest
    /// point, so the trace covers the same height as with every point. A run with fewer points than
    /// columns keeps every point. Measured with 16 channels and 3,000 points each (100 Hz, 30 s):
    /// one column per pixel and four points per column (first, lowest, highest, last) made a redraw
    /// 1.5 to 2.6 times slower than the 600-point trace before #799; two points per 2 px column cost
    /// the same as that trace.
    /// </para>
    /// <para>
    /// This runs for 240,000 samples on each redraw at 16 channels x 1 kHz. As three passes over
    /// every sample (the x of each sample, an iterator over the runs, and the decimation of each
    /// run) it cost 16 ms of a 22 ms redraw in the iOS simulator, the iterator alone about 9 ms
    /// (#1016). Now it is one pass, and a sample is in the column when its x is between the column's
    /// edges: two compares a sample, not a divide and a floor.
    /// </para>
    /// <para>
    /// With <paramref name="blocks"/>, a block of samples that has no non-finite sample, no pause
    /// and no step back in time, and that lies inside the column, is taken from its summary: its lowest and its highest
    /// sample, which are the ones the samples would give. Only the samples near the edges of the
    /// columns are read one by one. At 1 kHz a 2 px column on a phone holds about 90 samples. In the
    /// iOS simulator this pass went from 7.6 ms to 2.5 ms a redraw.
    /// </para>
    /// </remarks>
    public static int DecimateRuns(double[] values, double[] times, double[] keys, int count, double maxGap,
        double keyOrigin, double xOrigin, double scale, int[] kept, bool[] figureStarts,
        ChannelSeries.Block[]? blocks = null, int firstBlockStart = 0, int start = 0)
    {
        const double w = DecimationColumnWidth;
        const int b = ChannelSeries.BlockSize;
        var n = 0;
        var i = start;
        while (i < count)
        {
            if (!double.IsFinite(values[i])) { i++; continue; }
            // A run starts at i. Each turn of this loop is one column.
            var figureStart = true;
            while (true)
            {
                // The column holds x from left (inclusive) to right (exclusive). Both edges are
                // checked: a sample with an older time than the one before it (an out-of-order
                // frame) can go back into an earlier column (#1029 review).
                var left = Math.Floor((xOrigin + (keys[i] - keyOrigin) * scale) / w) * w;
                var right = left + w;
                int low = i, high = i;
                double lowest = values[i], highest = lowest;
                i++;
                // The first block that starts at or after i.
                var boundary = i + (b - (i - firstBlockStart) % b) % b;
                for (; i < count; i++)
                {
                    if (blocks != null && i == boundary)
                    {
                        boundary += b;
                        ref readonly var block = ref blocks[(i - firstBlockStart) / b];
                        var end = Math.Min(i + b, count);
                        // In time order, a block whose first and last samples are in the column
                        // has every sample in it. A block cut by count (a frozen window, #1230) is
                        // read sample by sample: its summary takes in samples after count, and a
                        // peak there was drawn inside the window (review of PR #1250). The newest
                        // block of a buffer holds only the samples it has, so this reads at most
                        // its few samples one by one, with the same result.
                        if (i + b <= count && !block.HasNonFinite && !block.HasBackwardStep && block.MaxStep <= maxGap
                            && xOrigin + (keys[i] - keyOrigin) * scale >= left
                            && xOrigin + (keys[end - 1] - keyOrigin) * scale < right)
                        {
                            if (block.Min < lowest) { low = i + block.MinAt; lowest = block.Min; }
                            if (block.Max > highest) { high = i + block.MaxAt; highest = block.Max; }
                            i = end - 1;
                            continue;
                        }
                    }
                    var v = values[i];
                    var x = xOrigin + (keys[i] - keyOrigin) * scale;
                    if (!double.IsFinite(v) || times[i] - times[i - 1] > maxGap || x >= right || x < left)
                    {
                        break;
                    }
                    if (v < lowest) { low = i; lowest = v; }
                    if (v > highest) { high = i; highest = v; }
                }
                kept[n] = Math.Min(low, high);
                figureStarts[n++] = figureStart;
                figureStart = false;
                if (low != high)
                {
                    kept[n] = Math.Max(low, high);
                    figureStarts[n++] = false;
                }
                // The column ended. The run goes on only if the next sample is finite and on time.
                if (i >= count || !double.IsFinite(values[i]) || times[i] - times[i - 1] > maxGap) { break; }
            }
        }
        return n;
    }

    /// <summary>
    /// Leaves in <paramref name="kept"/> only the samples of a digital input that its trace needs: the
    /// first and the last one of each run, and each one with a new level. The samples between them are
    /// on the same line, and most redraws of a digital input then draw a few points. Returns how many
    /// are left.
    /// </summary>
    internal static int KeepEdges(double[] values, int[] kept, bool[] figureStarts, int count)
    {
        var n = 0;
        for (var k = 0; k < count; k++)
        {
            var endsRun = k == count - 1 || figureStarts[k + 1];
            if (!figureStarts[k] && !endsRun && values[kept[k]] == values[kept[n - 1]]) { continue; }
            kept[n] = kept[k];
            figureStarts[n++] = figureStarts[k];
        }
        return n;
    }

    /// <summary>
    /// Draws <paramref name="text"/> at <paramref name="origin"/> from its recorded glyphs. Drawing a
    /// <see cref="FormattedText"/> lays out its lines again on every call, so a cached text still
    /// cost the legend 7 to 8 ms a redraw on a Galaxy A16 (#1016). The glyphs are recorded the first
    /// time and drawn as they are after that.
    /// </summary>
    private void DrawText(DrawingContext ctx, FormattedText text, Point origin)
    {
        if (!_usedDrawings.TryGetValue(text, out var drawing))
        {
            if (!_drawings.TryGetValue(text, out drawing))
            {
                drawing = new DrawingGroup();
                using (var record = drawing.Open()) { record.DrawText(text, default); }
            }
            _usedDrawings[text] = drawing;
        }
        using (ctx.PushTransform(Matrix.CreateTranslation(origin.X, origin.Y))) { drawing.Draw(ctx); }
    }

    /// <summary>
    /// The text, from the last render when it drew the same string at the same size and brush.
    /// Shaping a text is the most expensive step of a redraw on a phone: on a Galaxy A16 the legend
    /// alone cost 11 to 14 ms of a 19 to 25 ms render at 16 channels (#1016). The labels that do not
    /// change (names, units, most ticks) are shaped once.
    /// </summary>
    /// <param name="maxWidth">0 for the whole text; otherwise one line that ends in an ellipsis past this width.</param>
    private FormattedText Text(string text, double size, IBrush brush, double maxWidth = 0)
    {
        var key = (text, size, brush, maxWidth);
        if (!_usedTexts.TryGetValue(key, out var formatted))
        {
            if (!_texts.TryGetValue(key, out formatted))
            {
                formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    AppFonts.Drawn, size, brush);
                if (maxWidth > 0)
                {
                    formatted.MaxTextWidth = maxWidth;
                    formatted.MaxLineCount = 1;
                    formatted.Trimming = TextTrimming.CharacterEllipsis;
                }
            }
            _usedTexts[key] = formatted;
        }
        return formatted;
    }

    /// <summary>
    /// The value range the plot shows for data from <paramref name="min"/> to <paramref name="max"/>:
    /// 5 % of the data's span added above and below, so no peak touches the edge (#796), and never
    /// less than <see cref="AnalogAxis.LIVE_MINIMUM_SPAN"/>, centred on the data, so the noise of a
    /// quiet input draws as a thin band and a flat signal as a line across the middle (#861).
    /// </summary>
    public static (double Min, double Max) PaddedRange(double min, double max)
    {
        var pad = (max - min) * RangePadding;
        var centre = (min + max) / 2;
        var half = Math.Max((max - min) / 2 + pad, AnalogAxis.LIVE_MINIMUM_SPAN / 2);
        return (centre - half, centre + half);
    }

    /// <summary>
    /// The multiples of <paramref name="step"/> from <paramref name="min"/> to <paramref name="max"/>,
    /// at most <see cref="MaximumTicks"/> of them, so a range that is too large for its step can never
    /// keep the render in a loop.
    /// </summary>
    public static IEnumerable<double> Ticks(double min, double max, double step)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || !(step > 0)) { yield break; }
        var first = Math.Ceiling(min / step - 1e-9);
        for (var i = 0; i < MaximumTicks; i++)
        {
            var value = (first + i) * step;
            if (value > max + step * 1e-9) { yield break; }
            yield return value;
        }
    }

    /// <summary>
    /// The smallest step of the form 1, 2 or 5 × 10ⁿ that is at least <paramref name="rough"/>.
    /// </summary>
    public static double NiceStep(double rough)
    {
        if (!double.IsFinite(rough) || rough <= 0) { return 1; }
        var decade = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        // A relative tolerance, so a rough step of exactly 0.2 is not pushed up to 0.5 by binary noise.
        if (decade >= rough * (1 - 1e-9)) { return decade; }
        if (2 * decade >= rough * (1 - 1e-9)) { return 2 * decade; }
        if (5 * decade >= rough * (1 - 1e-9)) { return 5 * decade; }
        return 10 * decade;
    }

    /// <summary>
    /// A time-axis step of at least <paramref name="rough"/> seconds that a person reads easily: 1, 2
    /// or 5 × 10ⁿ up to 5 s, then 10, 15 and 30 s, then 1, 2, 5, 10, 15, 30 and 60 minutes.
    /// </summary>
    public static double NiceTimeStep(double rough)
    {
        if (rough <= 5) { return NiceStep(rough); }
        foreach (var step in ClockSteps)
        {
            if (step >= rough) { return step; }
        }
        return Math.Ceiling(rough / 3600) * 3600;
    }

    /// <summary>
    /// The label of the time tick at <paramref name="seconds"/> after the stream started: "2.5 s" or
    /// "20 s" while the window ends inside the first minute, "1:20" (m:ss) after that, so all labels
    /// on the axis have the same form. A step below one second after the first minute adds its
    /// decimals ("1:15.25"): a frozen window zoomed in by a pinch (#1230) has ticks 10 ms apart,
    /// and "m:ss" gave them all the same label.
    /// </summary>
    /// <param name="seconds">The tick's time.</param>
    /// <param name="step">The space between ticks, which sets the decimals below one second.</param>
    /// <param name="windowEnd">The newest time on the axis.</param>
    /// <param name="culture">The culture for the decimal separator.</param>
    public static string FormatElapsed(double seconds, double step, double windowEnd, IFormatProvider culture)
    {
        if (windowEnd < 60)
        {
            return step < 1
                ? $"{AnalogAxis.Format(seconds, step, culture)} s"
                : $"{Math.Round(seconds).ToString("0", culture)} s";
        }

        var decimals = step < 1 ? AnalogAxis.DecimalsFor(step) : 0;
        // In whole units of the last decimal, so 59.999 at two decimals carries to the next second.
        var unit = Math.Pow(10, decimals);
        var units = Math.Round(seconds * unit);
        var time = TimeSpan.FromSeconds(Math.Floor(units / unit));
        // TotalHours, not the h part, which starts again at 0 after each day.
        var clock = time.TotalHours >= 1
            ? ((int)time.TotalHours).ToString(CultureInfo.InvariantCulture) + time.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture)
            : time.ToString(@"m\:ss", CultureInfo.InvariantCulture);
        if (decimals == 0) { return clock; }
        var fraction = (long)(units - Math.Floor(units / unit) * unit);
        var separator = NumberFormatInfo.GetInstance(culture).NumberDecimalSeparator;
        return clock + separator + fraction.ToString("D" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }
}
