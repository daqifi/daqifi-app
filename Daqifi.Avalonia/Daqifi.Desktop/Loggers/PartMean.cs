using OxyPlot;

namespace Daqifi.Desktop.Logger;

/// <summary>The mean of the samples of one channel in one short part of a session, and how many they are.</summary>
internal struct PartMean
{
    private double _firstX;
    private double _lastX;
    private double _mean;

    public int Count { get; private set; }

    /// <summary>Adds the next sample, in time order. Skips a value that is not finite, as the statistics do.</summary>
    public void Add(DataPoint point)
    {
        if (!double.IsFinite(point.Y)) { return; }

        if (Count++ == 0) { _firstX = point.X; }
        _lastX = point.X;
        // Not a sum: that can overflow, and it loses digits as it grows.
        _mean += (point.Y - _mean) / Count;
    }

    /// <summary>
    /// The mean of all samples from <paramref name="xMin"/> to <paramref name="xMax"/>, or null when no
    /// part is there. A part at an edge counts when its middle is in the range.
    /// </summary>
    public static double? Over(List<PartMean> parts, double xMin, double xMax)
    {
        var mean = 0.0;
        long count = 0;
        foreach (var part in parts)
        {
            var middle = (part._firstX + part._lastX) / 2;
            if (middle < xMin || middle > xMax) { continue; }

            count += part.Count;
            mean += (part._mean - mean) * part.Count / count;
        }

        return count == 0 ? null : mean;
    }
}
