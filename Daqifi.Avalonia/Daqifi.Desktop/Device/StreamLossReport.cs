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
internal sealed class StreamLossReport(IAppLogger logger)
{
    /// <summary>
    /// How many non-finite readings have been discarded on each analog channel index in the
    /// current streaming session — see <see cref="ReportNonFiniteReading"/> for why the tally is
    /// per channel. Cleared with the failure counters above when streaming starts.
    /// </summary>
    /// <remarks>
    /// Concurrent because the per-message path is reached from the transport's callback thread and
    /// the counters above are already <see cref="Interlocked"/>-updated for the same reason.
    /// </remarks>
    private readonly ConcurrentDictionary<int, long> _nonFiniteReadingCounts = new();

    private long _streamGapCount;
    private long _streamGapTicks;

    // What the next device message reports (#334): the gaps and the refused readings since the
    // message before it. OnCoreStreamFrameDecoded takes each with one Interlocked.Exchange, so each
    // event is in exactly one message, whichever frame it happened in.
    private int _unreportedStreamGaps;
    private long _unreportedStreamGapTicks;
    private int _unreportedRefusedReadings;

    /// <summary>How many gaps Core found since the last <see cref="Reset"/>.</summary>
    public long GapCount => Interlocked.Read(ref _streamGapCount);

    /// <summary>The sum of the gaps' lengths since the last <see cref="Reset"/>.</summary>
    public TimeSpan GapTime => TimeSpan.FromTicks(Interlocked.Read(ref _streamGapTicks));

    public void Reset()
    {
        _nonFiniteReadingCounts.Clear();
        Interlocked.Exchange(ref _streamGapCount, 0);
        Interlocked.Exchange(ref _streamGapTicks, 0);
        Interlocked.Exchange(ref _unreportedStreamGaps, 0);
        Interlocked.Exchange(ref _unreportedStreamGapTicks, 0);
        Interlocked.Exchange(ref _unreportedRefusedReadings, 0);
    }

    public (int Gaps, long GapTicks, int RefusedReadings) TakeUnreported() =>
        (Interlocked.Exchange(ref _unreportedStreamGaps, 0),
         Interlocked.Exchange(ref _unreportedStreamGapTicks, 0),
         Interlocked.Exchange(ref _unreportedRefusedReadings, 0));

    /// <summary>
    /// Counts a gap Core found, logs it (throttled the way every per-message report here is), and
    /// raises <see cref="StreamGapDetected"/> for the first gap of the session.
    /// </summary>
    /// <remarks>
    /// Before this, the gap broke the live plot's line and nothing else: the session closed as a
    /// normal session, and the user was not told that samples were missing (issue #595). The reset
    /// in <see cref="InitializeStreaming"/> races a frame still in decode, as the sibling counters'
    /// reset does; Core's frame gate keeps the previous session's frames out of the new one. The
    /// throttle can hide the longest gap, so <see cref="StopStreaming"/> logs the totals.
    /// </remarks>
    public bool ReportGap(string deviceName, TimestampGapEventArgs gap)
    {
        var occurrence = Interlocked.Increment(ref _streamGapCount);
        var gapTicks = TimeSpan.FromSeconds(gap.SecondsSincePreviousMessage).Ticks;
        Interlocked.Add(ref _streamGapTicks, gapTicks);
        Interlocked.Increment(ref _unreportedStreamGaps);
        Interlocked.Add(ref _unreportedStreamGapTicks, gapTicks);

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
    internal static string DescribeGap(string deviceName, TimestampGapEventArgs gap)
    {
        var start = gap.Timestamp.AddSeconds(-gap.SecondsSincePreviousMessage)
            .ToString("T", CultureInfo.CurrentCulture);

        return $"{deviceName}: samples are missing. The data stream from the device had its first gap " +
               $"at {start}. The live graph shows each gap as a break in the line.";
    }

    /// <summary>
    /// Reports a reading refused by <see cref="PublishCoreSample"/> for not being a finite
    /// number, throttled the way every other per-message report in this class is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Counted <b>per channel</b>, not once for the device, and that is the difference between a
    /// diagnosis and a misleading silence: a board that starts emitting NaN on a second channel an
    /// hour into a run would say nothing at all if the first channel had already pushed a shared
    /// count past the next power of ten. Every channel gets its own occurrence 1.
    /// </para>
    /// <para>
    /// The first <see cref="FullyLoggedFailureCount"/> occurrences on a channel are logged in
    /// full and the report then thins to powers of ten — the same two-band shape
    /// <see cref="ReportStreamProcessingFailure"/> uses, for the same reasons it documents at
    /// length: a channel whose every reading is bad keeps announcing itself once per decade of
    /// samples, which is often enough to be found and rare enough that it cannot flush the
    /// bounded Sentry breadcrumb ring or turn the log into a write storm.
    /// </para>
    /// <para>
    /// The opening band is not decoration, and a powers-of-ten-only throttle was wrong without
    /// it. The per-session reset below races in-flight callbacks — a handler already past the
    /// <c>IsStreaming</c> guard when a restart clears the tally can increment afterwards, which
    /// pushes the new session's first real discard to occurrence 2. That race is accepted here
    /// exactly as it is for the three sibling counters (closing it needs a stream generation
    /// threaded through every dispatched message, real work in the per-message path to make a log
    /// line's ordinal exact); what must not be accepted is the race turning a channel's first
    /// discard <em>silent</em>, which is what powers of ten alone would have done.
    /// </para>
    /// <para>
    /// <b>No notification</b>: it is a warning in the log plus a Sentry breadcrumb, the same answer
    /// <c>SessionSampleWriter</c> gives for the rows it refuses. The count reaches the Log Summary
    /// flyout as "Refused readings", through the next <see cref="DeviceMessage.RefusedReadings"/>
    /// (#334). Otherwise what the user sees is the absence of the symptom — the Average stays a
    /// number, and a channel whose readings are unusable stops updating rather than showing NaN.
    /// </para>
    /// </remarks>
    public void ReportRefusedReading(string deviceName, IChannel channel, double value)
    {
        var occurrence = _nonFiniteReadingCounts.AddOrUpdate(
            channel.Index, 1L, static (_, previous) => previous + 1);
        Interlocked.Increment(ref _unreportedRefusedReadings);

        if (!AbstractStreamingDevice.IsReportedDiscardOccurrence(occurrence))
        {
            // Silent: the next power-of-ten report carries the count.
            return;
        }

        // Invariant formatting for the value, so a NaN or an infinity is written the way it is
        // searched for regardless of the machine's locale.
        logger.Warning(
            $"Discarded a non-finite reading ({value.ToString("R", CultureInfo.InvariantCulture)}) from " +
            $"channel {channel.Name} on {deviceName}: it is not a measurement and would corrupt this " +
            $"channel's statistics for the rest of the session. " +
            $"{occurrence.ToString(CultureInfo.InvariantCulture)} discarded on this channel so far " +
            $"this session.");
    }

    public long RefusedReadings(int channelIndex) =>
        _nonFiniteReadingCounts.TryGetValue(channelIndex, out var count) ? count : 0;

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
