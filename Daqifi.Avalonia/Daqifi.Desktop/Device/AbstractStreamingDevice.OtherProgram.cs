using Daqifi.Core.Device;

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
    /// <summary>When the last frame of a live stream came, in milliseconds of the system.</summary>
    private long _ownFrameSeenAt;

    /// <summary>
    /// How long after a frame the stream of this app still counts as running now: two sample periods,
    /// and at least one second.
    /// </summary>
    internal static long OwnStreamLimitMilliseconds(int rateHz) => Math.Max(1000, 2000 / Math.Max(1, rateHz));

    /// <summary>Whether the board can be in use by another program, before a reboot or an update.</summary>
    /// <remarks>
    /// During a preview or a recording of this app the board is not asked, and the user decides first.
    /// Core's text exchange reads the frames as a part of the answer, so their samples are lost, and no
    /// answer comes through. That is so for frames that only paused too: they can come again during the
    /// question. After a yes, <see cref="IsTakenByAnotherProgramAsync"/> does the rest.
    /// </remarks>
    /// <returns>
    /// <see cref="OtherProgramUse.OwnStream"/> during a preview or a recording of this app, and
    /// <see cref="OtherProgramUse.Possible"/> when the board gave no clear answer. The user decides then.
    /// </returns>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal Task<OtherProgramUse> AskOtherProgramUseAsync(CancellationToken cancellationToken = default) =>
        IsStreaming && Mode == DeviceMode.StreamToApp
            ? Task.FromResult(OtherProgramUse.OwnStream)
            : AskTheBoardAsync(cancellationToken);

    /// <summary>
    /// After the user gave up the stream of this app (<see cref="OtherProgramUse.OwnStream"/>): whether
    /// the board says that another program has it now.
    /// </summary>
    /// <remarks>
    /// The board does not tell this app that another program took its stream: the frames only stop. So
    /// the board is asked when no frame comes. With no clear answer this is false, because the question
    /// to the user names the other programs already.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal async Task<bool> IsTakenByAnotherProgramAsync(CancellationToken cancellationToken = default)
    {
        var framesArrive = IsStreaming && Environment.TickCount64 - Interlocked.Read(ref _ownFrameSeenAt)
            <= OwnStreamLimitMilliseconds(RunningStreamingFrequency);
        return !framesArrive && await AskTheBoardAsync(cancellationToken).ConfigureAwait(false) == OtherProgramUse.Known;
    }

    /// <summary>Asks the board with <see cref="AskWhoStreamsAsync"/>, as a start does.</summary>
    /// <remarks>
    /// A stream that an earlier program left on our link is stopped here. Nothing else would stop it
    /// before the restart, because <see cref="IsStreaming"/> is false.
    /// </remarks>
    private async Task<OtherProgramUse> AskTheBoardAsync(CancellationToken cancellationToken)
    {
        if ((CoreDeviceForSd ?? CoreDeviceForStreaming) is not { IsConnected: true } coreDevice)
        {
            return OtherProgramUse.None;
        }

        DeviceStreamOwner owner;
        try
        {
            owner = await Task.Run(() => AskWhoStreamsAsync(coreDevice, cancellationToken), cancellationToken)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            AppLogger.Information($"Device {DeviceSerialNo} did not say if it streams: {ex.Message}");
            owner = DeviceStreamOwner.Unknown;
        }

        switch (owner)
        {
            case DeviceStreamOwner.None:
                return OtherProgramUse.None;
            case DeviceStreamOwner.ThisConnection when !IsStreaming:
                AppLogger.Warning($"DAQiFi device {DisplayIdentifier} still streamed to this connection; stopping that first.");
                await coreDevice.StopStreamingAsync(cancellationToken).ConfigureAwait(false);
                return OtherProgramUse.None;
            // Our own stream, whose frames paused, or a run that started during the question.
            case DeviceStreamOwner.ThisConnection:
                return OtherProgramUse.OwnStream;
            case DeviceStreamOwner.OtherClient or DeviceStreamOwner.SdCard:
                return OtherProgramUse.Known;
            // It did not say whether it streams, or where to: here the user can decide.
            default:
                // A device that has gone needs no question to the user: the callers see that it is gone.
                return coreDevice.IsConnected ? OtherProgramUse.Possible : OtherProgramUse.None;
        }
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

    /// <summary>The question to the user before a reboot that ends the stream or the recording of this app.</summary>
    internal static string RebootEndsOwnStreamQuestion(bool recording) => recording
        ? "The app records from this device now. A reboot ends that recording. If another program records with "
          + "the device, its recording ends too. Reboot it anyway?"
        : "This device streams to the app now. A reboot ends that stream. If another program records with the "
          + "device, that recording ends too. Reboot it anyway?";

    /// <summary>
    /// <see cref="RebootEndsOwnStreamQuestion"/> for a firmware update. UPDATE is locked during a run, so
    /// this is only for a run that starts at the last moment.
    /// </summary>
    internal const string UpdateEndsOwnStreamQuestion =
        "This device streams to the app now. The update ends that stream. If another program records with the "
        + "device, that recording ends too. Update it anyway?";
}
