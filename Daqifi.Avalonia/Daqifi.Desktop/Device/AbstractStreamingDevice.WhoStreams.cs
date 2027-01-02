using Daqifi.Core.Channel;
using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Asks the board whose stream it runs, before the app takes the board over.
/// </summary>
/// <remarks>
/// The board has one stream and one set of channels, and it obeys a start and a stop from any
/// connection. A start while another program streams takes the stream away from that program, and
/// the board keeps the channels of that program: its AI5 is then recorded here as AI0. Core
/// has the question (<see cref="CoreStreamingDevice.GetStreamOwnerAsync"/>). The start of the app asks it itself, because
/// Core's StartStreamingAsync also waits for the first sample, and a start of the app blocks the window.
/// </remarks>
// Downstream-only: no upstream counterpart.
public abstract partial class AbstractStreamingDevice
{
    /// <summary>
    /// How long one question can take. The frames of a fast stream arrive without a pause and would
    /// hold it open.
    /// </summary>
    private static readonly TimeSpan BoardQuestionLimit = TimeSpan.FromSeconds(5);

    /// <summary>Why a start was refused: <see cref="DeviceStreamOwner.OtherClient"/> or <see cref="DeviceStreamOwner.SdCard"/>.</summary>
    internal const string StartRefusedForAnotherProgram =
        "The device already streams or logs data, probably for another program, so the app did not start it. "
        + "Let that end, or stop it in that program, then start again. If no other program uses the device, "
        + "disconnect it here and connect it again.";

    /// <summary>
    /// Why a start was refused: <see cref="DeviceStreamOwner.Unknown"/>. Each start asks the board again, and mostly it
    /// answers then: one answer was lost in 174 recordings over WiFi, and the next start worked.
    /// </summary>
    internal const string StartRefusedWithoutAnswer =
        "The device did not say whether another program uses it, so the app did not start it. "
        + "Start again. If that fails too and no other program uses the device, disconnect it here and connect it again.";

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
        if (WakeBoard(coreDevice) != DeviceWakeResult.AlreadyOn) { MakeSureBoardIsFree(coreDevice); }

