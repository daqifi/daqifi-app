using System.Net;
using System.Net.Sockets;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device.SerialDevice;
using Xunit;
using DaqifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #593: a failed connect on the phone said "see device log". The phone has no screen that
/// shows the app log, and DEVICE LOGS lists the SD card, so the message sent the user to nothing
/// and dropped the reason. The status must give the reason instead.
/// </summary>
/// <remarks>
/// The end-to-end test connects to a closed port on the loopback address, which refuses at once
/// on every platform. It reaches no device and sends nothing.
/// </remarks>
public sealed class MobileShellConnectFailureTests : IDisposable
{
    private readonly MobileShellViewModel _shell = new();

    public void Dispose() => _shell.Dispose();

    // #1051: IPAddress.TryParse accepts octal and partial IPv4 addresses. A connection
    // attempt changes Status to "Connecting to ..." before it touches the transport.
    [Theory]
    [InlineData("127.0.0.010")]
    [InlineData("127,0,0,1")]
    [InlineData("127.1")]
    [InlineData("127.0.1")]
    [InlineData("2130706433")]
    [InlineData("0x7F.0.0.1")]
    [InlineData("127.0.0.256")]
    [InlineData("127..0.1")]
    [InlineData("")]
    public async Task Invalid_addresses_never_start_a_connection(string address)
    {
        var messages = new List<string>();
        _shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(_shell.Status)) { messages.Add(_shell.Status); }
        };
        _shell.ManualIp = address;
        _shell.ManualPort = ClosedLoopbackPort().ToString();

        await _shell.ManualConnectCommand.ExecuteAsync(null);

        Assert.Equal("Enter an IP address such as 192.168.1.234, without leading zeros.", Assert.Single(messages));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData(" 127.0.0.1 ")]
    [InlineData("::1")]
    [InlineData("0:0:0:0:0:0:0:1")]
    public async Task Valid_addresses_proceed_to_port_validation(string address)
    {
        _shell.ManualIp = address;
        _shell.ManualPort = "65536";

        await _shell.ManualConnectCommand.ExecuteAsync(null);

        Assert.Equal("'65536' is not a valid TCP port.", _shell.Status);
    }

    [Fact]
    public async Task A_refused_manual_connect_says_refused_and_not_see_device_log()
    {
        var port = ClosedLoopbackPort();
        _shell.ManualIp = "127.0.0.1";
        _shell.ManualPort = port.ToString();

        await _shell.ManualConnectCommand.ExecuteAsync(null);

        Assert.False(_shell.IsConnected);
        Assert.Equal(
            $"Could not connect to 127.0.0.1:{port}. The network works, but the address refused the connection. " +
            "The device can still be starting, or it has a different address now. Wait 1 minute, scan again, and connect.",
            _shell.Status);
        Assert.DoesNotContain("log", _shell.Status, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The device keeps the reason that it used to send only to the log.</summary>
    [Fact]
    public void A_failed_connect_keeps_its_reason_on_the_device()
    {
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, ClosedLoopbackPort(), "Refusing");

        Assert.False(device.Connect());

        var socket = Assert.IsType<SocketException>(device.LastConnectError, exactMatch: false);
        Assert.Equal(SocketError.ConnectionRefused, socket.SocketErrorCode);
    }

    [Theory]
    [InlineData(SocketError.ConnectionRefused, "connection refused")]
    [InlineData(SocketError.TimedOut, "no reply (timeout)")]
    [InlineData(SocketError.HostUnreachable, "the address cannot be reached")]
    [InlineData(SocketError.HostDown, "the address cannot be reached")]
    [InlineData(SocketError.NetworkUnreachable, "the network cannot be reached")]
    [InlineData(SocketError.ConnectionReset, "the connection closed during setup")]
    [InlineData(SocketError.ConnectionAborted, "the connection closed during setup")]
    // Any other code: plain words, never the code, which is for a developer (review of PR #1191).
    [InlineData(SocketError.AddressNotAvailable, "a network error occurred")]
    public void A_socket_error_is_described_by_its_code(SocketError code, string expected)
    {
        Assert.Equal(expected, MobileFailureText.DescribeConnectFailure(new SocketException((int)code)));
    }

    /// <summary>Core reports an exhausted connect timeout as a <see cref="TimeoutException"/>.</summary>
    [Fact]
    public void A_connect_timeout_is_described_as_no_reply()
    {
        Assert.Equal(
            "no reply (timeout)",
            MobileFailureText.DescribeConnectFailure(new TimeoutException("TCP connect timed out after 5s.")));
    }

    [Fact]
    public void A_wrapped_socket_error_is_still_found()
    {
        var wrapped = new IOException("outer", new SocketException((int)SocketError.ConnectionRefused));

        Assert.Equal("connection refused", MobileFailureText.DescribeConnectFailure(wrapped));
    }

    [Fact]
    public void A_link_that_drops_during_setup_is_described_as_such()
    {
        Assert.Equal(
            "the connection closed during setup",
            MobileFailureText.DescribeConnectFailure(new TransportNotConnectedException("gone")));
    }

    /// <summary>
    /// The A16 check of PR #1191: a port forward with nothing behind it accepts the TCP connect and
    /// closes it at once. Core then reports DeviceNotConnectedException, which read "an unexpected
    /// error occurred". A real listener that accepts and closes plays it here.
    /// </summary>
    [Fact]
    public async Task A_device_that_accepts_and_closes_at_once_says_close_other_apps_then_switch_it_off_and_on()
    {
        await using var peer = AcceptAndClosePeer.Start();
        _shell.ManualIp = "127.0.0.1";
        _shell.ManualPort = peer.Port.ToString();

        await _shell.ManualConnectCommand.ExecuteAsync(null);

        Assert.False(_shell.IsConnected);
        // The network is good: another app holds the board, or its console stopped answering, as
        // the real mute board on fw 3.9.1 can (#1262, PR #1263 board check). Both steps, in order.
        Assert.Equal(
            $"Could not connect to 127.0.0.1:{peer.Port}. Close other apps that use it, wait 1 minute, " +
            "and connect again. If nobody uses it or records with it, connect over USB or switch it off and on.",
            _shell.Status);
    }

    /// <summary>
    /// #1262: a board whose WiFi console stopped answering accepts the TCP connection and sends
    /// nothing. Both devices are on the same network then, so the status must say to switch the
    /// board off and on instead.
    /// </summary>
    [Fact]
    public async Task A_board_that_accepts_and_does_not_answer_says_switch_it_off_and_on()
    {
        using var board = new SilentLoopbackBoard();
        _shell.ChannelPopulationTimeout = SilentLoopbackBoard.StatusWait;
        _shell.ManualIp = "127.0.0.1";
        _shell.ManualPort = board.Port.ToString();

        await _shell.ManualConnectCommand.ExecuteAsync(null);

        Assert.False(_shell.IsConnected);
        Assert.Equal(
            $"Could not connect to 127.0.0.1:{board.Port}. The device accepted the connection but did " +
            "not answer. Switch the device off and then on, wait 30 s, and connect again.",
            _shell.Status);
    }

    /// <summary>
    /// A board that answers <c>*IDN?</c>, or sends data that the app cannot read, but no status. It
    /// replied over this network, so the status must not say "no reply" and must not send the user to
    /// look at the network.
    /// </summary>
    [Theory]
    [InlineData("DAQiFi,Nyquist1,0,3.9.1")]
    [InlineData("\u0001\u0002\u0003")]
    public async Task A_board_that_answers_but_sends_no_status_does_not_get_network_advice(string reply)
    {
        using var board = new SilentLoopbackBoard(reply);
        _shell.ChannelPopulationTimeout = SilentLoopbackBoard.StatusWaitWithReply;
        _shell.ManualIp = "127.0.0.1";
        _shell.ManualPort = board.Port.ToString();

        await _shell.ManualConnectCommand.ExecuteAsync(null);

        Assert.False(_shell.IsConnected);
        Assert.Equal(
            $"Could not connect to 127.0.0.1:{board.Port}. The device answered but did not send a status " +
            "that the app can read. Connect again. If this occurs again, switch the device off and then " +
            "on, wait 30 s, and connect again.",
            _shell.Status);
    }

    /// <summary>
    /// The tests of a silent board set a short wait. The app sets none, so it waits for Core's 8 s
    /// (<see cref="UsbStreamingDeviceConnectTests"/> spends them).
    /// </summary>
    [Fact]
    public void The_app_leaves_the_wait_for_the_first_status_to_Core()
    {
        Assert.Null(_shell.ChannelPopulationTimeout);
        Assert.Null(new DaqifiStreamingDevice(IPAddress.Loopback, 9760, "WiFi").ChannelPopulationTimeout);
        Assert.Null(new SerialStreamingDevice("COM-TEST-WAIT").ChannelPopulationTimeout);
    }

    /// <summary>
    /// #1190: a found board has a serial number, and the board that accepts the connection does not
    /// confirm it. It can be a different board, so the status says to scan before the off-and-on step.
    /// </summary>
    [Fact]
    public async Task A_found_board_that_accepts_and_does_not_answer_says_scan_again_first()
    {
        using var board = new SilentLoopbackBoard();
        _shell.ChannelPopulationTimeout = SilentLoopbackBoard.StatusWait;
        var info = new DeviceInfo
        {
            Name = "Nq1", SerialNumber = "123", IpAddress = IPAddress.Loopback, Port = board.Port,
        };
        _shell.Devices.Add(new MobileDeviceItem(_shell, info, IPAddress.Loopback.ToString()));

        await _shell.ConnectAsync(Assert.Single(_shell.Devices));

        Assert.False(_shell.IsConnected);
        Assert.Empty(_shell.Devices);
        Assert.Equal(
            "The device accepted the connection but did not confirm its serial number. If a new scan " +
            "finds your device and this occurs again, switch your device off and then on, and wait 30 s. " +
            "Scan again and select your device.",
            _shell.Status);
    }

    /// <summary>
    /// #1223: the close can arrive before or after each step of the connect. When it arrived
    /// before the WiFi device checked that Core was still connected, the connect failed with no
    /// exception, and the status said "no connection was made". Many attempts hit every order.
    /// </summary>
    [Fact]
    public async Task Every_connect_to_a_peer_that_closes_at_once_keeps_the_reason()
    {
        await using var peer = AcceptAndClosePeer.Start();

        for (var attempt = 0; attempt < 50; attempt++)
        {
            var device = new DaqifiStreamingDevice(IPAddress.Loopback, peer.Port, "Closing");

            Assert.False(await Task.Run(device.Connect));
            Assert.Equal(
                "the connection closed during setup",
                MobileFailureText.DescribeConnectFailure(device.LastConnectError));
        }
    }

    [Fact]
    public void An_unknown_error_and_no_error_both_get_a_plain_reason()
    {
        // Never the exception's own text, which is written for a developer (#1177).
        Assert.Equal("an unexpected error occurred", MobileFailureText.DescribeConnectFailure(new InvalidOperationException("Something odd")));
        Assert.Equal("no connection was made", MobileFailureText.DescribeConnectFailure(null));
    }

    /// <summary>
    /// A failed connect by USB gave one text for every cause, "permission denied or transport error
    /// (see device log)". Each cause now has its own, and none points to a log that the phone lacks.
    /// </summary>
    [Fact]
    public void A_failed_USB_connect_gives_the_reason_and_a_next_step()
    {
        var refused = UsbConnectResult.PermissionRefused;
        var timedOut = UsbConnectResult.Failed(new TimeoutException("No status in 8 s."));
        var unknown = UsbConnectResult.Failed(null);

        Assert.StartsWith("Could not connect by USB: the app is not allowed to use the device.", refused.Message, StringComparison.Ordinal);
        Assert.StartsWith(
            $"Could not connect by USB — {MobileFailureText.DescribeConnectFailure(new TimeoutException())}. ",
            timedOut.Message, StringComparison.Ordinal);
        Assert.StartsWith("Could not connect by USB — no connection was made. ", unknown.Message, StringComparison.Ordinal);
        foreach (var result in new[] { refused, timedOut, unknown })
        {
            Assert.Null(result.Device);
            Assert.Contains("Connect via USB", result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("log", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WiFi", result.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The Android head has no unit tests, so this reads its source: no text sends the user to the
    /// device log, and each failure of the connector uses a shared result.
    /// </summary>
    [Fact]
    public void The_android_connector_does_not_point_to_a_device_log()
    {
        var connector = BindingFacts.Source("Daqifi.Avalonia.Android/Usb/AndroidUsbConnector.cs");
        var builder = BindingFacts.Source("Daqifi.Avalonia.Android/Usb/UsbDeviceConnector.cs");

        Assert.DoesNotContain("see device log", connector, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("return UsbConnectResult.PermissionRefused;", builder, StringComparison.Ordinal);
        Assert.Contains("UsbConnectResult.Failed(usbDevice.LastConnectError)", builder, StringComparison.Ordinal);
        Assert.Contains("return UsbConnectResult.Failed(ex);", builder, StringComparison.Ordinal);
    }

    /// <summary>A loopback listener that accepts each connection and closes it at once.</summary>
    private sealed class AcceptAndClosePeer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private Task _accept = Task.CompletedTask;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public static AcceptAndClosePeer Start()
        {
            var peer = new AcceptAndClosePeer();
            peer._listener.Start();
            peer._accept = Task.Run(peer.AcceptLoopAsync);
            return peer;
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    client.Close();
                }
            }
            catch (OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _accept;
            _stop.Dispose();
        }
    }

    internal static int ClosedLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
