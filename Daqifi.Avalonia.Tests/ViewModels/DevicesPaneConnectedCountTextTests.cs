using Daqifi.Desktop;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #772, point 5: the Devices status bar said "1 DEVICES CONNECTED". The count and the noun
/// were two fixed runs of text, so the noun was always plural.
/// </summary>
/// <remarks>
/// In the <c>ConnectionManager</c> singleton collection because the pane reads that singleton's
/// device list when it is built.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public class DevicesPaneConnectedCountTextTests
{
    [Fact]
    public void The_count_reads_correctly_for_zero_one_and_two_devices()
    {
        using var pane = new DevicesPaneViewModel(shell: null);
        pane.Devices.Clear();
        Assert.Equal("0 DEVICES CONNECTED", pane.ConnectedDevicesText);

        pane.Devices.Add(new DeviceTileViewModel(new SerialStreamingDevice("COM-TEST-772-A")));
        Assert.Equal("1 DEVICE CONNECTED", pane.ConnectedDevicesText);

        pane.Devices.Add(new DeviceTileViewModel(new SerialStreamingDevice("COM-TEST-772-B")));
        Assert.Equal("2 DEVICES CONNECTED", pane.ConnectedDevicesText);
    }

    /// <summary>The text is computed, so the view sees a new count only if the pane says it changed.</summary>
    [Fact]
    public void A_change_in_the_device_list_says_the_text_changed()
    {
        using var pane = new DevicesPaneViewModel(shell: null);
        var raised = new List<string?>();
        pane.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        pane.Devices.Add(new DeviceTileViewModel(new SerialStreamingDevice("COM-TEST-772-C")));

        Assert.Contains(nameof(DevicesPaneViewModel.ConnectedDevicesText), raised);
    }
}
