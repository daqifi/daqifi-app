using System.Collections.Concurrent;
using System.ComponentModel;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Axes;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1137: on the phone, a tap on a session viewer's legend chip did nothing, so the user could not
/// hide a channel or show one channel of 16. The chips are now the desktop legend's
/// <see cref="LoggedSeriesLegendItem"/>s, and a tap shows or hides the channel's trace.
/// </summary>
public class MobileSessionLegendToggleTests
{
    private readonly LoggedSessionsMobileViewModel _viewer =
        new(() => [], action => { action(); return Task.CompletedTask; });

    private readonly PlotModel _model;

    public MobileSessionLegendToggleTests()
    {
        var factory = new PlotModelFactory();
        _model = factory.CreateMainPlotModel();
        // AI0 is near 0 and AI1 is near 150, so a value axis that fits AI0 alone is easy to see.
        foreach (var (name, offset) in new[] { ("AI0", 0.0), ("AI1", 100.0), ("AI2", 0.5) })
        {
            var (series, item) = factory.CreateChannelSeries(name, "SN1", ChannelType.Analog, "#FF1976D2", _model, null);
            series.ItemsSource = Enumerable.Range(0, 50).Select(i => new DataPoint(i, offset + i)).ToList();
            _model.Series.Add(series);
            _viewer.ViewerChannels.Add(item);
        }

        _viewer.SessionPlotModel = _model;
    }

    private LoggedSeriesLegendItem Chip(string name) => _viewer.ViewerChannels.Single(c => c.ChannelName == name);

    private Axis Axis(string key) => _model.Axes.Single(a => a.Key == key);

    [Fact]
    public void A_tap_hides_the_channel_and_a_second_tap_shows_it_again()
    {
        var chip = Chip("AI1");

        _viewer.ToggleViewerChannelCommand.Execute(chip);

        Assert.False(chip.IsVisible);
        Assert.False(chip.ActualSeries.IsVisible);
        Assert.True(Chip("AI0").ActualSeries.IsVisible);
        Assert.True(_viewer.ViewerAnyChannelHidden);
        Assert.Equal("Show all", _viewer.ViewerAllChannelsLabel);

        _viewer.ToggleViewerChannelCommand.Execute(chip);

        Assert.True(chip.IsVisible);
        Assert.True(chip.ActualSeries.IsVisible);
        Assert.False(_viewer.ViewerAnyChannelHidden);
        Assert.Equal("Hide all", _viewer.ViewerAllChannelsLabel);
    }

    /// <summary>"Hide all" and then one tap shows one channel of many: the fast path on a phone.</summary>
    [Fact]
    public void Hide_all_then_one_tap_shows_that_channel_only()
    {
        _viewer.ToggleAllViewerChannelsCommand.Execute(null);

        Assert.All(_model.Series, series => Assert.False(series.IsVisible));
        Assert.True(_viewer.ViewerAllChannelsHidden);
        Assert.Equal("Show all", _viewer.ViewerAllChannelsLabel);

        _viewer.ToggleViewerChannelCommand.Execute(Chip("AI1"));

        Assert.Equal(["AI1"], _model.Series.Where(s => s.IsVisible).Select(s => s.Title));
        Assert.False(_viewer.ViewerAllChannelsHidden);
    }

    [Fact]
    public void Show_all_brings_back_every_hidden_channel()
    {
        _viewer.ToggleViewerChannelCommand.Execute(Chip("AI0"));
        _viewer.ToggleViewerChannelCommand.Execute(Chip("AI2"));

        _viewer.ToggleAllViewerChannelsCommand.Execute(null);

        Assert.All(_viewer.ViewerChannels, chip => Assert.True(chip.ActualSeries.IsVisible));
        Assert.Equal("Hide all", _viewer.ViewerAllChannelsLabel);
    }

    /// <summary>One channel left must fill the plot, not keep the range of the hidden ones.</summary>
    [Fact]
    public void The_value_axis_fits_the_channels_that_show()
    {
        var analog = Axis(PlotModelFactory.ANALOG_AXIS_KEY);
        ((IPlotModel)_model).Update(true);
        Assert.True(analog.ActualMaximum > 100);

        _viewer.ToggleViewerChannelCommand.Execute(Chip("AI1"));
        ((IPlotModel)_model).Update(true);

        Assert.True(analog.ActualMaximum < 60, $"The axis kept the hidden channel's range: {analog.ActualMaximum}");
    }

    /// <summary>A pinch on the value axis holds its range until a toggle; the time zoom stays.</summary>
    [Fact]
    public void A_toggle_resets_a_zoomed_value_axis_and_keeps_the_time_zoom()
    {
        var analog = Axis(PlotModelFactory.ANALOG_AXIS_KEY);
        var time = Axis(PlotModelFactory.TIME_AXIS_KEY);
        analog.Zoom(120, 130);
        time.Zoom(10, 20);

        _viewer.ToggleViewerChannelCommand.Execute(Chip("AI1"));
        ((IPlotModel)_model).Update(true);

        Assert.True(analog.ActualMinimum < 0 && analog.ActualMaximum is > 49 and < 60,
            $"The value axis kept its zoom: {analog.ActualMinimum} to {analog.ActualMaximum}");
        Assert.Equal(10, time.ActualMinimum);
        Assert.Equal(20, time.ActualMaximum);
    }

    [Fact]
    public void A_toggle_tells_the_view_that_the_chip_states_changed()
    {
        // The constructor starts a load of the session list. In the app it goes on on the UI thread;
        // here it goes on on a pool thread, and can raise events while the asserts read (#1315).
        var raised = new ConcurrentQueue<string?>();
        ((INotifyPropertyChanged)_viewer).PropertyChanged += (_, e) => raised.Enqueue(e.PropertyName);

        _viewer.ToggleViewerChannelCommand.Execute(Chip("AI0"));

        Assert.Contains(nameof(LoggedSessionsMobileViewModel.ViewerAnyChannelHidden), raised);
        Assert.Contains(nameof(LoggedSessionsMobileViewModel.ViewerAllChannelsHidden), raised);
        Assert.Contains(nameof(LoggedSessionsMobileViewModel.ViewerAllChannelsLabel), raised);
    }

    /// <summary>"Hide all" is no use with one channel, and closing the viewer clears the chips.</summary>
    [Fact]
    public void The_all_channels_button_shows_only_for_two_or_more_channels()
    {
        Assert.True(_viewer.ViewerHasManyChannels);

        _viewer.CloseViewerCommand.Execute(null);

        Assert.False(_viewer.ViewerHasManyChannels);
        Assert.False(_viewer.ViewerAllChannelsHidden);

        var factory = new PlotModelFactory();
        var (_, item) = factory.CreateChannelSeries("AI0", "SN1", ChannelType.Analog, "#FF1976D2", factory.CreateMainPlotModel(), null);
        _viewer.ViewerChannels.Add(item);

        Assert.False(_viewer.ViewerHasManyChannels);
    }

    [Fact]
    public void A_missing_chip_changes_nothing()
    {
        _viewer.ToggleViewerChannelCommand.Execute(null);

        Assert.All(_model.Series, series => Assert.True(series.IsVisible));
    }
}
