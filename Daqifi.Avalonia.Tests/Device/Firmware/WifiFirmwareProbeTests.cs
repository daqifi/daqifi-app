using System.Collections.ObjectModel;
using Daqifi.Core.Firmware;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>
/// The state machine of the connect-time WiFi module probe (<see cref="WifiFirmwareProbe"/>): one
/// probe per device per connection, one pass at a time, and a cancel that a flash can wait on.
/// </summary>
/// <remarks>
/// No hardware and no process-wide state: an isolated <see cref="ConnectionManager"/> holds the
/// devices, and a scripted <see cref="IWifiChipInfoProvider"/> answers for each module. The probe's
/// UI-thread check answers "yes", so it never reaches the dispatcher. Each answer is a readable
/// version, so Core's retry pause runs only in the cancel test, which cancels inside it.
/// </remarks>
public class WifiFirmwareProbeTests
{
    private static readonly string Current =
        FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion.ToString();
    private const string Old = "19.5.4";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ConnectionManager _connections = new(() => Array.Empty<IChannel>(), _ => { }, action => action());
    private readonly ObservableCollection<Notifications> _notifications = [];
    private bool _debugMode = true;
    private bool _uploading;
    private int _notificationCount;
    private int _resultsApplied;

    private WifiFirmwareProbe CreateProbe() =>
        new(_connections,
            _notifications,
            refreshNotificationCount: () => _notificationCount = _notifications.Count,
            isDebugModeEnabled: () => _debugMode,
            isFirmwareUploading: () => _uploading,
            probeResultApplied: () => _resultsApplied++,
            appLogger: new RecordingAppLogger(),
            firmwareLogger: NullLogger.Instance,
            checkUiThreadAccess: () => true);

    private ScriptedWincDevice Connect(string serial, params WifiChipInfo?[] answers)
    {
        var device = new ScriptedWincDevice(serial, answers);
        _connections.ConnectedDevices.Add(device);
        return device;
    }

    [Fact]
    public async Task A_device_is_probed_once_per_connection()
    {
        var device = Connect("SN-1", Chip(Current));
        var probe = CreateProbe();

        await probe.CheckAsync();
        await probe.CheckAsync();

        Assert.Equal(1, device.Queries);
        Assert.Equal(Current, device.WifiFirmwareVersion);
        Assert.False(device.IsWifiFirmwareOutdated);
        Assert.Equal(1, _resultsApplied);
    }

    [Fact]
    public async Task A_device_that_reconnects_is_probed_again()
    {
        var device = Connect("SN-1", Chip(Current), Chip(Current));
        var probe = CreateProbe();
        await probe.CheckAsync();

        _connections.ConnectedDevices.Remove(device);
        await probe.CheckAsync();
        _connections.ConnectedDevices.Add(device);
        await probe.CheckAsync();

        Assert.Equal(2, device.Queries);
    }

    /// <summary>The cache key is the serial, compared without case, so one board is one probe.</summary>
    [Fact]
    public async Task Two_entries_for_the_same_board_are_probed_once()
    {
        var first = Connect("SN-1", Chip(Current));
        var second = Connect("sn-1", Chip(Current));

        await CreateProbe().CheckAsync();

        Assert.Equal(1, first.Queries + second.Queries);
    }

    /// <summary>
    /// Single flight: a pass asked for while one runs returns at once and probes nothing — not even
    /// a device that connected meanwhile. That device waits for the next pass.
    /// </summary>
    [Fact]
    public async Task A_pass_asked_for_while_one_is_running_does_nothing()
    {
        var first = Connect("SN-1", Chip(Current));
        var gate = new TaskCompletionSource<WifiChipInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Gate = gate.Task;
        var probe = CreateProbe();

        var running = probe.CheckAsync();
        await first.FirstQuery.WaitAsync(Timeout);
        var second = Connect("SN-2", Chip(Current));
        var overlapping = probe.CheckAsync();

        Assert.False(running.IsCompleted);
        Assert.True(overlapping.IsCompleted);
        Assert.Equal(0, second.Queries);

        gate.SetResult(Chip(Current));
        await running.WaitAsync(Timeout);
        await probe.CheckAsync();

        Assert.Equal(1, first.Queries);
        Assert.Equal(1, second.Queries);
    }

