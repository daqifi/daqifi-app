using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.SignalLab;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;

namespace Daqifi.Desktop.Logger;

/// <summary>The plot of a recording that <see cref="RecordingComparison"/> puts another recording under.</summary>
internal interface IComparedPlot
{
    UiThread UiThread { get; }

    LoggingSession? OpenSession { get; }

    PlotModel? Model { get; }

    IReadOnlyList<LoggedSeriesLegendItem> Legend { get; }

    SessionDataRepository? Repository { get; }

    /// <summary>The parts of the time range that a long recording is held as.</summary>
    int Parts { get; }

    /// <summary>
    /// The parts of the visible range that the plot draws. Null for a plot that always has the whole line, so that a pan shows
    /// it at once.
    /// </summary>
    int? Buckets { get; }

    /// <summary>The parts of the visible range that a zoom into a long recording reads.</summary>
    int DetailParts { get; }

    /// <summary>
    /// True while the plot shows only a part of the samples and the app reads the others. A pulse can be missing then, so
    /// nothing lines up on it. Call <see cref="RecordingComparison.OnReadingOpenChanged"/> after a change.
    /// </summary>
    bool IsReadingOpen { get; }

    /// <summary>
    /// A read of every sample of the open recording from <paramref name="from"/> to <paramref name="to"/>, for the
    /// background. Null when the plot shows this range as well as <paramref name="parts"/> parts can.
    /// </summary>
    Func<CancellationToken, SessionDataRepository.SampleEnvelope?>? OpenReader(double from, double to, int parts);

    /// <summary>The time from the first to the last sample of the open recording, or null without one.</summary>
    (double From, double To)? OpenTime { get; }

    /// <summary>The statistics of a channel of the open recording. The caller sets the unit.</summary>
    VisibleRangeStats StatsOf(LoggedSeriesLegendItem item, double from, double to);
}

/// <summary>
/// Another recording under the open one, to see what changed: in Logged Data on the desktop and in the session viewer on
/// the phone. Use it on the UI thread.
/// </summary>
// Downstream-only: no upstream counterpart.
public sealed partial class RecordingComparison : ObservableObject
{
    private readonly IComparedPlot _plot;
    private readonly AppLogger _appLogger = AppLogger.Instance;

    internal RecordingComparison(IComparedPlot plot) => _plot = plot;

    /// <summary>For a plot without <see cref="IComparedPlot.Buckets"/>: a number that no line reaches, so it has all its points.</summary>
    private const int EVERY_POINT = int.MaxValue / 4;

    /// <summary>The parts that a read of a place of a long recording gives, for <see cref="LineUpAsync"/>.</summary>
    private const int DETAIL_PARTS = 2000;

    /// <summary>The opacity of the lines of the compared recording, which have the colours of the open one.</summary>
    private const byte COMPARED_ALPHA = 0x70;

    private ComparedRecording? _compared;
    private ComparedRecording.Detail? _comparedDetail;

    /// <summary>The lines of the compared recording, by the channel of the open one.</summary>
    private readonly Dictionary<(string deviceSerial, string channelName), ChannelLineSeries> _comparedLines = [];
    private CancellationTokenSource? _compareCts;
    private CancellationTokenSource? _comparedDetailCts;

    /// <summary>The read of the last <see cref="LineUpAsync"/>. It runs while <see cref="_comparedDetailCts"/> is the same.</summary>
    private CancellationTokenSource? _lineUpCts;

    /// <summary>The reads of the compared recording, so that the owner can wait for them. It never fails.</summary>
    internal Task Reads { get; private set; } = Task.CompletedTask;

    /// <summary>How far the compared recording is moved to the right, in milliseconds.</summary>
    private double _comparisonShift;

    /// <summary>What <see cref="ComparisonNote"/> says of the channels, whatever the shift is.</summary>
    private string _comparedNote = string.Empty;

    /// <summary>The recording that shows pale under the open one, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComparing))]
    private LoggingSession? _comparedSession;

    /// <summary>What the user must know, for example that no channel is in both recordings. Empty without a problem.</summary>
    [ObservableProperty]
    private string _comparisonNote = string.Empty;

