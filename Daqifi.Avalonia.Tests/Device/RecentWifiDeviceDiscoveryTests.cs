using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Google.Protobuf;
using DaqifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #837: a WiFi scan also asks each recent WiFi device by unicast, so a board on a network
/// that drops broadcast is still found. These rows pin the store, the probe, the merge, and the
/// wiring into the desktop connect dialog and the mobile Scan.
/// </summary>
/// <remarks>
/// No row sends a datagram off this machine: the probe rows talk to a fake board on loopback, and
/// every other row replaces the probe. In the <c>ConnectionManager</c> singleton collection because
/// the dialog sets the singleton's duplicate handler and the mobile Scan enters the process-wide
/// <see cref="NetworkDiscoveryScope.Current"/>.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class RecentWifiDeviceDiscoveryTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static readonly RecentWifiDevice Recent =
        new("9090539562006014104", "Nyquist 1 E898", "192.168.1.30", 9760, new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc));

    private static readonly IDeviceInfo Board = new DeviceInfo
    {
        Name = "DAQiFi-95AC",
        SerialNumber = Recent.SerialNumber,
        FirmwareVersion = "3.9.1",
        IpAddress = IPAddress.Parse(Recent.IpAddress),
        MacAddress = "F8-F0-05-A4-95-AC",
        Port = 9760,
        Type = DeviceType.Nyquist1,
        ConnectionType = ConnectionType.Wifi,
    };

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "recent-wifi-" + Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_directory, "DAQifiConfiguration.xml");

    public RecentWifiDeviceDiscoveryTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    // ---- The store --------------------------------------------------------------------------------

    [Fact]
    public void A_remembered_device_is_read_back_after_a_restart()
    {
        new DaqifiSettings(SettingsPath).RememberRecentWifiDevice(Recent);

        Assert.Equal([Recent], new DaqifiSettings(SettingsPath).RecentWifiDevices);
    }

    [Fact]
    public void The_store_keeps_the_last_five_devices_one_entry_per_serial_newest_first()
    {
        var settings = new DaqifiSettings(SettingsPath);
        for (var i = 0; i < 7; i++)
        {
            settings.RememberRecentWifiDevice(Recent with { SerialNumber = $"SN{i}", LastConnectedUtc = Recent.LastConnectedUtc.AddMinutes(i) });
        }

        // SN2 connects again, from a new address: it moves to the front, and is not listed twice.
        settings.RememberRecentWifiDevice(Recent with { SerialNumber = "sn2", IpAddress = "192.168.1.99", LastConnectedUtc = Recent.LastConnectedUtc.AddHours(1) });

        var reloaded = new DaqifiSettings(SettingsPath).RecentWifiDevices;
        Assert.Equal(["sn2", "SN6", "SN5", "SN4", "SN3"], reloaded.Select(d => d.SerialNumber));
        Assert.Equal("192.168.1.99", reloaded[0].IpAddress);
    }

    [Fact]
    public void A_hand_edited_entry_without_a_valid_address_is_skipped()
    {
        File.WriteAllText(SettingsPath,
            "<DAQifiSettings><CsvDelimiter>,</CsvDelimiter><RecentWifiDevices>" +
            "<Device serial=\"A\" label=\"x\" ip=\"not-an-ip\" port=\"9760\" lastConnectedUtc=\"2026-12-05T10:00:00Z\" />" +
            "<Device serial=\"B\" label=\"y\" ip=\"10.0.0.5\" port=\"9760\" lastConnectedUtc=\"2026-12-05T10:00:00Z\" />" +
            "</RecentWifiDevices></DAQifiSettings>");

        Assert.Equal(["B"], new DaqifiSettings(SettingsPath).RecentWifiDevices.Select(d => d.SerialNumber));
    }

    [Fact]
    public void Only_a_wifi_device_with_a_serial_and_an_ip_address_is_remembered()
    {
        var settings = new DaqifiSettings(SettingsPath);

        ConnectionManager.RememberWifiDevice(new DaqifiStreamingDevice(IPAddress.Parse("10.0.0.5"), 9760, "no serial yet"), settings);
        Assert.Empty(settings.RecentWifiDevices);

        ConnectionManager.RememberWifiDevice(new DaqifiStreamingDevice(Board), settings);
        var entry = Assert.Single(settings.RecentWifiDevices);
        Assert.Equal((Board.SerialNumber, "192.168.1.30", 9760), (entry.SerialNumber, entry.IpAddress, entry.Port));
    }

    // ---- The probe, against a fake board on loopback ------------------------------------------------

    [Fact]
    public async Task The_probe_sends_the_discovery_query_by_unicast_and_reads_the_reply()
    {
        using var board = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var boardPort = ((IPEndPoint)board.Client.LocalEndPoint!).Port;
        var answered = AnswerOnceAsync(board);

        var device = await RecentWifiDeviceFinder.ProbeAsync(IPAddress.Loopback, boardPort, Wait, CancellationToken.None);

        Assert.Equal("DAQiFi?\r\n", await answered);
        Assert.NotNull(device);
        Assert.Equal("DAQiFi-95AC", device.Name);
        Assert.Equal(Board.SerialNumber, device.SerialNumber);
        Assert.Equal(IPAddress.Loopback, device.IpAddress);
        Assert.Equal(9761, device.Port);
        Assert.Equal("F8-F0-05-A4-95-AC", device.MacAddress);
        Assert.Equal(ConnectionType.Wifi, device.ConnectionType);
    }

    [Fact]
    public async Task A_probe_that_gets_no_reply_returns_nothing_when_its_window_closes()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;

        var device = await RecentWifiDeviceFinder.ProbeAsync(
            IPAddress.Loopback, port, TimeSpan.FromMilliseconds(200), CancellationToken.None);

        Assert.Null(device);
    }

    [Fact]
    public void The_query_echo_and_a_reply_without_a_port_are_not_devices()
    {
        var from = new IPEndPoint(IPAddress.Loopback, 30303);

        Assert.Null(RecentWifiDeviceFinder.ParseReply("DAQiFi?\r\n"u8.ToArray(), from));
        Assert.Null(RecentWifiDeviceFinder.ParseReply(Reply(port: 0), from));
        Assert.NotNull(RecentWifiDeviceFinder.ParseReply(Reply(port: 9760), from));
    }

    // ---- The finder ---------------------------------------------------------------------------------

    [Fact]
    public async Task Every_recent_device_is_probed_at_its_last_address_on_every_pass()
    {
        var probed = new List<IPAddress>();
        var other = Recent with { SerialNumber = "OTHER", IpAddress = "192.168.1.31" };
        using var finder = new RecentWifiDeviceFinder(new ScriptedBroadcast([]), [Recent, other], (address, _, _) =>
        {
            lock (probed) { probed.Add(address); }
            return Task.FromResult<IDeviceInfo?>(null);
        });

        await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50));
        await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50));

        Assert.Equal(
            ["192.168.1.30", "192.168.1.30", "192.168.1.31", "192.168.1.31"],
            probed.Select(a => a.ToString()).Order());
    }

    [Fact]
    public async Task A_board_that_answers_only_the_unicast_probe_is_found()
    {
        var announced = new List<IDeviceInfo>();
        using var finder = new RecentWifiDeviceFinder(new ScriptedBroadcast([]), [Recent], (_, _, _) => Task.FromResult<IDeviceInfo?>(Board));
        finder.DeviceDiscovered += (_, e) => announced.Add(e.DeviceInfo);

        var found = await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50));

        Assert.Same(Board, Assert.Single(found));
        Assert.Same(Board, Assert.Single(announced));
    }

    [Fact]
    public async Task A_board_that_answers_both_queries_is_found_once_with_its_broadcast_reply()
    {
        var broadcastReply = new DeviceInfo
        {
            Name = "from broadcast",
            SerialNumber = Board.SerialNumber,
            IpAddress = Board.IpAddress,
            Port = 9760,
            ConnectionType = ConnectionType.Wifi,
        };
        var otherBoard = new DeviceInfo { Name = "other", SerialNumber = "42", IpAddress = IPAddress.Parse("192.168.1.40"), Port = 9760 };
        var announced = new List<IDeviceInfo>();
        using var finder = new RecentWifiDeviceFinder(
            new ScriptedBroadcast([broadcastReply, otherBoard]), [Recent], (_, _, _) => Task.FromResult<IDeviceInfo?>(Board));
        finder.DeviceDiscovered += (_, e) => { lock (announced) { announced.Add(e.DeviceInfo); } };

        var found = await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50));

        Assert.Equal([broadcastReply, otherBoard], found);
        Assert.Equal(2, announced.Count);
    }

    [Fact]
    public async Task A_recent_device_that_does_not_answer_is_not_found()
    {
        var announced = new List<IDeviceInfo>();
        using var finder = new RecentWifiDeviceFinder(new ScriptedBroadcast([]), [Recent], (_, _, _) => Task.FromResult<IDeviceInfo?>(null));
        finder.DeviceDiscovered += (_, e) => announced.Add(e.DeviceInfo);

        Assert.Empty(await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50)));
        Assert.Empty(announced);
    }

    [Fact]
    public async Task A_probe_that_throws_does_not_fail_the_pass()
    {
        using var finder = new RecentWifiDeviceFinder(
            new ScriptedBroadcast([Board]), [Recent], (_, _, _) => throw new InvalidOperationException("boom"));

        Assert.Same(Board, Assert.Single(await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50))));
    }

    // ---- The desktop connect dialog -----------------------------------------------------------------

    [Fact]
    public void The_connect_dialog_lists_a_recent_board_that_answers_only_unicast()
    {
        var viewModel = DialogWithRecentBoard(Board);
        try
        {
            InvokePrivate(viewModel, "StartWiFiDiscovery");

            Assert.True(WaitUntil(() => { lock (viewModel) { return viewModel.AvailableWiFiDevices.Count > 0; } }),
                "The recent board was never listed.");
            lock (viewModel)
            {
                var listed = Assert.Single(viewModel.AvailableWiFiDevices);
                Assert.Equal(Board.SerialNumber, listed.DeviceSerialNo);
                Assert.Equal("192.168.1.30", listed.IpAddress);
            }
        }
        finally
        {
            viewModel.Close();
        }
    }

    [Fact]
    public void The_connect_dialog_does_not_list_a_recent_board_that_does_not_answer()
    {
        var viewModel = DialogWithRecentBoard(reply: null, out var probes);
        try
        {
            InvokePrivate(viewModel, "StartWiFiDiscovery");

            Assert.True(WaitUntil(() => Volatile.Read(ref probes.Count) >= 3), "The recent board was not probed.");
            lock (viewModel) { Assert.Empty(viewModel.AvailableWiFiDevices); }
        }
        finally
        {
            viewModel.Close();
        }
    }

    // ---- Mobile -------------------------------------------------------------------------------------

    [Fact]
    public void Mobile_scan_lists_a_recent_board_that_answers_only_unicast()
    {
        var previousScope = NetworkDiscoveryScope.Current;
        NetworkDiscoveryScope.Current = null;
        var gate = new object();
        var settings = new DaqifiSettings(SettingsPath);
        settings.RememberRecentWifiDevice(Recent);
        using var shell = new MobileShellViewModel
        {
            StreamingFrequencyMemory = settings,
            WifiPassWindow = TimeSpan.FromMilliseconds(40),
            WifiPassPause = TimeSpan.FromMilliseconds(10),
        };
        shell.PostToUiThread = action => { lock (gate) { action(); } };
        shell.CreateWifiFinder = static () => new SilentWifiFinder();
        shell.CreateMdnsFinder = static () => null;
        shell.ProbeWifiDevice = (_, _, _) => Task.FromResult<IDeviceInfo?>(Board);
        try
        {
            shell.ScanCommand.Execute(null);

            Assert.True(WaitUntil(() => { lock (gate) { return shell.Devices.Count > 0; } }), "The recent board was never listed.");
            lock (gate) { Assert.Equal("192.168.1.30", Assert.Single(shell.Devices).Ip); }
        }
        finally
        {
            lock (gate) { if (shell.IsScanning) { shell.ScanCommand.Execute(null); } }
            NetworkDiscoveryScope.Current = previousScope;
        }
    }

    [Fact]
    public void Mobile_connect_by_ip_is_filled_with_the_last_wifi_device_address_and_port()
    {
        var settings = new DaqifiSettings(SettingsPath);
        settings.RememberRecentWifiDevice(Recent with { SerialNumber = "OLD", IpAddress = "10.0.0.9", Port = 9000 });
        settings.RememberRecentWifiDevice(Recent with { IpAddress = "10.0.0.7", Port = 9761, LastConnectedUtc = Recent.LastConnectedUtc.AddHours(1) });
        using var shell = new MobileShellViewModel { StreamingFrequencyMemory = settings };
        shell.ManualIp = "";

        shell.PrefillManualEndpointFromRecentDevice();

        Assert.Equal(("10.0.0.7", "9761"), (shell.ManualIp, shell.ManualPort));
    }

    [Fact]
    public void Mobile_connect_by_ip_stays_empty_on_a_fresh_install()
    {
        using var shell = new MobileShellViewModel { StreamingFrequencyMemory = new DaqifiSettings(SettingsPath) };
        shell.ManualIp = "";

        shell.PrefillManualEndpointFromRecentDevice();

        Assert.Equal(("", "9760"), (shell.ManualIp, shell.ManualPort));
    }

    // ---- Helpers ------------------------------------------------------------------------------------

    private static async Task<string> AnswerOnceAsync(UdpClient board)
    {
        var query = await board.ReceiveAsync();
        var reply = Reply(port: 9761);
        // To the sender's source port, as the firmware does.
        await board.SendAsync(reply, reply.Length, query.RemoteEndPoint);
        return System.Text.Encoding.ASCII.GetString(query.Buffer);
    }

    private static byte[] Reply(uint port)
    {
        var message = new DaqifiOutMessage
        {
            HostName = "DAQiFi-95AC",
            DeviceSn = ulong.Parse(Board.SerialNumber),
            DeviceFwRev = "3.9.1",
            DevicePort = port,
            DevicePn = "Nq1",
            MacAddr = ByteString.CopyFrom(0xF8, 0xF0, 0x05, 0xA4, 0x95, 0xAC),
            PwrStatus = 1,
        };
        using var stream = new MemoryStream();
        message.WriteDelimitedTo(stream);
        return stream.ToArray();
    }

    private sealed class ProbeCount { public int Count; }

    private static ConnectionDialogViewModel DialogWithRecentBoard(IDeviceInfo reply) =>
        DialogWithRecentBoard(reply, out _);

    private static ConnectionDialogViewModel DialogWithRecentBoard(IDeviceInfo? reply, out ProbeCount probes)
    {
        var count = new ProbeCount();
        probes = count;
        var viewModel = new ConnectionDialogViewModel(null!);
        SetPrivateField(viewModel, "_marshalToUiThread", (Action<Action>)(action => { lock (viewModel) { action(); } }));
        SetPrivateField(viewModel, "_createWifiFinder", (Func<WifiDeviceFinder>)(() => new SilentWifiFinder()));
        SetPrivateField(viewModel, "_createMdnsFinder", (Func<Daqifi.Core.Device.Discovery.IDeviceFinder?>)(static () => null));
        SetPrivateField(viewModel, "_wifiScanInterval", TimeSpan.FromMilliseconds(10));
        SetPrivateField(viewModel, "_wifiPassTimeout", TimeSpan.FromMilliseconds(40));
        SetPrivateField(viewModel, "_recentWifiDevices", (Func<IReadOnlyList<RecentWifiDevice>>)(() => [Recent]));
        SetPrivateField(viewModel, "_probeWifiDevice",
            (Func<IPAddress, TimeSpan, CancellationToken, Task<IDeviceInfo?>>)((_, _, _) =>
            {
                Interlocked.Increment(ref count.Count);
                return Task.FromResult(reply);
            }));
        return viewModel;
    }

    private static bool WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) { return true; }
            Thread.Sleep(10);
        }

        return condition();
    }

    private static void InvokePrivate(ConnectionDialogViewModel viewModel, string methodName)
    {
        var method = typeof(ConnectionDialogViewModel).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(viewModel, null);
    }

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    /// <summary>A broadcast pass that hears nothing, as on a network that drops broadcast.</summary>
    private sealed class SilentWifiFinder : WifiDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
    }

    /// <summary>A broadcast pass that announces and returns the given replies.</summary>
    private sealed class ScriptedBroadcast(IReadOnlyList<IDeviceInfo> replies) : WifiDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken)
        {
            foreach (var reply in replies) { OnDeviceDiscovered(reply); }
            return Task.FromResult(replies);
        }
    }
}
