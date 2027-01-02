using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Axes;

namespace Daqifi.Avalonia.Views.Mobile;

// Another recording under the one that the viewer shows, as Logged Data has it on the desktop.
public partial class LoggedSessionsMobileViewModel : IComparedPlot
{
    /// <summary>The time without a new move after which the changes are those of the new range.</summary>
    private static readonly TimeSpan MoveEnds = TimeSpan.FromMilliseconds(200);

    private LoggingSession? _viewedSession;

    /// <summary>Whether the plot has every sample of the viewed session.</summary>
    private bool _viewerIsExact;

    /// <summary>The means of the parts of a long session, once all of its samples are read.</summary>
    private Dictionary<(string, string), List<PartMean>>? _viewerMeans;

    private Axis? _viewerTime;
    private int _moves;

    /// <summary>Another session under the viewed one.</summary>
    public RecordingComparison Comparison { get; }

    /// <summary>True while the user picks the session to compare with.</summary>
    [ObservableProperty]
    private bool _isPickingComparison;

    /// <summary>The sessions that the user can compare the viewed one with, in the order of the list.</summary>
    public ObservableCollection<LoggingSession> ComparisonChoices { get; } = [];

    /// <summary>True when the phone has another session, so "Compare" shows.</summary>
    public bool ViewerCanCompare => ViewerChannels.Count > 0 && Sessions.Any(IsComparable);

    private bool IsComparable(LoggingSession session) => session.ID != _viewedSessionId && !session.IsRecording;

    /// <summary>Asks which session to compare with. During a comparison, it changes to another one.</summary>
    [RelayCommand]
    private void PickComparison()
    {
        ComparisonChoices.Clear();
        foreach (var session in Sessions.Where(IsComparable)) { ComparisonChoices.Add(session); }
        IsPickingComparison = true;
    }

    [RelayCommand]
    private void CancelPickComparison()
    {
        IsPickingComparison = false;
        ComparisonChoices.Clear();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CompareWith(LoggingSession? session)
    {
        CancelPickComparison();
        // The lab takes the place of the plot, and the other session is on the plot.
        Lab.IsOpen = false;
        // The same one again would end the comparison.
        return session is null || ReferenceEquals(session, Comparison.ComparedSession)
            ? Task.CompletedTask
            : Comparison.CompareCommand.ExecuteAsync(session);
    }

    internal void OpenForComparison(LoggingSession session, PlotModel model, bool isExact)
    {
        (_viewedSession, _viewerIsExact, _viewerMeans) = (session, isExact, null);
        ForgetViewerDetail();
        _viewerTime = model.Axes.FirstOrDefault(axis => axis.Key == PlotModelFactory.TIME_AXIS_KEY);
        // The event is marked obsolete, but OxyPlot has no other one for a pan or a pinch, as in DatabaseLogger.
#pragma warning disable CS0618
        if (_viewerTime is { } time) { time.AxisChanged += OnViewerTimeChanged; }
#pragma warning restore CS0618
    }

    private void CloseComparison()
    {
        CancelPickComparison();
        Comparison.StopComparing();
#pragma warning disable CS0618
        if (_viewerTime is { } time) { time.AxisChanged -= OnViewerTimeChanged; }
#pragma warning restore CS0618
        (_viewedSession, _viewerTime, _viewerMeans) = (null, null, null);
        ForgetViewerDetail();
    }

    private async void OnViewerTimeChanged(object? sender, AxisChangedEventArgs e)
    {
        var move = ++_moves;
        await Task.Delay(MoveEnds);
        OnUi(() => { if (move == _moves) { OnViewerSettled(); } });
    }

    UiThread IComparedPlot.UiThread => UiThread.App;

    LoggingSession? IComparedPlot.OpenSession => _viewedSession;

    PlotModel? IComparedPlot.Model => SessionPlotModel;

    IReadOnlyList<LoggedSeriesLegendItem> IComparedPlot.Legend => ViewerChannels;

    SessionDataRepository? IComparedPlot.Repository => Repo();

    int IComparedPlot.Parts => VIEWER_PARTS;

    int? IComparedPlot.Buckets => null;

    int IComparedPlot.DetailParts => VIEWER_DETAIL_PARTS;

    bool IComparedPlot.IsReadingOpen => IsViewerRefining;

    partial void OnIsViewerRefiningChanged(bool value) => Comparison.OnReadingOpenChanged();

    Func<CancellationToken, SessionDataRepository.SampleEnvelope?>? IComparedPlot.OpenReader(double from, double to, int parts)
    {
        // The plot has the parts of the whole session, and after a zoom fewer parts of what shows than this wants.
        if (_viewerIsExact || _viewedSession is not { } session || _viewerOrigin is not { } origin || Repo() is not { } repository
            || ((IComparedPlot)this).OpenTime is not { } all || (to - from) / (all.To - all.From) * VIEWER_PARTS >= parts / 2)
        {
            return null;
        }

        var holdsValue = ViewerChannels.Where(item => item.IsVisible).ToDictionary(
            item => (item.DeviceSerialNo, item.ChannelName), item => item.ActualSeries is ChannelLineSeries { IsDigital: true });
        return token => repository.LoadRange(session, origin, from, to, holdsValue, parts, from, to, token);
    }

    (double From, double To)? IComparedPlot.OpenTime
    {
        get
        {
            var lines = ViewerChannels.Select(PointsOf).Where(points => points.Count > 0).ToList();
            return lines.Count == 0 ? null : (lines.Min(points => points[0].X), lines.Max(points => points[^1].X));
        }
    }

    VisibleRangeStats IComparedPlot.StatsOf(LoggedSeriesLegendItem item, double from, double to)
    {
        var stats = VisibleRangeStats.Compute(PointsOf(item), from, to, _viewerIsExact);
        var parts = _viewerDetail is { } detail && detail.From <= from && detail.To >= to ? detail.Samples.Means : _viewerMeans;
        return stats.Count > 0 && parts?.GetValueOrDefault((item.DeviceSerialNo, item.ChannelName)) is { } means
            ? stats with { Mean = PartMean.Over(means, from, to) ?? stats.Mean }
            : stats;
    }

    private static IReadOnlyList<DataPoint> PointsOf(LoggedSeriesLegendItem item) =>
        item.ActualSeries.ItemsSource as IReadOnlyList<DataPoint> ?? [];
}
