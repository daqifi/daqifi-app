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
/// <remarks>Call it on the UI thread. The events come there too.</remarks>
/// <param name="createRow">Makes the row of a board from its reply and its IP address.</param>
/// <param name="reportFailure">Logs a fault, on the thread of the sweep, and gives the reason for the user.</param>
internal sealed class DiscoverySweep(
    Action<Action> postToUiThread,
    Func<IDeviceInfo, string, MobileDeviceItem> createRow,
    Func<Exception, string> reportFailure)
{
    private CancellationTokenSource? _cts;
    private readonly HashSet<(string Address, int Port, ulong Serial)> _staleTargets = [];

    /// <summary>
    /// How the discovery sweep makes its finder, how long one pass listens for replies, how long
    /// the sweep waits before it broadcasts again, and how long the whole sweep runs before it ends
    /// by itself. See <see cref="RunDiscoveryPassesAsync"/> and <see cref="Start"/>.
    /// </summary>
    /// <remarks>
    /// Fields, not constants, only so the tests can script the finder and run the loop at a test
    /// cadence; nothing in the app assigns them. The same seam as the connect dialog's
    /// <c>_createWifiFinder</c>: a real <see cref="WifiDeviceFinder"/> binds UDP 30303 on every NIC,
    /// and a test must not sweep a developer's attached board.
    /// </remarks>
    internal Func<WifiDeviceFinder> CreateWifiFinder = static () => new WifiDeviceFinder();

    /// <summary>
    /// The mDNS finder a sweep runs beside the broadcast pass (issue #333), or <c>null</c> for none.
    /// A seam for the same reason as <see cref="CreateWifiFinder"/>: a test must not browse a
    /// developer's network.
    /// </summary>
    internal Func<IDeviceFinder?> CreateMdnsFinder = static () => new MdnsDeviceFinder();

    internal TimeSpan WifiPassWindow = TimeSpan.FromSeconds(3);
    internal TimeSpan WifiPassPause = TimeSpan.FromMilliseconds(1500);
    internal TimeSpan WifiSweepLimit = TimeSpan.FromSeconds(30);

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

        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;
        var createFinder = CreateWifiFinder;
        var createMdnsFinder = CreateMdnsFinder;
        var window = WifiPassWindow;
        var pause = WifiPassPause;
        var limit = WifiSweepLimit;
        _ = Task.Run(async () =>
        {
            // Hold the platform discovery scope for the whole sweep — on
            // Android this is the WifiManager MulticastLock that lets the
            // UDP replies through the WiFi power-save filter. Core's finder
            // needs it exactly as much as the old local sweep did.
            using var scope = NetworkDiscoveryScope.Enter();
            try
            {
                // The broadcast pass, plus a unicast query to each WiFi device that connected
                // before and an mDNS browse, so a board on a network that drops broadcast is still
                // listed (#837, #333). The multicast lock above lets the mDNS replies through too.
                using var finder = new RecentWifiDeviceFinder(createFinder(), recentDevices, createMdnsFinder());
                finder.ReplyReceived += (_, e) => OnDeviceFound(e.DeviceInfo, cts);
                // A sweep has a time limit (#591). It used to run until the user tapped Stop, so
                // a scan on a network with no device never gave a result, and it kept the
                // multicast lock (and kept broadcasting) for as long as nobody came back to stop
                // it. The limit allows several passes, because one pass is not reliable (#516).
                using var sweep = CancellationTokenSource.CreateLinkedTokenSource(token);
                sweep.CancelAfter(limit);
                await RunDiscoveryPassesAsync(finder, window, pause, sweep.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // The time limit ended the sweep, not a stop. Only if THIS sweep is still the
                // current one — the same rule as the fault path below.
                postToUiThread(() =>
                {
                    if (!ReferenceEquals(_cts, cts)) { return; }
                    End();
                    Ended?.Invoke(null);
                });
            }
            catch (OperationCanceledException) { /* stop requested */ }
            catch (Exception ex)
            {
                var reason = reportFailure(ex);
                postToUiThread(() =>
                {
                    // Only if THIS sweep is still the current one: the user may have tapped Scan
                    // again in the meantime, and ending that newer sweep would release a lock it
                    // is still relying on. A sweep that was already stopped (by the user, a
                    // connect or the app going to the background) has said why, and its fault
                    // must not overwrite that (#591 review).
                    if (!ReferenceEquals(_cts, cts)) { return; }
                    // The sweep is over and the scope already released by the time this runs,
                    // so the button must stop offering to stop it — otherwise the next tap
                    // lands on the stop branch above and the user has to tap Scan twice to
                    // scan again (#359).
                    End();
                    Ended?.Invoke(reason);
                });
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

    /// <summary>Takes a target off the list whose board did not have the serial number of the row.</summary>
    public void Reject(string address, int port, ulong serial)
    {
        // A newer reply may already have replaced the stale row during the
        // connect. Keep that row and ignore old announcements until a new scan.
        _staleTargets.Add((address, port, serial));
        var stale = Devices.FirstOrDefault(d => d.Key == address && d.Device.Port == port
            && WifiIdentity.Serial(d.Device.SerialNumber) == serial);
        if (stale != null) { Devices.Remove(stale); }
    }

    /// <summary>
    /// Run Core's WiFi finder pass after pass until <paramref name="token"/> is cancelled: listen
    /// for <paramref name="window"/>, wait <paramref name="pause"/>, broadcast again.
    /// </summary>
    /// <remarks>
    /// The repetition is the point, not a leftover. On a Galaxy A16 (#516), ONE
    /// <c>DiscoverAsync</c> window found the bench board in only 4 of 8 scans, while a sweep that
    /// kept broadcasting found it almost every time. A pass that misses costs the user one more
    /// pass, not a "no devices" result. Each pass is its own window: the finder reports a device
    /// through its <c>DeviceDiscovered</c> event as each reply arrives, so the
    /// caller dedupes across passes.
    /// <para>
    /// A pass that ends because its own window closed is a normal pass, even when the finder
    /// reports it as a cancellation. Only <paramref name="token"/> ends the loop, with
    /// <see cref="OperationCanceledException"/>.
    /// </para>
    /// </remarks>
    internal static async Task RunDiscoveryPassesAsync(
        IDeviceFinder finder, TimeSpan window, TimeSpan pause, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();

            // Core 2.0 takes the pass window as a timeout: reaching it returns what the pass found
            // (the replies already went to DeviceDiscovered), and only a real stop throws.
            await finder.DiscoverAsync(window, token).ConfigureAwait(false);

            await Task.Delay(pause, token).ConfigureAwait(false);
        }
    }

    /// <param name="device">The device that replied.</param>
    /// <param name="sweep">
    /// The sweep that heard it. A reply posted just before that sweep was stopped can run after
    /// the stop; it must not change the list or the status that the stop wrote (#591 review).
    /// </param>
    private void OnDeviceFound(IDeviceInfo device, CancellationTokenSource sweep)
    {
        if (device.IpAddress == null) { return; }
        postToUiThread(() =>
        {
            if (!ReferenceEquals(_cts, sweep)) { return; }
            RefreshDiscoveryRow(device);
        });
    }

    // One board can change addresses between passes, or another board can take its
    // address. Resolve both before updating the list, on the UI thread (#1097, #1098).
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
}
