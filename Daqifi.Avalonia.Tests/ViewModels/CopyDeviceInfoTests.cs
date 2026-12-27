using Daqifi.Avalonia.Tests.Views;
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
    /// <summary>Only stops a hang: the test moves the clock.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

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
        var clock = new ManualClock();
        using var pane = new DevicesPaneViewModel(shell: null) { Clock = clock };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(Device("COM-TEST-COPY-B", "1")));
        Assert.False(pane.DeviceInfoCopied);

        var first = pane.ShowDeviceInfoCopiedAsync(pane.SelectedDevice);
        Assert.True(pane.DeviceInfoCopied);
        MoveTo(1.5);
        var second = pane.ShowDeviceInfoCopiedAsync(pane.SelectedDevice);

        MoveTo(3);
        await first.WaitAsync(HangGuard);
        Assert.True(pane.DeviceInfoCopied);

        MoveTo(4.4);
        Assert.False(second.IsCompleted, "The text went before its three seconds ended.");
        MoveTo(4.5);
        await second.WaitAsync(HangGuard);
        Assert.False(pane.DeviceInfoCopied);

        void MoveTo(double seconds)
        {
            clock.Advance(TimeSpan.FromSeconds(seconds) - clock.GetElapsedTime(0));
            clock.FireDueTimers();
        }
    }

    /// <summary>"Copied" was about one device, so it goes when the drawer shows another, or closes.</summary>
    [Fact]
    public void Copied_goes_when_the_drawer_moves_to_another_device_or_closes()
    {
        using var pane = new DevicesPaneViewModel(shell: null);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(Device("COM-TEST-COPY-C", "1")));
        _ = pane.ShowDeviceInfoCopiedAsync(pane.SelectedDevice);

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(Device("COM-TEST-COPY-D", "2")));
        Assert.False(pane.DeviceInfoCopied);

        _ = pane.ShowDeviceInfoCopiedAsync(pane.SelectedDevice);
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
        _ = pane.ShowDeviceInfoCopiedAsync(pane.SelectedDevice);

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        Assert.True(pane.DeviceInfoCopied);
    }

    /// <summary>
    /// Review on #717: the clipboard write is asynchronous. If the drawer moves to another device,
    /// or closes, before it ends, its "Copied" must not appear in the drawer that is now showing.
    /// </summary>
    [Fact]
    public void A_copy_that_ends_after_the_drawer_moved_on_shows_no_confirmation()
    {
        var copied = Device("COM-TEST-COPY-F", "1");
        using var pane = new DevicesPaneViewModel(shell: null);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(copied));

        // The write was started on the first device; the drawer now shows another.
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(Device("COM-TEST-COPY-G", "2")));
        _ = pane.ShowDeviceInfoCopiedAsync(copied);
        Assert.False(pane.DeviceInfoCopied);

        // The drawer closed instead.
        pane.CloseSettingsCommand.Execute(null);
        _ = pane.ShowDeviceInfoCopiedAsync(copied);
        Assert.False(pane.DeviceInfoCopied);
    }
}
