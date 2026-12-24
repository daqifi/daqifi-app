using Daqifi.Core.Device;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Asks the user before a connect ends the stream or the recording of another program.
/// </summary>
/// <remarks>
/// The board has one stream, and it obeys a stop from any connection. Core stops any stream when it
/// initializes a connection. So the board is asked first, on the link that is open and with questions
/// that only read.
/// </remarks>
// Downstream-only: no upstream counterpart.
public abstract partial class AbstractStreamingDevice
{
    /// <summary>
    /// Asks the user if this connect can take the board over. Set it for a connect that the user
    /// started. Null for an automatic one: that never asks and never takes over. The connect calls it on
    /// its own thread, and waits. The token ends when the link goes down: close the question then.
    /// </summary>
    public Func<OtherProgramUse, CancellationToken, Task<bool>>? AskToTakeOver { get; set; }

    /// <summary>
    /// The user answered CANCEL to <see cref="AskToTakeOver"/> in the last connect. That is no failure,
    /// so <see cref="LastConnectError"/> is null.
    /// </summary>
    public bool WasTakeOverDeclined { get; private set; }

    /// <summary>
    /// Returns when the connect can go on: the board is free, its stream is our own, or the user takes it
    /// over. Sends nothing that changes the board.
    /// </summary>
    /// <remarks>
    /// The board is asked again after a TAKE OVER, because the question can be open for a long time. The
    /// user agreed to end a stream or a recording, not the other one, so a different use asks again.
    /// </remarks>
    /// <exception cref="TakeOverDeclinedException">The user answered CANCEL.</exception>
    /// <exception cref="BoardNotTakenException">
    /// No clear answer, the link went down, or another use and nobody to ask.
    /// </exception>
    private void TakeBoardWithConsent(CoreStreamingDevice coreDevice)
    {
        OtherProgramUse? agreed = null;
        while (true)
        {
            var use = WhoUsesTheBoard(coreDevice);

            // An ordinary connect that loses its link here fails in the initialization, with its own reason.
            if (use == OtherProgramUse.None || use == agreed || (agreed is null && !coreDevice.IsConnected)) { return; }
            if (!coreDevice.IsConnected) { throw BoardNotTakenException.LinkLost(); }
            if (use == OtherProgramUse.Possible) { throw BoardNotTakenException.NoAnswer(); }
            if (AskToTakeOver is not { } ask) { throw BoardNotTakenException.InUse(use); }

            if (!AskUser(ask, use, coreDevice)) { throw new TakeOverDeclinedException(); }
            agreed = use;
        }
    }

    /// <summary>
    /// Who loses a stream or a recording when this connect goes on. Core reads where the stream goes,
    /// also between the frames of a stream to this link. Such a stream is left over from an earlier
    /// program, or our own from before a short drop, so nobody loses it.
    /// </summary>
    private OtherProgramUse WhoUsesTheBoard(CoreStreamingDevice coreDevice)
    {
        DeviceStreamOwner owner;
        try
        {
            // Task.Run keeps Core's continuations off the caller's synchronization context, which waits here.
            owner = Task.Run(() => coreDevice.GetStreamOwnerAsync(_connectionEnd.Token)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} could not be asked whether it streams.");
            owner = DeviceStreamOwner.Unknown;
        }

        return owner switch
        {
            DeviceStreamOwner.OtherClient => OtherProgramUse.Known,
            DeviceStreamOwner.SdCard => OtherProgramUse.SdCard,
            // Firmware that is too old to say it connects as before: without that, nobody could update it.
            DeviceStreamOwner.None or DeviceStreamOwner.ThisConnection or DeviceStreamOwner.NotSupported => OtherProgramUse.None,
            _ => OtherProgramUse.Possible
        };
    }

    /// <summary>The answer of the user. Fails when the link goes down first.</summary>
    private static bool AskUser(
        Func<OtherProgramUse, CancellationToken, Task<bool>> ask, OtherProgramUse use, CoreStreamingDevice coreDevice)
    {
        var linkLost = new CancellationTokenSource(); // not disposed: a late event can still cancel it
        void OnState(object? sender, DeviceStateChangedEventArgs e)
        {
            if (!coreDevice.IsConnected) { linkLost.Cancel(); }
        }

        coreDevice.StateChanged += OnState;
        try
        {
            // The link can have gone down before the line above.
            if (!coreDevice.IsConnected) { throw BoardNotTakenException.LinkLost(); }

            var takeOver = ask(use, linkLost.Token).GetAwaiter().GetResult();
            return coreDevice.IsConnected ? takeOver : throw BoardNotTakenException.LinkLost();
        }
        catch (OperationCanceledException) when (!coreDevice.IsConnected)
        {
            throw BoardNotTakenException.LinkLost();
        }
        finally
        {
            coreDevice.StateChanged -= OnState;
        }
    }

    /// <summary>The user answered CANCEL.</summary>
    private sealed class TakeOverDeclinedException : Exception;
}

/// <summary>
/// The connect left the board to its present use, and nothing on it changed. The message is for the user.
/// </summary>
public sealed class BoardNotTakenException : Exception
{
    private BoardNotTakenException(string message, OtherProgramUse use) : base(message) => Use = use;

    /// <summary>What the board said about its use.</summary>
    public OtherProgramUse Use { get; }

    /// <summary>The board did not say if it streams or records.</summary>
    internal static BoardNotTakenException NoAnswer() =>
        new("The board did not answer. Try again.", OtherProgramUse.Possible);

    /// <summary>The link went down while the user had the question.</summary>
    internal static BoardNotTakenException LinkLost() =>
        new("The connection to the board was lost. Connect again.", OtherProgramUse.None);

    /// <summary>An automatic connect, which asks nobody.</summary>
    internal static BoardNotTakenException InUse(OtherProgramUse use) => new(
        use == OtherProgramUse.SdCard
            ? "This board is recording to its SD card."
            : "Another program gets data from this board now.",
        use);
}

/// <summary>The words of the question before a connect takes a board over, on the desktop and on the phone.</summary>
internal static class TakeOverQuestion
{
    internal const string Title = "This board is in use";

    internal static string TextFor(OtherProgramUse use) => use == OtherProgramUse.SdCard
        ? "This board is recording to its SD card. If you take over, that recording ends."
        : "Another program gets data from this board now. If you take over, its stream or recording ends.";

    /// <summary>
    /// Shows a question through <paramref name="post"/>, which queues an action on the UI thread. The
    /// connect waits for the answer on another thread.
    /// </summary>
    internal static Task<bool> AskOnUiThreadAsync(Action<Action> post, Func<Task<bool>> show)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        post(async () =>
        {
            try { answer.SetResult(await show()); }
            catch (Exception ex) { answer.SetException(ex); }
        });
        return answer.Task;
    }
}
