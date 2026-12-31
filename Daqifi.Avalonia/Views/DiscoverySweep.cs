using System.Collections.ObjectModel;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Models;
using IDeviceFinder = Daqifi.Core.Device.Discovery.IDeviceFinder;
using IDeviceInfo = Daqifi.Core.Device.Discovery.IDeviceInfo;
using MdnsDeviceFinder = Daqifi.Core.Device.Discovery.MdnsDeviceFinder;
using WifiDeviceFinder = Daqifi.Core.Device.Discovery.WifiDeviceFinder;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// The phone's WiFi scan: Core's finder, pass after pass, until <see cref="End"/> or the time limit,
/// and the list of the boards that answered. The words on the screen belong to the shell.
/// </summary>
/// <remarks>
/// Call it on the UI thread. The events come there too, and only from the sweep that runs now: a
/// reply, a fault or a time limit that was posted before a stop does nothing after it (#591).
/// </remarks>
/// <param name="createRow">Makes the row of a board from its reply and its IP address.</param>
/// <param name="reportFailure">Logs a fault, on the thread of the sweep, and gives the reason for the user.</param>
internal sealed class DiscoverySweep(
    Action<Action> postToUiThread,
    Func<IDeviceInfo, string, MobileDeviceItem> createRow,
    Func<Exception, string> reportFailure)
{
    /// <summary>The sweep that runs now, or <c>null</c>.</summary>
    private CancellationTokenSource? _cts;

    /// <summary>The targets that <see cref="Reject"/> took off the list, until the next <see cref="Start"/>.</summary>
    private readonly HashSet<(string Address, int Port, ulong Serial)> _staleTargets = [];

    /// <summary>
    /// The broadcast finder of a sweep. This and the next five are fields only so that the tests and
    /// the capture tool (by name) can script a sweep: a real finder binds UDP 30303 on every NIC, and
    /// a test must not sweep a developer's attached board. Nothing in the app sets them.
    /// </summary>
    internal Func<WifiDeviceFinder> CreateWifiFinder = static () => new WifiDeviceFinder();

    /// <summary>The mDNS finder that runs beside the broadcast pass (#333), or <c>null</c> for none.</summary>
    internal Func<IDeviceFinder?> CreateMdnsFinder = static () => new MdnsDeviceFinder();

    /// <summary>How long one pass listens for replies.</summary>
    internal TimeSpan WifiPassWindow = TimeSpan.FromSeconds(3);

    /// <summary>The wait before the next pass broadcasts again.</summary>
    internal TimeSpan WifiPassPause = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// When a sweep ends by itself (#591), so that a network with no device gives a result and
    /// Android's multicast lock is not held until somebody taps Stop. It allows several passes,
    /// because one pass is not reliable (#516).
    /// </summary>
    internal TimeSpan WifiSweepLimit = TimeSpan.FromSeconds(30);

    /// <summary>The clock of <see cref="WifiSweepLimit"/>. The passes do not use it.</summary>
    internal TimeProvider LimitClock = TimeProvider.System;

    /// <summary>The boards that answered, one row each. They stay after the sweep, until the next one.</summary>
    public ObservableCollection<MobileDeviceItem> Devices { get; } = [];

    /// <summary>A reply added a row or changed one.</summary>
    public event Action? DeviceListed;

    /// <summary>
    /// The sweep ended by itself: at the time limit (<c>null</c>), or on a fault, with the reason for
    /// the user. <see cref="End"/> does not raise it.
    /// </summary>
    public event Action<string?>? Ended;

    /// <summary>Empties the list and starts a sweep.</summary>
    /// <param name="recentDevices">The boards to ask by unicast too (#837).</param>
    public void Start(IReadOnlyList<RecentWifiDevice> recentDevices)
    {
        Devices.Clear();
        _staleTargets.Clear();

        var cts = _cts = new CancellationTokenSource();
        var token = cts.Token;
        // Read here, on the UI thread, not on the thread of the sweep.
        var (createFinder, createMdnsFinder) = (CreateWifiFinder, CreateMdnsFinder);
        var (window, pause, limit, clock) = (WifiPassWindow, WifiPassPause, WifiSweepLimit, LimitClock);
        _ = Task.Run(async () =>
        {
            // Held for the whole sweep: on Android this is the WifiManager MulticastLock that lets
            // the UDP and mDNS replies through the WiFi power-save filter.
            using var scope = NetworkDiscoveryScope.Enter();
            using var network = BoardNetwork.Current?.Hold();
            try
            {
                using var finder = new RecentWifiDeviceFinder(createFinder(), recentDevices, createMdnsFinder());
                finder.ReplyReceived += (_, e) => PostIfCurrent(cts, () => RefreshDiscoveryRow(e.DeviceInfo));
                using var timeLimit = new CancellationTokenSource(limit, clock);
                using var sweep = CancellationTokenSource.CreateLinkedTokenSource(token, timeLimit.Token);
                await RunDiscoveryPassesAsync(finder, window, pause, sweep.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                PostIfCurrent(cts, () => EndByItself(null));
            }
            catch (OperationCanceledException) { /* stop requested */ }
            catch (Exception ex)
            {
                var reason = reportFailure(ex);
                PostIfCurrent(cts, () => EndByItself(reason));
            }
        }, token);
    }

    /// <summary>
    /// Ends the sweep, which releases the discovery scope it holds (on Android, the multicast lock).
    /// The list stays.
    /// </summary>
    public void End()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    /// <summary>
    /// Takes a target off the list whose board did not have the serial number of the row. A newer
    /// reply can already have replaced that row: then the new row stays. Late replies of the refused
    /// target are ignored until the next <see cref="Start"/>.
    /// </summary>
    public void Reject(string address, int port, ulong serial)
    {
        _staleTargets.Add((address, port, serial));
        var stale = Devices.FirstOrDefault(d => d.Key == address && d.Device.Port == port
            && WifiIdentity.Serial(d.Device.SerialNumber) == serial);
        if (stale != null) { Devices.Remove(stale); }
    }

    /// <summary>
    /// Puts a reply in the list. A board can change its address between passes, and another board can
    /// take the address, so both are looked up first (#1097, #1098).
    /// </summary>
    internal void RefreshDiscoveryRow(IDeviceInfo reply)
    {
        if (reply.IpAddress is not { } ip) { return; }
        var key = ip.ToString();
        // Do not let a sparse repeat of a refused target silently bypass its serial check.
        // Another serial or a new TCP port can still be selected and verified normally.
        var serial = WifiIdentity.Serial(reply.SerialNumber);
        if (_staleTargets.Any(t => t.Address == key && t.Port == reply.Port
            && (serial == null || t.Serial == serial))) { return; }

        var atAddress = Devices.FirstOrDefault(d => d.Key == key);
        var same = Devices.FirstOrDefault(d => WifiIdentity.SameBoard(d.Device, reply) == true);
        if (same != null && atAddress != null && !ReferenceEquals(same, atAddress))
        {
            Devices.Remove(atAddress);
        }

        var row = same ?? atAddress;
        if (row == null)
        {
            Devices.Add(createRow(reply, key));
        }
        else
        {
            // A different serial at a reused IP gets a clean row. Do not inherit the
            // previous board's name, serial, capabilities or MAC.
            var next = WifiIdentity.SameBoard(row.Device, reply) == false
                ? reply : WifiIdentity.Refresh(row.Device, reply);
            if (WifiIdentity.SameTarget(next, row.Device)) { return; }
            Devices[Devices.IndexOf(row)] = createRow(next, key);
        }
        DeviceListed?.Invoke();
    }

    /// <summary>
    /// Runs passes until <paramref name="token"/> is cancelled, and then throws
    /// <see cref="OperationCanceledException"/>. A pass whose own window closed is a normal pass.
    /// </summary>
    /// <remarks>
    /// The repetition is necessary. On a Galaxy A16 (#516), one <c>DiscoverAsync</c> window found the
    /// bench board in only 4 of 8 scans, and a sweep that kept broadcasting found it almost every time.
    /// </remarks>
    internal static async Task RunDiscoveryPassesAsync(
        IDeviceFinder finder, TimeSpan window, TimeSpan pause, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await finder.DiscoverAsync(window, token).ConfigureAwait(false);
            await Task.Delay(pause, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread if <paramref name="sweep"/> is still the one
    /// that runs. The user can stop it, or start a new one, before the post runs.
    /// </summary>
    private void PostIfCurrent(CancellationTokenSource sweep, Action action) =>
        postToUiThread(() => { if (ReferenceEquals(_cts, sweep)) { action(); } });

    private void EndByItself(string? failure)
    {
        End();
        Ended?.Invoke(failure);
    }
}
