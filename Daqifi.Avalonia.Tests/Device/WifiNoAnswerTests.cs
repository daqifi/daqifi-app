using System.Net;
using System.Net.Sockets;
using ChannelPopulationTimeoutException = Daqifi.Core.Device.ChannelPopulationTimeoutException;
using Daqifi.Desktop.Device.WiFiDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// #1262: a board whose WiFi console stopped answering accepts the TCP connection and then sends
/// nothing. The app must tell that from a board it cannot reach, because the two need different
/// steps from the user. Each row runs the real WiFi connect against a loopback port.
/// </summary>
public sealed class WifiNoAnswerTests
{
    [Fact]
    public async Task A_board_that_accepts_and_sends_nothing_did_not_answer()
    {
        using var board = new SilentLoopbackBoard();
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, board.Port, "Mute board")
        {
            ChannelPopulationTimeout = SilentLoopbackBoard.StatusWait,
        };

        Assert.False(await Task.Run(device.Connect));

        Assert.True(device.LastConnectOpenedLink);
        Assert.IsAssignableFrom<TimeoutException>(device.LastConnectError);
        Assert.True(WifiNoAnswer.IsConnectFailure(device));
        Assert.False(WifiNoAnswer.ClosedAtOnce(device));
    }

    /// <summary>
    /// A board that answers <c>*IDN?</c> but sends no status is not silent, and nor is one that
    /// sends lines that cannot be read. Core says so in its timeout, and the app then says that the
    /// board answered.
    /// </summary>
    [Theory]
    [InlineData("DAQiFi,Nyquist1,0,3.9.1", true)]
    [InlineData("\u0001\u0002\u0003", false)]
    public async Task A_board_that_sends_something_but_no_status_is_not_a_board_that_did_not_answer(
        string identityReply, bool readable)
    {
        using var board = new SilentLoopbackBoard(identityReply);
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, board.Port, "Talking board")
        {
            ChannelPopulationTimeout = SilentLoopbackBoard.StatusWaitWithReply,
        };

        Assert.False(await Task.Run(device.Connect));

        Assert.True(device.LastConnectOpenedLink);
        var timeout = Assert.IsType<ChannelPopulationTimeoutException>(device.LastConnectError);
        Assert.Contains($"within {SilentLoopbackBoard.StatusWaitWithReply.TotalSeconds:0.#}s.", timeout.Message, StringComparison.Ordinal);
        Assert.Equal(readable, timeout.IsDeviceResponding);
        Assert.Equal(readable ? 0 : 1, timeout.UnreadableResponseLines);
        Assert.False(WifiNoAnswer.IsConnectFailure(device));
        Assert.NotNull(WifiNoAnswer.AnsweredProblem(timeout));
    }

    /// <summary>An error reply during the setup also comes from a board that the network reaches.</summary>
    [Fact]
    public void Only_an_error_that_needs_an_answer_from_the_board_says_that_it_answered()
    {
        const string refusal = "-200,\"Execution error\"";
        Assert.Equal("The device returned an error during setup.", WifiNoAnswer.AnsweredProblem(
            new Daqifi.Core.Device.ScpiInitializationErrorException("init", [refusal], refusal)));
        Assert.Null(WifiNoAnswer.AnsweredProblem(new ChannelPopulationTimeoutException("nothing came back")));
        Assert.Null(WifiNoAnswer.AnsweredProblem(new TimeoutException("no reply")));
        Assert.Null(WifiNoAnswer.AnsweredProblem(null));
    }

    [Fact]
    public async Task A_board_that_refuses_the_connection_is_not_a_board_that_did_not_answer()
    {
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, ClosedLoopbackPort(), "Refusing board");

        Assert.False(await Task.Run(device.Connect));

        Assert.False(device.LastConnectOpenedLink);
        Assert.False(WifiNoAnswer.IsConnectFailure(device));
        Assert.False(WifiNoAnswer.ClosedAtOnce(device));
    }

    /// <summary>
    /// A board whose one client slot is taken accepts and resets at once (firmware #452). That is
    /// "close the other app", not "switch it off and on".
    /// </summary>
    [Fact]
    public async Task A_board_that_accepts_and_closes_at_once_is_not_a_board_that_did_not_answer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var closer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
        });
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, port, "Busy board");

        Assert.False(await Task.Run(device.Connect));
        await closer;

        Assert.False(WifiNoAnswer.IsConnectFailure(device));
        Assert.True(WifiNoAnswer.ClosedAtOnce(device), device.LastConnectError?.ToString());
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset, true)]
    [InlineData(SocketError.ConnectionAborted, true)]
    [InlineData(SocketError.Shutdown, true)]
    [InlineData(SocketError.ConnectionRefused, false)]
    [InlineData(SocketError.HostUnreachable, false)]
    [InlineData(SocketError.TimedOut, false)]
    public void A_socket_error_closed_the_connection_during_setup_only_for_a_reset(SocketError code, bool closed)
    {
        Assert.Equal(closed, WifiNoAnswer.IsClosedDuringSetup(new SocketException((int)code)));
        Assert.Equal(closed, WifiNoAnswer.IsClosedDuringSetup(new IOException("outer", new SocketException((int)code))));
    }

    [Fact]
    public void A_closed_transport_closed_the_connection_during_setup_and_a_timeout_did_not()
    {
        Assert.True(WifiNoAnswer.IsClosedDuringSetup(new Daqifi.Core.Communication.Transport.TransportNotConnectedException("gone")));
        Assert.True(WifiNoAnswer.IsClosedDuringSetup(new Daqifi.Core.Device.DeviceNotConnectedException("gone")));
        Assert.False(WifiNoAnswer.IsClosedDuringSetup(new TimeoutException("no reply")));
        Assert.False(WifiNoAnswer.IsClosedDuringSetup(new InvalidOperationException("other")));
    }

    [Fact]
    public void A_device_that_never_connected_did_not_answer_nothing()
    {
        Assert.False(WifiNoAnswer.IsConnectFailure(
            new DaqifiStreamingDevice(IPAddress.Parse("192.0.2.10"), 9760, "Never tried")));
        Assert.False(WifiNoAnswer.IsConnectFailure(null));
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
