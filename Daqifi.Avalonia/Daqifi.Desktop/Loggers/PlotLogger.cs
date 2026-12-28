using Daqifi.Desktop.Channel;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TickStyle = OxyPlot.Axes.TickStyle;

namespace Daqifi.Desktop.Logger;

public partial class PlotLogger : ObservableObject, ILogger, IMathTraces
{
    #region Private Data
    private PlotModel _plotModel;
    private readonly Stopwatch _stopwatch = new();
    private readonly DispatcherTimer _renderTimer;
    private long _lastUpdateMilliSeconds;

    /// <summary>
    /// What the last redraw cost the UI thread, in milliseconds, as <see cref="RedrawCostMs"/>
    /// estimates it. <see cref="IsRedrawDue"/> uses it for one interval only: an idle plot must not wait
    /// for an old redraw again when new data comes.
    /// </summary>
    private double _lastRedrawCostMs;

    /// <summary>The render tick's own work on its last redraw, in milliseconds.</summary>
    private double _lastTickWorkMs;

    /// <summary>When the render timer last ticked (stopwatch ms), and whether that tick redrew.</summary>
    private long _lastTickMs = -1;
    private bool _lastTickRedrew;
    private long _lastStatsMilliSeconds;

    /// <summary>
    /// Set by the drain when a point lands and cleared by the render tick when it redraws, both on the
    /// UI thread under <c>PlotModel.SyncRoot</c>. Lets a plot with nothing new skip the redraw, so the
    /// faster cadence costs nothing while the device is idle.
    /// </summary>
    private bool _hasNewData;

    /// <summary>
    /// Samples <see cref="Log(DataSample)"/> has accepted and the render tick has not yet moved into
    /// the series. The hand-off between the device transport thread and the UI thread (issue #595):
    /// the transport thread only enqueues here, and never takes <c>PlotModel.SyncRoot</c>, so a long
    /// redraw, or any other UI-thread job that holds the plot lock, can never stop the device reader.
    /// Lock-free, and safe for several devices' transport threads at once.
    /// </summary>
    private readonly ConcurrentQueue<DataSample> _pendingSamples = new();

    /// <summary>Samples in <see cref="_pendingSamples"/>, kept with <see cref="Interlocked"/>.</summary>
    private int _pendingCount;

    /// <summary>
    /// 1 when <see cref="Log(DataSample)"/> dropped a pending sample because the UI thread had not
    /// drained the queue for a long time. The next drain then breaks every line once, so the plot
    /// shows a gap where it lost points instead of joining across them.
    /// </summary>
    private int _pendingOverflowed;

    /// <summary><see cref="MAX_PENDING_SAMPLES"/>, or a smaller cap a test sets.</summary>
    private readonly int _maxPendingSamples = MAX_PENDING_SAMPLES;
    private int _precision = 4;

    /// <summary>The points of every live series, and what the plot draws of them. Changed only under <c>PlotModel.SyncRoot</c>.</summary>
    private readonly LivePointBuffers _buffers = new();

    private string _plotStatsSummary = EMPTY_PLOT_STATS_SUMMARY;

    /// <summary>
    /// Where the plot settings are kept between runs, or null when they are not kept (tests, and any
    /// plot built with the parameterless constructor). Set only after the saved values are applied, so
    /// applying them does not write them straight back.
    /// </summary>
    private LiveGraphSettingsStore? _settingsStore;

    // The parameterless constructor keeps the axis as it was before issue #499 (Auto, elapsed labels);
    // the app's plot takes the saved settings, or LiveGraphSettings' defaults on a new install.
    private LiveGraphWindow _timeWindow = LiveGraphWindow.Auto;
    private LiveGraphTimeLabels _timeLabels = LiveGraphTimeLabels.From(TimeLabelMode.Elapsed);
    private LiveGraphDisplay _display = LiveGraphDisplay.From(LiveGraphDisplayMode.Strip);

    /// <summary>The key of the hidden time axis that the Sweep echoes draw on.</summary>
    internal const string SWEEP_ECHO_AXIS_KEY = "SweepEcho";

    /// <summary>The gap in front of the Sweep write position, as a part of the window: 2%, 0.2 s of 10 s.</summary>
    internal const double SWEEP_GAP_FRACTION = 0.02;

    /// <summary>
    /// The hidden time axis of the Sweep echoes. It covers the end of the last sweep, from the gap to
    /// the window's end, and it is drawn only on the part of the plot to the right of the gap. So the
    /// echoes draw the live point lists as they are, with increasing X: no copy, and OxyPlot's
    /// visible-range search and decimation still work.
    /// </summary>
    private readonly ElapsedTimeAxis _sweepEchoAxis;

    /// <summary>
    /// In Sweep mode, a second series for each channel that draws the end of the last sweep on
    /// <see cref="_sweepEchoAxis"/>. It shares the channel's points, colour and visibility. Empty in
    /// Strip mode. Changed only under <c>PlotModel.SyncRoot</c>.
    /// </summary>
    private readonly Dictionary<(string deviceSerial, string channelName), LiveLineSeries> _sweepEchoes = [];

    /// <summary>True when a pan or zoom holds the view: the time axis no longer shows one sweep, so the echoes hide.</summary>
    private bool _heldByMove;

    /// <summary>
    /// The X that "Time ago" labels count back from: the newest X while following, held while paused
    /// so the labels of a held view do not change. NaN before the first sample.
    /// </summary>
    private double _labelNowX = double.NaN;

    /// <summary>
    /// True while the user holds the view (issue #499). Samples keep arriving into
    /// <see cref="LoggedPoints"/>, trimmed as usual; each series draws a copy of its points taken when
    /// the pause began, so the held view does not empty as the live buffer trims. Only UI-thread code
    /// reads or writes this, under <c>PlotModel.SyncRoot</c> where the series are touched.
    /// </summary>
    private bool _isPaused;
    #endregion

    #region Render cadence
    /// <summary>
    /// Minimum time between live-plot redraws while something has changed, in milliseconds. The render
    /// timer ticks every 16 ms, so a 24 ms minimum lands on every second tick: about 32 ms apart, or 30
    /// frames a second (issue #944; 40 ms gave every third tick, about 20 fps). 24 ms is between two tick
    /// multiples on purpose: the timer restarts only after its handler returns and has jitter, so the
    /// second tick comes 32 to 34 ms after the last redraw. A 33 ms floor would catch it only some of the
    /// time and the frames would judder, and 16 ms would miss every tick that jitter brings in early.
    /// Upstream WPF redrew once a second, which made the trace step visibly.
    /// The per-pixel decimation <see cref="AddChannelSeries"/> turns on caps the geometry each redraw
    /// draws; transforming the buffered points to screen space still scales with how many there are.
    /// </summary>
    internal const long REDRAW_INTERVAL_MS = 24;

    /// <summary>
    /// How often <see cref="PlotStatsSummary"/> and the once-a-minute QA breadcrumb are recomputed, in
    /// milliseconds. Kept at upstream's one second, separate from <see cref="REDRAW_INTERVAL_MS"/>: the
    /// summary walks every buffered point, the UI harness reads it as a once-a-second value, and nobody
    /// gains from recomputing it twenty times as often.
    /// </summary>
    internal const long STATS_INTERVAL_MS = 1000;

    /// <summary><see cref="LivePointBuffers.MAX_LIVE_POINTS"/>, lower in tests so the budget is reached with few samples.</summary>
    internal int MaxLivePoints { init => _buffers.MaxPoints = value; }

