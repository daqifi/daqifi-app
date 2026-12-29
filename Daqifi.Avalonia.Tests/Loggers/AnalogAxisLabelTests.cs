using System.Net;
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
/// Issue #781, end to end: the analog-axis labels the plots actually DRAW for a small signal, read back
/// from an SVG render of the real models. <see cref="Helpers.AnalogAxisFormatTests"/> pins the
/// arithmetic; these pin that the Logged Data plot (and the mobile session plot, which is built by the
/// same <see cref="PlotModelFactory"/>) and the Live Graph (<see cref="PlotLogger"/>) use it.
/// </summary>
/// <remarks>On the app-host collection because <see cref="PlotLogger"/>'s <c>AddChannelSeries</c>
/// reads <c>LoggingManager.Instance</c>, as in <c>TimeAxisLabelTests</c>.</remarks>
[Collection(AppHostCollection.Name)]
public partial class AnalogAxisLabelTests
{
    private const long T0 = 638_000_000_000_000_000;

    /// <summary>The signal from the issue: one channel that moves between 10.0 mV and 12.5 mV.</summary>
    private const double Low = 0.0100;
    private const double High = 0.0125;

    public AnalogAxisLabelTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void Both_plots_build_their_analog_axis_from_the_one_shared_type()
    {
        var logged = new PlotModelFactory().CreateMainPlotModel().Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);
        var live = new PlotLogger().PlotModel.Axes.Single(a => a.Key == "Analog");

