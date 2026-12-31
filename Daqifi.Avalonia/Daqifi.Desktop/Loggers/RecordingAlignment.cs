using OxyPlot;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Finds the time shift that puts one recording on top of another. It looks for the place where the two have the same
/// shape: a channel that has another level or another height now does not matter, and a constant one says nothing.
/// Pure arithmetic over point lists.
/// </summary>
// Downstream-only: no upstream counterpart.
internal static class RecordingAlignment
{
    /// <summary>The same channel in both. The points have the time of their own recording and are sorted. An
    /// undefined point is a break: the recording has nothing between the points next to it.</summary>
    /// <param name="HoldsValue">A digital channel: it keeps its value up to the next point.</param>
    internal readonly record struct Pair(IReadOnlyList<DataPoint> Open, IReadOnlyList<DataPoint> Other, bool HoldsValue = false);

    /// <summary>A result: the milliseconds to add to the time of the other recording, and how exact that is.</summary>
    /// <param name="Around">The time on each side whose mean the search took away, or 0 when it compared the plain values.</param>
    internal readonly record struct Place(double Shift, double Step, double Around);

    /// <summary>The steps that the range of the open recording is cut into, and the most for the whole of the other one.</summary>
    private const int STEPS = 512;
    private const int MOST_STEPS = 16_384;

    /// <summary>How much finer the second search is, which looks only next to the result of the first one.</summary>
    private const int FINER = 16;

    /// <summary>The fewest steps of the range that a shape can be told from.</summary>
    private const int LEAST_STEPS = 16;

    /// <summary>
    /// First, only what is quicker than this part of the range counts, on each side. Without that, a slow curve that has
    /// nothing to do with the event, for example the temperature of the room, pulls the result to its own place.
    /// </summary>
    private const int QUICK_PART = 32;

    /// <summary>The least correlation that counts as the same shape, of at most 1.</summary>
    private const double LEAST_MATCH = 0.6;

    /// <summary>A signal that repeats fits at many places. Of those that fit about as well, the one with the smallest shift is right.</summary>
    private const double AS_GOOD = 0.98;

    /// <summary>The shortest range of the open recording that <see cref="Find"/> can look for.</summary>
    /// <param name="span">The length of the other recording.</param>
    /// <param name="part">The time between two points of it: 0 when it has every sample.</param>
    internal static double ShortestRange(double span, double part) => LEAST_STEPS * Math.Max(span / MOST_STEPS, part);

    /// <summary>
    /// The place of the other recording that fits the open one from <paramref name="from"/> to <paramref name="to"/>.
    /// Null when none fits.
    /// </summary>
    /// <param name="part">As in <see cref="ShortestRange"/>.</param>
    internal static Place? Find(
        IReadOnlyList<Pair> pairs, double from, double to, double part = 0, CancellationToken token = default)
    {
        var used = Used(pairs);
        if (used.Count == 0) { return null; }
        var start = used.Min(pair => pair.Other[0].X);
        var end = used.Max(pair => pair.Other[^1].X);
        if (!(to > from) || !(end > start) || to - from < ShortestRange(end - start, part)) { return null; }
        var step = Math.Max((to - from) / STEPS, Math.Max((end - start) / MOST_STEPS, part));

        // Each shift with at least a half of the shorter one of the two in common.
        var overlap = Math.Min(to - from, end - start) / 2;
        var around = Math.Max(1, Math.Floor((to - from) / step / QUICK_PART)) * step;
        return Search(used, from, to, step, around, from - end + overlap, to - start - overlap, isWhole: true, token)
            ?? Search(used, from, to, step, 0, from - end + overlap, to - start - overlap, isWhole: true, token);
    }

    /// <summary>
    /// Two finer searches next to a result of <see cref="Find"/>, for which the other recording can have more points.
    /// Where the finer one finds nothing, for example because of noise, the one before stays.
    /// </summary>
    internal static Place Refine(
        IReadOnlyList<Pair> pairs, double from, double to, Place near, CancellationToken token = default)
    {
        var used = Used(pairs);
        for (var i = 0; i < 2 && used.Count > 0; i++)
        {
            if (Search(used, from, to, near.Step / FINER, near.Around, near.Shift - 2 * near.Step, near.Shift + 2 * near.Step, isWhole: false, token) is not { } finer) { break; }
            near = finer;
        }

        return near;
    }

    private static List<Pair> Used(IReadOnlyList<Pair> pairs) =>
        [.. pairs.Where(pair => pair.Open.Count > 1 && pair.Other.Count > 1)];

