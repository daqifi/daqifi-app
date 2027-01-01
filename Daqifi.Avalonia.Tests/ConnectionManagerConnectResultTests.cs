using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Pins that <see cref="ConnectionManager.Connect"/> reports the outcome of the device it was
/// given, and not whatever the last connect to finish anywhere in the process happened to leave
/// behind (issue #212).
///
/// <para>
/// <c>ConnectionStatus</c> is one field for the whole process. Every caller used to await
/// <c>Connect(device)</c> and then read it, which is only correct while exactly one connect can be
/// running — and the connection dialog leaves all of its Connect buttons live while an attempt is
/// in flight, so two can be. The value a caller sees after its await is then whichever attempt
/// wrote last, which need not be its own.
/// </para>
///
/// <para>
/// These construct their own <see cref="ConnectionManager"/> — no singleton, no shared state with
/// any other test class, and (per <c>ConnectionManagerSingletonCollection</c>) deliberately outside
/// that collection. Nothing here opens a port or a socket: the devices are
/// <see cref="DroppableTestDevice"/>s that report a connect result without a transport.
/// </para>
/// </summary>
public class ConnectionManagerConnectResultTests
{
    /// <summary>
    /// A manager with its own device list, and no logger subscriptions.
    /// Everything about the connect path itself is production code.
    /// </summary>
    private static ConnectionManager NewManager() =>
        new(() => new List<IChannel>(),
            _ => { });

    /// <summary>
    /// The defect, at the level it lives at. Two connects, one after the other; the first fails and
    /// the second succeeds. The first attempt's own result still says it failed, while the shared
    /// field — the thing every caller used to read after its await — now holds the second device's
    /// outcome.
    /// </summary>
    [Fact]
    public async Task A_failed_connect_stays_failed_after_a_later_connect_succeeds()
    {
        var manager = NewManager();
        var failing = new DroppableTestDevice("SN-FAILS");
        var succeeding = new DroppableTestDevice("SN-WORKS") { PretendConnectSucceeds = true };

        var failedAttempt = await manager.Connect(failing);
        var succeededAttempt = await manager.Connect(succeeding);

        Assert.Same(failing, failedAttempt.Device);
        Assert.False(failedAttempt.IsConnected);
        Assert.Same(succeeding, succeededAttempt.Device);
        Assert.True(succeededAttempt.IsConnected);

        // The device really did not connect — the result is not merely a label.
        Assert.DoesNotContain(failing, manager.ConnectedDevices);
        Assert.Contains(succeeding, manager.ConnectedDevices);

        // And the field a caller used to read now reports Connected, which is true of the second
        // device and false of the first. Reading it after awaiting the first connect is exactly
        // how the dialog came to close on a device that had failed.
        Assert.Equal(DAQiFiConnectionStatus.Connected, manager.ConnectionStatus);
    }

    /// <summary>
    /// The same thing with the two attempts genuinely overlapping: both are inside
    /// <c>device.Connect()</c> at the same moment, and the successful one is released last so its
    /// status is the one left in the shared field. Each caller still gets its own device back.
    /// </summary>
    [Fact]
    public async Task Overlapping_connects_each_come_back_with_their_own_devices_result()
    {
        var manager = NewManager();
        var releaseFailing = new TaskCompletionSource();
        var releaseSucceeding = new TaskCompletionSource();
        var failing = new DroppableTestDevice("SN-FAILS") { ConnectGate = releaseFailing };
        var succeeding = new DroppableTestDevice("SN-WORKS")
        {
            PretendConnectSucceeds = true,
            ConnectGate = releaseSucceeding
        };

        var failingAttempt = manager.Connect(failing);
        var succeedingAttempt = manager.Connect(succeeding);

        // Both are in flight before either is allowed to finish.
        await failing.ConnectEntered.Task;
        await succeeding.ConnectEntered.Task;

        releaseFailing.SetResult();
        var failedResult = await failingAttempt;

        releaseSucceeding.SetResult();
        var succeededResult = await succeedingAttempt;

        Assert.Same(failing, failedResult.Device);
        Assert.False(failedResult.IsConnected);
        Assert.Same(succeeding, succeededResult.Device);
        Assert.True(succeededResult.IsConnected);
    }

    /// <summary>
    /// A device the user already has connected counts as success and always has: they asked for a
    /// connected device and they have one, so the dialog closes rather than painting an error over
    /// a device sitting in the device list.
    /// </summary>
    [Fact]
    public async Task Choosing_to_keep_the_device_already_connected_is_reported_as_connected()
    {
        var manager = NewManager();
        manager.ConnectedDevices.Add(new DroppableTestDevice("SN-DUP") { PretendConnectSucceeds = true });
        manager.DuplicateDeviceHandler = _ => Task.FromResult(DuplicateDeviceAction.KeepExisting);

        var second = new DroppableTestDevice("SN-DUP", ConnectionType.Usb);
        var result = await manager.Connect(second);

        Assert.Equal(DAQiFiConnectionStatus.AlreadyConnected, result.Status);
        Assert.True(result.IsConnected);
        Assert.False(result.WasCancelledByUser);
        Assert.Same(second, result.Device);
    }

