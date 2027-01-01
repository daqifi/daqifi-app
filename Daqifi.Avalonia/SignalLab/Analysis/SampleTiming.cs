namespace Daqifi.SignalLab.Analysis;

/// <summary>How many samples of a block did not come.</summary>
/// <param name="Gaps">How many times samples are missing, or the clock did not go on as usual.</param>
/// <param name="Share">The part of the samples that is missing, from 0 to 1, or null when the times do not tell.</param>
public readonly record struct SampleLoss(int Gaps, double? Share)
{
    /// <summary>After one gap a frame fills. With two in the time of one frame, the next one is on its way.</summary>
    public bool IsRepeated => Gaps > 1;
}

/// <summary>What the times of a block of samples say: the rate, and the part at the end with no gap.</summary>
/// <param name="UniformCount">How many of the newest samples are at equal intervals.</param>
/// <param name="RateHz">Their rate, or 0 when there are too few samples to know.</param>
public readonly record struct SampleTiming(int UniformCount, double RateHz)
{
    /// <summary>The intervals that the usual interval is taken from.</summary>
    internal const int IntervalsRead = 63;

    /// <summary>So many equal long steps in a row are another rate. Samples that are lost by chance do not do that.</summary>
    private const int StepsOfAnotherRate = 8;

    /// <summary>No link is quiet for so long and then goes on with the same stream.</summary>
    private const long LongestGapTicks = 10 * TimeSpan.TicksPerSecond;

    /// <summary>
    /// Reads <paramref name="ticks"/>, the time of each sample in 100 ns, the oldest first.
    /// </summary>
    /// <remarks>
    /// A gap is an interval that is more than 1.5 times or not more than half of the usual one: a sample is
    /// missing, or the stream started again. A transform across a gap shows frequencies that are not in
    /// the signal, so the block starts after it.
    /// </remarks>
    public static SampleTiming Read(ReadOnlySpan<long> ticks)
    {
        if (ticks.Length < 2) { return new SampleTiming(ticks.Length, 0); }

        var usual = UsualInterval(ticks);
        if (usual <= 0) { return new SampleTiming(1, 0); }

        var first = ticks.Length - 1;
        while (first > 0 && !IsGap(ticks[first] - ticks[first - 1], usual)) { first--; }

        var count = ticks.Length - first;
        // The mean interval, not the usual one: the clock has steps of 100 ns, and 3518 Hz is not a whole
        // number of them.
        var rate = count < 2 ? 0 : (count - 1) * (double)TimeSpan.TicksPerSecond / (ticks[^1] - ticks[first]);
        return new SampleTiming(count, rate);
    }

    /// <summary>What is lost in all of <paramref name="ticks"/>, and not only since the newest gap.</summary>
    /// <remarks>
    /// The length of a gap tells how many samples did not come. Three things look like a gap and are none, and then
    /// the share is not known: a clock that goes back, a clock that jumps (a step that is longer than all the
    /// samples here, or than 10 s), and another rate (many equal steps with nothing between them). A
    /// shorter jump of the clock looks the same as lost samples.
    /// </remarks>
    public static SampleLoss ReadLoss(ReadOnlySpan<long> ticks)
    {
        if (ticks.Length < 3) { return default; }
        var usual = UsualInterval(ticks);
        if (usual <= 0) { return default; }

        var longest = Math.Min(usual * ticks.Length, LongestGapTicks);
        var (gaps, equalSteps, isKnown, missing) = (0, 0, true, 0.0);
        for (var i = 1; i < ticks.Length; i++)
        {
            var interval = ticks[i] - ticks[i - 1];
            if (!IsGap(interval, usual))
            {
                equalSteps = 0;
                continue;
            }

            gaps++;
            var isSameAsLast = equalSteps > 0 && Math.Abs(interval - (ticks[i - 1] - ticks[i - 2])) * 4 <= usual;
            equalSteps = isSameAsLast ? equalSteps + 1 : 1;
            isKnown &= interval > usual && interval <= longest && equalSteps < StepsOfAnotherRate;
            missing += Math.Round(interval / (double)usual) - 1;
        }

        return new SampleLoss(gaps, isKnown ? missing / (missing + ticks.Length) : null);
    }

    internal static bool IsGap(long interval, long usual) => interval * 2 > usual * 3 || interval * 2 <= usual;

    internal static long UsualInterval(ReadOnlySpan<long> ticks)
    {
        Span<long> intervals = stackalloc long[Math.Min(IntervalsRead, ticks.Length - 1)];
        for (var i = 0; i < intervals.Length; i++) { intervals[i] = ticks[^(i + 1)] - ticks[^(i + 2)]; }
        intervals.Sort();
        return intervals[intervals.Length / 2];
    }
}
