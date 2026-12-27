using Daqifi.Desktop.Logger;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The point lists of the live plot on their own, with no plot and no app. What the plot does with
/// them is in <see cref="LivePlotReductionTests"/> and <see cref="LivePlotFollowAndPauseTests"/>.
/// </summary>
public class LivePointBuffersTests
{
    private static readonly (string, string) Ai0 = ("SN-1", "AI0");
    private static readonly (string, string) Ai1 = ("SN-1", "AI1");

    private readonly LivePointBuffers _buffers = new();

    [Fact]
    public void With_no_span_the_full_list_is_drawn_and_stays_short()
    {
        _buffers.AddChannel(Ai0);
        Add(Ai0, 0, 20_000);

        Assert.False(_buffers.IsReduced);
        Assert.Same(_buffers.Points[Ai0], _buffers.Drawn(Ai0));
        Assert.InRange(_buffers.Drawn(Ai0).Count, 5_000, 5_249);
        Assert.Equal(19_999, _buffers.LatestX);
    }

    [Fact]
    public void With_a_span_every_sample_in_it_is_kept_and_a_reduced_copy_is_drawn()
    {
        _buffers.Sync(spanMs: 10_000, plotWidthPx: 500);
        _buffers.AddChannel(Ai0);
        Add(Ai0, 0, 30_000);

        Assert.True(_buffers.IsReduced);
        Assert.InRange(_buffers.Points[Ai0][0].X, 0, 20_000);
        Assert.InRange(_buffers.Points[Ai0].Count, 10_000, 11_000);
        _buffers.Sync(spanMs: 10_000, plotWidthPx: 500);
        Assert.InRange(_buffers.Drawn(Ai0).Count, 500, 4 * 551);
        Assert.Equal(_buffers.Points[Ai0][0].X, _buffers.Drawn(Ai0)[0].X, 20.0);
    }

    [Fact]
    public void A_new_channel_cuts_a_quiet_one_to_its_share_and_keeps_the_newest_points()
    {
        _buffers.MaxPoints = 20_000;
        _buffers.Sync(spanMs: 300_000, plotWidthPx: 0);
        _buffers.AddChannel(Ai0);
        Add(Ai0, 0, 18_000);

        _buffers.AddChannel(Ai1);

        Assert.Equal(10_000, _buffers.Points[Ai0].Count);
        Assert.Equal(17_999, _buffers.Points[Ai0][^1].X);
    }

    [Fact]
    public void A_gap_breaks_the_list_and_the_reduced_copy_in_front_of_the_sample()
    {
        _buffers.Sync(spanMs: 10_000, plotWidthPx: 1_000);
        _buffers.AddChannel(Ai0);
        Add(Ai0, 0, 3);

        _buffers.Add(Ai0, new DataPoint(50, 1), followsGap: true);
        _buffers.BreakLines();

        foreach (var points in new[] { _buffers.Points[Ai0], _buffers.Drawn(Ai0) })
        {
            Assert.Equal([0, 1, 2, double.NaN, 50, double.NaN], points.Select(p => p.X));
        }
        Assert.Equal(50, _buffers.LatestX);
    }

    [Fact]
    public void The_sample_interval_is_that_of_the_fastest_channel()
    {
        Assert.Null(_buffers.SampleIntervalMs());
        _buffers.AddChannel(Ai0);
        _buffers.AddChannel(Ai1);
        _buffers.Add(Ai0, new DataPoint(0, 0), followsGap: false);
        Assert.Null(_buffers.SampleIntervalMs());

        // The ticks of a 1 kHz board are not exact.
        for (var i = 1; i < 50; i++)
        {
            _buffers.Add(Ai0, new DataPoint(i * 0.9999, 0), followsGap: false);
            _buffers.Add(Ai1, new DataPoint(i * 10, 0), followsGap: false);
        }

        Assert.Equal(1, _buffers.SampleIntervalMs());
    }

    [Fact]
    public void Clear_forgets_the_channels_and_the_live_edge_but_keeps_the_span()
    {
        _buffers.Sync(spanMs: 10_000, plotWidthPx: 1_000);
        _buffers.AddChannel(Ai0);
        Add(Ai0, 0, 10);

        _buffers.Clear();

        Assert.Empty(_buffers.Points);
        Assert.Equal(double.NaN, _buffers.LatestX);
        Assert.True(_buffers.IsReduced);
        _buffers.AddChannel(Ai0);
        Assert.Empty(_buffers.Drawn(Ai0));
    }

    /// <summary>Samples 1 ms apart, so X is the index.</summary>
    private void Add((string, string) key, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            _buffers.Add(key, new DataPoint(i, i % 7), followsGap: false);
        }
    }
}
