using Daqifi.Desktop.Helpers;
using OxyPlot;

namespace Daqifi.Desktop.Logger;

/// <summary>The points that a plot of a recording draws of a line, for the range that shows.</summary>
internal static class MinMaxVisible
{
    /// <summary>
    /// Fills <paramref name="line"/> with the visible part of <paramref name="points"/>, in at most about two points
    /// for each of <paramref name="buckets"/>. The point next to the range at each end, which the line needs, stays
    /// out of the buckets: it could hide a lower pulse that is in the range.
    /// </summary>
    internal static void Reduce(List<DataPoint> line, List<DataPoint> points, bool holdsValue, double from, double to, int buckets)
    {
        line.Clear();
        var (start, end) = MinMaxDownsampler.FindVisibleRange(points, from, to);
        if (end - start <= buckets * 2)
        {
            line.AddRange(points.GetRange(start, end - start));
            return;
        }

        line.Add(points[start]);
        line.AddRange(MinMaxDownsampler.Downsample(points, start + 1, end - 1, buckets - 1, holdsValue));
        line.Add(points[end - 1]);
    }
}
