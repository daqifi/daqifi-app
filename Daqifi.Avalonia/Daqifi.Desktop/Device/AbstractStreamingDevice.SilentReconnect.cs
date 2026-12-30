using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Reconnects a quiet WiFi connection one time without telling the user if the board closes it
/// (issue #843).
/// </summary>
/// <remarks>
/// <para>
/// The board closes a TCP console that sends it nothing for 300 s (firmware #663,
/// <c>SYSTem:COMMunicate:LAN:IDLEtimeout</c>). Daqifi.Core 2.1.0 keeps the console open itself
/// (daqifi-core#1105): after 60 s with no send, and not while the device streams, it sends
/// <c>SYSTem:ERRor:COUNt?</c> under its operation lock
/// (<see cref="CoreStreamingDevice.ConsoleKeepAliveInterval"/>). Two keep-alives in a row with no
/// answer make Core report the session as <see cref="DeviceState.Lost"/>.
/// </para>
/// <para>
/// What stays here is the app's policy for such a loss. The reconnect is Core's:
/// <see cref="DaqifiDevice.ReconnectOptions"/> with one attempt. This part decides which states of
/// that attempt the user must not see.
/// </para>
/// </remarks>
// Downstream-only: no upstream counterpart.
public abstract partial class AbstractStreamingDevice
{
    // Protect only admission, never an I/O wait. Core can switch to text mode several
    // times during a listing, including after the stream start would otherwise return.
    private readonly Lock _sdAndStreamGate = new();
    private DeviceMode? _startingCapture;
    private int _sdOperationsInFlight;
    private int _silentReconnectPending;

    /// <summary>
    /// The channels that the user switched since the drop, and to what, while a silent reconnect runs;
    /// null when none runs. It ends after Core has restored the channels, later than
    /// <see cref="_silentReconnectPending"/>. Lock <see cref="_switchedInReconnectGate"/> for it.
    /// </summary>
    private Dictionary<string, bool>? _switchedInReconnect;
    private readonly Lock _switchedInReconnectGate = new();

    /// <summary>
    /// Whether the connection ended because another program uses the board, or can be using it. A
    /// connect or a restart ends the stream of that program, so the desktop and the phone then give
    /// other advice.
    /// </summary>
    public OtherProgramUse LostToOtherProgram { get; internal set; }

    /// <inheritdoc cref="IStreamingDevice.IsConnectionBusy"/>
    public bool IsConnectionBusy
    {
        get { lock (_sdAndStreamGate) { return _sdOperationsInFlight != 0 || _startingCapture != null; } }
    }

    /// <summary>No stream, no SD log and no SD file operation is running.</summary>
    private bool IsQuiet =>
        !IsStreaming && !IsLoggingToSdCard && Volatile.Read(ref _sdOperationsInFlight) == 0;

