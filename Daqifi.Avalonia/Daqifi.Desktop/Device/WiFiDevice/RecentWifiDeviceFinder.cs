using System.Net;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Device.WiFiDevice;

/// <summary>
/// A WiFi discovery pass that also asks the WiFi devices this app connected to before (issue #837),
/// and browses mDNS (issue #333). It gives the last IP address of each recent device to Core's
/// <see cref="WifiDeviceFinder.UnicastTargets"/>, so the broadcast pass also asks each of them by
/// unicast, and it runs the mDNS finder at the same time, when it has one. A device that answers
/// more than one of them is found once: the results are merged by serial number, and the broadcast
/// pass's reply wins.
/// </summary>
/// <remarks>
/// <para>
/// Why: many networks drop broadcast and multicast between WiFi clients, and a board can stop
/// answering broadcast while it still answers unicast (daqifi-nyquist-firmware#1379). On such a
/// network the broadcast scan finds nothing, although the board is on and connected a minute ago.
/// </para>
/// <para>
/// A recent device that does not answer is not in the result, so it never shows as connectable.
/// </para>
/// <para>
/// mDNS finds a board by its <c>_daqifi._tcp</c> advertisement, which most routers forward across
/// access points where they drop broadcast. Only firmware 3.8.0 and later advertises, so mDNS is
/// added to the broadcast pass and does not replace it. mDNS is best effort: if its socket fails
/// (port 5353 held by another program, no multicast route, no multicast permission on a phone),
/// the pass continues with broadcast and unicast only. An mDNS record has no MAC address, so the
/// broadcast reply is the record to keep when both find the same board.
/// </para>
/// <para>
/// The reverse holds too: when the broadcast pass fails, the mDNS browse still runs to the end of
/// the window, and the pass returns what it found. It fails with the broadcast error only when no
/// path found a device. Core does the same for its unicast queries: a broadcast that fails while a
/// unicast query found a device gives a partial result, not an error (daqifi-core#1106).
/// </para>
/// <para>
/// A reply without a usable TCP port (outside 1 to 65535, or none) is never offered, on any path:
/// no connect could use its endpoint. Core 2.1.0 copies the port the board advertises into the
/// reply as it is, so this check stays here until Core makes it.
/// </para>
/// Downstream-only: no upstream counterpart.
/// </remarks>
public sealed class RecentWifiDeviceFinder : IDeviceFinder
{
    /// <summary>How long a pass with no timeout listens, as Core's <see cref="WifiDeviceFinder"/> does.</summary>
    private static readonly TimeSpan DefaultListenWindow = TimeSpan.FromSeconds(5);

    private readonly WifiDeviceFinder _broadcastFinder;
    private readonly IDeviceFinder? _mdnsFinder;

    /// <summary>Set when the first mDNS failure was logged, so a failing socket logs once and not on every pass.</summary>
    private int _mdnsFailureLogged;

    /// <summary>The same, for a broadcast failure on a pass that another path still found devices on.</summary>
    private int _broadcastFailureLogged;

    /// <summary>The devices this pass has announced through <see cref="DeviceDiscovered"/>.</summary>
    private readonly List<IDeviceInfo> _announced = [];

    /// <param name="broadcastFinder">
    /// Core's broadcast finder. This finder sets its <see cref="WifiDeviceFinder.UnicastTargets"/>, owns
    /// it and disposes it.
    /// </param>
    /// <param name="recentDevices">The devices to ask by unicast on every pass.</param>
    /// <param name="mdnsFinder">
    /// The mDNS finder to run beside the broadcast pass, or <c>null</c> for none. This finder owns it
    /// and disposes it.
    /// </param>
    public RecentWifiDeviceFinder(
        WifiDeviceFinder broadcastFinder,
        IReadOnlyList<RecentWifiDevice> recentDevices,
        IDeviceFinder? mdnsFinder = null)
    {
        _broadcastFinder = broadcastFinder ?? throw new ArgumentNullException(nameof(broadcastFinder));
        ArgumentNullException.ThrowIfNull(recentDevices);
        _broadcastFinder.UnicastTargets = UnicastTargetsOf(recentDevices);
        _mdnsFinder = mdnsFinder;
        _broadcastFinder.DeviceDiscovered += OnDeviceDiscovered;
        if (_mdnsFinder is not null)
        {
            _mdnsFinder.DeviceDiscovered += OnDeviceDiscovered;
        }
    }

    /// <inheritdoc />
    public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;

    /// <summary>
    /// Every usable reply in arrival order. The mobile list reconciles identities across
    /// passes and needs later replies even within one pass, e.g. a sparse mDNS record
    /// followed by the same board's UDP serial and MAC (#1098). Other callers still get
    /// one DeviceDiscovered announcement per board.
    /// </summary>
    internal event EventHandler<DeviceDiscoveredEventArgs>? ReplyReceived;

    /// <inheritdoc />
    public event EventHandler? DiscoveryCompleted;

    /// <inheritdoc />
    public async Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        lock (_announced) { _announced.Clear(); }

