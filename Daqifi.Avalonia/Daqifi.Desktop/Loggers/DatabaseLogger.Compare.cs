using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.SignalLab;
using OxyPlot;
using OxyPlot.Series;

namespace Daqifi.Desktop.Logger;

// Downstream-only: no upstream counterpart. Another recording under the open one, to see what changed.
public partial class DatabaseLogger
{
    /// <summary>The opacity of the lines of the compared recording, which have the colours of the open one.</summary>
    private const byte COMPARED_ALPHA = 0x70;

    private ComparedRecording? _compared;
    private ComparedRecording.Detail? _comparedDetail;

    /// <summary>The lines of the compared recording, by the channel of the open one.</summary>
    private readonly Dictionary<(string deviceSerial, string channelName), ChannelLineSeries> _comparedLines = [];
    private CancellationTokenSource? _compareCts;
    private CancellationTokenSource? _comparedDetailCts;

    /// <summary>The reads of the compared recording, so that <see cref="SuspendConsumer"/> can wait for them. It never fails.</summary>
    private Task _compareRead = Task.CompletedTask;

    /// <summary>How far the compared recording is moved to the right, in milliseconds.</summary>
    private double _comparisonShift;

    /// <summary>What <see cref="ComparisonNote"/> says of the channels, whatever the shift is.</summary>
    private string _comparedUnitsNote = string.Empty;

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

