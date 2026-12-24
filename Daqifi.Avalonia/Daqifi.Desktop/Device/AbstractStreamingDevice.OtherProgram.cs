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
    /// The last question of <see cref="AskOtherProgramUseAsync"/> went out during a stream of this app,
    /// and its frames can hide the answer. See <see cref="LateAnswerHasPassed"/>.
    /// </summary>
    private volatile bool _askedDuringOwnStream;

    /// <summary>
    /// Whether the board streams or logs now for another program. Asks the board with
    /// <see cref="AskWhoStreams"/>, as a start does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="IsStreaming"/> and frames that come in are no proof that the stream is ours: another
    /// program can have taken it, the board does not tell us, and old frames can come out late. Only
    /// the board knows.
    /// </para>
    /// <para>
    /// The frames of a preview hide the answer: Core's text exchange reads them as a part of the line,
    /// and it does not end while they come in. The user is then asked. The preview is not stopped to
    /// get an answer, because that stop can end the stream of another program.
    /// </para>
    /// <para>
    /// A stream that an earlier program left on our link is stopped here. Nothing else would stop it
    /// before the restart, because <see cref="IsStreaming"/> is false.
    /// </para>
    /// </remarks>
    /// <returns><see cref="OtherProgramUse.Possible"/> when the board gave no clear answer.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal async Task<OtherProgramUse> AskOtherProgramUseAsync(CancellationToken cancellationToken = default)
    {
        if ((CoreDeviceForSd ?? CoreDeviceForStreaming) is not { IsConnected: true } coreDevice)
        {
            return OtherProgramUse.None;
        }

        if (!_missedAnswer) { _askedDuringOwnStream = IsStreaming; }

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

    /// <summary>
    /// After a question that the frames of our own stream hid: whether its answer has come through, so
    /// that the board can be asked again.
    /// </summary>
    /// <remarks>
    /// Without this, a REBOOT during a preview that the user answers with NO would block each later start
    /// until a new connect. The board answers in order, and the answer to this question is a text. When it
    /// is here, an earlier number cannot come any more. It only reads, and all firmware knows it.
    /// </remarks>
    private bool LateAnswerHasPassed(CoreStreamingDevice coreDevice)
    {
        if (!_askedDuringOwnStream || IsStreaming) { return false; }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_connectionEnd.Token);
        limit.CancelAfter(BoardQuestionLimit);
        var lines = Task.Run(() => ExecuteTextCommandAsync(
            coreDevice,
            _ =>
            {
                coreDevice.Send(ScpiMessageProducer.GetDeviceIdentity);
                return Task.CompletedTask;
            },
            BoardAnswerTimeout,
            completionTimeout: null,
            limit.Token)).GetAwaiter().GetResult();
        if (!lines.Any(line => line.Contains("DAQiFi,", StringComparison.OrdinalIgnoreCase))) { return false; }

        _missedAnswer = false;
        return true;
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
