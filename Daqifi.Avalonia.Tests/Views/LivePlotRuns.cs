using Daqifi.Avalonia.Views;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The runs <see cref="LivePlot.DecimateRuns"/> finds, as a start index (inclusive) and an end
/// index (exclusive) each: the shape the tests used before the runs and the decimation became one
/// pass (#1016). Each sample gets a column of its own, so every finite sample is kept, and a run
/// ends after the last sample kept before the next figure starts.
/// </summary>
internal static class LivePlotRuns
{
    public static (int Start, int End)[] Of(double[] values, double[] times, int count, double maxGap)
    {
        var keys = Enumerable.Range(0, count).Select(i => (double)i).ToArray();
        var kept = new int[2 * count];
        var starts = new bool[2 * count];
        var n = LivePlot.DecimateRuns(values, times, keys, count, maxGap, 0, 0, 10, kept, starts);
        var runs = new List<(int Start, int End)>();
        for (var k = 0; k < n; k++)
        {
            if (starts[k]) { runs.Add((kept[k], kept[k] + 1)); }
            else { runs[^1] = (runs[^1].Start, kept[k] + 1); }
        }
        return [.. runs];
    }

    /// <summary>
    /// The decimation of one run with no gap: the samples at <paramref name="xs"/> (which must not
    /// go down). Returns the kept indices.
    /// </summary>
    public static int[] Decimate(double[] values, double[] xs)
    {
        var kept = new int[values.Length];
        var starts = new bool[values.Length];
        var times = new double[values.Length];
        var n = LivePlot.DecimateRuns(values, times, xs, values.Length, double.PositiveInfinity, 0, 0, 1, kept, starts);
        return kept.Take(n).ToArray();
    }

    /// <summary>
    /// The decimation before #1016, kept here as the reference: the x of each sample, the runs, and
    /// a floor of each x to find its column.
    /// </summary>
    public static (int Index, bool Start)[] Reference(double[] values, double[] times, int count,
        double maxGap, double tMin, double plotLeft, double scale)
    {
        var xs = new double[count];
        for (var i = 0; i < count; i++) { xs[i] = plotLeft + (times[i] - tMin) * scale; }
        var runs = new List<(int Start, int End)>();
        var start = -1;
        for (var i = 0; i < count; i++)
        {
            if (!double.IsFinite(values[i]))
            {
                if (start >= 0) { runs.Add((start, i)); }
                start = -1;
            }
            else if (start < 0) { start = i; }
            else if (times[i] - times[i - 1] > maxGap)
            {
                runs.Add((start, i));
                start = i;
            }
        }
        if (start >= 0) { runs.Add((start, count)); }

        var result = new List<(int, bool)>();
        foreach (var (runStart, end) in runs)
        {
            var first = true;
            var i = runStart;
            while (i < end)
            {
                var column = Math.Floor(xs[i] / 2);
                int low = i, high = i;
                for (i++; i < end && Math.Floor(xs[i] / 2) == column; i++)
                {
                    if (values[i] < values[low]) { low = i; }
                    if (values[i] > values[high]) { high = i; }
                }
                result.Add((Math.Min(low, high), first));
                first = false;
                if (low != high) { result.Add((Math.Max(low, high), false)); }
            }
        }
        return [.. result];
    }
}
