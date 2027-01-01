using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Desktop.Device.WiFiDevice;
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
    public Func<TakeOverQuestion, CancellationToken, Task<bool>>? AskToTakeOver { get; set; }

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
    /// <param name="coreDevice">The open link.</param>
    /// <param name="boardName">What the question calls the board (<see cref="TakeOverQuestion.NameOf"/>).</param>
    /// <exception cref="TakeOverDeclinedException">The user answered CANCEL.</exception>
    /// <exception cref="BoardNotTakenException">
    /// No clear answer, the link went down, or another use and nobody to ask.
    /// </exception>
    private void TakeBoardWithConsent(CoreStreamingDevice coreDevice, string boardName)
    {
        OtherProgramUse? agreed = null;
        while (true)
        {
            OtherProgramUse use;
            try
            {
                use = WhoUsesTheBoard(coreDevice);
            }
            catch (TransportNotConnectedException) when (agreed is not null)
            {
                throw BoardNotTakenException.LinkLost();
            }

            // An ordinary connect that loses its link here fails in the initialization, with its own reason.
            if (use == OtherProgramUse.None || use == agreed || (agreed is null && !coreDevice.IsConnected)) { return; }
            if (!coreDevice.IsConnected) { throw BoardNotTakenException.LinkLost(); }
            if (use == OtherProgramUse.Possible) { throw BoardNotTakenException.NoAnswer(ConnectionType); }
            if (AskToTakeOver is not { } ask) { throw BoardNotTakenException.InUse(use); }

            if (!AskUser(ask, new TakeOverQuestion(use, boardName) { Device = this, SerialNumber = coreDevice.Metadata.SerialNumber }, coreDevice)) { throw new TakeOverDeclinedException(); }
            agreed = use;
        }
    }

    /// <summary>
    /// Who loses a stream or a recording when this connect goes on. Core reads where the stream goes,
    /// also between the frames of a stream to this link. Such a stream is left over from an earlier
    /// program, or our own from before a short drop, so nobody loses it.
    /// </summary>
    /// <remarks>
    /// Lets <see cref="TransportNotConnectedException"/> through. The transport knows that the link is down a moment before
    /// <c>coreDevice.IsConnected</c> does, and "the board did not answer" would hide the reason: a board whose one
    /// connection is taken accepts the next one and closes it at once.
    /// </remarks>
    private OtherProgramUse WhoUsesTheBoard(CoreStreamingDevice coreDevice)
    {
        DeviceStreamOwner owner;
        try
        {
            // Task.Run keeps Core's continuations off the caller's synchronization context, which waits here.
            owner = Task.Run(() => coreDevice.GetStreamOwnerAsync(_connectionEnd.Token)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not TransportNotConnectedException)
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
        Func<TakeOverQuestion, CancellationToken, Task<bool>> ask, TakeOverQuestion question, CoreStreamingDevice coreDevice)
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

            var takeOver = ask(question, linkLost.Token).GetAwaiter().GetResult();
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
    /// <remarks>
    /// Over WiFi, a board can be off the network for about 19 s after a program that streamed over USB was killed
    /// (firmware 3.10.0, 5 of 30 connects). While nobody reads that stream, a later connect can bring the silence
    /// back, so the wait alone often fails. A connect over USB stops the stream. It would also stop the stream of
    /// a program that still runs, as a restart would, so the text names both only for a board that nobody uses.
    /// </remarks>
    internal static BoardNotTakenException NoAnswer(ConnectionType connection) =>
        new(connection == ConnectionType.Wifi
            ? "The board did not answer. Wait 30 s and connect again. If nobody uses it or records with it, " +
              "connect over USB or switch it off and on."
            : "The board did not answer. Try again.", OtherProgramUse.Possible);

    /// <summary>The link went down while the user had the question.</summary>
    internal static BoardNotTakenException LinkLost() =>
        new("The connection to the board was lost. Connect again.", OtherProgramUse.None);

    /// <summary>The program that uses the board is this app, over another link. A take-over would end the user's own run.</summary>
    /// <param name="label">What the app calls the board that it is connected to.</param>
    /// <param name="use">What the board does for this app.</param>
    internal static BoardNotTakenException OwnBoard(string label, OtherProgramUse use) => new(
        $"This is {label}. The app is connected to it already and " +
        (use == OtherProgramUse.SdCard ? "records to its SD card" : "gets data from it") +
        " now. To change the connection, press STOP first and then connect again.", use);

    /// <summary>An automatic connect, which asks nobody.</summary>
    internal static BoardNotTakenException InUse(OtherProgramUse use) => new(
        use == OtherProgramUse.SdCard
            ? "This board is recording to its SD card."
            : "Another program gets data from this board now.",
        use);
}