    /// <summary>
    /// The most samples the live plot holds between two drains. When the UI thread does not drain
    /// for a long time, the oldest pending samples are dropped from the PLOT (never from the session
    /// database, which has its own queue). This keeps memory and the next drain bounded however long
    /// the UI stalls: 262,144 samples is 4.6 s of 16 channels at 3518 Hz, more than one full live
    /// window (5,000 points a series). A full queue costs one drain of about 0.7 s, measured on the
    /// bench board after a 20 s UI stall; the usual drain, one redraw interval's worth, is far less.
    /// </summary>
    internal const int MAX_PENDING_SAMPLES = 1 << 18;

    /// <summary>The render timer's interval, in milliseconds: about 60 ticks a second.</summary>
    internal const long RENDER_TIMER_INTERVAL_MS = 16;

    /// <summary>
    /// How many times its own cost a redraw waits before the next one (issue #595). A redraw that
    /// costs the UI thread C milliseconds is followed by at least 3C of other work, so the live plot
    /// takes at most about a third of the UI thread and input, layout and the other panes stay
    /// responsive. Below about 8 ms a redraw, <see cref="REDRAW_INTERVAL_MS"/> still sets the pace,
    /// and above about 83 ms <see cref="SpacedIntervalMs"/> gives less, but at least half.
    /// </summary>
    internal const long REDRAW_COST_FACTOR = 3;

    /// <summary>
    /// The longest interval that <see cref="REDRAW_COST_FACTOR"/> asks for, in milliseconds: the plot keeps
    /// moving at four frames a second while a redraw costs 125 ms or less. A dearer redraw gets fewer
    /// frames: see <see cref="MAX_FREE_TIME_MS"/>.
    /// </summary>
    internal const long MAX_REDRAW_INTERVAL_MS = 250;

    /// <summary>
    /// The UI thread is free after each redraw for as long as the redraw took, up to this time (#1434). With
    /// only the limit above, a redraw of 250 ms made the next one due at once. The render timer goes before
    /// input, so clicks did not run at all. The limit here is for one long stall, such as a sleep of the
    /// computer: it must not hold the plot for the same time again.
    /// </summary>
    internal const long MAX_FREE_TIME_MS = 1000;

    /// <summary>
    /// The time from the start of one redraw to the start of the next: <paramref name="factor"/> times what
    /// the last one cost, between <see cref="REDRAW_INTERVAL_MS"/> and <see cref="MAX_REDRAW_INTERVAL_MS"/>,
    /// and never without the free time of <see cref="MAX_FREE_TIME_MS"/>. The phone's plot uses it too.
    /// </summary>
    internal static long SpacedIntervalMs(double lastRedrawCostMs, double factor) => Math.Max(
        Math.Clamp((long)Math.Ceiling(lastRedrawCostMs * factor), REDRAW_INTERVAL_MS, MAX_REDRAW_INTERVAL_MS),
        (long)Math.Ceiling(lastRedrawCostMs + Math.Min(lastRedrawCostMs, MAX_FREE_TIME_MS)));

    /// <summary>
    /// Whether enough time has passed since the last redraw for another one. The interval is
    /// <see cref="REDRAW_INTERVAL_MS"/>, stretched by what the last redraw cost the UI thread
    /// (<see cref="SpacedIntervalMs"/>).
    /// </summary>
    internal static bool IsRedrawDue(long nowMs, long lastRedrawMs, double lastRedrawCostMs = 0) =>
        nowMs - lastRedrawMs >= RedrawIntervalMs(lastRedrawCostMs);

    /// <summary>The interval <see cref="IsRedrawDue"/> applies for a given last redraw cost.</summary>
    internal static long RedrawIntervalMs(double lastRedrawCostMs) =>
        SpacedIntervalMs(lastRedrawCostMs, REDRAW_COST_FACTOR);

    /// <summary>
    /// Estimates what a redraw cost the UI thread from how late the next render-timer tick came.
    /// OxyPlot does most of a redraw after the tick returns: the view lays out, clears its canvas and
    /// builds a shape for every stretch of every line. None of that is visible to this class, but it
    /// all delays the next tick, which is due <see cref="RENDER_TIMER_INTERVAL_MS"/> later. Any other
    /// UI-thread work counts too, which is the point: a busy UI thread gets fewer redraws.
    /// <para>The tick's own work is already inside the gap and is not added again: Avalonia restarts a
    /// <c>DispatcherTimer</c> only after its Tick handler returns, so the gap is the handler, then the
    /// interval, then any work that delayed the tick. A 25 ms handler and an on-time tick give a 41 ms
    /// gap, which is 25 ms of work, not 50. The handler time is the floor, for a gap that timer jitter
    /// made shorter than handler plus interval.</para>
    /// </summary>
    /// <param name="tickGapMs">Time from the start of the redrawing tick to the start of the next tick.</param>
    /// <param name="tickWorkMs">The redrawing tick's own work: the drain and the model update.</param>
    internal static double RedrawCostMs(long tickGapMs, double tickWorkMs) =>
        Math.Max(tickWorkMs, tickGapMs - RENDER_TIMER_INTERVAL_MS);

    /// <summary>Whether the plot-stats summary is due a recompute. Strictly greater, as upstream's tick was.</summary>
    internal static bool IsStatsDue(long nowMs, long lastStatsMs) => nowMs - lastStatsMs > STATS_INTERVAL_MS;
    #endregion

    #region Plot-stats UIA hook
    // Ground-truth summary of what the live plot is rendering, surfaced as a single
    // machine-readable string so an out-of-process UI test can assert the plot is showing
    // believable data while streaming (issue #560). OxyPlot draws every point to one canvas
    // and exposes no per-point UI Automation elements, so the harness cannot walk the tree
    // for points; this property is bound to an (invisible) UIA element's Name in
    // LiveGraphPane.xaml, mirroring the LoggingStatusText hook. Format (invariant culture):
    //   "series={count};points={n};nonfinite={n};last={y};min={y};max={y};firstx={x};lastx={x}"
    // where series = PlotModel.Series.Count, points = real sample points across all series
    // (gap markers excluded), nonfinite = real samples whose VALUE is NaN/Inf (expected 0),
    // last/min/max are the latest-in-time / extent sample values ("NaN" when no data), and
    // firstx/lastx are the rendered axis-X span in elapsed ms — the time-axis anchor (issue #573).
    // Derived from the formatter so the empty value can never drift from the real format.
    private static readonly string EMPTY_PLOT_STATS_SUMMARY = BuildPlotStatsSummary(0, []);

    /// <summary>
    /// Machine-readable summary of the live plot's rendered content, updated about once a
    /// second while streaming. Exposed for out-of-process UI automation (issue #560); not
    /// shown to users. See the format note above.
    /// </summary>
    public string PlotStatsSummary
    {
        get => _plotStatsSummary;
        private set => SetProperty(ref _plotStatsSummary, value);
    }
    #endregion

