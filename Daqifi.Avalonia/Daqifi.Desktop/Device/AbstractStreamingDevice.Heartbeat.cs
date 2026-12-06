using Daqifi.Core.Device;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Keeps an idle WiFi connection open, and reconnects it one time without telling the user if the
/// board closes it anyway (issue #843).
/// </summary>
/// <remarks>
/// <para>
/// The board closes a TCP console that sends it nothing for 300 s (firmware #663,
/// <c>SYSTem:COMMunicate:LAN:IDLEtimeout</c>). The timer frees the board's single TCP slot from a
/// client that is gone, so the app must not turn it off. Core's <c>TcpStreamTransport</c> turns on
/// OS TCP keep-alive, but a keep-alive probe carries no console data and does not reset the
/// board's timer. Before this, a WiFi connection that was not streaming dropped after 5 minutes.
/// </para>
/// <para>
/// So while a WiFi device is connected and quiet, the wrapper asks it
/// <c>SYSTem:ERRor:COUNt?</c> every <see cref="HeartbeatInterval"/>. That query reads the error
/// queue depth and does not pop an entry, so it changes nothing on the board. It is not sent while
/// the device streams or logs to its SD card, or while an SD file operation runs: those already
/// put traffic on the link, and a text exchange pauses the stream decoding.
/// </para>
/// <para>
/// Daqifi.Core 2.0.0 has no keep-alive hook of its own for a TCP console, so the timer is here.
/// The reconnect is Core's: <see cref="DaqifiDevice.ReconnectOptions"/> with one attempt.
/// </para>
/// </remarks>
// Downstream-only: no upstream counterpart.
public abstract partial class AbstractStreamingDevice
{
    /// <summary>
    /// Time between two heartbeats. Well under the board's 300 s idle timeout, so one lost
    /// heartbeat does not lose the connection.
    /// </summary>
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);

    /// <summary>Time a heartbeat waits for its answer before it gives up.</summary>
    internal static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The clock that drives the heartbeat. Tests replace it with a fake clock.</summary>
    internal TimeProvider HeartbeatClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Longest time a stream start waits for a heartbeat that is already on the wire to end, after
    /// it has cancelled that heartbeat. Short, because the phone and the desktop call the start on
    /// the UI thread, and Android reports "App isn't responding" after 5 s. Core ends a cancelled
    /// text exchange at once, so the wait is normally a few milliseconds. Tests change it.
    /// </summary>
    internal TimeSpan StreamStartHeartbeatWait { get; set; } = TimeSpan.FromMilliseconds(250);

    private readonly Lock _heartbeatGate = new();

    /// <summary>Cancels the heartbeat that is on the wire, or null when none is.</summary>
    private CancellationTokenSource? _heartbeatCancel;

    /// <summary>
    /// Held by a heartbeat for its whole text exchange, and by a stream start for the whole start.
    /// A heartbeat that finds it taken does not send; a start that finds it taken waits.
    /// </summary>
    private readonly SemaphoreSlim _quietGate = new(1, 1);

    private ITimer? _heartbeatTimer;
    private int _heartbeatInFlight;
    private int _sdOperationsInFlight;
    private int _silentReconnectPending;

    /// <summary>
    /// True when a heartbeat is due: a WiFi device that is connected and sends nothing else.
    /// </summary>
    internal bool ShouldSendHeartbeat =>
        ConnectionType == ConnectionType.Wifi && IsConnected && IsQuiet;

    /// <summary>
    /// Runs after a tick decided to send and before the heartbeat takes <see cref="_quietGate"/>.
    /// A test seam only: it lets a test put a stream start in exactly that window.
    /// </summary>
    internal Action? BeforeHeartbeatAdmission { get; set; }

    /// <summary>True while a heartbeat waits for its answer. Tests wait on it.</summary>
    internal bool IsHeartbeatInFlight => Volatile.Read(ref _heartbeatInFlight) == 1;

    /// <summary>No stream, no SD log and no SD file operation is running.</summary>
    private bool IsQuiet =>
        !IsStreaming && !IsLoggingToSdCard && Volatile.Read(ref _sdOperationsInFlight) == 0;

    /// <summary>
    /// Starts the heartbeat and arms Core's one-attempt reconnect for a WiFi device that has just
    /// connected. Does nothing for a USB or serial device: the board's idle timeout applies only to
    /// its TCP console.
    /// </summary>
    private void StartHeartbeat(CoreStreamingDevice coreDevice)
    {
        if (ConnectionType != ConnectionType.Wifi)
        {
            return;
        }

        // ResumeStreaming is off because the reconnect is only let through for a device that was
        // not streaming (see IsPartOfSilentReconnect).
        coreDevice.ReconnectOptions = new ReconnectOptions
        {
            Enabled = true,
            MaximumAttempts = 1,
            ResumeStreaming = false
        };

        lock (_heartbeatGate)
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = HeartbeatClock.CreateTimer(
                static state => ((AbstractStreamingDevice)state!).OnHeartbeatTick(),
                this,
                HeartbeatInterval,
                HeartbeatInterval);
        }
    }

    /// <summary>Stops the heartbeat. Safe to call when it is not running.</summary>
    private void StopHeartbeat()
    {
        lock (_heartbeatGate)
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
        }

        Volatile.Write(ref _silentReconnectPending, 0);
    }

    private void OnHeartbeatTick()
    {
        var coreDevice = CoreDevice;
        if (coreDevice == null || !ShouldSendHeartbeat)
        {
            return;
        }

        // One heartbeat at a time. A board that takes longer than the interval to answer gets no
        // second query on top of the first.
        if (Interlocked.Exchange(ref _heartbeatInFlight, 1) == 1)
        {
            return;
        }

        _ = SendHeartbeatAsync(coreDevice);
    }

    /// <summary>
    /// Sends one heartbeat, unless a stream start holds <see cref="_quietGate"/> or has finished
    /// since the tick checked <see cref="ShouldSendHeartbeat"/>.
    /// </summary>
    /// <remarks>
    /// A text exchange switches Core's receive path to line framing. If it ran while a stream had
    /// started, the first frames of the recording would be read as text and lost. So the
    /// heartbeat takes the gate before it sends and checks again under it, and the stream start
    /// (<see cref="HoldHeartbeatForStreamStart"/>) takes the same gate: a start that comes first
    /// makes the heartbeat skip, and a heartbeat that comes first is cancelled and ends before the
    /// start sends.
    /// </remarks>
    private async Task SendHeartbeatAsync(CoreStreamingDevice coreDevice)
    {
        var admitted = false;
        // Published before the gate is taken, so a start that finds the gate taken always finds
        // the heartbeat's cancel too.
        using var cancel = new CancellationTokenSource(HeartbeatTimeout, HeartbeatClock);
        Volatile.Write(ref _heartbeatCancel, cancel);
        try
        {
            BeforeHeartbeatAdmission?.Invoke();
            admitted = _quietGate.Wait(0);
            if (!admitted || !ShouldSendHeartbeat || cancel.IsCancellationRequested)
            {
                return;
            }

            // Off the timer thread: the query's synchronous part can wait for Core's text-exchange
            // lock.
            await Task.Run(() => SendHeartbeatQueryAsync(coreDevice, cancel.Token));
        }
        catch (Exception ex)
        {
            // Not an app defect. The link is going, the board is busy, or a stream start cancelled
            // it; a link that is really gone arrives separately as a lost connection.
            AppLogger.Warning(ex, $"Heartbeat to device {DisplayIdentifier} got no answer.");
        }
        finally
        {
            Interlocked.CompareExchange(ref _heartbeatCancel, null, cancel);
            if (admitted)
            {
                _quietGate.Release();
            }

            Volatile.Write(ref _heartbeatInFlight, 0);
        }
    }

    /// <summary>
    /// The heartbeat query itself: <c>SYSTem:ERRor:COUNt?</c>, which pops nothing.
    /// </summary>
    /// <remarks>
    /// Virtual only so that a test can supply a query that does not end when it is cancelled, the
    /// case that <see cref="HoldHeartbeatForStreamStart"/> must refuse.
    /// </remarks>
    protected virtual Task SendHeartbeatQueryAsync(CoreStreamingDevice coreDevice, CancellationToken cancellationToken) =>
        coreDevice.GetSystemErrorCountAsync(cancellationToken);

    /// <summary>
    /// Keeps the heartbeat off the link until the result is disposed. A stream start holds it from
    /// before it sends anything until <see cref="IsStreaming"/> is set.
    /// </summary>
    /// <remarks>
    /// A heartbeat already on the wire is cancelled, and the start waits at most
    /// <see cref="StreamStartHeartbeatWait"/> for its text exchange to end. If it has not ended,
    /// the exchange still owns the reader, so the start sends nothing and throws
    /// <see cref="DeviceBusyException"/>, which the user can retry. It never starts a stream that a
    /// text exchange could read as text.
    /// </remarks>
    /// <exception cref="DeviceBusyException">The heartbeat did not end in time.</exception>
    private IDisposable HoldHeartbeatForStreamStart()
    {
        if (!_quietGate.Wait(0))
        {
            try
            {
                Volatile.Read(ref _heartbeatCancel)?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The heartbeat ended between the read and the cancel.
            }

            if (!_quietGate.Wait(StreamStartHeartbeatWait))
            {
                AppLogger.Warning(
                    $"A heartbeat to device {DisplayIdentifier} did not end within " +
                    $"{StreamStartHeartbeatWait.TotalSeconds:0.#} s of its cancel; the stream was not started.");
                throw new DeviceBusyException(StreamStartHeartbeatWait);
            }
        }

        return new QuietGateHold(_quietGate);
    }

    private sealed class QuietGateHold(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    /// <summary>
    /// Marks an SD file operation as running until the result is disposed, so no heartbeat is
    /// sent during it.
    /// </summary>
    private SdOperationScope TrackSdOperation()
    {
        Interlocked.Increment(ref _sdOperationsInFlight);
        return new SdOperationScope(this);
    }

    private sealed class SdOperationScope(AbstractStreamingDevice device) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref device._sdOperationsInFlight);
            }
        }
    }

    /// <summary>
    /// Decides whether a Core state change belongs to a silent reconnect, which the user must not
    /// see. Returns <c>true</c> when <see cref="OnCoreStatusChanged"/> must ignore the change.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A WiFi device that drops while it is quiet gets one reconnect attempt from Core before the
    /// app reports the loss. Until the attempt ends, the wrapper raises no
    /// <see cref="IsConnected"/> change and no <see cref="ConnectionLost"/>, so the desktop and
    /// the phone keep the device on screen. When Core reports <see cref="DeviceState.Ready"/> the
    /// session is back. When it reports <see cref="DeviceState.Failed"/> (the attempt failed) or
    /// <see cref="DeviceState.Lost"/> again (the attempt was cancelled, or the new session
    /// dropped), the loss goes to the usual path and the user sees it.
    /// </para>
    /// <para>
    /// A device that drops while it streams, logs to its SD card or runs an SD file operation gets
    /// no silent reconnect: the user must know that the stream or the transfer stopped. Core starts
    /// its reconnect loop only after the <see cref="DeviceState.Lost"/> handlers return, so turning
    /// <see cref="ReconnectOptions.Enabled"/> off here stops Core from reconnecting a device that
    /// the app is about to tear down.
    /// </para>
    /// </remarks>
    private bool IsPartOfSilentReconnect(CoreStreamingDevice? coreDevice, DeviceState state)
    {
        var pending = Volatile.Read(ref _silentReconnectPending) == 1;

        if (state is DeviceState.Lost or DeviceState.Failed)
        {
            if (!pending
                && state == DeviceState.Lost
                && ConnectionType == ConnectionType.Wifi
                && IsQuiet
                && coreDevice is { ReconnectOptions.Enabled: true })
            {
                Volatile.Write(ref _silentReconnectPending, 1);
                AppLogger.Information(
                    $"DAQiFi device {DisplayIdentifier} closed its idle connection; reconnecting one time.");
                return true;
            }

            Volatile.Write(ref _silentReconnectPending, 0);
            if (coreDevice != null)
            {
                coreDevice.ReconnectOptions.Enabled = false;
            }

            return false;
        }

        if (!pending)
        {
            return false;
        }

        if (state == DeviceState.Ready)
        {
            Volatile.Write(ref _silentReconnectPending, 0);
            AppLogger.Information($"DAQiFi device {DisplayIdentifier} reconnected.");
            // The new session read the capability document again, as the connect template does.
            if (coreDevice != null)
            {
                HydrateDeviceMetadata(coreDevice.Metadata);
            }

            RaiseIsConnectedChanged();
        }

        // Retrying, Connecting, Connected, Initializing, InitializationFailed: the attempt is
        // still running.
        return true;
    }
}
