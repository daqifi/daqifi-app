using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins the live plot's redraw cadence and per-pixel decimation.
/// </summary>
/// <remarks>
/// Upstream WPF redrew the live plot once a second, which made the trace step visibly. The
/// cadence tests fail if that one-second throttle comes back. The decimation test fails if a live
/// series is built without OxyPlot's min/max decimator, which is what keeps a faster redraw
/// affordable at high sample rates.
/// </remarks>
public class LivePlotCadenceTests
{
    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(16, 0, false)]   // the first 16 ms timer tick
    [InlineData(17, 0, false)]   // the first tick, late by timer jitter
    [InlineData(32, 0, true)]    // the second tick: about 30 fps (issue #944)
    [InlineData(34, 0, true)]    // the second tick, late by timer jitter: still this tick, not the third
    [InlineData(100, 0, true)]   // false under the old 1 s throttle
    [InlineData(1048, 1000, true)]
    public void Redraw_is_due_on_every_second_timer_tick(long now, long last, bool expected) =>
        Assert.Equal(expected, PlotLogger.IsRedrawDue(now, last));

    [Fact]
    public void Redraw_runs_at_least_ten_times_a_second() =>
        Assert.True(PlotLogger.REDRAW_INTERVAL_MS <= 100,
            $"REDRAW_INTERVAL_MS is {PlotLogger.REDRAW_INTERVAL_MS} ms; the live plot should redraw at least 10 times a second.");

    /// <summary>
    /// The redraw budget (issue #595): the next redraw starts 3C ms after a redraw that costs the UI thread
    /// C ms, between the 24 ms floor and the 250 ms ceiling, and above 125 ms of cost, 2C (#1434). With 16 channels a redraw
    /// costs tens of milliseconds, and a fixed frame rate then kept the UI thread busy most of the time.
    /// </summary>
    [Theory]
    [InlineData(0, 24)]       // nothing measured yet: the normal cadence
    [InlineData(8, 24)]       // a cheap redraw: still the normal cadence
    [InlineData(10, 30)]      // past 8 ms the budget, not the floor, sets the pace
    [InlineData(20, 60)]
    [InlineData(50, 150)]
    [InlineData(83.4, 250)]   // just past the ceiling: held to it
    [InlineData(125, 250)]
    [InlineData(250, 500)]    // 250 ms from start to start left no time for a click (#1434)
    [InlineData(400, 800)]
    [InlineData(1000, 2000)]
    [InlineData(5000, 6000)]  // one long stall holds the plot for one more second, not for five
    public void An_expensive_redraw_spaces_the_next_one(double costMs, long expectedIntervalMs) =>
        Assert.Equal(expectedIntervalMs, PlotLogger.RedrawIntervalMs(costMs));

    /// <summary>
    /// The UI thread is free for as long as the redraw took, up to 1 s, so a click waits for one redraw at
    /// most and not for each one after it (#1434). The phone uses the same rule with its own factor.
    /// </summary>
    [Fact]
    public void After_each_redraw_the_UI_thread_is_free_for_as_long_as_the_redraw_took()
    {
        foreach (var factor in new[] { PlotLogger.REDRAW_COST_FACTOR, MobileShellView.RedrawCostFactor })
        {
            for (var cost = 0; cost <= 5000; cost++)
            {
                Assert.True(PlotLogger.SpacedIntervalMs(cost, factor) - cost >= Math.Min(cost, 1000), $"cost {cost} ms, factor {factor}");
            }
        }
    }

    /// <summary>
    /// The cost is read from how late the next 16 ms timer tick came. The tick's own work is already
    /// inside that gap, because Avalonia restarts the timer only after the handler returns, so it is
    /// counted once, as a floor. OxyPlot lays out and builds its canvas shapes after the tick returns.
    /// </summary>
    [Theory]
    [InlineData(16, 0.5, 0.5)]    // the next tick came on time: only the tick's own work
    [InlineData(10, 0.5, 0.5)]    // early (timer jitter) never reads as less than the tick's work
    [InlineData(41, 25.0, 25.0)]  // a 25 ms handler, then the 16 ms wait: 25 ms of work, not 50
    [InlineData(66, 1.0, 50.0)]   // a 1 ms tick, then 49 ms of layout and drawing before the next
    public void The_redraw_cost_is_how_late_the_next_tick_came(long gapMs, double tickWorkMs, double expected) =>
        Assert.Equal(expected, PlotLogger.RedrawCostMs(gapMs, tickWorkMs), 3);

    [Fact]
    public void A_redraw_that_cost_50_ms_is_not_due_again_for_150_ms()
    {
        Assert.False(PlotLogger.IsRedrawDue(149, 0, 50));
        Assert.True(PlotLogger.IsRedrawDue(150, 0, 50));
    }

    [Theory]
    [InlineData(1000, 0, false)]
    [InlineData(1001, 0, true)]
    [InlineData(500, 0, false)]
    public void Stats_stay_on_a_one_second_cadence(long now, long last, bool expected) =>
        Assert.Equal(expected, PlotLogger.IsStatsDue(now, last));
}

