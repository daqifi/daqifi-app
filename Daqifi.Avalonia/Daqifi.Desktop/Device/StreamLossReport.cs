using System.Collections.Concurrent;
using System.Globalization;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device;

/// <summary>
/// What the stream of one device lost in the current session: the gaps Core found, and the readings
/// refused because they are not finite numbers. Counts them, logs them, and holds what the next
/// device message reports.
/// </summary>
/// <remarks>
/// Losses arrive on Core's consumer thread, and a restart can reset the counts while a frame is still
/// in decode. So a late loss can be loss 1 of the new session, and its real first loss is then loss 2.
/// This is accepted: the counts decide only the log lines and the one notice. It is also why the throttle
/// (<see cref="AbstractStreamingDevice.IsReportedDiscardOccurrence"/>) logs the first ten and not
/// only powers of ten, which would keep the real first loss silent.
/// </remarks>
internal sealed class StreamLossReport(IAppLogger logger)
{
    /// <summary>
    /// The refused readings of each analog channel index. Per channel, so that a channel that starts
    /// to fail an hour into a run gets its own first log line, whatever the count of another channel.
    /// </summary>
    private readonly ConcurrentDictionary<int, long> _refusedReadings = new();

    private long _gapCount;
    private long _gapTicks;

    // Never reset, so that a recording can take the difference (#662).
    private long _totalGaps;
    private long _totalGapTicks;

    // What the next device message reports (#334). TakeUnreported empties each with one exchange, so
    // each loss is in exactly one message.
    private int _unreportedGaps;
    private long _unreportedGapTicks;
    private int _unreportedRefusedReadings;

    public long GapCount => Interlocked.Read(ref _gapCount);

    public TimeSpan GapTime => TimeSpan.FromTicks(Interlocked.Read(ref _gapTicks));

    /// <summary>All gaps since the device was made. <see cref="Reset"/> does not change them.</summary>
    public (long Gaps, TimeSpan Time) Total =>
        (Interlocked.Read(ref _totalGaps), TimeSpan.FromTicks(Interlocked.Read(ref _totalGapTicks)));

    /// <summary>Starts a new session: every count goes back to zero.</summary>
    public void Reset()
    {
        _refusedReadings.Clear();
        Interlocked.Exchange(ref _gapCount, 0);
        Interlocked.Exchange(ref _gapTicks, 0);
        Interlocked.Exchange(ref _unreportedGaps, 0);
        Interlocked.Exchange(ref _unreportedGapTicks, 0);
        Interlocked.Exchange(ref _unreportedRefusedReadings, 0);
    }

    /// <summary>The losses since the last call, for the next device message.</summary>
    public (int Gaps, long GapTicks, int RefusedReadings) TakeUnreported() =>
        (Interlocked.Exchange(ref _unreportedGaps, 0),
         Interlocked.Exchange(ref _unreportedGapTicks, 0),
         Interlocked.Exchange(ref _unreportedRefusedReadings, 0));

    /// <summary>Counts a gap Core found, and logs it if the throttle lets it through.</summary>
    /// <returns>Whether it is the first gap of the session.</returns>
    public bool ReportGap(string deviceName, TimestampGapEventArgs gap)
    {
        var occurrence = Interlocked.Increment(ref _gapCount);
        var gapTicks = TimeSpan.FromSeconds(gap.SecondsSincePreviousMessage).Ticks;
        Interlocked.Add(ref _gapTicks, gapTicks);
        Interlocked.Increment(ref _totalGaps);
        Interlocked.Add(ref _totalGapTicks, gapTicks);
        Interlocked.Increment(ref _unreportedGaps);
        Interlocked.Add(ref _unreportedGapTicks, gapTicks);

        if (AbstractStreamingDevice.IsReportedDiscardOccurrence(occurrence))
        {
            logger.Warning(
                $"Gap in the data stream from {deviceName}: no frame for " +
                $"{gap.SecondsSincePreviousMessage.ToString("F3", CultureInfo.InvariantCulture)} s before " +
                $"{gap.Timestamp.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} " +
                $"(device counter {gap.DeviceTimestamp.ToString(CultureInfo.InvariantCulture)}). The samples of " +
                $"that time are missing. {occurrence.ToString(CultureInfo.InvariantCulture)} gaps so far this session.");
        }

        return occurrence == 1;
    }

    /// <summary>The notification text for the first gap of a session.</summary>
    /// <remarks>
    /// <para>
    /// The gap starts at the frame before it. Core makes each host timestamp the one before plus the
    /// device-clock interval, so that frame's time is the gap frame's time less the interval.
    /// </para>
    /// <para>
    /// No length, on purpose. On the bench Nq1, a reader held for 20 s gave 13 gaps, and the first
    /// was 10 ms of a 7.6 s loss: the first gap of an outage says little about its size. The count
    /// and the lost time go to the log when the stream stops.
    /// </para>
    /// </remarks>
    public static string DescribeGap(string deviceName, TimestampGapEventArgs gap)
    {
        var start = gap.Timestamp.AddSeconds(-gap.SecondsSincePreviousMessage)
            .ToString("T", CultureInfo.CurrentCulture);

        return $"{deviceName}: samples are missing. The data stream from the device had its first gap " +
               $"at {start}. The live graph shows each gap as a break in the line.";
    }

    /// <summary>
    /// Counts a reading that is not a finite number, and logs it if the throttle lets it through.
    /// </summary>
    /// <remarks>
    /// There is no notification. The user sees the count in the Log Summary flyout, as "Refused
    /// readings" (#334), and the channel stops updating.
    /// </remarks>
    public void ReportRefusedReading(string deviceName, IChannel channel, double value)
    {
        var occurrence = _refusedReadings.AddOrUpdate(
            channel.Index, 1L, static (_, previous) => previous + 1);
        Interlocked.Increment(ref _unreportedRefusedReadings);

        if (AbstractStreamingDevice.IsReportedDiscardOccurrence(occurrence))
        {
            logger.Warning(
                $"Discarded a non-finite reading ({value.ToString("R", CultureInfo.InvariantCulture)}) from " +
                $"channel {channel.Name} on {deviceName}: it is not a measurement and would corrupt this " +
                $"channel's statistics for the rest of the session. " +
                $"{occurrence.ToString(CultureInfo.InvariantCulture)} discarded on this channel so far " +
                $"this session.");
        }
    }

    /// <summary>The readings refused this session on the analog channel with this index.</summary>
    public long RefusedReadings(int channelIndex) =>
        _refusedReadings.TryGetValue(channelIndex, out var count) ? count : 0;

    /// <summary>Logs the gaps of the session. The throttle can leave out the longest one.</summary>
    public void LogTotals(string deviceName)
    {
        if (GapCount > 0)
        {
            logger.Warning(
                $"Streaming stopped on {deviceName} with {GapCount.ToString(CultureInfo.InvariantCulture)} gaps " +
                $"in the data stream this session, " +
                $"{GapTime.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)} s in all.");
        }
    }
}
