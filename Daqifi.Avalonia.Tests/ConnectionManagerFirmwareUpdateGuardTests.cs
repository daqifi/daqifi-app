using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Google.Protobuf;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Issue #538, the second barrier: <see cref="ConnectionManager.Disconnect"/> and
/// <see cref="ConnectionManager.RebootAsync"/> leave the device of a firmware update alone. The firmware
/// update uses that device's connection until it ends. The drop paths already obeyed
/// <c>DeviceBeingUpdated</c> (issue #738); these two user paths did not, so a click on DISCONNECT
/// or REBOOT during the write disposed the connection and the update failed.
/// </summary>
/// <remarks>
/// These construct their own <see cref="ConnectionManager"/>, so they share no state with the
/// singleton and stay outside <c>ConnectionManagerSingletonCollection</c>. The devices are
/// <see cref="DroppableTestDevice"/>s: no port and no socket opens.
/// </remarks>
public class ConnectionManagerFirmwareUpdateGuardTests
{
    private static ConnectionManager NewManager() =>
        new(() => new List<IChannel>(),
            _ => { });

    private static DroppableTestDevice Connected(ConnectionManager manager, string serial)
    {
        var device = new DroppableTestDevice(serial, ConnectionType.Usb) { RecordSentMessages = true };
        manager.ConnectedDevices.Add(device);
        return device;
    }

    /// <summary>
    /// The update clears <see cref="ConnectionManager.DeviceBeingUpdated"/> in its finally block, on
    /// the UI thread or on another one. The cleanup of a device that did not come back must wait until
    /// that block has ended.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_device_that_did_not_come_back_is_removed_after_the_update_has_ended(bool onUiThread)
    {
        var ui = new TestUiThread();
        var released = new List<IChannel>();
        var manager = new ConnectionManager(() => [], released.Add) { UiThread = ui };
        var device = Connected(manager, "SN-538-F");
        var channel = new FakeChannel("AI0", "SN-538-F");
        device.DataChannels.Add(channel);
        manager.DeviceBeingUpdated = device;

        void EndUpdate() => manager.DeviceBeingUpdated = null;
        if (onUiThread) { ui.Invoke(EndUpdate); } else { EndUpdate(); }
        Assert.Contains(device, manager.ConnectedDevices);
        Assert.Equal(0, device.DisconnectCalls);

        ui.RunPosted();
        Assert.DoesNotContain(device, manager.ConnectedDevices);
        Assert.Equal(1, device.DisconnectCalls);
        Assert.Same(channel, Assert.Single(released));
    }

    /// <summary>
    /// The cleanup releases the channels from the logger, so it must record the selection first.
    /// Otherwise the next connect of the board finds an empty selection (#878).
    /// </summary>
    [Fact]
    public void A_device_that_did_not_come_back_keeps_its_channel_selection_for_the_next_connect()
    {
        const string serial = "SN-538-H";
        var ui = new TestUiThread();
        var channel = new FakeChannel("AI0", serial);
        var subscribed = new List<IChannel> { channel };
        var manager = new ConnectionManager(() => subscribed.ToList(), c => subscribed.Remove(c)) { UiThread = ui };
        var device = Connected(manager, serial);
        device.DataChannels.Add(channel);
        manager.DeviceBeingUpdated = device;

        manager.DeviceBeingUpdated = null;
        ui.RunPosted();

        Assert.DoesNotContain(device, manager.ConnectedDevices);
        Assert.Empty(subscribed);
        Assert.Equal([(channel.Type, channel.Index)], manager.ChannelSets.Recall(serial));
    }

    [Fact]
    public void A_second_update_that_starts_before_the_cleanup_keeps_its_device()
    {
        var ui = new TestUiThread();
        var released = new List<IChannel>();
        var manager = new ConnectionManager(() => [], released.Add) { UiThread = ui };
        var device = Connected(manager, "SN-538-G");
        device.DataChannels.Add(new FakeChannel("AI0", "SN-538-G"));
        manager.DeviceBeingUpdated = device;

        manager.DeviceBeingUpdated = null;
        manager.DeviceBeingUpdated = device;
        ui.RunPosted();

        Assert.Contains(device, manager.ConnectedDevices);
        Assert.Equal(0, device.DisconnectCalls);
        Assert.Empty(released);
    }

