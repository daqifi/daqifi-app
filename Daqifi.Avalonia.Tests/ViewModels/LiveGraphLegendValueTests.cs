using System.ComponentModel;
using System.Globalization;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins how the Live Graph legend shows each channel's live value. The value is read on a UI tick
/// while a session streams, never pushed per sample: a sample arrives on the device reader thread,
/// and each notification from there used to cost the UI thread a job (#620).
/// </summary>
public sealed class LiveGraphLegendValueTests : IDisposable
{
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    public LiveGraphLegendValueTests() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

    public void Dispose() => CultureInfo.CurrentCulture = _culture;

    [Fact]
    public async Task The_value_changes_on_the_tick_and_not_on_each_sample()
    {
        var channel = new FakeChannel("AI0", "SN-1");
        var row = new LegendChannelViewModel(channel);
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => { lock (raised) { raised.Add(e.PropertyName); } };
        ((INotifyPropertyChanged)channel).PropertyChanged += (_, e) => { lock (raised) { raised.Add(e.PropertyName); } };

        await Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++)
            {
                channel.ActiveSample = new DataSample { Value = i };
            }
        });

        Assert.Empty(raised);
        Assert.Equal(ChannelValueFormatter.NoValue, row.Value);

        row.RefreshValue();

        Assert.Equal("999.000 V", row.Value);
        Assert.Equal(new string?[] { nameof(LegendChannelViewModel.Value) }, raised);
    }

    [Fact]
    public void A_tick_that_finds_the_same_value_raises_nothing()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ActiveSample = new DataSample { Value = 1.5 } };
        var row = new LegendChannelViewModel(channel);
        var raised = 0;
        row.PropertyChanged += (_, _) => raised++;

        channel.ActiveSample = new DataSample { Value = 1.5 };
        row.RefreshValue();

        Assert.Equal("1.500 V", row.Value);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void The_view_model_tick_refreshes_every_legend_row()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var first = new FakeChannel("AI0", "SN-1", index: 0);
        var second = new FakeChannel("AI1", "SN-1", index: 1);
        shell.LegendChannels.Add(new LegendChannelViewModel(first));
        shell.LegendChannels.Add(new LegendChannelViewModel(second));

        first.ActiveSample = new DataSample { Value = 1 };
        second.ActiveSample = new DataSample { Value = 2 };
        shell.RefreshLegendValues();

        Assert.Equal(new[] { "1.000 V", "2.000 V" }, shell.LegendChannels.Select(r => r.Value));
    }

    [Fact]
    public void The_tick_runs_only_while_a_session_streams()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        Assert.False(shell.IsLegendValueTimerRunning);

        shell.UpdateLegendValueTimer(streaming: true);
        Assert.True(shell.IsLegendValueTimerRunning);

        shell.UpdateLegendValueTimer(streaming: false);
        Assert.False(shell.IsLegendValueTimerRunning);
    }

    /// <summary>
    /// The samples that arrived after the last tick still reach the legend when the session stops,
    /// so it keeps the last value the session saw.
    /// </summary>
    [Fact]
    public void A_stop_reads_the_values_one_last_time()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var channel = new FakeChannel("AI0", "SN-1");
        shell.LegendChannels.Add(new LegendChannelViewModel(channel));
        shell.UpdateLegendValueTimer(streaming: true);

        channel.ActiveSample = new DataSample { Value = 4.25 };
        shell.UpdateLegendValueTimer(streaming: false);

        Assert.Equal("4.250 V", shell.LegendChannels[0].Value);
    }
}
