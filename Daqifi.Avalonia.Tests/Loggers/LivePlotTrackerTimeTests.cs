using System.Globalization;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1211: the board clock is not exact, so a 1 kHz sample can be at 550079999 ticks. The Live
/// Graph tracker showed that as 0:55.0079999. The plot gets the sample interval from the samples, so
/// that the tracker shows the time as the session plots do.
/// </summary>
/// <remarks>On the app-host collection because <c>AddChannelSeries</c> reads <c>LoggingManager.Instance</c>.</remarks>
[Collection(AppHostCollection.Name)]
public class LivePlotTrackerTimeTests
{
    /// <summary>12:00:00.1234567, so that the time of day has all 7 decimals too.</summary>
    private static readonly long T0 = new DateTime(2026, 12, 21, 12, 0, 0).Ticks + 1_234_567;

    public LivePlotTrackerTimeTests() => Daqifi.Desktop.App.InitializeMobile();

    [Theory]
    [InlineData(10_000, "0:55.008")]
    // Ticks that are not exact are still 1 kHz.
    [InlineData(9_998, "0:55.008")]
    [InlineData(100_000, "0:55.008")]
    // One sample in 3 s, which is 0 Hz when rounded.
    [InlineData(30_000_000, "0:55.008")]
    // 20 kHz: 50 us apart needs 5 decimals.
    [InlineData(500, "0:55.008")]
    public void The_tracker_time_has_the_decimals_of_the_sample_rate(long ticksPerSample, string expected)
    {
        var plotter = new PlotLogger();
        FeedUpTo(plotter, 550_079_999, ticksPerSample);

        Assert.Equal(expected, Text(plotter, 55_007.9999));
    }

    [Fact]
    public void At_20_kHz_two_samples_do_not_read_the_same()
    {
        var plotter = new PlotLogger();
        FeedUpTo(plotter, 550_079_999, 500);

        Assert.Equal("0:55.00795", Text(plotter, 55_007.9499));
    }

    /// <summary>A custom rate just above 1 kHz: 1 ms is not enough, and Logged Data gives 4 decimals too.</summary>
    [Fact]
    public void At_1005_Hz_two_samples_do_not_read_the_same()
    {
        static long Ticks(int sample) => (long)Math.Round(sample * 10_000_000.0 / 1005);
        var plotter = new PlotLogger();
        for (var i = 0; i <= 200; i++) { Log(plotter, Ticks(i)); }
        plotter.DrainPendingSamples();

        Assert.Equal("0:00.0995", Text(plotter, Ticks(100) / 10_000.0));
        Assert.Equal("0:00.1005", Text(plotter, Ticks(101) / 10_000.0));
    }

    [Theory]
    [InlineData(TimeLabelMode.Clock, "12:00:55.131")]
    [InlineData(TimeLabelMode.TimeAgo, "0:00.000")]
    public void The_other_time_labels_round_the_same_way(TimeLabelMode mode, string expected)
    {
        var plotter = new PlotLogger { TimeLabels = LiveGraphTimeLabels.From(mode) };
        FeedUpTo(plotter, 550_079_999, 10_000);

        Assert.Equal(expected, Text(plotter, 55_007.9999));
    }

    [Fact]
    public void The_fastest_line_sets_the_decimals()
    {
        var plotter = new PlotLogger();
        FeedUpTo(plotter, 550_079_999, 500, "AI0");
        FeedUpTo(plotter, 550_079_999, 10_000, "AI1");

        Assert.Equal("0:55.00795", Text(plotter, 55_007.9499));
    }

    [Fact]
    public void The_echo_of_the_last_sweep_rounds_as_the_live_trace_does()
    {
        var plotter = new PlotLogger
        {
            TimeWindow = LiveGraphWindow.FromSeconds(10),
            Display = LiveGraphDisplay.From(LiveGraphDisplayMode.Sweep)
        };
        FeedUpTo(plotter, 550_079_999, 10_000);

        // The sweep from 50 s to 60 s is live; 48.0079999 s is in the last one.
        var echo = plotter.PlotModel.Axes.Single(a => a.Key == PlotLogger.SWEEP_ECHO_AXIS_KEY);
        Assert.Equal("0:08.008", echo.GetValue(48_007.9999));
    }

    /// <summary>One sample tells nothing about the rate, and a new stream can have another rate.</summary>
    [Fact]
    public void A_cleared_plot_does_not_keep_the_rate_of_the_last_stream()
    {
        var plotter = new PlotLogger();
        FeedUpTo(plotter, 550_079_999, 10_000);

        plotter.ClearPlot();
        Log(plotter, 0);
        plotter.DrainPendingSamples();

        Assert.Equal("0:55.0079999", Text(plotter, 55_007.9999));
    }

    /// <summary>A held view shows the samples from before the pause, so it keeps their interval.</summary>
    [Fact]
    public void A_held_view_keeps_its_decimals()
    {
        var plotter = new PlotLogger();
        FeedUpTo(plotter, 550_079_999, 500);
        plotter.PauseCommand.Execute(null);
        FeedUpTo(plotter, 700_000_000, 10_000);

        Assert.Equal("0:55.00795", Text(plotter, 55_007.9499));

        plotter.FollowLiveCommand.Execute(null);
        FeedUpTo(plotter, 710_000_000, 10_000);
        Assert.Equal("0:55.008", Text(plotter, 55_007.9499));
    }

    private static string Text(PlotLogger plotter, double x)
    {
        var axis = plotter.PlotModel.Axes.Single(a => a.Key == "Time");
        plotter.PlotModel.Culture = CultureInfo.InvariantCulture;
        return (string)axis.GetValue(x);
    }

    /// <summary>The first sample of the stream, a gap, then 200 samples that end at <paramref name="lastTicks"/>.</summary>
    private static void FeedUpTo(PlotLogger plotter, long lastTicks, long ticksPerSample, string channel = "AI0")
    {
        if (plotter.FirstTime is null) { Log(plotter, 0, channel); }

        for (var i = 199; i >= 0; i--)
        {
            Log(plotter, lastTicks - i * ticksPerSample, channel, followsGap: i == 199);
        }

        plotter.DrainPendingSamples();
    }

    private static void Log(PlotLogger plotter, long ticks, string channel = "AI0", bool followsGap = false) =>
        plotter.Log(new DataSample
        {
            ChannelName = channel,
            DeviceName = "Nyquist",
            DeviceSerialNo = "SN-1",
            Type = ChannelType.Analog,
            Color = "#FFD32F2F",
            Value = 1.25,
            FollowsGap = followsGap,
            TimestampTicks = T0 + ticks
        });
}