    /// <summary>
    /// The board restarts at the end of an update with every channel off, and Core keeps the same
    /// device object, so no connect turns the channels on again. The logger still holds the user's
    /// selection, so the board must get that selection back, and only that.
    /// </summary>
    [Fact]
    public void A_device_that_came_back_gets_its_selected_channels_back()
    {
        const string serial = "SN-UPDATED";
        var ui = new TestUiThread();
        var subscribed = new List<IChannel>();
        var manager = new ConnectionManager(() => subscribed.ToList(), c => subscribed.Remove(c)) { UiThread = ui };
        using var device = new CoreBackedBenchDevice(analogInputs: 4, digitalChannels: 2) { DeviceSerialNo = serial };
        for (var i = 0; i < 4; i++) { device.AddAnalogInput(i, $"AI{i}"); }
        for (var i = 0; i < 2; i++) { device.AddDigitalChannel(i, $"DIO{i}"); }
        manager.ConnectedDevices.Add(device);
        foreach (var channel in device.DataChannels.Where(c => c.Name is "AI0" or "AI2" or "DIO1").ToList())
        {
            device.AddChannel(channel);
            subscribed.Add(channel);
        }

        manager.DeviceBeingUpdated = device;
        device.Core.PopulateChannelsFromStatus(AfterTheRestart(analogInputs: 4, digitalChannels: 2));
        var sentBefore = device.Sent.Count;
        manager.DeviceBeingUpdated = null;
        ui.RunPosted();

        Assert.Equal(["ENAble:VOLTage:DC 5", "DIO:PORt:ENAble 1"], device.Sent.Skip(sentBefore));
        Assert.Equal(["AI0", "AI2", "DIO1"], device.DataChannels.Where(c => c.IsActive).Select(c => c.Name));
        Assert.Equal(3, subscribed.Count);
        Assert.Contains(device, manager.ConnectedDevices);
    }

    /// <summary>
    /// A board with no serial number: only its own channels in the logger are its selection, not
    /// every channel it has. With no selection, nothing is sent.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("SN-NOTHING-SELECTED")]
    public void A_device_that_came_back_with_no_selection_is_sent_nothing(string serial)
    {
        var ui = new TestUiThread();
        var manager = new ConnectionManager(() => [], _ => { }) { UiThread = ui };
        using var device = new CoreBackedBenchDevice(analogInputs: 2) { DeviceSerialNo = serial };
        device.AddAnalogInput(0, "AI0");
        manager.ConnectedDevices.Add(device);

        manager.DeviceBeingUpdated = device;
        manager.DeviceBeingUpdated = null;
        ui.RunPosted();

        Assert.Empty(device.Sent);
    }

    /// <summary>
    /// A restarted board has each pin as an input, and low. The drawer still showed OUTPUT and HIGH.
    /// The pin must stay an input: an output that comes on again without the user is not safe.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_output_pin_of_a_device_that_restarted_shows_as_a_low_input(bool restarted)
    {
        var ui = new TestUiThread();
        var manager = new ConnectionManager(() => [], _ => { }) { UiThread = ui };
        using var device = new CoreBackedBenchDevice(analogInputs: 1, digitalChannels: 2) { DeviceSerialNo = "SN-PINS" };
        var pin = device.AddDigitalChannel(1, "DIO1");
        manager.ConnectedDevices.Add(device);
        pin.IsOutput = true;
        pin.IsDigitalOn = true;
        Assert.Equal(ChannelDirection.Output, pin.Direction);

        manager.DeviceBeingUpdated = device;
        if (restarted)
        {
            var status = AfterTheRestart(analogInputs: 1, digitalChannels: 2);
            status.DigitalPortDir = ByteString.CopyFrom(0xFF, 0xFF); // a set bit is an input
            device.Core.PopulateChannelsFromStatus(status);
        }
        var sentBefore = device.Sent.Count;
        manager.DeviceBeingUpdated = null;
        ui.RunPosted();

        Assert.Equal(!restarted, pin.IsOutput);
        Assert.Equal(!restarted, pin.IsDigitalOn);
        Assert.Empty(device.Sent.Skip(sentBefore));
    }

