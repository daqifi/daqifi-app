namespace Daqifi.SignalLab.Analysis;

/// <summary>The frequency of a signal that repeats, from the times when it goes up through a level.</summary>
public static class CycleTiming
{
    /// <summary>
    /// The mean frequency in hertz, or NaN when the block has no two edges. The place of an edge is
    /// interpolated between two samples, so a few cycles are enough for an exact result.
    /// </summary>
    /// <remarks>
    /// With fewer than three samples in a cycle, some cycles have no sample past the hysteresis. The result
    /// would leave them out: 368 Hz for a sine of 450 Hz at 1 kHz. So that is NaN too.
    /// </remarks>
    public static double Frequency(ReadOnlySpan<double> seconds, ReadOnlySpan<double> values, double level, double hysteresis)
    {
        var detector = new TriggerDetector(TriggerKind.Rising, level, hysteresis);
        double first = double.NaN, last = double.NaN;
        var (edges, lastAt) = (0, 0);
        for (var at = detector.Find(values, 0); at >= 0; at = detector.Find(values, at + 1))
        {
            last = at == 0 ? seconds[0] : Crossing(seconds[at - 1], values[at - 1], seconds[at], values[at], level);
            if (edges == 0) { first = last; }
            else if (at - lastAt < 3) { return double.NaN; }
            lastAt = at;
            edges++;
        }

        return edges < 2 || last <= first ? double.NaN : (edges - 1) / (last - first);
    }

    /// <summary>When a straight line between two samples reaches <paramref name="level"/>.</summary>
    public static double Crossing(double beforeAt, double before, double afterAt, double after, double level)
    {
        if (after == before) { return afterAt; }
        return beforeAt + (afterAt - beforeAt) * Math.Clamp((level - before) / (after - before), 0, 1);
    }
}
