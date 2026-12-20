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
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, board.Port, "Mute board");

        Assert.False(await Task.Run(device.Connect));

        Assert.True(device.LastConnectOpenedLink);
        Assert.IsAssignableFrom<TimeoutException>(device.LastConnectError);
        Assert.True(WifiNoAnswer.IsConnectFailure(device));
    }

    /// <summary>
    /// A board that answers <c>*IDN?</c> but sends no status is not silent, and nor is one that
    /// sends lines that cannot be read. Core says so in its timeout, and switching the board off
    /// and on is not the step for them.
    /// </summary>
    [Theory]
    [InlineData("DAQiFi,Nyquist1,0,3.9.1", true)]
    [InlineData("\u0001\u0002\u0003", false)]
    public async Task A_board_that_sends_something_but_no_status_is_not_a_board_that_did_not_answer(
        string identityReply, bool readable)
    {
        using var board = new SilentLoopbackBoard(identityReply);
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, board.Port, "Talking board");

        Assert.False(await Task.Run(device.Connect));

        Assert.True(device.LastConnectOpenedLink);
        var timeout = Assert.IsType<ChannelPopulationTimeoutException>(device.LastConnectError);
        Assert.Equal(readable, timeout.IsDeviceResponding);
        Assert.Equal(readable ? 0 : 1, timeout.UnreadableResponseLines);
        Assert.False(WifiNoAnswer.IsConnectFailure(device));
    }

    [Fact]
    public async Task A_board_that_refuses_the_connection_is_not_a_board_that_did_not_answer()
    {
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, ClosedLoopbackPort(), "Refusing board");

        Assert.False(await Task.Run(device.Connect));

        Assert.False(device.LastConnectOpenedLink);
        Assert.False(WifiNoAnswer.IsConnectFailure(device));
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
