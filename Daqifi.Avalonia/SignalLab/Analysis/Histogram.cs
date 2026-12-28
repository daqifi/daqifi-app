namespace Daqifi.SignalLab.Analysis;

/// <summary>How often each value occurs in a block of samples.</summary>
/// <remarks>
/// A converter gives steps, not a continuous line. When the bins do not agree with the steps, some bins
/// hold two steps and some hold three, and the picture shows a comb that is not in the signal. So the
/// width of a bin is a whole number of steps when the samples have steps.
/// </remarks>
public sealed class Histogram
{
    private const int LeastBins = 12;
    private const int MostBins = 120;

    /// <summary>The samples that the step is searched in.</summary>
    private const int StepSamples = 1024;

    private Histogram(double low, double binWidth, double step, int[] counts, SampleStatistics statistics)
    {
        Low = low;
        BinWidth = binWidth;
        Step = step;
        Counts = counts;
        Statistics = statistics;
    }

    /// <summary>The lower edge of the first bin.</summary>
    public double Low { get; }

    public double High => Low + BinWidth * Counts.Count;

    public double BinWidth { get; }

    /// <summary>The step between two values of the converter, or 0 when the samples show none.</summary>
    public double Step { get; }

    public IReadOnlyList<int> Counts { get; }

    public SampleStatistics Statistics { get; }

    /// <summary>The part of all samples in <paramref name="bin"/>, from 0 to 1.</summary>
    public double Share(int bin) => (double)Counts[bin] / Statistics.Count;

    /// <summary>The lower edge of <paramref name="bin"/>.</summary>
    public double EdgeOf(int bin) => Low + bin * BinWidth;

    /// <param name="values">The samples. With one that is not a number there is no histogram.</param>
    /// <param name="last">The histogram before this one. Its bin width stays while it still fits, so the picture does not jump.</param>
    public static Histogram? Build(ReadOnlySpan<double> values, Histogram? last = null)
    {
        var statistics = SampleStatistics.Of(values);
        if (statistics.Count == 0 || !double.IsFinite(statistics.Mean) || !double.IsFinite(statistics.PeakToPeak)) { return null; }

        var step = FindStep(values, statistics.PeakToPeak);
        // The rule of Rice for the number of bins.
        var wanted = statistics.PeakToPeak / Math.Clamp(2 * Math.Cbrt(statistics.Count), LeastBins, MostBins);
        var width = WidthFor(wanted, step, statistics);
        if (last is not null && last.Step == step && last.BinWidth > wanted / 2 && last.BinWidth < wanted * 2.5) { width = last.BinWidth; }

        // The edges are at multiples of the width, so they stay when the smallest value changes. With a
        // step, a value of the converter is in the middle of its part of the bin and not on an edge.
        var origin = step > 0 ? statistics.Minimum - Math.Round(statistics.Minimum / step) * step - step / 2 : 0;
        var first = Math.Floor((statistics.Minimum - origin) / width + 1e-9);
        var low = origin + first * width;
        var bins = Math.Max(1, (int)Math.Floor((statistics.Maximum - low) / width + 1e-9) + 1);
        var counts = new int[bins];
        foreach (var value in values) { counts[Math.Clamp((int)((value - low) / width + 1e-9), 0, bins - 1)]++; }
        return new Histogram(low, width, step, counts, statistics);
    }

    private static double WidthFor(double wanted, double step, SampleStatistics statistics)
    {
        if (step > 0) { return step * Math.Max(1, Math.Ceiling(wanted / step - 1e-9)); }
        if (wanted > 0) { return AxisScale.Step(wanted, 1); }
        // All samples are equal: one bar, narrow next to its value.
        return statistics.Mean == 0 ? 1e-3 : AxisScale.Step(Math.Abs(statistics.Mean) / 1000, 1);
    }

    /// <summary>The largest number that all differences between the samples are a multiple of, or 0.</summary>
    internal static double FindStep(ReadOnlySpan<double> values, double span)
    {
        if (!(span > 0)) { return 0; }
        Span<double> some = stackalloc double[Math.Min(StepSamples, values.Length)];
        values[^some.Length..].CopyTo(some);
        some.Sort();
        // The digits that a difference of two samples has lost, with some room.
        var error = 1e-12 * Math.Max(Math.Abs(some[0]), Math.Abs(some[^1])) + 1e-9 * span;
        var step = 0.0;
        for (var i = 1; i < some.Length; i++)
        {
            var difference = some[i] - some[i - 1];
            if (difference <= error) { continue; }
            step = step == 0 ? difference : CommonDivisor(step, difference, error);
            // 65,536 steps are more than the converter of any board has: the values are continuous. A step that
            // is close to the error is only the error: continuous values next to a very large one have it.
            if (step < Math.Max(span / 65536, 10 * error)) { return 0; }
        }

        return step;
    }

    private static double CommonDivisor(double a, double b, double error)
    {
        while (b > error)
        {
            var rest = a - b * Math.Floor(a / b);
            // Almost a whole number of times is a whole number of times.
            if (b - rest <= error) { rest = 0; }
            (a, b) = (b, rest);
        }

        return a;
    }
}
