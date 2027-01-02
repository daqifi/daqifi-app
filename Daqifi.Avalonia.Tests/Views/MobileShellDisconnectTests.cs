using Daqifi.Desktop.Device;
using System.Net;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using DeviceType = Daqifi.Core.Device.DeviceType;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #598: the mobile shell had no Disconnect. The Nyquist accepts one TCP client, so a phone
/// that connected kept the board from the desktop app and every other phone until the app process
/// ended. These tests drive the shell's real <c>DisconnectCommand</c> against the app's device
/// wrapper over a real Core device and a transport that accepts writes and never answers.
/// </summary>
/// <remarks>
/// In the <c>ConnectionManager</c> singleton collection because the shell's adopt step registers
/// the device with <c>ConnectionManager.Instance</c>, and Disconnect must unregister it.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellDisconnectTests : IDisposable
{
    private const int AnalogPorts = 16;
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(10);
    private const string Endpoint = "192.168.4.1";
    /// <summary>A Nyquist 1 serial whose display form ends in E898 (as in DeviceLabelsTests).</summary>
    private const string Serial = "9090539562006014104";

    private readonly CapturingTransport _transport = new();
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new() { ChannelSets = new() };

    public MobileShellDisconnectTests()
    {
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535
        });

        _device = new ShellTestDevice("DAQiFi-TEST");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        // After the sync, which writes the metadata the Core device reports (none, here).
        _device.IpAddress = Endpoint;
        _device.DeviceVersion = "3.9.0";
        _device.DeviceSerialNo = Serial;
        _device.DeviceType = DeviceType.Nyquist1;
    }

    public void Dispose()
    {
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
    }

    [Fact]
    public void Disconnect_can_run_only_while_a_device_is_connected()
    {
        Assert.False(_shell.DisconnectCommand.CanExecute(null));

        _device.AdoptInto(_shell);
        Assert.True(_shell.DisconnectCommand.CanExecute(null));

        _shell.DisconnectCommand.Execute(null);
        Assert.False(_shell.DisconnectCommand.CanExecute(null));
    }

    /// <summary>
    /// The link can drop between the end of the connect and the moment the shell subscribes to the
    /// device. The device reports the loss once, so the shell showed "Connected" until a Disconnect.
    /// </summary>
    [Fact]
    public void A_device_whose_link_dropped_before_the_shell_had_it_is_a_lost_connection()
    {
        _core.Disconnect();
        Assert.False(_device.IsConnected);

        _device.AdoptInto(_shell);

        Assert.False(_shell.IsConnected);
        Assert.StartsWith("Lost connection to Nyquist 1 E898", _shell.Status);
        Assert.DoesNotContain(_device, ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public void The_device_bar_names_the_connected_device_and_is_cleared_by_disconnect()
    {
        _device.AdoptInto(_shell);

        Assert.Equal("Nyquist 1 E898", _shell.ConnectedDeviceName);
        Assert.Equal("FW 3.9.0  •  192.168.4.1", _shell.ConnectedDeviceDetail);

        _shell.DisconnectCommand.Execute(null);

        Assert.Equal("", _shell.ConnectedDeviceName);
        Assert.Equal("", _shell.ConnectedDeviceDetail);
    }

    /// <summary>The lab must not hold the channels of a board that is gone, and must not take the place of the scan.</summary>
    [Fact]
    public void Disconnect_takes_the_channels_out_of_the_signal_lab_and_closes_it()
    {
        _device.AdoptInto(_shell);
        _shell.SignalLab.SetChannels(_device.DataChannels);
        _shell.SignalLab.IsOpen = true;
        Assert.NotEmpty(_shell.SignalLab.Signals);

        _shell.DisconnectCommand.Execute(null);

        Assert.Empty(_shell.SignalLab.Signals);
        Assert.False(_shell.SignalLab.IsOpen);
        Assert.False(_shell.SignalLab.Engine.IsCollecting);
    }

    /// <summary>
    /// Issue #796: a connect by IP names the device "DAQiFi @ &lt;IP&gt;", and the bar showed that
    /// name over the IP, so the IP showed twice and the device's own name never showed.
    /// </summary>
    [Fact]
    public void A_device_connected_by_IP_is_named_by_its_type_and_serial_not_its_address()
    {
        var board = new ShellTestDevice("DAQiFi @ 192.168.4.50")
        {
            IpAddress = "192.168.4.50", DeviceVersion = "3.9.1", DeviceSerialNo = Serial, DeviceType = DeviceType.Nyquist1
        };

        board.AdoptInto(_shell);

        Assert.Equal("Nyquist 1 E898", _shell.ConnectedDeviceName);
        Assert.Equal("FW 3.9.1  •  192.168.4.50", _shell.ConnectedDeviceDetail);
        Assert.StartsWith("Connected: Nyquist 1 E898  •", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// A device that has reported no name and no serial is shown by its address, and the address is
    /// then not repeated on the line under it (#796).
    /// </summary>
    [Fact]
    public void A_device_with_no_name_or_serial_shows_its_address_once()
    {
        var board = new ShellTestDevice("DAQiFi @ 192.168.4.50") { IpAddress = "192.168.4.50", DeviceVersion = "3.9.1" };

        board.AdoptInto(_shell);

        Assert.Equal("192.168.4.50", _shell.ConnectedDeviceName);
        Assert.Equal("FW 3.9.1", _shell.ConnectedDeviceDetail);
    }

    /// <summary>
    /// The friendly name arrives with a status frame, which can come after the connect. The bar
    /// follows it without a reconnect (#796).
    /// </summary>
    [Fact]
    public void A_friendly_name_that_arrives_after_the_connect_reaches_the_device_bar()
    {
        _device.AdoptInto(_shell);

        _device.FriendlyName = "Kiln";

        Assert.Equal("Kiln", _shell.ConnectedDeviceName);
        Assert.Equal("FW 3.9.0  •  192.168.4.1", _shell.ConnectedDeviceDetail);
    }

    [Fact]
    public async Task Disconnect_unregisters_the_device_and_disconnects_it_once()
    {
        _device.AdoptInto(_shell);
        Assert.Contains(_device, ConnectionManager.Instance.ConnectedDevices);

        _shell.DisconnectCommand.Execute(null);

        Assert.False(_shell.IsConnected);
        Assert.True(_shell.ShowDeviceList, "After a disconnect the device list must show again.");
        Assert.False(_shell.ShowChannelSelector);
        Assert.DoesNotContain(_device, ConnectionManager.Instance.ConnectedDevices);
        Assert.Equal("Disconnected from Nyquist 1 E898. Tap Scan to find devices.", _shell.Status);

        await _shell.PendingRelease(Endpoint).WaitAsync(ReleaseTimeout);
        Assert.Equal(1, _device.DisconnectCalls);
    }

    [Fact]
    public async Task Disconnect_while_streaming_stops_the_stream_on_the_device_first()
    {
        _device.AdoptInto(_shell);
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Arrangement: streaming did not start ({_shell.Status}).");
        Assert.True(
            _transport.WaitForSentText("SYSTem:StartStreamData", ReleaseTimeout),
            "Arrangement: the device was never told to stream.");
        _transport.ClearSent();

        _shell.DisconnectCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsConnected);
        // A client that leaves while the board streams leaves the board streaming into a dead
        // socket (daqifi-nyquist-firmware#1072), so the stop must reach the device.
        Assert.True(
            _transport.WaitForSentText("SYSTem:StopStreamData", ReleaseTimeout),
            $"Disconnect did not stop the stream on the device. Sent: {_transport.SentText}");

        await _shell.PendingRelease(Endpoint).WaitAsync(ReleaseTimeout);
        Assert.Equal(1, _device.DisconnectCalls);
    }

    [Fact]
    public void Disconnect_with_nothing_connected_does_nothing()
    {
        var before = _shell.Status;

        _shell.DisconnectCommand.Execute(null);

        Assert.Equal(before, _shell.Status);
        Assert.True(_shell.PendingRelease(Endpoint).IsCompleted);
        Assert.Equal(0, _device.DisconnectCalls);
    }

    /// <summary>
    /// Review on PR #608: board A's close was chained in front of board B's. If A's close hangs,
    /// B's DISCONNECT must still close B at once, or B keeps its only TCP slot while the screen
    /// says it is disconnected.
    /// </summary>
    [Fact]
    public async Task A_slow_close_of_one_board_does_not_hold_up_the_close_of_another()
    {
        using var gate = new ManualResetEventSlim(false);
        var boardA = new ShellTestDevice("Board A") { IpAddress = "192.168.4.10", DisconnectGate = gate };
        var boardB = new ShellTestDevice("Board B") { IpAddress = "192.168.4.20" };
        try
        {
            boardA.AdoptInto(_shell);
            boardB.AdoptInto(_shell);   // replaces A: A's close starts and hangs on the gate
            Assert.True(SpinWait.SpinUntil(() => boardA.DisconnectCalls == 1, ReleaseTimeout),
                "Arrangement: board A's close never started.");

            _shell.DisconnectCommand.Execute(null);

            await _shell.PendingRelease("192.168.4.20").WaitAsync(ReleaseTimeout);
            Assert.Equal(1, boardB.DisconnectCalls);
            Assert.False(_shell.PendingRelease("192.168.4.10").IsCompleted,
                "Arrangement: board A's close was meant to be still running.");
        }
        finally
        {
            gate.Set();
        }

        await _shell.PendingRelease("192.168.4.10").WaitAsync(ReleaseTimeout);
    }

    /// <summary>
    /// The other half of the same review: a connect waits only for a close to the SAME board.
    /// </summary>
    [Fact]
    public async Task A_connect_waits_for_a_close_to_the_same_board_only()
    {
        using var gate = new ManualResetEventSlim(false);
        var boardA = new ShellTestDevice("Board A") { IpAddress = "192.168.4.10", DisconnectGate = gate };
        _shell.ReleaseWaitLimit = TimeSpan.FromSeconds(20);
        try
        {
            boardA.AdoptInto(_shell);
            _shell.DisconnectCommand.Execute(null);   // A's close hangs on the gate

            var toOtherBoard = _shell.WaitForPendingReleaseAsync("192.168.4.20");
            Assert.True(toOtherBoard.IsCompleted, "A connect to board B waited for board A's close.");

            var toSameBoard = _shell.WaitForPendingReleaseAsync("192.168.4.10");
            await Task.Delay(200);
            Assert.False(toSameBoard.IsCompleted, "A reconnect to board A did not wait for A's old socket.");

            gate.Set();
            await toSameBoard.WaitAsync(ReleaseTimeout);
        }
        finally
        {
            gate.Set();
        }
    }

    /// <summary>
    /// Review on PR #764, first half: Back destroys the activity while a connect is still open, so
    /// the connect completes on a shell that is already disposed. The device must be released, not
    /// adopted. Otherwise it stays registered with its transport open, and the newer shell has no
    /// handle to free the board's one client slot.
    /// </summary>
    [Fact]
    public async Task A_device_that_finishes_connecting_after_dispose_is_released()
    {
        var late = new ShellTestDevice("Late board") { IpAddress = "192.168.4.30" };

        _shell.Dispose();
        late.AdoptInto(_shell);

        await _shell.PendingRelease("192.168.4.30").WaitAsync(ReleaseTimeout);
        Assert.Equal(1, late.DisconnectCalls);
        Assert.DoesNotContain(late, ConnectionManager.Instance.ConnectedDevices);
        Assert.False(_shell.IsConnected);
    }

    /// <summary>
    /// The same review, end to end on the USB route, which is the one the reviewer reproduced. The
    /// connector registers its device itself before it returns, so the release must also unregister
    /// it.
    /// </summary>
    [Fact]
    public async Task A_USB_connect_that_completes_after_dispose_releases_and_unregisters_the_device()
    {
        var registeredBefore = MobileUsbConnector.Current;
        var connector = new DelayedUsbConnector();
        var late = new UsbShellDevice();
        MobileUsbConnector.Current = connector;
        try
        {
            var connect = ((IAsyncRelayCommand)_shell.ConnectUsbCommand).ExecuteAsync(null);
            await connector.Called.Task.WaitAsync(ReleaseTimeout);   // the connect is open

            _shell.Dispose();
            ConnectionManager.Instance.RegisterConnectedDevice(late);   // as the real connector does
            connector.Result.SetResult(new UsbConnectResult(late, "connected"));
            await connect.WaitAsync(ReleaseTimeout);

            await _shell.PendingRelease(MobileShellViewModel.UsbEndpoint).WaitAsync(ReleaseTimeout);
            Assert.Equal(1, late.DisconnectCalls);
            Assert.DoesNotContain(late, ConnectionManager.Instance.ConnectedDevices);
            Assert.False(_shell.IsConnected);
        }
        finally
        {
            MobileUsbConnector.Current = registeredBefore;
            ConnectionManager.Instance.UnregisterConnectedDevice(late);
        }
    }

    /// <summary>
    /// A shell disposed before its connect even starts opens nothing: the wait for the previous
    /// close ends after Back, and the connector is never called.
    /// </summary>
    [Fact]
    public async Task A_shell_disposed_during_the_release_wait_does_not_start_a_USB_connect()
    {
        var registeredBefore = MobileUsbConnector.Current;
        var connector = new DelayedUsbConnector();
        using var gate = new ManualResetEventSlim(false);
        var previous = new UsbShellDevice { DisconnectGate = gate };
        MobileUsbConnector.Current = connector;
        _shell.ReleaseWaitLimit = TimeSpan.FromSeconds(20);
        try
        {
            Adopt(_shell, previous);
            _shell.DisconnectCommand.Execute(null);   // the USB close hangs on the gate

            var connect = ((IAsyncRelayCommand)_shell.ConnectUsbCommand).ExecuteAsync(null);
            _shell.Dispose();
            gate.Set();
            await connect.WaitAsync(ReleaseTimeout);

            Assert.False(connector.Called.Task.IsCompleted, "A disposed shell opened a USB connection.");
        }
        finally
        {
            gate.Set();
            MobileUsbConnector.Current = registeredBefore;
        }
    }

    /// <summary>
    /// Review on PR #764, second half: after Back, a NEW shell replaces the disposed one, and the
    /// close the old shell started is still running. A reconnect from the new shell to the same board
    /// must wait for it, or the board refuses the connect because its one client slot is still taken.
    /// A different board still does not wait.
    /// </summary>
    [Fact]
    public async Task A_newer_shell_waits_for_a_close_that_an_older_shell_started()
    {
        using var gate = new ManualResetEventSlim(false);
        var board = new ShellTestDevice("Board") { IpAddress = "192.168.4.40", DisconnectGate = gate };
        using var replacement = new MobileShellViewModel { ReleaseWaitLimit = TimeSpan.FromSeconds(20) };
        try
        {
            board.AdoptInto(_shell);
            _shell.Dispose();   // Back: the close starts and hangs on the gate
            Assert.True(SpinWait.SpinUntil(() => board.DisconnectCalls == 1, ReleaseTimeout),
                "Arrangement: the old shell's close never started.");

            Assert.True(replacement.WaitForPendingReleaseAsync("192.168.4.41").IsCompleted,
                "A connect to another board waited for the old shell's close.");
            var toSameBoard = replacement.WaitForPendingReleaseAsync("192.168.4.40");
            await Task.Delay(200);
            Assert.False(toSameBoard.IsCompleted, "The new shell did not wait for the old shell's close.");

            gate.Set();
            await toSameBoard.WaitAsync(ReleaseTimeout);
        }
        finally
        {
            gate.Set();
        }
    }

    [Theory]
    [InlineData("10.0.0.7", "10.0.0.7")]
    [InlineData(" 10.0.0.7 ", "10.0.0.7")]
    public void A_WiFi_device_is_keyed_by_its_address(string address, string expected) =>
        Assert.Equal(expected, MobileShellViewModel.EndpointKey(new ShellTestDevice("x") { IpAddress = address }));

    [Fact]
    public void Every_USB_device_shares_the_one_OTG_endpoint() =>
        Assert.Equal(MobileShellViewModel.UsbEndpoint, MobileShellViewModel.EndpointKey(new UsbShellDevice()));

    [Fact]
    public void Two_devices_with_no_address_never_share_an_endpoint() =>
        Assert.NotEqual(
            MobileShellViewModel.EndpointKey(new ShellTestDevice("a")),
            MobileShellViewModel.EndpointKey(new ShellTestDevice("b")));

    [Fact]
    public void A_USB_device_bar_says_USB_instead_of_an_address() =>
        Assert.Equal(
            "FW 3.9.0  •  USB",
            MobileShellViewModel.DescribeConnection(new UsbShellDevice { DeviceVersion = "3.9.0", DeviceSerialNo = Serial }));

    [Fact]
    public void A_device_that_reported_nothing_still_reads_as_connected() =>
        Assert.Equal("Connected", MobileShellViewModel.DescribeConnection(new ShellTestDevice("x")));

    /// <summary>
    /// Issue #981: a lost connection said "Tap Scan to reconnect" for every device, but a scan
    /// does not find a device that was connected over USB. The status names the route that does.
    /// </summary>
    [Fact]
    public async Task A_lost_USB_device_says_to_reconnect_over_USB()
    {
        var registeredBefore = MobileUsbConnector.Current;
        var connector = new DelayedUsbConnector();
        var usb = new UsbShellDevice { Connected = true, DeviceSerialNo = Serial, DeviceType = DeviceType.Nyquist1 };
        MobileUsbConnector.Current = connector;
        try
        {
            connector.Result.SetResult(new UsbConnectResult(usb, "connected"));
            await ((IAsyncRelayCommand)_shell.ConnectUsbCommand).ExecuteAsync(null).WaitAsync(ReleaseTimeout);
            Assert.True(_shell.IsConnected, $"Arrangement: the USB connect did not complete ({_shell.Status}).");

            usb.Drop();

            Assert.False(_shell.IsConnected);
            Assert.Equal("Lost connection to Nyquist 1 E898. Tap Connect via USB to reconnect.", _shell.Status);
            // The steps for a new WiFi device are wrong for a user who had a USB device a moment ago.
            Assert.False(_shell.IsFirstUse);
        }
        finally
        {
            MobileUsbConnector.Current = registeredBefore;
            ConnectionManager.Instance.UnregisterConnectedDevice(usb);
        }
    }

    // #1088. Park the first attempt before its socket opens. Check the buttons and
    // direct command execution, including a row which arrived during the wait.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pending_wifi_connect_blocks_every_other_route_until_it_fails(bool manualFirst)
    {
        var port = MobileShellConnectFailureTests.ClosedLoopbackPort();
        var ip = IPAddress.Loopback.ToString();
        _shell.ManualIp = ip;
        _shell.ManualPort = port.ToString();
        var row = new MobileDeviceItem(_shell, new DeviceInfo { IpAddress = IPAddress.Loopback, Port = port }, ip);
        _shell.Devices.Add(row);
        var first = manualFirst ? _shell.ManualConnectCommand : row.ConnectCommand;
        var second = manualFirst ? row.ConnectCommand : _shell.ManualConnectCommand;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingDeviceReleases.Process.Add(ip, release.Task);
        var pending = first.ExecuteAsync(null);
        try
        {
            var progress = _shell.Status;
            Assert.StartsWith("Connecting to", progress, StringComparison.Ordinal);
            Assert.False(second.CanExecute(null));
            Assert.False(_shell.ConnectUsbCommand.CanExecute(null));
            var late = new MobileDeviceItem(_shell, new DeviceInfo { IpAddress = IPAddress.IPv6Loopback, Port = port }, "::1");
            _shell.Devices.Add(late);
            Assert.False(late.ConnectCommand.CanExecute(null));
            await second.ExecuteAsync(null).WaitAsync(ReleaseTimeout);
            await late.ConnectCommand.ExecuteAsync(null).WaitAsync(ReleaseTimeout);
            await _shell.ConnectUsbCommand.ExecuteAsync(null).WaitAsync(ReleaseTimeout);
            Assert.Equal(progress, _shell.Status);
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(ReleaseTimeout);
        }
        Assert.Contains("refused the connection", _shell.Status, StringComparison.Ordinal);
        Assert.True(_shell.ConnectUsbCommand.CanExecute(null));
        Assert.True(_shell.ManualConnectCommand.CanExecute(null));
        Assert.All(_shell.Devices, item => Assert.True(item.ConnectCommand.CanExecute(null)));
        await second.ExecuteAsync(null);
        Assert.Contains("refused the connection", _shell.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pending_USB_connect_blocks_manual_entry_and_cancellation_allows_retry()
    {
        var previous = MobileUsbConnector.Current;
        var connector = new DelayedUsbConnector();
        MobileUsbConnector.Current = connector;
        try
        {
            var pending = _shell.ConnectUsbCommand.ExecuteAsync(null);
            await connector.Called.Task.WaitAsync(ReleaseTimeout);
            Assert.False(_shell.ManualConnectCommand.CanExecute(null));
            _shell.ManualIp = "bad address";
            await _shell.ManualConnectCommand.ExecuteAsync(null);
            Assert.Equal("Connecting via USB…", _shell.Status);
            connector.Result.SetCanceled();
            await pending.WaitAsync(ReleaseTimeout);
            Assert.True(_shell.ManualConnectCommand.CanExecute(null));
            Assert.True(_shell.ConnectUsbCommand.CanExecute(null));
            await _shell.ManualConnectCommand.ExecuteAsync(null);
            Assert.StartsWith("Enter an IP address", _shell.Status, StringComparison.Ordinal);
        }
        finally
        {
            connector.Result.TrySetCanceled();
            MobileUsbConnector.Current = previous;
        }
    }

    [Fact]
    public async Task A_stale_connect_command_cannot_displace_the_active_device()
    {
        _device.AdoptInto(_shell);
        var connected = _shell.Status;
        Assert.False(_shell.ManualConnectCommand.CanExecute(null));
        Assert.False(_shell.ConnectUsbCommand.CanExecute(null));
        await _shell.ManualConnectCommand.ExecuteAsync(null);
        Assert.Equal(connected, _shell.Status);
        Assert.Equal(0, _device.DisconnectCalls);
        _shell.DisconnectCommand.Execute(null);
        Assert.True(_shell.ManualConnectCommand.CanExecute(null));
    }

    private sealed class UsbShellDevice : Daqifi.Desktop.Device.AbstractStreamingDevice
    {
        private int _disconnectCalls;

        public override Daqifi.Desktop.Device.ConnectionType ConnectionType =>
            Daqifi.Desktop.Device.ConnectionType.Usb;

        public int DisconnectCalls => Volatile.Read(ref _disconnectCalls);

        public ManualResetEventSlim? DisconnectGate { get; set; }

        /// <summary>Replaces the Core device's connected state when set.</summary>
        public bool? Connected { get; set; }

        public override bool IsConnected => Connected ?? base.IsConnected;

        /// <summary>The device drops, as Core reports a lost transport.</summary>
        public void Drop()
        {
            Connected = false;
            OnPropertyChanged(nameof(IsConnected));
        }

        public override bool Disconnect()
        {
            Interlocked.Increment(ref _disconnectCalls);
            DisconnectGate?.Wait(TimeSpan.FromSeconds(30));
            return base.Disconnect();
        }

        protected override void SendMessage(IOutboundMessage<string> message)
        {
        }
    }

    /// <summary>
    /// <see cref="ShellTestDevice.AdoptInto"/> for a device that is not a <see cref="ShellTestDevice"/>.
    /// </summary>
    private static void Adopt(MobileShellViewModel shell, Daqifi.Desktop.Device.AbstractStreamingDevice device)
    {
        var adopt = typeof(MobileShellViewModel).GetMethod(
            "AdoptConnectedDevice",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(adopt);
        adopt.Invoke(shell, [device]);
    }

    /// <summary>A USB connector whose connect completes only when the test says so.</summary>
    private sealed class DelayedUsbConnector : IMobileUsbConnector
    {
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<UsbConnectResult> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsDeviceAttached => true;

        public Task<UsbConnectResult> ConnectAsync(Func<TakeOverQuestion, CancellationToken, Task<bool>> askToTakeOver)
        {
            Called.TrySetResult();
            return Result.Task;
        }
    }
}
