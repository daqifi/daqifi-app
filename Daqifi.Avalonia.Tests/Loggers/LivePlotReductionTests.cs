using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Series;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins what the live plot draws with a fixed window (issue #961): a reduced copy of each series, at
/// most four points per pixel column, while every sample stays in <see cref="PlotLogger.LoggedPoints"/>
/// for Pause, pan and zoom.
/// </summary>
/// <remarks>
/// On the app-host collection for the same reason as <see cref="LivePlotFollowAndPauseTests"/>. With
/// no render the plot assumes <see cref="LivePointBuffers.DEFAULT_PLOT_WIDTH_PX"/> pixels.
/// </remarks>
[Collection(AppHostCollection.Name)]
public class LivePlotReductionTests
{
    private const long T0 = 638000000000000000;

    /// <summary>1 kHz: 10,000 ticks of 100 ns between samples.</summary>
    private const long Ticks1kHz = 10_000L;

    public LivePlotReductionTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void A_full_five_minute_window_draws_four_points_a_pixel_and_keeps_every_sample()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300) };

        // 1 kHz for 300 s: 300,000 samples, with one spike up and one down.
        Feed(plotter, 0, 300_000, Ticks1kHz, spikeAt: 123_456);

        var all = plotter.LoggedPoints.Values.Single();
        var drawn = Drawn(plotter);
        Assert.Equal(300_000, all.Count);
        Assert.InRange(drawn.Count, 1, 4 * (int)LivePointBuffers.DEFAULT_PLOT_WIDTH_PX + 4);
        Assert.Equal(all[^1], drawn[^1]);
        Assert.Equal(all.Max(p => p.Y), drawn.Max(p => p.Y));
        Assert.Equal(all.Min(p => p.Y), drawn.Min(p => p.Y));
    }

    [Fact]
    public void Pause_draws_every_sample_and_follow_live_draws_the_reduced_copy_again()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300) };
        Feed(plotter, 0, 60_000, Ticks1kHz);
        var reducedCount = Drawn(plotter).Count;

        // A held view can be zoomed in to single samples, so it draws a copy of the full list.
        plotter.PauseCommand.Execute(null);
        Assert.Equal(plotter.LoggedPoints.Values.Single().Count, Drawn(plotter).Count);

        plotter.FollowLiveCommand.Execute(null);
        Assert.Equal(reducedCount, Drawn(plotter).Count);
        Feed(plotter, 60_000, 60_001, Ticks1kHz);
        Assert.Equal(plotter.LoggedPoints.Values.Single()[^1], Drawn(plotter)[^1]);
    }

    [Fact]
    public void Auto_draws_the_full_list()
    {
        var plotter = new PlotLogger();
        Feed(plotter, 0, 20_000, Ticks1kHz);

        Assert.Same(plotter.LoggedPoints.Values.Single(), plotter.LoggedChannels.Values.Single().ItemsSource);
    }

    [Fact]
    public void A_new_window_reduces_again_at_the_new_width()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300) };
        Feed(plotter, 0, 120_000, Ticks1kHz);

        // 10 s over 1,000 px: 10 ms columns, so 1 kHz is 10 samples a column, reduced to four.
        plotter.TimeWindow = LiveGraphWindow.FromSeconds(10);
        Feed(plotter, 120_000, 121_000, Ticks1kHz);

        var all = plotter.LoggedPoints.Values.Single();
        var columns = all.Select(p => Math.Floor(p.X / 10)).Distinct().Count();
        var drawn = Drawn(plotter);
        Assert.InRange(drawn.Count, 1, 4 * columns);
        // A sine is rising or falling in a column, so first is its low and last its high: two points or more.
        Assert.InRange(drawn.Count, 2 * columns - 2, int.MaxValue);
        Assert.InRange(drawn[0].X, all[0].X, all[0].X + 10);
        Assert.Equal(all[^1], drawn[^1]);
    }

    [Fact]
    public void The_reduced_copy_drops_what_the_history_drops()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(10) };
        Feed(plotter, 0, 60_000, Ticks1kHz);

        // The history drops samples one at a time, so the oldest column can lose its first point and
        // start at the next one it keeps: never earlier than the history, and inside its first column.
        var all = plotter.LoggedPoints.Values.Single();
        var drawn = Drawn(plotter);
        Assert.InRange(drawn[0].X, all[0].X, all[0].X + 10);
        Assert.True(drawn.Count < all.Count);
    }

    [Fact]
    public void A_series_that_starts_later_is_reduced_too()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300) };
        Feed(plotter, 0, 50_000, Ticks1kHz);
        Feed(plotter, 50_000, 100_000, Ticks1kHz, channel: "AI1");

        var ai1 = plotter.LoggedChannels[("SN-1", "AI1")];
        var drawn = (List<DataPoint>)ai1.ItemsSource;
        Assert.InRange(drawn.Count, 1, 4 * (int)LivePointBuffers.DEFAULT_PLOT_WIDTH_PX + 4);
        Assert.Equal(plotter.LoggedPoints[("SN-1", "AI1")][^1], drawn[^1]);
    }

    [Fact]
    public void A_clear_starts_the_reduced_copies_again()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300) };
        Feed(plotter, 0, 50_000, Ticks1kHz);

        plotter.ClearPlot();
        Feed(plotter, 0, 3, Ticks1kHz);

        Assert.Equal(plotter.LoggedPoints.Values.Single(), Drawn(plotter));
    }

    [Fact]
    public void A_lost_frame_breaks_the_drawn_line()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300) };
        Feed(plotter, 0, 1_000, Ticks1kHz);

        plotter.Log(Sample(2_000, Ticks1kHz, "AI0", followsGap: true));
        plotter.DrainPendingSamples();

        Assert.Single(Drawn(plotter), point => double.IsNaN(point.X));
    }

    [Fact]
    public void Samples_dropped_between_drains_break_the_drawn_line()
    {
        var plotter = new PlotLogger(maxPendingSamples: 10) { TimeWindow = LiveGraphWindow.FromSeconds(300) };
        Feed(plotter, 0, 1, Ticks1kHz);

        // 15 more with room for 10: five are dropped before the plot sees them.
        for (var i = 1; i <= 15; i++)
        {
            plotter.Log(Sample(i, Ticks1kHz, "AI0"));
        }

        plotter.DrainPendingSamples();
        Assert.Single(Drawn(plotter), point => double.IsNaN(point.X));
    }

    /// <summary>
    /// Review of PR #963: 1 kHz in a 10 s window, 0 V with 1 V at every tenth sample, and 0.015 V at
    /// 3.004 s. A column holds about ten samples, so the 0.015 V sample is not its first, lowest,
    /// highest or last, and it is not drawn. The tracker at its position must still show it.
    /// </summary>
    [Fact]
    public void The_tracker_reads_a_sample_that_is_not_drawn()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(10) };
        static double Value(int i) => i == 3_004 ? 0.015 : i % 10 == 0 ? 1 : 0;
        Feed(plotter, 0, 6_000, Ticks1kHz, value: Value);
        SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);

        var series = plotter.LoggedChannels.Values.Single();
        var sample = plotter.LoggedPoints.Values.Single().Single(p => p.X == 3_004);
        Assert.DoesNotContain(sample, Drawn(plotter));

        var hit = series.GetNearestPoint(series.Transform(sample), interpolate: false);
        Assert.NotNull(hit);
        Assert.Equal(sample, hit.DataPoint);
        Assert.Equal(sample, hit.Item);
        Assert.Contains("0.015", hit.Text);
    }

    [Fact]
    public void A_held_view_and_the_sweep_echo_read_the_tracker_from_every_sample()
    {
        var plotter = new PlotLogger
        {
            TimeWindow = LiveGraphWindow.FromSeconds(10),
            Display = LiveGraphDisplay.From(LiveGraphDisplayMode.Sweep)
        };
        Feed(plotter, 0, 15_000, Ticks1kHz);
        var all = plotter.LoggedPoints.Values.Single();
        var live = (LiveLineSeries)plotter.LoggedChannels.Values.Single();
        var echo = Assert.Single(plotter.PlotModel.Series.OfType<LiveLineSeries>(), s => s.XAxisKey == PlotLogger.SWEEP_ECHO_AXIS_KEY);
        Assert.Same(all, live.TrackerPoints);
        Assert.Same(all, echo.TrackerPoints);

        // A held view draws a copy of every sample, so the tracker reads what it draws.
        plotter.PauseCommand.Execute(null);
        Assert.Null(live.TrackerPoints);
        Assert.Null(echo.TrackerPoints);

        plotter.FollowLiveCommand.Execute(null);
        Assert.Same(all, live.TrackerPoints);
    }

    [Fact]
    public void A_resized_plot_reduces_again_only_when_the_new_width_holds()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300) };
        SvgExporter.ExportToString(plotter.PlotModel, 800, 500, isDocument: false);
        Feed(plotter, 0, 120_000, Ticks1kHz);
        var narrow = Drawn(plotter).Count;

        // While a drag of the window edge goes on, the copies keep the old column width.
        var next = 120_000;
        for (var sync = 1; sync < LivePointBuffers.WIDTH_SETTLE_SYNCS; sync++)
        {
            SvgExporter.ExportToString(plotter.PlotModel, 1600, 500, isDocument: false);
            Feed(plotter, next, next + 1, Ticks1kHz);
            next++;
        }

        Assert.InRange(Drawn(plotter).Count, narrow - 8, narrow + 8);

        // The width held for WIDTH_SETTLE_SYNCS syncs: the copies are built again, about twice as fine.
        Feed(plotter, next, next + 1, Ticks1kHz);
        Assert.InRange(Drawn(plotter).Count, (int)(1.8 * narrow), (int)(2.4 * narrow));
    }

    private static List<DataPoint> Drawn(PlotLogger plotter) =>
        (List<DataPoint>)plotter.LoggedChannels.Values.First().ItemsSource;

    private static void Feed(PlotLogger plotter, int from, int to, long ticksPerSample, string channel = "AI0", int? spikeAt = null, Func<int, double>? value = null)
    {
        for (var i = from; i < to; i++)
        {
            var sample = Sample(i, ticksPerSample, channel, spikeAt);
            if (value is not null)
            {
                sample.Value = value(i);
            }

            plotter.Log(sample);

            if (i % 500 == 499 || i == to - 1)
            {
                plotter.DrainPendingSamples();
            }
        }
    }

    private static DataSample Sample(int i, long ticksPerSample, string channel, int? spikeAt = null, bool followsGap = false) => new()
    {
        ChannelName = channel,
        DeviceName = "Nyquist",
        DeviceSerialNo = "SN-1",
        Type = ChannelType.Analog,
        Color = "#FFD32F2F",
        Value = i == spikeAt ? 100 : i == spikeAt + 1 ? -100 : Math.Sin(i / 300.0),
        TimestampTicks = T0 + i * ticksPerSample,
        FollowsGap = followsGap
    };
}