        SetUpLiveStream(coreDevice);
    }

    /// <summary>
    /// As <see cref="TakeFreeBoard"/>, after a wait for other devices. Another program can have used the board during the
    /// wait, and also have ended, so what the board said and has from before does not count.
    /// </summary>
    /// <inheritdoc cref="TakeFreeBoard" path="/exception"/>
    private void TakeFreeBoardAgain()
    {
        if (CoreDevice is not { IsConnected: true, IsStreaming: false } coreDevice) { return; }

        MakeSureBoardIsFree(coreDevice);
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
        DeviceStreamOwner owner;
        try
        {
            // Task.Run keeps Core's continuations off the caller's synchronization context, which waits here.
            owner = Task.Run(() => AskWhoStreamsAsync(coreDevice, CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not DeviceBusyException)
        {
            AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} could not be asked whether it streams.");
            owner = DeviceStreamOwner.Unknown;
        }

        // The user disconnected during the question, or the link went down.
        if (connectionEnd.IsCancellationRequested || !coreDevice.IsConnected)
        {
            throw new DeviceNotConnectedException();
        }

        switch (owner)
        {
            case DeviceStreamOwner.None:
                break;
            case DeviceStreamOwner.ThisConnection:
                AppLogger.Warning($"DAQiFi device {DisplayIdentifier} still streamed to this connection; stopping that first.");
                Task.Run(() => coreDevice.StopStreamingAsync()).GetAwaiter().GetResult();
                break;
            case DeviceStreamOwner.OtherClient or DeviceStreamOwner.SdCard or DeviceStreamOwner.NotSupported:
                throw new CaptureStartBlockedException(StartRefusedForAnotherProgram);
            default:
                throw new CaptureStartBlockedException(StartRefusedWithoutAnswer);
        }
    }

    /// <summary>
    /// Whose stream the board runs. The question only reads, and the board answers it while it streams.
    /// It takes about 0.3 s when the board is free.
    /// </summary>
    /// <exception cref="DeviceBusyException">Another operation of this app held the device too long.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled, or the connection ended.</exception>
    private async Task<DeviceStreamOwner> AskWhoStreamsAsync(CoreStreamingDevice coreDevice, CancellationToken cancellationToken)
    {
        // Core ends the question itself after 4 s.
        var owner = await WhenFreeAsync(coreDevice, coreDevice.GetStreamOwnerAsync, cancellationToken).ConfigureAwait(false);

        // Core gives a log to the card that this app started to this connection. It must not be stopped like
        // a stream that was left on it.
        return owner == DeviceStreamOwner.ThisConnection && coreDevice.IsLoggingToSdCard ? DeviceStreamOwner.SdCard : owner;
    }

    /// <summary>
    /// Runs a question to the board when no other operation of this app holds the device. The wait for that
    /// ends after <see cref="StreamRate.BusyLimit"/>, and the time of the question itself does not count.
    /// </summary>
    /// <exception cref="DeviceBusyException">Another operation of this app held the device too long.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled, or the connection ended.</exception>
    private async Task<T> WhenFreeAsync<T>(
        CoreStreamingDevice coreDevice, Func<CancellationToken, Task<T>> question, CancellationToken cancellationToken)
        where T : struct
    {
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _connectionEnd.Token);
        var end = ends.Token;
        ends.CancelAfter(StreamRate.BusyLimit);
        try
        {
            T answer = default;
            await coreDevice.RunExclusiveAsync(
                async _ =>
                {
                    ends.CancelAfter(Timeout.InfiniteTimeSpan);
                    answer = await question(end).ConfigureAwait(false);
                },
                end).ConfigureAwait(false);
            return answer;
        }
        catch (OperationCanceledException ex)
            when (!cancellationToken.IsCancellationRequested && !_connectionEnd.IsCancellationRequested)
        {
            throw new DeviceBusyException(StreamRate.BusyLimit, ex);
        }
    }

    /// <summary>
    /// Switches a board on that is in standby, and waits until it is on, through <see cref="CoreStreamingDevice.WakeAsync"/>.
    /// The button of the board puts it in standby, and over USB it stays connected.
    /// </summary>
    /// <remarks>
    /// A board that does not wake in time does not stop the start: the graph says so when no data comes.
    /// This blocks the calling thread, as the rest of a start does.
    /// </remarks>
    /// <returns>
    /// What the board said. If that is not <see cref="DeviceWakeResult.AlreadyOn"/>, this can have waited, and
    /// what the board said before can be out of date.
    /// </returns>
    /// <exception cref="DeviceNotConnectedException">The connection ended during the wait.</exception>
    /// <exception cref="DeviceBusyException">Another operation of this app held the device too long.</exception>
    private DeviceWakeResult WakeBoard(CoreStreamingDevice coreDevice)
    {
        var connectionEnd = _connectionEnd.Token;
        var result = DeviceWakeResult.Unknown;
        try
        {
            // Task.Run for the same reason as in MakeSureBoardIsFree.
            result = Task.Run(() => WhenFreeAsync(coreDevice, coreDevice.WakeAsync, CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not DeviceBusyException)
        {
            AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} could not be asked whether it is in standby.");
        }

        if (connectionEnd.IsCancellationRequested || !coreDevice.IsConnected)
        {
            throw new DeviceNotConnectedException();
        }

        switch (result)
        {
            case DeviceWakeResult.Woken:
                AppLogger.Information($"DAQiFi device {DisplayIdentifier} was in standby and is on now.");
                break;
            case DeviceWakeResult.StillInStandby:
                AppLogger.Warning($"DAQiFi device {DisplayIdentifier} is still in standby after the power-on.");
                break;
        }

        return result;
    }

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
}
