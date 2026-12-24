namespace Daqifi.SignalLab.Analysis;

/// <summary>What the times of a block of samples say: the rate, and the part at the end with no gap.</summary>
/// <param name="UniformCount">How many of the newest samples are at equal intervals.</param>
/// <param name="RateHz">Their rate, or 0 when there are too few samples to know.</param>
public readonly record struct SampleTiming(int UniformCount, double RateHz)
{
    /// <summary>The intervals that the usual interval is taken from.</summary>
    private const int IntervalsRead = 63;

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

    /// <summary>How many gaps there are in all of <paramref name="ticks"/>, and not only the newest one.</summary>
    public static int CountGaps(ReadOnlySpan<long> ticks)
    {
        if (ticks.Length < 3) { return 0; }
        var usual = UsualInterval(ticks);
        if (usual <= 0) { return 0; }
        var gaps = 0;
        for (var i = 1; i < ticks.Length; i++) { gaps += IsGap(ticks[i] - ticks[i - 1], usual) ? 1 : 0; }
        return gaps;
    }

    private static bool IsGap(long interval, long usual) => interval * 2 > usual * 3 || interval * 2 <= usual;

    private static long UsualInterval(ReadOnlySpan<long> ticks)
    {
        Span<long> intervals = stackalloc long[Math.Min(IntervalsRead, ticks.Length - 1)];
        for (var i = 0; i < intervals.Length; i++) { intervals[i] = ticks[^(i + 1)] - ticks[^(i + 2)]; }
        intervals.Sort();
        return intervals[intervals.Length / 2];
    }
}
