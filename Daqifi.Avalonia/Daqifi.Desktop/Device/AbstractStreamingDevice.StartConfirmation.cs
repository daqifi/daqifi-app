using Daqifi.Core.Device;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Makes sure that the board took a start. The board answers nothing to the command itself: a refusal goes into
/// its error queue, and the app showed a recording that never got a sample.
/// </summary>
// Downstream-only: no upstream counterpart.
public abstract partial class AbstractStreamingDevice
{
    /// <summary>Why a start failed: the board got the command and says that it does not stream.</summary>
    internal const string StartNotTaken =
        "The device says that it does not send data, so it did not start. Try again. If that does not help, try a "
        + "lower sample rate or fewer channels, or switch the device off and then on, and connect to it again.";

    /// <summary>
    /// How long a start waits for the first frame before it asks the board. Longer than each pause of a good WiFi
    /// link, because the question takes frames that come at the same time. Null never asks, for the tests whose
    /// simulated board sends no frames.
    /// </summary>
    internal static TimeSpan? FirstFrameLimit { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The limit at a slow rate. Core holds the first frame until the second one is there, and after a quick restart it
    /// can leave two out.
    /// </summary>
    private const int FirstFrameLimitSamplePeriods = 5;

    /// <summary>
    /// Waits for the first frame of the stream that just started, and asks the board if none comes. The first frame
    /// ends the wait, so a start that works takes no longer.
    /// </summary>
    /// <remarks>
    /// Only the clear answer "I do not stream" refuses the start. With no answer the run goes on, and the warning
    /// about a silent device says what to check. A board with no input on has nothing to send and is not asked.
    /// This blocks the calling thread, as the rest of a start does.
    /// </remarks>
    /// <param name="coreDevice">The device that got the start.</param>
    /// <param name="framesBefore"><see cref="ReceivedStreamFrameCount"/> before the start.</param>
    /// <exception cref="CaptureStartBlockedException">The board says that it does not stream.</exception>
    private void MakeSureStreamStarted(CoreStreamingDevice coreDevice, long framesBefore)
    {
        if (FirstFrameLimit is not { } limit || !DataChannels.ToList().Exists(c => c is { IsActive: true, IsOutput: false }))
        {
            return;
        }

        var slow = TimeSpan.FromSeconds((double)FirstFrameLimitSamplePeriods / Math.Max(1, StreamingFrequency));
        var connectionEnd = _connectionEnd.Token;
        bool IsSettled() => ReceivedStreamFrameCount != framesBefore || !IsStreaming || !coreDevice.IsStreaming
            || !coreDevice.IsConnected || connectionEnd.IsCancellationRequested;
        if (SpinWait.SpinUntil(IsSettled, slow > limit ? slow : limit)) { return; }

        try
        {
            // While the stream runs, this call sends no start. It waits for a frame and then asks the board.
            // Task.Run for the same reason as in MakeSureBoardIsFree.
            Task.Run(() => coreDevice.StartStreamingAsync(connectionEnd)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // Core ends its stream only at the clear answer. A lost link ends it too, and the caller looks at that.
            if (coreDevice.IsStreaming || !coreDevice.IsConnected || ex is not DeviceCommandFailedException)
            {
                AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} sent no data yet and did not say whether it streams.");
                return;
            }

            LogWhyStartWasNotTaken(coreDevice, connectionEnd);
            throw new CaptureStartBlockedException(StartNotTaken, ex);
        }
    }

    /// <summary>
    /// Puts the reason into the app log. It also takes the refusal out of the error queue of the board, where the
    /// next question would find it.
    /// </summary>
    private void LogWhyStartWasNotTaken(CoreStreamingDevice coreDevice, CancellationToken connectionEnd)
    {
        try
        {
            var errors = Task.Run(() => coreDevice.DrainErrorQueueAsync(cancellationToken: connectionEnd)).GetAwaiter().GetResult();
            AppLogger.Warning($"DAQiFi device {DisplayIdentifier} did not start: {string.Join("; ", errors)}");
        }
        catch (Exception ex)
        {
            AppLogger.Warning(ex, $"DAQiFi device {DisplayIdentifier} did not start, and gave no reason.");
        }
    }
}
