using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Series;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins how a digital channel is drawn (issue #1278): each value holds until the next sample, and the
/// edge is vertical at the time of the sample that has the new value. Before, the line sloped from
/// one sample to the next, which at 5 Hz is 0.2 s wide.
/// </summary>
/// <remarks>On the app-host collection because <c>PlotLogger.AddChannelSeries</c> reads
/// <c>LoggingManager.Instance</c>.</remarks>
[Collection(AppHostCollection.Name)]
public class DigitalEdgeTests
{
    private const string Color = "#FFD32F2F";
    private const long T0 = 638000000000000000;

    public DigitalEdgeTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void An_edge_is_vertical_at_the_sample_with_the_new_value()
    {
        var (model, series) = Plot(ChannelType.Digital, [new(0, 0), new(200, 0), new(400, 1), new(600, 1), new(800, 0)]);

        var line = Assert.Single(DrawnLines(model, series));

        // Five corners: the sample at 200 ms and at 600 ms changes nothing, so it adds no point.
        Assert.Equal([0, 400, 400, 800, 800], line.Select(p => Math.Round(series.XAxis.InverseTransform(p.X), 6)));
        Assert.Equal([0, 0, 1, 1, 0], line.Select(p => Math.Round(series.YAxis.InverseTransform(p.Y), 6)));
    }

    [Fact]
    public void An_analog_channel_keeps_its_sloped_line()
    {
        var (model, series) = Plot(ChannelType.Analog, [new(0, 0), new(200, 1), new(400, 0)]);

        var line = Assert.Single(DrawnLines(model, series));

        Assert.Equal([0, 200, 400], line.Select(p => Math.Round(series.XAxis.InverseTransform(p.X), 6)));
    }

    [Fact]
    public void A_gap_in_the_recording_breaks_the_line_and_holds_no_value_across_it()
    {
        var (model, series) = Plot(ChannelType.Digital, [new(0, 1), new(200, 1), DataPoint.Undefined, new(800, 0), new(1000, 0)]);

        var lines = DrawnLines(model, series);

        Assert.Equal(2, lines.Count);
        Assert.Equal(200, series.XAxis.InverseTransform(lines[0][^1].X), 6);
        Assert.Null(series.GetNearestPoint(At(series, 500, 1), interpolate: true));
    }

    [Theory]
    [InlineData(ChannelType.Digital, 390, 0)]
    [InlineData(ChannelType.Digital, 410, 1)]
    public void The_tracker_reads_the_value_the_channel_holds(ChannelType type, double time, double expected)
    {
        var (model, series) = Plot(type, [new(0, 0), new(200, 0), new(400, 1), new(600, 1)]);
        DrawnLines(model, series);

        var hit = series.GetNearestPoint(At(series, time, expected), interpolate: true);

        Assert.NotNull(hit);
        Assert.Equal(expected, hit.DataPoint.Y);
        Assert.EndsWith($"Digital: {expected}", hit.Text);
    }

    [Fact]
    public void The_reduction_keeps_a_pulse_of_one_sample_in_a_long_recording_at_its_own_time()
    {
        // 100 s at 1 kHz, all LOW but for one sample, into the 2,000 buckets of the main plot.
        const int pulse = 61_803;
        var points = Enumerable.Range(0, 100_000).Select(i => new DataPoint(i, i == pulse ? 1 : 0)).ToList();

        var reduced = MinMaxDownsampler.Downsample(points, 0, points.Count, 2_000, holdsValue: true);

        Assert.InRange(reduced.Count, 1, 3 * 2_000);
        var high = Assert.Single(reduced, p => p.Y == 1);
        Assert.Equal(pulse, high.X);
        Assert.Equal(new DataPoint(pulse + 1, 0), reduced[reduced.IndexOf(high) + 1]);
    }

    [Fact]
    public void The_reduction_does_not_hold_a_pulse_across_a_time_with_no_samples()
    {
        // The pulse is in the last bucket before 90 s with no samples.
        var points = Enumerable.Range(0, 1_000).Select(i => new DataPoint(i * 10, i == 998 ? 1 : 0))
            .Append(new DataPoint(100_000, 0)).ToList();

        var reduced = MinMaxDownsampler.Downsample(points, 0, points.Count, 100, holdsValue: true);

        Assert.Contains(new DataPoint(9_990, 0), reduced);
    }

    [Fact]
    public void The_live_graph_draws_a_pulse_of_one_sample_with_vertical_edges()
    {
        var plotter = new PlotLogger { TimeWindow = LiveGraphWindow.FromSeconds(60) };
        for (var i = 0; i < 60_000; i++)
        {
            plotter.Log(new DataSample
            {
                ChannelName = "DIO0", DeviceName = "Nyquist", DeviceSerialNo = "SN-1", Type = ChannelType.Digital,
                Color = Color, Value = i == 30_000 ? 1 : 0, TimestampTicks = T0 + i * TimeSpan.TicksPerMillisecond
            });
        }

        plotter.DrainPendingSamples();
        var series = plotter.LoggedChannels.Values.Single();

        var line = Assert.Single(DrawnLines(plotter.PlotModel, series));

        // LOW, up, down, LOW: flat stretches add no points, however many samples they hold.
        Assert.InRange(line.Count, 5, 8);
        Assert.Contains(line, p => Math.Abs(series.YAxis.InverseTransform(p.Y) - 1) < 0.01);
        Assert.All(line.Zip(line.Skip(1)), pair => Assert.True(
            pair.First.X == pair.Second.X || pair.First.Y == pair.Second.Y, "an edge slopes"));
    }

    private static (PlotModel Model, LineSeries Series) Plot(ChannelType type, List<DataPoint> points)
    {
        var factory = new PlotModelFactory();
        var model = factory.CreateMainPlotModel();
        var series = factory.CreateChannelSeries("CH", "SN-1", type, Color, model, null).series;
        series.ItemsSource = points;
        model.Series.Add(series);
        PlotModelFactory.ShowValueAxesOnlyWhenUsed(model);
        return (model, series);
    }

    private static ScreenPoint At(LineSeries series, double x, double y) =>
        new(series.XAxis.Transform(x), series.YAxis.Transform(y));

    /// <summary>Renders the model and returns the lines that have the series' colour.</summary>
    private static List<List<ScreenPoint>> DrawnLines(PlotModel model, LineSeries series)
    {
        var context = new LineRecorder(series.Color);
        ((IPlotModel)model).Update(true);
        ((IPlotModel)model).Render(context, new OxyRect(0, 0, 800, 500));
        return context.Lines;
    }

    private sealed class LineRecorder(OxyColor color) : RenderContextBase
    {
        private int _clipCount;

        public List<List<ScreenPoint>> Lines { get; } = [];

        public override int ClipCount => _clipCount;

        public override void DrawLine(IList<ScreenPoint> points, OxyColor stroke, double thickness,
            EdgeRenderingMode edgeRenderingMode, double[] dashArray, LineJoin lineJoin)
        {
            if (stroke == color) { Lines.Add([.. points]); }
        }

        public override void DrawPolygon(IList<ScreenPoint> points, OxyColor fill, OxyColor stroke, double thickness,
            EdgeRenderingMode edgeRenderingMode, double[] dashArray, LineJoin lineJoin)
        {
        }

        public override void DrawText(ScreenPoint p, string text, OxyColor fill, string fontFamily, double fontSize,
            double fontWeight, double rotation, HorizontalAlignment horizontalAlignment,
            VerticalAlignment verticalAlignment, OxySize? maxSize)
        {
        }

        public override OxySize MeasureText(string text, string fontFamily, double fontSize, double fontWeight) =>
            new((text?.Length ?? 0) * fontSize * 0.6, fontSize * 1.2);

        public override void PushClip(OxyRect clippingRectangle) => _clipCount++;

        public override void PopClip() => _clipCount--;
    }
}