    #region Properties
    public PlotModel PlotModel
    {
        get => _plotModel;
        set
        {
            _plotModel = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// True while the time axis is held for inspection instead of following the live edge. The Pause
    /// button and any pan or zoom of the time axis set it; Follow live, Reset zoom and a cleared plot
    /// clear it.
    /// </summary>
    public bool IsPaused => _isPaused;

    /// <summary>The time-window choices the plot settings offer.</summary>
    public IReadOnlyList<LiveGraphWindow> TimeWindows => LiveGraphWindow.All;

    /// <summary>
    /// How much time the X axis shows while it follows the live edge: Auto fits everything buffered;
    /// a fixed window keeps the newest sample at the right edge. Each series keeps every point inside
    /// the window, up to its share of <see cref="LivePointBuffers.MAX_LIVE_POINTS"/>, so only at a high rate or with
    /// many channels is a long window partly empty on the left.
    /// </summary>
    public LiveGraphWindow TimeWindow
    {
        get => _timeWindow;
        set
        {
            value ??= LiveGraphWindow.Auto;
            if (_timeWindow == value)
            {
                return;
            }

            _timeWindow = value;
            lock (PlotModel.SyncRoot)
            {
                ApplyFollowWindowLocked();
            }

            PlotModel.InvalidatePlot(true);
            OnPropertyChanged();
            SaveSettings();
        }
    }

    /// <summary>The time-label choices the plot settings offer.</summary>
    public IReadOnlyList<LiveGraphTimeLabels> TimeLabelChoices => LiveGraphTimeLabels.All;

    /// <summary>
    /// What the time axis labels read: time before the newest sample, time since the stream started,
    /// or the PC's time of day (issue #499). The ticks land on round values of the label.
    /// </summary>
    public LiveGraphTimeLabels TimeLabels
    {
        get => _timeLabels;
        set
        {
            value ??= LiveGraphTimeLabels.All[0];
            if (_timeLabels == value)
            {
                return;
            }

            _timeLabels = value;
            lock (PlotModel.SyncRoot)
            {
                ApplyFollowWindowLocked();
            }

            PlotModel.InvalidatePlot(true);
            OnPropertyChanged();
            SaveSettings();
        }
    }

    /// <summary>The display-mode choices the plot settings offer.</summary>
    public IReadOnlyList<LiveGraphDisplay> DisplayChoices => LiveGraphDisplay.All;

    /// <summary>
    /// Strip scrolls the trace with the newest sample at the right edge. Sweep holds the axis still
    /// from 0 to the window and writes the trace over the last sweep, behind a gap (issue #499).
    /// Sweep needs a fixed window, so with Auto it uses <see cref="LiveGraphWindow.Default"/>, and its
    /// labels always count from the left edge. A change returns the view to the live edge.
    /// </summary>
    public LiveGraphDisplay Display
    {
        get => _display;
        set
        {
            value ??= LiveGraphDisplay.All[0];
            if (_display == value)
            {
                return;
            }

            // A held view was held in the other mode's terms.
            FollowLive();
            _display = value;
            lock (PlotModel.SyncRoot)
            {
                ApplyFollowWindowLocked();
            }

            PlotModel.InvalidatePlot(true);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSweep));
            SaveSettings();
        }
    }

    /// <summary>True in Sweep mode, where the time-label setting does not apply.</summary>
    public bool IsSweep => _display.Mode == LiveGraphDisplayMode.Sweep;

    public DateTime? FirstTime { get; set; }

    private bool _hasPlotData;

