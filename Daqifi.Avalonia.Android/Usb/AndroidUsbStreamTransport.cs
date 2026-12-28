// ============================================================================
// EXPERIMENTAL — UNVALIDATED ON HARDWARE.
//
// An IStreamTransport over an Android USB-host CDC-ACM (virtual serial) link to
// a DAQiFi device. This is the phone->DAQiFi (OTG) sibling of Core's
// SerialStreamTransport: it exposes a Stream whose reads/writes are Android bulk
// transfers on the CDC DATA interface's bulk IN/OUT endpoints, and it asserts the
// CDC line-state DTR so the device begins streaming (the desktop's hardest-won USB
// detail — see SerialStreamingDevice / mobile-usb-feasibility.md §2).
//
// The following MUST be validated on a real phone + device (see
// docs/mobile-usb-feasibility.md §"Must be validated on device"):
//   * CDC endpoint selection (that the DATA interface + its bulk IN/OUT are the
//     ones picked here, and the comms-interface index used for the DTR wIndex).
//   * The DTR SET_CONTROL_LINE_STATE control transfer actually starts the stream.
//   * Bulk-IN read/write buffering + timeout behavior sustains the sample rate
//     without host overrun.
//   * The permission grant + attach flow (in UsbDeviceConnector).
//   * SD round-trip (SD:LIST? / SD:GET / __END_OF_FILE__) over this transport.
//
// NOTE on the namespace shadow: inside a `Daqifi.Avalonia.Android` namespace the
// root `Android.*` namespace is shadowed, so every Android type is referenced
// UNqualified via the usings below — never write `Android.`-qualified names here
// (see the note in MainActivity.cs).
// ============================================================================

using Android.Hardware.Usb;
using Daqifi.Core.Communication.Transport;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Avalonia.Android.Usb;

/// <summary>
/// CDC-ACM <see cref="IStreamTransport"/> for a permission-granted Android <c>UsbDevice</c>.
/// </summary>
public sealed class AndroidUsbStreamTransport : IStreamTransport
{
    // USB CDC class control request to set the RS-232 line state (DTR/RTS) on the
    // Communications (ACM) interface. requestType 0x21 = Host->Device | Class | Interface.
    private const int RequestTypeClassInterfaceOut = 0x21;
    private const int SetControlLineState = 0x22;
    private const int DtrRtsAsserted = 0x0003; // bit0 = DTR, bit1 = RTS

    private const int ControlTransferTimeoutMs = 2000;

    private readonly UsbManager _manager;
    private readonly UsbDevice _device;

    private UsbDeviceConnection? _connection;
    private UsbInterface? _dataInterface;
    private UsbInterface? _commInterface;
    private UsbEndpoint? _bulkIn;
    private UsbEndpoint? _bulkOut;
    private UsbCdcStream? _stream;
    private volatile bool _connected; // the reader or the writer clears it when the board goes away
    private bool _disposed;

