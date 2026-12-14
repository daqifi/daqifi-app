using Daqifi.Desktop.Logger;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

public sealed class LoggedPlotGapsTests
{
    [Fact]
    public void Cadence_is_per_device_and_unknown_rates_are_left_alone()
    {
        var points = new List<DataPoint> { new(0, 1), new(1_000, 2) };
        var gaps = LoggedPlotGaps.Find(new()
        {
            [("fast", "AI0")] = points, [("slow", "AI0")] = points,
            [("legacy", "AI0")] = points, [("unknown", "AI0")] = points
        }, new Dictionary<string, int> { ["fast"] = 1000, ["slow"] = 1, ["unknown"] = 0 });

        Assert.True(double.IsNaN(gaps.Apply(("fast", "AI0"), points)[1].X));
        foreach (var serial in new[] { "slow", "legacy", "unknown" })
        {
            Assert.Same(points, gaps.Apply((serial, "AI0"), points));
        }
        Assert.Equal(2, points.Count);
    }

    [Fact]
    public void Unread_rows_between_seeks_are_not_gaps_but_a_fully_read_empty_interval_is()
    {
        const long origin = TimeSpan.TicksPerDay;
        var coverage = new SessionDataRepository.SeekCoverage(100, origin);
        // A minute was sampled at one second intervals. Between each pair of seeks we may
        // have omitted real rows, except from 2 to 3 seconds where the entire span was read.
        for (var s = 0; s < 60; s++)
        {
            if (s == 2) { continue; }
            coverage.Record(100, origin + s * TimeSpan.TicksPerSecond, origin + (s + 1) * TimeSpan.TicksPerSecond);
        }

        var key = ("fast", "AI0");
        var points = Enumerable.Range(0, 61).Select(i => new DataPoint(1_000 * i, i)).ToList();
        var gaps = LoggedPlotGaps.Find(new() { [key] = points }, new Dictionary<string, int> { ["fast"] = 1000 }, coverage);
        var plotted = gaps.Apply(key, points);
        Assert.Equal(62, plotted.Count);
        Assert.True(double.IsNaN(plotted[3].X));
        Assert.Equal(61, points.Count);

        // Both adjacent raw points can disappear in min/max reduction.
        var reduced = gaps.Apply(key, [points[0], points[^1]]);
        Assert.Equal(3, reduced.Count);
        Assert.True(double.IsNaN(reduced[1].X));
        Assert.Equal(2, gaps.Apply(key, [points[3], points[^1]]).Count);
    }
}