    /// <summary>
    /// Shows <paramref name="session"/> pale under the open recording, from the same start. The same session a second
    /// time, or the open one, ends the comparison.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CompareAsync(LoggingSession? session)
    {
        var isEnd = session is null || CurrentSession is not { } open || IsSameRecording(session, ComparedSession) || IsSameRecording(session, open);
        StopComparing();
        if (isEnd || session is null) { return; }

        var cts = _compareCts = new CancellationTokenSource();
        ComparedSession = session;
        IsReadingComparison = true;
        var items = LegendItems.ToList();
        var wanted = items.ConvertAll(item => new ComparedChannel(item.DeviceSerialNo, item.ChannelName, IsDigital(item), item.Unit));
        var read = ReadCompared(cts, token =>
            ComparedRecording.Read(_sessionDataRepository, session, wanted, SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL, token));
        var (recording, isFailed) = await read;
        UiThread.Invoke(() =>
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
        _compareRead = Task.WhenAll(_compareRead, task);
        return task;
    }

    private void ShowCompared(ComparedRecording recording, List<LoggedSeriesLegendItem> items)
    {
        _compared = recording;
        foreach (var item in items)
        {
            if (!recording.Channels.Contains((item.DeviceSerialNo, item.ChannelName))) { continue; }
            var open = item.ActualSeries;
            var line = new ChannelLineSeries
            {
                IsDigital = IsDigital(item),
                Under = open,
                Title = $"{item.ChannelName} · {recording.Session.Name}",
                Color = OxyColor.FromAColor(COMPARED_ALPHA, open.Color),
                StrokeThickness = open.StrokeThickness,
                Dashes = open.Dashes,
                TrackerFormatString = PlotModelFactory.TrackerFormat(null),
                XAxisKey = open.XAxisKey,
                YAxisKey = open.YAxisKey,
            };
            _comparedLines[(item.DeviceSerialNo, item.ChannelName)] = line;
            // Under the lines of the open recording.
            PlotModel.Series.Insert(0, line);
        }

        ComparisonNote = _comparedUnitsNote =
            recording.OtherUnits.Count > 0 ? $"Not compared, because the units differ: {string.Join(", ", recording.OtherUnits)}."
            : _comparedLines.Count == 0 ? "The two sessions have no channel in common."
            : string.Empty;

        // The other recording can be much longer. The view stays on the open one.
        if (double.IsFinite(TimeAxis.ActualMinimum) && TimeAxis.ActualMaximum > TimeAxis.ActualMinimum)
        {
            TimeAxis.Zoom(TimeAxis.ActualMinimum, TimeAxis.ActualMaximum);
        }

        PlotModelFactory.LayOutValueAxes(PlotModel);
        PlaceComparedAgain();
    }

    /// <summary>Ends the comparison when its recording is not one of <paramref name="listed"/> any more.</summary>
    internal void StopComparingWithout(IEnumerable<LoggingSession> listed)
    {
        if (ComparedSession is { } compared && !listed.Any(session => IsSameRecording(session, compared))) { StopComparing(); }
    }

    [RelayCommand]
    private void StopComparing()
    {
        _compareCts?.Cancel();
        _compareCts = null;
        ForgetComparedDetail();
        IsReadingComparison = false;
        ComparedSession = null;
        ComparisonNote = string.Empty;
        _compared = null;
        ComparisonShiftText = "0";
        foreach (var item in LegendItems) { item.Change = null; }
        if (_comparedLines.Count == 0) { return; }
        foreach (var line in _comparedLines.Values) { PlotModel.Series.Remove(line); }
        _comparedLines.Clear();
        PlotModel.InvalidatePlot(true);
    }

    private void ForgetComparedDetail()
    {
        _comparedDetailCts?.Cancel();
        _comparedDetailCts = null;
        _comparedDetail = null;
    }

    partial void OnComparisonShiftTextChanged(string value)
    {
        // The box itself puts the last number back over a text that is none.
        var seconds = 0.0;
        if (!string.IsNullOrWhiteSpace(value) && !LabFormat.TryRead(value, out seconds)) { return; }
        _comparisonShift = seconds * 1000;
        PlaceComparedAgain();
    }

    /// <summary>
    /// Finds the shift by itself: the place where the other recording has the shape of what shows of the open one. So the
    /// user can zoom to one event first, and that event is on top of the same event then.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LineUpAsync()
    {
        if (_compared is not { } compared) { return; }
        var (from, to) = VisibleTime();
        var lines = LegendItems.Where(item => item.IsVisible && _comparedLines.ContainsKey((item.DeviceSerialNo, item.ChannelName)))
            .Select(item => (Key: (item.DeviceSerialNo, item.ChannelName), Open: OpenPointsOf(item), IsDigital: IsDigital(item))).Where(line => line.Open.Count > 0).ToList();
        if (lines.Count > 0)
        {
            // Not the empty space next to the recording, which is there after a zoom out.
            from = Math.Max(from, lines.Min(line => line.Open[0].X));
            to = Math.Min(to, lines.Max(line => line.Open[^1].X));
        }

        var part = compared.IsExact ? 0 : (compared.End - compared.Start) / SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL;
        if (lines.Count > 0 && to - from < RecordingAlignment.ShortestRange(compared.End - compared.Start, part))
        {
            ComparisonNote = "Too little shows to line up with this long session. Zoom out and try again.";
            return;
        }

        ForgetComparedDetail();
        var cts = _comparedDetailCts = new CancellationTokenSource();
        IsReadingComparison = true;
        var (found, isFailed) = await ReadCompared(cts, token =>
        {
            List<RecordingAlignment.Pair> Pairs(ComparedRecording.Detail? detail) =>
                lines.ConvertAll(line => new RecordingAlignment.Pair(line.Open, compared.Points(line.Key, detail), line.IsDigital));
            if (RecordingAlignment.Find(Pairs(null), from, to, part, token) is not { } near) { return null; }

            // A long recording is held as parts. For the exact shift, read every sample of the place that was found.
            var detail = compared.IsExact ? null : compared.ReadDetail(
                _sessionDataRepository, from - near.Shift - 3 * near.Step, to - near.Shift + 3 * near.Step, MAIN_PLOT_BUCKET_COUNT, token);
            return ShiftText(RecordingAlignment.Refine(Pairs(detail), from, to, near, token));
        });
        UiThread.Invoke(() =>
        {
            if (_comparedDetailCts != cts) { return; }

            _comparedDetailCts = null;
            IsReadingComparison = false;
            ComparisonNote = isFailed ? "The app could not read this session."
                : found is null ? "No shift found: the two sessions do not look alike in what shows."
                : _comparedUnitsNote;
            if (found is null || found == ComparisonShiftText) { PlaceComparedAgain(); }
            else { ComparisonShiftText = found; }
        });
    }

    /// <summary>Milliseconds as the text of the shift, with the digits that the search can tell.</summary>
    private static string ShiftText(RecordingAlignment.Place place)
    {
        var digits = (int)Math.Clamp(Math.Floor(-Math.Log10(place.Step / 1000)), 0, 6);
        // The sum makes 0 of a negative 0.
        return (Math.Round(place.Shift / 1000, digits) + 0.0).ToString("0.######", CultureInfo.CurrentCulture);
    }

    /// <summary>The points on the plot, without the breaks at the gaps. The list belongs to the caller.</summary>
    private static List<DataPoint> OpenPointsOf(LoggedSeriesLegendItem item) =>
        item.ActualSeries.ItemsSource is IReadOnlyList<DataPoint> points ? [.. points.Where(point => point.IsDefined())] : [];

    private void PlaceComparedAgain()
    {
        if (_compared is null) { return; }
        var (from, to) = VisibleTime();
        PlaceComparedLines(from, to);
        ReadComparedDetail(from, to);
        PlotModel.InvalidatePlot(true);
    }

    /// <summary>The range that shows. A plot that was not drawn yet has none, and then it is all of the time.</summary>
    private (double From, double To) VisibleTime() =>
        double.IsFinite(TimeAxis.ActualMinimum) && TimeAxis.ActualMaximum > TimeAxis.ActualMinimum
            ? (TimeAxis.ActualMinimum, TimeAxis.ActualMaximum)
            : (double.NegativeInfinity, double.PositiveInfinity);

    private void PlaceComparedLines(double from, double to)
    {
        if (_compared is not { } compared) { return; }
        foreach (var (key, line) in _comparedLines)
        {
            line.ItemsSource = compared.Line(
                key, from - _comparisonShift, to - _comparisonShift, _comparisonShift, MAIN_PLOT_BUCKET_COUNT, _comparedDetail);
        }
    }

    /// <summary>For a zoom into a long recording: reads every sample of what shows, and draws it when it is there.</summary>
    private async void ReadComparedDetail(double visibleFrom, double visibleTo)
    {
        if (_compared is not { IsExact: false } compared || _comparedLines.Count == 0) { return; }
        var from = visibleFrom - _comparisonShift;
        var to = visibleTo - _comparisonShift;
        if (_comparedDetail is { } old && old.From == from && old.To == to) { return; }

        ForgetComparedDetail();
        IsReadingComparison = false;
        // As NeedsMoreDetail does it for the open recording.
        var visibleParts = (to - from) / (compared.End - compared.Start) * SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL;
        if (!(visibleParts < MAIN_PLOT_BUCKET_COUNT / 2) || to < compared.Start || from > compared.End) { return; }

        var cts = _comparedDetailCts = new CancellationTokenSource();
        IsReadingComparison = true;
        var (detail, _) = await ReadCompared(cts, token =>
            compared.ReadDetail(_sessionDataRepository, from, to, MAIN_PLOT_BUCKET_COUNT, token));
        UiThread.Invoke(() =>
        {
            if (_comparedDetailCts != cts) { return; }

            _comparedDetailCts = null;
            IsReadingComparison = false;
            if (detail is null) { return; }
            _comparedDetail = detail;
            PlaceComparedLines(from + _comparisonShift, to + _comparisonShift);
            PlotModel.InvalidatePlot(true);
        });
    }

    /// <summary>
    /// What changed in each shown channel. Both recordings count only where both have samples: without that, a shift
    /// or a recording that ended earlier would be a change of the mean.
    /// </summary>
    private void RefreshChanges(double xMin, double xMax)
    {
        if (_compared is not { } compared) { return; }
        var open = _allSessionPoints.Values.Where(points => points.Count > 0).ToList();
        if (open.Count == 0) { return; }
        var from = Math.Max(xMin, Math.Max(open.Min(points => points[0].X), compared.Start + _comparisonShift));
        var to = Math.Min(xMax, Math.Min(open.Max(points => points[^1].X), compared.End + _comparisonShift));
        foreach (var item in LegendItems)
        {
            item.Change = item.IsVisible
                && compared.Stats((item.DeviceSerialNo, item.ChannelName), from - _comparisonShift, to - _comparisonShift, _comparedDetail) is { } other
                ? new StatsChange(
                    ComputeVisibleStats(item.ActualSeries, from, to) with { Unit = item.Unit }, other with { Unit = item.Unit })
                : null;
        }
    }
}