    /// <summary>The first status of a restarted board: no analog input is on (two mask bytes, as the firmware sends).</summary>
    private static DaqifiOutMessage AfterTheRestart(uint analogInputs, uint digitalChannels) => new()
    {
        AnalogInPortNum = analogInputs,
        AnalogInRes = 65535,
        AnalogInPortEnabled = ByteString.CopyFrom(0, 0),
        DigitalPortNum = digitalChannels,
    };

    [Fact]
    public void Disconnect_leaves_the_device_of_a_firmware_update_connected()
    {
        var manager = NewManager();
        var device = Connected(manager, "SN-538-A");
        manager.DeviceBeingUpdated = device;

        manager.Disconnect(device);

        Assert.Contains(device, manager.ConnectedDevices);
        Assert.Equal(0, device.DisconnectCalls);
    }

    [Fact]
    public async Task Reboot_sends_nothing_to_the_device_of_a_firmware_update()
    {
        var manager = NewManager();
        var device = Connected(manager, "SN-538-B");
        manager.DeviceBeingUpdated = device;

        Assert.False(await manager.RebootAsync(device));

        Assert.Contains(device, manager.ConnectedDevices);
        Assert.Equal(0, device.RebootCalls);
        Assert.Equal(0, device.DisconnectCalls);
    }

    /// <summary>
    /// The guard in the other direction: without an update, the two commands do what they did
    /// before. This also proves that the two tests above can fail — the double does disconnect and
    /// does send the reboot command when nothing stops it.
    /// </summary>
    [Fact]
    public async Task Without_an_update_disconnect_and_reboot_remove_the_device()
    {
        var manager = NewManager();
        var disconnected = Connected(manager, "SN-538-C");
        var rebooted = Connected(manager, "SN-538-D");

        manager.Disconnect(disconnected);
        Assert.True(await manager.RebootAsync(rebooted));

        Assert.DoesNotContain(disconnected, manager.ConnectedDevices);
        Assert.Equal(1, disconnected.DisconnectCalls);
        Assert.DoesNotContain(rebooted, manager.ConnectedDevices);
        Assert.Equal(1, rebooted.RebootCalls);
        Assert.Equal(1, rebooted.DisconnectCalls);
    }

    /// <summary>Only the device being updated is protected. Another device can still go.</summary>
    [Fact]
    public void During_an_update_another_device_can_still_be_disconnected()
    {
        var manager = NewManager();
        var updating = Connected(manager, "SN-538-E");
        var other = Connected(manager, "SN-538-F");
        manager.DeviceBeingUpdated = updating;

        manager.Disconnect(other);

        Assert.DoesNotContain(other, manager.ConnectedDevices);
        Assert.Contains(updating, manager.ConnectedDevices);
    }

    [Fact]
    public void After_the_update_ends_the_device_can_be_disconnected()
    {
        var manager = NewManager();
        var device = Connected(manager, "SN-538-G");
        manager.DeviceBeingUpdated = device;
        manager.Disconnect(device);

        manager.DeviceBeingUpdated = null;
        manager.Disconnect(device);

        Assert.DoesNotContain(device, manager.ConnectedDevices);
        Assert.Equal(1, device.DisconnectCalls);
    }

    /// <summary>
    /// "Switch to the new device" disconnects the old one first. Disconnect now refuses the device
    /// of an update, so without this check the new connection would open beside the one the update
    /// uses. The manager keeps the device of the update and opens nothing.
    /// </summary>
    [Fact]
    public async Task Switching_to_a_duplicate_keeps_the_device_of_a_firmware_update()
    {
        var manager = NewManager();
        var updating = new DroppableTestDevice("SN-538-DUP", ConnectionType.Usb);
        manager.ConnectedDevices.Add(updating);
        manager.DeviceBeingUpdated = updating;
        manager.DuplicateDeviceHandler = _ => Task.FromResult(DuplicateDeviceAction.SwitchToNew);

        var replacement = new DroppableTestDevice("SN-538-DUP", ConnectionType.Wifi) { PretendConnectSucceeds = true };
        var result = await manager.Connect(replacement);

        Assert.Equal(DAQiFiConnectionStatus.AlreadyConnected, result.Status);
        Assert.Contains(updating, manager.ConnectedDevices);
        Assert.DoesNotContain(replacement, manager.ConnectedDevices);
        Assert.False(replacement.IsConnected);
    }
}
