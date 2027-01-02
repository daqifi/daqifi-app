using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>Same-colour desktop traces and legend keys (#1090).</summary>
[Collection(AppHostCollection.Name)]
public class TraceStyleTests
{
    private const string Red = "#FFEF5350";
    private const string Purple = "#FFB377FF";

    public TraceStyleTests() => Daqifi.Desktop.App.InitializeMobile();

    private static void Sample(PlotLogger plotter, string serial, string color = Red, string name = "AI0")
    {
        plotter.Log(new DataSample
        {
            ChannelName = name,
            DeviceName = "Nyquist",
            DeviceSerialNo = serial,
            Type = ChannelType.Analog,
            Color = color,
            Value = 1.25,
            TimestampTicks = 638000000000000000
        });
        plotter.DrainPendingSamples();
    }

    [Fact]
    public void Adding_hiding_and_reconnecting_the_same_input_keeps_each_devices_key()
    {
        var plotter = new PlotLogger();
        Sample(plotter, "B");
        var b = plotter.LoggedChannels[("B", "AI0")];
        Assert.Null(b.Dashes);
        Sample(plotter, "A");
        var a = plotter.LoggedChannels[("A", "AI0")];
        Assert.Equal(OxyColor.Parse(Red), a.Color);
        Assert.Equal(a.Color, b.Color);
        Assert.Null(a.Dashes);
        Assert.NotNull(b.Dashes);
        Assert.NotEmpty(b.Dashes);
        var pattern = b.Dashes.ToArray();

        // Hidden A still owns its style, even if adding another series prompts a recalculation.
        a.IsVisible = false;
        Sample(plotter, "C", Purple);
        Assert.Equal(pattern, b.Dashes);
        Assert.Null(plotter.LoggedChannels[("C", "AI0")].Dashes);

        // A reconnect can deliver the first samples in the opposite order.
        plotter.ClearPlot();
        Sample(plotter, "A");
        Sample(plotter, "B");
        Assert.Null(plotter.LoggedChannels[("A", "AI0")].Dashes);
        Assert.Equal(pattern, plotter.LoggedChannels[("B", "AI0")].Dashes);
    }

    [Fact]
    public void A_recolour_updates_the_live_legend_by_recorded_name_and_removing_the_collision_resets_it()
    {
        var plotter = new PlotLogger();
        var channel = new FakeChannel("Renamed", "A", 1);
        channel.SetRecordedName("AI1");
        using var row = new LegendChannelViewModel(channel);
        Sample(plotter, "A", Purple);
        Sample(plotter, "A", Red, "AI1");
        row.RefreshTraceStyle(plotter);
        Assert.Null(row.TraceDashes);

        Sample(plotter, "A", "#B377FF", "AI1");
        row.RefreshTraceStyle(plotter);
        var changed = plotter.LoggedChannels[("A", "AI1")];
        Assert.Equal(OxyColor.Parse(Purple), changed.Color);
        Assert.NotEmpty(changed.Dashes);
        Assert.Equal(changed.Dashes, row.TraceDashes);

        Sample(plotter, "A", Red, "AI1");
        row.RefreshTraceStyle(plotter);
        Assert.Null(row.TraceDashes);
        Assert.Null(changed.Dashes);
    }

    [Fact]
    public void Sweep_echo_keeps_its_source_pattern()
    {
        var plotter = new PlotLogger
        {
            TimeWindow = LiveGraphWindow.FromSeconds(10),
            Display = LiveGraphDisplay.From(LiveGraphDisplayMode.Sweep)
        };
        Sample(plotter, "A");
        Sample(plotter, "B");
        var b = plotter.LoggedChannels[("B", "AI0")];
        var echo = Assert.Single(plotter.PlotModel.Series.OfType<LineSeries>(),
            s => s.XAxisKey == PlotLogger.SWEEP_ECHO_AXIS_KEY && ReferenceEquals(s.ItemsSource, b.ItemsSource));
        Assert.NotNull(b.Dashes);
        Assert.NotEmpty(b.Dashes);
        Assert.Equal(b.Dashes, echo.Dashes);
    }

    [Fact]
    public void Sixteen_same_colour_traces_each_have_a_distinct_pattern()
    {
        var lines = Enumerable.Range(0, 16).Select(_ => new LineSeries { Color = OxyColors.Gray }).ToList();
        TraceStyles.Apply(lines.Select((line, index) => ("A", $"AI{index}", line)));
        Assert.Equal(16, lines.Select(line => string.Join(",", line.Dashes ?? [])).Distinct().Count());
        Assert.All(lines, line => Assert.Equal(OxyColors.Gray, line.Color));
    }

    /// <summary>To draw the dashes of a noisy line took seconds at each zoom, and nobody can see them.</summary>
    [Theory]
    [InlineData(20, false, 0, 1, true)]
    [InlineData(20, true, 0, 1, true)]
    [InlineData(20, false, 0.49, 0.51, true)]
    [InlineData(20, false, 2, 3, true)]
    [InlineData(2_000, false, 0, 1, false)]
    [InlineData(2_000, false, 0.49, 0.51, false)]
    [InlineData(20_000, true, 0, 1, false)]
    public void Only_a_line_that_covers_its_own_dashes_is_solid(int edges, bool isDigital, double bottom, double top, bool isDashed)
    {
        double[] dashes = [4, 2];
        var line = new ChannelLineSeries { IsDigital = isDigital, Dashes = dashes };
        for (var i = 0; i < edges; i++) { line.Points.Add(new DataPoint(i, i % 2)); }
        var model = new PlotModel();
        model.Series.Add(line);
        model.Axes.Add(new LinearAxis { Position = AxisPosition.Left, Minimum = bottom, Maximum = top });
        var drawn = new DrawnLines();
        ((IPlotModel)model).Update(true);
        ((IPlotModel)model).Render(drawn, new OxyRect(0, 0, 1000, 400));
        Assert.NotEmpty(drawn.DashesOfLongLines);
        Assert.All(drawn.DashesOfLongLines, d => Assert.Equal(isDashed ? dashes : null, d));
        Assert.Same(dashes, line.Dashes);
    }

    private sealed class DrawnLines : ClippingRenderContext
    {
        public List<double[]?> DashesOfLongLines { get; } = [];

        public override void DrawLine(
            IList<ScreenPoint> points, OxyColor stroke, double thickness, EdgeRenderingMode edgeRenderingMode, double[]? dashArray, LineJoin lineJoin)
        {
            // The others are of the axes.
            if (points.Count > 10) { DashesOfLongLines.Add(dashArray); }
        }

        public override void DrawPolygon(
            IList<ScreenPoint> points, OxyColor fill, OxyColor stroke, double thickness, EdgeRenderingMode edgeRenderingMode, double[] dashArray, LineJoin lineJoin) { }

        public override void DrawText(
            ScreenPoint p, string text, OxyColor fill, string fontFamily, double fontSize, double fontWeight, double rotation,
            HorizontalAlignment horizontalAlignment, VerticalAlignment verticalAlignment, OxySize? maxSize) { }

        public override OxySize MeasureText(string text, string fontFamily, double fontSize, double fontWeight) => new(10, 10);

        protected override void SetClip(OxyRect clippingRectangle) { }

        protected override void ResetClip() { }
    }
}
