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
    /// <summary>When the last frame of a live stream came, or that stream started, in milliseconds of the system.</summary>
    private long _ownStreamSeenAt;

    /// <summary>
    /// How long after a frame the stream of this app still counts as running now: two sample periods,
    /// and at least one second.
    /// </summary>
    internal static long OwnStreamLimitMilliseconds(int rateHz) => Math.Max(1000, 2000 / Math.Max(1, rateHz));

    /// <summary>The live stream of this app runs, and its frames come in now.</summary>
    private bool OwnStreamArrives =>
        IsStreaming && Mode == DeviceMode.StreamToApp
        && Environment.TickCount64 - Interlocked.Read(ref _ownStreamSeenAt) <= OwnStreamLimitMilliseconds(RunningStreamingFrequency);

    /// <summary>
    /// Whether the board streams or logs now for another program. Asks the board with
    /// <see cref="AskWhoStreams"/>, as a start does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While the stream of this app arrives, the board is not asked, and the user decides. Core's text
    /// exchange reads the frames as a part of the answer, so no answer comes through, and the samples of
    /// those 5 s are lost: a REBOOT that the user answered with NO left a gap in the recording.
    /// </para>
    /// <para>
    /// The frames are no proof that nobody else uses the board: another program can have taken the
    /// stream, the board does not tell us, and old frames can come out late. So the user is always asked.
    /// When the stream should run and no frame comes, the board is asked.
    /// </para>
    /// <para>
    /// A stream that an earlier program left on our link is stopped here. Nothing else would stop it
    /// before the restart, because <see cref="IsStreaming"/> is false.
    /// </para>
    /// </remarks>
    /// <returns>
    /// <see cref="OtherProgramUse.OwnStream"/> when the stream of this app runs, and
    /// <see cref="OtherProgramUse.Possible"/> when the board gave no clear answer. The user decides then.
    /// </returns>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal async Task<OtherProgramUse> AskOtherProgramUseAsync(CancellationToken cancellationToken = default)
    {
        if ((CoreDeviceForSd ?? CoreDeviceForStreaming) is not { IsConnected: true } coreDevice)
        {
            return OtherProgramUse.None;
        }

        if (OwnStreamArrives) { return OtherProgramUse.OwnStream; }

        BoardStream stream;
        try
        {
            stream = await Task.Run(() => AskWhoStreams(coreDevice), cancellationToken)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            AppLogger.Information($"Device {DeviceSerialNo} did not say if it streams: {ex.Message}");
            stream = BoardStream.NoClearAnswer;
        }

        switch (stream)
        {
            case BoardStream.ThisConnection when !IsStreaming:
                AppLogger.Warning($"DAQiFi device {DisplayIdentifier} still streamed to this connection; stopping that first.");
                await coreDevice.StopStreamingAsync(cancellationToken).ConfigureAwait(false);
                return OtherProgramUse.None;
            // Its frames only paused.
            case BoardStream.ThisConnection:
                return OtherProgramUse.OwnStream;
            // It streams, but it did not say where: here the user can decide.
            case BoardStream.AnotherProgram when !_missedAnswer:
                return OtherProgramUse.Known;
            case BoardStream.AnotherProgram or BoardStream.NoClearAnswer:
                // A device that has gone needs no question to the user: the callers see that it is gone.
                return coreDevice.IsConnected ? OtherProgramUse.Possible : OtherProgramUse.None;
            default:
                return OtherProgramUse.None;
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
