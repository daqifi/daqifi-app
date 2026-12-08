using System.Globalization;
using System.Text.RegularExpressions;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins the Live Graph's Sweep mode (issue #499): the time axis holds one window still and the
/// trace is written over the last sweep, behind a gap.
/// </summary>
/// <remarks>
/// On the app-host collection for the same reason as <see cref="LivePlotFollowAndPauseTests"/>:
/// <c>AddChannelSeries</c> reads <c>LoggingManager.Instance</c>. Plots are rendered through OxyPlot's
/// SVG exporter, because a layout pass alone does not choose the tick step or the screen transforms.
/// </remarks>
[Collection(AppHostCollection.Name)]
public class LivePlotSweepModeTests
{
    /// <summary>Samples are 10 ms apart, so 100 samples make one second of X.</summary>
    private const int SamplesPerSecond = 100;

    private const long T0 = 638000000000000000;

    private static readonly LiveGraphDisplay Sweep = LiveGraphDisplay.From(LiveGraphDisplayMode.Sweep);
    private static readonly LiveGraphDisplay Strip = LiveGraphDisplay.From(LiveGraphDisplayMode.Strip);

    public LivePlotSweepModeTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void Sweep_holds_the_axis_on_one_window_until_the_trace_wraps()
    {
        var plotter = SweepPlotter();
        var axis = TimeAxis(plotter);

        Feed(plotter, 0, 23 * SamplesPerSecond);
        Assert.Equal(20_000, axis.Minimum);
        Assert.Equal(30_000, axis.Maximum);
        var labels = Labels(plotter);

        Feed(plotter, 23 * SamplesPerSecond, 29 * SamplesPerSecond);
        Assert.Equal(20_000, axis.Minimum);
        Assert.Equal(labels, Labels(plotter));

        // The wrap moves the axis by one window; the labels read the same.
        Feed(plotter, 29 * SamplesPerSecond, 31 * SamplesPerSecond);
        Assert.Equal(30_000, axis.Minimum);
        Assert.Equal(40_000, axis.Maximum);
        Assert.Equal(labels, Labels(plotter));
    }

    [Fact]
    public void Sweep_labels_count_from_the_left_edge_whatever_the_label_setting()
    {
        foreach (var labels in LiveGraphTimeLabels.All)
        {
            var plotter = SweepPlotter();
            plotter.TimeLabels = labels;
            Feed(plotter, 0, 23 * SamplesPerSecond);

            var drawn = Labels(plotter);
            Assert.Equal(("0:00", 0.0), drawn[0]);
            Assert.Equal(("0:10", 10_000.0), drawn[^1]);
            Assert.Equal(ElapsedTimeAxis.SWEEP_TITLE, TimeAxis(plotter).Title);
        }
    }

