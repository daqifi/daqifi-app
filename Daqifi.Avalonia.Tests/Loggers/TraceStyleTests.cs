using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using OxyPlot;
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
}