    /// <param name="isWhole">All shifts are searched. When all of them fit, as with two ramps, none is right.</param>
    private static Place? Search(
        List<Pair> pairs, double from, double to, double step, double around, double lowest, double highest, bool isWhole, CancellationToken token)
    {
        var count = (int)((to - from) / step) + 1;
        var shifts = Math.Max(1, (int)Math.Round((highest - lowest) / step) + 1);
        // At the shift lowest + s * step, the open recording at from + i * step meets the other one at otherFrom + (i - s) * step.
        // The other one is sampled for all of them once, so its index is i - s + shifts - 1.
        var otherFrom = from - lowest - (shifts - 1) * step;
        var side = (int)Math.Round(around / step);
        var open = pairs.ConvertAll(pair => Quick(Normalized(pair.Open, pair.HoldsValue, from, step, count), side));
        var other = pairs.ConvertAll(pair => Quick(Normalized(pair.Other, pair.HoldsValue, otherFrom, step, count + shifts - 1), side));
        var least = Math.Min(open.Max(Known), other.Max(Known)) / 2;

        var match = new double[shifts];
        Parallel.For(0, shifts, new ParallelOptions { CancellationToken = token }, s =>
            match[s] = Match(open, other, shifts - 1 - s, least));

        var best = match.Max();
        if (!(best >= LEAST_MATCH)) { return null; }
        if (isWhole && !match.Any(value => double.IsFinite(value) && value < best * AS_GOOD)) { return null; }
        var at = Top(match, best, s => Math.Abs(lowest + s * step));
        return new(lowest + (at + Vertex(match, at)) * step, step, around);

        static int Known(double[] values) => values.Count(double.IsFinite);
    }

    /// <summary>The top of the peak with the smallest shift, of the peaks that are about as high as the best one.</summary>
    private static int Top(double[] match, double best, Func<int, double> size)
    {
        var nearest = Enumerable.Range(0, match.Length).Where(s => match[s] >= best * AS_GOOD).MinBy(size);
        var (first, last) = (nearest, nearest);
        while (first > 0 && match[first - 1] >= best * AS_GOOD) { first--; }
        while (last < match.Length - 1 && match[last + 1] >= best * AS_GOOD) { last++; }
        // On a flat top only rounding makes a difference.
        var top = match[first..(last + 1)].Max() - 1e-9;
        return Enumerable.Range(first, last - first + 1).Where(s => match[s] >= top).MinBy(size);
    }

    /// <summary>The place of the top between two steps, from the parabola through the match and its neighbours.</summary>
    private static double Vertex(double[] match, int at)
    {
        if (at == 0 || at == match.Length - 1) { return 0; }
        var (left, top, right) = (match[at - 1], match[at], match[at + 1]);
        var curve = left - 2 * top + right;
        return double.IsFinite(curve) && curve < -1e-9 ? Math.Clamp((left - right) / curve / 2, -0.5, 0.5) : 0;
    }

    /// <summary>
    /// The correlation of all channels together, from -1 to 1. Minus infinity with too little in common. Each part without
    /// a break counts against its own mean: another level after a gap does not say when it changed.
    /// </summary>
    private static double Match(List<double[]> open, List<double[]> other, int offset, int least)
    {
        double both = 0, openSquares = 0, otherSquares = 0;
        var most = 0;
        for (var channel = 0; channel < open.Count; channel++)
        {
            var a = open[channel];
            var b = other[channel];
            int n = 0, known = 0;
            double sumA = 0, sumB = 0, sumAa = 0, sumBb = 0, sumAb = 0;
            double channelBoth = 0, channelOpen = 0, channelOther = 0;
            for (var i = 0; i <= a.Length; i++)
            {
                var (x, y) = i < a.Length ? (a[i], b[i + offset]) : (double.NaN, double.NaN);
                var product = x * y;
                if (double.IsNaN(product))
                {
                    if (n == 0) { continue; }
                    known += n;
                    channelBoth += sumAb - sumA * sumB / n;
                    channelOpen += sumAa - sumA * sumA / n;
                    channelOther += sumBb - sumB * sumB / n;
                    n = 0;
                    sumA = sumB = sumAa = sumBb = sumAb = 0;
                    continue;
                }

                n++;
                sumA += x;
                sumB += y;
                sumAa += x * x;
                sumBb += y * y;
                sumAb += product;
            }

            if (known < least || known == 0) { continue; }
            most = Math.Max(most, known);
            both += channelBoth;
            openSquares += channelOpen;
            otherSquares += channelOther;
        }

        // Next to nothing left of a channel means that it is constant there, but for rounding.
        return most == 0 || openSquares < 1e-6 * most || otherSquares < 1e-6 * most ? double.NegativeInfinity : both / Math.Sqrt(openSquares * otherSquares);
    }

