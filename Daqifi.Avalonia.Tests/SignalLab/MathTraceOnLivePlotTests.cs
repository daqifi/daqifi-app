using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.SignalLab;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>A math channel has no <see cref="IChannel"/>, so the live plot hides and removes its trace by its key.</summary>
[Collection(AppHostCollection.Name)]
public sealed class MathTraceOnLivePlotTests
{
    private static readonly SignalKey Key = new("SN-MATH", "M1");
    private readonly PlotLogger _plot;

    public MathTraceOnLivePlotTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _plot = new PlotLogger();
    }

    private IMathTraces Traces => _plot;

    private void Send(double value)
    {
        _plot.Log(new DataSample
        {
            DeviceSerialNo = Key.DeviceSerial, ChannelName = Key.Name, Value = value, IsScaled = true,
            TimestampTicks = DateTime.UtcNow.Ticks,
        });
    }

    [Fact]
    public void A_trace_hides_and_shows()
    {
        Send(1);
        _plot.DrainPendingSamples();
        var trace = _plot.LoggedChannels[(Key.DeviceSerial, Key.Name)];
        Assert.True(trace.IsVisible);

        Traces.Show(Key, false);
        Assert.False(trace.IsVisible);
        Traces.Show(Key, true);
        Assert.True(trace.IsVisible);
    }

    /// <summary>The cursors hold the picture. Before the first sample there is no picture.</summary>
    [Fact]
    public void Cursors_stay_off_until_there_is_a_sample()
    {
        _plot.Cursors.ToggleCommand.Execute(null);
        Assert.False(_plot.Cursors.IsOn);
        Assert.False(_plot.IsPaused);

        Send(1);
        _plot.DrainPendingSamples();
        _plot.Cursors.ToggleCommand.Execute(null);
        Assert.True(_plot.Cursors.IsOn);
        Assert.True(_plot.IsPaused);
    }

    /// <summary>The saved choice arrives before the first value of a stream.</summary>
    [Fact]
    public void A_trace_hidden_before_its_first_value_stays_hidden()
    {
        Traces.Show(Key, false);
        Send(1);
        _plot.DrainPendingSamples();

        Assert.False(_plot.LoggedChannels[(Key.DeviceSerial, Key.Name)].IsVisible);
    }

    [Fact]
    public void A_removed_trace_does_not_come_back_from_the_queue()
    {
        Send(1);
        _plot.DrainPendingSamples();
        Send(2);

        Traces.Remove(Key);
        _plot.DrainPendingSamples();

        Assert.Empty(_plot.LoggedChannels);
        Assert.Empty(_plot.PlotModel.Series);
    }
}