    [Fact]
    public void The_echo_draws_the_end_of_the_last_sweep_to_the_right_of_the_gap()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 23 * SamplesPerSecond);
        var svg = SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);

        // The newest sample is 2.99 s into the sweep and the gap is 0.2 s: the echo covers 13.19 s to 20 s.
        var echo = Assert.Single(plotter.PlotModel.Series.OfType<LineSeries>(), s => s.XAxisKey == PlotLogger.SWEEP_ECHO_AXIS_KEY);
        Assert.True(echo.IsVisible);
        Assert.Equal(13_190, echo.XAxis.ActualMinimum, 6);
        Assert.Equal(20_000, echo.XAxis.ActualMaximum, 6);

        // The echo draws what its channel draws: the live points, up to the newest sample.
        AssertEchoDrawsTheLivePoints(plotter);

        // On screen: the live trace ends at the write position, the echo starts past the gap, and the
        // two meet the plot's edges. One sample is 1.1 px here, so allow 3 px.
        var time = TimeAxis(plotter);
        var write = time.Transform(LastX(23 * SamplesPerSecond));
        var resume = time.Transform(23_190);
        var (left, right) = (time.Transform(20_000), time.Transform(30_000));
        var runs = Polylines(svg);
        Assert.Equal(2, runs.Count);
        var (live, old) = runs[0].Min < runs[1].Min ? (runs[0], runs[1]) : (runs[1], runs[0]);
        Assert.InRange(live.Min, left - 3, left + 3);
        Assert.InRange(live.Max, write - 3, write + 3);
        Assert.InRange(old.Min, resume - 3, resume + 3);
        Assert.InRange(old.Max, right - 3, right + 3);

        // The tracker reads an echo point as its place in the sweep, like a live point at that place.
        Assert.Equal(time.GetValue(21_500), echo.XAxis.GetValue(11_500));
    }

    [Fact]
    public void The_first_sweep_has_nothing_to_echo()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 3 * SamplesPerSecond);
        var svg = SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);

        Assert.Single(Polylines(svg));
    }

    [Fact]
    public void Pause_holds_the_sweep_and_its_echo_while_samples_keep_arriving()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 23 * SamplesPerSecond);
        var before = SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);

        plotter.PauseCommand.Execute(null);
        Feed(plotter, 23 * SamplesPerSecond, 36 * SamplesPerSecond);
        var held = SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);

        Assert.Equal(before, held);
        var echo = Echo(plotter);
        Assert.Same(plotter.LoggedChannels.Values.Single().ItemsSource, echo.ItemsSource);
        Assert.NotSame(plotter.LoggedPoints.Values.Single(), echo.ItemsSource);
    }

    [Fact]
    public void A_pan_hides_the_echo_and_follow_live_brings_it_back()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 23 * SamplesPerSecond);
        SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);

        // After a pan the axis no longer shows one sweep, so the end of the last one has no place.
        TimeAxis(plotter).Pan(200);
        Assert.True(plotter.IsPaused);
        Assert.False(Echo(plotter).IsVisible);

        plotter.FollowLiveCommand.Execute(null);
        Assert.True(Echo(plotter).IsVisible);
        AssertEchoDrawsTheLivePoints(plotter);
    }

    [Fact]
    public void A_pan_of_a_paused_plot_hides_the_echo_too()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 23 * SamplesPerSecond);
        SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);

        // Pause alone keeps the end of the last sweep in view.
        plotter.PauseCommand.Execute(null);
        Assert.True(Echo(plotter).IsVisible);

        TimeAxis(plotter).Pan(200);
        Assert.False(Echo(plotter).IsVisible);

        plotter.FollowLiveCommand.Execute(null);
        Assert.True(Echo(plotter).IsVisible);
    }

    [Fact]
    public void A_zoom_into_the_history_reads_time_since_the_stream_started()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 23 * SamplesPerSecond);
        SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);
        plotter.PauseCommand.Execute(null);

        TimeAxis(plotter).Zoom(10_000, 20_000);
        Assert.False(Echo(plotter).IsVisible);

        // The sample at 15 s reads 0:15, not -0:05 (15 s less the 20 s start of the live sweep).
        var labels = Labels(plotter);
        Assert.Contains(("0:15", 5_000.0), labels);
        Assert.Equal(("0:10", 0.0), labels[0]);
        Assert.Equal(ElapsedTimeAxis.TITLE, TimeAxis(plotter).Title);

        // Back at the live edge the axis reads time in the sweep again.
        plotter.FollowLiveCommand.Execute(null);
        Assert.Equal(("0:00", 0.0), Labels(plotter)[0]);
        Assert.Equal(ElapsedTimeAxis.SWEEP_TITLE, TimeAxis(plotter).Title);
    }

    [Fact]
    public void The_mouse_still_reaches_the_time_axis()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 23 * SamplesPerSecond);
        SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);

        var area = plotter.PlotModel.PlotArea;
        plotter.PlotModel.GetAxesFromPoint(new ScreenPoint(area.Right - 20, area.Center.Y), out var x, out _);

        Assert.Same(TimeAxis(plotter), x);
    }

    [Fact]
    public void A_hidden_channel_hides_its_echo()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 23 * SamplesPerSecond);

        plotter.LoggedChannels.Values.Single().IsVisible = false;
        Feed(plotter, 23 * SamplesPerSecond, 24 * SamplesPerSecond);

        Assert.False(Echo(plotter).IsVisible);
    }

    [Fact]
    public void Strip_mode_has_no_echo()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 23 * SamplesPerSecond);
        Feed(plotter, 0, 1, channel: "AI1");
        Assert.Equal(4, plotter.PlotModel.Series.Count);

        plotter.Display = Strip;

        Assert.Equal(2, plotter.PlotModel.Series.Count);
        Assert.All(plotter.PlotModel.Series.OfType<LineSeries>(), s => Assert.Null(s.XAxisKey));
        Assert.Equal(LastX(23 * SamplesPerSecond), TimeAxis(plotter).Maximum);
    }

    [Fact]
    public void Changing_the_mode_returns_to_the_live_edge()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(10) };
        Feed(plotter, 0, 23 * SamplesPerSecond);
        plotter.PauseCommand.Execute(null);

        plotter.Display = Sweep;

        Assert.False(plotter.IsPaused);
        AssertEchoDrawsTheLivePoints(plotter);
    }

    [Fact]
    public void Sweep_with_auto_uses_a_10_s_window_and_keeps_its_points()
    {
        var plotter = new PlotLogger { Display = Sweep };

        // 1 kHz for 25 s: 10,000 points in one window, twice the 5,000 floor that Auto keeps in Strip.
        Feed(plotter, 0, 25_000, ticksPerSample: 10_000L);

        Assert.Equal(20_000, TimeAxis(plotter).Minimum);
        Assert.Equal(30_000, TimeAxis(plotter).Maximum);
        var points = plotter.LoggedPoints.Values.Single();
        Assert.InRange(points[0].X, double.MinValue, 25_000 - 10_000);
    }

    [Fact]
    public void A_clear_drops_the_echoes_with_the_channels()
    {
        var plotter = SweepPlotter();
        Feed(plotter, 0, 23 * SamplesPerSecond);

        plotter.ClearPlot();
        Assert.Empty(plotter.PlotModel.Series);

        Feed(plotter, 0, 1);
        Assert.Equal(2, plotter.PlotModel.Series.Count);
    }

    /// <summary>The echo draws the same list as its channel, and that list reaches the newest sample: it is live, not a held copy.</summary>
    private static void AssertEchoDrawsTheLivePoints(PlotLogger plotter)
    {
        var drawn = plotter.LoggedChannels.Values.Single().ItemsSource;
        Assert.Same(drawn, Echo(plotter).ItemsSource);
        Assert.Equal(plotter.LoggedPoints.Values.Single()[^1].X, ((List<DataPoint>)drawn)[^1].X);
    }

    private static PlotLogger SweepPlotter() =>
        new() { TimeWindow = LiveGraphWindow.FromSeconds(10), Display = Sweep };

    private static Axis TimeAxis(PlotLogger plotter) => plotter.PlotModel.Axes.Single(a => a.Key == "Time");

    private static LineSeries Echo(PlotLogger plotter) =>
        plotter.PlotModel.Series.OfType<LineSeries>().Single(s => s.XAxisKey == PlotLogger.SWEEP_ECHO_AXIS_KEY);

    private static double LastX(int count) => (count - 1) * 10.0;

    /// <summary>Each major label's text and its distance from the axis' left end, after a render.</summary>
    private static List<(string Text, double FromLeftMs)> Labels(PlotLogger plotter)
    {
        SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);
        var time = TimeAxis(plotter);
        time.GetTickValues(out var labelValues, out _, out _);
        return labelValues
            .Where(x => x >= time.ActualMinimum && x <= time.ActualMaximum)
            .Select(x => (time.FormatValue(x), Math.Round(x - time.ActualMinimum, 6)))
            .ToList();
    }

    /// <summary>The leftmost and rightmost screen X of each trace polyline in an SVG export.</summary>
    private static List<(double Min, double Max)> Polylines(string svg) =>
        Regex.Matches(svg, "<polyline points=\"([^\"]+)\"[^>]*stroke:rgb\\(211,47,47\\)")
            .Select(m => m.Groups[1].Value
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => double.Parse(p.Split(',')[0], CultureInfo.InvariantCulture))
                .ToList())
            .Select(xs => (xs.Min(), xs.Max()))
            .ToList();

    private static void Feed(PlotLogger plotter, int from, int to, long ticksPerSample = 100_000L, string channel = "AI0")
    {
        for (var i = from; i < to; i++)
        {
            plotter.Log(new DataSample
            {
                ChannelName = channel,
                DeviceName = "Nyquist",
                DeviceSerialNo = "SN-1",
                Type = ChannelType.Analog,
                Color = "#FFD32F2F",
                Value = i % 7,
                TimestampTicks = T0 + i * ticksPerSample
            });

            // Drain in redraw-sized batches, as the render tick does.
            if (i % 50 == 49 || i == to - 1)
            {
                plotter.DrainPendingSamples();
            }
        }
    }
}
