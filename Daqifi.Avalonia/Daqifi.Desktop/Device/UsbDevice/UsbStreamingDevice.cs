// Downstream-only (mobile USB-OTG support). No upstream Daqifi.Desktop counterpart:
// the WPF desktop reaches USB only through SerialStreamingDevice (System.IO.Ports),
// which throws PlatformNotSupported on mobile. This device is the transport-injected
// sibling of SerialStreamingDevice — same AbstractStreamingDevice contract and the same
// Core streaming/SD pipeline, but with the concrete USB transport supplied by the host
// platform (e.g. the Android head's AndroidUsbStreamTransport over CDC-ACM) instead of a
// SerialPort. It is platform-neutral: it references only Core + the shared base, never
// System.IO.Ports and never any Android type, so it lives in the shared library.
//
// EXPERIMENTAL, UNVALIDATED ON HARDWARE — see docs/mobile-usb-feasibility.md.
// The transport it drives (the Android CDC-ACM implementation) needs on-device validation;
// this class only wires that transport into the existing device/SD/streaming machinery.

using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using Daqifi.Desktop.Device.Firmware;

namespace Daqifi.Desktop.Device.UsbDevice;

/// <summary>
/// A USB streaming device whose transport is injected rather than owning a
/// <c>SerialPort</c>. Mirrors <see cref="SerialDevice.SerialStreamingDevice"/> — including its
/// <c>CoreDeviceForSd =&gt; CoreDevice</c> override that lights up the SD-card offload path — but
/// stays platform-neutral by depending only on <see cref="IStreamTransport"/>. The concrete
/// transport (Android CDC-ACM, a test double, etc.) is constructed by the host platform and passed
/// to the constructor. Like the serial device, it has no wait of its own for the first status:
/// Core's <c>InitializeAsync</c> owns that wait (#669).
/// </summary>
public class UsbStreamingDevice : AbstractStreamingDevice, IStreamingDevice
{
    #region Properties
    private readonly IStreamTransport _transport;

    public override ConnectionType ConnectionType => ConnectionType.Usb;

    /// <summary>
    /// SD-card operations run over the same Core device as streaming for USB devices; returning
    /// it here (rather than the base's <c>null</c>) is what enables the SD offload path.
    /// </summary>
    protected override CoreStreamingDevice? CoreDeviceForSd => CoreDevice;

    /// <inheritdoc/>
    public async Task<ReportedNetworkSettings?> ReadNetworkSettingsAsync() => CoreDevice is { } coreDevice
        ? await PostRestartNetworkSettings.ReadAsync(coreDevice, TimeSpan.Zero, NetworkSettingsReplyTimeout)
        : null;
    #endregion

    #region Constructor
    /// <summary>
    /// Creates a USB streaming device over the supplied transport.
    /// </summary>
    /// <param name="transport">The connected-or-connectable USB transport to drive. The device
    /// takes ownership and disconnects/disposes it on cleanup.</param>
    /// <param name="name">Display name for the device.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="transport"/> is null.</exception>
    public UsbStreamingDevice(IStreamTransport transport, string name)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        Name = string.IsNullOrWhiteSpace(name) ? "DAQiFi USB Device" : name;
        IsStreaming = false;
    }

    /// <summary>
    /// Creates a USB streaming device with device info already known from discovery/probe.
    /// The 4-arg sibling of <see cref="SerialDevice.SerialStreamingDevice"/>'s discovery ctor.
    /// </summary>
    /// <param name="transport">The USB transport to drive.</param>
    /// <param name="name">Display name for the device.</param>
    /// <param name="serialNumber">The device serial number, if known.</param>
    /// <param name="firmwareVersion">The device firmware version, if known.</param>
    public UsbStreamingDevice(IStreamTransport transport, string name, string? serialNumber, string? firmwareVersion)
        : this(transport, name)
    {
        Metadata = Metadata with
        {
            SerialNumber = serialNumber ?? string.Empty,
            FirmwareVersion = firmwareVersion ?? string.Empty,
        };
    }
    #endregion

    #region Override Methods
    /// <summary>
    /// Connects the injected transport, builds a Core streaming device over it, and connects
    /// that for the shared <see cref="AbstractStreamingDevice.Connect"/> template. Mirrors
    /// <see cref="SerialDevice.SerialStreamingDevice.CreateCoreDevice"/>: <see cref="CoreDevice"/>
    /// is assigned before its connect so every failure path is torn down by
    /// <see cref="CleanupConnection"/>.
    /// </summary>
    protected override CoreStreamingDevice CreateCoreDevice()
    {
        // The transport manages the actual USB connection internally; for CDC-ACM the DTR line
        // must be asserted by the transport or the device will not stream over USB. Core 2.0's
        // device Connect opens the transport itself.
        CoreDevice = new CoreStreamingDevice(Name, _transport);
        CoreDevice.Connect();
        return CoreDevice;
    }

    /// <summary>
    /// Tears down the Core device (base) then DISCONNECTS the transport.
    /// </summary>
    /// <remarks>
    /// Must NOT dispose the transport here: <see cref="AbstractStreamingDevice.Connect"/>
    /// calls <c>CleanupConnection</c> FIRST (defensively) before <see cref="CreateCoreDevice"/>
    /// connects the transport — and unlike <see cref="SerialDevice.SerialStreamingDevice"/>
    /// (which re-creates its transport each connect), this transport is INJECTED and reused,
    /// so disposing it would make the immediately-following <c>_transport.Connect()</c> throw
    /// <see cref="ObjectDisposedException"/> and every connect fail before it starts. Disconnect
    /// releases the native USB connection and is a no-op when not yet connected (the pre-connect
    /// call on the first Connect). The transport is fully disposed via the Core device on the NEXT
    /// cleanup (<c>base.CleanupConnection</c> disposes CoreDevice, which owns the injected
    /// transport), so this device is single-use — the connector builds a fresh transport + device
    /// per connect attempt rather than reusing an instance.
    /// </remarks>
    /// <summary>The USB link: every wrapper of it shares one pending release (#890).</summary>
    protected override string? ReleaseEndpoint => "usb:" + _transport.ConnectionInfo;

    protected override void CleanupConnection()
    {
        // Unsubscribe Core device events and dispose the Core device first.
        base.CleanupConnection();

        var transport = _transport;
        ReleaseConnectionPart(() =>
        {
            try
            {
                // Off the caller's context: a transport's async disconnect must not resume on a UI
                // thread that this call is blocking.
                Task.Run(() => transport.DisconnectAsync()).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                AppLogger.Warning(ex, "Error disconnecting USB transport during cleanup");
            }
        });
    }

    /// <summary>
    /// USB devices have no COM port name on mobile; surface the display name (falling back to
    /// the base "USB") so <see cref="AbstractStreamingDevice.DisplayIdentifier"/> is meaningful.
    /// </summary>
    protected override string GetUsbDisplayIdentifier()
    {
        return string.IsNullOrWhiteSpace(Name) ? "USB" : Name;
    }
    #endregion
}
