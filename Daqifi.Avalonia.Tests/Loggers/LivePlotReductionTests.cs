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
/// no render the plot assumes <see cref="PlotLogger.DEFAULT_PLOT_WIDTH_PX"/> pixels.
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
        Assert.InRange(drawn.Count, 1, 4 * (int)PlotLogger.DEFAULT_PLOT_WIDTH_PX + 4);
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
        Assert.InRange(drawn.Count, 1, 4 * (int)PlotLogger.DEFAULT_PLOT_WIDTH_PX + 4);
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

    private static List<DataPoint> Drawn(PlotLogger plotter) =>
        (List<DataPoint>)plotter.LoggedChannels.Values.First().ItemsSource;

    private static void Feed(PlotLogger plotter, int from, int to, long ticksPerSample, string channel = "AI0", int? spikeAt = null)
    {
        for (var i = from; i < to; i++)
        {
            plotter.Log(Sample(i, ticksPerSample, channel, spikeAt));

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
