using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Axes;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins the Live Graph's time axis while it follows the live edge, while it is paused, and with a
/// fixed time window (issue #499).
/// </summary>
/// <remarks>
/// <para>Before #499 the axis always fitted every buffered point, so the view slid on every redraw
/// and an event could not be held still to inspect it while streaming.</para>
/// <para>On the app-host collection for the same reason as <c>LivePlotWindowTests</c>:
/// <c>AddChannelSeries</c> reads <c>LoggingManager.Instance</c>. OxyPlot's layout pass is run with
/// <see cref="IPlotModel.Update"/>, which is what sets the axis' actual range without a view.</para>
/// </remarks>
[Collection(AppHostCollection.Name)]
public class LivePlotFollowAndPauseTests
{
    /// <summary>Samples are 10 ms apart, so 100 samples make one second of X.</summary>
    private const int SamplesPerSecond = 100;

    /// <summary>The first sample's timestamp in .NET ticks: 22:13:20 local time.</summary>
    private const long T0 = 638000000000000000;

    public LivePlotFollowAndPauseTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void Auto_follows_by_fitting_every_buffered_point()
    {
        var plotter = new PlotLogger();
        Feed(plotter, 0, 3 * SamplesPerSecond);

        var axis = TimeAxis(plotter);
        Assert.True(double.IsNaN(axis.Minimum));
        Assert.True(double.IsNaN(axis.Maximum));

        Layout(plotter);
        Assert.InRange(axis.ActualMinimum, double.MinValue, 0);
        Assert.InRange(axis.ActualMaximum, LastX(3 * SamplesPerSecond), double.MaxValue);
    }

