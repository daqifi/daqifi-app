using System.Net;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;
using Google.Protobuf;
using Xunit;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using WifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device;

public class WifiIdentityTests
{
    [Theory]
    [InlineData(456)]
    [InlineData(0)]
    public void A_board_that_cannot_confirm_the_selected_serial_is_closed_before_channel_configuration(int actual)
    {
        var transport = Board((ulong)actual);
        var device = new DiscoveredDevice(Info("123"), transport);
        try
        {
            Assert.False(device.Connect());
            var error = Assert.IsType<WifiIdentityException>(device.LastConnectError);
            Assert.Equal(123UL, error.Expected);
            Assert.False(device.IsConnected);
            Assert.False(transport.IsConnected);
            Assert.DoesNotContain(transport.Commands, command =>
                command.StartsWith("ENAble:", StringComparison.OrdinalIgnoreCase)
                || command.StartsWith("SYSTem:StartStreamData", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Theory]
    [InlineData("123")]
    [InlineData("")]
    [InlineData("0")]
    public void A_matching_or_unknown_discovery_serial_can_connect(string advertised)
    {
        var device = new DiscoveredDevice(Info(advertised), Board(123));
        try
        {
            Assert.True(device.Connect(), device.LastConnectError?.ToString());
            Assert.True(device.IsConnected);
        }
        finally
        {
            device.Disconnect();
        }
    }

    private static DeviceInfo Info(string serial) => new()
    {
        Name = "DAQiFi",
        SerialNumber = serial,
        IpAddress = IPAddress.Loopback,
        Port = 9760
    };

    private static ScriptedReplyTransport Board(ulong actual) => ScriptedReplyTransport.Board(new DaqifiOutMessage
    {
        DevicePn = "Nq1",
        DeviceSn = actual,
        DeviceFwRev = "3.4.0",
        AnalogInPortNum = 16,
        AnalogInRes = 4095,
        DigitalPortNum = 16,
        // The app normally clears an enabled input during channel adoption, before the
        // user even asks to stream. A different device must never reach that step.
        AnalogInPortEnabled = ByteString.CopyFrom(1, 0)
    });

    private sealed class DiscoveredDevice(DeviceInfo info, IStreamTransport transport) : WifiStreamingDevice(info)
    {
        protected override CoreStreamingDevice CreateCoreDevice()
        {
            CoreDevice = new CoreStreamingDevice(Name, transport);
            CoreDevice.Connect();
            return CoreDevice;
        }

        protected override void DispatchDeviceMessage(DeviceMessage deviceMessage) { }
    }
}