        try
        {
            // The mDNS browse listens for as long as the broadcast pass does, and stops with it.
            using var browseEnd = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var browse = BrowseMdnsAsync(timeout ?? DefaultListenWindow, browseEnd.Token);

            IReadOnlyList<IDeviceInfo> broadcastResults;
            try
            {
                broadcastResults = await _broadcastFinder.DiscoverAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The broadcast socket failed, and no unicast query found a device either (Core
                // returns what those found as a partial result). The mDNS browse is a separate path:
                // let it finish its window and keep what it found, so a board it reached is still
                // connectable. Only a pass that found nothing on any path fails, so the dialog still
                // gives up when WiFi discovery cannot work at all (issue #290).
                var others = Merge([], await browse.ConfigureAwait(false));
                if (others.Count == 0)
                {
                    throw;
                }

                if (Interlocked.Exchange(ref _broadcastFailureLogged, 1) == 0)
                {
                    AppLogger.Instance.Warning(ex, "WiFi broadcast discovery failed. The devices found by mDNS are still listed.");
                }

                return others;
            }
            catch
            {
                // Cancelled by the caller.
                await browseEnd.CancelAsync().ConfigureAwait(false);
                await browse.ConfigureAwait(false);
                throw;
            }

            return Merge(broadcastResults, await browse.ConfigureAwait(false));
        }
        finally
        {
            DiscoveryCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _broadcastFinder.DeviceDiscovered -= OnDeviceDiscovered;
        _broadcastFinder.Dispose();
        if (_mdnsFinder is not null)
        {
            _mdnsFinder.DeviceDiscovered -= OnDeviceDiscovered;
            _mdnsFinder.Dispose();
        }
    }

    /// <summary>
    /// The broadcast pass's results, then each mDNS reply that is not the <see cref="SameDevice"/> as
    /// an earlier result. A reply without a <see cref="HasUsablePort"/> is left out.
    /// </summary>
    internal static IReadOnlyList<IDeviceInfo> Merge(
        IReadOnlyList<IDeviceInfo> broadcastResults, IEnumerable<IDeviceInfo> otherResults)
    {
        var merged = broadcastResults.Where(HasUsablePort).ToList();
        foreach (var reply in otherResults.Where(HasUsablePort))
        {
            if (!merged.Any(found => SameDevice(found, reply)))
            {
                merged.Add(reply);
            }
        }

        return merged;
    }

    /// <summary>
    /// The last addresses of <paramref name="recentDevices"/>, for Core to ask by unicast. An entry
    /// whose address does not parse is skipped.
    /// </summary>
    private static IPAddress[] UnicastTargetsOf(IReadOnlyList<RecentWifiDevice> recentDevices) =>
        recentDevices
            .Select(device => IPAddress.TryParse(device.IpAddress, out var address) ? address : null)
            .OfType<IPAddress>()
            .ToArray();

    /// <summary>
    /// Runs one mDNS pass and returns what it found. Returns an empty list, and never throws, when
    /// there is no mDNS finder or its pass fails: mDNS must never fail the broadcast pass it runs beside.
    /// </summary>
    private async Task<IReadOnlyList<IDeviceInfo>> BrowseMdnsAsync(TimeSpan window, CancellationToken cancellationToken)
    {
        if (_mdnsFinder is null)
        {
            return [];
        }

        try
        {
            return await _mdnsFinder.DiscoverAsync(window, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            // The same socket fails the same way on every pass, so log it once per scan.
            if (Interlocked.Exchange(ref _mdnsFailureLogged, 1) == 0)
            {
                AppLogger.Instance.Warning(ex, "mDNS discovery failed. WiFi discovery continues with broadcast only.");
            }

            return [];
        }
    }

    private void OnDeviceDiscovered(object? sender, DeviceDiscoveredEventArgs e) => Announce(e.DeviceInfo);

    /// <summary>
    /// Raises <see cref="DeviceDiscovered"/> once per device (<see cref="SameDevice"/>) in a pass, and
    /// never for a device without a <see cref="HasUsablePort"/>.
    /// </summary>
    private void Announce(IDeviceInfo device)
    {
        if (!HasUsablePort(device))
        {
            return;
        }

        lock (_announced)
        {
            ReplyReceived?.Invoke(this, new DeviceDiscoveredEventArgs(device));
            if (_announced.Any(earlier => SameDevice(earlier, device)))
            {
                return;
            }

            _announced.Add(device);

            // Under the lock, so subscribers see one announcement at a time, as Core's finder does.
            DeviceDiscovered?.Invoke(this, new DeviceDiscoveredEventArgs(device));
        }
    }

    /// <summary>
    /// Whether a connect could use the reply's TCP port: 1 to 65535. The unicast parser that Core's
    /// <see cref="WifiDeviceFinder.UnicastTargets"/> replaced made the same check.
    /// </summary>
    private static bool HasUsablePort(IDeviceInfo device) => device.Port is >= 1 and <= 65535;

    /// <summary>
    /// Whether two replies are from one board: the same serial number. A broadcast reply always has
    /// one; when an mDNS record from a responder that does not advertise one is compared, the same
    /// IP address.
    /// </summary>
    private static bool SameDevice(IDeviceInfo a, IDeviceInfo b) =>
        !string.IsNullOrWhiteSpace(a.SerialNumber) && !string.IsNullOrWhiteSpace(b.SerialNumber)
            ? string.Equals(a.SerialNumber, b.SerialNumber, StringComparison.OrdinalIgnoreCase)
            : Equals(a.IpAddress, b.IpAddress);
}
