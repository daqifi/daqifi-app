using System.Net;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device.WiFiDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #516: the mobile discovery sweep runs Core's <see cref="WifiDeviceFinder"/> pass after pass,
/// and that repetition is what these tests pin.
/// </summary>
/// <remarks>
/// These tests drive the real <c>ScanCommand</c> with a scripted finder, so no test binds a socket or
/// reaches a real board. <see cref="DiscoverySweepTests"/> tests the sweep without the shell.
/// <para>
/// In the <c>ConnectionManager</c> singleton collection because a scan enters
/// <see cref="NetworkDiscoveryScope.Current"/>, a process-wide static that
/// <see cref="MobileShellDiscoveryAfterConnectTests"/> (a member of that collection) replaces and
/// counts. Run in parallel, a sweep here would enter that class's counting scope and break its
/// balance check.
/// </para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellWiFiDiscoveryTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan TestWindow = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan TestPause = TimeSpan.FromMilliseconds(10);

    private static readonly IDeviceInfo Board = ScriptedWifiFinder.Board;

    private readonly object _uiGate = new();
    private readonly CountingDiscoveryScope _scope = new();
    private readonly INetworkDiscoveryScope? _previousScope = NetworkDiscoveryScope.Current;
    private readonly MobileShellViewModel _shell = new() { StreamingFrequencyMemory = TestSettings.Private() };

    public MobileShellWiFiDiscoveryTests()
    {
        NetworkDiscoveryScope.Current = _scope;
        _shell.Discovery.WifiPassWindow = TestWindow;
        _shell.Discovery.WifiPassPause = TestPause;
        _shell.Discovery.CreateMdnsFinder = static () => null;
        // No dispatcher runs in the test project, so a posted job would never run. Run it inline,
        // under a gate the assertions also take, because the finder reports on a pool thread.
        _shell.PostToUiThread = action => { lock (_uiGate) { action(); } };
    }

    public void Dispose()
    {
        _shell.Dispose();
        NetworkDiscoveryScope.Current = _previousScope;
    }

    // ---- Through the real Scan command ----------------------------------------------------------

    /// <summary>
    /// The finder reports a device on every pass that hears it, and the board answers every pass, so
    /// the list must dedupe across passes or it would grow by one row every 4.5 s.
    /// </summary>
    [Fact]
    public async Task A_device_that_answers_every_pass_is_listed_once()
    {
        var finder = new ScriptedWifiFinder(_ => Board);
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);

        Assert.True(await WaitUntilAsync(() => finder.Passes >= 3), $"Only {finder.Passes} pass(es) ran.");
        lock (_uiGate) { Assert.Single(_shell.Devices); }
    }

    [Fact]
    public async Task A_board_that_moves_from_AP_to_STA_between_passes_updates_its_one_connect_target()
    {
        var moved = (DeviceInfo)Board with { IpAddress = IPAddress.Parse("192.168.2.23"), Port = 9762 };
        var finder = new ScriptedWifiFinder(pass => pass == 0 ? Board : moved);
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);

        Assert.True(await WaitUntilAsync(() => finder.Passes >= 3));
        lock (_uiGate)
        {
            var item = Assert.Single(_shell.Devices);
            Assert.Equal("192.168.2.23", item.Ip);
            Assert.Equal(9762, item.Device.Port);
            Assert.Equal("DAQiFi-95AC · 192.168.2.23:9762", item.Detail);
        }
    }

    [Fact]
    public async Task A_same_pass_UDP_reply_enriches_an_mDNS_row_without_adding_another_row()
    {
        var sparse = (DeviceInfo)Board with { SerialNumber = "", MacAddress = null };
        _shell.Discovery.CreateMdnsFinder = () => new ScriptedWifiFinder(_ => sparse);
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => Board);

        _shell.ScanCommand.Execute(null);

        Assert.True(await WaitUntilAsync(() =>
        {
            lock (_uiGate) { return _shell.Devices.FirstOrDefault()?.Device.SerialNumber == Board.SerialNumber; }
        }));
        lock (_uiGate) { Assert.Equal(Board.MacAddress, Assert.Single(_shell.Devices).Device.MacAddress); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_mismatch_rejects_only_the_stale_target_until_the_next_sweep(bool replacementArrived)
    {
        var first = (DeviceInfo)Board with { SerialNumber = "123" };
        var replacement = first with { SerialNumber = "456" };
        _shell.Discovery.RefreshDiscoveryRow(first);
        if (replacementArrived) { _shell.Discovery.RefreshDiscoveryRow(replacement); }

        _shell.RejectStaleTarget(first.IpAddress!.ToString(), first.Port!.Value, new WifiIdentityException(123, 456));
        _shell.Discovery.RefreshDiscoveryRow(first);

        Assert.Contains("Scan again", _shell.Status);
        Assert.False(_shell.IsConnected);
        if (!replacementArrived)
        {
            _shell.Discovery.RefreshDiscoveryRow(first with { SerialNumber = "" });
            Assert.Empty(_shell.Devices);
            _shell.Discovery.RefreshDiscoveryRow(replacement);
        }
        Assert.Equal("456", Assert.Single(_shell.Devices).Device.SerialNumber);
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => first);
        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => { lock (_uiGate) { return _shell.Devices.FirstOrDefault()?.Device.SerialNumber == "123"; } }));
    }

    /// <summary>
    /// What the change buys: the row shows the host name the board sent, and the connect uses the
    /// port it advertised, where the old sweep showed <c>DAQiFi @ &lt;ip&gt;</c> and assumed 9760.
    /// </summary>
    [Fact]
    public async Task A_listed_device_carries_the_identity_and_port_from_its_reply()
    {
        var finder = new ScriptedWifiFinder(_ => Board);
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);

        Assert.True(await WaitUntilAsync(() => { lock (_uiGate) { return _shell.Devices.Count > 0; } }), "Nothing was listed.");
        MobileDeviceItem item;
        lock (_uiGate) { item = _shell.Devices[0]; }
        // The label the device keeps after it connects, as on the mobile bar (issue #816); the host
        // name the board sent moves to the grey line.
        Assert.Equal("Nyquist 1 E898", item.Name);
        Assert.Equal("192.168.1.30", item.Ip);
        Assert.Equal("DAQiFi-95AC · 192.168.1.30:9761", item.Detail);
        Assert.Equal("9090539562006014104", item.Device.SerialNumber);
        Assert.Equal(9761, item.Device.Port);
    }

    /// <summary>
    /// With no serial, or a type the app does not name, the row keeps the host name the board sent,
    /// as before #816, and the grey line does not repeat it. With no host name either, the row
    /// shows the placeholder.
    /// </summary>
    [Theory]
    [InlineData("DAQiFi-95AC", "", DeviceType.Nyquist1, "DAQiFi-95AC")]
    [InlineData("DAQiFi-95AC", "9090539562006014104", DeviceType.Unknown, "DAQiFi-95AC")]
    [InlineData("", "", DeviceType.Unknown, "DAQiFi Device")]
    public void A_row_without_a_full_label_keeps_the_reported_name(
        string hostName, string serial, DeviceType type, string expectedName)
    {
        var item = new MobileDeviceItem(_shell, new DeviceInfo
        {
            Name = hostName,
            SerialNumber = serial,
            IpAddress = IPAddress.Parse("192.168.1.30"),
            Port = 9761,
            Type = type,
            ConnectionType = ConnectionType.Wifi,
        }, "key");

        Assert.Equal(expectedName, item.Name);
        Assert.Equal("192.168.1.30:9761", item.Detail);
    }

    /// <summary>
    /// One scope for the whole sweep, not one per pass: on Android it is the multicast lock, and
    /// releasing it between passes would put the power-save filter back while the next pass listens.
    /// Stopping releases it and disposes the finder.
    /// </summary>
    [Fact]
    public async Task The_discovery_scope_is_held_across_passes_and_released_on_stop()
    {
        var finder = new ScriptedWifiFinder(_ => null);
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => finder.Passes >= 3), $"Only {finder.Passes} pass(es) ran.");
        Assert.Equal(1, _scope.Entered);
        Assert.Equal(0, _scope.Disposed);

        _shell.ScanCommand.Execute(null);   // the same button stops the sweep

        Assert.False(_shell.IsScanning);
        Assert.True(await WaitUntilAsync(() => _scope.Disposed == 1), "Stopping left the discovery scope held.");
        Assert.True(await WaitUntilAsync(() => finder.IsDisposed), "Stopping left the finder undisposed.");
    }

    /// <summary>
    /// The status line while a sweep runs speaks to the user, not in port numbers (#783). It read
    /// "Scanning (UDP 30303)…".
    /// </summary>
    [Fact]
    public void The_scanning_status_names_no_protocol_or_port()
    {
        var finder = new ScriptedWifiFinder(_ => null);
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);

        lock (_uiGate)
        {
            Assert.True(_shell.IsScanning);
            Assert.Equal("Looking for DAQiFi devices on this WiFi network…", _shell.Status);
            Assert.DoesNotContain("UDP", _shell.Status, StringComparison.Ordinal);
            Assert.DoesNotContain("30303", _shell.Status, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A finder that faults ends the sweep and says so, rather than leaving the button offering to
    /// stop a sweep that is no longer running (#359).
    /// </summary>
    [Fact]
    public async Task A_finder_that_faults_ends_the_sweep_and_says_why()
    {
        var finder = new ScriptedWifiFinder(_ => null) { Fault = new InvalidOperationException("no socket") };
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);

        Assert.True(await WaitUntilAsync(() => { lock (_uiGate) { return !_shell.IsScanning; } }), "The sweep did not end.");
        // In plain words, never the exception's own text (#1177).
        lock (_uiGate) { Assert.Equal($"Scan failed. {MobileFailureText.UnexpectedFailure}", _shell.Status); }
        Assert.True(await WaitUntilAsync(() => _scope.Disposed == _scope.Entered), "The faulted sweep left its scope held.");
    }

    // ---- When the sweep ends by itself (#591) ---------------------------------------------------

    /// <summary>
    /// The defect. On a network with no device the sweep never ended: no result, and on Android
    /// the multicast lock stayed held until the user came back and tapped Stop. It must end at its
    /// time limit, say that nothing was found and what to check, and release the scope.
    /// </summary>
    [Fact]
    public async Task A_sweep_that_finds_nothing_ends_at_its_time_limit_and_says_so()
    {
        var finder = new ScriptedWifiFinder(_ => null);
        _shell.Discovery.CreateWifiFinder = () => finder;
        _shell.Discovery.WifiSweepLimit = TimeSpan.FromMilliseconds(300);

        _shell.ScanCommand.Execute(null);

        Assert.True(await WaitUntilAsync(() => { lock (_uiGate) { return !_shell.IsScanning; } }), "The sweep never ended.");
        Assert.True(finder.Passes >= 2, $"The sweep ended after {finder.Passes} pass(es); one pass is not reliable (#516).");
        lock (_uiGate)
        {
            Assert.StartsWith("No DAQiFi device found on this WiFi network.", _shell.Status, StringComparison.Ordinal);
            // A new device is on its own network, which no scan of this one can find (#1270).
            Assert.Contains("Join its own WiFi network (the name starts with DAQiFi), then scan again.", _shell.Status, StringComparison.Ordinal);
            Assert.Contains("connect by IP", _shell.Status, StringComparison.Ordinal);
            Assert.Equal("NO DEVICE FOUND", _shell.PlotPlaceholderTitle);
            Assert.True(_shell.ShowFirstUseGuide, "The result must show the steps for a new device.");
        }
        Assert.True(await WaitUntilAsync(() => _scope.Disposed == _scope.Entered), "The ended sweep left the discovery scope held.");
        Assert.True(await WaitUntilAsync(() => finder.IsDisposed), "The ended sweep left the finder undisposed.");
    }

    /// <summary>
    /// A sweep that found a device ends at its limit too, and leaves the list for the user to pick
    /// from.
    /// </summary>
    [Fact]
    public async Task A_sweep_that_found_a_device_ends_at_its_time_limit_and_keeps_the_list()
    {
        var finder = new ScriptedWifiFinder(_ => Board);
        _shell.Discovery.CreateWifiFinder = () => finder;
        _shell.Discovery.WifiSweepLimit = TimeSpan.FromMilliseconds(300);

        _shell.ScanCommand.Execute(null);

        Assert.True(await WaitUntilAsync(() => { lock (_uiGate) { return !_shell.IsScanning; } }), "The sweep never ended.");
        lock (_uiGate)
        {
            Assert.Single(_shell.Devices);
            Assert.Equal("Scan finished — 1 device found — tap one to connect.", _shell.Status);
            Assert.Equal("NO DEVICE CONNECTED", _shell.PlotPlaceholderTitle);
        }
        Assert.True(await WaitUntilAsync(() => _scope.Disposed == _scope.Entered), "The ended sweep left the discovery scope held.");
    }

    /// <summary>
    /// The second half of the defect: HOME during a sweep. The sweep must end and release the scope
    /// at once, and the status must say why when the user comes back.
    /// </summary>
    [Fact]
    public async Task The_app_going_to_the_background_ends_the_sweep_and_releases_the_scope()
    {
        var finder = new ScriptedWifiFinder(_ => null);
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => _scope.Entered == 1), "Arrangement: the sweep never entered the discovery scope.");

        lock (_uiGate) { _shell.StopScanForBackground(); }

        Assert.False(_shell.IsScanning);
        Assert.True(await WaitUntilAsync(() => _scope.Disposed == 1), "The sweep kept the discovery scope in the background.");
        lock (_uiGate)
        {
            Assert.Equal("Scan stopped — the app went to the background. Tap Scan to search again.", _shell.Status);
        }
    }

    /// <summary>
    /// Review on #607. A reply that the finder posted just before the app went to the background
    /// runs after the stop. It must not add a row or replace the background-stop status.
    /// </summary>
    [Fact]
    public async Task A_reply_posted_before_the_background_stop_does_not_overwrite_it()
    {
        var posted = new Queue<Action>();
        _shell.PostToUiThread = action => { lock (posted) { posted.Enqueue(action); } };
        var finder = new ScriptedWifiFinder(_ => Board);
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => { lock (posted) { return posted.Count > 0; } }), "The board's reply was never posted.");

        _shell.StopScanForBackground();
        RunPosted(posted);

        Assert.Empty(_shell.Devices);
        Assert.Equal("Scan stopped — the app went to the background. Tap Scan to search again.", _shell.Status);
    }

    /// <summary>
    /// The fault path obeys the same rule: a sweep that the user already stopped must not replace
    /// the stop's status with "Scan failed".
    /// </summary>
    [Fact]
    public async Task A_fault_from_a_sweep_that_was_already_stopped_does_not_overwrite_the_status()
    {
        var posted = new Queue<Action>();
        _shell.PostToUiThread = action => { lock (posted) { posted.Enqueue(action); } };
        var finder = new ScriptedWifiFinder(_ => null) { Fault = new InvalidOperationException("no socket") };
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => { lock (posted) { return posted.Count > 0; } }), "The fault was never posted.");

        _shell.ScanCommand.Execute(null);   // the user taps Stop
        RunPosted(posted);

        Assert.False(_shell.IsScanning);
        Assert.Equal("Scan stopped — no devices found.", _shell.Status);
    }

    // #1087. Hold the UI posting until the connection has failed, just as a late
    // device or the 30 s timeout can arrive immediately after a refused tap.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_reply_or_empty_timeout_preserves_the_refusal_until_a_new_scan(bool reply)
    {
        var posted = new Queue<Action>();
        _shell.PostToUiThread = action => { lock (posted) { posted.Enqueue(action); } };
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => reply ? Board : null);
        if (!reply) { _shell.Discovery.WifiSweepLimit = TimeSpan.FromMilliseconds(200); }
        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => { lock (posted) { return posted.Count > 0; } }));

        var port = MobileShellConnectFailureTests.ClosedLoopbackPort();
        _shell.ManualIp = IPAddress.Loopback.ToString();
        _shell.ManualPort = port.ToString();
        await _shell.ManualConnectCommand.ExecuteAsync(null);
        var refusal = _shell.Status;
        Assert.Contains("connection refused", refusal, StringComparison.Ordinal);
        Assert.True(_shell.IsScanning);

        RunPosted(posted);
        Assert.Equal(refusal, _shell.Status);
        Assert.Equal(reply, _shell.IsScanning);
        if (reply)
        {
            Assert.Single(_shell.Devices);
            _shell.ScanCommand.Execute(null);
        }
        _shell.ScanCommand.Execute(null);
        Assert.Equal(MobileShellViewModel.ScanningStatus, _shell.Status);
    }

    [Fact]
    public async Task Stopping_and_restarting_discovery_during_a_connect_keeps_its_progress()
    {
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => null);
        _shell.ManualIp = IPAddress.Loopback.ToString();
        _shell.ManualPort = MobileShellConnectFailureTests.ClosedLoopbackPort().ToString();
        _shell.ScanCommand.Execute(null);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingDeviceReleases.Process.Add(_shell.ManualIp, release.Task);
        var pending = _shell.ManualConnectCommand.ExecuteAsync(null);
        try
        {
            var progress = _shell.Status;
            Assert.StartsWith("Connecting to", progress, StringComparison.Ordinal);
            _shell.ScanCommand.Execute(null);
            Assert.False(_shell.IsScanning);
            Assert.Equal(progress, _shell.Status);
            _shell.ScanCommand.Execute(null);
            Assert.True(_shell.IsScanning);
            Assert.Equal(progress, _shell.Status);
            _shell.StopScanForBackground();
            Assert.Equal(progress, _shell.Status);
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(Wait);
        }
        Assert.Contains("connection refused", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// The end of a sweep that the user stopped and replaced can run late. It must not end the new
    /// sweep, which would release the multicast lock that the new sweep holds.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_late_end_of_a_replaced_sweep_leaves_the_new_sweep_running(bool faulted)
    {
        var posted = new Queue<Action>();
        _shell.PostToUiThread = action => { lock (posted) { posted.Enqueue(action); } };
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => null) { Fault = faulted ? new InvalidOperationException("no socket") : null };
        _shell.Discovery.WifiSweepLimit = TimeSpan.FromMilliseconds(200);
        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => { lock (posted) { return posted.Count > 0; } }), "The end was never posted.");

        _shell.ScanCommand.Execute(null);   // Stop
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => null);
        _shell.Discovery.WifiSweepLimit = TimeSpan.FromMinutes(5);
        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => _scope.Entered == 2), "The new sweep never started.");
        RunPosted(posted);

        Assert.True(_shell.IsScanning);
        Assert.False(_shell.ScanFoundNothing);
        Assert.Equal(MobileShellViewModel.ScanningStatus, _shell.Status);
        Assert.Equal(1, _scope.Disposed);
    }

    /// <summary>A reply that a replaced sweep heard is not a result of the new sweep.</summary>
    [Fact]
    public async Task A_late_reply_of_a_replaced_sweep_is_not_listed_by_the_new_sweep()
    {
        var posted = new Queue<Action>();
        _shell.PostToUiThread = action => { lock (posted) { posted.Enqueue(action); } };
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => Board);
        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => { lock (posted) { return posted.Count > 0; } }), "The reply was never posted.");

        _shell.ScanCommand.Execute(null);   // Stop
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => null);
        _shell.ScanCommand.Execute(null);
        RunPosted(posted);

        Assert.Empty(_shell.Devices);
        Assert.Equal(MobileShellViewModel.ScanningStatus, _shell.Status);
    }

    /// <summary>A new scan starts with an empty list, and a stop keeps what the scan found.</summary>
    [Theory]
    [InlineData(false, "Scan stopped — 1 device.")]
    [InlineData(true, "Scan stopped — the app went to the background. 1 device found — tap one to connect.")]
    public void A_stop_keeps_the_list_until_the_next_scan(bool background, string status)
    {
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => null);
        _shell.ScanCommand.Execute(null);
        lock (_uiGate) { _shell.Discovery.RefreshDiscoveryRow(Board); }
        Assert.Equal("1 device found — tap one to connect.", _shell.Status);

        if (background) { _shell.StopScanForBackground(); }
        else { _shell.ScanCommand.Execute(null); }

        Assert.Equal(status, _shell.Status);
        Assert.Single(_shell.Devices);
        _shell.ScanCommand.Execute(null);
        Assert.Empty(_shell.Devices);
    }

    /// <summary>A sweep that faults did not search to the end, so it does not say "NO DEVICE FOUND".</summary>
    [Fact]
    public async Task A_faulted_sweep_does_not_claim_that_no_device_is_there()
    {
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => null) { Fault = new InvalidOperationException("no socket") };

        _shell.ScanCommand.Execute(null);

        Assert.True(await WaitUntilAsync(() => { lock (_uiGate) { return !_shell.IsScanning; } }), "The sweep did not end.");
        lock (_uiGate) { Assert.False(_shell.ScanFoundNothing); }
    }

    /// <summary>The view that goes away with a sweep running releases the discovery scope.</summary>
    [Fact]
    public async Task Disposing_the_shell_ends_its_sweep()
    {
        _shell.Discovery.CreateWifiFinder = () => new ScriptedWifiFinder(_ => null);
        _shell.ScanCommand.Execute(null);
        Assert.True(await WaitUntilAsync(() => _scope.Entered == 1), "Arrangement: the sweep never started.");

        lock (_uiGate) { _shell.Dispose(); }

        Assert.False(_shell.IsScanning);
        Assert.True(await WaitUntilAsync(() => _scope.Disposed == 1), "The disposed shell kept the discovery scope.");
    }

    /// <summary>A reply with no address gives nothing to connect to.</summary>
    [Fact]
    public async Task A_reply_without_an_address_is_not_listed()
    {
        var finder = new ScriptedWifiFinder(_ => (DeviceInfo)Board with { IpAddress = null });
        _shell.Discovery.CreateWifiFinder = () => finder;

        _shell.ScanCommand.Execute(null);

        Assert.True(await WaitUntilAsync(() => finder.Passes >= 3), $"Only {finder.Passes} pass(es) ran.");
        lock (_uiGate) { Assert.Empty(_shell.Devices); }
    }

    private static void RunPosted(Queue<Action> posted)
    {
        while (true)
        {
            Action next;
            lock (posted)
            {
                if (posted.Count == 0) { return; }
                next = posted.Dequeue();
            }
            next();
        }
    }

    /// <summary>Going to the background with no sweep running leaves the status alone.</summary>
    [Fact]
    public void The_app_going_to_the_background_without_a_sweep_changes_nothing()
    {
        var before = _shell.Status;

        _shell.StopScanForBackground();

        Assert.False(_shell.IsScanning);
        Assert.Equal(before, _shell.Status);
        Assert.Equal(0, _scope.Entered);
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

    /// <summary>Counts discovery scopes entered and released — Android's multicast lock, in tests.</summary>
    private sealed class CountingDiscoveryScope : INetworkDiscoveryScope
    {
        private int _entered;
        private int _disposed;

        public int Entered => Volatile.Read(ref _entered);
        public int Disposed => Volatile.Read(ref _disposed);

        public IDisposable Enter()
        {
            Interlocked.Increment(ref _entered);
            return new Handle(this);
        }

        private sealed class Handle(CountingDiscoveryScope owner) : IDisposable
        {
            private int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    Interlocked.Increment(ref owner._disposed);
                }
            }
        }
    }
}
