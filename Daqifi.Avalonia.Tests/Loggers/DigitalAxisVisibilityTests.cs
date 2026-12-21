using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Axes;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins that the right-hand "Digital" axis shows only while a digital series is plotted (issue #776),
/// on the Live Graph (<see cref="PlotLogger"/>) and on the Logged Data plots
/// (<see cref="PlotModelFactory"/>). An empty 0 to 1 axis beside an all-analog plot was noise and
/// took plot width. The left-hand analog axis hides in the same way when only digital series show
/// (issue #1278).
/// </summary>
/// <remarks>
/// On the app-host collection because <c>PlotLogger.AddChannelSeries</c> reads
/// <c>LoggingManager.Instance</c>, as in <c>LivePlotFollowAndPauseTests</c>.
/// </remarks>
[Collection(AppHostCollection.Name)]
public class DigitalAxisVisibilityTests
{
    public DigitalAxisVisibilityTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void The_live_plot_starts_without_the_digital_axis()
    {
        Assert.False(DigitalAxis(new PlotLogger().PlotModel).IsAxisVisible);
    }

    [Fact]
    public void Analog_channels_alone_leave_the_live_digital_axis_hidden()
    {
        var plotter = new PlotLogger();

        Feed(plotter, "AI0", ChannelType.Analog);
        Feed(plotter, "AI1", ChannelType.Analog);

        Assert.Equal(2, plotter.PlotModel.Series.Count);
        Assert.False(DigitalAxis(plotter.PlotModel).IsAxisVisible);
    }

    [Fact]
    public void A_digital_channel_shows_the_live_digital_axis_and_a_clear_hides_it()
    {
        var plotter = new PlotLogger();
        Feed(plotter, "AI0", ChannelType.Analog);

        Feed(plotter, "DIO0", ChannelType.Digital);
        Assert.True(DigitalAxis(plotter.PlotModel).IsAxisVisible);

        plotter.ClearPlot();
        Assert.False(DigitalAxis(plotter.PlotModel).IsAxisVisible);
    }

    /// <summary>
    /// The hidden axis still positions its series: a digital series plotted while the axis is hidden
    /// is transformed by it, so it is not drawn against the analog scale.
    /// </summary>
    [Fact]
    public void A_hidden_digital_axis_still_takes_part_in_the_layout()
    {
        var plotter = new PlotLogger();
        Feed(plotter, "AI0", ChannelType.Analog);
        var axis = DigitalAxis(plotter.PlotModel);

        ((IPlotModel)plotter.PlotModel).Update(true);

        Assert.False(axis.IsAxisVisible);
        Assert.Equal(-0.1, axis.ActualMinimum, 6);
        Assert.Equal(1.1, axis.ActualMaximum, 6);
    }

    [Fact]
    public void A_logged_data_plot_shows_the_digital_axis_only_with_a_digital_series()
    {
        var factory = new PlotModelFactory();
        var model = factory.CreateMainPlotModel();
        Assert.False(DigitalAxis(model).IsAxisVisible);

        model.Series.Add(factory.CreateChannelSeries("AI0", "SN-1", ChannelType.Analog, "#FFD32F2F", model, null).series);
        PlotModelFactory.ShowValueAxesOnlyWhenUsed(model);
        Assert.False(DigitalAxis(model).IsAxisVisible);

        model.Series.Add(factory.CreateChannelSeries("DIO0", "SN-1", ChannelType.Digital, "#FF1976D2", model, null).series);
        PlotModelFactory.ShowValueAxesOnlyWhenUsed(model);
        Assert.True(DigitalAxis(model).IsAxisVisible);

        model.Series.Clear();
        PlotModelFactory.ShowValueAxesOnlyWhenUsed(model);
        Assert.False(DigitalAxis(model).IsAxisVisible);
    }

    [Fact]
    public void A_live_plot_with_only_digital_channels_has_no_analog_axis()
    {
        var plotter = new PlotLogger();
        Assert.True(AnalogAxis(plotter.PlotModel).IsAxisVisible);

        Feed(plotter, "DIO0", ChannelType.Digital);
        Assert.False(AnalogAxis(plotter.PlotModel).IsAxisVisible);

        Feed(plotter, "AI0", ChannelType.Analog);
        Assert.True(AnalogAxis(plotter.PlotModel).IsAxisVisible);

        plotter.ClearPlot();
        Assert.True(AnalogAxis(plotter.PlotModel).IsAxisVisible);
    }

    [Fact]
    public void Hiding_the_channels_of_an_axis_on_a_logged_plot_hides_the_axis()
    {
        var factory = new PlotModelFactory();
        var model = factory.CreateMainPlotModel();
        var (analog, analogItem) = factory.CreateChannelSeries("AI0", "SN-1", ChannelType.Analog, "#FFD32F2F", model, null);
        var (digital, digitalItem) = factory.CreateChannelSeries("DIO0", "SN-1", ChannelType.Digital, "#FF1976D2", model, null);
        model.Series.Add(analog);
        model.Series.Add(digital);

        analogItem.IsVisible = false;
        Assert.False(AnalogAxis(model).IsAxisVisible);
        Assert.True(DigitalAxis(model).IsAxisVisible);

        // The vertical zoom buttons change the analog axis, so they must do nothing now.
        Assert.False(AnalogAxis(model).IsZoomEnabled);

        analogItem.IsVisible = true;
        digitalItem.IsVisible = false;
        Assert.True(AnalogAxis(model).IsAxisVisible);
        Assert.False(DigitalAxis(model).IsAxisVisible);
    }

    private static Axis AnalogAxis(PlotModel model) =>
        model.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);

    private static Axis DigitalAxis(PlotModel model) =>
        model.Axes.Single(a => a.Key == PlotModelFactory.DIGITAL_AXIS_KEY);

    private static void Feed(PlotLogger plotter, string channelName, ChannelType type)
    {
        plotter.Log(new DataSample
        {
            ChannelName = channelName,
            DeviceName = "Nyquist",
            DeviceSerialNo = "SN-1",
            Type = type,
            Color = "#FFD32F2F",
            Value = 1,
            TimestampTicks = 638000000000000000
        });
        plotter.DrainPendingSamples();
    }
}
