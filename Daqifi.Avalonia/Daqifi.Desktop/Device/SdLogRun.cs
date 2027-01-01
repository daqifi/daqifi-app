namespace Daqifi.Desktop.Device;

/// <summary>A log on the SD card that is shorter than its recording, or that can be, or that has gaps.</summary>
/// <param name="AtMost">
/// The most that the log holds, if no other program used the device during the recording. Null when
/// the count of the device is not the count of this log, so nothing is known about the length, and
/// null when the log ran until the stop and only has gaps.
/// </param>
/// <param name="Loss">What the device could not write to the card. Only for a log that ran until the stop.</param>
// Downstream-only: no upstream counterpart.
public readonly record struct ShortSdLog(TimeSpan? AtMost, SdLogLoss? Loss = null);

/// <summary>Data of a log that did not reach the SD card.</summary>
/// <param name="Share">The missing part, above 0 and below 1. Null when the counters of the device do not give it.</param>
/// <param name="IsAll">The device wrote nothing to the card.</param>
public readonly record struct SdLogLoss(double? Share, bool IsAll = false);

/// <summary>A log to the SD card that the app stopped: how long it ran for the app, and at which rate.</summary>
/// <remarks>
/// <para>
/// The device ends a log by itself when it can write no file for 60 s (a full card, a card that
/// failed or was taken out). It puts nothing in its error queue then, and it accepts the later stop
/// as if the log still ran. But it counts one timer tick for each sample time, and it keeps that
/// count until the next start. So the count gives the time that the device recorded.
/// </para>
/// <para>
/// The next start can come from another program, whose connect ended this log. The count is then the
/// count of that program, and the device does not say so. Two signs show it, see
/// <see cref="FindShortLog"/>. Without a sign, another log to the card is still possible.
/// </para>
/// </remarks>
/// <param name="AskedAt">The time stamp before the start went to the device.</param>
/// <param name="Elapsed">From the end of the start until the stop: the least that a whole log holds.</param>
internal readonly record struct SdLogRun(long AskedAt, TimeSpan Elapsed, int RateHz)
{
    /// <summary>Not null when the log is, or can be, clearly shorter than the recording, or has gaps.</summary>
    /// <param name="timerTicks">The count of the device. Null: it did not give one.</param>
    /// <param name="cardBytes">
    /// What the device wrote to the card since its last start. 0 after a stream to a program.
    /// </param>
    /// <param name="lostBytes">
    /// What the device could not write to the card since its last start (#1647). It goes on with the log then, in
    /// a new file after a write error, and the count of the timer ticks does not show it.
    /// </param>
    /// <param name="allBytes">What the device recorded since its last start, with <paramref name="lostBytes"/>.</param>
    /// <param name="longest">From <see cref="AskedAt"/> until the answer of the device: no log of this run is longer.</param>
    /// <remarks>
    /// The margin is for the two clocks and for the timer of the device: it runs at approximately
    /// 10 MHz and its period is a whole number, so a high rate is up to 0.4 % lower than asked.
    /// </remarks>
    internal ShortSdLog? FindShortLog(ulong? timerTicks, ulong? cardBytes, ulong? lostBytes, ulong? allBytes, TimeSpan longest)
    {
        // The lost bytes alone prove a gap. The share needs a total that fits them.
        ShortSdLog? gaps = lostBytes is > 0 and var lost
            ? new ShortSdLog(null, cardBytes == 0 ? new SdLogLoss(null, IsAll: true)
                : new SdLogLoss(allBytes is { } all && lost < all ? lost / (double)all : null))
            : null;
        if (timerTicks is not { } ticks || RateHz <= 0) { return gaps; }

        var fixedMargin = TimeSpan.FromSeconds(5);
        var margin = fixedMargin + Elapsed * (0.0005 + RateHz / 5e6);
        var recordedSeconds = ticks / (double)RateHz;
        if (recordedSeconds > (longest + margin).TotalSeconds || (cardBytes == 0 && Elapsed > fixedMargin))
        {
            return new ShortSdLog(null);
        }

        var recorded = TimeSpan.FromSeconds(recordedSeconds);
        return recorded + margin < Elapsed ? new ShortSdLog(recorded) : gaps;
    }
}
