using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #333: every WiFi pass also browses mDNS, so a board on firmware 3.8.0 or later is found by
/// its advertisement where broadcast does not reach. These rows pin the merge (one board is never
/// listed twice), the degrade path (a failing mDNS socket leaves broadcast working), and the wiring
/// into the desktop connect dialog and the mobile Scan.
/// </summary>
/// <remarks>
/// No row opens a socket: the broadcast and mDNS finders are scripted. In the <c>ConnectionManager</c>
/// singleton collection because the dialog sets the singleton's duplicate handler and the mobile
/// Scan enters the process-wide <see cref="NetworkDiscoveryScope.Current"/>.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MdnsWifiDiscoveryTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Pass = TimeSpan.FromMilliseconds(50);

    /// <summary>The bench board as a broadcast reply describes it: with its MAC address.</summary>
    private static readonly IDeviceInfo BroadcastReply = new DeviceInfo
    {
        Name = "DAQiFi-95AC",
        SerialNumber = "9090539562006014104",
        FirmwareVersion = "3.9.1",
        IpAddress = IPAddress.Parse("192.168.1.30"),
        MacAddress = "F8-F0-05-A4-95-AC",
        Port = 9760,
        Type = DeviceType.Nyquist1,
        IsPowerOn = true,
        ConnectionType = ConnectionType.Wifi,
    };

    /// <summary>The same board as Core's mDNS finder describes it: the advertisement has no MAC address.</summary>
    private static readonly IDeviceInfo MdnsRecord = new DeviceInfo
    {
        Name = "Nyquist 1 95AC",
        SerialNumber = BroadcastReply.SerialNumber,
        FirmwareVersion = "3.9.1",
        IpAddress = BroadcastReply.IpAddress,
        MacAddress = null,
        Port = 9760,
        Type = DeviceType.Nyquist1,
        IsPowerOn = true,
        ConnectionType = ConnectionType.Wifi,
    };

    private static readonly IDeviceInfo OtherMdnsRecord = new DeviceInfo
    {
        Name = "Nyquist 1 1F02",
        SerialNumber = "4242",
        IpAddress = IPAddress.Parse("192.168.1.41"),
        Port = 9760,
        ConnectionType = ConnectionType.Wifi,
    };

    // ---- The finder ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_board_that_answers_only_mdns_is_found()
    {
        var announced = new List<IDeviceInfo>();
        using var finder = new RecentWifiDeviceFinder(
            new BroadcastAdapter(new ScriptedFinder()), [], new ScriptedFinder(MdnsRecord));
        finder.DeviceDiscovered += (_, e) => { lock (announced) { announced.Add(e.DeviceInfo); } };

        var found = await finder.DiscoverAsync(Pass);

        Assert.Same(MdnsRecord, Assert.Single(found));
        Assert.Same(MdnsRecord, Assert.Single(announced));
    }

    [Fact]
    public async Task A_board_that_answers_broadcast_and_mdns_is_found_once_with_its_broadcast_reply()
    {
        var announced = new List<IDeviceInfo>();
        using var finder = new RecentWifiDeviceFinder(
            new BroadcastAdapter(new ScriptedFinder(BroadcastReply)), [], new ScriptedFinder(MdnsRecord, OtherMdnsRecord));
        finder.DeviceDiscovered += (_, e) => { lock (announced) { announced.Add(e.DeviceInfo); } };

        var found = await finder.DiscoverAsync(Pass);

        // The broadcast reply is kept because it carries the MAC address the mDNS record lacks.
        Assert.Equal([BroadcastReply, OtherMdnsRecord], found);
        Assert.Equal(2, announced.Count);
        Assert.Single(announced, d => d.SerialNumber == BroadcastReply.SerialNumber);
    }

    [Fact]
    public async Task An_mdns_record_without_a_serial_number_is_merged_by_its_address()
    {
        var sameBoardNoSerial = new DeviceInfo { Name = "a", SerialNumber = "", IpAddress = BroadcastReply.IpAddress, Port = 9760 };
        var otherBoardNoSerial = new DeviceInfo { Name = "b", SerialNumber = "", IpAddress = IPAddress.Parse("192.168.1.50"), Port = 9760 };
        using var finder = new RecentWifiDeviceFinder(
            new BroadcastAdapter(new ScriptedFinder(BroadcastReply)), [], new ScriptedFinder(sameBoardNoSerial, otherBoardNoSerial));

        var found = await finder.DiscoverAsync(Pass);

        Assert.Equal([BroadcastReply, otherBoardNoSerial], found);
    }

    [Fact]
    public async Task A_failing_mdns_socket_leaves_the_broadcast_pass_working()
    {
        // Port 5353 held exclusively by another program, or no multicast permission on a phone.
        var mdns = new ScriptedFinder { Failure = new SocketException((int)SocketError.AddressAlreadyInUse) };
        using var finder = new RecentWifiDeviceFinder(
            new BroadcastAdapter(new ScriptedFinder(BroadcastReply)), [], mdns);

        Assert.Same(BroadcastReply, Assert.Single(await finder.DiscoverAsync(Pass)));
        Assert.Same(BroadcastReply, Assert.Single(await finder.DiscoverAsync(Pass)));
        Assert.Equal(2, mdns.Passes);
    }

    [Fact]
    public async Task A_board_found_by_mdns_is_kept_when_the_broadcast_pass_fails()
    {
        // The mDNS browse listens to the end of its window, as a real one does: the broadcast failure
        // must not cut it short.
        var mdns = new ScriptedFinder(MdnsRecord) { RunUntilCancelled = true };
        using var finder = new RecentWifiDeviceFinder(
            new BroadcastAdapter(new ScriptedFinder { Failure = new SocketException((int)SocketError.AddressAlreadyInUse) }), [], mdns);

        var found = await finder.DiscoverAsync(Pass);

        Assert.Same(MdnsRecord, Assert.Single(found));
    }

    [Fact]
    public async Task A_broadcast_failure_fails_the_pass_when_no_path_found_a_device()
    {
        var broadcastFailure = new SocketException((int)SocketError.AddressAlreadyInUse);
        using var finder = new RecentWifiDeviceFinder(
            new BroadcastAdapter(new ScriptedFinder { Failure = broadcastFailure }), [], new ScriptedFinder { RunUntilCancelled = true });

        var thrown = await Assert.ThrowsAsync<SocketException>(() => finder.DiscoverAsync(Pass));

        Assert.Same(broadcastFailure, thrown);
    }

    [Fact]
    public void Disposing_the_pass_disposes_the_mdns_finder()
    {
        var mdns = new ScriptedFinder();
        var finder = new RecentWifiDeviceFinder(
            new BroadcastAdapter(new ScriptedFinder()), [], mdns);

        finder.Dispose();

        Assert.True(mdns.Disposed);
    }

    // ---- The desktop connect dialog -----------------------------------------------------------------

    [Fact]
    public async Task The_connect_dialog_lists_two_boards_that_answer_only_mdns()
    {
        // Neither record has a MAC address, which the list used to be keyed by.
        var (viewModel, _) = DialogWith(
            broadcast: new ScriptedFinder(),
            mdns: new ScriptedFinder(MdnsRecord, OtherMdnsRecord));
        try
        {
            viewModel.StartWiFiDiscovery();

            Assert.True(await WaitUntilAsync(() => viewModel.UiThread.Read(() => viewModel.AvailableWiFiDevices.Count == 2)),
                "The two mDNS boards were never both listed.");
            viewModel.UiThread.Invoke(() =>
            {
                Assert.Equal(
                    [OtherMdnsRecord.SerialNumber, MdnsRecord.SerialNumber],
                    viewModel.AvailableWiFiDevices.Select(d => d.DeviceSerialNo).Order());
            });
        }
        finally
        {
            viewModel.Close();
        }
    }

    [Fact]
    public async Task The_connect_dialog_changes_its_list_on_the_ui_thread_only()
    {
        var (viewModel, _) = DialogWith(broadcast: new ScriptedFinder(), mdns: new ScriptedFinder(MdnsRecord));
        var changes = new ConcurrentBag<bool>();
        viewModel.AvailableWiFiDevices.CollectionChanged += (_, _) => changes.Add(viewModel.UiThread.IsCurrent);
        try
        {
            viewModel.StartWiFiDiscovery();

            Assert.True(await WaitUntilAsync(() => !changes.IsEmpty), "The board was never listed.");
            Assert.DoesNotContain(false, changes);
        }
        finally
        {
            viewModel.Close();
        }
    }

    [Fact]
    public async Task The_connect_dialog_lists_two_mdns_boards_that_advertise_no_serial_number()
    {
        // Core gives an empty serial number when the TXT record has no "sn", and an mDNS record never
        // has a MAC address. The two boards differ only by address.
        var first = new DeviceInfo { Name = "a", SerialNumber = "", IpAddress = IPAddress.Parse("192.168.1.60"), Port = 9760, ConnectionType = ConnectionType.Wifi };
        var second = new DeviceInfo { Name = "b", SerialNumber = "", IpAddress = IPAddress.Parse("192.168.1.61"), Port = 9760, ConnectionType = ConnectionType.Wifi };
        var (viewModel, _) = DialogWith(broadcast: new ScriptedFinder(), mdns: new ScriptedFinder(first, second));
        try
        {
            viewModel.StartWiFiDiscovery();

            Assert.True(await WaitUntilAsync(() => viewModel.UiThread.Read(() => viewModel.AvailableWiFiDevices.Count == 2)),
                "The two mDNS boards without a serial number were never both listed.");
            viewModel.UiThread.Invoke(() =>
            {
                Assert.Equal(["192.168.1.60", "192.168.1.61"], viewModel.AvailableWiFiDevices.Select(d => d.IpAddress).Order());
            });
        }
        finally
        {
            viewModel.Close();
        }
    }

    [Fact]
    public async Task A_board_heard_by_broadcast_and_then_only_by_mdns_stays_listed_once()
    {
        // The first pass hears the broadcast reply; every later pass hears only the mDNS record, as
        // on a network that starts to drop broadcast. The board must keep one row the whole time.
        var broadcast = new ScriptedFinder { ForPass = pass => pass == 1 ? [BroadcastReply] : [] };
        var mdns = new ScriptedFinder(MdnsRecord);
        var (viewModel, maxListed) = DialogWith(broadcast, mdns);
        try
        {
            viewModel.StartWiFiDiscovery();

            // Well past the miss threshold (2) of passes without the broadcast reply.
            Assert.True(await WaitUntilAsync(() => Volatile.Read(ref broadcast.PassCount) >= 8), "The scan did not run.");
            viewModel.UiThread.Invoke(() =>
            {
                var listed = Assert.Single(viewModel.AvailableWiFiDevices);
                Assert.Equal(BroadcastReply.SerialNumber, listed.DeviceSerialNo);
                Assert.Equal(1, maxListed.Value);
            });
        }
        finally
        {
            viewModel.Close();
        }
    }

    // ---- Mobile -------------------------------------------------------------------------------------

    [Fact]
    public async Task Mobile_scan_lists_a_board_that_answers_only_mdns()
    {
        var shown = await MobileScanListsAsync(broadcast: new ScriptedFinder(), mdns: new ScriptedFinder(MdnsRecord));

        Assert.Equal("192.168.1.30", shown);
    }

    [Fact]
    public async Task Mobile_scan_still_lists_a_broadcast_board_when_mdns_fails()
    {
        var shown = await MobileScanListsAsync(
            broadcast: new ScriptedFinder(BroadcastReply),
            mdns: new ScriptedFinder { Failure = new SocketException((int)SocketError.AccessDenied) });

        Assert.Equal("192.168.1.30", shown);
    }

    // ---- Helpers ------------------------------------------------------------------------------------

    private sealed class Counter { public int Value; }

    private static (ConnectionDialogViewModel ViewModel, Counter MaxListed) DialogWith(ScriptedFinder broadcast, ScriptedFinder mdns)
    {
        var viewModel = new ConnectionDialogViewModel(null!) { UiThread = new TestUiThread() };
        var maxListed = new Counter();
        viewModel.AvailableWiFiDevices.CollectionChanged += (_, _) =>
            maxListed.Value = Math.Max(maxListed.Value, viewModel.AvailableWiFiDevices.Count);
        SetPrivateField(viewModel, "_createWifiFinder", (Func<WifiDeviceFinder>)(() => new BroadcastAdapter(broadcast)));
        SetPrivateField(viewModel, "_createMdnsFinder", (Func<IDeviceFinder?>)(() => mdns));
        SetPrivateField(viewModel, "_wifiScanInterval", TimeSpan.FromMilliseconds(10));
        SetPrivateField(viewModel, "_wifiPassTimeout", TimeSpan.FromMilliseconds(40));
        SetPrivateField(viewModel, "_recentWifiDevices", (Func<IReadOnlyList<RecentWifiDevice>>)(() => []));
        return (viewModel, maxListed);
    }

    /// <summary>
    /// Runs a mobile Scan with the given finders, checks that the sweep is still running after
    /// several passes, and returns the IP address of the one board it lists.
    /// </summary>
    private static async Task<string> MobileScanListsAsync(ScriptedFinder broadcast, ScriptedFinder mdns)
    {
        var previousScope = NetworkDiscoveryScope.Current;
        NetworkDiscoveryScope.Current = null;
        var gate = new object();
        using var shell = new MobileShellViewModel
        {
            StreamingFrequencyMemory = new DaqifiSettings(
                Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mdns-" + Guid.NewGuid().ToString("N"), "DAQifiConfiguration.xml")),
            Discovery = { WifiPassWindow = TimeSpan.FromMilliseconds(40), WifiPassPause = TimeSpan.FromMilliseconds(10) },
        };
        shell.PostToUiThread = action => { lock (gate) { action(); } };
        shell.Discovery.CreateWifiFinder = () => new BroadcastAdapter(broadcast);
        shell.Discovery.CreateMdnsFinder = () => mdns;
        try
        {
            shell.ScanCommand.Execute(null);

            // A pass that failed would have ended the sweep after its first pass.
            Assert.True(await WaitUntilAsync(() => broadcast.Passes >= 3), "The sweep stopped.");
            lock (gate)
            {
                Assert.True(shell.IsScanning, shell.Status);
                return Assert.Single(shell.Devices).Ip;
            }
        }
        finally
        {
            lock (gate) { if (shell.IsScanning) { shell.ScanCommand.Execute(null); } }
            NetworkDiscoveryScope.Current = previousScope;
        }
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

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    /// <summary>
    /// A scripted pass: announces and returns the devices for its pass number, or fails. Stands in for
    /// Core's <see cref="MdnsDeviceFinder"/>, which is sealed, and (through <see cref="BroadcastAdapter"/>)
    /// for the broadcast finder.
    /// </summary>
    private sealed class ScriptedFinder(params IDeviceInfo[] devices) : DeviceFinderBase
    {
        public int PassCount;

        public Func<int, IReadOnlyList<IDeviceInfo>>? ForPass { get; init; }

        public Exception? Failure { get; init; }

        /// <summary>Listen until the pass token fires, as a real browse does, instead of returning at once.</summary>
        public bool RunUntilCancelled { get; init; }

        public bool Disposed { get; private set; }

        public int Passes => Volatile.Read(ref PassCount);

        protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken passToken)
        {
            var pass = Interlocked.Increment(ref PassCount);
            if (Failure is not null) { throw Failure; }

            var replies = ForPass?.Invoke(pass) ?? devices;
            foreach (var reply in replies) { OnDeviceDiscovered(reply); }

            if (RunUntilCancelled)
            {
                try { await Task.Delay(Timeout.Infinite, passToken); }
                catch (OperationCanceledException) { }
            }

            return replies;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>The seams take a <see cref="WifiDeviceFinder"/>; this one runs a <see cref="ScriptedFinder"/>'s pass.</summary>
    private sealed class BroadcastAdapter(ScriptedFinder inner) : WifiDeviceFinder
    {
        protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken passToken)
        {
            void Forward(object? sender, DeviceDiscoveredEventArgs e) => OnDeviceDiscovered(e.DeviceInfo);
            inner.DeviceDiscovered += Forward;
            try { return await inner.DiscoverAsync(Timeout.InfiniteTimeSpan, passToken); }
            finally { inner.DeviceDiscovered -= Forward; }
        }
    }
}
