using System.Net;
using System.Reflection;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using DaqifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #837: a WiFi scan also asks each recent WiFi device by unicast, so a board on a network
/// that drops broadcast is still found. Core's finder sends the unicast query
/// (<see cref="WifiDeviceFinder.UnicastTargets"/>, daqifi-core#1106). These rows pin the store, the
/// addresses the app gives Core, and the wiring into the desktop connect dialog and the mobile Scan.
/// </summary>
/// <remarks>
/// No row sends a datagram: every row replaces Core's pass with a scripted one that reads the
/// unicast targets it was given. In the <c>ConnectionManager</c> singleton collection because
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

    // ---- The finder ---------------------------------------------------------------------------------

    [Fact]
    public async Task Every_recent_device_is_given_to_core_as_a_unicast_target_on_every_pass()
    {
        var other = Recent with { SerialNumber = "OTHER", IpAddress = "192.168.1.31" };
        var broadcast = new UnicastOnlyFinder(reply: null);
        using var finder = new RecentWifiDeviceFinder(broadcast, [Recent, other]);

        await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50));
        await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50));

        Assert.Equal(2, broadcast.Passes);
        Assert.All(broadcast.TargetsByPass, targets =>
            Assert.Equal(["192.168.1.30", "192.168.1.31"], targets.Select(a => a.ToString()).Order()));
    }

    [Fact]
    public async Task A_board_that_answers_only_the_unicast_query_is_found()
    {
        var announced = new List<IDeviceInfo>();
        using var finder = new RecentWifiDeviceFinder(new UnicastOnlyFinder(Board), [Recent]);
        finder.DeviceDiscovered += (_, e) => announced.Add(e.DeviceInfo);

        var found = await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50));

        Assert.Same(Board, Assert.Single(found));
        Assert.Same(Board, Assert.Single(announced));
    }

    [Fact]
    public async Task A_board_that_is_not_a_recent_device_is_not_asked_by_unicast()
    {
        var broadcast = new UnicastOnlyFinder(Board);
        using var finder = new RecentWifiDeviceFinder(broadcast, []);

        Assert.Empty(await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50)));
        Assert.Empty(Assert.Single(broadcast.TargetsByPass));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(null)]
    public async Task A_unicast_reply_without_a_usable_port_is_not_offered(int? port)
    {
        // Core 2.1.0 copies the advertised port into the reply as it is. A board that reports port 0
        // must not show as connectable: no connect could use that endpoint.
        var announced = new List<IDeviceInfo>();
        using var finder = new RecentWifiDeviceFinder(new UnicastOnlyFinder(WithPort(Board, port)), [Recent]);
        finder.DeviceDiscovered += (_, e) => announced.Add(e.DeviceInfo);

        Assert.Empty(await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50)));
        Assert.Empty(announced);
    }

    [Fact]
    public async Task A_broadcast_reply_without_a_usable_port_is_not_offered_and_a_usable_one_is()
    {
        var noPort = WithPort(Board, 0);
        var lowest = new DeviceInfo { Name = "low", SerialNumber = "1", IpAddress = IPAddress.Parse("192.168.1.41"), Port = 1, ConnectionType = ConnectionType.Wifi };
        var highest = new DeviceInfo { Name = "high", SerialNumber = "2", IpAddress = IPAddress.Parse("192.168.1.42"), Port = 65535, ConnectionType = ConnectionType.Wifi };
        var announced = new List<IDeviceInfo>();
        using var finder = new RecentWifiDeviceFinder(new BroadcastFinder(noPort, lowest, highest), []);
        finder.DeviceDiscovered += (_, e) => announced.Add(e.DeviceInfo);

        Assert.Equal([lowest, highest], await finder.DiscoverAsync(TimeSpan.FromMilliseconds(50)));
        Assert.Equal([lowest, highest], announced);
    }

    // ---- The desktop connect dialog -----------------------------------------------------------------

    [Fact]
    public async Task The_connect_dialog_lists_a_recent_board_that_answers_only_unicast()
    {
        var viewModel = DialogWithRecentBoard(Board);
        try
        {
            InvokePrivate(viewModel, "StartWiFiDiscovery");

            Assert.True(await WaitUntilAsync(() => { lock (viewModel) { return viewModel.AvailableWiFiDevices.Count > 0; } }),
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
    public async Task The_connect_dialog_does_not_list_a_recent_board_that_does_not_answer()
    {
        var viewModel = DialogWithRecentBoard(reply: null, out var passes);
        try
        {
            InvokePrivate(viewModel, "StartWiFiDiscovery");

            Assert.True(await WaitUntilAsync(() => Volatile.Read(ref passes.Count) >= 3), "The recent board was not asked.");
            lock (viewModel) { Assert.Empty(viewModel.AvailableWiFiDevices); }
        }
        finally
        {
            viewModel.Close();
        }
    }

    // ---- Mobile -------------------------------------------------------------------------------------

    [Fact]
    public async Task Mobile_scan_lists_a_recent_board_that_answers_only_unicast()
    {
        var previousScope = NetworkDiscoveryScope.Current;
        NetworkDiscoveryScope.Current = null;
        var gate = new object();
        var settings = new DaqifiSettings(SettingsPath);
        settings.RememberRecentWifiDevice(Recent);
        using var shell = new MobileShellViewModel
        {
            StreamingFrequencyMemory = settings,
            Discovery = { WifiPassWindow = TimeSpan.FromMilliseconds(40), WifiPassPause = TimeSpan.FromMilliseconds(10) },
        };
        shell.PostToUiThread = action => { lock (gate) { action(); } };
        shell.Discovery.CreateWifiFinder = static () => new UnicastOnlyFinder(Board);
        shell.Discovery.CreateMdnsFinder = static () => null;
        try
        {
            shell.ScanCommand.Execute(null);

            Assert.True(await WaitUntilAsync(() => { lock (gate) { return shell.Devices.Count > 0; } }), "The recent board was never listed.");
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

    private sealed class PassCount { public int Count; }

    private static ConnectionDialogViewModel DialogWithRecentBoard(IDeviceInfo reply) =>
        DialogWithRecentBoard(reply, out _);

    private static ConnectionDialogViewModel DialogWithRecentBoard(IDeviceInfo? reply, out PassCount passes)
    {
        var count = new PassCount();
        passes = count;
        var viewModel = new ConnectionDialogViewModel(null!);
        SetPrivateField(viewModel, "_marshalToUiThread", (Action<Action>)(action => { lock (viewModel) { action(); } }));
        SetPrivateField(viewModel, "_createWifiFinder", (Func<WifiDeviceFinder>)(() => new UnicastOnlyFinder(reply, count)));
        SetPrivateField(viewModel, "_createMdnsFinder", (Func<Daqifi.Core.Device.Discovery.IDeviceFinder?>)(static () => null));
        SetPrivateField(viewModel, "_wifiScanInterval", TimeSpan.FromMilliseconds(10));
        SetPrivateField(viewModel, "_wifiPassTimeout", TimeSpan.FromMilliseconds(40));
        SetPrivateField(viewModel, "_recentWifiDevices", (Func<IReadOnlyList<RecentWifiDevice>>)(() => [Recent]));
        return viewModel;
    }

    /// <summary>
    /// Awaits between checks and does not sleep (#1179). The scan is a <c>Task.Run</c> from this pool
    /// thread, so it waits in this thread's queue; on a busy pool, a sleep kept it there to the limit.
    /// </summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) { return true; }
            await Task.Delay(10);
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

    private static DeviceInfo WithPort(IDeviceInfo device, int? port) => new()
    {
        Name = device.Name,
        SerialNumber = device.SerialNumber,
        FirmwareVersion = device.FirmwareVersion,
        IpAddress = device.IpAddress,
        MacAddress = device.MacAddress,
        Port = port,
        Type = device.Type,
        ConnectionType = device.ConnectionType,
    };

    /// <summary>A broadcast pass that announces and returns the given replies, as Core's finder does.</summary>
    private sealed class BroadcastFinder(params IDeviceInfo[] replies) : WifiDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken)
        {
            foreach (var reply in replies) { OnDeviceDiscovered(reply); }
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>(replies);
        }
    }

    /// <summary>
    /// Core's finder on a network that drops broadcast: the broadcast hears nothing, and
    /// <paramref name="reply"/> answers only when its address is one of the unicast targets the pass
    /// was given. Records those targets, so no datagram is sent.
    /// </summary>
    private sealed class UnicastOnlyFinder(IDeviceInfo? reply, PassCount? passes = null) : WifiDeviceFinder
    {
        private readonly List<IReadOnlyList<IPAddress>> _targetsByPass = [];

        public IReadOnlyList<IReadOnlyList<IPAddress>> TargetsByPass
        {
            get { lock (_targetsByPass) { return _targetsByPass.ToArray(); } }
        }

        public int Passes => TargetsByPass.Count;

        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken)
        {
            var targets = UnicastTargets;
            lock (_targetsByPass) { _targetsByPass.Add(targets); }
            if (passes is not null) { Interlocked.Increment(ref passes.Count); }

            if (reply is null || !targets.Contains(reply.IpAddress))
            {
                return Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
            }

            OnDeviceDiscovered(reply);
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>([reply]);
        }
    }
}