    /// <summary>True while the app reads samples of the compared recording.</summary>
    [ObservableProperty]
    private bool _isReadingComparison;

    /// <summary>The number of seconds that the user typed. It moves the compared recording to the right.</summary>
    [ObservableProperty]
    private string _comparisonShiftText = "0";

    public bool IsComparing => ComparedSession is not null;

    /// <summary>Another recording shows, or none, or it moved. Then <see cref="ForLab"/> has another answer.</summary>
    internal event Action? Placed;

    /// <summary>The compared recording for the lab, or null while none shows.</summary>
    internal ComparedPart? ForLab(IDbContextFactory<LoggingContext> contexts) => _compared is not { } compared ? null : new ComparedPart(
        new DatabaseRecording(compared.Session, contexts), compared.Session.Name,
        compared.Sources.ToDictionary(pair => new SignalKey(pair.Key.DeviceSerialNo, pair.Key.ChannelName), pair => new SignalKey(pair.Value.DeviceSerialNo, pair.Value.ChannelName)),
        compared.FirstTime.Ticks - (long)Math.Round(_comparisonShift * TimeSpan.TicksPerMillisecond));

    /// <summary>
    /// Shows <paramref name="session"/> pale under the open recording, from the same start. The same session a second
    /// time, or the open one, ends the comparison.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CompareAsync(LoggingSession? session)
    {
        var open = _plot.OpenSession;
        var isEnd = session is null || open is null || _plot.Repository is null || IsSameRecording(session, ComparedSession) || IsSameRecording(session, open);
        StopComparing();
        if (isEnd || session is null || open is null || _plot.Repository is not { } repository) { return; }

        var cts = _compareCts = new CancellationTokenSource();
        ComparedSession = session;
        IsReadingComparison = true;
        var items = _plot.Legend.ToList();
        var wanted = items.ConvertAll(item => new ComparedChannel(item.DeviceSerialNo, item.ChannelName, IsDigital(item), item.Unit));
        var read = ReadCompared(cts, token =>
            ComparedRecording.Read(repository, session, open, wanted, _plot.Parts, token));
        var (recording, isFailed) = await read;
        _plot.UiThread.Invoke(() =>
        {
            // StopComparing, on this thread, forgets this read.
            if (_compareCts != cts) { return; }

            IsReadingComparison = false;
            if (isFailed || recording is null)
            {
                ComparisonNote = isFailed ? "The app could not read this session." : "This session is no longer stored.";
                return;
            }

            ShowCompared(recording, items);
        });
    }

    private static bool IsSameRecording(LoggingSession session, LoggingSession? other) =>
        other is not null && (ReferenceEquals(session, other) || (session.RecordingId is { } id && id == other.RecordingId));

    private static bool IsDigital(LoggedSeriesLegendItem item) => item.ActualSeries is ChannelLineSeries { IsDigital: true };

    /// <summary>Runs a read in the background. A cancelled one gives null, and one that failed says so.</summary>
    private Task<(T? Result, bool IsFailed)> ReadCompared<T>(CancellationTokenSource cts, Func<CancellationToken, T?> read) where T : class
    {
        var task = Task.Run<(T?, bool)>(() =>
        {
            try
            {
                return (read(cts.Token), false);
            }
            catch (OperationCanceledException)
            {
                return (null, false);
            }
            catch (Exception ex)
            {
                _appLogger.Error(ex, "Failed to read the session to compare with");
                return (null, true);
            }
        });
        Reads = Task.WhenAll(Reads, task);
        return task;
    }

