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
/// Issue #872: the rotated "Analog (V)" title touched the analog tick labels on the Live Graph and ran
/// into the label <c>0.010</c> on Logged Data. These render the real models through a render context
/// that records where each text goes, and measure the gap between the title and the widest label.
/// </summary>
/// <remarks>On the app-host collection because <see cref="PlotLogger"/>'s <c>AddChannelSeries</c>
/// reads <c>LoggingManager.Instance</c>, as in <see cref="AnalogAxisLabelTests"/>.</remarks>
[Collection(AppHostCollection.Name)]
public class AnalogAxisTitleGapTests
{
    private const long T0 = 638_000_000_000_000_000;

    /// <summary>The ADC steps (5 V / 4096) an unconnected AI0 moved between in the issue, about 0.011 V.</summary>
    private static readonly double[] QuietSteps = [0.0098, 0.0110, 0.0122, 0.0110, 0.0134];

    public AnalogAxisTitleGapTests() => Daqifi.Desktop.App.InitializeMobile();

    public static TheoryData<string, int, int> Cases => new()
    {
        // The plot at the default 1440 x 900 window, and at the 720 px minimum window.
        { "quiet", 1200, 500 },
        { "quiet", 560, 300 },
        { "0-3V", 1200, 500 },
        { "0-3V", 560, 300 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Logged_data_keeps_a_gap_between_the_title_and_the_labels(string signal, int width, int height)
    {
        var model = new PlotModelFactory().CreateMainPlotModel();
        var series = new LineSeries
        {
            XAxisKey = PlotModelFactory.TIME_AXIS_KEY,
            YAxisKey = PlotModelFactory.ANALOG_AXIS_KEY
        };
        for (var i = 0; i < 500; i++)
        {
            series.Points.Add(new DataPoint(i * 10.0, Value(signal, i)));
        }

        model.Series.Add(series);

        AssertTitleGap(model, PlotModelFactory.ANALOG_AXIS_TITLE, width, height);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_live_graph_keeps_a_gap_between_the_title_and_the_labels(string signal, int width, int height)
    {
        var plotter = new PlotLogger();
        for (var i = 0; i < 500; i++)
        {
            plotter.Log(new DataSample
            {
                ChannelName = "AI0",
                DeviceName = "Nyquist",
                DeviceSerialNo = "SN-1",
                Type = ChannelType.Analog,
                Color = "#FFD32F2F",
                Value = Value(signal, i),
                TimestampTicks = T0 + i * 100_000L
            });
        }

        plotter.DrainPendingSamples();

        AssertTitleGap(plotter.PlotModel, "Analog (V)", width, height);
    }

    private static double Value(string signal, int i) => signal == "quiet"
        ? QuietSteps[i % QuietSteps.Length]
        : 1.5 + 1.5 * Math.Sin(i / 20.0);

    /// <summary>
    /// Renders <paramref name="model"/> and asserts that the right edge of the rotated title is at
    /// least <see cref="AnalogAxis.TITLE_GAP"/> left of the left edge of every analog tick label.
    /// </summary>
    private static void AssertTitleGap(PlotModel model, string title, int width, int height)
    {
        var rc = new RecordingRenderContext();
        ((IPlotModel)model).Update(true);
        ((IPlotModel)model).Render(rc, new OxyRect(0, 0, width, height));

        var titleText = Assert.Single(rc.Texts, t => t.Text == title);
        Assert.Equal(-90, titleText.Rotate);
        // Rotated -90 about its top-centre anchor, the title's text height extends to the right of it.
        var titleRight = titleText.Point.X + rc.MeasureText(title, string.Empty, titleText.FontSize, 0).Height;

        var labels = rc.Texts
            .Where(t => t.Rotate == 0 && t.HorizontalAlignment == HorizontalAlignment.Right && t.Point.X < titleRight + 100)
            .ToList();
        Assert.NotEmpty(labels);
        var labelsLeft = labels.Min(t => t.Point.X - rc.MeasureText(t.Text, string.Empty, t.FontSize, 0).Width);

        Assert.True(labelsLeft - titleRight >= AnalogAxis.TITLE_GAP - 1e-9,
            $"gap {labelsLeft - titleRight:F1} px between the title and the labels " +
            $"{string.Join(", ", labels.Select(t => t.Text))}");
    }

    private sealed record DrawnText(
        ScreenPoint Point, string Text, double FontSize, double Rotate, HorizontalAlignment HorizontalAlignment);

    /// <summary>
    /// Records each text and measures every character as 0.6 em wide and 1.2 em high, so the layout
    /// OxyPlot computes from the measurements can be checked exactly.
    /// </summary>
    private sealed class RecordingRenderContext : RenderContextBase
    {
        private int _clipCount;

        public List<DrawnText> Texts { get; } = [];

        public override int ClipCount => _clipCount;

        public override void DrawLine(IList<ScreenPoint> points, OxyColor stroke, double thickness,
            EdgeRenderingMode edgeRenderingMode, double[] dashArray, LineJoin lineJoin)
        {
        }

        public override void DrawPolygon(IList<ScreenPoint> points, OxyColor fill, OxyColor stroke, double thickness,
            EdgeRenderingMode edgeRenderingMode, double[] dashArray, LineJoin lineJoin)
        {
        }

        public override void DrawText(ScreenPoint p, string text, OxyColor fill, string fontFamily, double fontSize,
            double fontWeight, double rotation, HorizontalAlignment horizontalAlignment,
            VerticalAlignment verticalAlignment, OxySize? maxSize) =>
            Texts.Add(new DrawnText(p, text, fontSize, rotation, horizontalAlignment));

        public override OxySize MeasureText(string text, string fontFamily, double fontSize, double fontWeight) =>
            string.IsNullOrEmpty(text) ? OxySize.Empty : new OxySize(text.Length * fontSize * 0.6, fontSize * 1.2);

        public override void PushClip(OxyRect clippingRectangle) => _clipCount++;

        public override void PopClip() => _clipCount--;
    }
}
