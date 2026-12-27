using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>Whose stream the board runs, as the board answers it.</summary>
internal enum BoardStream
{
    /// <summary>The board does not stream or log.</summary>
    None,

    /// <summary>
    /// The stream goes to the link of this connection. Only one program can hold that link, so it is
    /// a stream that this app or an earlier one left running.
    /// </summary>
    ThisConnection,

    /// <summary>The stream goes to the other link, or the board did not say where.</summary>
    AnotherProgram,

    /// <summary>The board records to its SD card. It does not say who started that.</summary>
    SdCard,

    /// <summary>The board did not say whether it streams.</summary>
    NoClearAnswer
}

/// <summary>What the board said about its power, before a start switched it on.</summary>
internal enum PowerBeforeStart
{
    /// <summary>The board was on, and the start did not wait.</summary>
    On,

    /// <summary>The board was in standby, and the start waited until it was on.</summary>
    Standby,

    /// <summary>The board gave no clear answer.</summary>
    Unknown
}

/// <summary>
/// Asks the board whose stream it runs, before the app takes the board over.
/// </summary>
/// <remarks>
/// The board has one stream and one set of channels, and it obeys a start and a stop from any
/// connection. A start while another program streams takes the stream away from that program, and
/// the board keeps the channels of that program: its AI5 is then recorded here as AI0. Core
/// asks only in StartStreamingAsync (daqifi-core#1377), and the app starts with StartStreaming, which
/// cannot ask. When the app starts with StartStreamingAsync, the question of a start can go from here.
/// </remarks>
// Downstream-only: no upstream counterpart.
public abstract partial class AbstractStreamingDevice
{
    /// <summary>How long the first line of an answer can take.</summary>
    private static readonly TimeSpan BoardAnswerTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long one question can take. The frames of a fast stream arrive without a pause and would
    /// hold it open.
    /// </summary>
    private static readonly TimeSpan BoardQuestionLimit = TimeSpan.FromSeconds(5);

    /// <summary>Why a start was refused: <see cref="BoardStream.AnotherProgram"/>.</summary>
    internal const string StartRefusedForAnotherProgram =
        "The device already streams or logs data, probably for another program, so the app did not start it. "
        + "Let that end, or stop it in that program, then start again. If no other program uses the device, "
        + "disconnect it here and connect it again.";

    /// <summary>Why a start was refused: <see cref="BoardStream.NoClearAnswer"/>.</summary>
    internal const string StartRefusedWithoutAnswer =
        "The device did not say whether another program uses it, so the app did not start it. If no other "
        + "program uses the device, disconnect it here and connect it again.";

    /// <summary>
    /// A question on this connection got no clear answer. The board answers in order, so a slow
    /// answer would be read as the answer to a later question. No question is asked again on this
    /// connection.
    /// </summary>
    private volatile bool _missedAnswer;

    /// <summary>
    /// Ends with the connection. Core's disconnect waits for a running question, so without this a
    /// disconnect would wait until the question ends by itself.
    /// </summary>
    private volatile CancellationTokenSource _connectionEnd = new();

    /// <summary>
    /// Makes sure that a live start takes the board from nobody, and that the board has the settings
    /// of this app. Sends nothing that changes the board before the board said that it is free.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With no clear answer the start is refused too. That costs the user one connect by hand. A
    /// start at the wrong time costs another person the rest of a recording and stores wrong values
    /// here, and nobody sees either of them.
    /// </para>
    /// <para>
    /// The refusal comes before <see cref="IsStreaming"/> is set, so the stop at the end of the run
    /// and the disconnect send no stop to the board.
    /// </para>
    /// <para>This blocks the calling thread, as the rest of a start does.</para>
    /// </remarks>
    /// <exception cref="CaptureStartBlockedException">Another program uses the board, or can be using it.</exception>
    /// <exception cref="DeviceBusyException">Another operation of this app held the device too long.</exception>
    private void TakeFreeBoard()
    {
        // The start itself refuses a device that is not connected.
        if (CoreDevice is not { IsConnected: true, IsStreaming: false } coreDevice)
        {
            return;
        }

        MakeSureBoardIsFree(coreDevice);

        // Before the settings: the board can refuse them in standby. Another program can start during
        // the wait, so the answer from before it does not count.
        if (WakeBoard(coreDevice) != PowerBeforeStart.On) { MakeSureBoardIsFree(coreDevice); }

        SetUpLiveStream(coreDevice);
    }

