using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The desktop says that logging is off before it stops the device, so samples still come after that.</summary>
[Collection(AppHostCollection.Name)]
public sealed class AlarmAtStopTests : IDisposable
{
    private readonly RecordingStreamingDevice _device = new("SN-ALARM");
    private readonly DaqifiViewModel _viewModel;
    private readonly SignalLabEngine _engine = new();

    public AlarmAtStopTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService()) { SignalLab = new SignalLabViewModel(_engine) };
        _viewModel.ConnectedDevices.Add(_device);
        _viewModel.ActiveInputChannels.Add(new AnalogChannel(_device, new CoreAnalogChannel(0)) { Name = "AI0" });
    }

    public void Dispose()
    {
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        _viewModel.Dispose();
        _engine.Dispose();
    }

    [Fact]
    public void An_alarm_is_over_when_a_sample_comes_during_the_stop()
    {
        var lab = _viewModel.SignalLab!;
        lab.SetChannels(_viewModel.ActiveInputChannels);
        lab.Alarms.BeginAdd(lab.Signals[0]);
        lab.Alarms.EditLevel = "3";
        lab.Alarms.SaveCommand.Execute(null);
        var alarm = lab.Alarms.Alarms[^1];
        _viewModel.IsLogging = true;
        Send(lab, 1);
        // Each notification of the stop until the app takes no more samples.
        _viewModel.PropertyChanged += (_, _) =>
        {
            if (!_viewModel.IsLogging && LoggingManager.Instance.Active) { Send(lab, 5); }
        };
        _viewModel.IsLogging = false;

        // The worker thread has looked at each sample when it sleeps.
        Assert.True(SpinWait.SpinUntil(() => _engine.IsAsleep, TimeSpan.FromSeconds(10)));
        lab.Alarms.Refresh();
        Assert.True(alarm.IsPast);
    }

    /// <summary>START on the same channels: the desktop tells the lab before the device sends.</summary>
    [Fact]
    public void A_new_run_starts_with_an_empty_picture()
    {
        var lab = _viewModel.SignalLab!;
        lab.SetChannels(_viewModel.ActiveInputChannels);
        lab.IsOpen = true;
        _viewModel.IsLogging = true;
        for (var n = 0; n < 400; n++) { Send(lab, n % 10, 1_000_000 + n * TimeSpan.TicksPerMillisecond); }
        Assert.True(SpinWait.SpinUntil(() => { lab.Refresh(); return lab.Spectrum.HasResult; }, TimeSpan.FromSeconds(10)));
        _viewModel.IsLogging = false;
        // The user looks at the last picture after the stop.
        Assert.True(lab.Spectrum.HasResult);

        var ring = _engine.RingOf(lab.Signals[0].Key);
        _viewModel.IsLogging = true;
        Assert.False(lab.Spectrum.HasResult);
        Assert.Equal(ring.Written, ring.First);
    }

    private void Send(SignalLabViewModel lab, double value) => Send(lab, value, DateTime.UtcNow.Ticks);

    private void Send(SignalLabViewModel lab, double value, long ticks) => lab.Engine.Log(new DataSample
    {
        DeviceSerialNo = _device.DeviceSerialNo, ChannelName = lab.Signals[0].Key.Name, Value = value, TimestampTicks = ticks,
    });
}
