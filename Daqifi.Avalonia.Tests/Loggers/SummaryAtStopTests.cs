using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>The Log Summary after the stream stops, with its Status still on.</summary>
[Collection(AppHostCollection.Name)]
public sealed class SummaryAtStopTests : IDisposable
{
    private readonly ManualClock _clock = new();
    private readonly SummaryLogger _summary;
    private readonly LoggingManager _manager;

    public SummaryAtStopTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _manager = LoggingManager.Instance;
        _manager.Active = false;
        _summary = new SummaryLogger { Clock = _clock, Enabled = true };
        _manager.AddLogger(_summary);
    }

    public void Dispose()
    {
        _manager.Active = false;
        _manager.Loggers.Remove(_summary);
    }

    [Fact]
    public void After_a_stop_the_panel_counts_every_sample_of_the_run()
    {
        var device = new RecordingStreamingDevice("SN-1");
        var channel = new AnalogChannel(device, new Daqifi.Core.Channel.AnalogChannel(0));
        _manager.IsPreview = true; // no session row: the panel does not depend on one
        _manager.Active = true;

        // 1.5 s at 100 Hz: refreshes at 0 s and near 1 s.
        for (var i = 0; i <= 150; i++)
        {
            if (i > 0) { _clock.Advance(TimeSpan.FromMilliseconds(10)); }
            _summary.Log(new DataSample(device, channel, DateTime.UnixEpoch.AddMilliseconds(10 * i), i));
            _summary.Log(new DeviceMessage { DeviceName = device.Name, DeviceSerialNo = "SN-1", DeviceStatus = 0 });
        }

        _manager.Active = false;
        _clock.Advance(TimeSpan.FromSeconds(5));
        _clock.FireDueTimers();
        var shown = Assert.Single(_summary.Devices).Snapshot.TotalSampleCount;

        _summary.ToggleEnabledCommand.Execute(null); // control: Status off publishes what the window holds
        Assert.Equal(151, Assert.Single(_summary.Devices).Snapshot.TotalSampleCount);
        Assert.Equal(151, shown);
    }
}
