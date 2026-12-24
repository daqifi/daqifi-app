using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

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
    /// <summary>
    /// How long a frame can be on its way after another program took the stream. As in
    /// daqifi-core#1379.
    /// </summary>
    private static readonly TimeSpan LateFrameLimit = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether the board streams or logs now for another program. Only asks: it changes nothing on
    /// the board.
    /// </summary>
    /// <remarks>
    /// <see cref="IsStreaming"/> alone is no proof that the stream is ours, because another program
    /// can have taken it, and the board does not tell us. Frames that go on to come in are a proof,
    /// and so is a board that says that its stream goes to our link: it takes one program there.
    /// The board is not asked while frames come in, because they can hide its answer.
    /// </remarks>
    /// <returns><see cref="OtherProgramUse.Possible"/> when the board gave no clear answer.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal async Task<OtherProgramUse> AskOtherProgramUseAsync(CancellationToken cancellationToken = default)
    {
        if ((CoreDeviceForSd ?? CoreDeviceForStreaming) is not { IsConnected: true } coreDevice
            || (IsStreaming && await StreamFramesComeInAsync(cancellationToken).ConfigureAwait(false)))
        {
            return OtherProgramUse.None;
        }

        try
        {
            var streams = await AskNumberAsync(coreDevice, new ScpiMessage("SYSTem:StreamData?"))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (streams is null) { return NoClearAnswerOf(coreDevice); }
            if (streams == 0) { return OtherProgramUse.None; }

            var goesTo = await AskNumberAsync(coreDevice, ScpiMessageProducer.GetStreamInterface)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            var ourLink = ConnectionType == ConnectionType.Usb ? StreamInterface.Usb : StreamInterface.Wifi;
            return IsStreaming && goesTo == (int)ourLink ? OtherProgramUse.None : OtherProgramUse.Known;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            AppLogger.Information($"Device {DeviceSerialNo} did not say if it streams: {ex.Message}");
            return NoClearAnswerOf(coreDevice);
        }

        // A device that has gone needs no question to the user: the callers see that it is gone.
        static OtherProgramUse NoClearAnswerOf(CoreStreamingDevice device) =>
            device.IsConnected ? OtherProgramUse.Possible : OtherProgramUse.None;
    }

    /// <summary>True when a frame comes in that cannot be a late one from before another program took the stream.</summary>
    private async Task<bool> StreamFramesComeInAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(LateFrameLimit, cancellationToken).ConfigureAwait(false);

        // Three sample times, and not less than half a second, because WiFi sends frames in groups.
        var before = ReceivedStreamFrameCount;
        var waitMs = Math.Clamp(3000 / Math.Max(1, RunningStreamingFrequency), 500, 3000);
        for (var until = Environment.TickCount64 + waitMs; Environment.TickCount64 < until;)
        {
            if (ReceivedStreamFrameCount != before) { return true; }
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        return ReceivedStreamFrameCount != before;
    }

    /// <summary>What the user reads instead: <paramref name="outcome"/>, the reason, and what to do.</summary>
    internal string WhyInUse(string outcome) => IsLoggingToSdCard
        ? $"{outcome} It logs data to its SD card now. Stop that recording first, then try again."
        : $"{outcome} It streams or logs data now, probably for another program. Stop that first, then try again. " +
          "If no other program uses the device, disconnect it here and connect it again.";

    /// <summary>
    /// The question to the user when the board gave no clear answer. A board that hangs gives none,
    /// and it can need the restart, so the user decides.
    /// </summary>
    internal const string RebootWithoutAnswerQuestion =
        "The device did not say whether it streams or logs data. If another program records with it, " +
        "a reboot ends that recording. Reboot it anyway?";

    /// <summary><see cref="RebootWithoutAnswerQuestion"/> for a firmware update.</summary>
    internal const string UpdateWithoutAnswerQuestion =
        "The device did not say whether it streams or logs data. If another program records with it, " +
        "the update ends that recording. Update it anyway?";
}
