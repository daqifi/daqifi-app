// Avalonia-only: no upstream counterpart, so no @port marker.

using Daqifi.Core.Communication.Transport;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device.SerialDevice;

/// <summary>
/// Connects a USB device again when its cable comes back after a dropped connection (issue #888).
/// </summary>
/// <remarks>
/// <para>
/// A watch starts when a USB device with a serial number drops. Each second the reconnector reads
/// the serial port names, which opens no port. When the dropped device's port is gone and then comes
/// back within <see cref="Window"/>, the reconnector connects a new device on that port through
/// <see cref="ConnectionManager.Connect"/>, the path a click in the connect dialog takes, so that
/// everything that path restores on a reconnect applies here too.
/// </para>
/// <para>
/// Only the same board is kept. A board with another serial number on the same port is
/// disconnected again. A failed connect is tried again on the next pass until the window ends. A
/// watch stops when the board is connected by another path (the connect dialog, for example). The
/// reconnector never starts a stream.
/// </para>
/// <para>
/// A port that comes back with a different name (another USB socket, or an OS that numbers it
/// again) is not found. The user connects that board from the connect dialog, as before.
/// </para>
/// <para>
/// UI thread only: <see cref="Watch"/> is called from the shell's notification handler, and the
/// loop's continuations come back to the thread that started it.
/// </para>
/// </remarks>
public sealed class UsbReplugReconnector
{
    /// <summary>How long after the drop the cable can come back and still be connected.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    /// <summary>The time between two reads of the port names.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly Func<IReadOnlyCollection<string>> _portNames;
    private readonly Func<string, IStreamingDevice> _createDevice;
    private readonly Func<IStreamingDevice, Task<ConnectionAttemptResult>> _connect;
    private readonly Action<IStreamingDevice> _disconnect;
    private readonly Func<IReadOnlyList<IStreamingDevice>> _connectedDevices;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<TimeSpan, Task> _delay;

    private readonly List<PendingReplug> _watches = [];
    private bool _running;

    /// <summary>One dropped device the reconnector waits for.</summary>
    private sealed class PendingReplug(
        string serialNumber, string portName, DateTime deadline, Action<IStreamingDevice> onReconnected)
    {
        public string SerialNumber { get; } = serialNumber;
        public string PortName { get; } = portName;
        public DateTime Deadline { get; } = deadline;
        public Action<IStreamingDevice> OnReconnected { get; } = onReconnected;

        /// <summary>
        /// The port was seen absent at least once. A drop that leaves the port in place (repeated
        /// I/O faults) is not a replug, and connecting at once would only fail the same way.
        /// </summary>
        public bool PortWasGone { get; set; }
    }

    /// <summary>The reconnector of the running app: the real ports and the shared connection manager.</summary>
    public UsbReplugReconnector()
        : this(
            static () => SerialStreamTransport.GetAvailablePortNames(),
            static port => new SerialStreamingDevice(port),
            static device => ConnectionManager.Instance.Connect(device),
            static device => ConnectionManager.Instance.Disconnect(device),
            static () => ConnectionManager.Instance.ConnectedDevices,
            static () => DateTime.UtcNow,
            static interval => Task.Delay(interval))
    {
    }

    /// <summary>Test seam: every outside dependency, so a test can drive the passes itself.</summary>
    internal UsbReplugReconnector(
        Func<IReadOnlyCollection<string>> portNames,
        Func<string, IStreamingDevice> createDevice,
        Func<IStreamingDevice, Task<ConnectionAttemptResult>> connect,
        Action<IStreamingDevice> disconnect,
        Func<IReadOnlyList<IStreamingDevice>> connectedDevices,
        Func<DateTime> utcNow,
        Func<TimeSpan, Task> delay)
    {
        _portNames = portNames;
        _createDevice = createDevice;
        _connect = connect;
        _disconnect = disconnect;
        _connectedDevices = connectedDevices;
        _utcNow = utcNow;
        _delay = delay;
    }

    /// <summary>
    /// Starts to wait for <paramref name="dropped"/> to come back on its USB port. A second drop of
    /// the same board replaces the first watch.
    /// </summary>
    /// <param name="dropped">The device the drop teardown removed.</param>
    /// <param name="onReconnected">Called on the UI thread with the new, connected device.</param>
    /// <returns>
    /// False, and nothing is watched, for a device that is not on USB or that has no serial number
    /// or port name: without them the same board cannot be found again.
    /// </returns>
    public bool Watch(IStreamingDevice dropped, Action<IStreamingDevice> onReconnected)
    {
        if (dropped is not SerialStreamingDevice serialDevice
            || string.IsNullOrWhiteSpace(serialDevice.DeviceSerialNo)
            || string.IsNullOrWhiteSpace(serialDevice.PortName))
        {
            return false;
        }

        _watches.RemoveAll(w => DeviceSerials.SameDevice(w.SerialNumber, serialDevice.DeviceSerialNo));
        _watches.Add(new PendingReplug(
            serialDevice.DeviceSerialNo, serialDevice.PortName, _utcNow() + Window, onReconnected));

        if (!_running)
        {
            _ = RunAsync();
        }

        return true;
    }

    /// <summary>True while at least one dropped device is waited for.</summary>
    internal bool IsWatching => _watches.Count > 0;

    private async Task RunAsync()
    {
        _running = true;
        try
        {
            while (_watches.Count > 0)
            {
                await _delay(PollInterval);
                await PollOnceAsync();
            }
        }
        catch (Exception ex)
        {
            // Fire-and-forget: nothing awaits this task, so a fault must end here, not vanish.
            AppLogger.Instance.Error(ex, "The USB reconnect watch failed; the user must connect the device again.");
            _watches.Clear();
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>One pass: drop the watches that ended, then connect each board whose port came back.</summary>
    internal async Task PollOnceAsync()
    {
        var now = _utcNow();
        var connected = _connectedDevices();
        _watches.RemoveAll(w =>
            now > w.Deadline
            || connected.Any(d => DeviceSerials.SameDevice(d.DeviceSerialNo, w.SerialNumber)));

        if (_watches.Count == 0)
        {
            return;
        }

        var ports = _portNames();
        foreach (var watch in _watches.ToList())
        {
            var present = ports.Any(p => string.Equals(p, watch.PortName, StringComparison.OrdinalIgnoreCase));
            if (!present)
            {
                watch.PortWasGone = true;
                continue;
            }

            if (watch.PortWasGone)
            {
                await TryReconnectAsync(watch);
            }
        }
    }

    private async Task TryReconnectAsync(PendingReplug watch)
    {
        var device = _createDevice(watch.PortName);
        var result = await _connect(device);
        if (result.Status != DAQiFiConnectionStatus.Connected)
        {
            // The board can still be starting up. The next pass tries again, until the window ends.
            AppLogger.Instance.Information(
                $"The USB port {watch.PortName} came back, but the connect ended {result.Status}; trying again.");
            return;
        }

        _watches.Remove(watch);

        if (!DeviceSerials.SameDevice(device.DeviceSerialNo, watch.SerialNumber))
        {
            AppLogger.Instance.Information(
                $"The USB port {watch.PortName} came back with a different device; disconnecting it.");
            _disconnect(device);
            return;
        }

        AppLogger.Instance.Information(
            $"{DeviceLabels.For(device)} connected again on {watch.PortName} after its cable came back.");
        watch.OnReconnected(device);
    }
}
