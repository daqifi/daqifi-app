namespace Daqifi.Desktop.Device;

/// <summary>
/// Asks the board, before REBOOT and before a firmware update, whether it streams or logs for
/// another program.
/// </summary>
/// <remarks>
/// Firmware 3.10.0 refuses a restart and the step into the bootloader during any stream or log. It
/// puts the refusal in its error queue, which no one read: the app showed a restart that did not
/// occur, and an update that failed for an unknown reason. Older firmware does not refuse, so the
/// recording of the other program was lost.
/// </remarks>
// Downstream-only: no upstream counterpart.
public abstract partial class AbstractStreamingDevice
{
    /// <summary>A little more than one sample time at the lowest rate, 1 Hz.</summary>
    private static readonly TimeSpan OneSampleTime = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// True when the board streams or logs now and this device object did not start that. False also
    /// when the board does not say: a board that does not answer can need the restart.
    /// </summary>
    /// <remarks>
    /// The board counts each sample time, and the count stands still after a stop. Core has no public
    /// question for the stream state yet.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal async Task<bool> StreamsForAnotherProgramAsync(CancellationToken cancellationToken = default)
    {
        if (IsStreaming || IsLoggingToSdCard || (CoreDeviceForSd ?? CoreDeviceForStreaming) is not { IsConnected: true } coreDevice)
        {
            return false;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(4.5));
            var before = (await coreDevice.GetStreamStatsAsync(limit.Token).ConfigureAwait(false)).TimerIsrCalls;
            if (before is null or 0) { return false; }

            await Task.Delay(OneSampleTime, limit.Token).ConfigureAwait(false);
            // Not "more": a new start sets the count to zero.
            return (await coreDevice.GetStreamStatsAsync(limit.Token).ConfigureAwait(false)).TimerIsrCalls is { } now
                   && now != before;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            AppLogger.Information($"Device {DeviceSerialNo} did not say if it streams: {ex.Message}");
            return false;
        }
    }

    /// <summary>What the user reads instead: <paramref name="outcome"/>, the reason, and what to do.</summary>
    internal static string InUseByAnotherProgram(string outcome) =>
        $"{outcome} It streams or logs data now, probably for another program. Stop that first, then try again. " +
        "If no other program uses the device, disconnect it here and connect it again.";
}
