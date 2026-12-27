using System.Buffers;
using OxyPlot;

namespace Daqifi.SignalLab.Analysis;

/// <summary>What one signal does between two times.</summary>
/// <param name="ValueA">The value of the sample nearest to the first time, or NaN where the signal has none.</param>
/// <param name="ValueB">The same for the second time.</param>
/// <param name="Between">The statistics of the samples from the first time to the second, with both ends.</param>
public readonly record struct CursorMeasurement(double ValueA, double ValueB, SampleStatistics Between)
{
    /// <summary>How much the value rises from the first time to the second.</summary>
    public double Delta => ValueB - ValueA;

    /// <summary>
    /// Measures <paramref name="points"/>, which are in the order of their time. A point that is NaN is a
    /// break in the line. The two times can come in any order: A stays A.
    /// </summary>
    public static CursorMeasurement Of(ReadOnlySpan<DataPoint> points, double a, double b)
    {
        var from = FirstAt(points, Math.Min(a, b));
        var to = FirstAfter(points, Math.Max(a, b));
        var values = ArrayPool<double>.Shared.Rent(Math.Max(1, to - from));
        try
        {
            var count = 0;
            for (var i = from; i < to; i++)
            {
                if (double.IsFinite(points[i].X) && double.IsFinite(points[i].Y)) { values[count++] = points[i].Y; }
            }

            return new CursorMeasurement(ValueAt(points, a), ValueAt(points, b), SampleStatistics.Of(values.AsSpan(0, count)));
        }
        finally
        {
            ArrayPool<double>.Shared.Return(values);
        }
    }

    /// <summary>The place of the sample nearest to <paramref name="x"/>, or -1 where the signal has none near.</summary>
    public static int Nearest(ReadOnlySpan<DataPoint> points, double x)
    {
        var after = FirstAt(points, x);
        while (after < points.Length && double.IsNaN(points[after].X)) { after++; }
        var before = after - 1;
        while (before >= 0 && double.IsNaN(points[before].X)) { before--; }
        var hasAfter = after < points.Length;
        if (before < 0 && !hasAfter) { return -1; }

        var isBroken = before < 0 || !hasAfter || after - before > 1;
        var nearest = before < 0 || (hasAfter && points[after].X - x <= x - points[before].X) ? after : before;
        // Between two samples the nearest one is the value. Past an end, or in a break, only a sample that
        // is as near as two samples are to each other: a signal that stopped has no value now.
        return !isBroken || Math.Abs(points[nearest].X - x) <= Interval(points, nearest) ? nearest : -1;
    }

    /// <summary>
    /// The place of the sample that is <paramref name="samples"/> after the one nearest to <paramref name="x"/>,
    /// or before it when the number is negative. It stops at the last sample there. A break in the line is not
    /// a sample: the step goes over it, and out of it. Returns -1 when there is no sample on that side.
    /// </summary>
    public static int Step(ReadOnlySpan<DataPoint> points, double x, int samples)
    {
        var direction = Math.Sign(samples);
        var to = Nearest(points, x);
        var after = to >= 0 ? to : FirstAt(points, x);
        for (var at = to < 0 && direction > 0 ? after : after + direction; at >= 0 && at < points.Length && samples != 0; at += direction)
        {
            if (double.IsNaN(points[at].X)) { continue; }
            to = at;
            samples -= direction;
        }

        return to;
    }

    private static double ValueAt(ReadOnlySpan<DataPoint> points, double x) => Nearest(points, x) is >= 0 and var at ? points[at].Y : double.NaN;

    private static double Interval(ReadOnlySpan<DataPoint> points, int at)
    {
        if (at > 0 && points[at].X - points[at - 1].X is >= 0 and var before) { return before; }
        return at + 1 < points.Length && points[at + 1].X - points[at].X is >= 0 and var after ? after : 0;
    }

    private static int FirstAt(ReadOnlySpan<DataPoint> points, double x) => First(points, x, orEqual: true);

    private static int FirstAfter(ReadOnlySpan<DataPoint> points, double x) => First(points, x, orEqual: false);

    /// <summary>The first point that is at or after <paramref name="x"/>. Of a million points it reads about 20.</summary>
    private static int First(ReadOnlySpan<DataPoint> points, double x, bool orEqual)
    {
        var (low, high) = (0, points.Length);
        while (low < high)
        {
            var middle = (low + high) / 2;
            var at = middle;
            while (at > low && double.IsNaN(points[at].X)) { at--; }
            if (double.IsNaN(points[at].X)) { low = middle + 1; }
            else if (orEqual ? points[at].X >= x : points[at].X > x) { high = at; }
            else { low = middle + 1; }
        }

        return low;
    }
}
