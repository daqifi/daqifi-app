using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.View;
using Daqifi.SignalLab;
using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Series;
using System.Collections.ObjectModel;
using Exception = System.Exception;
using Microsoft.EntityFrameworkCore;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia;
using Avalonia.Threading;

namespace Daqifi.Desktop.Logger;

public partial class DatabaseLogger : ObservableObject, ILogger, IDisposable
{
    #region Constants
    private const int MINIMAP_BUCKET_COUNT = 800;
    private const int MAIN_PLOT_BUCKET_COUNT = 2000;
    #endregion

    #region Private Data
    public ObservableCollection<LoggedSeriesLegendItem> LegendItems { get; } = new();
    public ObservableCollection<DeviceLegendGroup> DeviceLegendGroups { get; } = new();
    private Dictionary<string, int> _sessionDeviceFrequencyHz = new();
    private LoggedPlotGaps _plotGaps = new();
    private Dictionary<(string deviceSerial, string channelName), List<DataPoint>> _allSessionPoints = new();
    private readonly Dictionary<(string deviceSerial, string channelName), List<DataPoint>> _downsampledCache = new();
    private readonly Dictionary<(string deviceSerial, string channelName), LineSeries> _minimapSeries = new();

    private DateTime? _firstTime;

    /// <summary>The session that <see cref="Lab"/> knows.</summary>
    private LoggingSession? _labSession;
    private readonly AppLogger _appLogger = AppLogger.Instance;
    private readonly IDbContextFactory<LoggingContext> _loggingContext;
    private readonly PlotModelFactory _plotModelFactory;
    private readonly SessionSampleWriter _sampleWriter;
    private readonly SessionDataRepository _sessionDataRepository;
    private RectangleAnnotation _minimapSelectionRect;
    private RectangleAnnotation _minimapDimLeft;
    private RectangleAnnotation _minimapDimRight;
    private MinimapInteractionController _minimapInteraction;
    internal bool IsSyncingFromMinimap;
    private double _lastViewportMin = double.NaN;
    private double _lastViewportMax = double.NaN;
    private bool _viewportDirty;
    private DispatcherTimer _viewportThrottleTimer;
    private DispatcherTimer _settleTimer;
    private CancellationTokenSource? _fetchCts;

    /// <summary>Stops the read of every sample of the open session; null when none runs.</summary>
    private CancellationTokenSource? _envelopeCts;
    private Task _envelopeRead = Task.CompletedTask;
    private DispatcherTimer _statsTimer;

    /// <summary>
    /// True when <see cref="_allSessionPoints"/> holds every recorded sample of the open session (a
    /// session no longer than <see cref="SessionDataRepository.INITIAL_LOAD_POINTS"/>), so the
    /// visible-range statistics can be exact rather than estimated from the plotted points.
    /// </summary>
    private bool _sessionPointsComplete;

    /// <summary>The means of a session that is not held in full, from the read of every sample; null before
    /// it. <see cref="_plottedMeans"/> has those of the points on the plot, which a zoom reads again.</summary>
    private Dictionary<(string deviceSerial, string channelName), List<PartMean>>? _sessionMeans;
    private Dictionary<(string deviceSerial, string channelName), List<PartMean>>? _plottedMeans;

    /// <summary>
    /// How this logger reaches the UI thread. Do not remove the marshal: a session loads in the
    /// background, and it changes <see cref="LegendItems"/> and <see cref="DeviceLegendGroups"/>.
    /// Avalonia marshals a property change of a binding, but not a collection change.
    /// </summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    [ObservableProperty]
    private PlotModel _plotModel;

    /// <summary>
    /// PlotModel for the overview minimap showing downsampled data and a selection rectangle.
    /// </summary>
    [ObservableProperty]
    private PlotModel _minimapPlotModel;

    /// <summary>
    /// Controls visibility of the channel legend panel.
    /// </summary>
    [ObservableProperty]
    private bool _isLegendPanelVisible = true;

    /// <summary>
    /// Controls visibility of the visible-range statistics strip under the plot.
    /// </summary>
    [ObservableProperty]
    private bool _isStatsPanelVisible = true;

    /// <summary>
    /// The session currently displayed in the plot. Bound by the session info
    /// header to surface session-level metadata (frequency, etc.) above the
    /// chart. Null when no session is loaded.
    /// </summary>
    [ObservableProperty]
    private LoggingSession? _currentSession;

    /// <summary>
    /// Whether a session is open on the plot at all — a load that FINISHED, with or without
    /// anything to draw. False while nothing is open, and false for a load that threw, because
    /// <see cref="CurrentSession"/> is assigned only on the two paths that complete one.
    ///
    /// <para>Downstream addition (#262). This is the half of the pane's state that
    /// <see cref="HasSessionData"/> cannot express: that flag is false both when nothing is open
    /// and when an open session has no plottable samples, so a view keyed on it alone answered a
    /// click on an empty session with "No session selected" — directly under the list row it had
    /// just highlighted. <see cref="CurrentSession"/> already told the two apart; naming the
    /// question is what lets a reflection-resolved <c>IsVisible</c> binding ask it.</para>
    /// </summary>
    public bool IsSessionOpen => CurrentSession is not null;

    partial void OnCurrentSessionChanged(LoggingSession? value) => OnPropertyChanged(nameof(IsSessionOpen));

    /// <summary>
    /// Whether the last session that the user opened could not be read, so none is open. The empty
    /// state says so then, not "No session selected". Downstream addition.
    /// </summary>
    [ObservableProperty]
    private bool _sessionOpenFailed;

    /// <summary>
    /// Total number of samples in the currently displayed session. Surfaced
    /// in the session info header. Zero while no session is loaded.
    /// </summary>
    [ObservableProperty]
    private long _currentSessionSampleCount;

    /// <summary>
    /// Compact magnitude rendering of <see cref="CurrentSessionSampleCount"/>
    /// (e.g. <c>1.23M</c>) for the chart header. Reuses the same formatter as
    /// <see cref="LoggingSession.SampleCountDisplay"/> so the header and the
    /// session list rows stay visually consistent.
    /// </summary>
    public string CurrentSessionSampleCountDisplay =>
        LoggingSession.FormatAbbreviated(CurrentSessionSampleCount);

    /// <summary>
    /// The number of channels the open session put on the plot, so the header's SAMPLES tooltip
    /// can say what its count covers (#1220). Zero while no session is loaded. Downstream addition.
    /// </summary>
    [ObservableProperty]
    private int _currentSessionChannelCount;

    public string CurrentSessionSampleCountTooltip =>
        LoggingSession.DescribeSampleCount(CurrentSessionSampleCount, CurrentSessionChannelCount);

    partial void OnCurrentSessionChannelCountChanged(int value) =>
        OnPropertyChanged(nameof(CurrentSessionSampleCountTooltip));

    partial void OnCurrentSessionSampleCountChanged(long value)
    {
        OnPropertyChanged(nameof(CurrentSessionSampleCountDisplay));
        OnPropertyChanged(nameof(CurrentSessionSampleCountTooltip));
    }

    /// <summary>
    /// Indicates whether the open session put anything on the plot. Controls visibility of the
    /// minimap, the legend, and the empty-state placeholder — all three of which are about the
    /// DATA. It is not a proxy for "a session is selected": an open session with no plottable
    /// samples leaves this false, which is what <see cref="IsSessionOpen"/> exists to disambiguate.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVisibleChannels))]
    [NotifyCanExecuteChangedFor(nameof(SaveGraphCommand))]
    private bool _hasSessionData;

