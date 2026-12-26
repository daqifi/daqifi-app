using System.Net;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;
using Google.Protobuf;
using Xunit;
using ChannelPopulationTimeoutException = Daqifi.Core.Device.ChannelPopulationTimeoutException;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using WifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The address in a discovery reply can belong to a different board at the time of the connect
/// (#1097, #1190). Each row runs the real WiFi connect against a board on a loopback port.
/// </summary>
public class WifiIdentityTests
{
    private const ulong SelectedSerial = 123;

    private static readonly string StatusQuery = ScpiMessageProducer.GetDeviceInfo.Data.Trim();

    [Theory]
    [InlineData(456, "A different device answered at this address.")]
    [InlineData(0, "The device did not confirm its serial number.")]
    public async Task A_board_that_cannot_confirm_the_selected_serial_gets_only_questions(
        int actual, string message)
    {
        using var board = new LoopbackBoard(Status((ulong)actual));
        var device = new DiscoveredDevice(board.Port, SelectedSerial.ToString());

        Assert.False(await Task.Run(device.Connect));

        var error = Assert.IsType<WifiIdentityException>(device.LastConnectError);
        Assert.Equal(SelectedSerial, error.Expected);
        Assert.Equal(message, error.Message);
        Assert.False(device.IsConnected);
        await board.ClientClosed.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.NotEmpty(board.Commands);
        Assert.All(board.Commands, command => Assert.True(
            command == StatusQuery || ScriptedReplyTransport.IsConnectQuestion(command), command));
    }

    /// <summary>
    /// A board that sends no status can be a different one, also when it answers text. So this is
    /// not "switch the device off and then on" (#1262) before a new scan found the selected board.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("DAQiFi,Nyquist1,0,3.9.1")]
    public async Task A_board_that_sends_no_status_did_not_confirm_the_selected_serial(string? identityReply)
    {
        using var board = new SilentLoopbackBoard(identityReply);
        var device = new DiscoveredDevice(board.Port, SelectedSerial.ToString())
        {
            ChannelPopulationTimeout = SilentLoopbackBoard.StatusWait,
        };

        Assert.False(await Task.Run(device.Connect));

        var error = Assert.IsType<WifiIdentityException>(device.LastConnectError);
        Assert.Equal(SelectedSerial, error.Expected);
        Assert.False(WifiNoAnswer.IsConnectFailure(device));
    }

    [Fact]
    public async Task A_board_that_confirms_the_serial_and_then_fails_the_setup_did_not_fail_the_identity_check()
    {
        // Without a part number, Core discards the status in the wait for the channels.
        using var board = new LoopbackBoard(new DaqifiOutMessage { DeviceSn = SelectedSerial, DigitalPortNum = 16 });
        // The identity check has the same limit, and this board must pass it, also on a busy machine.
        var device = new DiscoveredDevice(board.Port, SelectedSerial.ToString())
        {
            ChannelPopulationTimeout = TimeSpan.FromSeconds(2),
        };

        Assert.False(await Task.Run(device.Connect));

        Assert.IsType<ChannelPopulationTimeoutException>(device.LastConnectError);
    }

    [Fact]
    public void An_address_that_does_not_accept_the_connection_did_not_fail_the_identity_check()
    {
        var device = new UnreachableDevice();

        Assert.False(device.Connect());

        Assert.IsType<TimeoutException>(device.LastConnectError);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("")]
    [InlineData("0")]
    public async Task A_matching_or_unknown_discovery_serial_can_connect(string advertised)
    {
        using var board = new LoopbackBoard(Status(SelectedSerial));
        var device = new DiscoveredDevice(board.Port, advertised);
        try
        {
            Assert.True(await Task.Run(device.Connect), device.LastConnectError?.ToString());
            Assert.True(device.IsConnected);
            Assert.Contains(ScpiMessageProducer.StopStreaming.Data.Trim(), board.Commands);
        }
        finally
        {
            device.Disconnect();
        }
    }

    private static DaqifiOutMessage Status(ulong serial) => new()
    {
        DevicePn = "Nq1",
        DeviceSn = serial,
        DeviceFwRev = "3.4.0",
        AnalogInPortNum = 16,
        AnalogInRes = 4095,
        DigitalPortNum = 16,
        // The app clears an enabled input when it adopts the channels, before the user asks to
        // stream. A different board must never reach that step.
        AnalogInPortEnabled = ByteString.CopyFrom(1, 0)
    };

    private static DeviceInfo Info(int port, string serial) => new()
    {
        Name = "DAQiFi",
        SerialNumber = serial,
        IpAddress = IPAddress.Loopback,
        Port = port
    };

    /// <summary>A discovered board whose TCP connect times out, as at an address nobody uses.</summary>
    private sealed class UnreachableDevice() : WifiStreamingDevice(Info(9760, SelectedSerial.ToString()))
    {
        protected override CoreStreamingDevice CreateCoreDevice() => throw new TimeoutException("No connection.");
    }

    private sealed class DiscoveredDevice(int port, string serial) : WifiStreamingDevice(Info(port, serial))
    {
        /// <summary>
        /// Drops the frame's device message. The base sends it to the global
        /// <c>LoggingManager.Instance</c>, which needs the application host (issue #901).
        /// </summary>
        protected override void DispatchDeviceMessage(DeviceMessage deviceMessage) { }
    }
}
