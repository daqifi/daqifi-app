using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Device.WiFiDevice;

/// <summary>
/// A WiFi discovery pass that also asks the WiFi devices this app connected to before (issue #837),
/// and browses mDNS (issue #333). It runs the broadcast pass of the finder it wraps and, at the same
/// time, sends the discovery query by unicast to the last IP address of each recent device and runs
/// the mDNS finder, when it has one. A device that answers more than one of them is found once: the
/// results are merged by serial number, and the broadcast reply wins.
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
/// The reverse holds too: when the broadcast pass fails, the probes and the mDNS browse still run
/// to the end of the window, and the pass returns what they found. It fails with the broadcast
/// error only when no path found a device.
/// </para>
/// <para>
/// Core 2.0's <see cref="WifiDeviceFinder"/> has no way to add unicast targets to its pass, and
/// its one unicast probe (<see cref="WifiDeviceFinder.ProbeTcpDataPortAsync(IPAddress, TimeSpan, CancellationToken)"/>)
/// returns only the TCP port. So the probe is here, with Core's query bytes and Core's public
/// protobuf parser. Remove it when Core can take unicast targets.
/// </para>
/// Downstream-only: no upstream counterpart.
/// </remarks>
public sealed class RecentWifiDeviceFinder : IDeviceFinder
{
    /// <summary>The UDP port the firmware listens on for discovery queries.</summary>
    internal const int DiscoveryPort = 30303;

    /// <summary>How long a pass with no timeout listens, as Core's <see cref="WifiDeviceFinder"/> does.</summary>
    private static readonly TimeSpan DefaultListenWindow = TimeSpan.FromSeconds(5);

    // The same bytes and filters as Core's WifiDeviceFinder (v2.0.0).
    private const string DaqifiFinderQuery = "DAQiFi?\r\n";
    private const string NativeFinderQuery = "Discovery: Who is out there?\r\n";
    private const string PowerEvent = "Power event occurred";
    private static readonly byte[] QueryBytes = Encoding.ASCII.GetBytes(DaqifiFinderQuery);

    private readonly IDeviceFinder _broadcastFinder;
    private readonly IReadOnlyList<RecentWifiDevice> _recentDevices;
    private readonly Func<IPAddress, TimeSpan, CancellationToken, Task<IDeviceInfo?>> _probe;
    private readonly IDeviceFinder? _mdnsFinder;

    /// <summary>Set when the first mDNS failure was logged, so a failing socket logs once and not on every pass.</summary>
    private int _mdnsFailureLogged;

    /// <summary>The same, for a broadcast failure on a pass that another path still found devices on.</summary>
    private int _broadcastFailureLogged;

    /// <summary>The devices this pass has announced through <see cref="DeviceDiscovered"/>.</summary>
    private readonly List<IDeviceInfo> _announced = [];

    /// <param name="broadcastFinder">The broadcast finder. This finder owns it and disposes it.</param>
    /// <param name="recentDevices">The devices to probe by unicast on every pass.</param>
    /// <param name="probe">
    /// Sends one unicast query to an address and returns the reply, or <c>null</c> when nothing
    /// answered in time. <see cref="ProbeAsync(IPAddress, TimeSpan, CancellationToken)"/> when null;
    /// settable so tests send no packet.
    /// </param>
    /// <param name="mdnsFinder">
    /// The mDNS finder to run beside the broadcast pass, or <c>null</c> for none. This finder owns it
    /// and disposes it.
    /// </param>
    public RecentWifiDeviceFinder(
        IDeviceFinder broadcastFinder,
        IReadOnlyList<RecentWifiDevice> recentDevices,
        Func<IPAddress, TimeSpan, CancellationToken, Task<IDeviceInfo?>>? probe = null,
        IDeviceFinder? mdnsFinder = null)
    {
        _broadcastFinder = broadcastFinder ?? throw new ArgumentNullException(nameof(broadcastFinder));
        _recentDevices = recentDevices ?? throw new ArgumentNullException(nameof(recentDevices));
        _probe = probe ?? ProbeAsync;
        _mdnsFinder = mdnsFinder;
        _broadcastFinder.DeviceDiscovered += OnDeviceDiscovered;
        if (_mdnsFinder is not null)
        {
            _mdnsFinder.DeviceDiscovered += OnDeviceDiscovered;
        }
    }

