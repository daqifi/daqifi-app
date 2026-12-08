using Daqifi.Desktop.Logger;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins <see cref="LivePointReducer"/>, the per-pixel-column reduction the live plot draws with a
/// long window (issue #961).
/// </summary>
public class LivePointReducerTests
{
    [Fact]
    public void A_million_points_reduce_to_four_a_column_and_keep_every_column_s_peaks()
    {
        // 1,000,000 samples 0.3 ms apart (5 min at 3333 Hz) into 1,000 columns of 300 ms, with a spike
        // up and a spike down at known places in some columns.
        const int count = 1_000_000;
        const double columnMs = 300;
        var points = new List<DataPoint>(count);
        for (var i = 0; i < count; i++)
        {
            var y = Math.Sin(i / 5000.0);
            if (i % 7919 == 0) y = 50 + i % 13;
            if (i % 104_729 == 17) y = -50 - i % 11;
            points.Add(new DataPoint(i * 0.3, y));
        }

        var reducer = new LivePointReducer();
        reducer.Reset(columnMs);
        reducer.AddRange(points);
        var reduced = reducer.Points;

        Assert.InRange(reduced.Count, 1, 4 * 1000);

        // Every kept point is a real sample, in X order.
        var index = 0;
        foreach (var kept in reduced)
        {
            while (index < count && !points[index].Equals(kept)) index++;
            Assert.True(index < count, $"({kept.X}, {kept.Y}) is not a sample, or is out of order");
        }

        // Each column keeps its first, lowest, highest and last sample.
        foreach (var column in points.GroupBy(p => (long)Math.Floor(p.X / columnMs)))
        {
            var inColumn = reduced.Where(p => (long)Math.Floor(p.X / columnMs) == column.Key).ToList();
            Assert.Equal(column.First(), inColumn[0]);
            Assert.Equal(column.Last(), inColumn[^1]);
            Assert.Equal(column.Min(p => p.Y), inColumn.Min(p => p.Y));
            Assert.Equal(column.Max(p => p.Y), inColumn.Max(p => p.Y));
        }
    }

    [Fact]
    public void A_sparse_series_is_kept_exactly()
    {
        var points = Enumerable.Range(0, 500).Select(i => new DataPoint(i * 10.0, i % 3)).ToList();
        var reducer = new LivePointReducer();
        reducer.Reset(25);

        reducer.AddRange(points);

        Assert.Equal(points, reducer.Points);
    }

    [Fact]
    public void The_newest_sample_is_always_the_last_point()
    {
        var reducer = new LivePointReducer();
        reducer.Reset(100);
        for (var i = 0; i < 1000; i++)
        {
            var point = new DataPoint(i, (i * 37) % 11);
            reducer.Add(point);
            Assert.Equal(point, reducer.Points[^1]);
        }
    }

    [Fact]
    public void A_gap_marker_still_breaks_the_line()
    {
        var reducer = new LivePointReducer();
        reducer.Reset(100);
        for (var i = 0; i < 50; i++) reducer.Add(new DataPoint(i, i));
        reducer.Add(DataPoint.Undefined);
        for (var i = 60; i < 90; i++) reducer.Add(new DataPoint(i, -i));

        // The column on each side of the gap is reduced on its own; the marker sits between them.
        var gap = reducer.Points.FindIndex(p => double.IsNaN(p.X));
        Assert.Equal(new DataPoint(49, 49), reducer.Points[gap - 1]);
        Assert.Equal(new DataPoint(60, -60), reducer.Points[gap + 1]);
        Assert.Equal(new DataPoint(89, -89), reducer.Points[^1]);
    }

    [Fact]
    public void Trim_drops_what_the_full_list_dropped_and_the_gap_in_front()
    {
        var reducer = new LivePointReducer();
        reducer.Reset(10);
        for (var i = 0; i < 100; i++) reducer.Add(new DataPoint(i * 5.0, i));
        reducer.Add(DataPoint.Undefined);
        for (var i = 100; i < 200; i++) reducer.Add(new DataPoint(i * 5.0, i));

        reducer.TrimBefore(500);

        Assert.Equal(new DataPoint(500, 100), reducer.Points[0]);
        Assert.DoesNotContain(reducer.Points, p => double.IsNaN(p.X));

        // The open column is still written in place after a trim.
        reducer.Add(new DataPoint(1000, -1));
        Assert.Equal(new DataPoint(1000, -1), reducer.Points[^1]);
        Assert.Equal(new DataPoint(995, 199), reducer.Points[^2]);
    }
}
