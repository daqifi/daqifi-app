using Daqifi.Desktop.Helpers;
using OxyPlot;

namespace Daqifi.Desktop.Logger;

// Downstream-only: no upstream counterpart. What the comparison with another recording needs from Logged Data.
public partial class DatabaseLogger : IComparedPlot
{
    /// <summary>Another recording under the open one.</summary>
    public RecordingComparison Comparison { get; }

    UiThread IComparedPlot.UiThread => UiThread;

    LoggingSession? IComparedPlot.OpenSession => CurrentSession;

    PlotModel? IComparedPlot.Model => PlotModel;

    IReadOnlyList<LoggedSeriesLegendItem> IComparedPlot.Legend => LegendItems;

    SessionDataRepository? IComparedPlot.Repository => _sessionDataRepository;

    int IComparedPlot.Parts => SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL;

    int? IComparedPlot.Buckets => MAIN_PLOT_BUCKET_COUNT;

    int IComparedPlot.DetailParts => MAIN_PLOT_BUCKET_COUNT;

    bool IComparedPlot.IsReadingOpen => IsRefiningData;

    // A zoom into a long recording already reads every sample.
    Func<CancellationToken, SessionDataRepository.SampleEnvelope?>? IComparedPlot.OpenReader(double from, double to, int parts) => null;

    partial void OnIsRefiningDataChanged(bool value) => Comparison.OnReadingOpenChanged();

    (double From, double To)? IComparedPlot.OpenTime =>
        _allSessionPoints.Values.Where(points => points.Count > 0).ToList() is { Count: > 0 } open
            ? (open.Min(points => points[0].X), open.Max(points => points[^1].X))
            : null;

    VisibleRangeStats IComparedPlot.StatsOf(LoggedSeriesLegendItem item, double from, double to) =>
        ComputeVisibleStats(item.ActualSeries, from, to);
}
