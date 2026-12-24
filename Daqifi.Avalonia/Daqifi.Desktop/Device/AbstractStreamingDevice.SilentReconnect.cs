using System.Globalization;
using System.Runtime.CompilerServices;
using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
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

    /// <summary>How long one question to the board can take. See <see cref="WhyNotToTakeControl"/>.</summary>
    private static readonly TimeSpan BoardQuestionLimit = TimeSpan.FromSeconds(3);

    /// <summary>
    /// True when the connection ended because another program uses the board. The phone names that
    /// as the reason; the desktop gets it in <see cref="ConnectionLostEventArgs.Reason"/>.
    /// </summary>
    public bool LostToAnotherProgram { get; internal set; }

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

    /// <summary>Forgets a silent reconnect that is still running. Safe to call when none is.</summary>
    private void ResetSilentReconnect() => Volatile.Write(ref _silentReconnectPending, 0);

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
                LostToAnotherProgram = reason == UsedByAnotherProgram;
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

            RaiseIsConnectedChanged();
        }

        // Retrying, Connecting, Connected, Initializing, InitializationFailed: the attempt is
        // still running.
        return true;
    }

    private const string UsedByAnotherProgram = "another program uses the board";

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
    /// A stream that goes to WiFi is our own, left from before the drop: the board takes one WiFi
    /// client, and that is this app. Core then stops it, as before. At a high rate its frames
    /// arrive here without a pause, so the question runs into <see cref="BoardQuestionLimit"/>.
    /// </para>
    /// </remarks>
    private string? WhyNotToTakeControl(CoreStreamingDevice coreDevice)
    {
        try
        {
            // Core waits for this handler, so the questions run to their end here.
            return Task.Run(async () =>
            {
                // Firmware before v3.5.0 does not know SYSTem:STReam:DATA?. All versions know this one.
                var streams = await AskNumberAsync(coreDevice, new ScpiMessage("SYSTem:StreamData?"))
                    .ConfigureAwait(false);
                if (streams is null) { return "connection lost"; }
                if (streams == 0) { return null; }

                var goesTo = await AskNumberAsync(coreDevice, ScpiMessageProducer.GetStreamInterface)
                    .ConfigureAwait(false);
                return goesTo == (int)StreamInterface.Wifi ? null : UsedByAnotherProgram;
            }).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} could not be asked whether it streams.");
            // With the link down, Core ends the attempt and reports it.
            return coreDevice.IsConnected ? "connection lost" : null;
        }
    }

    /// <summary>The number that the board answers, or null when it gave none in two tries.</summary>
    /// <exception cref="OperationCanceledException">The answer did not end in time.</exception>
    private static async Task<int?> AskNumberAsync(CoreStreamingDevice coreDevice, IOutboundMessage<string> question)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var limit = new CancellationTokenSource(BoardQuestionLimit);
            var lines = await ExecuteTextCommandAsync(
                coreDevice,
                _ =>
                {
                    coreDevice.Send(question);
                    return Task.CompletedTask;
                },
                responseTimeout: null,
                completionTimeout: null,
                limit.Token).ConfigureAwait(false);

            // The last one: a late answer to an earlier question can only come before it.
            foreach (var line in lines.Reverse())
            {
                if (int.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                {
                    return number;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Core's text exchange. It is part of Core's public surface, but for subclasses only, and
    /// Core's factory makes the device here. Remove this when Core has a public question for the
    /// stream state.
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = nameof(ExecuteTextCommandAsync))]
    private static extern Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
        DaqifiDevice device,
        Func<CancellationToken, Task> setupActionAsync,
        TimeSpan? responseTimeout,
        TimeSpan? completionTimeout,
        CancellationToken cancellationToken);
}
