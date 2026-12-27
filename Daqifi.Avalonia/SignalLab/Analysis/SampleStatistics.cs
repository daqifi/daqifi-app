namespace Daqifi.SignalLab.Analysis;

/// <summary>The basic statistics of a block of samples.</summary>
/// <param name="Count">How many samples there are.</param>
/// <param name="Mean">The mean value, which is the DC part.</param>
/// <param name="Deviation">The standard deviation of the samples (divided by n − 1): the noise when the input is constant.</param>
/// <param name="Rms">The root of the mean square, with the DC part.</param>
/// <param name="Minimum">The smallest value.</param>
/// <param name="Maximum">The largest value.</param>
public readonly record struct SampleStatistics(int Count, double Mean, double Deviation, double Rms, double Minimum, double Maximum)
{
    public double PeakToPeak => Maximum - Minimum;

    /// <summary>The statistics of two blocks together, so a recording that does not fit in memory is read in blocks.</summary>
    public SampleStatistics With(SampleStatistics next)
    {
        if (Count == 0) { return next; }
        if (next.Count == 0) { return this; }
        double count = (double)Count + next.Count;
        var difference = next.Mean - Mean;
        var mean = Mean + difference * (next.Count / count);
        var squares = Deviation * Deviation * (Count - 1) + next.Deviation * next.Deviation * (next.Count - 1)
            + difference * difference * (Count / count) * next.Count;
        return new SampleStatistics(checked(Count + next.Count), mean, Math.Sqrt(squares / (count - 1)), Math.Sqrt(mean * mean + squares / count),
            Math.Min(Minimum, next.Minimum), Math.Max(Maximum, next.Maximum));
    }

    /// <summary>
    /// Reads <paramref name="values"/> in two passes. The second pass works with the differences from the
    /// mean, so a small noise on a large DC value keeps its digits.
    /// </summary>
    public static SampleStatistics Of(ReadOnlySpan<double> values)
    {
        if (values.IsEmpty) { return default; }
        double sum = 0, low = values[0], high = values[0];
        foreach (var value in values)
        {
            sum += value;
            if (value < low) { low = value; }
            if (value > high) { high = value; }
        }

        var mean = sum / values.Length;
        double squares = 0, rest = 0;
        foreach (var value in values)
        {
            var difference = value - mean;
            squares += difference * difference;
            rest += difference;
        }

        // The rest is what the rounding of the mean left over.
        mean += rest / values.Length;
        squares = Math.Max(0, squares - rest * rest / values.Length);
        var deviation = values.Length > 1 ? Math.Sqrt(squares / (values.Length - 1)) : 0;
        return new SampleStatistics(values.Length, mean, deviation, Math.Sqrt(mean * mean + squares / values.Length), low, high);
    }
}