    /// <summary>
    /// Arms Core's one-attempt reconnect for a WiFi device that has just connected. Does nothing
    /// for a USB or serial device: the board's idle timeout applies only to its TCP console.
    /// </summary>
    private void ArmSilentReconnect(CoreStreamingDevice coreDevice)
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
            // Different APs can use the same address. Core checks identity before
            // reinitializing, even on this path that never re-enters Connect (#1097).
            RequireSameIdentity = true,
            ResumeStreaming = false
        };
    }

    /// <summary>
    /// Core switches the user's inputs on again after <see cref="DeviceState.Ready"/>, with no event of
    /// its own for it, and raises this event at the end. If the board restarted, its status came first
    /// and switched the inputs off, so the screen must read them again now.
    /// </summary>
    private void OnCoreReconnected(object? sender, EventArgs e) => UiThread.RunOrPost(() =>
    {
        // On the UI thread, so that no change by the user comes between.
        SendSwitchedInReconnect();
        RaiseIsActiveChangedNow([.. DataChannels]);
    });

    /// <summary>Forgets a silent reconnect that is still running. Safe to call when none is.</summary>
    private void ResetSilentReconnect()
    {
        Volatile.Write(ref _silentReconnectPending, 0);
        lock (_switchedInReconnectGate) { _switchedInReconnect = null; }
    }

    /// <summary>
    /// Keeps a change of channels for the end of a silent reconnect. Returns <c>false</c> when none runs.
    /// </summary>
    /// <remarks>
    /// Core ends its attempt with the channels from before the drop, so a change that it took in between
    /// was undone, and one from before the new connection was not sent at all. The recording had already
    /// followed the user, so it lost every sample of a channel that Core switched on again.
    /// </remarks>
    private bool KeepForAfterReconnect(IEnumerable<IChannel> channels, bool enabled)
    {
        lock (_switchedInReconnectGate)
        {
            if (_switchedInReconnect == null) { return false; }

            foreach (var channel in channels)
            {
                _switchedInReconnect[GetChannelKey(channel)] = enabled;
            }

            return true;
        }
    }

    internal const string StartRefusedInReconnect =
        "The connection to the device closed, and the app is connecting again. Wait a few seconds, then start again.";

    /// <summary>
    /// Refuses a stream while a silent reconnect runs. Core stops every stream when it sets the board up
    /// again, so the app showed a stream, or a recording, that had no samples.
    /// </summary>
    /// <exception cref="CaptureStartBlockedException">A silent reconnect runs.</exception>
    private void RefuseStartInReconnect(Exception? cause = null)
    {
        lock (_switchedInReconnectGate)
        {
            if (_switchedInReconnect != null) { throw new CaptureStartBlockedException(StartRefusedInReconnect, cause); }
        }
    }

    private void SendSwitchedInReconnect()
    {
        Dictionary<string, bool>? switched;
        lock (_switchedInReconnectGate)
        {
            switched = _switchedInReconnect;
            _switchedInReconnect = null;
        }

        if (switched is not { Count: > 0 }) { return; }

        foreach (var enabled in new[] { false, true })
        {
            SetChannelsEnabled(
                [.. DataChannels.Where(channel =>
                    switched.TryGetValue(GetChannelKey(channel), out var wanted) && wanted == enabled)],
                enabled);
        }
    }

    /// <summary>
    /// Marks an SD file operation as running until the result is disposed, so a drop during it is
    /// reported to the user and not reconnected silently.
    /// </summary>
    private SdOperationScope TrackSdOperation()
    {
        lock (_sdAndStreamGate)
        {
            EnsureSdOperationsQuiesced();
            Interlocked.Increment(ref _sdOperationsInFlight);
            return new SdOperationScope(this);
        }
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
    /// <para>
    /// Core reports <see cref="DeviceState.Connected"/> before it sends anything on the new
    /// connection. This is the last moment to end the attempt, because Core then stops any stream
    /// and sets the channels. See <see cref="WhyNotToTakeControl"/>.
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
                // Kept when the new session drops before Core has restored the channels.
                lock (_switchedInReconnectGate) { _switchedInReconnect ??= []; }
                AppLogger.Information(
                    $"DAQiFi device {DisplayIdentifier} closed its idle connection; reconnecting one time.");
                UiThread.RunOrPost(() =>
                {
                    foreach (var pin in DataChannels.OfType<DigitalChannel>())
                    {
                        pin.KeepPwmThroughReconnect();
                    }
                });
                return true;
            }

            ResetSilentReconnect();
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

        if (state == DeviceState.Connected
            && coreDevice != null
            && WhyNotToTakeControl(coreDevice) is { } reason)
        {
            // Not pending any more: the user disconnected during the question and needs no report.
            if (Interlocked.Exchange(ref _silentReconnectPending, 0) == 1)
            {
                coreDevice.ReconnectOptions.Enabled = false;
                // Core lets a handler disconnect here, and its attempt then sends nothing more.
                coreDevice.Disconnect();
                LostToOtherProgram = reason switch
                {
                    UsedByAnotherProgram => OtherProgramUse.Known,
                    RecordsToSdCard => OtherProgramUse.SdCard,
                    NoClearAnswer => OtherProgramUse.Possible,
                    _ => OtherProgramUse.None
                };
                ReportConnectionLost(reason);
            }

            return true;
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

            // On the UI thread, so that no change by the user comes between the read of a pin and its
            // command.
            UiThread.RunOrPost(() => _digitalOutputs.SendAgain([.. DataChannels.OfType<DigitalChannel>()]));

            RaiseIsConnectedChanged();
        }

        // Retrying, Connecting, Connected, Initializing, InitializationFailed: the attempt is
        // still running.
        return true;
    }

    private const string UsedByAnotherProgram = "another program uses the board";
    private const string RecordsToSdCard = "the board records to its SD card";
    private const string NoClearAnswer = "the device gave no clear answer";

    /// <summary>
    /// Asks the board, on a hidden reconnect, whether it streams for another program. Returns the
    /// reason to end the attempt, or null to let Core go on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The board has one stream, and it obeys a stop from any connection. While this app was away,
    /// another program can have started a recording over USB. No user asked for this reconnect, so
    /// it must not end that recording. The questions only read, and the board answers them while
    /// it streams.
    /// </para>
    /// <para>
    /// A stream that goes to WiFi is our own, left from before the drop
    /// (<see cref="DeviceStreamOwner.ThisConnection"/>). Core then stops it, as before.
    /// </para>
    /// <para>
    /// Only a clear answer lets Core go on. A connection that ends without need costs the user one
    /// connect by hand, but a stop at the wrong time costs another person the rest of a recording.
    /// </para>
    /// </remarks>
    private string? WhyNotToTakeControl(CoreStreamingDevice coreDevice)
    {
        // A new connection: a late answer to a question on the old one cannot arrive here.
        _missedPowerAnswer = false;
        try
        {
            // Core waits for this handler, so the questions run to their end here.
            return Task.Run(() => AskWhoStreamsAsync(coreDevice, CancellationToken.None)).GetAwaiter().GetResult() switch
            {
                DeviceStreamOwner.None or DeviceStreamOwner.ThisConnection => null,
                // Old firmware says that it streams, but not where to.
                DeviceStreamOwner.OtherClient or DeviceStreamOwner.NotSupported => UsedByAnotherProgram,
                DeviceStreamOwner.SdCard => RecordsToSdCard,
                _ => coreDevice.IsConnected ? NoClearAnswer : "connection lost"
            };
        }
        catch (Exception ex)
        {
            AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} could not be asked whether it streams.");
            // With the link down, Core ends the attempt and reports it.
            return coreDevice.IsConnected ? NoClearAnswer : null;
        }
    }
}

/// <summary>What a lost connection, or the question before a reboot, says about another program on the same board.</summary>
public enum OtherProgramUse
{
    /// <summary>The loss says nothing about another program.</summary>
    None,

    /// <summary>The board took a new connection and gave no clear answer, so another program can be using it.</summary>
    Possible,

    /// <summary>The board said that it streams, and not that the stream goes to this app.</summary>
    Known,

    /// <summary>The stream of this app runs, and the reboot would end it. That does not say that nobody else uses the board.</summary>
    OwnStream,

    /// <summary>The board said that it records to its SD card. It does not say who started that.</summary>
    SdCard
}
