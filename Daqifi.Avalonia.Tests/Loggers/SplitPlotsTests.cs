using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Daqifi.Avalonia.Tests.Device;
using OxyPlot;
using OxyPlot.Axes;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>Several analog plots, one above the other, on one time axis (issue #1631).</summary>
[Collection(AppHostCollection.Name)]
public class SplitPlotsTests
{
    public SplitPlotsTests() => Daqifi.Desktop.App.InitializeMobile();

    private readonly PlotModel _model = new PlotModelFactory().CreateMainPlotModel();

    [Fact]
    public void Each_plot_in_use_has_an_axis_and_the_same_height()
    {
        var top = Add(1);
        var middle = Add(3);
        var bottom = Add(4);
        var alsoMiddle = Add(3);

        PlotModelFactory.LayOutValueAxes(_model);

        // A number that no channel has, 2 here, leaves no empty plot.
        Axis[] axes = [AxisOf(top), AxisOf(middle), AxisOf(bottom)];
        Assert.Equal(3, axes.Distinct().Count());
        Assert.Same(axes[1], AxisOf(alsoMiddle));
        Assert.Equal(1, axes[0].EndPosition);
        Assert.Equal(0, axes[2].StartPosition);
        Assert.True(axes[0].StartPosition > axes[1].EndPosition && axes[1].StartPosition > axes[2].EndPosition);
        Assert.All(axes, axis => Assert.Equal((1 - 2 * 0.04) / 3, axis.EndPosition - axis.StartPosition, 9));
    }

    [Fact]
    public void One_plot_again_takes_the_whole_height_and_leaves_no_axis_behind()
    {
        var first = Add(1);
        var second = Add(2);
        PlotModelFactory.LayOutValueAxes(_model);

        second.Plot = 1;
        PlotModelFactory.LayOutValueAxes(_model);

        Assert.Same(AxisOf(first), AxisOf(second));
        Assert.Equal((0, 1), (AxisOf(first).StartPosition, AxisOf(first).EndPosition));
        Assert.Single(_model.Axes, PlotModelFactory.IsAnalogAxis);
    }

    [Fact]
    public void A_hidden_channel_gives_its_plot_to_the_others()
    {
        var first = Add(1);
        var second = Add(2);
        first.IsVisible = false;

        PlotModelFactory.LayOutValueAxes(_model);

        Assert.Equal((0, 1), (AxisOf(second).StartPosition, AxisOf(second).EndPosition));
        Assert.NotNull(AxisOf(first));
    }

    [Fact]
    public void Digital_lanes_stay_below_all_plots()
    {
        var bottom = (Add(1), Add(2)).Item2;
        Add(1).IsVisible = false;
        _model.Series.Add(new ChannelLineSeries { IsDigital = true, YAxisKey = PlotModelFactory.DIGITAL_AXIS_KEY });

        PlotModelFactory.LayOutValueAxes(_model);

        Assert.Equal(DigitalLanes.Band(1, analogUsed: true) + DigitalLanes.GAP, AxisOf(bottom).StartPosition, 9);
    }

    /// <summary>Each plot of the live graph has the unit of its own lines, and the zoom buttons move them all.</summary>
    [Fact]
    public void The_live_graph_labels_and_zooms_each_plot()
    {
        var plotter = new PlotLogger();
        for (var i = 0; i < 20; i++)
        {
            plotter.Log(Sample("AI0", 1 + i % 2, i, null));
            plotter.Log(Sample("AI1", 20 + i % 5, i, "°C"));
        }
        plotter.DrainPendingSamples();
        foreach (var line in plotter.LoggedChannels.Values.Where(line => line.Title == "AI1")) { line.Plot = 2; }
        plotter.LayOutValueAxesLocked();
        // The zoom needs the scale of a drawn plot.
        void Draw() => SvgExporter.ExportToString(plotter.PlotModel, 800, 600, isDocument: false);
        Draw();

        var axes = plotter.PlotModel.Axes.Where(PlotModelFactory.IsAnalogAxis).ToList();
        Assert.Equal(["Analog (V)", "Analog (°C)"], axes.Select(axis => axis.Title));

        plotter.ZoomInYCommand.Execute(null);
        Draw();
        Assert.Equal([1.2 / 1.25, 4.8 / 1.25], axes.Select(axis => Math.Round(axis.ActualMaximum - axis.ActualMinimum, 9)));
    }

    /// <summary>The first guess of the split button.</summary>
    [Theory]
    [InlineData("V,V,V", "1,2,3")]
    [InlineData("V,V,V,V,V,V", "1,2,3,4,4,4")]
    [InlineData("V,°C,V,bar", "1,2,1,3")]
    [InlineData("°C,°C", "1,2")]
    public void The_button_spreads_the_channels(string units, string plots)
    {
        var channels = units.Split(',').Select((unit, i) =>
        {
            var channel = new FakeChannel($"AI{i}", "SN-1");
            if (unit != "V") { channel.ScaleExpression = "x * 2"; channel.ScaledUnit = unit; channel.IsScalingActive = true; }
            return channel;
        }).ToList();

        DaqifiViewModel.SpreadOverPlots(channels);

        Assert.Equal(plots, string.Join(',', channels.Select(channel => channel.Plot)));
    }

    [Fact]
    public void The_settings_of_a_channel_keep_its_plot_and_say_nothing_of_the_first_one()
    {
        var third = new ChannelUserSettings("AI0", null, false, null, Plot: 3);
        Assert.Equal(third, ChannelUserSettings.FromXml("AI0", new("Channel", third.ToXmlAttributes())));
        Assert.DoesNotContain((third with { Plot = 1 }).ToXmlAttributes(), attribute => attribute.Name == "plot");
    }

    private Axis AxisOf(ChannelLineSeries series) => _model.Axes.Single(axis => axis.Key == series.YAxisKey);

    private ChannelLineSeries Add(int plot)
    {
        var series = new ChannelLineSeries { Plot = plot, YAxisKey = PlotModelFactory.ANALOG_AXIS_KEY };
        _model.Series.Add(series);
        return series;
    }

    private static DataSample Sample(string name, double value, int at, string? unit) => new()
    {
        ChannelName = name, DeviceName = "Nyquist", DeviceSerialNo = "SN-1", Type = ChannelType.Analog, Color = "#FFD32F2F",
        Value = value, IsScaled = unit is not null, ScaledUnit = unit, TimestampTicks = 638_000_000_000_000_000 + at * 100_000L,
    };
}