    private void ShowCompared(ComparedRecording recording, List<LoggedSeriesLegendItem> items)
    {
        if (_plot.Model is not { } model) { return; }
        _compared = recording;
        var renamed = new List<string>();
        foreach (var item in items)
        {
            var key = (item.DeviceSerialNo, item.ChannelName);
            if (!recording.Channels.Contains(key)) { continue; }
            var name = recording.NameOf(key);
            if (name != item.ChannelName) { renamed.Add($"{item.ChannelName} (here {name})"); }
            var open = item.ActualSeries;
            var line = new ChannelLineSeries
            {
                IsDigital = IsDigital(item),
                Under = open,
                Title = $"{name} · {recording.Session.Name}",
                Color = OxyColor.FromAColor(COMPARED_ALPHA, open.Color),
                StrokeThickness = open.StrokeThickness,
                Dashes = open.Dashes,
                TrackerFormatString = PlotModelFactory.TrackerFormat(null),
                XAxisKey = open.XAxisKey,
                YAxisKey = open.YAxisKey,
            };
            _comparedLines[key] = line;
            // Under the lines of the open recording.
            model.Series.Insert(0, line);
        }

        List<string> notes = [];
        if (renamed.Count > 0) { notes.Add($"Same input, but another name: {string.Join(", ", renamed)}."); }
        if (recording.OtherUnits.Count > 0) { notes.Add($"Not compared, because the units differ: {string.Join(", ", recording.OtherUnits)}."); }
        else if (_comparedLines.Count == 0) { notes.Add("The two sessions have no channel in common."); }
        ComparisonNote = _comparedNote = string.Join(" ", notes);

        // The other recording can be much longer. The view stays on the open one.
        if (VisibleTime() is var (from, to) && double.IsFinite(from)) { TimeAxis(model)?.Zoom(from, to); }

        PlotModelFactory.LayOutValueAxes(model);
        PlaceComparedAgain();
        Placed?.Invoke();
    }

    /// <summary>Ends the comparison when its recording is not one of <paramref name="listed"/> any more.</summary>
    internal void StopComparingWithout(IEnumerable<LoggingSession> listed)
    {
        if (ComparedSession is { } compared && !listed.Any(session => IsSameRecording(session, compared))) { StopComparing(); }
    }

    /// <summary>Stops the reads, which hold the database open. What shows stays.</summary>
    internal void CancelReads()
    {
        _compareCts?.Cancel();
        _comparedDetailCts?.Cancel();
    }

    [RelayCommand]
    internal void StopComparing()
    {
        _compareCts?.Cancel();
        _compareCts = null;
        ForgetComparedDetail();
        IsReadingComparison = false;
        ComparedSession = null;
        ComparisonNote = string.Empty;
        _compared = null;
        ComparisonShiftText = "0";
        Placed?.Invoke();
        foreach (var item in _plot.Legend) { item.Change = null; }
        if (_comparedLines.Count == 0) { return; }
        foreach (var line in _comparedLines.Values) { _plot.Model?.Series.Remove(line); }
        _comparedLines.Clear();
        _plot.Model?.InvalidatePlot(true);
    }

    private void ForgetComparedDetail()
    {
        _comparedDetailCts?.Cancel();
        _comparedDetailCts = null;
        _comparedDetail = null;
    }

    /// <summary>The last text that was a number. The plot shows this shift.</summary>
    private string _usedShiftText = "0";

    partial void OnComparisonShiftTextChanged(string value)
    {
        if (value == _usedShiftText) { return; }
        var seconds = 0.0;
        if (!string.IsNullOrWhiteSpace(value) && !LabFormat.TryRead(value, out seconds))
        {
            // The box must not say something else than the plot shows.
            ComparisonShiftText = _usedShiftText;
            return;
        }

        _usedShiftText = value;
        _comparisonShift = seconds * 1000;
        PlaceComparedAgain();
        if (_compared is not null) { Placed?.Invoke(); }
    }

