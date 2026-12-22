using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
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

    #region The end of a join (review of PR #1472)
    /// <summary>
    /// The firmware answers 0.0.0.0 while the link comes up. The address from before is then about the
    /// old network: it is not shown or probed, and two such reads are not the end of the join.
    /// </summary>
    [Fact]
    public async Task A_join_ends_on_an_address_that_the_device_reports_now()
    {
        var join = await JoinAsync(TimeSpan.FromSeconds(60), ("CONNECTED", "0.0.0.0"), ("CONNECTED", "0.0.0.0"), ("CONNECTED", Now));

        Assert.StartsWith("Joined WiFi · " + Now, join.Result, StringComparison.Ordinal);
        Assert.DoesNotContain(join.Shown, text => text.Contains(AtConnect, StringComparison.Ordinal));
        Assert.Equal([Now], join.Probed);
    }

    [Fact]
    public async Task A_device_that_gets_no_address_did_not_join()
    {
        var join = await JoinAsync(TimeSpan.FromMilliseconds(300), ("CONNECTED", "0.0.0.0"));

        Assert.Equal(WifiStatusMonitor.JoinFailedText, join.Result);
        Assert.Empty(join.Probed);
    }

    /// <summary>
    /// The firmware can report the old link for some seconds after the apply (daqifi-nyquist-firmware#1060).
    /// The old address is not the result, also when it comes more than two times.
    /// </summary>
    [Theory]
    [InlineData("CONNECTED", Now, "Joined WiFi · " + Now)]
    [InlineData("NOLINK", "0.0.0.0", WifiStatusMonitor.JoinFailedText)]
    public async Task The_address_of_the_old_link_is_not_the_result(string link, string address, string expected)
    {
        var old = ("CONNECTED", AtConnect);
        var join = await JoinAsync(TimeSpan.FromSeconds(link == "NOLINK" ? 3 : 60), old, old, old, old, ("NOLINK", "0.0.0.0"), (link, address));

        Assert.StartsWith(expected, join.Result, StringComparison.Ordinal);
        Assert.DoesNotContain(join.Shown, text => text.Contains(AtConnect, StringComparison.Ordinal));
        Assert.DoesNotContain(AtConnect, join.Probed);
    }

    /// <summary>An apply of the same network can give the same address. With no break seen, it counts at the limit.</summary>
    [Fact]
    public async Task The_same_address_counts_at_the_end_of_the_time()
    {
        var join = await JoinAsync(TimeSpan.FromMilliseconds(300), ("CONNECTED", AtConnect));

        Assert.StartsWith("Joined WiFi · " + AtConnect, join.Result, StringComparison.Ordinal);
    }

    /// <summary>
    /// A device on the network with the address <see cref="AtConnect"/> gets an apply. Each read after it
    /// gets the next answer of <paramref name="answers"/>; the last one stays.
    /// </summary>
    private static async Task<(string Result, List<string> Shown, List<string> Probed)> JoinAsync(
        TimeSpan limit, params (string Link, string Address)[] answers)
    {
        var next = -1;
        (string Link, string Address) Answer() => next < 0 ? ("CONNECTED", AtConnect) : answers[Math.Min(next, answers.Length - 1)];
        var applied = false;
        var (device, _) = DeviceOnBoard(
            () =>
            {
                if (applied) { next++; }
                return Answer().Link;
            },
            () => Answer().Address);
        try
        {
            await device.RefreshWifiLinkStateAsync();
            Assert.Equal(AtConnect, device.IpAddress);
            var settings = new NetworkSettingsEditor(static () => false);
            device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
            var probed = new List<string>();
            using var status = new WifiStatusMonitor(settings)
            {
                RecentWifiDeviceMemory = static () => null,
                Interval = TimeSpan.FromMilliseconds(1),
                Duration = limit,
                ProbeReachableAsync = static (_, _) => Task.FromException<int?>(new InvalidOperationException("Not in this test.")),
                Device = device,
            };
            await Eventually.True(() => status.Text?.StartsWith("Joined WiFi", StringComparison.Ordinal) == true);
            var shown = new List<string>();
            status.PropertyChanged += (_, _) => { if (status.JoinText is { } text) { shown.Add(text); } };
            status.ProbeReachableAsync = (ip, _) =>
            {
                probed.Add(ip.ToString());
                return Task.FromResult<int?>(null);
            };

            applied = true;
            settings.Applied = true;
            await Eventually.True(() => status.JoinText is { } text && text != WifiStatusMonitor.JoiningText);
            return (status.JoinText!, shown, probed);
        }
        finally
        {
            device.Disconnect();
        }
    }
    #endregion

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
    private static (UsbBoardDevice Device, ScriptedReplyTransport Transport) DeviceOnBoard(string link, string address) =>
        DeviceOnBoard(() => link, () => address);

    private static (UsbBoardDevice Device, ScriptedReplyTransport Transport) DeviceOnBoard(Func<string> link, Func<string> address)
    {
        var board = ScriptedReplyTransport.Board(status: null);
        var transport = new ScriptedReplyTransport(command =>
            command == LinkQuery ? Ascii(link() + "\r\n")
            : command == AddressQuery ? Ascii(address() + "\r\n")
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
