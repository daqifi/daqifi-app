using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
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
        Assert.Same(plotter.LoggedPoints.Values.Single(), plotter.LoggedChannels.Values.Single().ItemsSource);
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

    private static Axis TimeAxis(PlotLogger plotter) => plotter.PlotModel.Axes.Single(a => a.Key == "Time");

    private static List<DataPoint> DrawnPoints(PlotLogger plotter) =>
        (List<DataPoint>)plotter.LoggedChannels.Values.Single().ItemsSource;

    private static void Layout(PlotLogger plotter) => ((IPlotModel)plotter.PlotModel).Update(true);

    /// <summary>The X (elapsed ms) of the last of the first <paramref name="count"/> samples.</summary>
    private static double LastX(int count) => (count - 1) * 10.0;

    private static void Feed(PlotLogger plotter, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            plotter.Log(new DataSample
            {
                ChannelName = "AI0",
                DeviceName = "Nyquist",
                DeviceSerialNo = "SN-1",
                Type = ChannelType.Analog,
                Color = "#FFD32F2F",
                Value = i % 7,
                TimestampTicks = 638000000000000000 + i * 100_000L
            });

            // Drain in redraw-sized batches, as the render tick does.
            if (i % 50 == 49 || i == to - 1)
            {
                plotter.DrainPendingSamples();
            }
        }
    }
}
