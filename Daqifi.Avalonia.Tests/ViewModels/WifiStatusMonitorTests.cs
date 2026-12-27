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
/// What a device's WiFi does now, in words, and how it joins a network after an apply
/// (<see cref="WifiStatusMonitor"/>, issues #775 and #1457). A board with a stored network that had
/// not joined it looked the same as a board on the network.
/// </summary>
/// <remarks>
/// <para>
/// The state comes from Daqifi.Core's <c>GetWifiLinkStateAsync</c> (firmware 3.9.0 and later).
/// These tests replace only that query (<see cref="ScriptedWifiDevice"/>), so the device's own
/// gates and its error handling run as they do in the app.
/// </para>
/// <para>
/// In <see cref="ConnectionManagerSingletonCollection"/> because a firmware update, which stops the
/// reads, is a state of <c>ConnectionManager.Instance</c>.
/// </para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public class WifiStatusMonitorTests
{
    private const string Address = "192.168.1.50";

    /// <summary>
    /// What a USB device that reports a joined network shows. Not "Connected": the bench board
    /// reported an address and joined state while it answered nothing from the Mac on the same
    /// subnet (real-device check of PR #786).
    /// </summary>
    private const string Joined = "Joined WiFi · " + Address + " (reported by the device)";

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

        Assert.Equal(expected, WifiStatusMonitor.Describe(device));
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

        Assert.Equal("Joined WiFi", WifiStatusMonitor.Describe(device));
    }

    [Fact]
    public void A_device_on_wifi_is_connected_at_the_address_the_app_uses()
    {
        var device = new RecordingStreamingDevice(connectionType: ConnectionType.Wifi) { IpAddress = Address };

        Assert.Equal("Connected over WiFi · " + Address, WifiStatusMonitor.Describe(device));
    }

    [Fact]
    public void A_device_on_wifi_with_no_address_known_is_still_connected()
    {
        var device = new RecordingStreamingDevice(connectionType: ConnectionType.Wifi) { IpAddress = "" };

        Assert.Equal("Connected over WiFi", WifiStatusMonitor.Describe(device));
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

        Assert.DoesNotContain("Connected", WifiStatusMonitor.Describe(device));
    }

    [Fact]
    public void A_state_that_is_not_known_hides_the_line()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };

        // Not read yet.
        Assert.Null(WifiStatusMonitor.Describe(device));
        Assert.Null(WifiStatusMonitor.Describe(null));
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

    #region After an apply, and what stops a read
    /// <summary>
    /// During a firmware update the update owns the device's connection, as for every other drawer
    /// command (issue #643). A WiFi query then must not reach the device.
    /// </summary>
    [Fact]
    public void No_read_occurs_during_a_firmware_update()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        using var status = new WifiStatusMonitor(settings: null) { ProbeReachableAsync = NoAnswer };
        ConnectionManager.Instance.DeviceBeingUpdated = device;
        try
        {
            status.Device = device;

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
    public async Task A_new_state_tells_the_line()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { IpAddress = Address };
        using var status = new WifiStatusMonitor(settings: null) { ProbeReachableAsync = NoAnswer };
        status.Device = device;
        var raised = new List<string?>();
        status.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        device.Script.Enqueue(WifiLinkState.Connected);
        await device.RefreshWifiLinkStateAsync();

        Assert.Contains(nameof(WifiStatusMonitor.Text), raised);
        Assert.Equal(Joined, status.Text);
    }

    /// <summary>
    /// Review of PR #786: a link with no address yet is not the result. The phone needs the
    /// address, so the poll goes on until the address arrives.
    /// </summary>
    [Fact]
    public async Task After_apply_a_link_with_no_address_does_not_stop_the_poll()
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
        };
        status.Device = device;

        device.Enqueue(WifiLinkState.Connected, "0.0.0.0");
        device.Enqueue(WifiLinkState.Connected, "0.0.0.0");
        device.Enqueue(WifiLinkState.Connected, Address);
        settings.Applied = true;

        await Eventually.True(() => device.IpAddress == Address, "The poll must go on until the address arrives.");
        Assert.Equal(Joined, status.Text);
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
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.Initializing);
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Duration = TimeSpan.FromMilliseconds(200),
        };
        status.Device = device;

        device.Enqueue(WifiLinkState.Connected, Address);
        device.Enqueue(WifiLinkState.NoLink, "0.0.0.0");
        settings.Applied = true;

        await Eventually.True(() => device.WifiLinkState == WifiLinkState.NoLink, "The poll must not stop on the first Connected.");
        Assert.StartsWith("Not connected to WiFi", status.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// With a wrong password the device takes the settings and never joins. It does not report why, so
    /// the line says what to check. The text goes when the device joins, and an own network has no join.
    /// </summary>
    [Theory]
    [InlineData(WifiMode.ExistingNetwork, WifiStatusMonitor.JoinFailedText)]
    [InlineData(WifiMode.SelfHosted, "Not connected to WiFi")]
    public async Task A_device_that_does_not_join_after_an_apply_says_what_to_check(WifiMode mode, string expected)
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        device.NetworkConfiguration.Mode = mode;
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Duration = TimeSpan.FromMilliseconds(50),
        };
        status.Device = device;
        Assert.Equal("Not connected to WiFi", status.Text);

        settings.Applied = true;
        // A fixed window: with its own network, the end of the poll must not change the line.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        await Eventually.True(() => status.Text == expected, "The line must say what to check.");
        Assert.Equal(mode == WifiMode.ExistingNetwork ? expected : null, status.JoinText);
        Assert.Equal(mode == WifiMode.ExistingNetwork, status.IsJoinFailed);
        Assert.False(status.IsJoined);

        device.Enqueue(WifiLinkState.Connected, Address);
        await device.RefreshWifiLinkStateAsync();
        Assert.StartsWith("Joined WiFi", status.Text, StringComparison.Ordinal);
    }
    #endregion

    #region Joining the network of an apply (issue #1457)
    /// <summary>
    /// From the apply to the result there is one line: the device joins, and then the address. The
    /// first Connected can be about the old link, so it is not the result yet.
    /// </summary>
    [Fact]
    public async Task The_join_line_goes_from_joining_to_the_address()
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { IpAddress = Address };
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Device = device,
        };
        Assert.Null(status.JoinText);
        var lines = new List<string?>();
        status.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WifiStatusMonitor.JoinText) && status.JoinText != lines.LastOrDefault()) { lines.Add(status.JoinText); }
        };
        device.Script.Enqueue(WifiLinkState.Initializing);
        device.Script.Enqueue(WifiLinkState.NoLink);
        device.Script.Enqueue(WifiLinkState.Connected);

        settings.Applied = true;
        await Eventually.True(() => status.JoinText == Joined, "The line must end on the address.");

        Assert.Equal([WifiStatusMonitor.JoiningText, Joined], lines);
        Assert.False(status.IsJoinFailed);
    }

    /// <summary>A device can report a joined network and an address where nothing answers. That is no success yet.</summary>
    [Theory]
    [InlineData(9760, true)]
    [InlineData(null, false)]
    public async Task A_join_is_confirmed_only_when_the_app_finds_the_device(int? port, bool confirmed)
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { IpAddress = Address };
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        var probe = new TaskCompletionSource<int?>();
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = (_, _) => probe.Task,
            RecentWifiDeviceMemory = static () => null,
            Interval = TimeSpan.FromMilliseconds(1),
            Device = device,
        };
        device.Enqueue(WifiLinkState.Connected, Address);
        settings.Note = NetworkSettingsEditor.PasswordNotConfirmedText;
        await Eventually.True(() => status.IsJoined, "The device must join.");
        Assert.False(status.IsJoinConfirmed);

        var raised = new List<string?>();
        status.PropertyChanged += (_, e) => { lock (raised) { raised.Add(e.PropertyName); } };
        probe.SetResult(port);
        await Eventually.True(() => status.JoinText?.Contains("WiFi discovery", StringComparison.Ordinal) == true, "The line must show the answer.");

        Assert.Equal(confirmed, status.IsJoinConfirmed);
        Assert.True(status.IsJoined);
        Assert.Null(status.ApplyNote);
        lock (raised) { Assert.Contains(nameof(WifiStatusMonitor.IsJoinConfirmed), raised); }
    }

    /// <summary>The address can come after the time limit, with a later status of the device (review of PR #1481).</summary>
    [Fact]
    public async Task A_join_after_the_time_limit_is_a_success_too()
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = "0.0.0.0" };
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Duration = TimeSpan.FromMilliseconds(50),
            Device = device,
        };
        settings.Note = NetworkSettingsEditor.PasswordNotConfirmedText;
        await Eventually.True(() => status.IsJoinFailed, "The time is over with no address.");
        Assert.False(status.IsJoined);

        var raised = new List<string?>();
        status.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        device.IpAddress = Address;

        Assert.StartsWith("Joined WiFi", status.JoinText, StringComparison.Ordinal);
        Assert.True(status.IsJoined);
        Assert.False(status.IsJoinFailed);
        Assert.Null(status.ApplyNote);
        Assert.Contains(nameof(WifiStatusMonitor.IsJoined), raised);
        Assert.Contains(nameof(WifiStatusMonitor.ApplyNote), raised);
    }

    /// <summary>"If it does not join the network, check the password" goes when the device joins. A note about other things stays.</summary>
    [Theory]
    [InlineData(NetworkSettingsEditor.PasswordNotConfirmedText, null)]
    [InlineData(NetworkSettingsEditor.NotConfirmedText, NetworkSettingsEditor.NotConfirmedText)]
    public async Task The_password_note_goes_when_the_device_joined(string note, string? noteAfterTheJoin)
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { IpAddress = Address };
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Device = device,
        };
        var shown = new List<(bool Joined, string? Note)>();
        status.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WifiStatusMonitor.ApplyNote)) { shown.Add((status.IsJoined, status.ApplyNote)); }
        };

        settings.Note = note;
        Assert.False(status.IsJoined);
        Assert.Equal(note, status.ApplyNote);
        device.Enqueue(WifiLinkState.Connected, Address);
        await Eventually.True(() => status.IsJoined, "The device must join.");
        Assert.Equal(noteAfterTheJoin, status.ApplyNote);
        Assert.Contains((true, noteAfterTheJoin), shown);

        // The link goes: the join is not a success any more, and the note is of use again.
        device.Enqueue(WifiLinkState.NoLink, "0.0.0.0");
        await device.RefreshWifiLinkStateAsync();
        Assert.False(status.IsJoined);
        Assert.Equal(note, status.ApplyNote);
    }

    /// <summary>
    /// The firmware can report the old link for some time after the apply (daqifi-nyquist-firmware#1060,
    /// review of PR #1472). The old address is not the result, also when it comes more than two times.
    /// </summary>
    [Theory]
    [InlineData(WifiLinkState.Connected, "192.168.7.9", "Joined WiFi · 192.168.7.9 (reported by the device)")]
    [InlineData(WifiLinkState.NoLink, "0.0.0.0", WifiStatusMonitor.JoinFailedText)]
    public async Task The_address_of_the_old_link_is_not_the_result(WifiLinkState end, string endAddress, string expected)
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Duration = end == WifiLinkState.NoLink ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(60),
            Device = device,
        };
        var lines = new List<string?>();
        status.PropertyChanged += (_, _) => lines.Add(status.JoinText);
        for (var i = 0; i < 4; i++) { device.Enqueue(WifiLinkState.Connected, Address); }
        device.Enqueue(end, endAddress);

        settings.Applied = true;
        await Eventually.True(() => status.JoinText == expected, "The line must end on the new network.");

        Assert.Equal([WifiStatusMonitor.JoiningText, expected], lines.Distinct());
    }

    /// <summary>
    /// An apply of the same network can give the same address, and the break can be between two reads.
    /// The address then counts at the end of the time.
    /// </summary>
    [Fact]
    public async Task The_same_address_counts_at_the_end_of_the_time()
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Duration = TimeSpan.FromMilliseconds(100),
            Device = device,
        };

        settings.Applied = true;
        await Eventually.True(() => status.JoinText == Joined, "The same address must count at the limit.");
        Assert.True(device.Reads > 3, "Two reads of the old address must not end the join.");
    }

    /// <summary>The next apply takes the old result away at once, and its own join has the full time.</summary>
    [Fact]
    public async Task A_second_apply_starts_again()
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { IpAddress = Address, Connected = true };
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Duration = TimeSpan.FromMilliseconds(20),
            Device = device,
        };
        settings.Note = "sent";
        await Eventually.True(() => status.IsJoinFailed, "The first join must fail.");

        settings.IsApplying = true;
        settings.ClearResult();
        Assert.Null(status.JoinText);

        status.Duration = TimeSpan.FromSeconds(60);
        settings.Note = "sent";
        settings.IsApplying = false;
        Assert.Equal(WifiStatusMonitor.JoiningText, status.JoinText);
        Assert.False(status.IsJoinFailed);
        device.Script.Enqueue(WifiLinkState.Connected);
        await Eventually.True(() => status.JoinText == Joined, "The second join must show its own result.");
    }

    /// <summary>
    /// A phone can sleep between two reads and wake after the time is over. The result then comes from
    /// a new read and not from the state before the sleep.
    /// </summary>
    [Fact]
    public async Task The_time_can_end_only_on_a_new_read()
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { IpAddress = Address };
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(400),
            Duration = TimeSpan.FromMilliseconds(200),
            Device = device,
        };
        var failed = false;
        status.PropertyChanged += (_, _) => failed |= status.IsJoinFailed;

        settings.Applied = true;
        Assert.Equal(WifiStatusMonitor.JoiningText, status.JoinText);
        device.Script.Enqueue(WifiLinkState.Connected);

        await Eventually.True(() => status.JoinText == Joined, "The read after the sleep is the result.");
        Assert.False(failed);
    }

    /// <summary>No query during an SD card operation: the read waits, and then it comes.</summary>
    [Fact]
    public async Task A_read_waits_for_the_end_of_an_SD_card_operation()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        var operation = device.StartSdOperation();
        using var status = new WifiStatusMonitor(settings: null)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Device = device,
        };
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        Assert.Equal(0, device.Reads);

        operation.Dispose();

        await Eventually.True(() => status.Text == "Not connected to WiFi", "The read must come after the operation.");
        Assert.Equal(1, device.Reads);
    }

    /// <summary>A stream stops the queries. The state is then not known, so there is no result to show.</summary>
    [Fact]
    public async Task A_stream_ends_the_queries_and_shows_no_result()
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        using var status = new WifiStatusMonitor(settings)
        {
            ProbeReachableAsync = NoAnswer,
            Interval = TimeSpan.FromMilliseconds(1),
            Duration = TimeSpan.FromMilliseconds(100),
            Device = device,
        };
        device.IsStreaming = true;
        var reads = device.Reads;

        settings.Applied = true;
        await Task.Delay(TimeSpan.FromMilliseconds(300));

        Assert.Equal(reads, device.Reads);
        Assert.Null(status.JoinText);
        Assert.False(status.IsJoinFailed);
    }

    /// <summary>Firmware older than 3.9.0 does not report the state, so there is no "joins now" with no end.</summary>
    [Fact]
    public void A_device_that_does_not_report_its_state_has_no_join_line()
    {
        var settings = new NetworkSettingsEditor(static () => false);
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { Refusal = new DeviceCommandFailedException("query", "no answer") };
        device.NetworkConfiguration.Mode = WifiMode.ExistingNetwork;
        using var status = new WifiStatusMonitor(settings) { ProbeReachableAsync = NoAnswer, Device = device };

        settings.Applied = true;

        Assert.Null(status.JoinText);
    }
    #endregion

    #region Reachability from this computer (real-device check of PR #786)
    [Fact]
    public async Task A_joined_device_that_answers_the_probe_is_found_by_discovery()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };
        var probed = new List<IPAddress>();
        using var status = new WifiStatusMonitor(settings: null)
        {
            ProbeReachableAsync = (ip, _) => { probed.Add(ip); return Task.FromResult<int?>(9760); },
        };

        status.Device = device;
        await Eventually.True(() => probed.Count == 1, "A joined device must be probed.");

        Assert.Equal(IPAddress.Parse(Address), probed[0]);
        Assert.Equal("Joined WiFi · " + Address + " · Found by WiFi discovery from this computer", status.Text);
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
        using var status = new WifiStatusMonitor(settings: null)
        {
            ProbeReachableAsync = (_, _) => Task.FromResult<int?>(null),
        };
        var raised = new List<string?>();
        status.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        status.Device = device;
        await Eventually.True(
            () => status.Text?.EndsWith("Not confirmed by WiFi discovery from this computer") == true,
            "A failed probe must show on the line.");

        Assert.Equal(Joined + " · Not confirmed by WiFi discovery from this computer", status.Text);
        Assert.Contains(nameof(WifiStatusMonitor.Text), raised);
    }

    /// <summary>A probe that faults is no answer: the line stays as the device reports it.</summary>
    [Fact]
    public async Task A_probe_that_faults_leaves_the_reported_state()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };
        var calls = 0;
        using var status = new WifiStatusMonitor(settings: null)
        {
            ProbeReachableAsync = (_, _) => { calls++; return Task.FromException<int?>(new System.Net.Sockets.SocketException()); },
        };

        status.Device = device;
        await Eventually.True(() => calls == 1, "The probe must run.");

        Assert.Equal(Joined, status.Text);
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
        using var status = new WifiStatusMonitor(settings: null)
        {
            ProbeReachableAsync = (_, _) => { calls++; return Task.FromResult<int?>(9760); },
        };

        status.Device = device;

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Each_probe_answer_has_its_own_line()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.Connected) { IpAddress = Address };
        await device.RefreshWifiLinkStateAsync();

        Assert.Equal(Joined, WifiStatusMonitor.Describe(device, reachable: null));
        Assert.Equal(
            "Joined WiFi · " + Address + " · Found by WiFi discovery from this computer",
            WifiStatusMonitor.Describe(device, reachable: true));
        Assert.Equal(
            Joined + " · Not confirmed by WiFi discovery from this computer",
            WifiStatusMonitor.Describe(device, reachable: false));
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
        using var status = new WifiStatusMonitor(settings: null)
        {
            ProbeReachableAsync = (_, _) => Task.FromResult<int?>(9761),
            RecentWifiDeviceMemory = () => settings,
        };

        status.Device = device;
        await Eventually.True(() => settings.RecentWifiDevices.Count == 1, "A confirmed address must be remembered.");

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
        using var status = new WifiStatusMonitor(settings: null)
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

        status.Device = device;
        await Eventually.True(() => Volatile.Read(ref calls) == 1, "The probe must run.");
        await Eventually.True(
            () => faults || status.Text?.EndsWith("Not confirmed by WiFi discovery from this computer") == true,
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
        using var status = new WifiStatusMonitor(settings: null)
        {
            ProbeReachableAsync = (_, _) => Task.FromResult<int?>(9760),
            RecentWifiDeviceMemory = () => settings,
        };
        status.Device = device;
        await Eventually.True(() => settings.RecentWifiDevices.Count == 1, "A confirmed address must be remembered.");

        var wifi = new DaqifiStreamingDevice(IPAddress.Parse("192.168.1.77"), 9760, "Nyquist") { DeviceSerialNo = Serial };
        ConnectionManager.RememberWifiDevice(wifi, settings);

        var entry = Assert.Single(settings.RecentWifiDevices);
        Assert.Equal((Serial, "192.168.1.77"), (entry.SerialNumber, entry.IpAddress));
    }

    /// <summary>A throwaway folder for one settings file.</summary>
    private sealed class TempDirectory : IDisposable
    {
        private readonly string _path =
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "wifi-status-" + Guid.NewGuid().ToString("N"));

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
}