    [Fact]
    public void A_fixed_window_keeps_the_newest_sample_at_the_right_edge()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(5) };
        var axis = TimeAxis(plotter);

        // Less than one window so far: the window starts at zero and the trace grows from the left.
        Feed(plotter, 0, 2 * SamplesPerSecond);
        Assert.Equal(0, axis.Minimum);
        Assert.Equal(5000, axis.Maximum);

        // Past one window: the window ends at the newest sample and moves with it.
        Feed(plotter, 2 * SamplesPerSecond, 10 * SamplesPerSecond);
        var newest = LastX(10 * SamplesPerSecond);
        Assert.Equal(newest - 5000, axis.Minimum);
        Assert.Equal(newest, axis.Maximum);

        Layout(plotter);
        Assert.Equal(newest - 5000, axis.ActualMinimum);
        Assert.Equal(newest, axis.ActualMaximum);
    }

    [Fact]
    public void Choosing_auto_again_returns_to_fitting_the_data()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(10) };
        Feed(plotter, 0, 3 * SamplesPerSecond);

        plotter.TimeWindow = LiveGraphWindow.Auto;

        Assert.True(double.IsNaN(TimeAxis(plotter).Minimum));
        Assert.True(double.IsNaN(TimeAxis(plotter).Maximum));
    }

    [Fact]
    public void Pause_holds_the_visible_range_and_the_drawn_points_while_samples_keep_arriving()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(5) };
        Feed(plotter, 0, 10 * SamplesPerSecond);
        Layout(plotter);
        var axis = TimeAxis(plotter);
        var (heldMin, heldMax) = (axis.ActualMinimum, axis.ActualMaximum);
        var drawn = DrawnPoints(plotter);
        var drawnCount = drawn.Count;

        plotter.PauseCommand.Execute(null);
        Feed(plotter, 10 * SamplesPerSecond, 20 * SamplesPerSecond);
        Layout(plotter);

        Assert.True(plotter.IsPaused);
        Assert.Equal(heldMin, axis.ActualMinimum);
        Assert.Equal(heldMax, axis.ActualMaximum);
        Assert.Equal(drawnCount, DrawnPoints(plotter).Count);
        Assert.Equal(LastX(10 * SamplesPerSecond), DrawnPoints(plotter)[^1].X);

        // Nothing is dropped: the live buffer kept taking samples behind the held view.
        Assert.Equal(LastX(20 * SamplesPerSecond), plotter.LoggedPoints.Values.Single()[^1].X);
    }

    /// <summary>Each marker costs time on every redraw: with 1,000 old ones the plot redrew 3 times a second instead of 12.</summary>
    [Fact]
    public void A_marker_goes_when_no_sample_of_its_time_is_left()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(5) };
        Feed(plotter, 0, 10);
        plotter.AddMark(new SessionMark(Ticks(5), "old"));
        Feed(plotter, 10, 60 * SamplesPerSecond);
        plotter.AddMark(new SessionMark(Ticks(60 * SamplesPerSecond), "new"));

        Assert.True(plotter.LoggedPoints.Values.Single()[0].X > 50, "The first samples should be gone.");
        Assert.Equal(["new"], Marks(plotter));
    }

    [Fact]
    public void A_marker_stays_while_its_samples_are_there_and_while_the_plot_is_paused()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(5) };
        Feed(plotter, 0, 10);
        plotter.AddMark(new SessionMark(Ticks(5), "first"));
        Feed(plotter, 10, 10 * SamplesPerSecond);
        plotter.AddMark(new SessionMark(Ticks(10 * SamplesPerSecond), "second"));
        Assert.Equal(["first", "second"], Marks(plotter));

        // The held view still shows the samples of the first marker.
        plotter.PauseCommand.Execute(null);
        Feed(plotter, 10 * SamplesPerSecond, 70 * SamplesPerSecond);
        plotter.AddMark(new SessionMark(Ticks(70 * SamplesPerSecond), "third"));
        Assert.Equal(["first", "second", "third"], Marks(plotter));
    }

    [Fact]
    public void A_long_pause_keeps_the_live_buffer_inside_its_cap()
    {
        var plotter = new PlotLogger();
        Feed(plotter, 0, 6000);
        plotter.PauseCommand.Execute(null);
        var held = DrawnPoints(plotter).Count;

        Feed(plotter, 6000, 30000);

        // The live buffer trims as usual (5,000 to 5,249 points), and the held copy never grows.
        Assert.InRange(plotter.LoggedPoints.Values.Single().Count, 5000, 5249);
        Assert.Equal(held, DrawnPoints(plotter).Count);
    }

    [Fact]
    public void Zooming_the_time_axis_while_live_pauses()
    {
        var plotter = new PlotLogger();
        Feed(plotter, 0, 10 * SamplesPerSecond);
        Layout(plotter);

        plotter.ZoomInXCommand.Execute(null);

        Assert.True(plotter.IsPaused);
    }

    [Fact]
    public void Panning_the_time_axis_while_live_pauses()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(5) };
        Feed(plotter, 0, 10 * SamplesPerSecond);
        Layout(plotter);

        // What OxyPlot's pan manipulator calls on a mouse or touch drag.
        TimeAxis(plotter).Pan(25);

        Assert.True(plotter.IsPaused);
    }

    [Fact]
    public void Zooming_the_analog_axis_does_not_pause()
    {
        var plotter = new PlotLogger();
        Feed(plotter, 0, 10 * SamplesPerSecond);
        Layout(plotter);

        plotter.ZoomInYCommand.Execute(null);

        Assert.False(plotter.IsPaused);
    }

    [Fact]
    public void Follow_live_snaps_back_to_the_live_edge_and_the_live_points()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(5) };
        Feed(plotter, 0, 10 * SamplesPerSecond);
        Layout(plotter);
        plotter.ZoomInXCommand.Execute(null);
        Feed(plotter, 10 * SamplesPerSecond, 20 * SamplesPerSecond);

        plotter.FollowLiveCommand.Execute(null);
        Layout(plotter);

        var axis = TimeAxis(plotter);
        var newest = LastX(20 * SamplesPerSecond);
        Assert.False(plotter.IsPaused);
        Assert.Equal(newest - 5000, axis.ActualMinimum);
        Assert.Equal(newest, axis.ActualMaximum);

        // The series draws the live points again, not the held copy: the next sample shows.
        Feed(plotter, 20 * SamplesPerSecond, 20 * SamplesPerSecond + 1);
        Assert.Equal(LastX(20 * SamplesPerSecond + 1), DrawnPoints(plotter)[^1].X);
    }

    [Fact]
    public void Reset_zoom_also_follows_live()
    {
        var plotter = new PlotLogger();
        Feed(plotter, 0, 10 * SamplesPerSecond);
        plotter.PauseCommand.Execute(null);

        plotter.ResetZoomLiveGraphCommand.Execute(null);

        Assert.False(plotter.IsPaused);
    }

    [Fact]
    public void A_cleared_plot_starts_the_next_acquisition_at_the_live_edge()
    {
        var plotter = new PlotLogger();
        Feed(plotter, 0, 10 * SamplesPerSecond);
        Layout(plotter);
        plotter.ZoomInXCommand.Execute(null);

        plotter.ClearPlot();
        Feed(plotter, 0, SamplesPerSecond);
        Layout(plotter);

        // The zoom held about 1 s to 9 s; the new acquisition's first second is fitted instead.
        Assert.False(plotter.IsPaused);
        Assert.InRange(TimeAxis(plotter).ActualMinimum, double.MinValue, 0);
        Assert.InRange(TimeAxis(plotter).ActualMaximum, LastX(SamplesPerSecond), 2 * LastX(SamplesPerSecond));
        Assert.Same(plotter.LoggedPoints.Values.Single(), plotter.LoggedChannels.Values.Single().ItemsSource);
    }

    /// <summary>
    /// A clear reset only the time axis. After a zoom or a pan of the analog axis, the next stream could
    /// be off the plot, and the user saw an empty graph until Reset zoom.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_cleared_plot_shows_all_values_of_the_next_acquisition(bool pan)
    {
        var plotter = new PlotLogger();
        Feed(plotter, 0, SamplesPerSecond);
        var fitted = AnalogRange(plotter);
        if (pan) { plotter.PlotModel.Axes[0].Pan(5000); }
        else { plotter.ZoomInYCommand.Execute(null); }
        Assert.NotEqual(fitted, AnalogRange(plotter));

        plotter.ClearPlot();
        Feed(plotter, 0, SamplesPerSecond);

        Assert.Equal(fitted, AnalogRange(plotter));
    }

    /// <summary>The range of the analog axis after a full layout, which a zoom or a pan needs.</summary>
    private static (double Minimum, double Maximum) AnalogRange(PlotLogger plotter)
    {
        SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);
        return (plotter.PlotModel.Axes[0].ActualMinimum, plotter.PlotModel.Axes[0].ActualMaximum);
    }

    /// <summary>
    /// PR #736 review: a time zoom on the empty plot used to pause it, so the first channel then
    /// drew an empty snapshot and showed nothing. With no trace there is nothing to hold.
    /// </summary>
    [Fact]
    public void Zooming_the_time_axis_before_the_first_sample_neither_pauses_nor_hides_it()
    {
        var plotter = new PlotLogger();
        Layout(plotter);

        plotter.ZoomInXCommand.Execute(null);
        Feed(plotter, 0, 10);
        Layout(plotter);

        Assert.False(plotter.IsPaused);
        Assert.Equal(10, DrawnPoints(plotter).Count);
        Assert.InRange(TimeAxis(plotter).ActualMinimum, double.MinValue, 0);
        Assert.InRange(TimeAxis(plotter).ActualMaximum, LastX(10), double.MaxValue);
    }

    [Fact]
    public void Pause_is_offered_only_once_the_plot_holds_a_point()
    {
        var plotter = new PlotLogger();
        Assert.False(plotter.PauseCommand.CanExecute(null));

        Feed(plotter, 0, 1);

        Assert.True(plotter.PauseCommand.CanExecute(null));
    }

    /// <summary>
    /// The issue's acceptance: in a fixed window with "Time ago" labels, the tick labels do not move
    /// while streaming. Each label stays at the same place on the axis, and the newest sample reads 0:00.
    /// </summary>
    /// <remarks>
    /// At 100 Hz and at 7746 Hz, the bench board's one-channel cap, where the sample times are not
    /// round; checked at 40 instants each, inside the first window and past it. In the first window
    /// the axis starts below zero. The bench run found the <c>0:00</c> label at the right edge
    /// dropping in and out there on about one check in three, because the axis end was worked out as
    /// <c>(newest - span) + span</c>: a negative start larger than the newest X is rounded, so the end
    /// fell one rounding step short of the newest sample and its tick was left off the axis.
    /// </remarks>
    [Theory]
    [InlineData(100_000L)]
    [InlineData(1_291L)]
    public void Time_ago_labels_hold_still_while_streaming(long ticksPerSample)
    {
        var perSecond = (int)(TimeSpan.TicksPerSecond / ticksPerSample);
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.Default, TimeLabels = TimeAgo };
        var next = 2 * perSecond;
        Feed(plotter, 0, next, ticksPerSample);
        var first = Labels(plotter);

        for (var step = 0; step < 40; step++)
        {
            var count = perSecond / 4 + step;
            Feed(plotter, next, next + count, ticksPerSample);
            next += count;
            Assert.Equal(first, Labels(plotter));
        }

        Assert.Equal(ElapsedTimeAxis.TIME_AGO_TITLE + " (m:ss)", TimeAxis(plotter).ActualTitle);
        Assert.Equal("-0:10", first[0].Text);
        Assert.Equal("0:00", first[^1].Text);
        Assert.Equal(10_000, first[^1].FromLeftMs, 6);
    }

    /// <summary>With "Time ago", the window ends at the newest sample from the first one, so the labels never shift.</summary>
    [Fact]
    public void Time_ago_puts_the_newest_sample_at_the_right_edge_before_a_full_window()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.Default, TimeLabels = TimeAgo };

        Feed(plotter, 0, 2 * SamplesPerSecond);

        var axis = TimeAxis(plotter);
        var newest = LastX(2 * SamplesPerSecond);
        Assert.Equal(newest - 10_000, axis.Minimum);
        Assert.Equal(newest, axis.Maximum);
    }

    /// <summary>A held view keeps the labels it had: they count back from the newest sample at the pause.</summary>
    [Fact]
    public void Paused_time_ago_labels_do_not_change_as_samples_keep_arriving()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.Default, TimeLabels = TimeAgo };
        Feed(plotter, 0, 15 * SamplesPerSecond);
        var held = Labels(plotter);

        plotter.PauseCommand.Execute(null);
        Feed(plotter, 15 * SamplesPerSecond, 25 * SamplesPerSecond);

        Assert.Equal(held, Labels(plotter));
        Assert.Equal("-0:00.010", TimeAxis(plotter).GetValue(LastX(15 * SamplesPerSecond) - 10));
    }

    /// <summary>
    /// The issue's acceptance: Clock labels match the PC clock for a sample taken at a known time. The
    /// sample timestamps are the PC's local time (Core anchors the device clock to <c>DateTime.Now</c>).
    /// </summary>
    [Fact]
    public void Clock_labels_read_the_time_of_day_and_land_on_whole_seconds()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.Default, TimeLabels = Clock };
        Feed(plotter, 0, 20 * SamplesPerSecond);

        var labels = Labels(plotter);
        var newest = new DateTime(T0 + (20 * SamplesPerSecond - 1) * 100_000L);

        Assert.Equal(ElapsedTimeAxis.CLOCK_TITLE + " (h:mm:ss)", TimeAxis(plotter).ActualTitle);
        Assert.Equal(
            $"{newest.Hour}:{newest:mm:ss.fff}",
            TimeAxis(plotter).GetValue(LastX(20 * SamplesPerSecond)));
        Assert.All(labels, l => Assert.Matches(@"^\d{1,2}:\d\d:\d\d$", l.Text));
        Assert.Equal(
            labels.Select(l => l.Text),
            labels.Select(l => new DateTime(T0).AddMilliseconds(Math.Round(TimeAxis(plotter).ActualMinimum + l.FromLeftMs)))
                .Select(t => $"{t.Hour}:{t:mm:ss}"));
    }

    [Fact]
    public void Elapsed_labels_count_from_the_stream_start()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.Default, TimeLabels = TimeAgo };
        Feed(plotter, 0, 20 * SamplesPerSecond);

        plotter.TimeLabels = LiveGraphTimeLabels.From(TimeLabelMode.Elapsed);

        var labels = Labels(plotter, out var axis);

        Assert.Equal(ElapsedTimeAxis.TITLE + " (m:ss)", axis.ActualTitle);
        Assert.Contains("0:10", labels.Select(l => l.Text));
        Assert.Equal(0, ((ElapsedTimeAxis)axis).LabelOffsetMs);
    }

    /// <summary>
    /// Issue #499: the history follows window × rate. A 5 min window at 100 Hz keeps its 30,000
    /// points, where the old fixed cap kept 5,000 (50 s), so the left 4 minutes were empty.
    /// </summary>
    [Fact]
    public void A_five_minute_window_keeps_every_point_inside_it()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300) };
        Feed(plotter, 0, 400 * SamplesPerSecond);

        var points = plotter.LoggedPoints.Values.Single();
        var newest = LastX(400 * SamplesPerSecond);

        Assert.Equal("5 min", plotter.TimeWindow.ToString());
        Assert.InRange(points[0].X, newest - 300_000 * 1.06, newest - 300_000);
        Assert.Equal(newest, points[^1].X);
    }

    [Fact]
    public void The_history_never_grows_past_the_point_budget()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300), MaxLivePoints = 8_000 };

        Feed(plotter, 0, 200 * SamplesPerSecond);

        // All 20,000 samples are inside the window; the budget keeps the newest 8,000 at most.
        var points = plotter.LoggedPoints.Values.Single();
        Assert.InRange(points.Count, 7_500, 8_000);
        Assert.Equal(LastX(200 * SamplesPerSecond), points[^1].X);
    }

    [Fact]
    public void The_point_budget_holds_when_a_channel_goes_quiet_and_another_begins()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300), MaxLivePoints = 20_000 };

        // AI0 fills the whole budget, then stops. AI1 starts after it, then AI2 after AI1. Every
        // sample is inside the 5 min window, so only the budget can drop points.
        Feed(plotter, 0, 200 * SamplesPerSecond, channel: "AI0");
        Feed(plotter, 200 * SamplesPerSecond, 300 * SamplesPerSecond, channel: "AI1");
        AssertInsideBudget(plotter, 20_000);

        Feed(plotter, 300 * SamplesPerSecond, 350 * SamplesPerSecond, channel: "AI2");
        AssertInsideBudget(plotter, 20_000);

        // The quiet channels gave back their old points, not their newest ones.
        var ai0 = plotter.LoggedPoints[("SN-1", "AI0")];
        Assert.Equal(LastX(200 * SamplesPerSecond), ai0[^1].X);
    }

    private static void AssertInsideBudget(PlotLogger plotter, int budget)
    {
        var share = Math.Max(5_000, budget / plotter.LoggedPoints.Count);
        Assert.All(plotter.LoggedPoints.Values, points => Assert.InRange(points.Count, 1, share));
        Assert.InRange(plotter.LoggedPoints.Values.Sum(points => points.Count), 1, budget);
    }

    [Fact]
    public void A_shorter_window_gives_back_the_long_history()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(300) };
        Feed(plotter, 0, 300 * SamplesPerSecond);

        plotter.TimeWindow = LiveGraphWindow.FromSeconds(5);
        Feed(plotter, 300 * SamplesPerSecond, 302 * SamplesPerSecond);

        // Back to the floor: the 5,000 to 5,249 points a short window or Auto keeps.
        Assert.InRange(plotter.LoggedPoints.Values.Single().Count, 5_000, 5_249);
    }

    private static readonly LiveGraphTimeLabels TimeAgo = LiveGraphTimeLabels.From(TimeLabelMode.TimeAgo);
    private static readonly LiveGraphTimeLabels Clock = LiveGraphTimeLabels.From(TimeLabelMode.Clock);

    private static List<(string Text, double FromLeftMs)> Labels(PlotLogger plotter) => Labels(plotter, out _);

    /// <summary>
    /// Renders the plot at a desktop size (a layout pass alone does not choose the tick step) and
    /// returns each major label's text and its distance from the axis' left end.
    /// </summary>
    private static List<(string Text, double FromLeftMs)> Labels(PlotLogger plotter, out Axis axis)
    {
        SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);
        var time = TimeAxis(plotter);
        axis = time;
        time.GetTickValues(out var labelValues, out _, out _);
        return labelValues
            .Where(x => x >= time.ActualMinimum && x <= time.ActualMaximum)
            .Select(x => (time.FormatValue(x), Math.Round(x - time.ActualMinimum, 6)))
            .ToList();
    }

    private static long Ticks(int sample) => T0 + sample * (TimeSpan.TicksPerSecond / SamplesPerSecond);

    private static List<string?> Marks(PlotLogger plotter) =>
        plotter.PlotModel.Annotations.OfType<OxyPlot.Annotations.LineAnnotation>().Select(mark => mark.Text).ToList();

    private static Axis TimeAxis(PlotLogger plotter) => plotter.PlotModel.Axes.Single(a => a.Key == "Time");

    private static List<DataPoint> DrawnPoints(PlotLogger plotter) =>
        (List<DataPoint>)plotter.LoggedChannels.Values.Single().ItemsSource;

    private static void Layout(PlotLogger plotter) => ((IPlotModel)plotter.PlotModel).Update(true);

    /// <summary>The X (elapsed ms) of the last of the first <paramref name="count"/> samples.</summary>
    private static double LastX(int count) => (count - 1) * 10.0;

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
