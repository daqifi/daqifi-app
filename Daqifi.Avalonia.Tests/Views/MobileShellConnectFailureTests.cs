using System.Net;
using System.Net.Sockets;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Transport;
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
            $"Could not connect to 127.0.0.1:{port} — connection refused. " +
            "Make sure that both devices are on the same WiFi network.",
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
        Assert.Equal(expected, MobileShellViewModel.DescribeConnectFailure(new SocketException((int)code)));
    }

    /// <summary>Core reports an exhausted connect timeout as a <see cref="TimeoutException"/>.</summary>
    [Fact]
    public void A_connect_timeout_is_described_as_no_reply()
    {
        Assert.Equal(
            "no reply (timeout)",
            MobileShellViewModel.DescribeConnectFailure(new TimeoutException("TCP connect timed out after 5s.")));
    }

    [Fact]
    public void A_wrapped_socket_error_is_still_found()
    {
        var wrapped = new IOException("outer", new SocketException((int)SocketError.ConnectionRefused));

        Assert.Equal("connection refused", MobileShellViewModel.DescribeConnectFailure(wrapped));
    }

    [Fact]
    public void A_link_that_drops_during_setup_is_described_as_such()
    {
        Assert.Equal(
            "the connection closed during setup",
            MobileShellViewModel.DescribeConnectFailure(new TransportNotConnectedException("gone")));
    }

    /// <summary>
    /// The A16 check of PR #1191: a port forward with nothing behind it accepts the TCP connect and
    /// closes it at once. Core then reports DeviceNotConnectedException, which read "an unexpected
    /// error occurred". A real listener that accepts and closes plays it here.
    /// </summary>
    [Fact]
    public async Task A_device_that_accepts_and_closes_at_once_says_the_connection_closed()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accept = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    client.Close();
                }
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            _shell.ManualIp = "127.0.0.1";
            _shell.ManualPort = port.ToString();

            await _shell.ManualConnectCommand.ExecuteAsync(null);

            Assert.False(_shell.IsConnected);
            Assert.Equal(
                $"Could not connect to 127.0.0.1:{port} — the connection closed during setup. " +
                "Make sure that both devices are on the same WiFi network.",
                _shell.Status);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await accept;
        }
    }

    [Fact]
    public void An_unknown_error_and_no_error_both_get_a_plain_reason()
    {
        // Never the exception's own text, which is written for a developer (#1177).
        Assert.Equal("an unexpected error occurred", MobileShellViewModel.DescribeConnectFailure(new InvalidOperationException("Something odd")));
        Assert.Equal("no connection was made", MobileShellViewModel.DescribeConnectFailure(null));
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