    /// <summary>
    /// The channel at <paramref name="count"/> times, with the mean 0 and the size 1, so that a channel of 5 V does not
    /// drown one of 5 mV. Not a number where the recording has nothing. A constant channel is 0.
    /// </summary>
    private static double[] Normalized(IReadOnlyList<DataPoint> withBreaks, bool holdsValue, double from, double step, int count)
    {
        var points = new List<DataPoint>(withBreaks.Count);
        // The points that a break is before.
        var afterBreak = new HashSet<int>();
        foreach (var point in withBreaks)
        {
            if (point.IsDefined()) { points.Add(point); }
            else { afterBreak.Add(points.Count); }
        }

        var values = new double[count];
        // The mean time of the points of each step, which is not its middle.
        var times = new double[count];
        var next = 0;
        for (var i = 0; i < count; i++)
        {
            var x = from + i * step;
            // The mean of the points in this step, or with none the line between the two next to it.
            double sum = 0, sumX = 0;
            var n = 0;
            while (next < points.Count && points[next].X < x + step / 2)
            {
                if (points[next].X >= x - step / 2 && double.IsFinite(points[next].Y))
                {
                    sum += points[next].Y;
                    sumX += points[next].X - x;
                    n++;
                }

                next++;
            }

            times[i] = n > 1 ? x + sumX / n : x;
            values[i] = n > 1 ? sum / n : Between(points, afterBreak, holdsValue, next, x);
        }

        if (!holdsValue) { values = AtTheMiddle(values, times, from, step); }
        var known = values.Where(double.IsFinite).ToList();
        if (known.Count == 0) { return values; }
        var mean = known.Average();
        var size = Math.Sqrt(known.Average(value => (value - mean) * (value - mean)));
        var scale = size > 1e-9 * Math.Max(1, Math.Abs(mean)) ? 1 / size : 0;
        for (var i = 0; i < count; i++) { values[i] = (values[i] - mean) * scale; }
        return values;
    }

    /// <summary>
    /// Moves each mean along the slope to the middle of its step. Without that, a slow curve has a ripple from the number
    /// of points in each step, which is in both recordings and gives a wrong shift.
    /// </summary>
    private static double[] AtTheMiddle(double[] values, double[] times, double from, double step)
    {
        var moved = new double[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            var left = i > 0 && double.IsFinite(values[i - 1]) ? i - 1 : i;
            var right = i < values.Length - 1 && double.IsFinite(values[i + 1]) ? i + 1 : i;
            var slope = right > left ? (values[right] - values[left]) / (times[right] - times[left]) : 0;
            moved[i] = values[i] + slope * (from + i * step - times[i]);
        }

        return moved;
    }

    /// <summary>Takes away the mean of the values up to <paramref name="side"/> next to each. Not a number where one is missing.</summary>
    private static double[] Quick(double[] values, int side)
    {
        if (side == 0) { return values; }
        var width = 2 * side + 1;
        var quick = new double[values.Length];
        Array.Fill(quick, double.NaN);
        double sum = 0;
        var known = 0;
        for (var i = 0; i < values.Length; i++)
        {
            if (double.IsFinite(values[i])) { sum += values[i]; known++; }
            if (i >= width && double.IsFinite(values[i - width])) { sum -= values[i - width]; known--; }
            if (known == width) { quick[i - side] = values[i - side] - sum / width; }
        }

        return quick;
    }

    /// <param name="next">An index near <paramref name="x"/>: the first point after its step.</param>
    private static double Between(List<DataPoint> points, HashSet<int> afterBreak, bool holdsValue, int next, double x)
    {
        var right = next;
        while (right > 0 && points[right - 1].X >= x) { right--; }
        if (right == points.Count) { return double.NaN; }
        if (points[right].X == x) { return points[right].Y; }
        if (right == 0 || afterBreak.Contains(right)) { return double.NaN; }
        var (a, b) = (points[right - 1], points[right]);
        return holdsValue ? a.Y : a.Y + (b.Y - a.Y) * ((x - a.X) / (b.X - a.X));
    }
}
