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

    [Fact]
    public void The_live_graph_draws_distinct_labels_for_a_2_5_mV_signal()
    {
        var plotter = StreamSmallSignal(new PlotLogger());

        var labels = RenderedAnalogLabels(plotter.PlotModel, out _);

        AssertDistinctWithEqualDecimals(labels);
        Assert.Contains("0.0120", labels);
    }

    /// <summary>
    /// "Y-axis decimals" stays a limit on the label width: with 2, the axis spaces its ticks at least
    /// 0.01 apart rather than rounding ticks 0.0005 apart to the same two-decimal label.
    /// </summary>
    [Fact]
    public void The_live_graph_decimals_setting_widens_the_tick_spacing_instead_of_merging_labels()
    {
        var plotter = StreamSmallSignal(new PlotLogger { Precision = 2 });

        var labels = RenderedAnalogLabels(plotter.PlotModel, out var axis);

        Assert.True(axis.ActualMajorStep >= 0.01, $"step {axis.ActualMajorStep}");
        AssertDistinctWithEqualDecimals(labels);
        Assert.All(labels, l => Assert.True(Decimals(l) <= 2, l));
    }

    private static double SmallSignal(int i) => Low + (High - Low) * (0.5 + 0.5 * Math.Sin(i / 50.0));

    private static PlotLogger StreamSmallSignal(PlotLogger plotter)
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
                Value = SmallSignal(i),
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
    private static List<string> RenderedAnalogLabels(PlotModel model, out Axis axis)
    {
        var svg = SvgExporter.ExportToString(model, 1200, 500, isDocument: false);
        axis = model.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);

        axis.GetTickValues(out var majorLabelValues, out _, out _);
        var analog = axis;
        var expected = majorLabelValues
            .Where(v => v >= analog.ActualMinimum && v <= analog.ActualMaximum)
            .Select(analog.FormatValue)
            .ToList();
        var drawn = SvgText().Matches(svg).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToHashSet();

        Assert.NotEmpty(expected);
        Assert.All(expected, label => Assert.Contains(label, drawn));
        return expected;
    }

    [GeneratedRegex("<text[^>]*>([^<]*)</text>")]
    private static partial Regex SvgText();
}
