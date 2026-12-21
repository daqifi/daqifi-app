using System.Globalization;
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
/// Issue #1278: all digital channels were drawn on the same two levels, one on top of the other. Each
/// visible digital channel now has a lane of its own with its name, and keeps its values of 0 and 1.
/// </summary>
/// <remarks>On the app-host collection because the live plot reads <c>LoggingManager.Instance</c>.</remarks>
[Collection(AppHostCollection.Name)]
public class DigitalLaneTests
{
    private const double Width = 720;

    public DigitalLaneTests() => Daqifi.Desktop.App.InitializeMobile();

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 4)]
    [InlineData(0, 16)]
    [InlineData(4, 4)]
    [InlineData(4, 16)]
    public void Each_digital_channel_has_a_lane_of_its_own_in_the_order_of_the_legend(int analog, int digital)
    {
        var (model, _) = Plot(analog, digital);
        Render(model, 400);

        var lanes = Digital(model).Select(LaneOnScreen).ToList();
        Assert.Equal(digital, lanes.Count);
        Assert.All(lanes.Zip(lanes.Skip(1)), pair => Assert.True(pair.First.Low < pair.Second.High));

        // The lanes use the full height, or a band of a quarter to a half below the analog plot.
        var area = model.PlotArea;
        Assert.Equal(area.Bottom, Digital(model)[^1].YAxis.ScreenMax.Y, 3);
        var top = Digital(model)[0].YAxis.ScreenMin.Y;
        if (analog == 0)
        {
            Assert.Equal(area.Top, top, 3);
        }
        else
        {
            Assert.InRange((area.Bottom - top) / area.Height, 0.2499, 0.5001);
            var volts = Axis(model, PlotModelFactory.ANALOG_AXIS_KEY);
            Assert.True(volts.ScreenMax.Y < top);
            Assert.Equal(area.Top, volts.ScreenMin.Y, 3);
        }
    }

    [Fact]
    public void Hiding_and_showing_a_channel_lays_the_lanes_out_again()
    {
        var (model, legend) = Plot(analog: 1, digital: 4);

        legend[2].IsVisible = false; // DIO1
        Render(model, 400);
        Assert.Equal(["DIO0", "DIO2", "DIO3"], Labels(model));
        Assert.Equal(3, LaneAxes(model).Count);

        // Without the analog channel the lanes use the full height.
        legend[0].IsVisible = false;
        Render(model, 400);
        Assert.Equal(model.PlotArea.Top, Digital(model).First(s => s.IsVisible).YAxis.ScreenMin.Y, 3);

        foreach (var item in legend) { item.IsVisible = true; }
        Render(model, 400);
        Assert.Equal(["DIO0", "DIO1", "DIO2", "DIO3"], Labels(model));

        foreach (var item in legend.Skip(1)) { item.IsVisible = false; }
        Render(model, 400);
        Assert.Empty(LaneAxes(model));
        Assert.Equal(model.PlotArea.Bottom, Axis(model, PlotModelFactory.ANALOG_AXIS_KEY).ScreenMax.Y, 3);
    }

    [Fact]
    public void The_samples_and_the_tracker_keep_the_values_0_and_1()
    {
        var (model, _) = Plot(analog: 2, digital: 4);
        Render(model, 400);

        foreach (var series in Digital(model))
        {
            Assert.All((List<DataPoint>)series.ItemsSource, p => Assert.True(p.Y is 0 or 1));

            // The pointer on the HIGH level of the lane.
            var pointer = new ScreenPoint(series.XAxis.Transform(150), series.YAxis.Transform(1));
            Assert.EndsWith("Digital: 1", series.GetNearestPoint(pointer, true)!.Text);
            Assert.Equal(1, series.GetNearestPoint(pointer, false)!.DataPoint.Y);

            // The tracker takes the nearest series, so it must be the one whose lane this is.
            var nearest = model.Series.OfType<LineSeries>()
                .MinBy(s => s.GetNearestPoint(pointer, true)!.Position.DistanceTo(pointer));
            Assert.Same(series, nearest);
        }
    }

    /// <summary>720x480 is the smallest window; its Logged Data plot is about 130 px high.</summary>
    [Theory]
    [InlineData(0, 16, 480)]
    [InlineData(0, 16, 130)]
    [InlineData(4, 16, 130)]
    [InlineData(4, 4, 130)]
    public void The_names_of_the_lanes_do_not_overlap(int analog, int digital, double height)
    {
        var (model, _) = Plot(analog, digital);
        Render(model, height);

        var axis = Axis(model, PlotModelFactory.DIGITAL_AXIS_KEY);
        axis.GetTickValues(out var ticks, out _, out _);
        var centres = ticks.Select(axis.Transform).ToList();
        Assert.NotEmpty(centres);
        Assert.All(centres.Zip(centres.Skip(1)), pair =>
            Assert.True(Math.Abs(pair.Second - pair.First) >= axis.FontSize * 1.1));
        Assert.Equal("DIO0", axis.FormatValue(ticks[0]));

        // A label is at the middle of the lane of its channel.
        foreach (var tick in ticks)
        {
            var lane = Digital(model).Single(s => s.Title == axis.FormatValue(tick)).YAxis;
            Assert.Equal((lane.ScreenMin.Y + lane.ScreenMax.Y) / 2, axis.Transform(tick), 3);
        }
    }

    /// <summary>
    /// At 1200x700 the Logged Data plot is 176 px high. Lanes of 11 px had a name on each second one,
    /// so DIO1 and DIO3 had none (Linux check of PR #1303). The last row is 1440x900.
    /// </summary>
    [Theory]
    [InlineData(2, 4, 176)]
    [InlineData(2, 8, 176)]
    [InlineData(0, 16, 176)]
    [InlineData(16, 16, 326)]
    public void Each_lane_has_its_name_at_a_usual_window_size(int analog, int digital, double plotHeight)
    {
        var (model, _) = Plot(analog, digital);
        Render(model, 400);
        Render(model, 400 - model.PlotArea.Height + plotHeight);
        Assert.Equal(plotHeight, model.PlotArea.Height, 3);

        Assert.Equal(Digital(model).Select(s => s.Title), Labels(model));
        Assert.InRange(Axis(model, PlotModelFactory.DIGITAL_AXIS_KEY).FontSize, 9, 12);

        // The text gets its size back with the height.
        Render(model, 900);
        Assert.Equal(12, Axis(model, PlotModelFactory.DIGITAL_AXIS_KEY).FontSize);
    }

    /// <summary>The user can give a channel a name of any length; the plot must keep its width, also on a phone.</summary>
    [Fact]
    public void A_long_name_is_cut_so_it_does_not_take_the_width_of_the_plot()
    {
        var (model, _) = Plot(analog: 0, digital: 2);
        Digital(model)[0].Title = "Relay left";
        Digital(model)[1].Title = "Relay for the left pump in the cellar";
        PlotModelFactory.LayOutValueAxes(model);
        Render(model, 400);

        var labels = Labels(model);
        Assert.Equal("Relay left", labels[0]);
        Assert.StartsWith("Relay for", labels[1]);
        Assert.EndsWith("…", labels[1]);
        Assert.InRange(model.Width - model.PlotArea.Right, 0, DigitalLaneAxis.MAX_LABEL_WIDTH + 30);

        SvgExporter.ExportToString(model, 340, 400, isDocument: false);
        Assert.True(Labels(model)[1].Length < labels[1].Length);
        Assert.InRange((model.Width - model.PlotArea.Right) / model.Width, 0, 0.3);
    }

    /// <summary>
    /// The cut is between whole characters: half of an emoji or of a flag draws as a broken character,
    /// and an accent that is a code unit of its own gets lost. Each width puts the cut at another place.
    /// </summary>
    [Theory]
    [InlineData("Relais 1\U0001F525\U0001F525\U0001F525 ok")]
    [InlineData("Relay 12e\u0301lan")]
    [InlineData("Relay 1\U0001F1EB\U0001F1F7\U0001F1E9\U0001F1EA east")]
    public void The_cut_of_a_long_name_is_between_whole_characters(string name)
    {
        var characters = StringInfo.ParseCombiningCharacters(name);
        for (var width = 1; width < name.Length; width++)
        {
            var label = DigitalLaneAxis.Cut(name, text => text.Length <= width);

            Assert.EndsWith("…", label);
            Assert.StartsWith(label[..^1], name);
            Assert.Contains(label.Length - 1, characters);
            // One more character does not fit, so the label is as long as it can be.
            var next = characters.Append(name.Length).First(end => end > label.Length - 1);
            Assert.True(next == name.Length || next + 1 > width);
        }

        Assert.Equal(name, DigitalLaneAxis.Cut(name, _ => true));
    }

    /// <summary>
    /// A name has no length limit. One measurement for each character of 4,096 took 1.4 s on the UI
    /// thread (review of PR #1303).
    /// </summary>
    [Fact]
    public void The_cut_of_a_very_long_name_takes_few_measurements()
    {
        var measured = 0;

        var label = DigitalLaneAxis.Cut(new string('A', 4096), text =>
        {
            measured++;
            return text.Length <= 11;
        });

        Assert.Equal("AAAAAAAAAA…", label);
        Assert.InRange(measured, 1, 15);
    }

    [Fact]
    public void The_wheel_over_the_lanes_zooms_only_the_time()
    {
        var (model, _) = Plot(analog: 1, digital: 4);
        Render(model, 400);

        model.GetAxesFromPoint(LaneCentre(Digital(model)[2]), out var time, out var value);

        Assert.True(time.IsZoomEnabled);
        Assert.True(value is null or { IsZoomEnabled: false, IsPanEnabled: false });
    }

    /// <summary>
    /// The live series are in the order of the first samples; the legend is in the order of the
    /// hardware, which the lanes must have too.
    /// </summary>
    [Fact]
    public void The_lanes_follow_the_lane_order_of_the_series()
    {
        var (model, _) = Plot(analog: 0, digital: 3);
        Digital(model)[0].LaneOrder = 7;
        PlotModelFactory.LayOutValueAxes(model);
        Render(model, 400);

        Assert.Equal(["DIO1", "DIO2", "DIO0"], Labels(model));
        Assert.Equal(["DIO1", "DIO2", "DIO0"], Digital(model).OrderBy(s => s.YAxis.ScreenMin.Y).Select(s => s.Title));
    }

    /// <summary>The echo of the last sweep must be in the lane of its channel, also after another one hides.</summary>
    [Fact]
    public void A_sweep_echo_stays_in_the_lane_of_its_channel()
    {
        var plotter = new PlotLogger
        {
            TimeWindow = LiveGraphWindow.FromSeconds(10),
            Display = LiveGraphDisplay.From(LiveGraphDisplayMode.Sweep)
        };
        for (var i = 0; i <= 120; i++)
        {
            foreach (var name in new[] { "DIO0", "DIO1", "DIO2" }) { Log(plotter, name, i); }
        }

        plotter.DrainPendingSamples();
        AssertEchoesInLane(plotter, 3);

        plotter.LoggedChannels[("SN-1", "DIO0")].IsVisible = false;
        PlotModelFactory.LayOutValueAxes(plotter.PlotModel);
        Log(plotter, "DIO1", 121);
        plotter.DrainPendingSamples();
        AssertEchoesInLane(plotter, 2);
    }

    /// <summary>The dimming and the selection frame of the overview must cover the lanes too.</summary>
    [Fact]
    public void The_overview_has_the_lanes_and_dims_them()
    {
        var factory = new PlotModelFactory();
        var minimap = factory.CreateMinimapPlotModel();
        List<DataPoint> points = [new(0, 0), new(100, 1), new(200, 0)];
        minimap.Model.Series.Add(factory.CreateMinimapSeries(OxyColors.Red, points));
        minimap.Model.Series.Add(factory.CreateMinimapSeries(OxyColors.Blue, points, isDigital: true));
        minimap.Model.Series.Add(factory.CreateMinimapSeries(OxyColors.Green, points, isDigital: true));
        PlotModelFactory.LayOutValueAxes(minimap.Model);
        Render(minimap.Model, 40);

        var series = minimap.Model.Series.OfType<LineSeries>().ToList();
        Assert.Equal(3, series.Select(s => s.YAxis).Distinct().Count());
        Assert.True(series[0].YAxis.ScreenMax.Y < series[1].YAxis.ScreenMin.Y);
        Assert.All(minimap.Model.Axes, axis => Assert.False(axis.IsAxisVisible));
        Assert.All(new[] { minimap.DimLeft, minimap.DimRight, minimap.SelectionRect }, a => Assert.False(a.ClipByYAxis));
    }

    private static void AssertEchoesInLane(PlotLogger plotter, int count)
    {
        var echoes = plotter.PlotModel.Series.OfType<LineSeries>()
            .Where(s => s.IsVisible && s.XAxisKey == PlotLogger.SWEEP_ECHO_AXIS_KEY).ToList();
        Assert.Equal(count, echoes.Count);
        Assert.Equal(count, echoes.Select(e => e.YAxisKey).Distinct().Count());
        Assert.All(echoes, e => Assert.Equal(plotter.LoggedChannels[("SN-1", e.Title)].YAxisKey, e.YAxisKey));
        Render(plotter.PlotModel, 400);
        Assert.Null(plotter.PlotModel.GetLastPlotException());
    }

    /// <summary>A Logged Data plot; each digital channel is 1 from 100 ms to 200 ms.</summary>
    private static (PlotModel Model, List<LoggedSeriesLegendItem> Legend) Plot(int analog, int digital)
    {
        var factory = new PlotModelFactory();
        var model = factory.CreateMainPlotModel();
        var legend = new List<LoggedSeriesLegendItem>();
        foreach (var (name, type) in Enumerable.Range(0, analog).Select(i => ($"AI{i}", ChannelType.Analog))
                     .Concat(Enumerable.Range(0, digital).Select(i => ($"DIO{i}", ChannelType.Digital))))
        {
            var (series, item) = factory.CreateChannelSeries(name, "SN-1", type, "#FFD32F2F", model, null);
            series.ItemsSource = new List<DataPoint> { new(0, 0), new(100, 1), new(200, 0), new(300, 0) };
            model.Series.Add(series);
            legend.Add(item);
        }

        PlotModelFactory.LayOutValueAxes(model);
        return (model, legend);
    }

    private static void Render(PlotModel model, double height)
    {
        SvgExporter.ExportToString(model, Width, height, isDocument: false);
        Assert.Null(model.GetLastPlotException());
    }

    private static List<ChannelLineSeries> Digital(PlotModel model) =>
        model.Series.OfType<ChannelLineSeries>().Where(s => s.IsDigital).ToList();

    private static (double High, double Low) LaneOnScreen(LineSeries series) =>
        (series.YAxis.Transform(1), series.YAxis.Transform(0));

    private static ScreenPoint LaneCentre(LineSeries series) =>
        new(series.XAxis.Transform(150), series.YAxis.Transform(0.5));

    private static List<Axis> LaneAxes(PlotModel model) =>
        model.Axes.Where(a => a.Key?.StartsWith(PlotModelFactory.LANE_AXIS_KEY, StringComparison.Ordinal) == true).ToList();

    private static Axis Axis(PlotModel model, string key) => model.Axes.Single(a => a.Key == key);

    private static List<string> Labels(PlotModel model)
    {
        var axis = Axis(model, PlotModelFactory.DIGITAL_AXIS_KEY);
        axis.GetTickValues(out var ticks, out _, out _);
        return ticks.Select(axis.FormatValue).ToList();
    }

    private static void Log(PlotLogger plotter, string name, int index) => plotter.Log(new DataSample
    {
        ChannelName = name,
        DeviceName = "Nyquist",
        DeviceSerialNo = "SN-1",
        Type = ChannelType.Digital,
        Color = "#FFD32F2F",
        Value = index % 2,
        TimestampTicks = 638000000000000000 + index * TimeSpan.TicksPerMillisecond * 100
    });
}
