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

        Assert.Equal(("AI0", OxyColors.Coral), Assert.Single(GraphImageSaver.VisibleChannels(model)));
        shown.IsVisible = false;
        Assert.Empty(GraphImageSaver.VisibleChannels(model));
    }

    [Fact]
    public void Same_channel_on_two_boards_is_distinguished_without_renaming_the_viewer_series()
    {
        var model = new PlotModel();
        model.Series.Add(new LineSeries { Title = "AI0", Tag = ("Left", "AI0") });
        model.Series.Add(new LineSeries { Title = "AI0", Tag = ("Rear", "AI0") });

        Assert.Equal(["AI0 (Left)", "AI0 (Rear)"], GraphImageSaver.VisibleChannels(model).Select(c => c.Label));
        Assert.All(model.Series, s => Assert.Equal("AI0", s.Title));
    }
}