    /// <summary>
    /// Creates the transport for an already-enumerated, permission-granted device.
    /// </summary>
    /// <param name="manager">The Android USB service.</param>
    /// <param name="device">The DAQiFi USB device (permission must already be granted).</param>
    public AndroidUsbStreamTransport(UsbManager manager, UsbDevice device)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _device = device ?? throw new ArgumentNullException(nameof(device));
    }

    /// <inheritdoc />
    public Stream Stream
    {
        get
        {
            var stream = _stream;
            if (!_connected || stream == null)
            {
                throw new TransportNotConnectedException(
                    $"Android USB transport is not connected ({ConnectionInfo}).");
            }
            return stream;
        }
    }

    /// <inheritdoc />
    public bool IsConnected => _connected && _connection != null;

    /// <inheritdoc />
    public string ConnectionInfo =>
        $"USB CDC: {_device.DeviceName} (VID 0x{_device.VendorId:X4} / PID 0x{_device.ProductId:X4})";

    /// <inheritdoc />
    /// <remarks>
    /// Always true: this is a USB link. Core 2.0 reads it to decide how SD card operations prepare
    /// the shared SPI bus, and refuses SD logging on a link that is not USB.
    /// </remarks>
    public bool IsUsbConnection => true;

    /// <inheritdoc />
    public event EventHandler<TransportStatusEventArgs>? StatusChanged;

    private void ConnectCore()
    {
        ThrowIfDisposed();
        if (_connected)
        {
            return;
        }

        // After a lost link the dead connection stays open until here or a disconnect.
        SafeTeardown();

        try
        {
            // Locate the CDC DATA interface + its bulk IN/OUT endpoints, and the
            // Communications (ACM) interface whose index the DTR control transfer targets.
            ResolveInterfacesAndEndpoints();

            if (_dataInterface == null || _bulkIn == null || _bulkOut == null)
            {
                throw new InvalidOperationException(
                    "No CDC data interface with bulk IN and OUT endpoints was found on the USB device.");
            }

            var connection = _manager.OpenDevice(_device)
                ?? throw new InvalidOperationException("UsbManager.OpenDevice returned null (permission not granted?).");
            _connection = connection;
            L("OpenDevice OK");

            // Claim the data interface (force:true detaches any kernel driver). Best-effort
            // claim of the comms interface too — some stacks require it for the class request.
            var claimedData = connection.ClaimInterface(_dataInterface, true);
            L($"ClaimInterface(data) => {claimedData}");
            if (!claimedData)
            {
                throw new InvalidOperationException("Failed to claim the CDC data interface.");
            }
            if (_commInterface != null)
            {
                var claimedComm = connection.ClaimInterface(_commInterface, true);
                L($"ClaimInterface(comm) => {claimedComm}");
            }

            AssertDtr(connection);

            var (bulkIn, bulkOut) = (_bulkIn, _bulkOut);
            _stream = new UsbCdcStream(
                (buffer, offset, count, timeoutMs) => connection.BulkTransfer(bulkIn, buffer, offset, count, timeoutMs),
                (buffer, offset, count, timeoutMs) => connection.BulkTransfer(bulkOut, buffer, offset, count, timeoutMs),
                IsDeviceAttached,
                OnLinkLost);
            _connected = true;
            L("transport connected");
            OnStatusChanged(true, null);
        }
        catch (Exception ex)
        {
            L($"CONNECT FAILED: {ex.GetType().Name}: {ex.Message}");
            AppLogger.Instance.Warning(ex, $"Failed to connect Android USB transport ({ConnectionInfo})");
            SafeTeardown();
            OnStatusChanged(false, ex);
            throw;
        }
    }

    /// <inheritdoc />
    public Task ConnectAsync(
        ConnectionRetryOptions? retryOptions = null,
        CancellationToken cancellationToken = default)
    {
        // Retry options are accepted for interface parity; the underlying open is synchronous
        // and cheap, so a single attempt is made (matching NoRetry semantics).
        cancellationToken.ThrowIfCancellationRequested();
        ConnectCore();
        return Task.CompletedTask;
    }

    private void DisconnectCore()
    {
        // After a lost link the connection is still open, and the loss is already reported.
        var wasConnected = _connected;
        SafeTeardown();
        if (wasConnected)
        {
            OnStatusChanged(false, null);
        }
    }

    /// <summary>
    /// True while Android lists the device. A board that was unplugged and plugged in again, or that
    /// restarted, gets a new device name, so this is false for the device that this transport opened.
    /// </summary>
    private bool IsDeviceAttached() =>
        _manager.DeviceList is not { } devices || devices.ContainsKey(_device.DeviceName);

    /// <summary>
    /// The board is gone (the cable is out). Reads as closed first and then says so, which is how
    /// Core learns of a lost connection. The USB connection stays open: this runs on Core's reader
    /// or writer thread, and the other one can be in a transfer on it. The disconnect that follows
    /// stops both and closes it.
    /// </summary>
    private void OnLinkLost(Exception error)
    {
        if (!_connected)
        {
            return;
        }

        _connected = false;
        L($"link lost: {error.Message}");
        OnStatusChanged(false, error);
    }

    /// <inheritdoc />
    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DisconnectCore();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            SafeTeardown();
        }
        catch
        {
            // Ignore errors during disposal.
        }

        _disposed = true;
    }

    // Diagnostic log straight to Android logcat (tag "DaqifiUsb"). AppLogger writes
    // to an NLog file inside the app's private dir, which is unreadable on a Release
    // (non-debuggable) build — logcat is readable over adb, so the on-device USB
    // bring-up logs here. `global::` is required: the enclosing Daqifi.Avalonia.Android
    // namespace shadows the root Android namespace.
    private static void L(string message) => global::Android.Util.Log.Info("DaqifiUsb", message);

    private void ResolveInterfacesAndEndpoints()
    {
        L($"device={_device.DeviceName} VID=0x{_device.VendorId:X4} PID=0x{_device.ProductId:X4} interfaces={_device.InterfaceCount}");
        for (var i = 0; i < _device.InterfaceCount; i++)
        {
            var iface = _device.GetInterface(i);
            L($"  iface[{i}] id={iface.Id} class={iface.InterfaceClass}({(int)iface.InterfaceClass}) subclass={iface.InterfaceSubclass} proto={iface.InterfaceProtocol} endpoints={iface.EndpointCount}");
            for (var e = 0; e < iface.EndpointCount; e++)
            {
                var ep0 = iface.GetEndpoint(e);
                L($"    ep[{e}] addr=0x{(int)ep0.Address:X2} type={ep0.Type} dir={ep0.Direction} maxPkt={ep0.MaxPacketSize}");
            }

            if (iface.InterfaceClass == UsbClass.Comm)
            {
                _commInterface ??= iface;
                continue;
            }

            if (iface.InterfaceClass != UsbClass.CdcData)
            {
                continue;
            }

            UsbEndpoint? bulkIn = null;
            UsbEndpoint? bulkOut = null;
            for (var e = 0; e < iface.EndpointCount; e++)
            {
                var ep = iface.GetEndpoint(e);
                if (ep.Type != UsbAddressing.XferBulk)
                {
                    continue;
                }

                if (ep.Direction == UsbAddressing.In)
                {
                    bulkIn ??= ep;
                }
                else if (ep.Direction == UsbAddressing.Out)
                {
                    bulkOut ??= ep;
                }
            }

            if (bulkIn != null && bulkOut != null)
            {
                _dataInterface = iface;
                _bulkIn = bulkIn;
                _bulkOut = bulkOut;
                // Keep scanning only if we still lack a comms interface for the DTR wIndex.
                if (_commInterface != null)
                {
                    break;
                }
            }
        }
        L($"resolved: dataInterface={(_dataInterface != null ? _dataInterface.Id.ToString() : "NONE")} " +
          $"bulkIn={(_bulkIn != null ? $"0x{(int)_bulkIn.Address:X2}" : "NONE")} " +
          $"bulkOut={(_bulkOut != null ? $"0x{(int)_bulkOut.Address:X2}" : "NONE")} " +
          $"commInterface={(_commInterface != null ? _commInterface.Id.ToString() : "NONE")}");
    }

    private void AssertDtr(UsbDeviceConnection connection)
    {
        // wIndex is the Communications (ACM) interface number; fall back to 0 when the comms
        // interface could not be identified (single-interface stacks).
        var interfaceIndex = _commInterface?.Id ?? 0;

        var result = connection.ControlTransfer(
            (UsbAddressing)RequestTypeClassInterfaceOut,
            SetControlLineState,
            DtrRtsAsserted,
            interfaceIndex,
            null,
            0,
            ControlTransferTimeoutMs);

        L($"DTR SET_CONTROL_LINE_STATE wIndex={interfaceIndex} => {result} (>=0 is OK)");
        if (result < 0)
        {
            AppLogger.Instance.Warning(
                $"DTR SET_CONTROL_LINE_STATE control transfer returned {result} on {ConnectionInfo}; " +
                "the device may not start streaming (needs on-device validation).");
        }
    }

    private void SafeTeardown()
    {
        _connected = false;
        _stream?.Dispose(); // ends an SD card read that still waits
        _stream = null;

        var connection = _connection;
        _connection = null;
        if (connection == null)
        {
            return;
        }

        try
        {
            if (_dataInterface != null)
            {
                connection.ReleaseInterface(_dataInterface);
            }
            if (_commInterface != null)
            {
                connection.ReleaseInterface(_commInterface);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Error releasing USB interfaces during teardown");
        }

        try
        {
            connection.Close();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Error closing USB connection during teardown");
        }
    }

    private void OnStatusChanged(bool isConnected, Exception? error)
    {
        StatusChanged?.Invoke(this, new TransportStatusEventArgs(isConnected, ConnectionInfo, error));
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(AndroidUsbStreamTransport));
        }
    }
}
