using System.Net;
using System.Net.Sockets;
using Daqifi.Avalonia.Services;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using CoreDeviceInfo = Daqifi.Core.Device.Discovery.IDeviceInfo;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device.WiFiDevice;

/// <summary>
/// WiFi streaming device that uses Core's DaqifiStreamingDevice directly for communication.
/// SD-card file access (LIST / download / delete) is available over WiFi/TCP as well as USB:
/// the firmware routes SD replies to whichever link issued the request
/// (daqifi-nyquist-firmware #598/#599), and Core's SD path drives its protobuf-consumer
/// pause/swap against the transport stream regardless of transport type — so this device
/// exposes <see cref="AbstractStreamingDevice.CoreDeviceForSd"/> the same way the USB/serial
/// devices do (issue #1).
/// </summary>
public class DaqifiStreamingDevice : AbstractStreamingDevice
{
    // A connect replaces Metadata with what the board that answered reports. Keep the
    // original discovery identity separately, and leave manual IP connections unpinned.
    private readonly ulong? _discoveredSerial;

    #region Properties

    public int Port { get; set; }
    public bool IsPowerOn { get; set; }
    public override ConnectionType ConnectionType => ConnectionType.Wifi;

    /// <summary>
    /// The grey line under <see cref="AbstractStreamingDevice.DiscoveryLabel"/> in the connect
    /// dialog: the IP address, after the WiFi host name when the label no longer shows it
    /// (issue #816).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string DiscoveryDetail =>
        string.IsNullOrWhiteSpace(Name) || DiscoveryLabel == Name ? IpAddress : $"{Name} · {IpAddress}";

