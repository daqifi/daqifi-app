using OxyPlot;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The sum and the number of the samples of one channel in one short part of a session, for the mean of
/// any range of parts. The sum is a compensated one (Neumaier) of scaled values, for the reasons that
/// <see cref="VisibleRangeStats"/> gives: readings that cancel, and readings whose sum overflows.
/// </summary>
internal struct PartMean
{
    // A power of two, so the scaled value is exact. The sum of 2^40 readings of any size is then finite.
    private const double SCALE = 1.0 / (1L << 60);

    private double _sum;
    private double _compensation;

    /// <summary>The time of the first sample and of the last one.</summary>
    public double FirstX { get; private set; }
    public double LastX { get; private set; }

    public int Count { get; private set; }

    /// <summary>Adds the next sample, in time order. Skips a value that is not finite, as the statistics do.</summary>
    public void Add(DataPoint point)
    {
        if (!double.IsFinite(point.Y)) { return; }

        if (Count++ == 0) { FirstX = point.X; }
        LastX = point.X;
        AddTo(ref _sum, ref _compensation, point.Y * SCALE);
    }

    /// <summary>
    /// The mean of the samples in the parts that are completely between <paramref name="xMin"/> and
    /// <paramref name="xMax"/>, or null when there is none. A part that is only partly there does not
    /// count: a pulse outside the range must not change the mean of the range.
    /// </summary>
    public static double? Over(List<PartMean> parts, double xMin, double xMax)
    {
        var sum = 0.0;
        var compensation = 0.0;
        long count = 0;
        foreach (var part in parts)
        {
            if (part.FirstX < xMin || part.LastX > xMax) { continue; }

            count += part.Count;
            AddTo(ref sum, ref compensation, part._sum);
            AddTo(ref sum, ref compensation, part._compensation);
        }

        return count == 0 ? null : (sum + compensation) / count / SCALE;
    }

    private static void AddTo(ref double sum, ref double compensation, double value)
    {
        var total = sum + value;
        compensation += Math.Abs(sum) >= Math.Abs(value) ? (sum - total) + value : (value - total) + sum;
        sum = total;
    }
}