    // A hidden channel still belongs to the session. Keep the legend available to turn it back on.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVisibleChannels))]
    [NotifyCanExecuteChangedFor(nameof(SaveGraphCommand))]
    private bool _allChannelsHidden;

    public bool HasVisibleChannels => HasSessionData && !AllChannelsHidden;

    [RelayCommand]
    private void ShowAllChannels()
    {
        foreach (var item in LegendItems)
        {
            item.IsVisible = true;
        }
    }

    /// <summary>
    /// True while fetching high-fidelity data from the database in the background.
    /// Bound to a subtle progress indicator in the UI.
    /// </summary>
    [ObservableProperty]
    private bool _isRefiningData;
    #endregion

    #region Legend
    [RelayCommand]
    private void ToggleLegendPanel()
    {
        IsLegendPanelVisible = !IsLegendPanelVisible;
    }

    /// <summary>True once the person has opened or closed the statistics card themselves.</summary>
    private bool _statsPanelChosen;

    [RelayCommand]
    private void ToggleStatsPanel()
    {
        _statsPanelChosen = true;
        IsStatsPanelVisible = !IsStatsPanelVisible;
    }

    /// <summary>
    /// Opens the statistics card by default, or closes it when the plot area is short (#771), so a
    /// small window keeps its height for the plot. The card's toggle stays on screen either way.
    /// Once the person has opened or closed the card, their choice stays and this does nothing.
    /// </summary>
    internal void FitStatsPanelToPlotArea(bool plotAreaIsShort)
    {
        if (!_statsPanelChosen) { IsStatsPanelVisible = !plotAreaIsShort; }
    }
    #endregion

    #region Cursors
    /// <summary>Two cursors that measure the open session.</summary>
    public CursorsViewModel Cursors { get; }

    /// <summary>The spectrum and the histogram of the open session.</summary>
    public RecordedLabViewModel Lab { get; } = new();

