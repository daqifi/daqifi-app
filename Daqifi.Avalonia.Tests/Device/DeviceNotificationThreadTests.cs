using System.ComponentModel;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>Core reports from its own threads, and bindings read the device and its channels.</summary>
public sealed class DeviceNotificationThreadTests
{
    private readonly TestUiThread _ui = new();
    private readonly List<bool> _raisedOnUiThread = [];

    private void Record(INotifyPropertyChanged source, string property) =>
        source.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == property) { _raisedOnUiThread.Add(_ui.IsCurrent); }
        };

    [Fact]
    public void A_lost_connection_is_announced_on_the_ui_thread_without_a_wait()
    {
        var device = new DroppableTestDevice("SN-1") { UiThread = _ui };
        Record(device, nameof(AbstractStreamingDevice.IsConnected));

        device.ReportCoreStatus(DeviceState.Lost);
        Assert.Empty(_raisedOnUiThread);

        _ui.RunPosted();
        Assert.NotEmpty(_raisedOnUiThread);
        Assert.DoesNotContain(false, _raisedOnUiThread);
    }

    [Fact]
    public void A_channel_change_is_announced_on_the_ui_thread()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1) { UiThread = _ui };
        var channel = device.AddAnalogInput(0, "AI0");
        Record((INotifyPropertyChanged)channel, nameof(IChannel.IsActive));

        device.AddChannel(channel);
        _ui.RunPosted();

        Assert.NotEmpty(_raisedOnUiThread);
        Assert.DoesNotContain(false, _raisedOnUiThread);
    }
}
