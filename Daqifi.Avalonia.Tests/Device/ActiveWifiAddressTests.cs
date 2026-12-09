using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The drawer's WiFi line shows the address a USB device has on its network now, not the one it
/// had at connect (issue #775). Since Daqifi.Core 2.1.0 the app reads that address with Core's
/// typed query (<c>GetActiveIpAddressAsync</c>, daqifi-core#1087) and no longer asks for a full
/// status message to get it.
/// </summary>
/// <remarks>
/// Each row runs the wrapper's real <see cref="AbstractStreamingDevice.RefreshWifiLinkStateAsync"/>
/// over a real Core device and a scripted board (<see cref="ScriptedReplyTransport"/>).
/// </remarks>
public class ActiveWifiAddressTests
{
    private const string AtConnect = "192.168.1.30";
    private const string Now = "192.168.1.77";

    private static readonly string LinkQuery = ScpiMessageProducer.GetLanConnected.Data.Trim();
    private static readonly string AddressQuery = ScpiMessageProducer.GetLanAddress.Data.Trim();
    private static readonly string StatusQuery = ScpiMessageProducer.GetDeviceInfo.Data.Trim();

    [Fact]
    public async Task A_joined_device_reports_its_address_now_without_a_status_read()
    {
        var (device, transport) = DeviceOnBoard(link: "CONNECTED", address: Now);
        try
        {
            await device.RefreshWifiLinkStateAsync();

            Assert.Equal(WifiLinkState.Connected, device.WifiLinkState);
            Assert.Equal(Now, device.IpAddress);
            Assert.Contains(AddressQuery, transport.Commands);
            Assert.DoesNotContain(StatusQuery, transport.Commands);
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public async Task A_device_with_no_address_yet_keeps_the_one_it_had()
    {
        // The firmware answers 0.0.0.0 while the link comes up, which Core reads as no address.
        var (device, _) = DeviceOnBoard(link: "CONNECTED", address: "0.0.0.0");
        try
        {
            await device.RefreshWifiLinkStateAsync();

            Assert.Equal(AtConnect, device.IpAddress);
        }
        finally
        {
            device.Disconnect();
        }
    }

    [Fact]
    public async Task A_device_with_no_link_is_not_asked_for_an_address()
    {
        var (device, transport) = DeviceOnBoard(link: "NOLINK", address: Now);
        try
        {
            await device.RefreshWifiLinkStateAsync();

            Assert.Equal(WifiLinkState.NoLink, device.WifiLinkState);
            Assert.Equal(AtConnect, device.IpAddress);
            Assert.DoesNotContain(AddressQuery, transport.Commands);
        }
        finally
        {
            device.Disconnect();
        }
    }

    /// <summary>
    /// A USB wrapper over a connected Core device on a firmware 3.9.1 Nyquist 1 whose link query
    /// answers <paramref name="link"/> and whose address query answers <paramref name="address"/>.
    /// Built in the test method, not the class constructor (a Core device built there can hang
    /// its operation lock).
    /// </summary>
    private static (UsbBoardDevice Device, ScriptedReplyTransport Transport) DeviceOnBoard(string link, string address)
    {
        var board = ScriptedReplyTransport.Board(status: null);
        var transport = new ScriptedReplyTransport(command =>
            command == LinkQuery ? Ascii(link + "\r\n")
            : command == AddressQuery ? Ascii(address + "\r\n")
            : board.ReplyFor(command))
        {
            IsUsbConnection = true
        };

        var core = new TestCoreDevice("DAQiFi Nq1", transport);
        core.Connect();
        core.Metadata = core.Metadata.WithStatusForTest(new DaqifiOutMessage { DevicePn = "Nq1", DeviceFwRev = "3.9.1" });

        return (new UsbBoardDevice(core) { IpAddress = AtConnect }, transport);
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    /// <summary>The USB wrapper with a Core device the test built.</summary>
    private sealed class UsbBoardDevice : SerialStreamingDevice
    {
        public UsbBoardDevice(TestCoreDevice core) : base("COM-TEST-1087")
        {
            CoreDevice = core;
        }
    }
}
