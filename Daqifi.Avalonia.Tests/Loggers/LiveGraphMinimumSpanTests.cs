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
/// Issue #861: the Live Graph fitted its analog axis to the data with no floor, so an unconnected
/// input that moves between three ADC steps (9.8 mV to 13.4 mV) zoomed the axis to about 4 mV and the
/// noise filled the plot. The axis now shows at least <see cref="AnalogAxis.LIVE_MINIMUM_SPAN"/> while
/// it fits the data, and a user zoom is still free to go below it.
/// </summary>
/// <remarks>On the app-host collection because <see cref="PlotLogger"/>'s <c>AddChannelSeries</c>
/// reads <c>LoggingManager.Instance</c>, as in <see cref="AnalogAxisLabelTests"/>.</remarks>
[Collection(AppHostCollection.Name)]
public class LiveGraphMinimumSpanTests
{
    private const long T0 = 638_000_000_000_000_000;

    /// <summary>The single ADC steps (5 V / 4096) that the unconnected AI0 moved between in the issue.</summary>
    private static readonly double[] QuietSteps = [0.0098, 0.0110, 0.0122, 0.0134];

    public LiveGraphMinimumSpanTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void A_quiet_input_gets_the_minimum_span_centred_on_the_data()
    {
        var axis = AnalogAxisAfterUpdate(Stream(new PlotLogger(), Quiet));

        Assert.Equal(AnalogAxis.LIVE_MINIMUM_SPAN, axis.ActualMaximum - axis.ActualMinimum, 9);
        Assert.Equal((0.0098 + 0.0134) / 2, (axis.ActualMinimum + axis.ActualMaximum) / 2, 9);
        Assert.True(axis.ActualMinimum < 0.0098 && axis.ActualMaximum > 0.0134,
            $"range {axis.ActualMinimum} to {axis.ActualMaximum}");
    }

    [Fact]
    public void A_signal_wider_than_the_floor_fits_the_data_plus_padding_as_before()
    {
        var axis = AnalogAxisAfterUpdate(Stream(new PlotLogger(), i => 2.5 + 2.5 * Math.Sin(i * Math.PI / 50)));

        // OxyPlot's 10 % padding on each side of a 0 V to 5 V signal.
        Assert.Equal(-0.5, axis.ActualMinimum, 6);
        Assert.Equal(5.5, axis.ActualMaximum, 6);
    }

    [Fact]
    public void A_user_zoom_can_go_below_the_floor_and_a_reset_restores_it()
    {
        var plotter = Stream(new PlotLogger(), Quiet);
        var axis = AnalogAxisAfterUpdate(plotter);

        axis.Zoom(0.0095, 0.0137);
        ((IPlotModel)plotter.PlotModel).Update(true);
        Assert.Equal(0.0095, axis.ActualMinimum, 9);
        Assert.Equal(0.0137, axis.ActualMaximum, 9);

        plotter.PlotModel.ResetAllAxes();
        ((IPlotModel)plotter.PlotModel).Update(true);
        Assert.Equal(AnalogAxis.LIVE_MINIMUM_SPAN, axis.ActualMaximum - axis.ActualMinimum, 9);
    }

    /// <summary>The Live Graph's "zoom in Y" button zooms at the centre, from the floored range.</summary>
    [Fact]
    public void Zooming_in_at_the_centre_narrows_the_floored_range()
    {
        var plotter = Stream(new PlotLogger(), Quiet);
        var axis = AnalogAxisAfterUpdate(plotter);
        // A render sets the axis transform that a zoom at the centre works from.
        SvgExporter.ExportToString(plotter.PlotModel, 1200, 500, isDocument: false);

        axis.ZoomAtCenter(1.25);
        ((IPlotModel)plotter.PlotModel).Update(true);

        Assert.Equal(AnalogAxis.LIVE_MINIMUM_SPAN / 1.25, axis.ActualMaximum - axis.ActualMinimum, 6);
    }

    /// <summary>The Logged Data plot is where the user inspects detail, so it keeps fitting the data.</summary>
    [Fact]
    public void The_logged_data_plot_has_no_floor()
    {
        var model = new PlotModelFactory().CreateMainPlotModel();
        var series = new LineSeries
        {
            XAxisKey = PlotModelFactory.TIME_AXIS_KEY,
            YAxisKey = PlotModelFactory.ANALOG_AXIS_KEY
        };
        for (var i = 0; i < 100; i++)
        {
            series.Points.Add(new DataPoint(i * 10.0, Quiet(i)));
        }
        model.Series.Add(series);

        ((IPlotModel)model).Update(true);
        var axis = model.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);

        Assert.True(axis.ActualMaximum - axis.ActualMinimum < 0.01, $"span {axis.ActualMaximum - axis.ActualMinimum}");
    }

    private static double Quiet(int i) => QuietSteps[i % QuietSteps.Length];

    private static Axis AnalogAxisAfterUpdate(PlotLogger plotter)
    {
        ((IPlotModel)plotter.PlotModel).Update(true);
        return plotter.PlotModel.Axes.Single(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY);
    }

    private static PlotLogger Stream(PlotLogger plotter, Func<int, double> value)
    {
        for (var i = 0; i < 300; i++)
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
}