    /// <summary>
    /// Refuses the start unless the board says that no other program uses it. Stops a stream that was
    /// left on this connection.
    /// </summary>
    /// <inheritdoc cref="TakeFreeBoard" path="/exception"/>
    private void MakeSureBoardIsFree(CoreStreamingDevice coreDevice)
    {
        var connectionEnd = _connectionEnd.Token;
        BoardStream stream;
        try
        {
            stream = AskWhoStreams(coreDevice);
        }
        catch (OperationCanceledException ex) when (!_missedAnswer && !connectionEnd.IsCancellationRequested)
        {
            throw new DeviceBusyException(BoardQuestionLimit, ex);
        }
        catch (Exception ex)
        {
            AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} could not be asked whether it streams.");
            stream = BoardStream.NoClearAnswer;
        }

        // The user disconnected during the question, or the link went down.
        if (connectionEnd.IsCancellationRequested || !coreDevice.IsConnected)
        {
            throw new DeviceNotConnectedException();
        }

        switch (stream)
        {
            case BoardStream.AnotherProgram or BoardStream.SdCard:
                throw new CaptureStartBlockedException(StartRefusedForAnotherProgram);
            case BoardStream.NoClearAnswer:
                throw new CaptureStartBlockedException(StartRefusedWithoutAnswer);
            case BoardStream.ThisConnection:
                AppLogger.Warning($"DAQiFi device {DisplayIdentifier} still streamed to this connection; stopping that first.");
                Task.Run(() => coreDevice.StopStreamingAsync()).GetAwaiter().GetResult();
                break;
        }
    }

    /// <summary>
    /// Switches a board on that is in standby, and waits until it is on. The button of the board puts
    /// it in standby, and over USB it stays connected. It takes the power-on at once, but it refuses
    /// each start until it is awake, about 1 s later, and nothing tells the app.
    /// </summary>
    /// <remarks>
    /// A board that does not wake in time does not stop the start: the graph says so when no data comes.
    /// A board that is on gets one question, which takes 0.3 s. This blocks the calling thread, as the
    /// rest of a start does.
    /// </remarks>
    /// <returns>
    /// What the board said first. If that is not <see cref="PowerBeforeStart.On"/>, this waited, and
    /// what the board said before can be out of date.
    /// </returns>
    /// <exception cref="DeviceNotConnectedException">The connection ended during the wait.</exception>
    /// <exception cref="DeviceBusyException">Another operation of this app held the device too long.</exception>
    private PowerBeforeStart WakeBoard(CoreStreamingDevice coreDevice)
    {
        if (_missedAnswer) { return PowerBeforeStart.Unknown; }

        var before = PowerBeforeStart.Unknown;
        var connectionEnd = _connectionEnd.Token;
        try
        {
            // Task.Run for the same reason as in AskWhoStreams.
            var isAwake = Task.Run(async () =>
            {
                var power = await AskNumberAsync(coreDevice, PowerQuestion).ConfigureAwait(false);
                before = power switch
                {
                    null => PowerBeforeStart.Unknown,
                    Standby => PowerBeforeStart.Standby,
                    _ => PowerBeforeStart.On
                };
                if (power != Standby) { return true; }

                AppLogger.Information($"DAQiFi device {DisplayIdentifier} is in standby; switching it on before the start.");
                coreDevice.Send(ScpiMessageProducer.TurnDeviceOn);
                var asked = Stopwatch.StartNew();
                while (asked.Elapsed < WakeLimit)
                {
                    await Task.Delay(WakePollInterval, connectionEnd).ConfigureAwait(false);
                    if (await AskNumberAsync(coreDevice, PowerQuestion).ConfigureAwait(false) != Standby) { return true; }
                }

                return false;
            }).GetAwaiter().GetResult();
            if (!isAwake)
            {
                AppLogger.Warning($"DAQiFi device {DisplayIdentifier} is still in standby {WakeLimit.TotalSeconds:0} s after the power-on.");
            }
        }
        catch (OperationCanceledException ex) when (!_missedAnswer && !connectionEnd.IsCancellationRequested)
        {
            throw new DeviceBusyException(BoardQuestionLimit, ex);
        }
        catch (Exception ex) when (!connectionEnd.IsCancellationRequested && coreDevice.IsConnected)
        {
            AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} could not be asked whether it is in standby.");
        }
        catch (Exception ex)
        {
            AppLogger.Warning(ex, $"The connection of DAQiFi device {DisplayIdentifier} ended while it was asked whether it is in standby.");
        }

        if (connectionEnd.IsCancellationRequested || !coreDevice.IsConnected)
        {
            throw new DeviceNotConnectedException();
        }

        return before;
    }

    /// <summary>
    /// The answer is 0 in standby, 1 when the board is on, and 2 when it is on with the supply for
    /// sensors off. Firmware 3.4.3, 3.5.0 and 3.10.0 have it, also in standby.
    /// </summary>
    private static readonly ScpiMessage PowerQuestion = new("SYSTem:POWer:STATe?");

    /// <summary>The answer to <see cref="PowerQuestion"/> of a board in standby.</summary>
    private const int Standby = 0;

    /// <summary>How long a start waits for a board to wake. It takes about 1 s (firmware 3.10.0).</summary>
    private static readonly TimeSpan WakeLimit = TimeSpan.FromSeconds(4);

    private static readonly TimeSpan WakePollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Sends what a live stream needs again: the format, where the stream goes, and the channels that
    /// are on in this app. The board keeps these from the program that streamed last, and nothing
    /// tells this app that they changed. With the target WiFi, a start over USB sends the samples to
    /// the other program.
    /// </summary>
    /// <remarks>
    /// Core will send the format and the target only to firmware 3.9.0 and later (daqifi-core#1377),
    /// because older firmware also takes them while another program records. Here they go to each
    /// version: the board has just said that it is free, and older firmware keeps the target too. If
    /// another program starts after that answer, the start that follows does it more harm than these.
    /// </remarks>
    private void SetUpLiveStream(CoreStreamingDevice coreDevice)
    {
        coreDevice.Send(ScpiMessageProducer.SetProtobufStreamFormat);

        // For a network link, Core's own start sends this. The value 0 means the link that the start
        // comes from.
        if (ConnectionType == ConnectionType.Usb)
        {
            coreDevice.Send(ScpiMessageProducer.SetStreamInterface(StreamInterface.Usb));
        }

        var channels = coreDevice.GetChannelsSnapshot();
        foreach (var type in new[] { ChannelType.Analog, ChannelType.Digital })
        {
            var inputs = channels.Where(channel => channel.Type == type).ToList();
            var enabled = inputs.Where(channel => channel.IsEnabled).ToList();

            // Each of these commands names the whole set, also when it changes nothing in Core.
            if (enabled.Count > 0) { coreDevice.EnableChannels(enabled); }
            else if (inputs.Count > 0) { coreDevice.DisableChannel(inputs[0]); }
        }
    }

    /// <summary>
    /// Asks the board whose stream it runs. The questions only read, and the board answers them while
    /// it streams. This blocks the calling thread: 0.3 s when the board is free, and at most
    /// <see cref="BoardQuestionLimit"/> for each of two questions.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// The limit ended, or the connection ends. <see cref="_missedAnswer"/> is false when the question
    /// was not sent, because another operation held the device.
    /// </exception>
    internal BoardStream AskWhoStreams(CoreStreamingDevice coreDevice) => _missedAnswer
        ? BoardStream.NoClearAnswer
        // Task.Run keeps Core's continuations off the caller's synchronization context, which waits here.
        : Task.Run(async () =>
        {
            // Firmware before v3.5.0 does not know SYSTem:STReam:DATA?. All versions know this one.
            var streams = await AskNumberAsync(coreDevice, new ScpiMessage("SYSTem:StreamData?")).ConfigureAwait(false);
            if (streams is null) { return BoardStream.NoClearAnswer; }
            if (streams == 0) { return BoardStream.None; }

            var goesTo = await AskNumberAsync(coreDevice, ScpiMessageProducer.GetStreamInterface).ConfigureAwait(false);
            var ownLink = ConnectionType == ConnectionType.Usb ? StreamInterface.Usb : StreamInterface.Wifi;
            return goesTo == (int)ownLink ? BoardStream.ThisConnection
                : goesTo == (int)StreamInterface.SdCard ? BoardStream.SdCard
                : BoardStream.AnotherProgram;
        }).GetAwaiter().GetResult();

    /// <summary>
    /// The one number that the board answers, or null when none came in time or there is more than one.
    /// Never asks a second time; see <see cref="_missedAnswer"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// Lines arrived without a pause until the limit, or the connection ends.
    /// </exception>
    private async Task<int?> AskNumberAsync(CoreStreamingDevice coreDevice, IOutboundMessage<string> question)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_connectionEnd.Token);
        limit.CancelAfter(BoardQuestionLimit);
        var lines = await ExecuteTextCommandAsync(
            coreDevice,
            _ =>
            {
                _missedAnswer = true;
                coreDevice.Send(question);
                return Task.CompletedTask;
            },
            BoardAnswerTimeout,
            completionTimeout: null,
            limit.Token).ConfigureAwait(false);

        // Other lines can be there: an echo of the question, or an error from old firmware.
        var numbers = lines.Select(line => line.Trim()).Where(line => line.Length > 0 && line.All(char.IsAsciiDigit)).ToList();
        if (numbers.Count != 1 || !int.TryParse(numbers[0], CultureInfo.InvariantCulture, out var number)) { return null; }

        _missedAnswer = false;
        return number;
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