    /// <summary>
    /// What a flash relies on: <see cref="WifiFirmwareProbe.QuiesceAsync"/> cancels the running pass
    /// and returns only once it has stopped, with no further query sent. The cancelled device is
    /// forgotten, so the next pass probes it again.
    /// </summary>
    [Fact]
    public async Task Quiesce_stops_a_running_probe_and_the_device_is_probed_again_later()
    {
        // The first attempt reads nothing, so Core waits out its two-second retry pause; the
        // cancel lands in that pause.
        var device = Connect("SN-1", null, Chip(Current));
        var probe = CreateProbe();
        var versionBefore = device.WifiFirmwareVersion;

        probe.Start();
        await device.FirstQuery.WaitAsync(Timeout);
        await probe.QuiesceAsync().WaitAsync(Timeout);

        Assert.Equal(1, device.Queries);
        Assert.Equal(versionBefore, device.WifiFirmwareVersion);
        Assert.Equal(0, _resultsApplied);

        await probe.CheckAsync();

        Assert.Equal(2, device.Queries);
        Assert.Equal(Current, device.WifiFirmwareVersion);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Nothing_is_probed_outside_debug_mode_or_during_a_flash(bool debugMode, bool uploading)
    {
        var device = Connect("SN-1", Chip(Current));
        _debugMode = debugMode;
        _uploading = uploading;

        await CreateProbe().CheckAsync();

        Assert.Equal(0, device.Queries);
    }

    [Fact]
    public async Task The_device_being_updated_is_not_probed()
    {
        var device = Connect("SN-1", Chip(Current));
        _connections.DeviceBeingUpdated = device;

        await CreateProbe().CheckAsync();

        Assert.Equal(0, device.Queries);
    }

    [Fact]
    public async Task An_old_module_raises_one_notice_and_a_current_one_clears_it()
    {
        var device = Connect("SN-1", Chip(Old), Chip(Current));
        var probe = CreateProbe();

        await probe.CheckAsync();

        Assert.True(device.IsWifiFirmwareOutdated);
        var notice = Assert.Single(_notifications);
        Assert.True(notice.IsWifiFirmwareUpdate);
        Assert.Equal(1, _notificationCount);

        // Debug mode off then on again: the notice goes, and the module is read again.
        probe.Reset(_connections.ConnectedDevices);
        Assert.Empty(_notifications);
        Assert.Equal(0, _notificationCount);
        await probe.CheckAsync();

        Assert.Equal(2, device.Queries);
        Assert.False(device.IsWifiFirmwareOutdated);
        Assert.Empty(_notifications);
    }

    /// <summary>After a WiFi-only flash the notice goes and the next pass reads the module again.</summary>
    [Fact]
    public async Task Forget_drops_the_notice_and_allows_a_new_probe()
    {
        var device = Connect("SN-1", Chip(Old), Chip(Current));
        var probe = CreateProbe();
        await probe.CheckAsync();
        Assert.Single(_notifications);

        probe.Forget(device);

        Assert.Empty(_notifications);
        Assert.Equal(0, _notificationCount);
        await probe.CheckAsync();
        Assert.Equal(2, device.Queries);
    }

    private static WifiChipInfo Chip(string version) =>
        new() { ChipId = 0x1503A0, FirmwareVersion = version, BuildDate = "2020-01-01" };

    /// <summary>
    /// A connected USB device with a WINC module whose answer to each version query is scripted;
    /// null is an attempt that reads nothing. Re-implementing <see cref="IWifiChipInfoProvider"/>
    /// sends the probe's query to the script. With no Core device, <c>PowerOnWifiModule</c> sends
    /// nothing.
    /// </summary>
    private sealed class ScriptedWincDevice : SerialStreamingDevice, IWifiChipInfoProvider
    {
        private readonly WifiChipInfo?[] _answers;
        private readonly TaskCompletionSource _firstQuery = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ScriptedWincDevice(string serial, WifiChipInfo?[] answers)
            : base("COM-TEST-" + serial, "Nq1", serial, firmwareVersion: "3.9.0")
        {
            _answers = answers;
            Metadata = Metadata with { Capabilities = Metadata.Capabilities with { HasWincWifiModule = true } };
        }

        public override bool IsConnected => true;

        /// <summary>How many times the module was asked for its version.</summary>
        public int Queries { get; private set; }

        /// <summary>Completes when the first query arrives.</summary>
        public Task FirstQuery => _firstQuery.Task;

        /// <summary>When set, the first query answers with this task's result instead of the script's.</summary>
        public Task<WifiChipInfo?>? Gate { get; set; }

        public new Task<WifiChipInfo?> GetWifiChipInfoAsync(CancellationToken cancellationToken = default)
        {
            var answer = Queries < _answers.Length ? _answers[Queries] : null;
            var gate = Queries == 0 ? Gate : null;
            Queries++;
            _firstQuery.TrySetResult();
            return gate ?? Task.FromResult(answer);
        }
    }
}
