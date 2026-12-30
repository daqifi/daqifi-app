using System.IO;
using System.IO.Ports;
using Daqifi.Core.Device;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Firmware;
using ScpiMessageProducer = Daqifi.Core.Communication.Producers.ScpiMessageProducer;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.WiFiDevice;

namespace Daqifi.Desktop.Device.SerialDevice;

public class SerialStreamingDevice : AbstractStreamingDevice, IWifiChipInfoProvider, IStreamingDevice
{
    #region Properties
    private SerialPort? _port;
    private IStreamTransport? _transport;

    public SerialPort? Port
    {
        get => _port;
        set
        {
            if (_port != value)
            {
                _port = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PortName));
                OnPropertyChanged(nameof(DisplayIdentifier));
            }
        }
    }

    /// <summary>
    /// Gets the actual COM port name for UART communication
    /// This is needed because Name may be set to the device part number after discovery
    /// </summary>
    public string PortName => Port?.PortName ?? Name;

    /// <summary>The serial port: every wrapper of it shares one pending release (#890).</summary>
    protected override string? ReleaseEndpoint => ReleaseKeyFor(PortName, OperatingSystem.IsWindows());

    /// <summary>
    /// The release key of a port. Windows port names ignore case (<c>com7</c> opens <c>COM7</c>,
    /// and the connect dialog accepts either), so they share one key there. Device paths on macOS
    /// and Linux keep their case.
    /// </summary>
    internal static string ReleaseKeyFor(string portName, bool windows) =>
        "serial:" + (windows ? portName.ToUpperInvariant() : portName);

    /// <summary>
    /// USB physical-location key resolved by Core discovery for this device's port, or null if it
    /// couldn't be resolved (non-Windows, or the port couldn't be matched to a PnP instance). Stable
    /// across serial ⇄ HID-bootloader mode transitions on the same physical device, so it can target an
    /// auto-update's reboot-triggered bootloader search without racing the device path (which only
    /// exists once the device has already re-enumerated into bootloader mode).
    /// </summary>
    public string? LocationKey { get; set; }

    /// <summary>
    /// The serial number that the search read from the board on this port, or null when it read none or
    /// the user typed the port. A connect takes only that board: another one that was plugged into the port
    /// since then keeps its stream and its settings (#1190).
    /// </summary>
    internal ulong? DiscoveredSerial { get; set; }

    public override ConnectionType ConnectionType => ConnectionType.Usb;

    protected override CoreStreamingDevice? CoreDeviceForSd => CoreDevice;

    /// <inheritdoc/>
    public async Task<ReportedNetworkSettings?> ReadNetworkSettingsAsync() => CoreDevice is { } coreDevice
        ? await PostRestartNetworkSettings.ReadAsync(coreDevice, TimeSpan.Zero, NetworkSettingsReplyTimeout)
        : null;

    /// <summary>
    /// Finds the other programs that have this device's port open, before the connect opens it
    /// (#885). Settable only so a test can stand in for <c>lsof</c>.
    /// </summary>
    // WPF divergence: upstream is Windows-only, where the open itself refuses a held port.
    internal Func<string, IReadOnlyList<string>> FindOtherPortHolders { get; set; } =
        SerialPortHolderCheck.FindOtherHolders;

    /// <summary>
    /// Creates the transport that opens the port. Settable only so a test can connect without a real
    /// port. DTR must stay enabled or the device will not stream over USB.
    /// </summary>
    internal Func<string, IStreamTransport> CreateTransport { get; set; } =
        static portName => new SerialStreamTransport(portName, new SerialTransportOptions { EnableDtr = true });

    private string? _portBusyHint;

    /// <summary>
    /// Which other program has this device's port open while the USB tab lists the device, or null
    /// (#902). The connection dialog sets it after its discovery passes and shows it on the row.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string? PortBusyHint
    {
        get => _portBusyHint;
        set => SetProperty(ref _portBusyHint, value);
    }
    #endregion

    #region Constructor
    public SerialStreamingDevice(string portName)
    {
        Name = portName;
        Port = new SerialPort(portName);
    }

    internal SerialStreamingDevice(string portName, CoreStreamingDevice coreDevice)
        : this(portName)
    {
        CoreDevice = coreDevice ?? throw new ArgumentNullException(nameof(coreDevice));
    }

    /// <summary>
    /// Creates a SerialStreamingDevice with device info from Core's discovery.
    /// Use this constructor when device has already been probed.
    /// </summary>
    public SerialStreamingDevice(string portName, string? deviceName, string? serialNumber, string? firmwareVersion)
    {
        Name = !string.IsNullOrWhiteSpace(deviceName) ? deviceName : portName;
        Port = new SerialPort(portName);
        Metadata = Metadata with
        {
            SerialNumber = serialNumber ?? string.Empty,
            FirmwareVersion = firmwareVersion ?? string.Empty,
        };
        DiscoveredSerial = WifiIdentity.Serial(serialNumber);
    }

    #endregion
    #region Override Methods
    /// <summary>
    /// Connects a Core streaming device over the serial transport for the shared
    /// <see cref="AbstractStreamingDevice.Connect"/> template. <see cref="CoreDevice"/> is
    /// assigned before its transport connect so every failure path is cleaned up by
    /// <see cref="CleanupConnection"/>.
    /// </summary>
    protected override CoreStreamingDevice CreateCoreDevice()
    {
        // On macOS and Linux the open below succeeds even when another program has the port, unless
        // that program asked for exclusive use. The two programs then split the board's bytes, and
        // most samples are lost (#885). So look first, and stop with a message that names the program.
        var holders = FindOtherPortHolders(PortName);
        if (holders.Count > 0)
        {
            throw new SerialPortInUseException(PortName, holders);
        }

        // Use Core's transport for unified message handling (both send and receive).
        // The transport manages the actual SerialPort connection internally.
        _transport = CreateTransport(PortName);

        // Core 2.0's device Connect opens the transport (on a worker thread, so a stuck open can
        // be abandoned) before it initializes the device. Before the open, it waits until a discovery
        // probe of this app has closed the port (daqifi-core#1219, app #1331).
        CoreDevice = new CoreStreamingDevice(
            string.IsNullOrWhiteSpace(Name) ? "DAQiFi Serial Device" : Name,
            _transport)
        {
            ExpectedSerialNumber = DiscoveredSerial,
        };
        CoreDevice.Connect();
        return CoreDevice;
    }

    protected override void LogConnectFailure(Exception ex)
    {
        switch (ex)
        {
            case FileNotFoundException:
                // .NET's SerialPort.Open throws FileNotFoundException when the COM port no
                // longer exists (device unplugged, never present, or renamed). Treat as a
                // user/environmental condition, not an app bug — log a warning (keeping the
                // exception detail in the local log) instead of capturing to Sentry.
                AppLogger.Warning(ex, $"Cannot connect on {PortName}: port is not available");
                break;
            case UnauthorizedAccessException:
                // SerialPort.Open throws UnauthorizedAccessException when another process
                // already holds the port open (on Windows), and CreateCoreDevice throws its
                // SerialPortInUseException subtype when lsof finds a holder (macOS, Linux; #885).
                // Same classification as above.
                AppLogger.Warning(ex, $"Cannot connect on {PortName}: port is in use by another process");
                break;
            case SerialPortConnectException { Reason: not SerialPortConnectFailure.Unknown } openFailure:
                // Since Core 2.0 the transport wraps the open failures above in this IOException,
                // with a classified reason, so the two cases above no longer match a failed open.
                // A missing port, a held port and (on Linux) a user who is not in the serial group
                // are the same user conditions as above (#1240). An unclassified failure stays an
                // Error.
                AppLogger.Warning(ex, $"Cannot connect on {PortName}: {OpenFailureReason(openFailure.Reason)}");
                break;
            case DeviceIdentityMismatchException:
                AppLogger.Warning(ex, $"The device on {PortName} is not the one that the search found");
                break;
            case TimeoutException:
                // Core's InitializeAsync throws ChannelPopulationTimeoutException (a
                // TimeoutException) when the device does not report a usable channel configuration
                // within Core's channel-population timeout (8 s by default). Core owns that wait and
                // its re-requests; the app has no wait of its own (#669). A newly-enumerated COM
                // port whose driver/firmware hasn't settled yet, or a device that's unplugged/
                // powered off/stuck non-responsive, is a user/environmental condition, not an app
                // bug — same classification as the WiFi connect-timeout case (issues #517, #632).
                AppLogger.Warning(ex, $"Device on {PortName} did not respond within the connection timeout");
                break;
            case ScpiInitializationErrorException:
                // Core's init sequence throws the typed ScpiInitializationErrorException (Core #317)
                // when a command gets a SCPI -200 execution error back. Since Core 1.10.0 the
                // SYSTem:STReam:INTerface 0 switch is part of the same setup block as
                // echo/stop/power/stream-format/sysinfo (daqifi-core#918), so every case reads
                // "SCPI error during initialization"; before that the switch had its own site and
                // message. Firmware persists the last stream interface across sessions, so a device
                // previously left streaming over WiFi commonly triggers this on the next USB connect.
                // Classified by the typed exception, not a message match (Core added the type in
                // 1.3.0 for exactly this) — a device/environmental condition, not an app bug
                // (issue #589). See the WPF divergence note in AbstractStreamingDevice.
                AppLogger.Warning(ex,
                    $"Device on {PortName} returned a SCPI error during initialization " +
                    "(including stream-interface setup)");
                break;
            case InvalidOperationException when IsTransportDisconnectedError(ex):
                // The serial transport opens the COM port during CreateCoreDevice, then Core's init
                // reads/writes it. If the port closes in that window — device unplugged, powered off,
                // or the USB driver drops it mid-connect — Core throws the typed
                // TransportNotConnectedException (type-matched, so all its wordings are caught). That
                // includes .NET's raw "The BaseStream is only available when the port is open.": Core's
                // SerialStreamTransport wraps it, and nothing in the app reads SerialPort.BaseStream,
                // so the app no longer matches that text (issue #923). The port vanished
                // mid-initialization — a user/environmental condition, not an app bug — same
                // classification as the cases above (issue #588).
                AppLogger.Warning(ex, $"Device on {PortName} disconnected during initialization");
                break;
            default:
                AppLogger.Error(ex, $"Failed to connect on {PortName}");
                break;
        }
    }

    /// <summary>The log text for a classified open failure.</summary>
    private static string OpenFailureReason(SerialPortConnectFailure reason) => reason switch
    {
        SerialPortConnectFailure.NotFound => "port is not available",
        SerialPortConnectFailure.InUse => "port is in use by another process",
        _ => "access to the port is denied (another process has it, or this user has no permission)",
    };

    protected override void CleanupConnection()
    {
        // Unsubscribe Core device events and dispose the Core device first
        base.CleanupConnection();

        // Clean up transport (this handles the actual serial port)
        var transport = _transport;
        _transport = null;
        if (transport != null)
        {
            ReleaseConnectionPart(() =>
            {
                try
                {
                    // Dispose closes the port; Core 2.0 has no synchronous Disconnect on the transport.
                    transport.Dispose();
                }
                catch (Exception ex)
                {
                    AppLogger.Warning(ex, "Error disconnecting transport during cleanup");
                }
            });
        }

        // Note: Port cleanup is now handled by transport
    }

    #endregion

    #region Serial Device Only Methods
    /// <summary>
    /// Gets the connected Core serial streaming device used for firmware update workflows.
    /// </summary>
    internal CoreStreamingDevice ConnectedCoreStreamingDevice => CoreDevice ?? throw new InvalidOperationException(
        $"Core streaming device for {PortName} is not connected.");

    /// <summary>
    /// Powers on the WiFi module (<c>SYSTem:POWer:STATe 1</c>) so a subsequent chip-info query
    /// reaches a live module. After a PIC32 reboot the WiFi module comes back powered off, so the
    /// connect-time probe and the version check before a flash both call this first.
    /// </summary>
    public bool PowerOnWifiModule()
    {
        if (CoreDevice == null || !CoreDevice.IsConnected)
        {
            AppLogger.Warning($"Cannot power on WiFi module for {PortName}: core device is not connected.");
            return false;
        }

        try
        {
            AppLogger.Information($"Powering on WiFi module for {PortName}: SYSTem:POWer:STATe 1");
            CoreDevice.Send(ScpiMessageProducer.TurnDeviceOn);
            return true;
        }
        catch (Exception ex)
        {
            // A transport failure here shouldn't crash the probe/flash caller; report and let the
            // subsequent chip-info query surface the not-ready state.
            AppLogger.Warning(ex, $"Failed to power on WiFi module for {PortName}");
            return false;
        }
    }

    /// <summary>
    /// Queries the WiFi module chip information by delegating to the underlying Core device.
    /// </summary>
    public Task<WifiChipInfo?> GetWifiChipInfoAsync(CancellationToken cancellationToken = default)
    {
        if (CoreDevice is not IWifiChipInfoProvider provider)
            return Task.FromResult<WifiChipInfo?>(null);
        return provider.GetWifiChipInfoAsync(cancellationToken);
    }

    /// <summary>
    /// Returns the COM port name for this USB device
    /// </summary>
    protected override string GetUsbDisplayIdentifier()
    {
        try
        {
            var name = Port?.PortName;
            return string.IsNullOrWhiteSpace(name) ? "USB" : name;
        }
        catch
        {
            return "USB";
        }
    }
    #endregion
}
