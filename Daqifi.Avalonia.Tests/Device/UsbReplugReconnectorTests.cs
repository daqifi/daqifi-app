using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #888: a USB board that dropped is connected again when its cable comes back.
/// </summary>
/// <remarks>
/// Every outside dependency is scripted: the port list, the board that discovery finds on a port,
/// the connect and the clock. The loop's delay never completes, so each test drives the passes
/// itself through <see cref="UsbReplugReconnector.PollOnceAsync"/>, except the one test that checks
/// the loop.
/// </remarks>
public sealed class UsbReplugReconnectorTests
{
    private const string Port = "/dev/cu.usbmodem-test-888";
    private const string Serial = "SN-USB-888-A";

    private readonly List<string> _ports = [];
    private readonly List<IStreamingDevice> _connected = [];
    private readonly List<string> _identified = [];
    private readonly List<IStreamingDevice> _connectAttempts = [];
    private readonly List<IStreamingDevice> _disconnected = [];
    private readonly List<IStreamingDevice> _reconnected = [];
    private int _gaveUp;
    private DateTime _now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The serial number discovery reads on <see cref="Port"/>; null when nothing answers.</summary>
    private string? _boardOnPort = Serial;

    /// <summary>The serial number the connect reads from the device itself; null keeps discovery's.</summary>
    private string? _serialAfterConnect;

    /// <summary>What the next connect reports.</summary>
    private DAQiFiConnectionStatus _connectStatus = DAQiFiConnectionStatus.Connected;

    private UsbReplugReconnector NewReconnector() => new(
        () => _ports.ToList(),
        port =>
        {
            _identified.Add(port);
            return Task.FromResult<IStreamingDevice?>(_boardOnPort is null
                ? null
                : new SerialStreamingDevice(port) { DeviceSerialNo = _boardOnPort });
        },
        device =>
        {
            _connectAttempts.Add(device);
            if (_connectStatus == DAQiFiConnectionStatus.Connected)
            {
                if (_serialAfterConnect is not null)
                {
                    ((SerialStreamingDevice)device).DeviceSerialNo = _serialAfterConnect;
                }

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
        _ => new TaskCompletionSource().Task);

    private void GaveUp() => _gaveUp++;

    private static SerialStreamingDevice DroppedBoard(string serial = Serial, string port = Port) =>
        new(port) { DeviceSerialNo = serial };

    [Fact]
    public async Task The_same_board_on_the_same_port_is_connected_again()
    {
        var reconnector = NewReconnector();
        Assert.True(reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp));

        // The cable is out: the port is gone.
        await reconnector.PollOnceAsync();
        Assert.Empty(_identified);

        // The cable is back.
        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Equal([Port], _identified);
        var device = Assert.Single(_connectAttempts);
        Assert.Equal(Port, ((SerialStreamingDevice)device).PortName);
        Assert.Same(device, Assert.Single(_reconnected));
        Assert.Empty(_disconnected);
        Assert.False(reconnector.IsWatching);
    }

    /// <summary>
    /// Review of PR #894: the user plugs the cable in again at once, before the first pass. The port
    /// was absent when the watch started, and that is enough to count as a replug.
    /// </summary>
    [Fact]
    public async Task A_cable_plugged_in_again_before_the_first_pass_is_connected()
    {
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);

        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Single(_connectAttempts);
        Assert.Single(_reconnected);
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
        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);

        await reconnector.PollOnceAsync();
        await reconnector.PollOnceAsync();