    /// <summary>
    /// Finds the shift by itself: the place where the other recording has the shape of what shows of the open one. So the
    /// user can zoom to one event first, and that event is on top of the same event then.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanLineUp))]
    private async Task LineUpAsync()
    {
        if (_compared is not { } compared || _plot.Repository is not { } repository) { return; }
        var (from, to) = VisibleTime();
        var lines = _plot.Legend.Where(item => item.IsVisible && _comparedLines.ContainsKey((item.DeviceSerialNo, item.ChannelName)))
            .Select(item => (Key: (item.DeviceSerialNo, item.ChannelName), Open: OpenPointsOf(item), IsDigital: IsDigital(item))).Where(line => line.Open.Count > 0).ToList();
        if (lines.Count > 0)
        {
            // Not the empty space next to the recording, which is there after a zoom out.
            from = Math.Max(from, lines.Min(line => line.Open[0].X));
            to = Math.Min(to, lines.Max(line => line.Open[^1].X));
        }

        var part = compared.IsExact ? 0 : (compared.End - compared.Start) / _plot.Parts;
        if (lines.Count > 0 && to - from < RecordingAlignment.ShortestRange(compared.End - compared.Start, part))
        {
            ComparisonNote = "Too little shows to line up with this long session. Zoom out and try again.";
            return;
        }

        var readOpen = _plot.OpenReader(from, to, DETAIL_PARTS);
        ForgetComparedDetail();
        var cts = _lineUpCts = _comparedDetailCts = new CancellationTokenSource();
        IsReadingComparison = true;
        var (found, isFailed) = await ReadCompared(cts, token =>
        {
            var every = readOpen?.Invoke(token);
            var open = lines.ConvertAll(line => every?.Points.GetValueOrDefault(line.Key) is { Count: > 0 } points
                ? every.Gaps.Apply(line.Key, points) : line.Open);
            List<RecordingAlignment.Pair> Pairs(ComparedRecording.Detail? detail) =>
                [.. lines.Select((line, i) => new RecordingAlignment.Pair(open[i], compared.Points(line.Key, detail), line.IsDigital))];
            if (RecordingAlignment.Find(Pairs(null), from, to, part, token) is not { } near) { return null; }

            // A long recording is held as parts. For the exact shift, read every sample of the place that was found.
            var detail = compared.IsExact ? null : compared.ReadDetail(
                repository, from - near.Shift - 3 * near.Step, to - near.Shift + 3 * near.Step, DETAIL_PARTS, token);
            return ShiftText(RecordingAlignment.Refine(Pairs(detail), from, to, near, token));
        });
        _plot.UiThread.Invoke(() =>
        {
            if (_comparedDetailCts != cts) { return; }

            _comparedDetailCts = null;
            IsReadingComparison = false;
            ComparisonNote = isFailed ? "The app could not read this session."
                : found is null ? "No shift found: the two sessions do not look alike in what shows."
                : _comparedNote;
            if (found is null || found == ComparisonShiftText) { PlaceComparedAgain(); }
            else { ComparisonShiftText = found; }
        });
    }

    private bool CanLineUp() => !_plot.IsReadingOpen;

    /// <summary>The plot started or ended to read the samples that it does not show yet.</summary>
    internal void OnReadingOpenChanged() => LineUpCommand.NotifyCanExecuteChanged();

    /// <summary>Milliseconds as the text of the shift, with the digits that the search can tell.</summary>
    private static string ShiftText(RecordingAlignment.Place place)
    {
        var digits = (int)Math.Clamp(Math.Floor(-Math.Log10(place.Step / 1000)), 0, 6);
        // The sum makes 0 of a negative 0.
        return (Math.Round(place.Shift / 1000, digits) + 0.0).ToString("0.######", CultureInfo.CurrentCulture);
    }

    /// <summary>The points on the plot, with the breaks at the gaps. The list belongs to the caller.</summary>
    private static List<DataPoint> OpenPointsOf(LoggedSeriesLegendItem item) =>
        item.ActualSeries.ItemsSource is IReadOnlyList<DataPoint> points ? [.. points] : [];

    private void PlaceComparedAgain()
    {
        if (_compared is null) { return; }
        var (from, to) = VisibleTime();
        PlaceLines(from, to);
        ReadDetail(from, to);
        // The desktop computes its statistics after each update of the plot, and these with them.
        if (_plot.Buckets is null) { RefreshChanges(from, to); }
        _plot.Model?.InvalidatePlot(true);
    }

    private static Axis? TimeAxis(PlotModel? model) => model?.Axes.FirstOrDefault(axis => axis.Key == PlotModelFactory.TIME_AXIS_KEY);

