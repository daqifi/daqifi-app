using System.Net;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;
using Google.Protobuf;
using Xunit;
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
    public async Task A_board_that_cannot_confirm_the_selected_serial_gets_only_the_status_query(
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
        Assert.All(board.Commands, command => Assert.Equal(StatusQuery, command));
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

    private sealed class DiscoveredDevice(int port, string serial) : WifiStreamingDevice(new DeviceInfo
    {
        Name = "DAQiFi",
        SerialNumber = serial,
        IpAddress = IPAddress.Loopback,
        Port = port
    })
    {
        /// <summary>
        /// Drops the frame's device message. The base sends it to the global
        /// <c>LoggingManager.Instance</c>, which needs the application host (issue #901).
        /// </summary>
        protected override void DispatchDeviceMessage(DeviceMessage deviceMessage) { }
    }
}
