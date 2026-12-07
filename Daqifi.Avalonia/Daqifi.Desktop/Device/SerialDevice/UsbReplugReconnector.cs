// Avalonia-only: no upstream counterpart, so no @port marker.

using System.Diagnostics;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device.SerialDevice;

/// <summary>
/// Connects a USB device again when its cable comes back after a dropped connection (issue #888).
/// </summary>
/// <remarks>
/// <para>
/// A watch starts when a USB device with a serial number drops. Four times a second the reconnector
/// reads the serial port names, which opens no port. When the dropped device's port is gone and then comes
/// back within <see cref="Window"/>, the reconnector first identifies the board on that port with
/// one discovery pass, as the connect dialog does. Only when its serial number is the dropped
/// board's does it connect it, through <see cref="ConnectionManager.Connect"/>: the path a click in
/// the connect dialog takes, so that everything that path restores on a reconnect applies here too.
/// </para>
/// <para>
/// A different board on the port is never connected, so the connect's side effects (the cleared
/// channel set, the device list) never touch a board the user did not ask for. A board that cannot
/// be identified yet, or a failed connect, is tried again on the next pass until the window ends. A
/// watch stops when the board is connected by another path (the connect dialog, for example); that
/// counts as connected again. When a watch ends without the board (the window ended, another board
/// came back on the port, or the loop failed), the caller is told, so that it stops promising a
/// reconnect. The reconnector never starts a stream.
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

    /// <summary>
    /// The time between two reads of the port names. Short, because the user looks at the screen
    /// while the board comes back; a read of the names opens no port and is cheap.
    /// </summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest the discovery pass that identifies a returned board may take.</summary>
    private static readonly TimeSpan IdentifyTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<IReadOnlyCollection<string>> _portNames;
    private readonly Func<string, Task<IStreamingDevice?>> _identify;
    private readonly Func<IStreamingDevice, Task<ConnectionAttemptResult>> _connect;
    private readonly Action<IStreamingDevice> _disconnect;
    private readonly Func<IReadOnlyList<IStreamingDevice>> _connectedDevices;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<TimeSpan, Task> _delay;

    private readonly List<PendingReplug> _watches = [];
    private bool _running;

    /// <summary>One dropped device the reconnector waits for.</summary>
    private sealed class PendingReplug(
        string serialNumber,
        string portName,
        DateTime deadline,
        Action<IStreamingDevice> onReconnected,
        Action? onGaveUp)
    {
        public string SerialNumber { get; } = serialNumber;
        public string PortName { get; } = portName;
        public DateTime Deadline { get; } = deadline;
        public Action<IStreamingDevice> OnReconnected { get; } = onReconnected;
        public Action? OnGaveUp { get; } = onGaveUp;

        /// <summary>When the port was first seen back, for the time a reconnect takes (log only).</summary>
        public DateTime? PortBackAt { get; set; }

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
            IdentifyBoardOnPortAsync,
            static device => ConnectionManager.Instance.Connect(device),
            static device => ConnectionManager.Instance.Disconnect(device),
            static () => ConnectionManager.Instance.ConnectedDevices,
            static () => DateTime.UtcNow,
            static interval => Task.Delay(interval))
    {
    }

    /// <summary>Test seam: every outside dependency, so a test can drive the passes itself.</summary>
    /// <param name="portNames">The serial port names now present.</param>
    /// <param name="identify">
    /// The board now on a port, as a device that is not connected yet and carries the serial number
    /// discovery read; null when no board answered.
    /// </param>
    /// <param name="connect">The app's connect path.</param>
    /// <param name="disconnect">The app's disconnect path.</param>
    /// <param name="connectedDevices">The devices now connected.</param>
    /// <param name="utcNow">The clock.</param>
    /// <param name="delay">The wait between two passes.</param>
    internal UsbReplugReconnector(
        Func<IReadOnlyCollection<string>> portNames,
        Func<string, Task<IStreamingDevice?>> identify,
        Func<IStreamingDevice, Task<ConnectionAttemptResult>> connect,
        Action<IStreamingDevice> disconnect,
        Func<IReadOnlyList<IStreamingDevice>> connectedDevices,
        Func<DateTime> utcNow,
        Func<TimeSpan, Task> delay)
    {
        _portNames = portNames;
        _identify = identify;
        _connect = connect;
        _disconnect = disconnect;
        _connectedDevices = connectedDevices;
        _utcNow = utcNow;
        _delay = delay;
    }

    /// <summary>
    /// Starts to wait for <paramref name="dropped"/> to come back on its USB port. A second drop of
    /// the same board replaces the first watch, but keeps its callbacks: when the board comes back or
    /// the watch gives up, the callbacks of both drops are called, in the order of the drops.
    /// </summary>
    /// <param name="dropped">The device the drop teardown removed.</param>
    /// <param name="onReconnected">
    /// Called on the UI thread with the connected device: the one the reconnector connected, or the
    /// one the user connected by another path.
    /// </param>
    /// <param name="onGaveUp">
    /// Called on the UI thread when the watch ends without the board: the window ended, another
    /// board came back on the port, or the loop failed.
    /// </param>
    /// <returns>
    /// False, and nothing is watched, for a device that is not on USB or that has no serial number
    /// or port name: without them the same board cannot be found again.
    /// </returns>
    public bool Watch(IStreamingDevice dropped, Action<IStreamingDevice> onReconnected, Action? onGaveUp = null)
    {
        if (dropped is not SerialStreamingDevice serialDevice
            || string.IsNullOrWhiteSpace(serialDevice.DeviceSerialNo)
            || string.IsNullOrWhiteSpace(serialDevice.PortName))
        {
            return false;
        }

        // A loose cable can drop the board again before its first watch ended. The new watch takes
        // over, and the first drop's notice must get the same final state (issue #903).
        foreach (var replaced in _watches.Where(w => DeviceSerials.SameDevice(w.SerialNumber, serialDevice.DeviceSerialNo)).ToList())
        {
            _watches.Remove(replaced);
            onReconnected = replaced.OnReconnected + onReconnected;
            onGaveUp = replaced.OnGaveUp + onGaveUp;
        }

        var watch = new PendingReplug(
            serialDevice.DeviceSerialNo, serialDevice.PortName, _utcNow() + Window, onReconnected, onGaveUp);

        // Core reports a USB drop when its port is gone, so the port is usually absent here. Record
        // that now: a user who plugs the cable in again before the first pass must still be seen
        // to have taken it out.
        try
        {
            watch.PortWasGone = !IsPresent(_portNames(), watch.PortName);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not read the serial port names when a USB device dropped.");
        }

        _watches.Add(watch);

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
            var ended = _watches.ToList();
            _watches.Clear();
            foreach (var watch in ended)
            {
                GiveUp(watch);
            }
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
        foreach (var watch in _watches.ToList())
        {
            var byHand = connected.FirstOrDefault(d => DeviceSerials.SameDevice(d.DeviceSerialNo, watch.SerialNumber));
            if (byHand is not null)
            {
                _watches.Remove(watch);
                watch.OnReconnected(byHand);
            }
            else if (now > watch.Deadline)
            {
                _watches.Remove(watch);
                AppLogger.Instance.Information(
                    $"The USB port {watch.PortName} did not bring the device back within {Window.TotalMinutes:0} min; the watch ended.");
                GiveUp(watch);
            }
        }

        if (_watches.Count == 0)
        {
            return;
        }

        var ports = _portNames();
        foreach (var watch in _watches.ToList())
        {
            if (!IsPresent(ports, watch.PortName))
            {
                watch.PortWasGone = true;
                continue;
            }

            if (watch.PortWasGone)
            {
                watch.PortBackAt ??= now;
                await TryReconnectAsync(watch);
            }
        }
    }

    private static bool IsPresent(IEnumerable<string> ports, string portName) =>
        ports.Any(p => string.Equals(p, portName, StringComparison.OrdinalIgnoreCase));

    private async Task TryReconnectAsync(PendingReplug watch)
    {
        // Identity before the connect: the connect clears the board's channel set and lists it, and
        // neither may happen to a board the user did not ask for.
        var identifying = Stopwatch.StartNew();
        var device = await _identify(watch.PortName);
        var identifyMs = identifying.ElapsedMilliseconds;
        if (!_watches.Contains(watch))
        {
            // A new drop of the board replaced this watch during the discovery pass. The new watch
            // has this watch's callbacks and decides alone (issue #903).
            return;
        }

        if (device is null)
        {
            // Nothing answered yet: the board can still be starting up. The next pass asks again.
            AppLogger.Instance.Information(
                $"The USB port {watch.PortName} came back, but no device answered discovery ({identifyMs} ms); trying again.");
            return;
        }

        if (!SameBoard(device.DeviceSerialNo, watch.SerialNumber))
        {
            AppLogger.Instance.Information(
                $"The USB port {watch.PortName} came back with a different device; it is not connected.");
            _watches.Remove(watch);
            GiveUp(watch);
            return;
        }

        var connecting = Stopwatch.StartNew();
        var result = await _connect(device);
        var connectMs = connecting.ElapsedMilliseconds;
        if (result.Status != DAQiFiConnectionStatus.Connected)
        {
            // Every failed connect is retried until the window ends. That includes a connect that
            // waited for the dropped device's transport to finish closing and gave up.
            AppLogger.Instance.Information(
                $"The USB port {watch.PortName} came back, but the connect ended {result.Status}; trying again.");
            return;
        }

        var stillWatched = _watches.Remove(watch);

        // The connect reads the serial number again from the device itself. Discovery said it was
        // this board, so a mismatch here is not expected; it is still not kept.
        if (!SameBoard(device.DeviceSerialNo, watch.SerialNumber))
        {
            AppLogger.Instance.Warning(
                $"The device connected on {watch.PortName} reported another serial number; disconnecting it.");
            _disconnect(device);
            if (stillWatched)
            {
                GiveUp(watch);
            }

            return;
        }

        if (!stillWatched)
        {
            // A new drop replaced this watch during the connect. The board is connected now, so the
            // new watch finds it on its next pass and calls every callback, this watch's included.
            return;
        }

        // The stages, so that a slow reconnect shows where its time went: the wait from the first
        // pass that saw the port back, the discovery pass that identified the board, the connect.
        var sincePortBack = watch.PortBackAt is { } back ? (_utcNow() - back).TotalMilliseconds : 0;
        AppLogger.Instance.Information(
            $"{DeviceLabels.For(device)} connected again on {watch.PortName} after its cable came back " +
            $"({sincePortBack:0} ms since the port was seen back; last discovery {identifyMs} ms, connect {connectMs} ms).");
        watch.OnReconnected(device);
    }

    private static void GiveUp(PendingReplug watch)
    {
        try
        {
            watch.OnGaveUp?.Invoke();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Could not update the notice after the USB reconnect watch ended.");
        }
    }

    /// <summary>
    /// The same board, whichever form each serial is in: Core reads a serial as a base-10 number,
    /// and <see cref="DeviceSerials.ToDisplay"/> gives the hex form the board prints.
    /// </summary>
    private static bool SameBoard(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left)
        && (DeviceSerials.SameDevice(left, right)
            || DeviceSerials.SameDevice(DeviceSerials.ToDisplay(left), DeviceSerials.ToDisplay(right)));

    /// <summary>
    /// The board on <paramref name="portName"/>, from one discovery pass of Core's serial finder:
    /// the pass the connect dialog runs, which opens each DAQiFi port briefly and reads the board's
    /// status. Null when no board on that port answered, or the pass failed.
    /// </summary>
    private static async Task<IStreamingDevice?> IdentifyBoardOnPortAsync(string portName)
    {
        try
        {
            using var finder = new SerialDeviceFinder();
            var found = await finder.DiscoverAsync(IdentifyTimeout);
            var info = found.FirstOrDefault(d =>
                string.Equals(d.PortName?.Trim(), portName, StringComparison.OrdinalIgnoreCase));
            if (info is null)
            {
                return null;
            }

            return new SerialStreamingDevice(portName, info.Name, info.SerialNumber, info.FirmwareVersion)
            {
                LocationKey = info.LocationKey,
                DeviceType = info.Type,
            };
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not identify the device that came back on {portName}.");
            return null;
        }
    }
}