    /// <summary>The range that shows. A plot that was not drawn yet has none, and then it is all of the time.</summary>
    private (double From, double To) VisibleTime() =>
        TimeAxis(_plot.Model) is { } time && double.IsFinite(time.ActualMinimum) && time.ActualMaximum > time.ActualMinimum
            ? (time.ActualMinimum, time.ActualMaximum)
            : (double.NegativeInfinity, double.PositiveInfinity);

    /// <summary>Draws the part of the lines that shows, from the samples in memory.</summary>
    internal void PlaceLines(double from, double to)
    {
        if (_compared is not { } compared) { return; }
        if (_plot.Buckets is null) { (from, to) = (double.NegativeInfinity, double.PositiveInfinity); }
        foreach (var (key, line) in _comparedLines)
        {
            line.ItemsSource = compared.Line(
                key, from - _comparisonShift, to - _comparisonShift, _comparisonShift, _plot.Buckets ?? EVERY_POINT, _comparedDetail);
        }
    }

    /// <summary>The changes of the range that shows, after a zoom or a pan of a plot that does not compute them itself.</summary>
    internal void RefreshChanges()
    {
        var (from, to) = VisibleTime();
        RefreshChanges(from, to);
    }

    /// <summary>
    /// A zoom or a pan ended a moment ago. A search for the shift that the user started in that moment goes on, and it
    /// reads what shows when it ends.
    /// </summary>
    internal void OnViewSettled(double visibleFrom, double visibleTo)
    {
        if (_comparedDetailCts is { } running && running == _lineUpCts) { return; }
        ReadDetail(visibleFrom, visibleTo);
    }

    /// <summary>For a zoom into a long recording: reads every sample of what shows, and draws it when it is there.</summary>
    private async void ReadDetail(double visibleFrom, double visibleTo)
    {
        if (_plot is not { DetailParts: var parts, Repository: { } repository } || _compared is not { IsExact: false } compared || _comparedLines.Count == 0) { return; }
        var from = visibleFrom - _comparisonShift;
        var to = visibleTo - _comparisonShift;
        if (_comparedDetail is { } old && old.From == from && old.To == to) { return; }

        ForgetComparedDetail();
        IsReadingComparison = false;
        // As NeedsMoreDetail does it for the open recording.
        var visibleParts = (to - from) / (compared.End - compared.Start) * _plot.Parts;
        if (!(visibleParts < parts / 2) || to < compared.Start || from > compared.End) { return; }

        var cts = _comparedDetailCts = new CancellationTokenSource();
        IsReadingComparison = true;
        var (detail, _) = await ReadCompared(cts, token =>
            compared.ReadDetail(repository, from, to, parts, token));
        _plot.UiThread.Invoke(() =>
        {
            if (_comparedDetailCts != cts) { return; }

            _comparedDetailCts = null;
            if (detail is not null)
            {
                _comparedDetail = detail;
                PlaceLines(from + _comparisonShift, to + _comparisonShift);
                if (_plot.Buckets is null) { RefreshChanges(); }
                _plot.Model?.InvalidatePlot(true);
            }
            // Last: who waits for the read wants to see its samples.
            IsReadingComparison = false;
        });
    }

    /// <summary>
    /// What changed in each shown channel. Both recordings count only where both have samples: without that, a shift
    /// or a recording that ended earlier would be a change of the mean.
    /// </summary>
    internal void RefreshChanges(double xMin, double xMax)
    {
        if (_compared is not { } compared || _plot.OpenTime is not { } open) { return; }
        var from = Math.Max(xMin, Math.Max(open.From, compared.Start + _comparisonShift));
        var to = Math.Min(xMax, Math.Min(open.To, compared.End + _comparisonShift));
        foreach (var item in _plot.Legend)
        {
            item.Change = item.IsVisible
                && compared.Stats((item.DeviceSerialNo, item.ChannelName), from - _comparisonShift, to - _comparisonShift, _comparedDetail) is { } other
                ? new StatsChange(
                    _plot.StatsOf(item, from, to) with { Unit = item.Unit }, other with { Unit = item.Unit })
                : null;
        }
    }
}