/// <summary>The question before a connect takes a board over, on the desktop and on the phone.</summary>
/// <param name="Use">What the board does now.</param>
/// <param name="Board">The board that this connect is for (<see cref="NameOf"/>).</param>
public sealed record TakeOverQuestion(OtherProgramUse Use, string Board)
{
    /// <summary>The title.</summary>
    public const string Title = "This board is in use";

    /// <summary>The board on a line of its own, then what the user ends.</summary>
    public string Text => Board + "\n" + (Use == OtherProgramUse.SdCard
        ? "This board is recording to its SD card. If you take over, that recording ends."
        : "Another program gets data from this board now. If you take over, its stream or recording ends.");

    /// <summary>The device that connects.</summary>
    internal AbstractStreamingDevice? Device { get; init; }

    /// <summary>What the board itself said before the question. Empty with firmware before 3.5.0.</summary>
    internal string? SerialNumber { get; init; }

    /// <summary>
    /// <see cref="Text"/>, and a line for a board that this app gets data from now and that can be the same one over
    /// another link. To the new connection, the app itself is the other program then. The serial number tells the
    /// two apart, but old firmware does not say it before the question. So only a board that is certainly another
    /// one gets no line.
    /// </summary>
    /// <param name="connected">The devices that the app is connected to.</param>
    /// <exception cref="BoardNotTakenException">It is certainly the same board, so there is nothing to ask.</exception>
    public string TextBeside(IEnumerable<IStreamingDevice> connected)
    {
        var inUse = connected.OfType<AbstractStreamingDevice>()
            .Where(d => Use == OtherProgramUse.SdCard ? d.IsLoggingToSdCard : d.IsStreaming)
            .ToList();
        if (inUse.Find(d => IsThisBoard(d) == true) is { } same) { throw BoardNotTakenException.OwnBoard(DeviceLabels.For(same), Use); }

        var own = inUse
            .Where(d => (IsThisBoard(d) ?? (Device is null ? null : WifiIdentity.SameBoard(d, Device))) != false)
            .Select(d => DeviceLabels.For(d))
            .ToList();
        return own.Count == 0 ? Text : $"{Text}\nThis app uses {string.Join(" and ", own)} now. If this is the same board, you end your own stream or recording.";
    }

    /// <summary>By what the board itself said. Discovery can be out of date. Null when one of the two is not known.</summary>
    private bool? IsThisBoard(AbstractStreamingDevice device) =>
        WifiIdentity.Serial(SerialNumber) is { } serial && WifiIdentity.Serial(device.DeviceSerialNo) is { } other
            ? serial == other : null;

    /// <summary>
    /// The name and the link of a board: "Kiln rig (192.168.1.5)", "Nyquist 1 (USB)". Never its serial
    /// number, also when the owner made that the name.
    /// </summary>
    /// <remarks>
    /// The name comes from discovery. If another board has that WiFi address now, the question has the wrong
    /// name. A yes does not harm that board: Core compares the serial number before it sends a stop.
    /// </remarks>
    internal static string NameOf(AbstractStreamingDevice device)
    {
        // A name that no board accepts came from something else on the network. It could have more lines.
        var name = string.IsNullOrWhiteSpace(device.FriendlyName)
            || FriendlyNameRule.Describe(device.FriendlyName) is not null
            || HasSerial(device.FriendlyName, device.DeviceSerialNo)
                ? device.DeviceType.GetProductName() ?? "DAQiFi device"
                : device.FriendlyName.Trim();
        return $"{name} ({(device.ConnectionType == ConnectionType.Usb ? "USB" : device.IpAddress)})";
    }

    /// <summary>The serial can be there as Core writes it (decimal) or as the app shows it (hex).</summary>
    private static bool HasSerial(string name, string? serial) =>
        new[] { serial ?? "", DeviceSerials.ToDisplay(serial).TrimStart('0') }
            .Any(form => form.Trim('0').Length > 0 && name.Contains(form, StringComparison.OrdinalIgnoreCase));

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