        Assert.Empty(_identified);
        Assert.Empty(_connectAttempts);
        Assert.True(reconnector.IsWatching);
    }

    [Fact]
    public async Task A_cable_that_comes_back_after_the_window_is_not_connected()
    {
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);

        _now += UsbReplugReconnector.Window + TimeSpan.FromSeconds(1);
        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Empty(_connectAttempts);
        Assert.False(reconnector.IsWatching);
        Assert.Equal(1, _gaveUp);
        Assert.Empty(_reconnected);
    }

    /// <summary>
    /// Review of PR #894: a different board on the port is identified first and never connected,
    /// so the connect cannot clear its channels or list it.
    /// </summary>
    [Fact]
    public async Task A_different_board_on_the_port_is_not_connected()
    {
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);

        _boardOnPort = "SN-USB-888-B";
        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Single(_identified);
        Assert.Empty(_connectAttempts);
        Assert.Empty(_disconnected);
        Assert.Empty(_reconnected);
        Assert.False(reconnector.IsWatching);
        Assert.Equal(1, _gaveUp);
    }

    /// <summary>The safety net: a board that reports another serial once connected is not kept.</summary>
    [Fact]
    public async Task A_board_that_reports_another_serial_once_connected_is_disconnected()
    {
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);

        _serialAfterConnect = "SN-USB-888-B";
        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Same(Assert.Single(_connectAttempts), Assert.Single(_disconnected));
        Assert.Empty(_reconnected);
        Assert.False(reconnector.IsWatching);
        Assert.Equal(1, _gaveUp);
    }

    /// <summary>A board that does not answer discovery yet, or does not connect yet, is tried again.</summary>
    [Fact]
    public async Task A_board_that_is_not_ready_is_tried_again_on_the_next_pass()
    {
        var reconnector = NewReconnector();
        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);
        _ports.Add(Port);

        _boardOnPort = null;
        await reconnector.PollOnceAsync();
        Assert.Empty(_connectAttempts);
        Assert.True(reconnector.IsWatching);

        _boardOnPort = Serial;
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
        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);

        var byHand = DroppedBoard(port: "/dev/cu.usbmodem-other");
        _connected.Add(byHand);
        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Empty(_identified);
        Assert.False(reconnector.IsWatching);
        Assert.Same(byHand, Assert.Single(_reconnected));
        Assert.Equal(0, _gaveUp);
    }

    /// <summary>
    /// Issue #903: a second drop of the same board before the first watch ended. The new watch
    /// keeps the callbacks of the first, so the first notice also gets the good news, once.
    /// </summary>
    [Fact]
    public async Task A_second_drop_before_the_first_watch_ended_calls_both_reconnect_callbacks()
    {
        var reconnector = NewReconnector();
        var first = new List<IStreamingDevice>();
        var second = new List<IStreamingDevice>();
        reconnector.Watch(DroppedBoard(), first.Add, GaveUp);
        reconnector.Watch(DroppedBoard(), second.Add, GaveUp);

        _ports.Add(Port);
        await reconnector.PollOnceAsync();
        await reconnector.PollOnceAsync();

        var device = Assert.Single(_connectAttempts);
        Assert.Same(device, Assert.Single(first));
        Assert.Same(device, Assert.Single(second));
        Assert.Equal(0, _gaveUp);
        Assert.False(reconnector.IsWatching);
    }

    /// <summary>Issue #903: the same, when the window ends without the board.</summary>
    [Fact]
    public async Task A_second_drop_before_the_first_watch_ended_calls_both_give_up_callbacks()
    {
        var reconnector = NewReconnector();
        var firstGaveUp = 0;
        var secondGaveUp = 0;
        reconnector.Watch(DroppedBoard(), _reconnected.Add, () => firstGaveUp++);
        reconnector.Watch(DroppedBoard(), _reconnected.Add, () => secondGaveUp++);

        _now += UsbReplugReconnector.Window + TimeSpan.FromSeconds(1);
        await reconnector.PollOnceAsync();
        await reconnector.PollOnceAsync();

        Assert.Equal(1, firstGaveUp);
        Assert.Equal(1, secondGaveUp);
        Assert.Empty(_reconnected);
        Assert.False(reconnector.IsWatching);
    }

    /// <summary>
    /// Review of PR #910: the first watch's connect is still running when the board drops again.
    /// The replaced watch calls nothing when its connect ends. The new watch finds the connected
    /// board on its next pass and calls both callbacks, once each, and nothing gives up.
    /// </summary>
    [Fact]
    public async Task A_connect_that_ends_after_its_watch_was_replaced_reports_through_the_new_watch()
    {
        var connect = new TaskCompletionSource<ConnectionAttemptResult>();
        var calls = new List<string>();
        var reconnector = new UsbReplugReconnector(
            () => _ports.ToList(),
            port => Task.FromResult<IStreamingDevice?>(new SerialStreamingDevice(port) { DeviceSerialNo = Serial }),
            device =>
            {
                _connectAttempts.Add(device);
                return connect.Task;
            },
            _disconnected.Add,
            () => _connected,
            () => _now,
            _ => new TaskCompletionSource().Task);
        reconnector.Watch(DroppedBoard(), _ => calls.Add("first reconnected"), () => calls.Add("first gave up"));

        _ports.Add(Port);
        var pass = reconnector.PollOnceAsync();
        var device = Assert.Single(_connectAttempts);
        Assert.False(pass.IsCompleted);

        reconnector.Watch(DroppedBoard(), _ => calls.Add("second reconnected"), () => calls.Add("second gave up"));
        _connected.Add(device);
        connect.SetResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Connected));
        await pass;
        Assert.Empty(calls);

        // The cable goes out again before the next pass, and the window of the new watch ends.
        _ports.Clear();
        _now += UsbReplugReconnector.Window + TimeSpan.FromSeconds(1);
        await reconnector.PollOnceAsync();

        Assert.Equal(["first reconnected", "second reconnected"], calls);
        Assert.Empty(_disconnected);
        Assert.False(reconnector.IsWatching);
    }

    /// <summary>
    /// Review of PR #910: a watch replaced during its discovery pass does not connect the board.
    /// The new watch decides alone.
    /// </summary>
    [Fact]
    public async Task A_watch_replaced_during_its_discovery_pass_does_not_connect()
    {
        var identify = new TaskCompletionSource<IStreamingDevice?>();
        var reconnector = new UsbReplugReconnector(
            () => _ports.ToList(),
            _ => identify.Task,
            device =>
            {
                _connectAttempts.Add(device);
                return Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Connected));
            },
            _disconnected.Add,
            () => _connected,
            () => _now,
            _ => new TaskCompletionSource().Task);
        var first = new List<IStreamingDevice>();
        reconnector.Watch(DroppedBoard(), first.Add, GaveUp);

        _ports.Add(Port);
        var pass = reconnector.PollOnceAsync();
        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);
        identify.SetResult(new SerialStreamingDevice(Port) { DeviceSerialNo = Serial });
        await pass;

        Assert.Empty(_connectAttempts);
        Assert.Empty(first);
        Assert.Equal(0, _gaveUp);
        Assert.True(reconnector.IsWatching);
    }

    /// <summary>A drop of another board does not take the callbacks of a watch it does not replace.</summary>
    [Fact]
    public async Task A_drop_of_another_board_keeps_its_own_watch()
    {
        var reconnector = NewReconnector();
        var first = new List<IStreamingDevice>();
        var other = new List<IStreamingDevice>();
        reconnector.Watch(DroppedBoard(), first.Add, GaveUp);
        reconnector.Watch(DroppedBoard(serial: "SN-USB-888-B", port: "/dev/cu.usbmodem-other"), other.Add, GaveUp);

        _ports.Add(Port);
        await reconnector.PollOnceAsync();

        Assert.Single(first);
        Assert.Empty(other);
        Assert.True(reconnector.IsWatching);
    }

    /// <summary>A watch whose loop fails tells the caller, so the notice stops promising a reconnect.</summary>
    [Fact]
    public void A_loop_that_fails_tells_the_caller_it_gave_up()
    {
        var reconnector = new UsbReplugReconnector(
            () => throw new IOException("no port list"),
            _ => Task.FromResult<IStreamingDevice?>(null),
            device => Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Connected)),
            _disconnected.Add,
            () => _connected,
            () => _now,
            _ => Task.CompletedTask);

        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);

        Assert.Equal(1, _gaveUp);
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
    /// connects it, and stops. The clock moves one second a read, so a loop that never stops ends
    /// at the window instead of hanging the test run.
    /// </summary>
    [Fact]
    public void The_loop_polls_until_the_board_is_back_then_stops()
    {
        var reads = 0;
        var reconnector = new UsbReplugReconnector(
            () =>
            {
                _now += UsbReplugReconnector.PollInterval;
                return ++reads >= 3 ? [Port] : [];
            },
            port => Task.FromResult<IStreamingDevice?>(new SerialStreamingDevice(port) { DeviceSerialNo = Serial }),
            device => Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Connected)),
            _disconnected.Add,
            () => _connected,
            () => _now,
            _ => Task.CompletedTask);

        reconnector.Watch(DroppedBoard(), _reconnected.Add, GaveUp);

        // One read when the watch starts, then one per pass.
        Assert.Equal(3, reads);
        Assert.Single(_reconnected);
        Assert.False(reconnector.IsWatching);
    }
}