    /// <summary>The lab looks at what is between the cursors, or at what the plot shows without them.</summary>
    private void ShowInLab()
    {
        if (CurrentSession is not { } session || _firstTime is not { } first) { return; }
        if (_labSession != session)
        {
            _labSession = session;
            Lab.SetRecording(new DatabaseRecording(session, _loggingContext), RecordedLabViewModel.SignalsOf(LegendItems));
        }

        var timeAxis = PlotModel.Axes.First(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        var (from, to) = Cursors is { IsOn: true, A: var a, B: var b } && double.IsFinite(a) && double.IsFinite(b)
            ? (Math.Min(a, b), Math.Max(a, b))
            : (timeAxis.ActualMinimum, timeAxis.ActualMaximum);
        Lab.SetRange(first, from, to);
    }

    /// <summary>The shown lines, with every recorded sample of a session that is held in full (see <see cref="ComputeVisibleStats"/>).</summary>
    private IReadOnlyList<CursorSource> CursorSources() => [.. LegendItems.Where(item => item.IsVisible).Select(CursorSourceOf)];

    private CursorSource CursorSourceOf(LoggedSeriesLegendItem item)
    {
        var key = item.ActualSeries.Tag is ValueTuple<string, string> tag ? tag : default;
        var all = _sessionPointsComplete ? _allSessionPoints.GetValueOrDefault(key) : null;
        var unit = item.Unit is null or RecordedChannel.DIGITAL_UNIT ? string.Empty : item.Unit;
        return new CursorSource(item.ChannelName, CursorSource.BrushOf(item.SeriesColor), unit,
            all ?? item.ActualSeries.ItemsSource as IReadOnlyList<DataPoint> ?? [], IsExact: all is not null)
        {
            Exact = all is null ? ExactReadOf(item) : null,
            MeanBetween = all is null && _plottedMeans?.GetValueOrDefault(key) is { } means ? (from, to) => PartMean.Over(means, from, to) : null,
        };
    }

    /// <summary>Reads all the samples of a line that the plot shows only some of. The times are those of the time axis.</summary>
    private ExactRead? ExactReadOf(LoggedSeriesLegendItem item)
    {
        if (CurrentSession is not { } session || _firstTime is not { } first) { return null; }
        var signal = new SignalKey(item.DeviceSerialNo, item.ChannelName);
        return new ExactRead((session, first, signal), (from, to, token) =>
            RecordedStatistics.Between(new DatabaseRecording(session, _loggingContext), signal, TicksAt(from), TicksAt(to), token));

        long TicksAt(double x) => first.Ticks + (long)Math.Round(x * TimeSpan.TicksPerMillisecond);
    }
    #endregion

    #region Visible-range statistics
    /// <summary>
    /// The unit the statistics write for raw ADC counts (#801), one time in each row: after each
    /// value it filled the columns, and the numbers touched (#1437).
    /// </summary>
    internal const string RAW_COUNTS_STATS_UNIT = "counts";

    /// <summary>
    /// Every plot update (pan, zoom, refined data arriving, a series shown or hidden) restarts the
    /// statistics timer, so the statistics are recomputed once the plot has been still for a moment
    /// rather than on every frame of a drag.
    /// </summary>
    private void OnPlotModelUpdated(object? sender, EventArgs e)
    {
        _statsTimer.Stop();
        _statsTimer.Start();
    }

    private void OnStatsTick(object? sender, EventArgs e)
    {
        _statsTimer.Stop();
        RefreshVisibleRangeStats();
    }

    /// <summary>
    /// Recomputes <see cref="LoggedSeriesLegendItem.VisibleStats"/> for every shown series over the
    /// time range the plot shows. A hidden series gets <see cref="VisibleRangeStats.Empty"/>.
    /// <para>Runs on the UI thread. That is cheap by construction: the exact path reads at most
    /// <see cref="SessionDataRepository.INITIAL_LOAD_POINTS"/> points across all channels, and the
    /// estimated path reads only the plotted points, which the downsampler caps per series.</para>
    /// </summary>
    internal void RefreshVisibleRangeStats()
    {
        var timeAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        if (timeAxis == null)
        {
            return;
        }

        var xMin = timeAxis.ActualMinimum;
        var xMax = timeAxis.ActualMaximum;
        foreach (var item in LegendItems)
        {
            item.VisibleStats = item.IsVisible
                ? ComputeVisibleStats(item.ActualSeries, xMin, xMax) with { Unit = item.Unit }
                : VisibleRangeStats.Empty;
        }

        ShowInLab();
    }

    private VisibleRangeStats ComputeVisibleStats(LineSeries series, double xMin, double xMax)
    {
        // A short session is held in full, so its statistics are exact. A long one is held only as a
        // sample, and the plotted points (refined from the database when zoomed in) are the best data
        // there is for the view; statistics over them are estimates and say so.
        if (_sessionPointsComplete
            && series.Tag is (string deviceSerial, string channelName)
            && _allSessionPoints.TryGetValue((deviceSerial, channelName), out var allPoints))
        {
            return VisibleRangeStats.Compute(allPoints, xMin, xMax, isExact: true);
        }

        if (series.ItemsSource is not IReadOnlyList<DataPoint> plotted) { return VisibleRangeStats.Empty; }

        var stats = VisibleRangeStats.Compute(plotted, xMin, xMax, isExact: false);
        return stats.Count > 0 && series.Tag is ValueTuple<string, string> key
            && _plottedMeans?.GetValueOrDefault(key) is { } means
            ? stats with { Mean = PartMean.Over(means, xMin, xMax) ?? stats.Mean }
            : stats;
    }
    #endregion

    /// <summary>The time limit of the top-up in a session load; a test sets its own.</summary>
    internal TimeSpan TopUpBudget
    {
        get => _sessionDataRepository.TopUpBudget;
        set => _sessionDataRepository.TopUpBudget = value;
    }

    #region Constructor
    public DatabaseLogger(IDbContextFactory<LoggingContext> loggingContext)
    {
        _loggingContext = loggingContext;
        Cursors = new CursorsViewModel(CursorSources, secondsPerUnit: 1 / ElapsedTimeFormat.MS_PER_SECOND);
        Cursors.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Cursors.A) or nameof(Cursors.B) or nameof(Cursors.IsOn)) { ShowInLab(); }
        };

        // Pure OxyPlot construction (axes, theme, minimap model + annotations, series) lives in
        // PlotModelFactory (issue #592). The logger keeps every live mutation: the axis subscription
        // below and all viewport/minimap-sync machinery.
        _plotModelFactory = new PlotModelFactory();

        PlotModel = _plotModelFactory.CreateMainPlotModel();

        // Subscribe to main time axis changes for minimap sync. The axis is built by the factory; the
        // subscription — like every other viewport mutation — stays here.
        var timeAxis = PlotModel.Axes.First(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        timeAxis.AxisChanged += OnMainTimeAxisChanged;

        // Throttle viewport updates from main plot interaction to 60fps
        _viewportThrottleTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _viewportThrottleTimer.Tick += OnViewportThrottleTick;
        _viewportThrottleTimer.Start();

        // Settle timer: triggers high-fidelity DB fetch 200ms after the last
        // viewport change (covers both main plot pan/zoom and minimap drag)
        _settleTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _settleTimer.Tick += OnSettleTick;

        // Statistics timer: recomputes the visible-range statistics 250ms after the last plot update
        _statsTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _statsTimer.Tick += OnStatsTick;
        // PlotModel.Updated is the one event raised after every kind of plot change this pane makes
        // (viewport, refined data, session load, series visibility). OxyPlot marks its model events
        // obsolete for v4 (#111), as it does the Axis.AxisChanged this class already subscribes to.
#pragma warning disable CS0618
        PlotModel.Updated += OnPlotModelUpdated;
#pragma warning restore CS0618

        // Initialize minimap PlotModel
        InitializeMinimapPlotModel();

        // The session read/delete path (EF/ADO queries, channel discovery, sampled loads, the
        // transactional delete) lives in SessionDataRepository, built with the same context factory.
        _sessionDataRepository = new SessionDataRepository(_loggingContext, _appLogger);

        // The sample write path (buffer + background consumer thread + SQLite insert) lives in
        // SessionSampleWriter. Constructing it here starts the consumer thread, matching the original
        // startup timing.
        _sampleWriter = new SessionSampleWriter(_loggingContext, _appLogger);
    }
    #endregion

    #region Minimap Initialization
    private void InitializeMinimapPlotModel()
    {
        // The minimap model, its axes, and the three annotations are pure construction (PlotModelFactory).
        // The logger keeps the annotation field references so the viewport machinery can mutate their
        // bounds, and wires the live interaction controller below.
        var minimap = _plotModelFactory.CreateMinimapPlotModel();
        MinimapPlotModel = minimap.Model;
        _minimapSelectionRect = minimap.SelectionRect;
        _minimapDimLeft = minimap.DimLeft;
        _minimapDimRight = minimap.DimRight;

        _minimapInteraction = new MinimapInteractionController(
            PlotModel,
            MinimapPlotModel,
            _minimapSelectionRect,
            _minimapDimLeft,
            _minimapDimRight,
            this);
    }
    #endregion

    /// <summary>
    /// Producer. Enqueues a sample onto the <see cref="SessionSampleWriter"/> for the background
    /// consumer thread to persist.
    /// </summary>
    /// <param name="dataSample"></param>
    public void Log(DataSample dataSample)
    {
        _sampleWriter.Add(dataSample);
    }

    /// <summary>
    /// Consumes a device message
    /// </summary>
    /// <param name="dataSample"></param>
    public void Log(DeviceMessage dataSample)
    {
        // No-op
    }

    public void ClearPlot()
    {
        UiThread.Invoke(() =>
        {
            Cursors.IsOn = false;
            _labSession = null;
            Lab.SetRecording(null, []);
            StopComparing();
            _firstTime = null;
            _lastViewportMin = double.NaN;
            _lastViewportMax = double.NaN;
            _fetchCts?.Cancel();
            _fetchCts?.Dispose();
            _fetchCts = null;
            _envelopeCts?.Cancel();
            _envelopeCts = null;
            IsRefiningData = false;
            _settleTimer.Stop();
            _statsTimer.Stop();
            _sessionPointsComplete = false;
            _sessionMeans = _plottedMeans = null;
            _allSessionPoints.Clear();
            _plotGaps = new();
            _downsampledCache.Clear();
            _minimapSeries.Clear();
            _sessionDeviceFrequencyHz = new Dictionary<string, int>();
            PlotModelFactory.SetTrackerSampleRate(PlotModel, _sessionDeviceFrequencyHz);
            CurrentSession = null;
            LoadMarks();
            SessionOpenFailed = false;
            CurrentSessionSampleCount = 0;
            CurrentSessionChannelCount = 0;
            PlotModel.Series.Clear();
            PlotModelFactory.LayOutValueAxes(PlotModel);
            PlotModelFactory.LabelAnalogAxis(PlotModel, rawCounts: false, []);
            LegendItems.Clear();
            AllChannelsHidden = false;
            DeviceLegendGroups.Clear();
            PlotModel.Title = string.Empty;
            PlotModel.Subtitle = string.Empty;

            // Reset all axes so the new session starts at full extent
            foreach (var axis in PlotModel.Axes)
            {
                axis.Reset();
            }

            PlotModel.InvalidatePlot(true);

            MinimapPlotModel.Series.Clear();
            MinimapPlotModel.InvalidatePlot(true);

            HasSessionData = false;
        });
    }

    /// <summary>
    /// Loads and displays a logging session on the plot. Designed to be called from a
    /// background thread (e.g., from <c>Task.Run</c>). The EF/ADO reads run in
    /// <see cref="SessionDataRepository"/> on the calling thread; the resulting point data is then
    /// swapped into shared state atomically on the UI thread via Dispatcher.Invoke to avoid
    /// concurrent access.
    /// </summary>
    /// <param name="session">The logging session to display.</param>
    public void DisplayLoggingSession(LoggingSession session)
    {
        try
        {
            // ClearPlot is already dispatcher-wrapped, and it leaves CurrentSession null. It stays
            // null through the reads below and is set only on the two paths that finish one, so
            // "a session is open" cannot be true for a load that threw: the catch at the bottom does
            // not clear it, so an assignment made here would survive a failed read and the pane would
            // report a database error as a session that opened and turned out to be empty (#262
            // review). Both success paths set it inside a Dispatcher.Invoke they already make.
            ClearPlot();

            var tempSeriesList = new List<LineSeries>();
            var tempLegendItemsList = new List<LoggedSeriesLegendItem>();

            // Load per-device sampling frequency from session metadata.
            // Built on this background thread; swapped to shared state on the UI thread.
            var localDeviceFrequency = _sessionDataRepository.LoadSessionDeviceFrequency(session.ID);
            var recordedChannels = _sessionDataRepository.LoadRecordedChannels(session.ID);
            var analogUnit = session.AnalogValuesAreRawCounts ? RAW_COUNTS_STATS_UNIT : null;

            // ── Phase 1: Fast initial load (<1s) ──────────────────────────
            // Load a small initial batch for immediate display, discover the session's channels (#677),
            // and find whether the batch holds the whole session. The EF/ADO read work (including the #572
            // duplicate-channel collapse) lives in SessionDataRepository; here we build the plot
            // series/legend around the points it returns, then swap them to shared state on the UI
            // thread atomically so there is no shared mutable state between threads.
            var initial = _sessionDataRepository.LoadInitialSession(session.ID);
            var localPoints = initial.Points;
            var localFirstTime = initial.FirstTime;
            var readWholeSession = initial.ReadWholeSession;

            // The header shows the stored count of a finished session. Only a session that has none
            // (one that is still recording, or one that did not stop cleanly) pays for a COUNT of
            // its rows, which takes 1.5 s or more on a 10-minute 16-channel session (#1136).
            var sampleCount = initial.IsEmpty ? 0 : session.SampleCount ?? _sessionDataRepository.CountReadableSamples(session.ID);

            // After the last read of this phase; see IsStillStored.
            if (!_sessionDataRepository.IsStillStored(session))
            {
                LeaveRecordingThatIsGone(session);
                return;
            }

            if (initial.IsEmpty)
            {
                // Empty session
                UiThread.Invoke(() =>
                {
                    _sessionDeviceFrequencyHz = localDeviceFrequency;
                    // Title is rendered in the WPF header strip, not by OxyPlot
                    PlotModel.Title = string.Empty;
                    // The load finished; the session IS open, it just has nothing to draw.
                    CurrentSession = session;
                    PlotModelFactory.LabelAnalogAxis(PlotModel, session.AnalogValuesAreRawCounts, []);
                    CurrentSessionSampleCount = 0;
                    CurrentSessionChannelCount = 0;
                    HasSessionData = false;
                    PlotModel.InvalidatePlot(true);
                });
                return;
            }

            var deviceLabels = DeviceLabels.ForSession(
                initial.Channels.Select(c => ((string?)c.DeviceName, c.DeviceSerialNo)),
                _sessionDataRepository.LoadSessionDeviceLabels(session.ID));
            var analogUnits = new List<string?>();
            // By device, as the legend shows them: the digital lanes have the order of the series.
            foreach (var chInfo in initial.Channels.GroupBy(c => c.DeviceSerialNo).SelectMany(device => device))
            {
                var (series, legendItem) = _plotModelFactory.CreateChannelSeries(
                    chInfo.ChannelName, chInfo.DeviceSerialNo, chInfo.Type, chInfo.Color, PlotModel, this,
                    deviceLabels[chInfo.DeviceSerialNo]);
                legendItem.Unit = chInfo.RecordedUnit(recordedChannels, analogUnit);
                // Use the same unit decision as the per-channel statistics and CSV header.
                if (series.YAxisKey == PlotModelFactory.ANALOG_AXIS_KEY) { analogUnits.Add(legendItem.Unit); }
                tempSeriesList.Add(series);
                tempLegendItemsList.Add(legendItem);
            }

            TraceStyles.Apply(tempLegendItemsList.Select(item =>
                (item.DeviceSerialNo, item.ChannelName, item.ActualSeries)));

            // Snapshot channel keys before the swap — after the swap, localPoints
            // becomes UI-owned and must not be accessed from this background thread.
            var channelKeys = localPoints.Keys.ToList();

            // Show the initial data immediately — swap local data to shared state on UI thread
            var initialGaps = LoggedPlotGaps.Find(localPoints, localDeviceFrequency);
            var initialMinimapData = PrepareMinimapData(tempSeriesList, localPoints, initialGaps);
            UiThread.Invoke(() =>
            {
                _allSessionPoints = localPoints;
                _plotGaps = initialGaps;
                _sessionPointsComplete = readWholeSession;
                _firstTime = localFirstTime;
                _sessionDeviceFrequencyHz = localDeviceFrequency;
                PlotModelFactory.SetTrackerSampleRate(PlotModel, localDeviceFrequency);

                // Session name is rendered in the WPF header strip; keep the
                // OxyPlot title clear so we don't double up on it.
                PlotModel.Title = string.Empty;
                // The load finished, so the header strip has a session to name.
                CurrentSession = session;
                PlotModelFactory.LabelAnalogAxis(PlotModel, session.AnalogValuesAreRawCounts, analogUnits);
                PlotModel.Subtitle = readWholeSession ? string.Empty : "\nLoading full dataset...";
                CurrentSessionSampleCount = sampleCount;
                CurrentSessionChannelCount = tempSeriesList.Count;

                SetupUiCollections(tempSeriesList, tempLegendItemsList);
                SetupMinimapSeries(initialMinimapData);
                HasSessionData = tempSeriesList.Count > 0;
                LoadMarks();
                PlotModel.InvalidatePlot(true);
            });

            // ── Phase 2: Load sampled data covering full time range (<1s) ──
            // Instead of streaming all 10M+ rows (30s), do N targeted index
            // seeks spread across the time range. Each seek reads one batch
            // of interleaved channel data at that timestamp position.
            // Result: about 300K rows covering the full range, in 0.2-0.6 s for a 9.6M-row
            // session (#1136).
            if (!readWholeSession)
            {
                // Build Phase 2 data in a fresh local dictionary using the
                // snapshotted keys (not localPoints, which is now UI-owned)
                var phase2Points = new Dictionary<(string deviceSerial, string channelName), List<DataPoint>>();
                foreach (var key in channelKeys)
                {
                    phase2Points.Add(key, []);
                }

                var phase2FirstTime = _sessionDataRepository.LoadSampledData(session.ID, tempSeriesList.Count, phase2Points, out var coverage);

                // LoadSampledData returns null when the session has no usable time
                // range (every sample shares one timestamp). Phase 1 capped its
                // load at INITIAL_LOAD_POINTS, so its value spread may be missing
                // extrema from later rows — rebuild each channel as an exact
                // min/max vertical segment aggregated in SQL over all rows.
                var spreadPoints = phase2FirstTime == null
                    ? SessionDataRepository.LoadSingleTickValueSpread(_loggingContext, session.ID, channelKeys)
                    : null;

                if (!_sessionDataRepository.IsStillStored(session))
                {
                    LeaveRecordingThatIsGone(session);
                    return;
                }

                if (spreadPoints != null)
                {
                    var spreadMinimapData = PrepareMinimapData(tempSeriesList, spreadPoints, new LoggedPlotGaps());
                    UiThread.Invoke(() =>
                    {
                        _allSessionPoints = spreadPoints;
                        PlotModel.Subtitle = string.Empty;

                        foreach (var series in PlotModel.Series.OfType<LineSeries>())
                        {
                            if (series.Tag is (string deviceSerial, string channelName)
                                && spreadPoints.TryGetValue((deviceSerial, channelName), out var points))
                            {
                                series.ItemsSource = points;
                            }
                        }

                        SetupMinimapSeries(spreadMinimapData);
                        PlotModel.InvalidatePlot(true);
                    });
                    return;
                }

                // Refresh UI with sampled full-range data — swap on UI thread
                var fullGaps = LoggedPlotGaps.Find(phase2Points, localDeviceFrequency, coverage);
                var fullMinimapData = PrepareMinimapData(tempSeriesList, phase2Points, fullGaps);
                UiThread.Invoke(() =>
                {
                    _allSessionPoints = phase2Points;
                    _plotGaps = fullGaps;
                    _firstTime = phase2FirstTime;
                    LoadMarks();

                    PlotModel.Subtitle = string.Empty;

                    // Update main plot series with full downsampled data
                    foreach (var series in PlotModel.Series.OfType<LineSeries>())
                    {
                        if (series.Tag is (string deviceSerial, string channelName)
                            && _allSessionPoints.TryGetValue((deviceSerial, channelName), out var points))
                        {
                            Display(series, (deviceSerial, channelName), Reduce(series, (deviceSerial, channelName), points), _plotGaps);
                        }
                    }

                    // Refresh minimap with full-range data
                    SetupMinimapSeries(fullMinimapData);
                    _lastViewportMin = double.NaN;
                    _lastViewportMax = double.NaN;
                    PlotModel.InvalidatePlot(true);

                    // Also when the seeks read every row: they keep only the first of the readings of a
                    // channel that have one timestamp, and an SD log can have such readings.
                    ReadEverySample(session, phase2FirstTime.Value, tempSeriesList);
                });
            }
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed in DisplayLoggingSession");
            UiThread.Invoke(() =>
            {
                if (CurrentSession == session)
                {
                    // Phase 1 shows the first samples, and the read of the rest failed.
                    PlotModel.Subtitle = "\nOnly the start of this session could be read. Open it again.";
                    PlotModel.InvalidatePlot(true);
                }
                else if (CurrentSession is null)
                {
                    SessionOpenFailed = true;
                }
            });
        }
    }

    /// <summary>
    /// Reads every sample of the open session in the background and then draws the lowest and the highest
    /// of each part of the time range (<see cref="SessionDataRepository.LoadEnvelope"/>). Until then the
    /// plot shows a part of the samples and can miss a short pulse, and <see cref="IsRefiningData"/> is
    /// true. Call it on the UI thread.
    /// </summary>
    private void ReadEverySample(LoggingSession session, DateTime firstTime, List<LineSeries> seriesList)
    {
        // Two opens at the same time: the read of the first one is of no use.
        _envelopeCts?.Cancel();
        var cts = _envelopeCts = new CancellationTokenSource();
        var holdsValue = HoldsValue(seriesList);
        IsRefiningData = true;
        var isGone = false;
        var read = Task.Run(() =>
        {
            try
            {
                var envelope = _sessionDataRepository.LoadEnvelope(
                    session, firstTime, holdsValue, SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL, cts.Token);
                isGone = envelope is null;
                return envelope;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                _appLogger.Error(ex, "Failed to read every sample of the session");
                return null;
            }
        });
        // The read alone, without the part on the UI thread, so SuspendConsumer can wait for it anywhere.
        _envelopeRead = read;
        _ = Task.Run(async () =>
        {
            var envelope = await read;
            var minimapData = envelope is null ? null : PrepareMinimapData(seriesList, envelope.Points, envelope.Gaps);
            UiThread.Invoke(() =>
            {
                // ClearPlot, on this thread, forgets this read when another session opens.
                if (_envelopeCts != cts) { return; }

                _envelopeCts = null;
                if (isGone)
                {
                    LeaveRecordingThatIsGone(session);
                    return;
                }

                if (envelope is null || minimapData is null)
                {
                    IsRefiningData = _fetchCts is not null;
                    PlotModel.Subtitle = "\nNot all samples could be read. Short pulses can be missing.";
                    PlotModel.InvalidatePlot(true);
                    return;
                }

                _allSessionPoints = envelope.Points;
                _plotGaps = envelope.Gaps;
                _sessionMeans = envelope.Means;
                SetupMinimapSeries(minimapData, keepSelection: true);
                // The user can have zoomed in meanwhile, so draw the range that shows now. The axis has it
                // only after an update of the model, which a plot on a hidden tab did not get yet.
                ((IPlotModel)PlotModel).Update(true);
                _lastViewportMin = double.NaN;
                _lastViewportMax = double.NaN;
                UpdateMainPlotViewport();
                IsRefiningData = _fetchCts is not null;
                PlotModel.InvalidatePlot(true);
            });
        });
    }

    /// <summary>Each channel of <paramref name="seriesList"/>, and whether its line holds its value (digital).</summary>
    private static Dictionary<(string deviceSerial, string channelName), bool> HoldsValue(IEnumerable<LineSeries> seriesList) =>
        seriesList.Where(series => series.Tag is (string, string))
            .ToDictionary(series => ((string, string))series.Tag, series => series is ChannelLineSeries { IsDigital: true });

    /// <summary>
    /// Raised with the session ID, on any thread, when the plot found that the recording it must show is
    /// not in the database any more: another window deleted it, and its ID can hold a new recording. The
    /// plot is empty then. Downstream addition.
    /// </summary>
    internal event Action<int>? RecordingGone;

    private void LeaveRecordingThatIsGone(LoggingSession session)
    {
        _appLogger.Warning($"Session {session.ID} is not the recording that the list shows any more, so its data is not shown.");
        ClearPlot();
        RecordingGone?.Invoke(session.ID);
    }

    /// <summary>
    /// Prepares downsampled minimap series data from the given point dictionary on the background thread.
    /// </summary>
    private List<(string channelName, string deviceSerial, OxyColor color, bool isDigital, List<DataPoint> downsampled)>
        PrepareMinimapData(
            List<LineSeries> seriesList,
            Dictionary<(string deviceSerial, string channelName), List<DataPoint>> pointData,
            LoggedPlotGaps gaps)
    {
        var result = new List<(string channelName, string deviceSerial, OxyColor color, bool isDigital, List<DataPoint> downsampled)>();
        // In the order of the series, so the overview has its lanes in the order of the main plot.
        foreach (var series in seriesList)
        {
            if (series.Tag is (string deviceSerial, string channelName)
                && pointData.TryGetValue((deviceSerial, channelName), out var points) && points.Count > 0)
            {
                var isDigital = series is ChannelLineSeries { IsDigital: true };
                var downsampled = MinMaxDownsampler.Downsample(points, 0, points.Count, MINIMAP_BUCKET_COUNT, isDigital);
                result.Add((channelName, deviceSerial, series.Color, isDigital, gaps.Apply((deviceSerial, channelName), downsampled)));
            }
        }
        return result;
    }

    /// <summary>
    /// Sets up UI collections (legend items, device groups, series) on the UI thread.
    /// </summary>
    private void SetupUiCollections(List<LineSeries> seriesList, List<LoggedSeriesLegendItem> legendItems)
    {
        foreach (var legendItem in legendItems)
        {
            LegendItems.Add(legendItem);
        }

        DeviceLegendGroups.Clear();
        var groupDict = new Dictionary<string, DeviceLegendGroup>();
        foreach (var legendItem in legendItems)
        {
            if (!groupDict.TryGetValue(legendItem.DeviceSerialNo, out var group))
            {
                group = new DeviceLegendGroup(legendItem.DeviceSerialNo, legendItem.DeviceLabel);
                groupDict[legendItem.DeviceSerialNo] = group;
                DeviceLegendGroups.Add(group);
            }
            group.Channels.Add(legendItem);
        }

        foreach (var series in seriesList)
        {
            PlotModel.Series.Add(series);
            if (series.Tag is (string deviceSerial, string channelName)
                && _allSessionPoints.TryGetValue((deviceSerial, channelName), out var points))
            {
                Display(series, (deviceSerial, channelName), Reduce(series, (deviceSerial, channelName), points), _plotGaps);
            }
        }

        PlotModelFactory.LayOutValueAxes(PlotModel);
    }

    /// <summary>
    /// Populates minimap series and sets up the selection rectangle on the UI thread.
    /// </summary>
    private void SetupMinimapSeries(
        List<(string channelName, string deviceSerial, OxyColor color, bool isDigital, List<DataPoint> downsampled)> minimapData,
        bool keepSelection = false)
    {
        MinimapPlotModel.Series.Clear();
        _minimapSeries.Clear();
        foreach (var (channelName, deviceSerial, color, isDigital, downsampled) in minimapData)
        {
            // Series construction is pure (PlotModelFactory); adding it to the live model, tracking it
            // for visibility sync, and the axis/annotation/invalidate work below all stay here.
            var minimapLine = _plotModelFactory.CreateMinimapSeries(color, downsampled, isDigital);
            MinimapPlotModel.Series.Add(minimapLine);
            _minimapSeries[(deviceSerial, channelName)] = minimapLine;
        }

        foreach (var item in LegendItems)
        {
            if (_minimapSeries.TryGetValue((item.DeviceSerialNo, item.ChannelName), out var line))
            {
                line.Dashes = item.ActualSeries.Dashes;
                // The user can hide a channel while the full range still loads.
                line.IsVisible = item.IsVisible;
            }
        }

        PlotModelFactory.LayOutValueAxes(MinimapPlotModel);

        // Set minimap axes from source data bounds (not auto-range, which
        // reads downsampled ItemsSource and may have shifted boundaries)
        var nonEmpty = minimapData.Where(d => d.downsampled.Count > 0).ToList();
        if (nonEmpty.Count > 0)
        {
            var dataMinX = nonEmpty.Min(d => d.downsampled[0].X);
            var dataMaxX = nonEmpty.Max(d => d.downsampled[^1].X);

            var minimapTimeAxis = MinimapPlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.MINIMAP_TIME_AXIS_KEY);
            minimapTimeAxis?.Zoom(dataMinX, dataMaxX);

            var minimapYAxis = MinimapPlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.MINIMAP_Y_AXIS_KEY);
            minimapYAxis?.Reset();

            // The user can zoom while every sample is read; the range that shows then stays marked.
            if (!keepSelection)
            {
                _minimapSelectionRect.MinimumX = dataMinX;
                _minimapSelectionRect.MaximumX = dataMaxX;
                _minimapDimLeft.MaximumX = dataMinX;
                _minimapDimRight.MinimumX = dataMaxX;
            }
        }

        MinimapPlotModel.InvalidatePlot(true);
    }

    /// <summary>
    /// Deletes a logging session's storage (samples, device metadata, and the session row). Routes to
    /// <see cref="SessionDataRepository.DeleteSession"/>, which logs the timing, and — unlike the
    /// pre-#592 behavior — rethrows on failure so the session-list view model keeps the bound row when
    /// the delete does not actually remove the data.
    /// </summary>
    public void DeleteLoggingSession(LoggingSession session) => _sessionDataRepository.DeleteSession(session);

    /// <summary>
    /// Drains the sample buffer to prevent stale data from being inserted after a database reset.
    /// </summary>
    public void ClearBuffer() => _sampleWriter.ClearBuffer();

    /// <summary>
    /// Drops any batch the writer has retained for retry after a failed commit, so a delete-all purge
    /// does not repopulate the freshly recreated database with stranded rows.
    /// </summary>
    public void DiscardPendingBatch() => _sampleWriter.DiscardPendingBatch();

    /// <summary>Keeps the computer or the phone awake during the save of a recording that ended. Settable for the tests.</summary>
    internal IKeepAwake KeepAwake { get; set; } = KeepAwakeOwner.ForThisProcess;

    /// <summary>
    /// Blocks until the buffered samples have been flushed to the database, or
    /// the timeout elapses. Used by <c>LoggingManager</c> when finalizing a
    /// session so the persisted <c>SampleCount</c> reflects every row that was
    /// actually written, not just the rows the consumer happened to have
    /// drained at the moment Active flipped to false.
    /// </summary>
    public bool WaitForIdle(TimeSpan timeout, int? sessionId = null)
    {
        using var awake = KeepAwake.Hold();
        return _sampleWriter.WaitForIdle(timeout, sessionId);
    }

    /// <inheritdoc cref="SessionSampleWriter.HasUnsavedSamples"/>
    public bool HasUnsavedSamples => _sampleWriter.HasUnsavedSamples;

    /// <summary>
    /// Suspends the background consumer thread so no new database connections are opened.
    /// Must be followed by <see cref="ResumeConsumer"/>.
    /// </summary>
    public void SuspendConsumer()
    {
        // The read of every sample holds the database open for some seconds, and the caller replaces it.
        _envelopeCts?.Cancel();
        _envelopeRead.Wait(TimeSpan.FromSeconds(5));
        _sampleWriter.SuspendConsumer();
    }

    /// <summary>
    /// Resumes the background consumer thread after a <see cref="SuspendConsumer"/> call.
    /// </summary>
    public void ResumeConsumer() => _sampleWriter.ResumeConsumer();

    #region Minimap Synchronization
    private void OnMainTimeAxisChanged(object? sender, AxisChangedEventArgs e)
    {
        if (IsSyncingFromMinimap)
        {
            return;
        }

        // Mark viewport dirty — the throttle timer will handle the actual update at 60fps
        _viewportDirty = true;

        var timeAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        if (timeAxis == null)
        {
            return;
        }

        _minimapSelectionRect.MinimumX = timeAxis.ActualMinimum;
        _minimapSelectionRect.MaximumX = timeAxis.ActualMaximum;
        _minimapDimLeft.MaximumX = timeAxis.ActualMinimum;
        _minimapDimRight.MinimumX = timeAxis.ActualMaximum;
        MinimapPlotModel.InvalidatePlot(false);
    }

    /// <summary>
    /// Throttled viewport update tick — processes dirty flag at 60fps to avoid
    /// re-downsampling on every mouse move during main plot pan/zoom.
    /// </summary>
    private void OnViewportThrottleTick(object? sender, EventArgs e)
    {
        if (!_viewportDirty)
        {
            return;
        }

        _viewportDirty = false;
        UpdateMainPlotViewport(highFidelity: false);
        PlotModel.InvalidatePlot(true);

        // Restart the settle timer — it will fire 200ms after the last change
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    /// <summary>
    /// Fires 200ms after the last viewport change. Triggers a high-fidelity
    /// DB fetch so zoomed-in views show full-resolution data once interaction settles.
    /// </summary>
    private void OnSettleTick(object? sender, EventArgs e)
    {
        _settleTimer.Stop();
        _lastViewportMin = double.NaN;
        _lastViewportMax = double.NaN;
        UpdateMainPlotViewport(highFidelity: true);
        PlotModel.InvalidatePlot(true);
    }

    /// <summary>
    /// Re-downsamples each main plot series for the currently visible time range.
    /// When zoomed in far enough that the sampled in-memory data is too sparse,
    /// fetches full-resolution data from the database for the visible window.
    /// Skips the update if the viewport hasn't changed since the last call.
    /// </summary>
    private void UpdateMainPlotViewport(bool highFidelity = true)
    {
        var timeAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        if (timeAxis == null)
        {
            return;
        }

        var visibleMin = timeAxis.ActualMinimum;
        var visibleMax = timeAxis.ActualMaximum;

        // Skip if viewport hasn't changed
        if (visibleMin == _lastViewportMin && visibleMax == _lastViewportMax)
        {
            return;
        }

        _lastViewportMin = visibleMin;
        _lastViewportMax = visibleMax;

        // Cancel any in-flight DB fetch — the viewport has changed, so its
        // results would be stale and could overwrite the current view
        if (_fetchCts != null)
        {
            _fetchCts.Cancel();
            EndFetch();
        }

        // The points in memory draw at once, so a drag stays at 60 fps. A read of the database only
        // starts on settle (mouse up, zoom buttons), when highFidelity=true.
        UpdateSeriesFromMemory(visibleMin, visibleMax);
        _plottedMeans = _sessionMeans;
        if (!highFidelity || _sessionPointsComplete) { return; }

        if (NeedsMoreDetail(visibleMin, visibleMax))
        {
            FetchViewportDataFromDb(visibleMin, visibleMax);
        }
        else
        {
            FetchPartsAtTheEdges(visibleMin, visibleMax);
        }
    }

    /// <summary>
    /// Whether the range that shows is so short that the points in memory are coarser than the plot can
    /// draw. By time, not by the number of points: a slow channel has few points at any zoom, and more
    /// reads give it no more.
    /// </summary>
    private bool NeedsMoreDetail(double visibleMin, double visibleMax)
    {
        var start = double.MaxValue;
        var end = double.MinValue;
        foreach (var points in _allSessionPoints.Values)
        {
            if (points.Count == 0) { continue; }

            start = Math.Min(start, points[0].X);
            end = Math.Max(end, points[^1].X);
        }

        // Each part gives two points, the lowest and the highest.
        var visibleParts = (visibleMax - visibleMin) / (end - start) * SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL;
        return end > start && visibleParts < MAIN_PLOT_BUCKET_COUNT / 2;
    }

    /// <summary>
    /// Updates series ItemsSource from the in-memory sampled data.
    /// Used when the sampled data has sufficient density for the current viewport.
    /// </summary>
    private void UpdateSeriesFromMemory(double visibleMin, double visibleMax)
    {
        foreach (var series in PlotModel.Series.OfType<LineSeries>())
        {
            if (series.Tag is not (string deviceSerial, string channelName))
            {
                continue;
            }

            var key = (deviceSerial, channelName);
            if (!_allSessionPoints.TryGetValue(key, out var allPoints) || allPoints.Count == 0)
            {
                continue;
            }

            Display(series, key, Reduce(series, key, allPoints, visibleMin, visibleMax), _plotGaps);
        }
    }

    /// <summary>
    /// The visible part of <paramref name="points"/>, in at most about two points for each
    /// <see cref="MAIN_PLOT_BUCKET_COUNT"/>. The point next to the range at each end, which the line needs,
    /// stays out of the buckets: it could hide a lower pulse that is in the range.
    /// </summary>
    private List<DataPoint> Reduce(LineSeries series, (string, string) key, List<DataPoint> points,
        double visibleMin = double.NegativeInfinity, double visibleMax = double.PositiveInfinity)
    {
        if (!_downsampledCache.TryGetValue(key, out var cached))
        {
            cached = new List<DataPoint>(MAIN_PLOT_BUCKET_COUNT * 2);
            _downsampledCache[key] = cached;
        }

        cached.Clear();
        var (start, end) = MinMaxDownsampler.FindVisibleRange(points, visibleMin, visibleMax);
        if (end - start <= MAIN_PLOT_BUCKET_COUNT * 2)
        {
            cached.AddRange(points.GetRange(start, end - start));
        }
        else
        {
            cached.Add(points[start]);
            cached.AddRange(MinMaxDownsampler.Downsample(
                points, start + 1, end - 1, MAIN_PLOT_BUCKET_COUNT - 1, series is ChannelLineSeries { IsDigital: true }));
            cached.Add(points[end - 1]);
        }

        return cached;
    }

    private static void Display(LineSeries series, (string, string) key, List<DataPoint> points, LoggedPlotGaps gaps)
    {
        var displayed = gaps.Apply(key, points);
        if (series.ItemsSource != displayed)
        {
            series.ItemsSource = displayed;
        }
    }

    /// <summary>
    /// Reads every sample of the visible time window, on a background thread, and draws the lowest and the
    /// highest of each of <see cref="MAIN_PLOT_BUCKET_COUNT"/> parts of it. A new call cancels the one
    /// before it. The points in memory stay on the plot until then.
    /// </summary>
    private void FetchViewportDataFromDb(double visibleMin, double visibleMax) =>
        FetchFromDb(read =>
        {
            // One percent more on each side, for the ends of the line.
            var padding = Math.Max((visibleMax - visibleMin) / 100, 1);
            return read(visibleMin - padding, visibleMax + padding, MAIN_PLOT_BUCKET_COUNT, visibleMin, visibleMax);
        }, window =>
        {
            foreach (var (series, key) in ChannelLines())
            {
                if (window.Points.GetValueOrDefault(key) is { Count: > 0 } points) { Display(series, key, points, window.Gaps); }
            }

            _plottedMeans = window.Means;
        });

    /// <summary>
    /// For a zoom whose points come from memory. The first and the last visible part of the session are
    /// mostly only partly visible, so their extremes in memory can be outside the range and hide a lower
    /// pulse that is in it. Reads the visible samples of those two parts, which are a few hundred for each
    /// channel at most.
    /// </summary>
    private void FetchPartsAtTheEdges(double visibleMin, double visibleMax)
    {
        if (_sessionMeans is not { } means) { return; }

        // The channels whose first and last visible part goes past the range, and the visible time of it.
        var starts = Cut(part => part.FirstX < visibleMin && part.LastX >= visibleMin);
        var ends = Cut(part => part.FirstX <= visibleMax && part.LastX > visibleMax);
        var edges = new List<(double From, double To, Dictionary<(string, string), PartMean> Cut)>();
        if (starts.Count > 0) { edges.Add((visibleMin, starts.Values.Max(part => part.LastX), starts)); }
        if (ends.Count > 0) { edges.Add((ends.Values.Min(part => part.FirstX), visibleMax, ends)); }
        if (edges.Count == 0) { return; }

        Dictionary<(string, string), PartMean> Cut(Predicate<PartMean> isCut) => means
            .Select(channel => (channel.Key, Part: channel.Value.Find(isCut)))
            .Where(channel => channel.Part.Count > 0).ToDictionary();

        FetchFromDb(
            read => edges.ConvertAll(edge => read(edge.From, edge.To, 1, edge.From, edge.To)),
            windows =>
            {
                var plotted = means.ToDictionary(channel => channel.Key, channel => channel.Value.ToList());
                foreach (var (series, key) in ChannelLines())
                {
                    if (_allSessionPoints.GetValueOrDefault(key) is not { Count: > 0 } points) { continue; }

                    var line = Reduce(series, key, points, visibleMin, visibleMax);
                    foreach (var (edge, window) in edges.Zip(windows))
                    {
                        if (window.Points[key] is not { Count: > 0 } visible) { continue; }

                        line = [.. line.TakeWhile(p => p.X < edge.From), .. visible, .. line.SkipWhile(p => p.X <= edge.To)];
                        // A channel whose own part is completely visible has it in the mean already.
                        if (edge.Cut.ContainsKey(key)) { plotted[key].AddRange(window.Means[key]); }
                    }

                    Display(series, key, line, _plotGaps);
                }

                _plottedMeans = plotted;
            });
    }

    private IEnumerable<(LineSeries Series, (string deviceSerial, string channelName) Key)> ChannelLines()
    {
        foreach (var series in PlotModel.Series.OfType<LineSeries>())
        {
            if (series.Tag is ValueTuple<string, string> key) { yield return (series, key); }
        }
    }

    /// <summary>Reads every sample from <paramref name="from"/> to <paramref name="to"/> on the X axis (<see cref="SessionDataRepository.ReadEnvelope"/>).</summary>
    private delegate SessionDataRepository.SampleEnvelope ReadRange(
        double from, double to, int parts, double visibleFrom, double visibleTo);

    /// <summary>
    /// Runs <paramref name="fetch"/> on a background thread and then <paramref name="draw"/> on the UI
    /// thread, except when a later zoom started another fetch or the recording is gone.
    /// </summary>
    private void FetchFromDb<T>(Func<ReadRange, T> fetch, Action<T> draw)
    {
        if (CurrentSession is not { } session || !_firstTime.HasValue)
        {
            return;
        }

        // Cancel any in-flight fetch
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        _fetchCts = new CancellationTokenSource();
        var ct = _fetchCts.Token;

        var firstTicks = _firstTime.Value.Ticks;
        var holdsValue = HoldsValue(PlotModel.Series.OfType<LineSeries>());
        var rates = _sessionDeviceFrequencyHz;

        IsRefiningData = true;

        Task.Run(() =>
        {
            T fetched;
            try
            {
                using var context = _loggingContext.CreateDbContext();
                var connection = context.Database.GetDbConnection();
                connection.Open();
                fetched = fetch((from, to, parts, visibleFrom, visibleTo) => SessionDataRepository.ReadEnvelope(
                    connection, session.ID, firstTicks + (long)Math.Floor(from * 10000.0),
                    firstTicks + (long)Math.Ceiling(to * 10000.0), firstTicks, holdsValue, rates, parts, ct,
                    visibleFrom, visibleTo));

                if (!_sessionDataRepository.IsStillStored(session))
                {
                    ct.ThrowIfCancellationRequested(); // the plot shows something else already
                    LeaveRecordingThatIsGone(session);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _appLogger.Error(ex, "Failed to fetch viewport data from DB");
                UiThread.Invoke(() =>
                {
                    if (!ct.IsCancellationRequested) { EndFetch(); }
                });
                return;
            }

            // Marshal results back to UI thread
            UiThread.Invoke(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                draw(fetched);
                EndFetch();
                PlotModel.InvalidatePlot(true);
            });
        }, ct);
    }

    private void EndFetch()
    {
        _fetchCts?.Dispose();
        _fetchCts = null;
        IsRefiningData = _envelopeCts is not null;
    }

    /// <summary>
    /// Called by the minimap interaction controller during drag to update the
    /// main plot. Uses in-memory sampled data only (no DB queries) for smooth 60fps.
    /// </summary>
    public void OnMinimapViewportChanged()
    {
        UpdateMainPlotViewport(highFidelity: false);
    }

    /// <summary>
    /// Called when minimap interaction ends (mouse up). Fetches full-resolution
    /// data from the database if the zoom level warrants it.
    /// </summary>
    public void OnMinimapInteractionEnded()
    {
        _settleTimer.Stop();
        _lastViewportMin = double.NaN;
        _lastViewportMax = double.NaN;
        UpdateMainPlotViewport(highFidelity: true);
    }

    /// <summary>
    /// Updates the visibility of a minimap series to match its main plot counterpart.
    /// </summary>
    public void SetMinimapSeriesVisibility(string deviceSerialNo, string channelName, bool visible)
    {
        AllChannelsHidden = HasSessionData && !LegendItems.Any(item => item.IsVisible);
        ShowComparedLine(deviceSerialNo, channelName, visible);
        if (_minimapSeries.TryGetValue((deviceSerialNo, channelName), out var series))
        {
            series.IsVisible = visible;
            PlotModelFactory.LayOutValueAxes(MinimapPlotModel);
            MinimapPlotModel.InvalidatePlot(false);
        }
    }
    #endregion

    #region Commands
    [RelayCommand(CanExecute = nameof(HasVisibleChannels))]
    private Task SaveGraphAsync() => GraphImageSaver.SaveAsync(PlotModel, "Save Graph", CurrentSession?.Name);

    [RelayCommand]
    private void ResetZoom()
    {
        // Reset Y axes to auto-range for amplitude
        foreach (var axis in PlotModel.Axes)
        {
            if (axis.Key != PlotModelFactory.TIME_AXIS_KEY)
            {
                axis.Reset();
            }
        }

        // Compute the full data range from source data (not downsampled) and
        // explicitly set the time axis rather than relying on auto-range, which
        // would use the current ItemsSource extent (potentially narrowed by
        // viewport downsampling).
        var fullMin = double.MaxValue;
        var fullMax = double.MinValue;
        foreach (var kvp in _allSessionPoints)
        {
            if (kvp.Value.Count > 0)
            {
                fullMin = Math.Min(fullMin, kvp.Value[0].X);
                fullMax = Math.Max(fullMax, kvp.Value[^1].X);
            }
        }

        var timeAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        if (timeAxis != null && fullMin < fullMax)
        {
            timeAxis.Zoom(fullMin, fullMax);
        }

        _lastViewportMin = double.NaN;
        _lastViewportMax = double.NaN;
        UpdateMainPlotViewport();
        PlotModel.InvalidatePlot(true);
    }

    [RelayCommand]
    private void ZoomOutX()
    {
        var timeAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        timeAxis?.ZoomAtCenter(0.8);
        UpdateMainPlotViewport();
        PlotModel.InvalidatePlot(true);
    }

    [RelayCommand]
    private void ZoomInX()
    {
        var timeAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        timeAxis?.ZoomAtCenter(1.25);
        UpdateMainPlotViewport();
        PlotModel.InvalidatePlot(true);
    }

    [RelayCommand]
    private void ZoomOutY()
    {
        var analogAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);
        analogAxis?.ZoomAtCenter(0.8);
        PlotModel.InvalidatePlot(true);
    }

    [RelayCommand]
    private void ZoomInY()
    {
        var analogAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);
        analogAxis?.ZoomAtCenter(1.25);
        PlotModel.InvalidatePlot(true);
    }
    #endregion

    #region IDisposable
    /// <summary>
    /// Stops timers and unsubscribes event handlers to prevent leaks.
    /// </summary>
    public void Dispose()
    {
        _viewportThrottleTimer.Stop();
        _viewportThrottleTimer.Tick -= OnViewportThrottleTick;
        _settleTimer.Stop();
        _settleTimer.Tick -= OnSettleTick;
        _statsTimer.Stop();
        _statsTimer.Tick -= OnStatsTick;
#pragma warning disable CS0618 // see the subscription in the constructor
        PlotModel.Updated -= OnPlotModelUpdated;
#pragma warning restore CS0618
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        _envelopeCts?.Cancel();

        var timeAxis = PlotModel.Axes.FirstOrDefault(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
        if (timeAxis != null)
        {
            timeAxis.AxisChanged -= OnMainTimeAxisChanged;
        }

        _minimapInteraction?.Dispose();
        _sampleWriter.Dispose();
    }
    #endregion
}