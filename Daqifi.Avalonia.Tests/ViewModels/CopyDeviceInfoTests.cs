using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The device drawer's "Copy device info" button: the text it copies is for the drawer's device,
/// and the "Copied" confirmation follows the pattern of "Name saved".
/// </summary>
/// <remarks>
/// In <see cref="ConnectionManagerSingletonCollection"/> because <see cref="DevicesPaneViewModel"/>
/// rebuilds its tiles when <c>ConnectionManager.Instance</c> changes, and a rebuild closes a drawer
/// whose device is not connected: another class registering a device in parallel would close the
/// drawer under these tests. The clipboard write itself is in the view's code-behind and needs a
/// window, so it is not driven here.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public class CopyDeviceInfoTests
{
    private static SerialStreamingDevice Device(string port, string serial) =>
        new(port) { DeviceSerialNo = serial, DeviceVersion = "3.9.1" };

    [Fact]
    public void With_no_drawer_open_there_is_nothing_to_copy()
    {
        using var pane = new DevicesPaneViewModel(shell: null);

        Assert.Null(pane.SelectedDeviceInfoText);
    }

    [Fact]
    public void The_text_is_for_the_drawer_device()
    {
        var device = Device("COM-TEST-COPY-A", "1024");
        using var pane = new DevicesPaneViewModel(shell: null);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        var text = pane.SelectedDeviceInfoText;

        Assert.NotNull(text);
        Assert.Contains("Serial: 0000000000000400" + Environment.NewLine, text);
        Assert.Contains("Firmware: 3.9.1" + Environment.NewLine, text);
        Assert.Contains($"Connection: USB {device.DisplayIdentifier}" + Environment.NewLine, text);
    }

    /// <summary>
    /// "Copied" shows as soon as the copy is done, and goes three seconds after the LAST copy: the
    /// timer of an earlier click must not hide the confirmation of a later one.
    /// </summary>
    [Fact]
    public async Task Copied_shows_at_once_and_goes_after_the_last_copy()
    {
        using var pane = new DevicesPaneViewModel(shell: null);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(Device("COM-TEST-COPY-B", "1")));
        Assert.False(pane.DeviceInfoCopied);

        var first = pane.ShowDeviceInfoCopiedAsync();
        Assert.True(pane.DeviceInfoCopied);
        // The second copy comes well after the first, so its three seconds end well after the
        // first's and the check between the two awaits does not race them.
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        var second = pane.ShowDeviceInfoCopiedAsync();

        await first;
        Assert.True(pane.DeviceInfoCopied);
        await second;
        Assert.False(pane.DeviceInfoCopied);
    }

    /// <summary>"Copied" was about one device, so it goes when the drawer shows another, or closes.</summary>
    [Fact]
    public void Copied_goes_when_the_drawer_moves_to_another_device_or_closes()
    {
        using var pane = new DevicesPaneViewModel(shell: null);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(Device("COM-TEST-COPY-C", "1")));
        _ = pane.ShowDeviceInfoCopiedAsync();

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(Device("COM-TEST-COPY-D", "2")));
        Assert.False(pane.DeviceInfoCopied);

        _ = pane.ShowDeviceInfoCopiedAsync();
        pane.CloseSettingsCommand.Execute(null);
        Assert.False(pane.DeviceInfoCopied);
    }

    /// <summary>
    /// A rebuild re-selects a fresh tile over the same device, which is not a change of device, so
    /// "Copied" stays.
    /// </summary>
    [Fact]
    public void Copied_stays_when_the_drawer_gets_a_fresh_tile_for_the_same_device()
    {
        var device = Device("COM-TEST-COPY-E", "1");
        using var pane = new DevicesPaneViewModel(shell: null);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        _ = pane.ShowDeviceInfoCopiedAsync();

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        Assert.True(pane.DeviceInfoCopied);
    }
}