    /// <summary>
    /// Dismissing the duplicate-device prompt is the user calling the connect off, and has to be
    /// distinguishable from a failure: telling them "could not connect" blames the hardware for
    /// their own decision, and closing the dialog acts on a connect they declined.
    /// </summary>
    [Fact]
    public async Task Declining_the_duplicate_prompt_is_reported_as_cancelled_not_failed()
    {
        var manager = NewManager();
        manager.ConnectedDevices.Add(new DroppableTestDevice("SN-DUP") { PretendConnectSucceeds = true });
        manager.DuplicateDeviceHandler = _ => Task.FromResult(DuplicateDeviceAction.Cancel);

        var result = await manager.Connect(new DroppableTestDevice("SN-DUP", ConnectionType.Usb));

        Assert.True(result.WasCancelledByUser);
        Assert.False(result.IsConnected);
        Assert.Equal(DAQiFiConnectionStatus.Disconnected, result.Status);
    }

    /// <summary>
    /// Choosing the new device drops the one already connected and then connects the new one, so the
    /// user ends up with exactly the device they picked — and with one entry, not two.
    /// </summary>
    [Fact]
    public async Task Switching_to_the_new_device_replaces_the_one_already_connected()
    {
        var manager = NewManager();
        var existing = new DroppableTestDevice("SN-DUP") { PretendConnectSucceeds = true };
        manager.ConnectedDevices.Add(existing);
        manager.DuplicateDeviceHandler = _ => Task.FromResult(DuplicateDeviceAction.SwitchToNew);

        var replacement = new DroppableTestDevice("SN-DUP", ConnectionType.Usb) { PretendConnectSucceeds = true };
        var result = await manager.Connect(replacement);

        Assert.Equal(DAQiFiConnectionStatus.Connected, result.Status);
        Assert.Same(replacement, result.Device);
        Assert.DoesNotContain(existing, manager.ConnectedDevices);
        Assert.Contains(replacement, manager.ConnectedDevices);
    }

    /// <summary>INV-CON-4: a switch from USB to WiFi that fails leaves the user with the USB connection.</summary>
    [Theory]
    [InlineData(ConnectionType.Usb, true)]
    [InlineData(ConnectionType.Wifi, false)] // the board takes one WiFi connection
    public async Task A_switch_that_fails_keeps_the_old_connection(ConnectionType old, bool keeps)
    {
        var manager = NewManager();
        var existing = new DroppableTestDevice("SN-DUP", old) { PretendConnectSucceeds = true };
        Assert.True((await manager.Connect(existing)).IsConnected);
        manager.DuplicateDeviceHandler = _ => Task.FromResult(DuplicateDeviceAction.SwitchToNew);

        var result = await manager.Connect(new DroppableTestDevice("SN-DUP"));

        Assert.Equal(DAQiFiConnectionStatus.Error, result.Status);
        Assert.Equal(keeps, existing.IsConnected);
        Assert.Equal(keeps ? [existing] : [], manager.ConnectedDevices);
    }

    /// <summary>INV-CON-4: a switch never ends a stream or a recording, whichever link the new connection uses.</summary>
    [Theory]
    [InlineData(ConnectionType.Usb)]
    [InlineData(ConnectionType.Wifi)]
    public async Task A_switch_does_not_end_a_stream(ConnectionType old)
    {
        var manager = NewManager();
        var existing = new DroppableTestDevice("SN-DUP", old) { PretendConnectSucceeds = true };
        Assert.True((await manager.Connect(existing)).IsConnected);
        manager.DuplicateDeviceHandler = _ =>
        {
            existing.IsStreaming = true; // while the question is open
            return Task.FromResult(DuplicateDeviceAction.SwitchToNew);
        };
        var other = new DroppableTestDevice("SN-DUP") { PretendConnectSucceeds = true };

        var result = await manager.Connect(other);

        Assert.Equal(DAQiFiConnectionStatus.AlreadyConnected, result.Status);
        Assert.True(existing.IsStreaming);
        Assert.False(other.IsConnected);
        Assert.Equal([existing], manager.ConnectedDevices);
    }

    /// <summary>The new connection stops any stream of the board while it opens, so none can start then.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stream_cannot_start_during_a_switch(bool works)
    {
        var manager = NewManager();
        var existing = new DroppableTestDevice("SN-DUP", ConnectionType.Usb) { PretendConnectSucceeds = true };
        Assert.True((await manager.Connect(existing)).IsConnected);
        manager.DuplicateDeviceHandler = _ => Task.FromResult(DuplicateDeviceAction.SwitchToNew);
        var other = new DroppableTestDevice("SN-DUP") { PretendConnectSucceeds = works, ConnectGate = new() };

        var switching = manager.Connect(other);
        await other.ConnectEntered.Task;
        var refusal = Assert.Throws<CaptureStartBlockedException>(existing.InitializeStreaming);
        other.ConnectGate.SetResult();
        await switching;

        Assert.Equal("The connection of the device is being changed. Try again in a moment.", refusal.Message);
        Assert.Equal([works ? other : existing], manager.ConnectedDevices);
        existing.TryHoldStarts()!.Dispose(); // free again
    }

