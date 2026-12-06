using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #888: a USB board that dropped is connected again when its cable comes back.
/// </summary>
/// <remarks>
/// Every outside dependency is scripted: the port list, the board that answers on a port, the
/// connect and the clock. The loop's delay never completes, so each test drives the passes itself
/// through <see cref="UsbReplugReconnector.PollOnceAsync"/>, except the one test that checks the
/// loop.
/// </remarks>
public sealed class UsbReplugReconnectorTests
{
    private const string Port = "/dev/cu.usbmodem-test-888";
    private const string Serial = "SN-USB-888-A";

    private readonly List<string> _ports = [];
    private readonly List<IStreamingDevice> _connected = [];
    private readonly List<IStreamingDevice> _connectAttempts = [];
    private readonly List<IStreamingDevice> _disconnected = [];
    private readonly List<IStreamingDevice> _reconnected = [];
    private DateTime _now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The serial number of the board that answers on <see cref="Port"/>.</summary>
    private string _boardOnPort = Serial;

    /// <summary>What the next connect reports.</summary>
    private DAQiFiConnectionStatus _connectStatus = DAQiFiConnectionStatus.Connected;

    private UsbReplugReconnector NewReconnector(Func<TimeSpan, Task>? delay = null) => new(
        () => _ports.ToList(),
        port => new SerialStreamingDevice(port),
        device =>
        {
            _connectAttempts.Add(device);
            if (_connectStatus == DAQiFiConnectionStatus.Connected)
            {
                ((SerialStreamingDevice)device).DeviceSerialNo = _boardOnPort;
                _connected.Add(device);
            }

            return Task.FromResult(new ConnectionAttemptResult(device, _connectStatus));
        },
        device =>
        {
            _disconnected.Add(device);
            _connected.Remove(device);
        },
        () => _connected,
        () => _now,
        delay ?? (_ => new TaskCompletionSource().Task));

    private static SerialStreamingDevice DroppedBoard(string serial = Serial, string port = Port) =>
        new(port) { DeviceSerialNo = serial };

    [Fact]
    public async Task The_same_board_on_the_same_port_is_connected_again()
    {
        var reconnector = NewReconnector();
        Assert.True(reconnector.Watch(DroppedBoard(), _reconnected.Add));

        // The cable is out: the port is gone.
        await reconnector.PollOnceAsync();
        Assert.Empty(_connectAttempts);

        // The cable is back.
        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        var device = Assert.Single(_connectAttempts);
        Assert.Equal(Port, ((SerialStreamingDevice)device).PortName);
        Assert.Same(device, Assert.Single(_reconnected));
        Assert.Empty(_disconnected);
        Assert.False(reconnector.IsWatching);
    }

    /// <summary>
    /// A drop with the port still there (Core's five I/O faults under traffic) is not a replug. The
    /// reconnector waits for the port to go and come back.
    /// </summary>
    [Fact]
    public async Task A_port_that_never_went_away_is_not_connected()
    {
        _ports.Add(Port);
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add);

        await reconnector.PollOnceAsync();
        await reconnector.PollOnceAsync();

        Assert.Empty(_connectAttempts);
        Assert.True(reconnector.IsWatching);
    }

    [Fact]
    public async Task A_cable_that_comes_back_after_the_window_is_not_connected()
    {
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add);
        await reconnector.PollOnceAsync();

        _now += UsbReplugReconnector.Window + TimeSpan.FromSeconds(1);
        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Empty(_connectAttempts);
        Assert.False(reconnector.IsWatching);
    }

    /// <summary>
    /// The connect is the only way to read the serial number, so a different board on the port is
    /// found after it connects. It must not stay connected: the user did not ask for it.
    /// </summary>
    [Fact]
    public async Task A_different_board_on_the_port_is_disconnected_again()
    {
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add);
        await reconnector.PollOnceAsync();

        _boardOnPort = "SN-USB-888-B";
        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Same(Assert.Single(_connectAttempts), Assert.Single(_disconnected));
        Assert.Empty(_connected);
        Assert.Empty(_reconnected);
        Assert.False(reconnector.IsWatching);
    }

    /// <summary>A board that is still starting up when its port comes back is tried again.</summary>
    [Fact]
    public async Task A_failed_connect_is_tried_again_on_the_next_pass()
    {
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add);
        await reconnector.PollOnceAsync();
        _ports.Add(Port);

        _connectStatus = DAQiFiConnectionStatus.Error;
        await reconnector.PollOnceAsync();
        Assert.Single(_connectAttempts);
        Assert.Empty(_reconnected);
        Assert.True(reconnector.IsWatching);

        _connectStatus = DAQiFiConnectionStatus.Connected;
        await reconnector.PollOnceAsync();
        Assert.Equal(2, _connectAttempts.Count);
        Assert.Single(_reconnected);
    }

    [Fact]
    public async Task A_board_the_user_connected_again_ends_the_watch()
    {
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add);
        await reconnector.PollOnceAsync();

        _connected.Add(DroppedBoard(port: "/dev/cu.usbmodem-other"));
        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Empty(_connectAttempts);
        Assert.False(reconnector.IsWatching);
    }

    [Fact]
    public void A_device_that_cannot_be_found_again_is_not_watched()
    {
        var reconnector = NewReconnector();

        Assert.False(reconnector.Watch(DroppedBoard(serial: string.Empty), _reconnected.Add));
        Assert.False(reconnector.Watch(new RecordingStreamingDevice(Serial), _reconnected.Add));
        Assert.False(reconnector.IsWatching);
    }

    /// <summary>
    /// The loop itself, with a delay that completes at once: it polls until the board is back,
    /// connects it, and stops. The clock moves one second a pass, so a loop that never stops ends
    /// at the window instead of hanging the test run.
    /// </summary>
    [Fact]
    public void The_loop_polls_until_the_board_is_back_then_stops()
    {
        var passes = 0;
        var reconnector = new UsbReplugReconnector(
            () =>
            {
                _now += UsbReplugReconnector.PollInterval;
                return ++passes >= 3 ? [Port] : [];
            },
            port => new SerialStreamingDevice(port),
            device =>
            {
                ((SerialStreamingDevice)device).DeviceSerialNo = Serial;
                return Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Connected));
            },
            _disconnected.Add,
            () => _connected,
            () => _now,
            _ => Task.CompletedTask);

        reconnector.Watch(DroppedBoard(), _reconnected.Add);

        Assert.Equal(3, passes);
        Assert.Single(_reconnected);
        Assert.False(reconnector.IsWatching);
    }
}