    /// <inheritdoc />
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(DiscoveryLabel) or nameof(IpAddress))
        {
            OnPropertyChanged(nameof(DiscoveryDetail));
        }
    }

    // SD file operations run over the same TCP stream this device already uses for
    // streaming — Core's SD path is transport-agnostic (issue #1). Mirrors the
    // serial/USB devices' CoreDeviceForSd override.
    protected override CoreStreamingDevice? CoreDeviceForSd => CoreDevice;

    #endregion

    #region Constructor
    /// <summary>
    /// Creates a WiFi device wrapper from Core discovery metadata.
    /// </summary>
    /// <param name="deviceInfo">The discovered device metadata.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="deviceInfo"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="deviceInfo"/> does not contain the IP address or TCP port required for WiFi.
    /// </exception>
    public DaqifiStreamingDevice(CoreDeviceInfo deviceInfo)
    {
        ArgumentNullException.ThrowIfNull(deviceInfo);

        if (deviceInfo.IpAddress == null)
        {
            throw new ArgumentException("WiFi device discovery info must include an IP address.", nameof(deviceInfo));
        }

        if (!deviceInfo.Port.HasValue)
        {
            throw new ArgumentException("WiFi device discovery info must include a TCP port.", nameof(deviceInfo));
        }

        _discoveredSerial = WifiIdentity.Serial(deviceInfo.SerialNumber);
        Name = deviceInfo.Name;
        Metadata = Metadata with
        {
            SerialNumber = deviceInfo.SerialNumber,
            IpAddress = deviceInfo.IpAddress.ToString(),
            MacAddress = deviceInfo.MacAddress ?? string.Empty,
            FirmwareVersion = deviceInfo.FirmwareVersion,
        };
        // From the part number in the discovery reply, so the connect dialog can show the label
        // the device keeps after it connects (issue #816). The connect sets it again from Core.
        DeviceType = deviceInfo.Type;
        // The name the owner gave the board, so the row shows it before the connect, as the mobile
        // card does (daqifi-core#1092). The connect reads it again from the status reply.
        FriendlyName = deviceInfo.FriendlyName ?? string.Empty;
        Port = deviceInfo.Port.Value;
        IsPowerOn = deviceInfo.IsPowerOn;
        IsStreaming = false;
    }

    /// <summary>
    /// Creates a WiFi device wrapper for a manual (user-entered) IP connection, where no
    /// discovery metadata exists — only the address, TCP data port, and a display name are known.
    /// The shared <see cref="AbstractStreamingDevice.Connect"/> template drives the actual
    /// connection through Core's <see cref="DaqifiDeviceFactory"/> (see <see cref="CreateCoreDevice"/>),
    /// so there is no need to fabricate a discovery-shaped <c>IDeviceInfo</c> (issue #620).
    /// </summary>
    /// <param name="ipAddress">The device IP address.</param>
    /// <param name="port">The TCP data port to connect to. Must be in the valid TCP range (1–65535).</param>
    /// <param name="name">Display name for the device.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="ipAddress"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="port"/> is not a valid TCP port (1–65535).
    /// </exception>
    public DaqifiStreamingDevice(IPAddress ipAddress, int port, string name)
    {
        ArgumentNullException.ThrowIfNull(ipAddress);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);

        Name = string.IsNullOrWhiteSpace(name) ? "DAQiFi Device" : name;
        Metadata = Metadata with { IpAddress = ipAddress.ToString() };
        Port = port;
        IsPowerOn = true;
        IsStreaming = false;
    }

    /// <summary>
    /// Resolves a user-entered endpoint — an IP literal or a host name — and wraps it for a manual
    /// connect on Core's default TCP data port. Name resolution, the IPv4-first preference and the
    /// socket failures they raise are transport concerns; the connect dialog that calls this only
    /// needs to know whether it got a device.
    /// </summary>
    /// <returns>
    /// The device, or <c>null</c> when the endpoint resolves to no address — in which case this
    /// has already logged exactly one warning saying why, so the caller only reports to the user.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="endpointInput"/> is not a valid IP address or host name.
    /// </exception>
    // Upstream keeps this in the dialog; the backlink moves with the logic rather than being dropped.
    public static async Task<DaqifiStreamingDevice?> CreateForManualEndpointAsync(
        string endpointInput, string name)
    {
        // The dialog already refuses a blank box; stating it makes the "invalid endpoint" contract
        // one exception type rather than whatever Dns happens to do with whitespace.
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointInput);

        var ipAddress = ParseManualAddress(endpointInput);
        if (ipAddress is null)
        {
            // A host name can hold the name of a person. The filters for addresses see to a plain address.
            Common.Loggers.PrivateDetails.Hide(endpointInput, "<address>");
            try
            {
                var resolved = await Dns.GetHostAddressesAsync(endpointInput);
                ipAddress = resolved.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? resolved.FirstOrDefault();
            }
            catch (SocketException ex)
            {
                // Both failure paths log here and nowhere else: one warning per failed lookup,
                // with the socket detail, next to this device's other transport failures.
                Common.Loggers.AppLogger.Instance.Warning(
                    ex, $"Failed to resolve manual WiFi endpoint '{endpointInput}'");
                return null;
            }

            if (ipAddress == null)
            {
                Common.Loggers.AppLogger.Instance.Warning(
                    $"Manual WiFi endpoint '{endpointInput}' did not resolve to an IP address.");
                return null;
            }
        }

        return new DaqifiStreamingDevice(ipAddress, DaqifiDeviceFactory.DefaultTcpDataPort, name);
    }

    /// <summary>Returns null only for a name to resolve. Numeric input must not fall through
    /// to DNS, which can reinterpret shorthand or zero-padded IPv4 just like IPAddress.Parse.</summary>
    private static IPAddress? ParseManualAddress(string input)
    {
        if (input.All(c => char.IsAsciiDigit(c) || c == '.'))
        {
            var octets = input.Split('.');
            if (octets.Length == 4 && octets.All(octet =>
                    (octet.Length == 1 || !octet.StartsWith('0')) && byte.TryParse(octet, out _)))
            {
                return IPAddress.Parse(input);
            }
        }
        else if (!IPAddress.TryParse(input, out var address))
        {
            return null;
        }
        else if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address;
        }

        // Also reject hexadecimal IPv4 literals accepted by TryParse (e.g. 0x7f000001).
        throw new ArgumentException("Expected four decimal IPv4 octets without leading zeros.", nameof(input));
    }

    #endregion

    #region Override Methods
    /// <summary>
    /// Connects a Core streaming device over TCP for the shared
    /// <see cref="AbstractStreamingDevice.Connect"/> template.
    /// </summary>
    /// <exception cref="DeviceNotConnectedException">
    /// The TCP connect was accepted, but the link closed before this method could return the device.
    /// </exception>
    protected override CoreStreamingDevice CreateCoreDevice()
    {
        var options = new DeviceConnectionOptions
        {
            DeviceName = string.IsNullOrWhiteSpace(Name) ? "DAQiFi Device" : Name,
            ConnectionRetry = ConnectionRetryOptions.NoRetry,
            InitializeDevice = false,
            // The address can belong to a different board since the discovery reply. Core then
            // asks only for the status until the serial is confirmed, so a board that the user did
            // not select gets no command that stops its stream or changes its settings (#1190).
            ExpectedSerialNumber = _discoveredSerial
        };

        // Before the socket opens, because it stays on the network it was opened on (#1281).
        using var network = BoardNetwork.HoldFor(IpAddress);

        // Core 2.0 removed the blocking ConnectTcp. The connect template is synchronous, so the
        // async factory runs off the caller's context: its continuations must not need a UI
        // thread that this call is blocking.
        var coreDevice = Task.Run(() => DaqifiDeviceFactory.ConnectTcpAsync(IpAddress, Port, options))
            .GetAwaiter().GetResult();

        if (!coreDevice.IsConnected)
        {
            // A peer that accepts and closes at once (for example a port forward with nothing
            // behind it) can drop the link before this check. Throw, so that Connect() keeps a
            // reason in LastConnectError: a null return gave none, and the phone said "no
            // connection was made" instead of "the connection closed during setup" (#1223).
            coreDevice.Dispose();
            throw new DeviceNotConnectedException(
                $"The device at {IpAddress}:{Port} closed the connection during setup.");
        }

        return coreDevice;
    }

    /// <summary>
    /// Turns a connect that ended before Core confirmed the serial number into the exception that
    /// both apps show, and that the phone uses to drop the stale row.
    /// </summary>
    /// <remarks>
    /// Core has no type of its own for a board that sends no status during this check: it throws a
    /// plain <see cref="TimeoutException"/>. A TCP connect that timed out does too, but did not open
    /// the link. A <see cref="ChannelPopulationTimeoutException"/> comes after the check, so the
    /// board is the selected one.
    /// </remarks>
    protected override Exception ToConnectError(Exception ex) => (ex, _discoveredSerial) switch
    {
        (DeviceIdentityMismatchException mismatch, { } expected) =>
            new WifiIdentityException(expected, WifiIdentity.Serial(mismatch.ActualIdentity.SerialNumber)),
        (TimeoutException and not ChannelPopulationTimeoutException, { } expected) when LastConnectOpenedLink =>
            WifiIdentityException.NoStatus(expected),
        _ => ex,
    };

    protected override void LogConnectFailure(Exception ex)
    {
        switch (ex)
        {
            case WifiIdentityException:
                AppLogger.Warning(ex, $"The device at {IpAddress}:{Port} did not confirm the serial number from discovery");
                break;
            case TimeoutException:
                // Core's TcpStreamTransport surfaces an exhausted connection timeout as a
                // TimeoutException (daqifi-core#237). An unreachable device (powered off,
                // stale discovery entry, wrong subnet) is a user/environmental condition,
                // not an app bug — log a warning (keeping the exception detail in the
                // local log) instead of capturing to Sentry (issue #517).
                AppLogger.Warning(ex, $"Device at {IpAddress}:{Port} did not respond within the connection timeout");
                break;
            case SocketException socketEx:
                // Connection refused / host unreachable. Same classification as above.
                AppLogger.Warning(ex, $"Cannot reach device at {IpAddress}:{Port}: {socketEx.SocketErrorCode}");
                break;
            case ScpiInitializationErrorException:
                // Core's init throws the typed ScpiInitializationErrorException (Core #317) when an
                // init command gets a SCPI -200 back. The WiFi transport runs the identical Core init
                // sequence as serial (the shared Connect template runs InitializeAsync after the TCP
                // connect), so a device left in a bad state is the same device/environmental condition
                // here, not an app bug — downgrade to a Warning, mirroring the serial classification
                // (issues #589, #709). Classified by the typed exception, not a message match. See the
                // WPF divergence note in AbstractStreamingDevice.
                AppLogger.Warning(ex, $"Device at {IpAddress}:{Port} returned a SCPI error during initialization");
                break;
            case InvalidOperationException when IsTransportDisconnectedError(ex):
                // Core opens the TCP transport in CreateCoreDevice, then the shared Connect template
                // runs InitializeAsync over it. If the connection drops in that window — device powered
                // off, WiFi/AP drop, host roams networks — Core throws the typed
                // TransportNotConnectedException (matched by type, not message — it surfaces with several
                // wordings incl. "no longer connected" from the SCPI-init exchange). Same
                // device/environmental condition the serial path downgrades (issue #588); classify it as
                // a Warning here too (issue #740).
                AppLogger.Warning(ex, $"Device at {IpAddress}:{Port} disconnected during initialization");
                break;
            default:
                AppLogger.Error(ex, $"Problem with connecting to DAQiFi Device at {IpAddress}:{Port}");
                break;
        }
    }

    #endregion

    #region Object overrides
    public override bool Equals(object? obj)
    {
        if (obj is not DaqifiStreamingDevice other) { return false; }
        if (Name != other.Name) { return false; }
        if (IpAddress != other.IpAddress) { return false; }
        // Two boards behind a router with port forwarding have one address, and one that the user connects by IP has no MAC address.
        if (Port != other.Port) { return false; }
        if (MacAddress != other.MacAddress) { return false; }
        return true;
    }

    // Overriding Equals without GetHashCode makes hashed lookups (HashSet/Dictionary)
    // inconsistent with equality; combine the same fields Equals compares.
    // NOTE: Name/IpAddress/Port/MacAddress are mutable, so a device's value-hash can change
    // after insertion. Collections that must track *object identity* across such mutations
    // (subscription sets, connected-device maps) key on ReferenceComparer instead — see
    // DaqifiViewModel/ProfilesPaneViewModel. This value-hash exists only for value-equality
    // uses that don't outlive a field change.
    public override int GetHashCode() => HashCode.Combine(Name, IpAddress, Port, MacAddress);
    #endregion
}
