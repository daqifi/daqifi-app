using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OxyPlot;
using OxyPlot.Series;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Logger;

// Downstream-only: no upstream counterpart. Another recording under the open one, to compare the two.
public partial class DatabaseLogger
{
    /// <summary>The parts of the whole recording that the compared lines have. Each part keeps its lowest and highest value.</summary>
    private const int COMPARED_PARTS = 4000;

    /// <summary>The compared line of a channel, and its points without the shift.</summary>
    private readonly Dictionary<(string deviceSerial, string channelName), (LineSeries Line, List<DataPoint> Points)> _comparedLines = [];
    private CancellationTokenSource? _compareCts;

    /// <summary>What the user must know of the lines, whatever the shift is.</summary>
    private string _comparedLinesNote = string.Empty;

    /// <summary>The recording that shows pale under the open one, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComparing))]
    private LoggingSession? _comparedSession;

    /// <summary>What the user must know, for example that no channel is in both recordings. Empty without a problem.</summary>
    [ObservableProperty]
    private string _comparisonNote = string.Empty;

    /// <summary>The number of seconds that the user typed. It moves the compared recording to the right.</summary>
    [ObservableProperty]
    private string _comparisonShift = "0";

    public bool IsComparing => ComparedSession is not null;

    /// <summary>
    /// Shows <paramref name="session"/> pale under the open recording, from the same start. The same session a second
    /// time, or the open one, ends the comparison.
    /// </summary>
    [RelayCommand]
    private async Task CompareAsync(LoggingSession? session)
    {
        var isEnd = session is null || session == ComparedSession || CurrentSession is null || session.ID == CurrentSession.ID;
        StopComparing();
        if (isEnd || session is null) { return; }

        var cts = _compareCts = new CancellationTokenSource();
        ComparedSession = session;
        // The channels of the open recording, with the colours that the user knows.
        var open = LegendItems.Where(item => item.ActualSeries.YAxisKey == PlotModelFactory.ANALOG_AXIS_KEY).ToList();
        try
        {
            var compared = await Task.Run(() => ReadCompared(session, open.ToDictionary(KeyOf, item => item.Unit), cts.Token), cts.Token);
            if (cts.IsCancellationRequested) { return; }
            foreach (var item in open)
            {
                if (compared.Points.GetValueOrDefault(KeyOf(item)) is not { Count: > 0 } line) { continue; }
                var series = new LineSeries
                {
                    Title = $"{item.ChannelName} · {session.Name}",
                    Color = OxyColor.FromAColor(0x70, item.ActualSeries.Color),
                    StrokeThickness = item.ActualSeries.StrokeThickness,
                    LineStyle = LineStyle.Solid,
                    TrackerFormatString = item.ActualSeries.TrackerFormatString,
                    XAxisKey = item.ActualSeries.XAxisKey,
                    YAxisKey = PlotModelFactory.ANALOG_AXIS_KEY,
                    IsVisible = item.IsVisible,
                };
                _comparedLines[KeyOf(item)] = (series, line);
                // Under the lines of the open recording.
                PlotModel.Series.Insert(0, series);
            }

            ComparisonNote = _comparedLinesNote = compared.OtherUnits.Count > 0
                ? $"Not shown, because the units differ: {string.Join(", ", compared.OtherUnits)}."
                : _comparedLines.Count == 0 ? "No analog channel is in both recordings."
                : string.Empty;
            PlaceComparedLines();
        }
        catch (OperationCanceledException)
        {
            // The user chose another recording.
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, $"Session {session.ID} could not be read for a comparison");
            if (!cts.IsCancellationRequested) { ComparisonNote = "The app could not read this recording."; }
        }
    }

    private static (string deviceSerial, string channelName) KeyOf(LoggedSeriesLegendItem item) => (item.DeviceSerialNo, item.ChannelName);

    /// <summary>
    /// The lines of <paramref name="session"/> for the channels in <paramref name="wanted"/>. A channel of the same name
    /// on another device counts too, when the name is there only once: two boards that measure the same thing. A channel
    /// with another unit than the one in <paramref name="wanted"/> gets no line, because both have one axis. Two units
    /// that the app does not know count as the same.
    /// </summary>
    private ComparedLines ReadCompared(
        LoggingSession session, Dictionary<(string deviceSerial, string channelName), string?> wanted, CancellationToken token)
    {
        var none = new ComparedLines([], []);
        var initial = _sessionDataRepository.LoadInitialSession(session.ID);
        if (initial.IsEmpty || initial.FirstTime is not { } first) { return none; }

        var analog = initial.Channels.Where(channel => channel.Type == ChannelType.Analog).ToList();
        var recorded = _sessionDataRepository.LoadRecordedChannels(session.ID);
        var otherUnits = new List<string>();
        var sources = new Dictionary<(string, string), (string, string)>();
        foreach (var (key, unit) in wanted)
        {
            var sameName = analog.Where(channel => channel.ChannelName == key.channelName).ToList();
            var source = sameName.Find(channel => channel.DeviceSerialNo == key.deviceSerial)
                ?? (sameName.Count == 1 && wanted.Keys.Count(other => other.channelName == key.channelName) == 1 ? sameName[0] : null);
            if (source is null) { continue; }
            var sourceUnit = source.RecordedUnit(recorded, session.AnalogValuesAreRawCounts ? RAW_COUNTS_STATS_UNIT : null);
            if (sourceUnit == unit) { sources[key] = (source.DeviceSerialNo, source.ChannelName); }
            else { otherUnits.Add($"{key.channelName} ({unit ?? "no unit"}, here {sourceUnit ?? "no unit"})"); }
        }

        if (sources.Count == 0) { return none with { OtherUnits = otherUnits }; }
        var envelope = _sessionDataRepository.LoadEnvelope(session, first, sources.Values.Distinct().ToDictionary(key => key, _ => false), COMPARED_PARTS, token);
        return new ComparedLines(
            envelope is null ? [] : sources.ToDictionary(pair => pair.Key, pair => envelope.Points.GetValueOrDefault(pair.Value) ?? []), otherUnits);
    }

    /// <param name="Points">The points for the channels of the open recording.</param>
    /// <param name="OtherUnits">The channels with no line because of their unit, in words.</param>
    private sealed record ComparedLines(
        Dictionary<(string deviceSerial, string channelName), List<DataPoint>> Points, IReadOnlyList<string> OtherUnits);

    [RelayCommand]
    private void StopComparing()
    {
        _compareCts?.Cancel();
        _compareCts = null;
        foreach (var (line, _) in _comparedLines.Values) { PlotModel.Series.Remove(line); }
        _comparedLines.Clear();
        ComparedSession = null;
        ComparisonNote = _comparedLinesNote = string.Empty;
        ComparisonShift = "0";
        PlotModel.InvalidatePlot(true);
    }

    partial void OnComparisonShiftChanged(string value) => PlaceComparedLines();

    private void PlaceComparedLines()
    {
        if (_comparedLines.Count == 0) { return; }
        var isNumber = double.TryParse(ComparisonShift, NumberStyles.Float, CultureInfo.CurrentCulture, out var seconds) && double.IsFinite(seconds);
        ComparisonNote = isNumber ? _comparedLinesNote : "Give the shift as a number of seconds.";
        if (!isNumber) { return; }
        foreach (var (line, points) in _comparedLines.Values)
        {
            line.ItemsSource = seconds == 0 ? points : points.ConvertAll(point => new DataPoint(point.X + seconds * 1000, point.Y));
        }

        PlotModel.InvalidatePlot(true);
    }

    /// <summary>A channel that the user hides in the legend hides in both recordings.</summary>
    private void ShowComparedLine(string deviceSerialNo, string channelName, bool visible)
    {
        if (_comparedLines.TryGetValue((deviceSerialNo, channelName), out var compared)) { compared.Line.IsVisible = visible; }
    }
}