    /// <inheritdoc />
    public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;

    /// <inheritdoc />
    public event EventHandler? DiscoveryCompleted;

    /// <inheritdoc />
    public async Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        lock (_announced) { _announced.Clear(); }

        try
        {
            // The probes and the mDNS browse listen for as long as the broadcast pass does, and stop
            // with it.
            using var probesEnd = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var window = timeout ?? DefaultListenWindow;
            var probes = _recentDevices
                .Select(device => ProbeRecentDeviceAsync(device, window, probesEnd.Token))
                .ToArray();
            var browse = BrowseMdnsAsync(window, probesEnd.Token);

            IReadOnlyList<IDeviceInfo> broadcastResults;
            try
            {
                broadcastResults = await _broadcastFinder.DiscoverAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The broadcast socket failed, but the probes and the mDNS browse are separate paths:
                // let them finish their window and keep what they found, so a board that one of them
                // reached is still connectable. Only a pass that found nothing on any path fails, so
                // the dialog still gives up when WiFi discovery cannot work at all (issue #290).
                var unicast = await Task.WhenAll(probes).ConfigureAwait(false);
                var others = Merge([], unicast.Concat(await browse.ConfigureAwait(false)));
                if (others.Count == 0)
                {
                    throw;
                }

                if (Interlocked.Exchange(ref _broadcastFailureLogged, 1) == 0)
                {
                    AppLogger.Instance.Warning(ex, "WiFi broadcast discovery failed. The devices found by mDNS or unicast are still listed.");
                }

                return others;
            }
            catch
            {
                // Cancelled by the caller.
                await probesEnd.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(probes).ConfigureAwait(false);
                await browse.ConfigureAwait(false);
                throw;
            }

            var unicastResults = await Task.WhenAll(probes).ConfigureAwait(false);
            var mdnsResults = await browse.ConfigureAwait(false);
            return Merge(broadcastResults, unicastResults.Concat(mdnsResults));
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
    /// The broadcast results, then each unicast or mDNS reply that is not the
    /// <see cref="SameDevice"/> as an earlier result. A null entry is a probe that got no reply, and
    /// adds nothing.
    /// </summary>
    internal static IReadOnlyList<IDeviceInfo> Merge(
        IReadOnlyList<IDeviceInfo> broadcastResults, IEnumerable<IDeviceInfo?> otherResults)
    {
        var merged = new List<IDeviceInfo>(broadcastResults);
        foreach (var reply in otherResults)
        {
            if (reply is not null && !merged.Any(found => SameDevice(found, reply)))
            {
                merged.Add(reply);
            }
        }

        return merged;
    }

    /// <summary>
    /// Sends the discovery query to <paramref name="host"/> by unicast and returns its reply, or
    /// <c>null</c> when it did not answer within <paramref name="timeout"/> or the pass ended first.
    /// </summary>
    /// <remarks>
    /// The socket takes an ephemeral port: the firmware answers to the sender's source port, so the
    /// reply comes back to this socket and not to the broadcast finder's sockets on port 30303.
    /// </remarks>
    internal static Task<IDeviceInfo?> ProbeAsync(IPAddress host, TimeSpan timeout, CancellationToken cancellationToken) =>
        ProbeAsync(host, DiscoveryPort, timeout, cancellationToken);

    /// <inheritdoc cref="ProbeAsync(IPAddress, TimeSpan, CancellationToken)"/>
    /// <param name="host">The address to ask.</param>
    /// <param name="discoveryPort">The UDP port to send the query to; settable so tests use a free one.</param>
    /// <param name="timeout">How long to wait for the reply; <see cref="Timeout.InfiniteTimeSpan"/> to wait until cancelled.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    internal static async Task<IDeviceInfo?> ProbeAsync(
        IPAddress host, int discoveryPort, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var udp = new UdpClient(host.AddressFamily);
            using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                window.CancelAfter(timeout);
            }