        Assert.IsType<AnalogAxis>(logged);
        Assert.IsType<AnalogAxis>(live);
    }

    [Theory]
    [InlineData("AI0")]
    [InlineData("AI1")]
    public void A_scaled_input_removes_volts_from_the_shared_live_axis_until_clear(string scaledChannel)
    {
        var plotter = new PlotLogger();
        void Add(int i, string name, bool scaled)
        {
            plotter.Log(new DataSample
            {
                ChannelName = name, DeviceName = "Nyquist", DeviceSerialNo = "SN-1",
                Type = ChannelType.Analog, Color = "#FFD32F2F", IsScaled = scaled,
                Value = scaled ? 100 : 1, TimestampTicks = T0 + i * 100_000L
            });
            plotter.DrainPendingSamples();
        }
        string Title() => plotter.PlotModel.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY).Title;

        Add(0, "AI0", false);
        Assert.Equal("Analog (V)", Title());
        Add(1, scaledChannel, true); // Changed during preview or a second, scaled input.
        Assert.Equal("Analog", Title());
        Add(2, "AI0", false);
        Assert.Equal("Analog", Title());
        var svg = SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);
        Assert.Contains(">Analog<", svg);
        Assert.DoesNotContain("Analog (V)", svg);

        plotter.ClearPlot();
        Add(3, "AI0", false);
        Assert.Equal("Analog (V)", Title());
    }

    /// <summary>Scaled values with one unit name it, and two units leave the axis without one.</summary>
    [Fact]
    public void The_axis_has_the_unit_that_all_analog_lines_share()
    {
        var model = new PlotModelFactory().CreateMainPlotModel();
        string Title(params string?[] units)
        {
            PlotModelFactory.LabelAnalogAxis(model, rawCounts: false, units);
            return model.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY).Title;
        }

        Assert.Equal("Analog (V)", Title("V", "V"));
        Assert.Equal("Analog (°C)", Title("°C", "°C"));
        Assert.Equal("Analog", Title("°C", "V"));
        Assert.Equal("Analog", Title(null, "V"));
        Assert.Equal("Analog", Title((string?)null));
    }

    /// <summary>The issue's verification step 2: a logged session with a 2.5 mV range.</summary>
    [Fact]
    public void A_logged_session_with_a_2_5_mV_range_draws_distinct_labels()
    {
        var model = new PlotModelFactory().CreateMainPlotModel();
        var series = new LineSeries
        {
            XAxisKey = PlotModelFactory.TIME_AXIS_KEY,
            YAxisKey = PlotModelFactory.ANALOG_AXIS_KEY
        };
        for (var i = 0; i <= 1000; i++)
        {
            series.Points.Add(new DataPoint(i * 10.0, SmallSignal(i)));
        }

        model.Series.Add(series);

        var labels = RenderedAnalogLabels(model, out var axis);

        AssertDistinctWithEqualDecimals(labels);
        Assert.Equal(0.0005, axis.ActualMajorStep, 12);
        Assert.Contains("0.0120", labels);
        Assert.Contains("0.0125", labels);
    }

    /// <summary>
    /// The Live Graph shows a 2.5 mV signal at its minimum span until the user zooms in (#861), so the
    /// labels are read after a zoom to the signal.
    /// </summary>
    [Fact]
    public void The_live_graph_draws_distinct_labels_for_a_2_5_mV_signal()
    {
        var plotter = StreamSmallSignal(new PlotLogger());
        plotter.PlotModel.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY).Zoom(0.0098, 0.0127);

        var labels = RenderedAnalogLabels(plotter.PlotModel, out _);

        AssertDistinctWithEqualDecimals(labels);
        Assert.Contains("0.0120", labels);
    }

    /// <summary>
    /// "Y-axis decimals" stays a preference on the label width: with 1, a signal that spans two
    /// multiples of 0.1 gets ticks 0.1 apart, rather than ticks 0.02 apart rounded to one decimal.
    /// The signal is wider than the Live Graph's minimum span (#861), so the axis fits it.
    /// </summary>
    [Fact]
    public void The_live_graph_decimals_setting_widens_the_tick_spacing_instead_of_merging_labels()
    {
        var plotter = StreamSignal(new PlotLogger { Precision = 1 }, low: 0.05, high: 0.25);

        var labels = RenderedAnalogLabels(plotter.PlotModel, out var axis);

        Assert.Equal(0.1, axis.ActualMajorStep, 12);
        AssertDistinctWithEqualDecimals(labels);
        Assert.Equal(new[] { "0.1", "0.2" }, labels);
    }

    /// <summary>
    /// Review on #785: zoomed to 0.011-0.013 V with "Y-axis decimals" at 2, a 0.01 V step leaves no
    /// tick in view and the operator loses the scale. The axis falls back to the automatic step and
    /// the decimals it needs.
    /// </summary>
    [Fact]
    public void A_zoom_between_two_multiples_of_the_decimals_step_still_shows_a_scale()
    {
        var plotter = StreamSignal(new PlotLogger { Precision = 2 }, Low, High);
        var analog = plotter.PlotModel.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);
        analog.Zoom(0.011, 0.013);

        var labels = RenderedAnalogLabels(plotter.PlotModel, out var axis);

        Assert.True(axis.ActualMajorStep < 0.01, $"step {axis.ActualMajorStep}");
        Assert.True(labels.Count >= AnalogAxis.MIN_VISIBLE_TICKS, $"labels: {string.Join(", ", labels)}");
        AssertDistinctWithEqualDecimals(labels);
        Assert.Contains("0.0120", labels);
    }

    /// <summary>
    /// Issue #1153: a ±1 V sine pads to -1.2 to 1.2, so the bottom of the range is a tick. Its label
    /// was centred on the bottom edge of the plot and half of it touched the first time label. The
    /// tick keeps its grid line but gets no label, on the Live Graph and on the Logged Data plot.
    /// </summary>
    [Fact]
    public void A_tick_on_the_bottom_edge_gets_no_label_on_either_plot()
    {
        // Sin(i * pi / 50) is exactly 1 at i = 25 and exactly -1 at i = 75.
        static double Sine(int i) => Math.Sin(i * Math.PI / 50);
        var live = StreamValues(new PlotLogger(), Sine).PlotModel;
        var logged = new PlotModelFactory().CreateMainPlotModel();
        var series = new LineSeries
        {
            XAxisKey = PlotModelFactory.TIME_AXIS_KEY,
            YAxisKey = PlotModelFactory.ANALOG_AXIS_KEY
        };
        for (var i = 0; i <= 1000; i++)
        {
            series.Points.Add(new DataPoint(i * 10.0, Sine(i)));
        }
        logged.Series.Add(series);

        foreach (var model in new[] { live, logged })
        {
            // 900 px high, so the step is 0.2 as on the desktop plot in the issue, and -1.2 is a tick.
            var labels = RenderedAnalogLabels(model, out var axis, height: 900);

            Assert.Equal(-1.2, axis.ActualMinimum, 6);
            Assert.Equal(0.2, axis.ActualMajorStep, 12);
            Assert.Equal(string.Empty, axis.FormatValue(axis.ActualMinimum));
            Assert.DoesNotContain("-1.2", labels);
            Assert.Equal("-1.0", labels[0]);
            Assert.Contains("0.0", labels);
            // Only the bottom edge: the label of the top tick stays inside the plot's top margin.
            Assert.Equal("1.2", axis.FormatValue(axis.ActualMaximum));
        }
    }

    private static double SmallSignal(int i) => Signal(i, Low, High);

    private static double Signal(int i, double low, double high) => low + (high - low) * (0.5 + 0.5 * Math.Sin(i / 50.0));

    private static PlotLogger StreamSmallSignal(PlotLogger plotter) => StreamSignal(plotter, Low, High);

    private static PlotLogger StreamSignal(PlotLogger plotter, double low, double high) =>
        StreamValues(plotter, i => Signal(i, low, high));

    private static PlotLogger StreamValues(PlotLogger plotter, Func<int, double> value)
    {
        for (var i = 0; i <= 1000; i++)
        {
            plotter.Log(new DataSample
            {
                ChannelName = "AI0",
                DeviceName = "Nyquist",
                DeviceSerialNo = "SN-1",
                Type = ChannelType.Analog,
                Color = "#FFD32F2F",
                Value = value(i),
                TimestampTicks = T0 + i * 100_000L
            });
        }

        plotter.DrainPendingSamples();
        return plotter;
    }

    private static void AssertDistinctWithEqualDecimals(List<string> labels)
    {
        Assert.Equal(labels.Count, labels.Distinct().Count());
        Assert.Single(labels.Select(Decimals).Distinct());
    }

    private static int Decimals(string label) => label.Contains('.') ? label.Length - label.IndexOf('.') - 1 : 0;

    /// <summary>
    /// Renders <paramref name="model"/> to SVG at a desktop plot size and returns the labels drawn on
    /// the analog axis: every SVG text that the axis's own formatter produces for one of its ticks.
    /// </summary>
    private static List<string> RenderedAnalogLabels(PlotModel model, out Axis axis, int height = 500)
    {
        var svg = SvgExporter.ExportToString(model, 1200, height, isDocument: false);
        axis = model.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);

        axis.GetTickValues(out var majorLabelValues, out _, out _);
        var analog = axis;
        var expected = majorLabelValues
            .Where(v => v >= analog.ActualMinimum && v <= analog.ActualMaximum)
            .Select(analog.FormatValue)
            .Where(label => label.Length > 0) // a tick on the bottom edge has no label (#1153)
            .ToList();
        var drawn = SvgText().Matches(svg).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToHashSet();

        Assert.NotEmpty(expected);
        Assert.All(expected, label => Assert.Contains(label, drawn));
        return expected;
    }

    [GeneratedRegex("<text[^>]*>([^<]*)</text>")]
    private static partial Regex SvgText();
}