    /// <summary>INV-CON-4, should a run be there all the same when the new connection is ready.</summary>
    [Fact]
    public async Task A_stream_that_starts_during_a_switch_goes_on()
    {
        var manager = NewManager();
        var existing = new DroppableTestDevice("SN-DUP", ConnectionType.Usb) { PretendConnectSucceeds = true };
        Assert.True((await manager.Connect(existing)).IsConnected);
        manager.DuplicateDeviceHandler = _ => Task.FromResult(DuplicateDeviceAction.SwitchToNew);
        var other = new DroppableTestDevice("SN-DUP") { PretendConnectSucceeds = true, ConnectGate = new() };

        var switching = manager.Connect(other);
        await other.ConnectEntered.Task;
        existing.IsStreaming = true;
        other.ConnectGate.SetResult();

        Assert.Equal(DAQiFiConnectionStatus.AlreadyConnected, (await switching).Status);
        Assert.True(existing.IsConnected);
        Assert.False(other.IsConnected);
        Assert.Equal([existing], manager.ConnectedDevices);
    }

    /// <summary>INV-CON-4: a new connection that is lost as soon as it is there replaces nothing.</summary>
    [Fact]
    public async Task A_switch_to_a_connection_that_is_lost_at_once_keeps_the_old_one()
    {
        var manager = NewManager();
        var existing = new DroppableTestDevice("SN-DUP", ConnectionType.Usb) { PretendConnectSucceeds = true };
        Assert.True((await manager.Connect(existing)).IsConnected);
        manager.DuplicateDeviceHandler = _ => Task.FromResult(DuplicateDeviceAction.SwitchToNew);

        var result = await manager.Connect(new DroppableTestDevice("SN-DUP") { PretendLostOnceWired = true });

        Assert.Equal(DAQiFiConnectionStatus.Error, result.Status);
        Assert.True(existing.IsConnected);
        Assert.Equal([existing], manager.ConnectedDevices);
    }

    /// <summary>
    /// With no prompt installed — the state the manager is in until the connection dialog sets one —
    /// a duplicate is refused without ever opening the second connection, and reported as
    /// AlreadyConnected rather than as an error: the device the user asked for is in the list.
    /// </summary>
    [Fact]
    public async Task A_duplicate_refused_without_a_prompt_is_reported_as_already_connected()
    {
        var manager = NewManager();
        var existing = new DroppableTestDevice("SN-DUP") { PretendConnectSucceeds = true };
        manager.ConnectedDevices.Add(existing);

        var second = new DroppableTestDevice("SN-DUP", ConnectionType.Usb) { PretendConnectSucceeds = true };
        var result = await manager.Connect(second);

        Assert.Equal(DAQiFiConnectionStatus.AlreadyConnected, result.Status);
        Assert.True(result.IsConnected);

        // Refused before the second transport was opened, and the list still holds only the first.
        Assert.False(second.IsConnected);
        Assert.DoesNotContain(second, manager.ConnectedDevices);
        Assert.Contains(existing, manager.ConnectedDevices);
    }

    /// <summary>
    /// A device whose identity only arrives with the connection — a WiFi unit's serial comes with its
    /// first status message — gets past the pre-connect check and is caught by the one after it. The
    /// connection just opened is closed again, and the outcome is still AlreadyConnected.
    /// </summary>
    [Fact]
    public async Task A_duplicate_only_visible_after_connecting_is_reported_as_already_connected()
    {
        var manager = NewManager();
        var existing = new DroppableTestDevice("SN-LATE") { PretendConnectSucceeds = true };
        manager.ConnectedDevices.Add(existing);

        // Nothing to match on until Connect() returns, so the pre-connect check cannot see this.
        var late = new DroppableTestDevice(string.Empty, ConnectionType.Usb)
        {
            PretendConnectSucceeds = true,
            SerialRevealedOnConnect = "SN-LATE"
        };

        var result = await manager.Connect(late);

        Assert.Equal(DAQiFiConnectionStatus.AlreadyConnected, result.Status);
        Assert.True(result.IsConnected);

        // It really did connect, and was really torn down again rather than left holding a transport.
        Assert.False(late.IsConnected);
        Assert.DoesNotContain(late, manager.ConnectedDevices);
        Assert.Contains(existing, manager.ConnectedDevices);
    }

    /// <summary>
    /// The ordinary case, so the two properties are pinned in both directions: a plain failure is a
    /// failure and not a cancellation.
    /// </summary>
    [Fact]
    public async Task A_device_that_will_not_connect_is_reported_as_failed_not_cancelled()
    {
        var manager = NewManager();

        var result = await manager.Connect(new DroppableTestDevice("SN-NOPE"));

        Assert.False(result.IsConnected);
        Assert.False(result.WasCancelledByUser);
        Assert.Equal(DAQiFiConnectionStatus.Error, result.Status);
    }
}