    /// <summary>
    /// True once a sample has been drained into the plot, false again after <see cref="ClearPlot"/>.
    /// The Live Graph pane shows its plot only while this is true (#616): an empty model draws
    /// OxyPlot's default 0 to 100 axes. The active-channel count is not a substitute, because a
    /// channel can be on with no sample yet, and a disconnect drops the channel but keeps the trace.
    /// Raised on the UI thread, outside the plot lock, only when the value changes.
    /// </summary>
    public bool HasPlotData
    {
        get => _hasPlotData;
        private set
        {
            if (SetProperty(ref _hasPlotData, value))
            {
                PauseCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public Dictionary<(string deviceSerial, string channelName), List<DataPoint>> LoggedPoints => _buffers.Points;

    public Dictionary<(string deviceSerial, string channelName), LiveLineSeries> LoggedChannels { get; } = [];

    /// <summary>
    /// The decimals the analog axis labels prefer ("Y-axis decimals"). The axis spaces its ticks no
    /// closer than <c>10^-Precision</c> while that still leaves two ticks in view, so its labels fit
    /// in that many decimals; zoomed in further, it uses a finer step and the decimals that step
    /// needs (issue #781, <see cref="AnalogAxis.PreferredMinimumStep"/>). Before, the labels were
    /// rounded to this many decimals, which gave two ticks the same label when they were closer.
    /// </summary>
    public int Precision
    {
        get => _precision;
        set
        {
            _precision = value;
            foreach (var axis in AnalogAxes) { axis.PreferredMinimumStep = MinimumStepFor(_precision); }
            PlotModel.InvalidatePlot(true);
            OnPropertyChanged();
            SaveSettings();
        }
    }

    /// <summary>The finest analog tick spacing whose labels fit in <paramref name="decimals"/> decimals.</summary>
    private static double MinimumStepFor(int decimals) => Math.Pow(10, -decimals);

    public bool ShowingMajorXAxisGrid
    {
        get => PlotModel.Axes[2].MajorGridlineThickness > 0;
        set
        {
            PlotModel.Axes[2].MajorGridlineThickness = value ? 1 : 0;
            PlotModel.InvalidatePlot(true);
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool ShowingMinorXAxisGrid
    {
        get => PlotModel.Axes[2].MinorGridlineThickness > 0;
        set
        {
            PlotModel.Axes[2].MinorGridlineThickness = value ? 1 : 0;
            PlotModel.InvalidatePlot(true);
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool ShowingMajorYAxisGrid
    {
        get => PlotModel.Axes[0].MajorGridlineThickness > 0;
        set
        {
            foreach (var axis in AnalogAxes) { axis.MajorGridlineThickness = value ? 1 : 0; }
            PlotModel.InvalidatePlot(true);
            OnPropertyChanged();
            SaveSettings();
        }
    }

    public bool ShowingMinorYAxisGrid
    {
        get => PlotModel.Axes[0].MinorGridlineThickness > 0;
        set
        {
            foreach (var axis in AnalogAxes) { axis.MinorGridlineThickness = value ? 1 : 0; }
            PlotModel.InvalidatePlot(true);
            OnPropertyChanged();
            SaveSettings();
        }
    }
    #endregion

    #region Constructor
    private readonly LoggingManager? _loggingManager;

    // Read at each use, not in the constructor: the first read builds the app's instance.
    private IReadOnlyList<IChannel> SubscribedChannels =>
        (_loggingManager ?? LoggingManager.Instance).SubscribedChannels;

    /// <summary>A plot whose pending queue holds at most <paramref name="maxPendingSamples"/>
    /// samples. For tests, so the overflow path can be reached with a few samples.</summary>
    internal PlotLogger(int maxPendingSamples) : this()
    {
        _maxPendingSamples = maxPendingSamples;
    }

    /// <summary>A plot that reads the channels of <paramref name="loggingManager"/>. For tests, so
    /// they do not need the app host, which <see cref="LoggingManager.Instance"/> needs.</summary>
    internal PlotLogger(LoggingManager loggingManager) : this()
    {
        _loggingManager = loggingManager;
    }

    /// <summary>
    /// The app's plot: applies the settings <paramref name="settingsStore"/> kept from the last run,
    /// and saves them there whenever one changes.
    /// </summary>
    public PlotLogger(LiveGraphSettingsStore settingsStore) : this()
    {
        var settings = settingsStore.Load();
        TimeWindow = LiveGraphWindow.FromSeconds(settings.WindowSeconds);
        TimeLabels = LiveGraphTimeLabels.From(settings.TimeLabels);
        Display = LiveGraphDisplay.From(settings.Display);
        Precision = settings.Precision;
        ShowingMajorXAxisGrid = settings.MajorXGrid;
        ShowingMinorXAxisGrid = settings.MinorXGrid;
        ShowingMajorYAxisGrid = settings.MajorYGrid;
        ShowingMinorYAxisGrid = settings.MinorYGrid;
        _settingsStore = settingsStore;
    }

    public PlotLogger()
    {
        Cursors = new CursorsViewModel(CursorSources, secondsPerUnit: 1 / ElapsedTimeFormat.MS_PER_SECOND);
        Cursors.PropertyChanged += OnCursorsChanged;
        PlotModel = new PlotModel();

        var analogAxis = new AnalogAxis
        {
            Position = AxisPosition.Left,
            TickStyle = TickStyle.None,
            MajorGridlineStyle = LineStyle.Solid,
            MinorGridlineStyle = LineStyle.Solid,
            TitleFontSize = 12,
            TitleFontWeight = FontWeights.Bold,
            MinimumPadding = 0.1,
            MaximumPadding = 0.1,
            PreferredMinimumStep = MinimumStepFor(_precision),
            MinimumAutoSpan = AnalogAxis.LIVE_MINIMUM_SPAN,
            AxisDistance = 5,
            Key = PlotModelFactory.ANALOG_AXIS_KEY,
            Title = PlotModelFactory.ANALOG_AXIS_TITLE
        };

        var digitalAxis = new DigitalLaneAxis { Key = PlotModelFactory.DIGITAL_AXIS_KEY };

        // The same axis as the Logged Data plot, so the two read time the same way: issue #585.
        var timeAxis = new ElapsedTimeAxis
        {
            Key = "Time"
        };

        OxyPlotDarkTheme.ApplyTo(PlotModel);
        OxyPlotDarkTheme.ApplyTo(analogAxis);
        OxyPlotDarkTheme.ApplyTo(digitalAxis);
        OxyPlotDarkTheme.ApplyTo(timeAxis);

        // After the time axis, so the time axis stays the one the channel series and the mouse use.
        _sweepEchoAxis = new ElapsedTimeAxis
        {
            Key = SWEEP_ECHO_AXIS_KEY,
            IsAxisVisible = false,
            IsPanEnabled = false,
            IsZoomEnabled = false
        };

        PlotModel.Axes.Add(analogAxis);
        PlotModel.Axes.Add(digitalAxis);
        PlotModel.Axes.Add(timeAxis);
        PlotModel.Axes.Add(_sweepEchoAxis);

        // A pan or zoom of the time axis while live holds the view (issue #499). AxisChanged is
        // obsolete in OxyPlot 2.2 but has no replacement and is still raised for every pan, zoom and
        // reset; the Logged Data plot's minimap relies on it the same way.
#pragma warning disable CS0618
        timeAxis.AxisChanged += OnTimeAxisChanged;
#pragma warning restore CS0618

        // We use our own legend so disable theirs
        PlotModel.IsLegendVisible = false;

        // WPF CompositionTarget.Rendering (per-frame callback) → a DispatcherTimer at
        // ~60fps; the handler throttles redraws to REDRAW_INTERVAL_MS and skips them when
        // nothing has changed. Normal priority, NOT DispatcherPriority.Render: Avalonia
        // renders on demand, and a below-Normal-priority timer risks never pumping on an
        // idle (static) UI — which is exactly the state a stalled plot produces (nothing
        // invalidates, so nothing renders, so render-priority jobs stay parked).
        _renderTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(RENDER_TIMER_INTERVAL_MS)
        };
        _renderTimer.Tick += CompositionTargetRendering;
        _renderTimer.Start();
        _stopwatch.Start();
    }
    #endregion

    public void Log(DataSample dataSample)
    {
        // Runs on the device transport thread, once per sample, so it must never wait for the UI
        // (issue #595). It used to take PlotModel.SyncRoot for each sample, and the UI thread holds
        // that lock while OxyPlot updates and draws the plot. A long draw then stopped the USB reader,
        // the board's buffer overflowed, and the session lost seconds of samples with no message. Now
        // this only enqueues; the render tick moves the samples into the series on the UI thread.
        if (dataSample is null)
        {
            return;
        }

        _pendingSamples.Enqueue(dataSample);
        if (Interlocked.Increment(ref _pendingCount) > _maxPendingSamples
            && _pendingSamples.TryDequeue(out _))
        {
            // The UI thread has not drained for seconds. Drop the oldest point from the plot rather
            // than grow without bound or make this thread wait.
            Interlocked.Decrement(ref _pendingCount);
            Volatile.Write(ref _pendingOverflowed, 1);
        }
    }

    /// <summary>
    /// Moves the samples <see cref="Log(DataSample)"/> queued into the series and point buffers. Runs
    /// on the UI thread; the render tick does the same work inline. Takes <c>PlotModel.SyncRoot</c>,
    /// which only UI-thread code holds, and raises the <c>PlotModel</c> change notification after
    /// releasing it when a new series was created.
    /// </summary>
    /// <returns>The number of samples moved.</returns>
    internal int DrainPendingSamples()
    {
        int drained;
        bool seriesChanged;
        lock (PlotModel.SyncRoot)
        {
            drained = DrainPendingSamplesLocked(out seriesChanged);
        }

        RaiseAfterDrain(drained, seriesChanged);
        return drained;
    }

    /// <summary>
    /// The change notifications a drain owes, raised after the plot lock is released. Shared by
    /// <see cref="DrainPendingSamples"/> and the render tick, so both drains notify the same way.
    /// </summary>
    private void RaiseAfterDrain(int drained, bool seriesChanged)
    {
        if (seriesChanged)
        {
            OnPropertyChanged(nameof(PlotModel));
        }

        if (drained > 0)
        {
            HasPlotData = true;
        }
    }

    /// <summary>
    /// The body of <see cref="DrainPendingSamples"/>. The caller must hold <c>PlotModel.SyncRoot</c>
    /// and must raise the <c>PlotModel</c> change notification after releasing it when
    /// <paramref name="seriesChanged"/> is true.
    /// </summary>
    /// <remarks>
    /// The work is bounded: it takes at most the samples that were queued when it started, so a
    /// producer that never pauses cannot keep the UI thread here, and the queue itself never holds
    /// more than <see cref="MAX_PENDING_SAMPLES"/>.
    /// </remarks>
    private int DrainPendingSamplesLocked(out bool seriesChanged)
    {
        seriesChanged = false;

        if (Interlocked.Exchange(ref _pendingOverflowed, 0) == 1)
        {
            // Points were dropped between the last drain and this one: break every line once.
            _buffers.BreakLines();
        }

        var budget = Volatile.Read(ref _pendingCount);
        var drained = 0;
        while (drained < budget && _pendingSamples.TryDequeue(out var dataSample))
        {
            Interlocked.Decrement(ref _pendingCount);
            seriesChanged |= AppendSample(dataSample);
            drained++;
        }

        // Once per changed batch, before the sweep echoes copy their styles. No work
        // on a steady stream, and no style decisions on the transport thread.
        if (seriesChanged)
        {
            TraceStyles.Apply(LoggedChannels.Select(pair =>
                (pair.Key.deviceSerial, pair.Key.channelName, (LineSeries)pair.Value)));
        }

        if (drained > 0)
        {
            _hasNewData = true;
            SyncTrackerIntervalLocked();
            ApplyFollowWindowLocked();
        }

        return drained;
    }

    /// <summary>
    /// Sets the time between two samples of the fastest line, so that the tracker shows
    /// <c>0:55.008</c> at 1 kHz and not the board clock's <c>0:55.0079999</c> (issue #1211). Runs once
    /// a drain, not once a sample. A held view keeps the value it was held with. The caller holds
    /// <c>PlotModel.SyncRoot</c>.
    /// </summary>
    private void SyncTrackerIntervalLocked()
    {
        if (!_isPaused && _buffers.SampleIntervalMs() is { } intervalMs)
        {
            SetTrackerInterval(intervalMs);
        }
    }

    /// <summary>The Sweep echoes read their time from their own axis.</summary>
    private void SetTrackerInterval(double intervalMs)
    {
        ((ElapsedTimeAxis)PlotModel.Axes[2]).TrackerSampleIntervalMs = intervalMs;
        _sweepEchoAxis.TrackerSampleIntervalMs = intervalMs;
    }

    /// <summary>
    /// Adds one sample to its channel's point buffer, creating the series on first sight. The caller
    /// must hold <c>PlotModel.SyncRoot</c>. Returns true when a series was created or changed colour.
    /// </summary>
    private bool AppendSample(DataSample dataSample)
    {
        var key = (dataSample.DeviceSerialNo, dataSample.ChannelName);
        var seriesChanged = false;

        if (!LoggedChannels.TryGetValue(key, out var series))
        {
            // The series may be absent because this is a new channel, or because ClearPlot()
            // removed it. Either way it is re-created here rather than dropping the sample.
            AddChannelSeries(dataSample.ChannelName, dataSample.DeviceSerialNo, dataSample.Type, dataSample.Color);
            seriesChanged = true;
        }
        // The raw strings, not the series' colour as text: a fallback or a named colour never equals its
        // text, so every sample would convert it again, and an unusable one would throw each time.
        // Ordinal, so that neither a culture nor a parser that reads case can change the answer.
        else if (!string.Equals(series.RawColor, dataSample.Color, StringComparison.Ordinal))
        {
            series.RawColor = dataSample.Color;
            series.Color = ChannelSeriesColor.ParseOrFallback(dataSample.Color);
            seriesChanged = true;
        }

        // A preview can change scale on an existing series. Its history can then have more than one unit, even after
        // the scaling is off, so the line has no unit until the plot is cleared.
        if (dataSample.Type == ChannelType.Analog
            && LoggedChannels[key].TakeUnit(dataSample.IsScaled ? dataSample.ScaledUnit : RecordedChannel.VOLTS))
        {
            LabelAnalogAxesLocked();
        }

        FirstTime ??= new DateTime(dataSample.TimestampTicks);

        // Ticks is 100 nanoseconds
        var deltaTime = (dataSample.TimestampTicks - FirstTime.Value.Ticks) / 10000.0;

        // Frames were lost in front of this sample (Core found the gap, issue #629): break the line
        // rather than draw it straight across the missing time.
        _buffers.Add(key, new DataPoint(deltaTime, dataSample.Value), dataSample.FollowsGap);
        return seriesChanged;
    }

    /// <summary>
    /// Consumes a device message
    /// </summary>
    /// <param name="dataSample"></param>
    public void Log(DeviceMessage dataSample)
    {
        // No-op
    }

    /// <summary>
    /// Creates a channel's line series and point buffer and registers both with the plot.
    /// </summary>
    /// <remarks>
    /// The caller must hold <c>PlotModel.SyncRoot</c> and raises the <c>PlotModel</c> change
    /// notification after releasing it. Since issue #595 the only caller is the drain, on the UI
    /// thread; the lock is what keeps OxyPlot's own update and render, which take the same lock, from
    /// seeing a half-updated series list.
    /// </remarks>
    private void AddChannelSeries(string channelName, string DeviceSerialNo, ChannelType channelType, string newColor)
    {
        var key = (DeviceSerialNo, channelName);

        var subscribedChannel = SubscribedChannels
            .FirstOrDefault(ch => ch.DeviceSerialNo == DeviceSerialNo && ch.RecordedName == channelName);

        // The label that the legend shows (#816), else one made from the serial alone.
        var deviceLabel = (subscribedChannel as AbstractChannel)?.DeviceLabel ?? DeviceLabels.ForStored(null, DeviceSerialNo);

        var newLineSeries = new LiveLineSeries
        {
            IsDigital = channelType == ChannelType.Digital,
            Title = channelName,
            Tag = key,
            RawColor = newColor,
            Color = ChannelSeriesColor.ParseOrFallback(newColor),
            // Collapse the points that land on one pixel column to that column's first, min, max and
            // last before drawing, so the geometry drawn is at most about four points per pixel of
            // width and a spike narrower than a pixel still shows. Every buffered point is still
            // transformed and grouped, so that part scales with the buffer (with a fixed window the
            // series draws a reduced copy, issue #961). The tracker reads every sample, so hover
            // values are unchanged (LiveLineSeries.TrackerPoints).
            Decimator = OxyPlot.Decimator.Decimate,
            DeviceLabel = deviceLabel,
            TrackerFormatString = PlotModelFactory.TrackerFormat(deviceLabel)
        };

        // Synchronize IsVisible with the IChannel
        if (subscribedChannel != null)
        {
            newLineSeries.IsVisible = subscribedChannel.IsVisible;
            newLineSeries.LaneOrder = subscribedChannel.Index;
            newLineSeries.Plot = subscribedChannel.Plot;
        }
        else if (_hiddenMath.Contains(new SignalKey(DeviceSerialNo, channelName)))
        {
            newLineSeries.IsVisible = false;
        }

        newLineSeries.YAxisKey = channelType switch
        {
            ChannelType.Analog => "Analog",
            ChannelType.Digital => PlotModelFactory.DIGITAL_AXIS_KEY,
            _ => newLineSeries.YAxisKey
        };

        // Structural Adds to the shared collections, under PlotModel.SyncRoot, which the caller (the
        // drain) holds. The caller raises the PlotModel change notification after releasing the lock.
        _buffers.AddChannel(key);
        // While paused the other series draw a copy taken when the pause began, so a series that
        // starts during the pause has nothing to show until Follow live.
        newLineSeries.ItemsSource = _isPaused ? new List<DataPoint>() : LoggedPoints[key];
        LoggedChannels.Add(key, newLineSeries);
        PlotModel.Series.Add(newLineSeries);
        LayOutValueAxesLocked();
    }

    /// <summary>The math channels that the user hid. A real channel keeps this itself. Under <c>PlotModel.SyncRoot</c>.</summary>
    private readonly HashSet<SignalKey> _hiddenMath = [];

    /// <inheritdoc />
    void IMathTraces.Show(SignalKey key, bool isVisible)
    {
        lock (PlotModel.SyncRoot)
        {
            if (isVisible) { _hiddenMath.Remove(key); }
            else { _hiddenMath.Add(key); }
            if (!LoggedChannels.TryGetValue((key.DeviceSerial, key.Name), out var series) || series.IsVisible == isVisible) { return; }
            series.IsVisible = isVisible;
            LayOutValueAxesLocked();
            ApplyFollowWindowLocked();
            PlotModel.InvalidatePlot(true);
        }
    }

    /// <inheritdoc />
    void IMathTraces.Remove(SignalKey key)
    {
        lock (PlotModel.SyncRoot)
        {
            // Values that still wait in the queue would make the trace again.
            DrainPendingSamplesLocked(out _);
            _hiddenMath.Remove(key);
            var trace = (key.DeviceSerial, key.Name);
            if (LoggedChannels.Remove(trace, out var series)) { PlotModel.Series.Remove(series); }
            if (_sweepEchoes.Remove(trace, out var echo)) { PlotModel.Series.Remove(echo); }
            _buffers.RemoveChannel(trace);
            LayOutValueAxesLocked();
            PlotModel.InvalidatePlot(true);
        }

        OnPropertyChanged(nameof(PlotModel));
    }

    /// <summary>The value axis of each analog plot, the one at the top first.</summary>
    private IEnumerable<AnalogAxis> AnalogAxes => PlotModel.Axes.Where(PlotModelFactory.IsAnalogAxis).Cast<AnalogAxis>();

    /// <summary>Places the plots and the lanes for the series of now. The caller holds <c>PlotModel.SyncRoot</c>.</summary>
    internal void LayOutValueAxesLocked()
    {
        PlotModelFactory.LayOutValueAxes(PlotModel);
        LabelAnalogAxesLocked();
    }

    /// <summary>Each analog plot names the unit that its own lines share.</summary>
    private void LabelAnalogAxesLocked()
    {
        foreach (var axis in AnalogAxes)
        {
            PlotModelFactory.LabelAnalogAxis(PlotModel, rawCounts: false,
                LoggedChannels.Values.Where(line => line is { IsDigital: false, HasUnit: true } && line.YAxisKey == axis.Key).Select(line => line.Unit),
                axis.Key);
        }
    }

    private bool _firstRenderTickLogged;

    private void CompositionTargetRendering(object? sender, EventArgs e) => RenderTick(_stopwatch.ElapsedMilliseconds);

    /// <summary>One tick of the render timer at <paramref name="now"/>, in stopwatch milliseconds.</summary>
    internal void RenderTick(long now)
    {
        if (!_firstRenderTickLogged)
        {
            // QA breadcrumb (2026-07-13 live-graph triage): discriminates "render tick
            // never fires" from "tick fires but the PlotView doesn't repaint".
            _firstRenderTickLogged = true;
            Common.Loggers.AppLogger.Instance.Information("Plot render tick active (first tick fired).");
        }

        if (_lastTickRedrew && _lastTickMs >= 0)
        {
            _lastRedrawCostMs = RedrawCostMs(now - _lastTickMs, _lastTickWorkMs);
        }

        _lastTickMs = now;
        _lastTickRedrew = false;
        if (!IsRedrawDue(now, _lastUpdateMilliSeconds, _lastRedrawCostMs))
        {
            return;
        }

        _lastRedrawCostMs = 0; // paid; the next tick measures this redraw, if there is one
        var tickStart = Stopwatch.GetTimestamp();

        int drained;
        bool seriesChanged;
        lock (PlotModel.SyncRoot)
        {
            // Move what the transport thread queued since the last redraw into the series. Here, on
            // the UI thread and on the redraw's own cadence, so the transport thread never waits for
            // this lock (issue #595).
            drained = DrainPendingSamplesLocked(out seriesChanged);

            // Mirror each subscribed channel's visibility and name onto its series. A change here needs
            // a redraw even when no new sample has arrived, e.g. a channel hidden while the device is idle.
            var layoutChanged = false;
            // The names of now, not those of the recording: the lane, the tracker and the saved image
            // must agree with the legend after a rename (#1278). Two equal names stay apart here.
            var names = LoggingManager.RecordedNamesFor(SubscribedChannels);
            foreach (var (channel, name) in names)
            {
                // The series is keyed by the name the samples carry, which is not the channel's
                // current name after a rename during the session (#668).
                var key = (channel.DeviceSerialNo, channel.RecordedName);
                if (LoggedChannels.TryGetValue(key, out var series))
                {
                    if (series.IsVisible != channel.IsVisible)
                    {
                        series.IsVisible = channel.IsVisible;
                        layoutChanged = true;
                    }

                    if (series.Plot != channel.Plot)
                    {
                        series.Plot = channel.Plot;
                        layoutChanged = true;
                    }

                    if (series.Title != name)
                    {
                        series.Title = name;
                        layoutChanged = true;
                    }
                }
            }

            if (layoutChanged)
            {
                LayOutValueAxesLocked();
                // The Sweep echoes follow their channel.
                ApplyFollowWindowLocked();
            }

            // A paused view draws a snapshot, so new samples alone need no redraw; a new series
            // still needs its first update.
            if ((_hasNewData && !_isPaused) || seriesChanged || layoutChanged)
            {
                _hasNewData = false;
                PlotModel.InvalidatePlot(true);
                _lastTickRedrew = true;
            }

            if (IsStatsDue(now, _lastStatsMilliSeconds))
            {
                UpdatePlotStatsSummary();
                if (_lastStatsMilliSeconds % 60000 < 1000 && LoggedPoints.Count > 0)
                {
                    // QA breadcrumb: once a minute while channels exist, record what the
                    // plot layer believes it holds — points reaching here but not the
                    // screen indicts the view/invalidation side.
                    Common.Loggers.AppLogger.Instance.Information(
                        $"Plot tick: {PlotModel.Series.Count} series, " +
                        $"{LoggedPoints.Values.Sum(pl => pl.Count)} buffered points; stats: {PlotStatsSummary}");
                }
                _lastStatsMilliSeconds = now;
            }

            _lastUpdateMilliSeconds = now;
        }

        _lastTickWorkMs = Stopwatch.GetElapsedTime(tickStart).TotalMilliseconds;

        // Raised outside the lock, like every other change notification here.
        RaiseAfterDrain(drained, seriesChanged);
    }

    /// <summary>
    /// Recomputes <see cref="PlotStatsSummary"/> from the currently buffered points. Called from the
    /// render tick every <see cref="STATS_INTERVAL_MS"/> while holding <c>PlotModel.SyncRoot</c>.
    /// Every mutation of the per-channel collections — the drain's point-append and
    /// <see cref="AddChannelSeries"/>'s series creation — takes that same lock, so enumerating the
    /// point lists here is consistent (no torn reads, no structural-modification race).
    /// Gap markers are inserted as <c>DataPoint.Undefined</c> (NaN X); a real sample always has a
    /// finite X (elapsed ms), so an NaN X distinguishes a gap from data and lets a genuinely
    /// non-finite sample VALUE still be counted (nonfinite) rather than hidden.
    /// </summary>
    private void UpdatePlotStatsSummary()
    {
        PlotStatsSummary = BuildPlotStatsSummary(PlotModel.Series.Count, LoggedPoints.Values);
    }

    /// <summary>
    /// Builds the <see cref="PlotStatsSummary"/> string from a series count and the per-series
    /// point lists. Pure and side-effect-free so it can be unit-tested without a live PlotModel.
    /// Gap markers (<c>DataPoint.Undefined</c>, i.e. NaN X) are excluded from the point count and
    /// never mistaken for a non-finite sample value; <c>nonfinite</c> counts only real samples
    /// (finite X) whose VALUE (Y) is NaN/Inf; <c>last</c> is the value at the greatest X seen.
    /// <c>firstx</c>/<c>lastx</c> are the smallest/greatest axis X (elapsed ms) across finite-valued
    /// samples — the harness's window onto the time-axis anchor (issue #573).
    /// </summary>
    internal static string BuildPlotStatsSummary(int seriesCount, IEnumerable<List<DataPoint>> pointLists)
    {
        long points = 0;
        long nonFinite = 0;
        var min = double.NaN;
        var max = double.NaN;
        var last = double.NaN;
        var firstX = double.NaN;
        var lastX = double.NegativeInfinity;

        foreach (var pointList in pointLists)
        {
            for (var i = 0; i < pointList.Count; i++)
            {
                var point = pointList[i];
                if (double.IsNaN(point.X))
                {
                    // Gap marker (DataPoint.Undefined), not data.
                    continue;
                }

                points++;

                var y = point.Y;
                if (double.IsNaN(y) || double.IsInfinity(y))
                {
                    nonFinite++;
                    continue;
                }

                // y is finite here (the non-finite values were counted and skipped above), so the
                // NaN test is only ever true before the first value lands — the same
                // nothing-seen-yet sentinel firstX uses on the next line.
                if (double.IsNaN(min) || y < min)
                {
                    min = y;
                }

                if (double.IsNaN(max) || y > max)
                {
                    max = y;
                }

                if (double.IsNaN(firstX) || point.X < firstX)
                {
                    firstX = point.X;
                }

                if (point.X >= lastX)
                {
                    lastX = point.X;
                    last = y;
                }
            }
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "series={0};points={1};nonfinite={2};last={3:R};min={4:R};max={5:R};firstx={6:R};lastx={7:R}",
            seriesCount, points, nonFinite, last, min, max,
            firstX, double.IsNegativeInfinity(lastX) ? double.NaN : lastX);
    }

    public void ClearPlot()
    {
        // The structural clears take PlotModel.SyncRoot, the lock the drain, AddChannelSeries, the
        // render tick and OxyPlot's own update and render hold, so a clear can never interleave with
        // them and tear the collections (issue #759). Samples still queued from before the clear are
        // discarded with it: they belong to the acquisition being cleared.
        bool wasPaused;
        lock (PlotModel.SyncRoot)
        {
            while (_pendingSamples.TryDequeue(out _))
            {
                Interlocked.Decrement(ref _pendingCount);
            }

            Volatile.Write(ref _pendingOverflowed, 0);
            LoggedChannels.Clear();
            _buffers.Clear();
            PlotModelFactory.LabelAnalogAxis(PlotModel, rawCounts: false, []);
            _sweepEchoes.Clear();
            PlotModel.Annotations.Clear();
            PlotModel.Series.Clear();
            LayOutValueAxesLocked();

            // A new acquisition starts at the live edge and shows all of its values, not in a view held
            // or zoomed over the last one.
            // Its first trace does not wait for the last redraw of the old one (#1434).
            _lastRedrawCostMs = 0;
            _lastTickRedrew = false;
            wasPaused = _isPaused;
            _isPaused = false;
            _heldByMove = false;
            FirstTime = null;
            SetTrackerInterval(double.NaN);
            PlotModel.ResetAllAxes();
            ApplyFollowWindowLocked();
            PlotModel.InvalidatePlot(true);
        }

        if (wasPaused)
        {
            Cursors.IsOn = false;
            OnPropertyChanged(nameof(IsPaused));
        }

        // Raised outside the lock, like every other change notification here: no binding handler may
        // run while the plot lock is held.
        PlotStatsSummary = EMPTY_PLOT_STATS_SUMMARY;
        HasPlotData = false;
        OnPropertyChanged(nameof(LoggedChannels));
        OnPropertyChanged(nameof(LoggedPoints));
        OnPropertyChanged(nameof(PlotModel));
    }

    #region Commands
    [RelayCommand]
    private void ZoomInX()
    {
        PlotModel.Axes[2].ZoomAtCenter(1.25);
        PlotModel.InvalidatePlot(true);
    }

    [RelayCommand]
    private void ZoomOutX()
    {
        PlotModel.Axes[2].ZoomAtCenter(0.8);
        PlotModel.InvalidatePlot(true);
    }

    [RelayCommand]
    private void ZoomInY()
    {
        foreach (var axis in AnalogAxes) { axis.ZoomAtCenter(1.25); }
        PlotModel.InvalidatePlot(true);
    }

    [RelayCommand]
    private void ZoomOutY()
    {
        foreach (var axis in AnalogAxes) { axis.ZoomAtCenter(0.8); }
        PlotModel.InvalidatePlot(true);
    }

    [RelayCommand]
    private void ResetZoomLiveGraph()
    {
        PlotModel.ResetAllAxes();
        FollowLive();
        PlotModel.InvalidatePlot(true);
    }

    /// <summary>Holds the time axis at what is on screen now (issue #499).</summary>
    [RelayCommand(CanExecute = nameof(HasPlotData))]
    private void Pause() => EnterPause(freezeAxis: true);

    /// <summary>Returns the time axis to the live edge and the series to the live points.</summary>
    [RelayCommand]
    private void FollowLive()
    {
        lock (PlotModel.SyncRoot)
        {
            if (!_isPaused)
            {
                return;
            }

            _isPaused = false;
            _heldByMove = false;
            foreach (var (key, series) in LoggedChannels)
            {
                series.ItemsSource = LoggedPoints[key];
            }

            PlotModel.Axes[2].Reset();
            ApplyFollowWindowLocked();
        }

        Cursors.IsOn = false;
        PlotModel.InvalidatePlot(true);
        OnPropertyChanged(nameof(IsPaused));
    }

    [RelayCommand]
    private Task SaveLiveGraphAsync() => GraphImageSaver.SaveAsync(PlotModel, "Save Live Graph");
    #endregion

    #region Cursors
    /// <summary>
    /// Two cursors that measure the live graph. A picture that moves cannot be measured, so they hold it
    /// as Pause does, and Follow live takes them away.
    /// </summary>
    public CursorsViewModel Cursors { get; }

    private void OnCursorsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CursorsViewModel.IsOn) || !Cursors.IsOn) { return; }
        // Before the first sample there is nothing to hold, and an empty copy would hide what comes.
        if (!HasPlotData) { Cursors.IsOn = false; }
        else if (!_isPaused) { EnterPause(freezeAxis: true); }
    }

    /// <summary>The lines on the screen. They draw a copy while the plot is held, so this needs no lock on the points.</summary>
    private IReadOnlyList<CursorSource> CursorSources()
    {
        lock (PlotModel.SyncRoot)
        {
            return
            [
                .. LoggedChannels.Values
                    .Where(line => line.IsVisible && line.ItemsSource is List<DataPoint> { Count: > 0 })
                    .Select(line => new CursorSource(line.Title, CursorSource.BrushOf(line.Color),
                        line.IsDigital ? string.Empty : line.Unit ?? string.Empty, (List<DataPoint>)line.ItemsSource)),
            ];
        }
    }
    #endregion

    #region Follow live and pause (issue #499)
    /// <summary>
    /// Stops following the live edge. Each series switches to a copy of its points, so the view
    /// holds while the live buffers keep filling and trimming: at most one extra copy of the capped
    /// buffer per series, however long the pause lasts.
    /// </summary>
    /// <param name="freezeAxis">True to hold the time axis at its current range. False when the user
    /// already moved it, by a pan or zoom that OxyPlot has applied.</param>
    private void EnterPause(bool freezeAxis)
    {
        lock (PlotModel.SyncRoot)
        {
            if (_isPaused)
            {
                // A pan or zoom of a plot that is already held moves the time axis off the sweep, so
                // the echoes hide, as they do after a pan from live.
                if (!freezeAxis && !_heldByMove)
                {
                    _heldByMove = true;
                    ApplyFollowWindowLocked();
                    PlotModel.InvalidatePlot(true);
                }

                return;
            }

            // Set first: the Zoom below raises AxisChanged, which must find the plot already paused.
            _isPaused = true;
            var timeAxis = PlotModel.Axes[2];
            if (freezeAxis && timeAxis.ActualMaximum > timeAxis.ActualMinimum)
            {
                timeAxis.Zoom(timeAxis.ActualMinimum, timeAxis.ActualMaximum);
            }

            foreach (var (key, series) in LoggedChannels)
            {
                series.ItemsSource = new List<DataPoint>(LoggedPoints[key]);
                // The copy holds every sample, so the tracker reads what is drawn.
                series.TrackerPoints = null;
            }

            // The echoes draw the same copies; after a pan or zoom they hide. Set after the Zoom above,
            // so whatever its AxisChanged did, the Pause button keeps the echoes in view.
            _heldByMove = !freezeAxis;
            ApplyFollowWindowLocked();
        }

        PlotModel.InvalidatePlot(true);
        OnPropertyChanged(nameof(IsPaused));
    }

    /// <summary>
    /// A pan or zoom of the time axis, by mouse, touch or the zoom buttons, holds the view where the
    /// user put it. A reset is not a user move: Reset zoom, Follow live and a cleared plot raise it.
    /// On a plot with no trace yet there is nothing to hold, so the move is undone instead: a pause
    /// there would give every series that starts later an empty snapshot, and a zoom left in place
    /// would hide the first samples outside a range chosen on an empty plot.
    /// </summary>
    private void OnTimeAxisChanged(object? sender, AxisChangedEventArgs e)
    {
        if (e.ChangeType == AxisChangeTypes.Reset)
        {
            return;
        }

        if (!HasPlotData)
        {
            lock (PlotModel.SyncRoot)
            {
                PlotModel.Axes[2].Reset();
            }

            return;
        }

        EnterPause(freezeAxis: false);
    }

    /// <summary>
    /// Sets the time axis' range for following the live edge: none for Auto, so OxyPlot fits the
    /// data, or the window ending at the newest sample. Until a full window has arrived the window
    /// starts at zero, so the trace grows from the left; with "Time ago" labels it ends at the newest
    /// sample from the start, so the labels never move. A paused or zoomed axis ignores this range
    /// (its view range wins), so it is safe to call at any time. Also sets what the labels read.
    /// The caller holds <c>PlotModel.SyncRoot</c>.
    /// </summary>
    private void ApplyFollowWindowLocked()
    {
        var timeAxis = (ElapsedTimeAxis)PlotModel.Axes[2];
        if (!_isPaused)
        {
            _labelNowX = _buffers.LatestX;
        }

        SyncDrawnPointsLocked();
        if (_display.Mode == LiveGraphDisplayMode.Sweep)
        {
            ApplySweepLocked(timeAxis);
            return;
        }

        SyncSweepEchoesLocked(shown: false);
        timeAxis.LabelMode = _timeLabels.Mode;
        timeAxis.LabelOffsetMs = _timeLabels.Mode switch
        {
            TimeLabelMode.TimeAgo when !double.IsNaN(_labelNowX) => -_labelNowX,
            TimeLabelMode.Clock when FirstTime is { } first => first.TimeOfDay.TotalMilliseconds,
            _ => 0
        };

        if (_timeWindow.Seconds == 0 || double.IsNaN(_buffers.LatestX))
        {
            timeAxis.Minimum = double.NaN;
            timeAxis.Maximum = double.NaN;
            return;
        }

        var span = _timeWindow.Seconds * ElapsedTimeFormat.MS_PER_SECOND;
        if (_timeLabels.Mode == TimeLabelMode.TimeAgo)
        {
            // The newest X itself, not (newest - span) + span: while the start is below zero it is
            // rounded, and the end then misses the 0:00 tick by one rounding step.
            timeAxis.Minimum = _buffers.LatestX - span;
            timeAxis.Maximum = _buffers.LatestX;
            return;
        }

        var minimum = Math.Max(0, _buffers.LatestX - span);
        timeAxis.Minimum = minimum;
        timeAxis.Maximum = minimum + span;
    }

    /// <summary>
    /// Points each series at what it should draw: the full list, or its reduced copy (issue #961), and
    /// then its tracker reads the full list. A held view draws its own copy of the full list, so a pan or
    /// zoom shows every sample. The caller holds <c>PlotModel.SyncRoot</c>.
    /// </summary>
    private void SyncDrawnPointsLocked()
    {
        _buffers.Sync(FollowSpanMs, PlotModel.PlotArea.Width);
        if (_isPaused)
        {
            return;
        }

        foreach (var (key, series) in LoggedChannels)
        {
            series.ItemsSource = _buffers.Drawn(key);
            series.TrackerPoints = _buffers.IsReduced ? LoggedPoints[key] : null;
        }
    }

    /// <summary>
    /// How much time the plot follows, in milliseconds: the window, or 0 for Auto in Strip mode.
    /// Sweep needs a fixed window, so there Auto gives <see cref="LiveGraphWindow.Default"/>.
    /// </summary>
    private double FollowSpanMs =>
        (_timeWindow.Seconds == 0 && _display.Mode == LiveGraphDisplayMode.Sweep
            ? LiveGraphWindow.Default.Seconds
            : _timeWindow.Seconds) * ElapsedTimeFormat.MS_PER_SECOND;

    /// <summary>
    /// Sweep mode (issue #499). The time axis shows the sweep that holds the newest sample, a whole
    /// window from a multiple of the window, so it moves only when the trace wraps, and its labels
    /// count from its left edge. To the right of the write position and a gap, the echoes draw the
    /// end of the last sweep. Uses the held X while paused, so a held view does not change. The
    /// caller holds <c>PlotModel.SyncRoot</c>.
    /// </summary>
    private void ApplySweepLocked(ElapsedTimeAxis timeAxis)
    {
        var span = FollowSpanMs;
        var now = double.IsNaN(_labelNowX) ? 0 : _labelNowX;
        var start = Math.Floor(now / span) * span;

        // After a pan or zoom the axis shows plain history, so it reads time since the stream started,
        // not time in the live sweep.
        timeAxis.LabelMode = TimeLabelMode.Elapsed;
        if (!_heldByMove)
        {
            timeAxis.Title = ElapsedTimeAxis.SWEEP_TITLE;
        }

        timeAxis.LabelOffsetMs = _heldByMove ? 0 : -start;
        timeAxis.Minimum = start;
        timeAxis.Maximum = start + span;

        // Where the last sweep shows again: past the write position and the gap. The first sweep has
        // no last sweep.
        var resume = now - start + span * SWEEP_GAP_FRACTION;
        var shown = !_heldByMove && start > 0 && resume < span;
        if (shown)
        {
            _sweepEchoAxis.StartPosition = resume / span;
            _sweepEchoAxis.EndPosition = 1;
            _sweepEchoAxis.Minimum = start - span + resume;
            _sweepEchoAxis.Maximum = start;
            _sweepEchoAxis.LabelOffsetMs = span - start;
        }

        SyncSweepEchoesLocked(shown);
    }

    /// <summary>
    /// Gives each channel series an echo in Sweep mode, with the series' points, colour and
    /// visibility, or removes the echoes in Strip mode. Cheap enough to run on every drain. The
    /// caller holds <c>PlotModel.SyncRoot</c>.
    /// </summary>
    private void SyncSweepEchoesLocked(bool shown)
    {
        if (_display.Mode != LiveGraphDisplayMode.Sweep)
        {
            foreach (var echo in _sweepEchoes.Values)
            {
                PlotModel.Series.Remove(echo);
            }

            _sweepEchoes.Clear();
            return;
        }

        foreach (var (key, series) in LoggedChannels)
        {
            if (!_sweepEchoes.TryGetValue(key, out var echo))
            {
                echo = new LiveLineSeries
                {
                    IsDigital = series.IsDigital,
                    XAxisKey = SWEEP_ECHO_AXIS_KEY,
                    Decimator = series.Decimator,
                    TrackerFormatString = series.TrackerFormatString
                };
                _sweepEchoes.Add(key, echo);
                PlotModel.Series.Add(echo);
            }

            echo.Title = series.Title;
            echo.YAxisKey = series.YAxisKey;
            echo.ItemsSource = series.ItemsSource;
            echo.TrackerPoints = series.TrackerPoints;
            echo.Color = series.Color;
            echo.Dashes = series.Dashes;
            echo.IsVisible = shown && series.IsVisible;
        }
    }

    private void SaveSettings() => _settingsStore?.Save(new LiveGraphSettings(
        WindowSeconds: _timeWindow.Seconds,
        TimeLabels: _timeLabels.Mode,
        Display: _display.Mode,
        Precision: _precision,
        MajorXGrid: ShowingMajorXAxisGrid,
        MinorXGrid: ShowingMinorXAxisGrid,
        MajorYGrid: ShowingMajorYAxisGrid,
        MinorYGrid: ShowingMinorYAxisGrid));
    #endregion
}