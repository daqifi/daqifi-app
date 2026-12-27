namespace Daqifi.SignalLab.Analysis;

/// <summary>The samples of one column of pixels, for a trace with many more samples than pixels.</summary>
public static class Columns
{
    /// <summary>
    /// The first sample after <paramref name="first"/> that is at <paramref name="to"/> or later, or the length. The steps
    /// double, so it reads some samples of a column and not all.
    /// </summary>
    /// <param name="seconds">The times, which rise.</param>
    public static int EndOf(ReadOnlySpan<double> seconds, int first, double to)
    {
        var (low, step) = (first + 1, 1);
        while (low + step < seconds.Length && seconds[low + step] < to)
        {
            low += step;
            step *= 2;
        }

        var high = Math.Min(seconds.Length, low + step);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (seconds[middle] < to) { low = middle + 1; }
            else { high = middle; }
        }

        return Math.Min(low, seconds.Length);
    }

    /// <summary>Where the lowest and the highest sample are from <paramref name="first"/> to before <paramref name="end"/>.</summary>
    public static (int Lowest, int Highest) Extremes(ReadOnlySpan<double> values, int first, int end)
    {
        var (lowest, highest) = (first, first);
        var (low, high) = (values[first], values[first]);
        for (var i = first + 1; i < end; i++)
        {
            var value = values[i];
            if (value < low) { (low, lowest) = (value, i); }
            else if (value > high) { (high, highest) = (value, i); }
        }

        return (lowest, highest);
    }
}
