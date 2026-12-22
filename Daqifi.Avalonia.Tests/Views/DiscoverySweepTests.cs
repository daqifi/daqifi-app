using System.Net;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// <see cref="DiscoverySweep"/> without the shell: the passes, the list, and how a sweep ends.
/// </summary>
/// <remarks>
/// A posted action waits in a queue until the test runs it, as on the UI thread. In the
/// <c>ConnectionManager</c> collection because a sweep enters the process-wide discovery scope,
/// which other classes there replace and count.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DiscoverySweepTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan TestWindow = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan TestPause = TimeSpan.FromMilliseconds(10);
    private static readonly IDeviceInfo Board = ScriptedWifiFinder.Board;

    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _posted = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<Exception> _reported = new();
    private readonly List<string?> _ended = [];
    private readonly ManualClock _limitClock = new();
    private readonly DiscoverySweep _sweep;
    private int _listed;

    public DiscoverySweepTests()
    {
        _sweep = new DiscoverySweep(
            _posted.Enqueue,
            static (reply, key) => new MobileDeviceItem(null!, reply, key),   // a row needs its shell only to connect
            ex => { _reported.Enqueue(ex); return "the reason"; })
        {
            WifiPassWindow = TestWindow,
            WifiPassPause = TestPause,
            LimitClock = _limitClock,
            CreateMdnsFinder = static () => null,
        };
        _sweep.DeviceListed += () => _listed++;
        _sweep.Ended += _ended.Add;
    }

    public void Dispose() => _sweep.End();

    // ---- How a sweep ends -----------------------------------------------------------------------

    /// <summary>One pass is not reliable (#516).</summary>
    [Fact]
    public void The_time_limit_of_the_app_allows_several_passes()
    {
        var sweep = new DiscoverySweep(_posted.Enqueue, static (_, _) => null!, static _ => "");

        Assert.Same(TimeProvider.System, sweep.LimitClock);
        Assert.InRange(sweep.WifiSweepLimit / (sweep.WifiPassWindow + sweep.WifiPassPause), 3, 10);
    }

    [Fact]
    public async Task The_time_limit_ends_the_sweep_with_no_failure()
    {
        var finder = new ScriptedWifiFinder(_ => null);
        _sweep.CreateWifiFinder = () => finder;

        _sweep.Start([]);
        await _limitClock.ReachTheLimitAsync(_sweep, finder);
        await RunPostedAsync();

        Assert.Equal([null], _ended);
        Assert.Empty(_reported);
    }

    [Fact]
    public async Task A_fault_ends_the_sweep_with_the_reason_for_the_user()
    {
        var fault = new InvalidOperationException("no socket");
        _sweep.CreateWifiFinder = () => new ScriptedWifiFinder(_ => null) { Fault = fault };

        _sweep.Start([]);
        await RunPostedAsync();

        Assert.Equal(["the reason"], _ended);
        Assert.Same(fault, Assert.Single(_reported));
    }

    /// <summary>A sweep that ended by itself is not the current one, so a reply that runs after its end is not listed.</summary>
    [Fact]
    public async Task A_reply_that_runs_after_the_time_limit_is_not_listed()
    {
        var finder = new ScriptedWifiFinder(pass => pass == 0 ? Board : null);
        _sweep.CreateWifiFinder = () => finder;
        _sweep.Start([]);
        await _limitClock.ReachTheLimitAsync(_sweep, finder);
        await Eventually.True(() => _posted.Count == 2, "The reply and the end were not both posted.");

        Assert.True(_posted.TryDequeue(out var reply));
        await RunPostedAsync();
        reply();

        Assert.Equal([null], _ended);
        Assert.Empty(_sweep.Devices);
    }

    /// <summary>The caller knows that it ended the sweep. The log still has a fault that came just before.</summary>
    [Fact]
    public async Task A_stop_after_a_fault_raises_no_event_and_keeps_the_fault_in_the_log()
    {
        _sweep.CreateWifiFinder = static () => new ScriptedWifiFinder(_ => null) { Fault = new InvalidOperationException("no socket") };
        _sweep.Start([]);
        await Eventually.True(() => !_posted.IsEmpty, "The fault was never posted.");

        _sweep.End();
        await RunPostedAsync();

        Assert.Empty(_ended);
        Assert.Single(_reported);
    }

    // ---- The passes -----------------------------------------------------------------------------

    /// <summary>
    /// The requirement from #516. A board that the first pass misses must still be found: the loop
    /// broadcasts again rather than ending on one empty window.
    /// </summary>
    [Fact]
    public async Task A_device_the_first_pass_misses_is_found_by_a_later_pass()
    {
        using var finder = new ScriptedWifiFinder(pass => pass == 0 ? null : Board);
        var found = new List<IDeviceInfo>();
        finder.DeviceDiscovered += (_, e) => { lock (found) { found.Add(e.DeviceInfo); } };
        using var cts = new CancellationTokenSource();

        var loop = DiscoverySweep.RunDiscoveryPassesAsync(finder, TestWindow, TestPause, cts.Token);

        await Eventually.True(
            () => { lock (found) { return found.Count > 0; } },
            "No pass found the board.",
            saw: () => $"{finder.Passes} pass(es)");
        Assert.True(finder.Passes >= 2, "The board was found on the pass that was scripted to miss it.");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    /// <summary>
    /// A pass that ends because its own window closed is a normal pass, even when the finder reports
    /// that as a cancellation (Core does, if the window closes while the pass waits for its
    /// semaphore). Only the caller's token is a stop.
    /// </summary>
    [Fact]
    public async Task A_window_that_closes_with_a_cancellation_is_not_a_stop()
    {
        using var finder = new ScriptedWifiFinder(_ => null) { ThrowWhenWindowCloses = true };
        using var cts = new CancellationTokenSource();

        var loop = DiscoverySweep.RunDiscoveryPassesAsync(finder, TestWindow, TestPause, cts.Token);

        await Eventually.True(() => finder.Passes >= 3 || loop.IsCompleted, "Too few passes ran.", saw: () => finder.Passes);
        Assert.False(loop.IsCompleted, $"The loop ended on a closed window: {loop.Exception?.InnerException}");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    /// <summary>
    /// A stop is prompt even in the pause between passes — the user taps Stop, or a connect ends the
    /// sweep, and the multicast lock must not wait out a full pause to be released.
    /// </summary>
    [Fact]
    public async Task Cancelling_during_the_pause_ends_the_loop_promptly()
    {
        using var finder = new ScriptedWifiFinder(_ => null);
        using var cts = new CancellationTokenSource();
        var loop = DiscoverySweep.RunDiscoveryPassesAsync(
            finder, TestWindow, TimeSpan.FromMinutes(10), cts.Token);
        await Eventually.True(() => finder.Passes >= 1, "The first pass never started.");
        // Let the first pass's window close, so the loop is waiting in its pause.
        await Task.Delay(TestWindow * 5);

        cts.Cancel();

        var finished = await Task.WhenAny(loop, Task.Delay(Wait));
        Assert.Same(loop, finished);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        Assert.Equal(1, finder.Passes);
    }

    // ---- The list -------------------------------------------------------------------------------

    /// <summary>The same reply on each pass changes nothing, so it does not write the status again.</summary>
    [Fact]
    public void Only_a_new_or_changed_row_is_announced()
    {
        _sweep.RefreshDiscoveryRow(Board);
        _sweep.RefreshDiscoveryRow(Board);
        Assert.Equal(1, _listed);

        _sweep.RefreshDiscoveryRow((DeviceInfo)Board with { Port = 9800 });
        Assert.Equal(2, _listed);
        Assert.Single(_sweep.Devices);
    }

    [Fact]
    public void Alternating_mDNS_and_UDP_replies_keep_the_same_card_and_host_detail()
    {
        var udp = (DeviceInfo)Board with { FriendlyName = "Lab A", HostName = "DAQiFi-95AC" };
        var mdns = udp with
        {
            Name = "Lab A", HostName = "daqifi-95ac", MacAddress = null,
            LocalInterfaceAddress = IPAddress.Loopback, IsPowerOn = true
        };
        _sweep.RefreshDiscoveryRow(mdns);
        _sweep.RefreshDiscoveryRow(udp);
        var card = Assert.Single(_sweep.Devices);
        Assert.Equal("Lab A", card.Name);
        Assert.Equal("DAQiFi-95AC · 192.168.1.30:9761", card.Detail);

        for (var pass = 0; pass < 4; pass++)
        {
            _sweep.RefreshDiscoveryRow(mdns);
            Assert.Same(card, Assert.Single(_sweep.Devices));
            _sweep.RefreshDiscoveryRow(udp);
            Assert.Same(card, Assert.Single(_sweep.Devices));
            Assert.Equal("DAQiFi-95AC · 192.168.1.30:9761", card.Detail);
        }
    }

    [Fact]
    public void A_partial_reply_at_the_new_address_matches_by_MAC_and_keeps_the_known_serial()
    {
        _sweep.RefreshDiscoveryRow(Board);
        _sweep.RefreshDiscoveryRow((DeviceInfo)Board with
        {
            IpAddress = IPAddress.Loopback, SerialNumber = "", MacAddress = "f8:f0:05:a4:95:ac",
            FirmwareVersion = "", Type = DeviceType.Unknown, Port = 9762
        });

        var item = Assert.Single(_sweep.Devices);
        Assert.Equal(Board.SerialNumber, item.Device.SerialNumber);
        Assert.Equal(Board.FirmwareVersion, item.Device.FirmwareVersion);
        Assert.Equal("Nyquist 1 E898", item.Name);
        Assert.Equal("127.0.0.1", item.Ip);
        Assert.Equal(9762, item.Device.Port);
    }

    [Fact]
    public void A_new_serial_at_a_reused_address_replaces_the_row_without_inheriting_the_old_board()
    {
        _sweep.RefreshDiscoveryRow(Board);
        var replacement = (DeviceInfo)Board with { SerialNumber = "456", FirmwareVersion = "", Port = 9800 };
        _sweep.RefreshDiscoveryRow(replacement);

        Assert.Same(replacement, Assert.Single(_sweep.Devices).Device);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_refused_endpoint_does_not_block_the_same_board_on_a_new_port(bool alreadyMoved)
    {
        var first = (DeviceInfo)Board with { SerialNumber = "123" };
        var moved = first with { Port = 9800 };
        _sweep.RefreshDiscoveryRow(first);
        if (alreadyMoved) { _sweep.RefreshDiscoveryRow(moved); }

        _sweep.Reject(first.IpAddress!.ToString(), first.Port!.Value, 123);
        if (!alreadyMoved) { _sweep.RefreshDiscoveryRow(moved); }
        _sweep.RefreshDiscoveryRow(first);
        Assert.Equal(moved.Port, Assert.Single(_sweep.Devices).Device.Port);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("0", "00-00-00-00-00-00")]
    [InlineData("0", "FF-FF-FF-FF-FF-FF")]
    public void Two_devices_with_the_same_name_and_no_reliable_identity_remain_separate(string serial, string mac)
    {
        var first = (DeviceInfo)Board with { SerialNumber = serial, MacAddress = mac };
        _sweep.RefreshDiscoveryRow(first);
        _sweep.RefreshDiscoveryRow(first with { IpAddress = IPAddress.Loopback });
        Assert.Equal(2, _sweep.Devices.Count);
    }

    [Fact]
    public void A_known_board_moving_onto_another_boards_old_address_leaves_one_current_target()
    {
        var second = (DeviceInfo)Board with { IpAddress = IPAddress.Loopback, SerialNumber = "456" };
        _sweep.RefreshDiscoveryRow(Board);
        _sweep.RefreshDiscoveryRow(second);
        Assert.Equal(2, _sweep.Devices.Count);
        _sweep.RefreshDiscoveryRow(second with { IpAddress = Board.IpAddress });
        var item = Assert.Single(_sweep.Devices);
        Assert.Equal(second.SerialNumber, item.Device.SerialNumber);
        Assert.Equal(Board.IpAddress, item.Device.IpAddress);
    }

    private async Task RunPostedAsync()
    {
        await Eventually.True(() => !_posted.IsEmpty, "Nothing was posted.");
        while (_posted.TryDequeue(out var action)) { action(); }
    }
}