/// <summary>
/// On the app-host collection for the same reason as <c>ChannelColorLivePlotTests</c>:
/// <c>AddChannelSeries</c> reads <c>LoggingManager.Instance</c>, whose constructor needs
/// <c>App.InitializeMobile()</c>.
/// </summary>
[Collection(AppHostCollection.Name)]
public class LivePlotDecimationTests
{
    public LivePlotDecimationTests() => Daqifi.Desktop.App.InitializeMobile();

    /// <summary>
    /// A redraw that took 5 s holds the next one for 1 s more, once. When the plot is idle after it, new
    /// data shows in the normal time: the pause does not start again with each idle tick (#1434).
    /// </summary>
    [Fact]
    public void New_data_after_a_long_redraw_and_an_idle_tick_shows_at_once()
    {
        var plotter = PlotAfterALongRedraw();
        plotter.RenderTick(6999);
        Assert.Equal(1, Points(plotter)); // the pause: 5 s from the redraw at 1000 to its end, and 1 s
        plotter.RenderTick(7001);
        Assert.Equal(2, Points(plotter));

        var idle = PlotAfterALongRedraw(newData: false);
        idle.RenderTick(7001); // idle, and due
        idle.Log(Sample("AI0", 2));
        idle.RenderTick(7001 + PlotLogger.REDRAW_INTERVAL_MS);
        Assert.Equal(2, Points(idle));
    }

    /// <summary>A stream that starts after a long redraw of the old one shows its first sample at once.</summary>
    [Fact]
    public void A_new_stream_does_not_wait_for_the_last_redraw_of_the_old_one()
    {
        var plotter = PlotAfterALongRedraw();
        plotter.ClearPlot();
        plotter.Log(Sample("AI0", 3));
        plotter.RenderTick(6017);
        Assert.Equal(1, Points(plotter));

        // Also when the stream starts before the next tick has measured that redraw.
        plotter.ClearPlot();
        plotter.Log(Sample("AI0", 4));
        plotter.RenderTick(60_000);
        Assert.Equal(1, Points(plotter));
    }

    /// <summary>A redraw at 1000 ms, and the next tick 5 s late. Then one more sample waits, or none.</summary>
    private static PlotLogger PlotAfterALongRedraw(bool newData = true)
    {
        var plotter = new PlotLogger();
        plotter.Log(Sample("AI0"));
        plotter.RenderTick(1000);
        Assert.Equal(1, Points(plotter));
        if (newData) { plotter.Log(Sample("AI0", 1)); }
        plotter.RenderTick(1000 + 5000 + PlotLogger.RENDER_TIMER_INTERVAL_MS);
        return plotter;
    }

    private static int Points(PlotLogger plotter) => plotter.LoggedPoints.Values.Sum(points => points.Count);

    [Fact]
    public void Each_live_series_decimates_to_min_max_per_pixel()
    {
        var plotter = new PlotLogger();

        plotter.Log(Sample("AI0"));
        plotter.DrainPendingSamples();
        plotter.Log(Sample("AI1"));
        plotter.DrainPendingSamples();

        Assert.Equal(2, plotter.LoggedChannels.Count);
        Assert.All(plotter.LoggedChannels.Values,
            series => Assert.Equal(OxyPlot.Decimator.Decimate, series.Decimator));
    }

    [Fact]
    public void Decimation_does_not_drop_buffered_points()
    {
        // Decimation happens at draw time in screen space. The buffer, the tracker and the
        // plot-stats summary must still see every sample.
        var plotter = new PlotLogger();
        for (var i = 0; i < 100; i++)
        {
            plotter.Log(Sample("AI0", tickOffset: i * 10_000));
            plotter.DrainPendingSamples();
        }

        Assert.Equal(100, plotter.LoggedPoints.Values.Single().Count);
    }

    private static DataSample Sample(string channel, long tickOffset = 0) => new()
    {
        ChannelName = channel,
        DeviceName = "Nyquist",
        DeviceSerialNo = "SN-1",
        Type = ChannelType.Analog,
        Color = "#FFD32F2F",
        Value = 1.25,
        TimestampTicks = 638000000000000000 + tickOffset
    };
}
