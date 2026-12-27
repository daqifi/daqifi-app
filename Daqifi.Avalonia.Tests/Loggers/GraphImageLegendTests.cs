using Avalonia.Media;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Series;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

public class GraphImageLegendTests
{
    [Fact]
    public void Save_preflight_requires_a_visible_channel_and_rechecks_when_the_picker_returns()
    {
        var model = new PlotModel();
        var live = new LineSeries { Title = "AI0", IsVisible = false };
        model.Series.Add(live);
        model.Series.Add(new LineSeries { Title = "AI0", XAxisKey = PlotLogger.SWEEP_ECHO_AXIS_KEY });

        const string guidance = "Show at least one channel before saving the graph.";
        Assert.Equal(guidance, GraphImageSaver.VisibilityError(model));
        live.IsVisible = true;
        Assert.Null(GraphImageSaver.VisibilityError(model));
        live.IsVisible = false;
        Assert.Equal(guidance, GraphImageSaver.VisibilityError(model));
    }

    [Fact]
    public void Image_labels_only_visible_channels_and_not_a_live_sweep_echo()
    {
        var model = new PlotModel();
        var shown = new LineSeries { Title = "AI0", Color = OxyColors.Coral };
        model.Series.Add(shown);
        model.Series.Add(new LineSeries { Title = "AI0", XAxisKey = PlotLogger.SWEEP_ECHO_AXIS_KEY });
        model.Series.Add(new LineSeries { Title = "AI1", IsVisible = false });

        Assert.Equal(("AI0", shown), Assert.Single(GraphImageSaver.VisibleChannels(model)));
        shown.IsVisible = false;
        Assert.Empty(GraphImageSaver.VisibleChannels(model));
    }

    [Fact]
    public void Same_channel_on_two_boards_is_distinguished_without_renaming_the_viewer_series()
    {
        var model = new PlotModel();
        model.Series.Add(new ChannelLineSeries { Title = "AI0", Tag = ("Left", "AI0"), DeviceLabel = "Kiln rig" });
        model.Series.Add(new ChannelLineSeries { Title = "AI0", Tag = ("Rear", "AI0") });

        Assert.Equal(["AI0 (Kiln rig)", "AI0 (Device Rear)"], GraphImageSaver.VisibleChannels(model).Select(c => c.Label));
        Assert.All(model.Series, s => Assert.Equal("AI0", s.Title));
    }

    [Fact]
    public void Same_channel_on_two_boards_with_one_friendly_name_is_distinguished_by_the_serial()
    {
        var model = new PlotModel();
        model.Series.Add(new ChannelLineSeries { Title = "AI0", Tag = ("SN-Left", "AI0"), DeviceLabel = "Kiln rig" });
        model.Series.Add(new ChannelLineSeries { Title = "AI0", Tag = ("SN-Rear", "AI0"), DeviceLabel = "Kiln rig" });
        model.Series.Add(new ChannelLineSeries { Title = "AI0", Tag = ("Side", "AI0"), DeviceLabel = "Oven" });
        model.Series.Add(new ChannelLineSeries { Title = "AI1", Tag = ("SN-Left", "AI1"), DeviceLabel = "Kiln rig" });

        Assert.Equal(
            ["AI0 (Kiln rig (Left))", "AI0 (Kiln rig (Rear))", "AI0 (Oven)", "AI1"],
            GraphImageSaver.VisibleChannels(model).Select(c => c.Label));
    }

    /// <summary>
    /// #1101: the same input of two boards has one colour, and only the dashes tell the traces apart.
    /// A solid key for both did not.
    /// </summary>
    [Fact]
    public void The_key_of_each_trace_has_its_dashes_and_its_colour()
    {
        var left = new LineSeries { Title = "AI0", Color = OxyColors.Coral };
        var rear = new LineSeries { Title = "AI0", Color = OxyColors.Coral };
        TraceStyles.Apply([("Left", "AI0", left), ("Rear", "AI0", rear)]);

        var solid = GraphImageSaver.LegendKey(left);
        var dashed = GraphImageSaver.LegendKey(rear);

        Assert.Null(solid.StrokeDashArray);
        Assert.NotNull(rear.Dashes);
        Assert.Equal(rear.Dashes, dashed.StrokeDashArray);
        Assert.All([solid, dashed], key =>
        {
            Assert.Equal(left.StrokeThickness, key.StrokeThickness);
            Assert.Equal(Coral, Assert.IsAssignableFrom<ISolidColorBrush>(key.Stroke).Color);
        });
        // The key is long enough to show the whole pattern.
        Assert.True(dashed.Width >= rear.Dashes.Sum() * rear.StrokeThickness);
    }

    private static readonly Color Coral = Color.FromArgb(
        OxyColors.Coral.A, OxyColors.Coral.R, OxyColors.Coral.G, OxyColors.Coral.B);
}