            await udp.SendAsync(QueryBytes, new IPEndPoint(host, discoveryPort), window.Token).ConfigureAwait(false);

            while (true)
            {
                var result = await udp.ReceiveAsync(window.Token).ConfigureAwait(false);
                if (!result.RemoteEndPoint.Address.Equals(host))
                {
                    continue;
                }

                if (ParseReply(result.Buffer, result.RemoteEndPoint) is { } device)
                {
                    return device;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (SocketException)
        {
            // No route, or the host refused the datagram: it did not answer.
            return null;
        }
    }

    /// <summary>
    /// Reads a discovery reply as Core's <see cref="WifiDeviceFinder"/> reads one (v2.0.0), so a
    /// device found by unicast is the same device record as one found by broadcast — the same MAC
    /// address is the identity the continuous scan tracks. <c>null</c> for the query's own echo,
    /// a power event, a frame that is not a device status message, or a reply without a valid TCP
    /// port, which no connect could use.
    /// </summary>
    internal static IDeviceInfo? ParseReply(byte[] data, IPEndPoint remoteEndPoint)
    {
        var text = Encoding.ASCII.GetString(data);
        if (text.Contains(NativeFinderQuery) || text.Contains(DaqifiFinderQuery) || text.Contains(PowerEvent))
        {
            return null;
        }

        DaqifiOutMessage message;
        try
        {
            using var stream = new MemoryStream(data);
            message = DaqifiOutMessage.Parser.ParseDelimitedFrom(stream);
        }
        catch (Exception)
        {
            return null;
        }

        if (message.DevicePort is < 1 or > 65535)
        {
            return null;
        }

        return new DeviceInfo
        {
            Name = message.HostName ?? "Unknown",
            SerialNumber = message.DeviceSn.ToString(CultureInfo.InvariantCulture),
            FirmwareVersion = message.DeviceFwRev ?? string.Empty,
            IpAddress = remoteEndPoint.Address,
            MacAddress = message.MacAddr.Length == 6 ? BitConverter.ToString(message.MacAddr.ToByteArray()) : string.Empty,
            Port = (int)message.DevicePort,
            Type = DeviceTypeDetector.DetectFromPartNumber(message.DevicePn),
            IsPowerOn = message.PwrStatus == 1,
            ConnectionType = Daqifi.Core.Device.Discovery.ConnectionType.Wifi,
        };
    }

    private async Task<IDeviceInfo?> ProbeRecentDeviceAsync(
        RecentWifiDevice recent, TimeSpan window, CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(recent.IpAddress, out var address))
        {
            return null;
        }

        IDeviceInfo? reply;
        try
        {
            reply = await _probe(address, window, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A probe must never fail the broadcast pass it runs beside.
            AppLogger.Instance.Warning(ex, $"The unicast discovery probe to {address} failed.");
            return null;
        }

        if (reply is not null)
        {
            Announce(reply);
        }

        return reply;
    }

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

    /// <summary>Raises <see cref="DeviceDiscovered"/> once per device (<see cref="SameDevice"/>) in a pass.</summary>
    private void Announce(IDeviceInfo device)
    {
        lock (_announced)
        {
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
    /// Whether two replies are from one board: the same serial number. A broadcast reply always has
    /// one; when an mDNS record from a responder that does not advertise one is compared, the same
    /// IP address.
    /// </summary>
    private static bool SameDevice(IDeviceInfo a, IDeviceInfo b) =>
        !string.IsNullOrWhiteSpace(a.SerialNumber) && !string.IsNullOrWhiteSpace(b.SerialNumber)
            ? string.Equals(a.SerialNumber, b.SerialNumber, StringComparison.OrdinalIgnoreCase)
            : Equals(a.IpAddress, b.IpAddress);
}
