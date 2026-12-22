using System.Net;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Network;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using DaqifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #775: the NETWORK section of the device drawer showed the stored WiFi settings and
/// nothing about what the WiFi does now. A board with a stored network that had not joined it
/// looked the same as a board on the network.
/// </summary>
/// <remarks>
/// <para>
/// The state comes from Daqifi.Core's <c>GetWifiLinkStateAsync</c> (firmware 3.9.0 and later).
/// These tests replace only that query (<see cref="ScriptedWifiDevice"/>), so the device's own
/// gates, its error handling and the drawer's reads run as they do in the app.
/// </para>
/// <para>
/// In <see cref="ConnectionManagerSingletonCollection"/> because <see cref="DevicesPaneViewModel"/>
/// rebuilds its tiles when <c>ConnectionManager.Instance</c> changes, and a rebuild closes a drawer
/// whose device is not connected.
/// </para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public class DrawerWifiStatusTests
{
    private const string Address = "192.168.1.50";

    /// <summary>
    /// What a USB device that reports a joined network shows. Not "Connected": the bench board
    /// reported an address and joined state while it answered nothing from the Mac on the same
    /// subnet (real-device check of PR #786).
    /// </summary>
    private const string Joined = "Joined WiFi · " + Address + " (reported by the device)";

    /// <summary>A deadlock guard for the poll tests, not a timing assertion.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    #region The text for each state
    [Theory]
    [InlineData(WifiLinkState.Connected, Joined)]
    [InlineData(WifiLinkState.AccessPointIdle, "Own network on, nobody joined · " + Address + " (reported by the device)")]
    [InlineData(WifiLinkState.NoLink, "Not connected to WiFi")]
    [InlineData(WifiLinkState.Initializing, "WiFi is starting")]
    [InlineData(WifiLinkState.InitializationFault, "WiFi module fault: it does not start")]
    [InlineData(WifiLinkState.Unavailable, "WiFi is off")]
    public async Task Each_state_the_device_reports_has_its_own_line(WifiLinkState state, string expected)
    {
        var device = new ScriptedWifiDevice(state) { IpAddress = Address };

        await device.RefreshWifiLinkStateAsync();

        Assert.Equal(expected, DevicesPaneViewModel.DescribeWifiStatus(device));
    }

    /// <summary>
    /// Firmware writes <c>0.0.0.0</c> when the link goes down. That is no address, so the line
    /// must not show it as one.
    /// </summary>
    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("")]
    public async Task A_link_with_no_address_shows_no_address(string reported)
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = reported };

        await device.RefreshWifiLinkStateAsync();

        Assert.Equal("Joined WiFi", DevicesPaneViewModel.DescribeWifiStatus(device));
    }

    [Fact]
    public void A_device_on_wifi_is_connected_at_the_address_the_app_uses()
    {
        var device = new RecordingStreamingDevice(connectionType: ConnectionType.Wifi) { IpAddress = Address };

        Assert.Equal("Connected over WiFi · " + Address, DevicesPaneViewModel.DescribeWifiStatus(device));
    }

    [Fact]
    public void A_device_on_wifi_with_no_address_known_is_still_connected()
    {
        var device = new RecordingStreamingDevice(connectionType: ConnectionType.Wifi) { IpAddress = "" };

        Assert.Equal("Connected over WiFi", DevicesPaneViewModel.DescribeWifiStatus(device));
    }

    /// <summary>
    /// A self-report is not reachability. No state that a USB device reports may read as
    /// "Connected", which the user takes to mean "the app can reach it over WiFi".
    /// </summary>
    [Theory]
    [InlineData(WifiLinkState.Connected)]
    [InlineData(WifiLinkState.AccessPointIdle)]
    [InlineData(WifiLinkState.NoLink)]
    [InlineData(WifiLinkState.Initializing)]
    [InlineData(WifiLinkState.InitializationFault)]
    [InlineData(WifiLinkState.Unavailable)]
    public async Task No_state_a_usb_device_reports_reads_as_connected(WifiLinkState state)
    {
        var device = new ScriptedWifiDevice(state) { IpAddress = Address };

        await device.RefreshWifiLinkStateAsync();

        Assert.DoesNotContain("Connected", DevicesPaneViewModel.DescribeWifiStatus(device));
    }

    [Fact]
    public void A_state_that_is_not_known_hides_the_line()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };

        // Not read yet.
        Assert.Null(DevicesPaneViewModel.DescribeWifiStatus(device));
        Assert.Null(DevicesPaneViewModel.DescribeWifiStatus(null));
    }
    #endregion

    #region What the device asks, and what it does with a refusal
    /// <summary>
    /// Older firmware, a refused query or no answer: the line goes away. The read must not throw,
    /// because the drawer and the apply command start it and neither can do anything with a fault.
    /// </summary>
    [Fact]
    public async Task A_refused_query_clears_the_state_and_does_not_throw()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        await device.RefreshWifiLinkStateAsync();
        Assert.Equal(WifiLinkState.NoLink, device.WifiLinkState);

        device.Refusal = new DeviceCommandFailedException("SYSTem:COMMunicate:LAN:CONnected?", "no answer");
        await device.RefreshWifiLinkStateAsync();

        Assert.Null(device.WifiLinkState);
    }

    /// <summary>
    /// Each query is a text exchange, which pauses the decoding of a stream. A streaming device is
    /// therefore not asked, and the state it had is no longer known.
    /// </summary>
    [Fact]
    public async Task A_streaming_device_is_not_asked()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        await device.RefreshWifiLinkStateAsync();

        device.IsStreaming = true;
        await device.RefreshWifiLinkStateAsync();

        Assert.Equal(1, device.Reads);
        Assert.Null(device.WifiLinkState);
    }
    #endregion

    #region The drawer
    [Fact]
    public void Opening_the_drawer_reads_the_state_and_shows_it()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        using var pane = new DevicesPaneViewModel(shell: null) { ProbeReachableAsync = NoAnswer };

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        Assert.Equal(1, device.Reads);
        Assert.Equal("Not connected to WiFi", pane.WifiStatusText);
    }

    /// <summary>
    /// During a firmware update the update owns the device's connection, as for every other drawer
    /// command (issue #643). A WiFi query then must not reach the device.
    /// </summary>
    [Fact]
    public void No_read_occurs_during_a_firmware_update()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        using var pane = new DevicesPaneViewModel(shell: null) { ProbeReachableAsync = NoAnswer };
        ConnectionManager.Instance.DeviceBeingUpdated = device;
        try
        {
            pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

            Assert.Equal(0, device.Reads);
        }
        finally
        {
            ConnectionManager.Instance.DeviceBeingUpdated = null;
        }
    }

    /// <summary>
    /// The line is a binding. A value that changes with no notification is a line that never
    /// changes on the screen.
    /// </summary>
    [Fact]
    public async Task A_new_state_tells_the_drawer()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { IpAddress = Address };
        using var pane = new DevicesPaneViewModel(shell: null) { ProbeReachableAsync = NoAnswer };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        var raised = new List<string?>();
        pane.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        device.Script.Enqueue(WifiLinkState.Connected);
        await device.RefreshWifiLinkStateAsync();

        Assert.Contains(nameof(DevicesPaneViewModel.WifiStatusText), raised);
        Assert.Equal(Joined, pane.WifiStatusText);
    }

    /// <summary>
    /// After APPLY NETWORK SETTINGS the device restarts its WiFi and needs some seconds to join.
    /// The drawer reads the state again until the link has settled (two reads in a row with the
    /// same address), so the line ends on the result and not on the state from before the apply.
    /// </summary>
    [Fact]
    public async Task After_apply_the_drawer_reads_again_until_the_link_settles()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { IpAddress = Address };
        using var pane = new DevicesPaneViewModel(shell)
        {
            ProbeReachableAsync = NoAnswer,
            WifiStatusPollInterval = TimeSpan.FromMilliseconds(1),
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        Assert.Equal(1, device.Reads);

        device.Script.Enqueue(WifiLinkState.Initializing);
        device.Script.Enqueue(WifiLinkState.NoLink);
        device.Script.Enqueue(WifiLinkState.Connected);
        shell.NetworkSettings.Applied = true;

        await WaitFor(() => device.WifiLinkState == WifiLinkState.Connected, "The poll must reach the link.");
        Assert.Equal(Joined, pane.WifiStatusText);

        // It stops on the second Connected read with the same address. The script holds
        // Connected, so a poll that went on would read again.
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(5, device.Reads);
    }

    /// <summary>
    /// Review of PR #1383: the result of an apply belongs to the device that got the settings. When
    /// the drawer shows a different device at the end of the apply, that device must not say
    /// "Settings applied" or show the failure, and its WiFi did not restart.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("The device refused the settings.")]
    public async Task An_apply_that_ends_after_a_change_of_device_shows_nothing_for_the_new_device(string? failure)
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var first = new ScriptedWifiDevice(WifiLinkState.NoLink) { Connected = true };
        var second = new ScriptedWifiDevice(WifiLinkState.NoLink) { Connected = true };
        using var pane = new DevicesPaneViewModel(shell)
        {
            ProbeReachableAsync = NoAnswer,
            WifiStatusPollInterval = TimeSpan.FromMilliseconds(1),
        };
        Daqifi.Desktop.Device.IStreamingDevice? sentTo = null;
        var send = new TaskCompletionSource<string?>();
        shell.NetworkSettings.Send = device =>
        {
            sentTo = device;
            return send.Task;
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(first));
        var apply = shell.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        Assert.Same(first, sentTo);

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(second));
        send.SetResult(failure);
        await apply;

        Assert.False(shell.NetworkSettings.Applied);
        Assert.Null(shell.NetworkSettings.Note);
        Assert.Null(shell.NetworkSettings.Error);
        Assert.False(shell.NetworkSettings.IsApplying);
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        Assert.Equal(1, second.Reads);
    }

    [Fact]
    public async Task The_result_of_an_apply_goes_when_the_drawer_shows_a_different_device()
    {
        var shell = new DaqifiViewModel(new NullDialogService())
        {
            SelectedDevice = new ScriptedWifiDevice(WifiLinkState.NoLink) { Connected = true },
        };
        shell.NetworkSettings.Send = _ => Task.FromResult<string?>("The device refused the settings.");
        await shell.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        Assert.Equal("The device refused the settings.", shell.NetworkSettings.Error);

        shell.SelectedDevice = new ScriptedWifiDevice(WifiLinkState.NoLink);

        Assert.Null(shell.NetworkSettings.Error);
    }

    [Fact]
    public async Task The_drawer_opens_with_no_result_of_an_earlier_apply()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        using var pane = new DevicesPaneViewModel(shell) { ProbeReachableAsync = NoAnswer };
        shell.NetworkSettings.Send = _ => Task.FromResult<string?>(null);
        var tile = new DeviceTileViewModel(new ScriptedWifiDevice(WifiLinkState.NoLink) { Connected = true });
        pane.OpenSettingsCommand.Execute(tile);
        await shell.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(NetworkSettingsEditor.NotConfirmedText, shell.NetworkSettings.Note);

        pane.CloseSettingsCommand.Execute(null);
        pane.OpenSettingsCommand.Execute(tile);

        Assert.Null(shell.NetworkSettings.Note);
    }

    /// <summary>
    /// Review of PR #786: a link with no address yet is not the result. The phone needs the
    /// address, so the poll goes on until the address arrives.
    /// </summary>
    [Fact]
    public async Task After_apply_a_link_with_no_address_does_not_stop_the_poll()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        using var pane = new DevicesPaneViewModel(shell)
        {
            ProbeReachableAsync = NoAnswer,
            WifiStatusPollInterval = TimeSpan.FromMilliseconds(1),
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        device.Enqueue(WifiLinkState.Connected, "0.0.0.0");
        device.Enqueue(WifiLinkState.Connected, "0.0.0.0");
        device.Enqueue(WifiLinkState.Connected, Address);
        shell.NetworkSettings.Applied = true;

        await WaitFor(() => device.IpAddress == Address, "The poll must go on until the address arrives.");
        Assert.Equal(Joined, pane.WifiStatusText);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(5, device.Reads);
    }

    /// <summary>
    /// Review of PR #786: the firmware latches Connected and can report it for the old link while
    /// the new one is not up (daqifi-nyquist-firmware#1060). One Connected read must not end the
    /// poll on a success that the next read takes back.
    /// </summary>
    [Fact]
    public async Task After_apply_a_stale_connected_followed_by_no_link_ends_on_no_link()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var device = new ScriptedWifiDevice(WifiLinkState.Initializing);
        using var pane = new DevicesPaneViewModel(shell)
        {
            ProbeReachableAsync = NoAnswer,
            WifiStatusPollInterval = TimeSpan.FromMilliseconds(1),
            WifiStatusPollDuration = TimeSpan.FromMilliseconds(200),
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        device.Enqueue(WifiLinkState.Connected, Address);
        device.Enqueue(WifiLinkState.NoLink, "0.0.0.0");
        shell.NetworkSettings.Applied = true;

        await WaitFor(() => device.WifiLinkState == WifiLinkState.NoLink, "The poll must not stop on the first Connected.");
        Assert.StartsWith("Not connected to WiFi", pane.WifiStatusText, StringComparison.Ordinal);
    }

    /// <summary>
    /// With a wrong password the device takes the settings and never joins. It does not report why, so
    /// the line says what to check. The text goes when the device joins, and an own network has no join.
    /// </summary>
    [Theory]
    [InlineData(WifiMode.ExistingNetwork, DevicesPaneViewModel.JoinFailedText)]
    [InlineData(WifiMode.SelfHosted, "Not connected to WiFi")]
    public async Task A_device_that_does_not_join_after_an_apply_says_what_to_check(WifiMode mode, string expected)
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        device.NetworkConfiguration.Mode = mode;
        using var pane = new DevicesPaneViewModel(shell)
        {
            ProbeReachableAsync = NoAnswer,
            WifiStatusPollInterval = TimeSpan.FromMilliseconds(1),
            WifiStatusPollDuration = TimeSpan.FromMilliseconds(50),
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        Assert.Equal("Not connected to WiFi", pane.WifiStatusText);

        shell.NetworkSettings.Applied = true;
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        await WaitFor(() => pane.WifiStatusText == expected, "The line must say what to check.");

        device.Script.Enqueue(WifiLinkState.Connected);
        await device.RefreshWifiLinkStateAsync();
        Assert.StartsWith("Joined WiFi", pane.WifiStatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Closing_the_drawer_stops_the_poll()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        using var pane = new DevicesPaneViewModel(shell)
        {
            ProbeReachableAsync = NoAnswer,
            WifiStatusPollInterval = TimeSpan.FromMilliseconds(1),
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        shell.NetworkSettings.Applied = true;
        await WaitFor(() => device.Reads > 3, "The poll must start.");

        pane.CloseSettingsCommand.Execute(null);
        var readsAtClose = device.Reads;
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        // One read may already be in flight when the drawer closes.
        Assert.InRange(device.Reads, readsAtClose, readsAtClose + 1);
    }
    #endregion

    #region Reachability from this computer (real-device check of PR #786)
    [Fact]
    public async Task A_joined_device_that_answers_the_probe_is_found_by_discovery()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };
        var probed = new List<IPAddress>();
        using var pane = new DevicesPaneViewModel(shell: null)
        {
            ProbeReachableAsync = (ip, _) => { probed.Add(ip); return Task.FromResult<int?>(9760); },
        };

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        await WaitFor(() => probed.Count == 1, "A joined device must be probed.");

        Assert.Equal(IPAddress.Parse(Address), probed[0]);
        Assert.Equal("Joined WiFi · " + Address + " · Found by WiFi discovery from this computer", pane.WifiStatusText);
    }

    /// <summary>
    /// The bench board: it reports a joined network and an address, and WiFi discovery from this
    /// computer gets no answer. The line must say what discovery established, not that the board
    /// is unreachable: a lost reply looks the same, and a manual connect can still work.
    /// </summary>
    [Fact]
    public async Task A_joined_device_that_discovery_does_not_confirm_says_so()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };
        using var pane = new DevicesPaneViewModel(shell: null)
        {
            ProbeReachableAsync = (_, _) => Task.FromResult<int?>(null),
        };
        var raised = new List<string?>();
        pane.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        await WaitFor(
            () => pane.WifiStatusText?.EndsWith("Not confirmed by WiFi discovery from this computer") == true,
            "A failed probe must show on the line.");

        Assert.Equal(Joined + " · Not confirmed by WiFi discovery from this computer", pane.WifiStatusText);
        Assert.Contains(nameof(DevicesPaneViewModel.WifiStatusText), raised);
    }

    /// <summary>A probe that faults is no answer: the line stays as the device reports it.</summary>
    [Fact]
    public async Task A_probe_that_faults_leaves_the_reported_state()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };
        var calls = 0;
        using var pane = new DevicesPaneViewModel(shell: null)
        {
            ProbeReachableAsync = (_, _) => { calls++; return Task.FromException<int?>(new System.Net.Sockets.SocketException()); },
        };

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        await WaitFor(() => calls == 1, "The probe must run.");

        Assert.Equal(Joined, pane.WifiStatusText);
    }

    /// <summary>
    /// Only a device that reports a joined network is probed. Its own access point is reachable
    /// only from a computer on that network, and the other states have no address to ask.
    /// </summary>
    [Theory]
    [InlineData(WifiLinkState.AccessPointIdle)]
    [InlineData(WifiLinkState.NoLink)]
    [InlineData(WifiLinkState.Unavailable)]
    public void A_device_that_is_not_joined_is_not_probed(WifiLinkState state)
    {
        var device = new ScriptedWifiDevice(state) { IpAddress = Address };
        var calls = 0;
        using var pane = new DevicesPaneViewModel(shell: null)
        {
            ProbeReachableAsync = (_, _) => { calls++; return Task.FromResult<int?>(9760); },
        };

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Each_probe_answer_has_its_own_line()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };
        await device.RefreshWifiLinkStateAsync();

        Assert.Equal(Joined, DevicesPaneViewModel.DescribeWifiStatus(device, reachable: null));
        Assert.Equal(
            "Joined WiFi · " + Address + " · Found by WiFi discovery from this computer",
            DevicesPaneViewModel.DescribeWifiStatus(device, reachable: true));
        Assert.Equal(
            Joined + " · Not confirmed by WiFi discovery from this computer",
            DevicesPaneViewModel.DescribeWifiStatus(device, reachable: false));
    }
    #endregion

    #region A confirmed address becomes a recent WiFi device (issue #1132)
    private const string Serial = "9090539562006014104";

    /// <summary>
    /// The first setup over USB: the drawer reads the joined address and the probe confirms it.
    /// The address must be kept, so the WiFi tab of ADD DEVICE asks it by unicast on the next scan
    /// and finds the board also when broadcast gets no reply. It must still be there after a
    /// restart.
    /// </summary>
    [Fact]
    public async Task A_joined_device_that_answers_the_probe_is_remembered_as_a_recent_wifi_device()
    {
        using var directory = new TempDirectory();
        var settings = new DaqifiSettings(directory.SettingsPath);
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address, DeviceSerialNo = Serial };
        using var pane = new DevicesPaneViewModel(shell: null)
        {
            ProbeReachableAsync = (_, _) => Task.FromResult<int?>(9761),
            RecentWifiDeviceMemory = () => settings,
        };

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        await WaitFor(() => settings.RecentWifiDevices.Count == 1, "A confirmed address must be remembered.");

        var entry = Assert.Single(new DaqifiSettings(directory.SettingsPath).RecentWifiDevices);
        Assert.Equal((Serial, Address, 9761), (entry.SerialNumber, entry.IpAddress, entry.Port));
    }

    /// <summary>
    /// The device's own report is not proof: the bench board once reported an address that
    /// answered nothing (real-device check of PR #786). An address the probe did not confirm, or a
    /// probe that faulted, must not be kept.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_address_that_the_probe_does_not_confirm_is_not_remembered(bool faults)
    {
        using var directory = new TempDirectory();
        var settings = new DaqifiSettings(directory.SettingsPath);
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address, DeviceSerialNo = Serial };
        var calls = 0;
        using var pane = new DevicesPaneViewModel(shell: null)
        {
            ProbeReachableAsync = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return faults
                    ? Task.FromException<int?>(new System.Net.Sockets.SocketException())
                    : Task.FromResult<int?>(null);
            },
            RecentWifiDeviceMemory = () => settings,
        };

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        await WaitFor(() => Volatile.Read(ref calls) == 1, "The probe must run.");
        await WaitFor(
            () => faults || pane.WifiStatusText?.EndsWith("Not confirmed by WiFi discovery from this computer") == true,
            "The probe answer must show on the line.");

        Assert.Empty(settings.RecentWifiDevices);
    }

    /// <summary>
    /// A later WiFi connect to the same board replaces the entry that the drawer made: one entry
    /// for each serial number, with the address of the connect.
    /// </summary>
    [Fact]
    public async Task A_later_wifi_connect_to_the_same_board_replaces_the_entry()
    {
        using var directory = new TempDirectory();
        var settings = new DaqifiSettings(directory.SettingsPath);
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address, DeviceSerialNo = Serial };
        using var pane = new DevicesPaneViewModel(shell: null)
        {
            ProbeReachableAsync = (_, _) => Task.FromResult<int?>(9760),
            RecentWifiDeviceMemory = () => settings,
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        await WaitFor(() => settings.RecentWifiDevices.Count == 1, "A confirmed address must be remembered.");

        var wifi = new DaqifiStreamingDevice(IPAddress.Parse("192.168.1.77"), 9760, "Nyquist") { DeviceSerialNo = Serial };
        ConnectionManager.RememberWifiDevice(wifi, settings);

        var entry = Assert.Single(settings.RecentWifiDevices);
        Assert.Equal((Serial, "192.168.1.77"), (entry.SerialNumber, entry.IpAddress));
    }

    /// <summary>A throwaway folder for one settings file.</summary>
    private sealed class TempDirectory : IDisposable
    {
        private readonly string _path =
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "drawer-wifi-" + Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(_path);

        public string SettingsPath => Path.Combine(_path, "DAQifiConfiguration.xml");

        public void Dispose()
        {
            try { Directory.Delete(_path, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }
    #endregion

    /// <summary>A probe that never answers, so the tests above send no packet.</summary>
    private static Task<int?> NoAnswer(IPAddress address, CancellationToken token) =>
        Task.FromException<int?>(new InvalidOperationException("No network in unit tests."));

    private static async Task WaitFor(Func<bool> reached, string because)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < deadline)
        {
            if (reached()) return;
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }

        Assert.Fail(because);
    }

    /// <summary>
    /// A USB device whose WiFi query answers from a script instead of a transport. The last
    /// state in the script stays the answer.
    /// </summary>
    private sealed class ScriptedWifiDevice : SerialStreamingDevice
    {
        private WifiLinkState _last;
        private int _reads;

        public ScriptedWifiDevice(WifiLinkState first) : base("COM-TEST-775")
        {
            _last = first;
        }

        public Queue<WifiLinkState> Script { get; } = new();

        /// <summary>Addresses that the reads report, one per read, in step with <see cref="Script"/>.</summary>
        private readonly Queue<string> _addresses = new();

        public void Enqueue(WifiLinkState state, string address)
        {
            lock (Script)
            {
                Script.Enqueue(state);
                _addresses.Enqueue(address);
            }
        }

        public Exception? Refusal { get; set; }

        /// <summary>APPLY NETWORK SETTINGS needs a connected device; the query does not.</summary>
        public bool Connected { get; init; }

        public override bool IsConnected => Connected || base.IsConnected;

        public int Reads => Volatile.Read(ref _reads);

        protected override Task<WifiLinkState?> ReadWifiLinkStateAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            if (Refusal is not null) throw Refusal;
            lock (Script)
            {
                if (Script.Count > 0) _last = Script.Dequeue();
                if (_addresses.Count > 0) IpAddress = _addresses.Dequeue();
            }

            return Task.FromResult<WifiLinkState?>(_last);
        }
    }
}
