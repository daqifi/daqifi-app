using System.Globalization;
using OxyPlot;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Minimum, maximum, mean and peak-to-peak of one channel over the time range the Logged Data plot
/// shows. Pure arithmetic over a point list, so it can be tested without a plot or a database.
/// </summary>
/// <remarks>
/// <para><see cref="IsExact"/> says whether the points were every recorded sample in the range. When
/// they were not (a long session, where the plot holds only a sample of the recording and draws a
/// min/max-downsampled envelope of that), every value is an estimate: a short spike between two
/// plotted points is missed, and the mean of an envelope is biased. The text properties then carry a
/// leading "≈" so the view cannot present an estimate as a measurement.</para>
/// <para>The text properties carry <see cref="Unit"/>, in one fixed format per row (issue #862):
/// volts in mV when the row's largest value is below 1 V ("9.77 mV", 2 decimals), else in V
/// ("2.500 V", 3 decimals). Any other unit, or none (a channel whose scale expression was on), gets
/// the decimals that show the row's largest value to 4 significant digits. So the decimals are the
/// same in all four columns, and no value is written in scientific notation.</para>
/// <para>Non-finite values (NaN, ±Infinity) are skipped and counted in <see cref="NonFiniteCount"/>:
/// one of them would otherwise turn every statistic into NaN or Infinity.</para>
/// </remarks>
public sealed record VisibleRangeStats(int Count, double Min, double Max, double Mean, int NonFiniteCount, bool IsExact)
{
    /// <summary>No samples in the range.</summary>
    public static readonly VisibleRangeStats Empty = new(0, double.NaN, double.NaN, double.NaN, 0, IsExact: true);

    /// <summary>
    /// Not computed yet: a series has this until the first statistics arrive, and its cells stay
    /// empty, so they do not say "no samples" (<see cref="NO_VALUE"/>) while a session opens.
    /// </summary>
    public static readonly VisibleRangeStats Pending = Empty with { IsPending = true };

    /// <summary>The text shown for a statistic with no samples behind it.</summary>
    public const string NO_VALUE = "—";

    /// <summary>
    /// The unit of the values (<see cref="RecordedChannel.UnitOf"/>): <see cref="RecordedChannel.VOLTS"/>,
    /// another unit to write after each value, <see cref="RecordedChannel.DIGITAL_UNIT"/> or
    /// <see cref="DatabaseLogger.RAW_COUNTS_STATS_UNIT"/> (both written as a bare number), or null for
    /// no unit.
    /// </summary>
    public string? Unit { get; init; }

    /// <summary>True for <see cref="Pending"/>.</summary>
    public bool IsPending { get; init; }

    /// <summary>Spread of the range: <see cref="Max"/> − <see cref="Min"/>; NaN when it is empty.</summary>
    public double PeakToPeak => Max - Min;

    /// <summary>True when the range held at least one finite sample.</summary>
    public bool HasValues => Count > 0;

    public string MinText => Format(Min);

    public string MaxText => Format(Max);

    public string MeanText => Format(Mean);

    public string PeakToPeakText => Format(PeakToPeak);

    /// <summary>A sentence saying what the numbers were computed from, for a tooltip.</summary>
    public string SourceDescription
    {
        get
        {
            if (IsPending)
            {
                return "Computing the statistics of the visible range.";
            }

            var count = Count.ToString("N0", CultureInfo.CurrentCulture);
            var text = !HasValues
                ? "No samples in the visible range."
                : IsExact
                    ? $"Exact: computed from all {count} recorded samples in the visible range."
                    : $"Approximate: computed from the {count} plotted points in the visible range. " +
                      "This session is too long to hold every sample, so a short spike between " +
                      "plotted points can be missed and the mean is an estimate.";
            return NonFiniteCount > 0
                ? $"{text} {NonFiniteCount.ToString("N0", CultureInfo.CurrentCulture)} non-finite value(s) ignored."
                : text;
        }
    }

    /// <summary>
    /// Computes the statistics of the points whose X lies in [<paramref name="xMin"/>,
    /// <paramref name="xMax"/>]. The points need not be sorted.
    /// </summary>
    /// <param name="points">The channel's points (X in plot milliseconds, Y the recorded value).</param>
    /// <param name="xMin">Start of the visible range, inclusive.</param>
    /// <param name="xMax">End of the visible range, inclusive.</param>
    /// <param name="isExact">Whether <paramref name="points"/> holds every recorded sample of the channel.</param>
    public static VisibleRangeStats Compute(IReadOnlyList<DataPoint> points, double xMin, double xMax, bool isExact)
    {
        ArgumentNullException.ThrowIfNull(points);

        var count = 0;
        var nonFinite = 0;
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;

        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (!(point.X >= xMin && point.X <= xMax))
            {
                continue;
            }

            var y = point.Y;
            if (!double.IsFinite(y))
            {
                nonFinite++;
                continue;
            }

            count++;
            if (y < min)
            {
                min = y;
            }

            if (y > max)
            {
                max = y;
            }
        }

        return count == 0
            ? Empty with { NonFiniteCount = nonFinite, IsExact = isExact }
            : new VisibleRangeStats(count, min, max, CompensatedMean(points, xMin, xMax, count, Math.Max(-min, max)), nonFinite, isExact);
    }

    /// <summary>
    /// The mean of the finite values in range, as a second pass once the count and the largest
    /// magnitude are known. A plain running sum gets two kinds of reading wrong: values that cancel
    /// ([1e16, 1, -1e16] summed to 0, not 1) and values whose sum overflows (two readings of 1e308
    /// summed to infinity). So every value is scaled by a power of two chosen to keep the sum finite
    /// (exact, unlike any other factor) and added with Neumaier's compensated summation.
    /// </summary>
    private static double CompensatedMean(IReadOnlyList<DataPoint> points, double xMin, double xMax, int count, double maxMagnitude)
    {
        // |sum| <= count * maxMagnitude < 2^(ILogB(count) + 1 + ILogB(maxMagnitude) + 1); keep that
        // below 2^1000 so neither the sum nor its compensation term can reach double's 2^1024 limit.
        var sumExponent = Math.ILogB(count) + Math.ILogB(maxMagnitude) + 2;
        var scale = maxMagnitude == 0 || sumExponent <= 1000 ? 0 : 1000 - sumExponent;

        var sum = 0.0;
        var compensation = 0.0;
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (!(point.X >= xMin && point.X <= xMax) || !double.IsFinite(point.Y))
            {
                continue;
            }

            var y = Math.ScaleB(point.Y, scale);
            var total = sum + y;
            compensation += Math.Abs(sum) >= Math.Abs(y) ? (sum - total) + y : (y - total) + sum;
            sum = total;
        }

        return Math.ScaleB((sum + compensation) / count, -scale);
    }

    private string Format(double value)
    {
        if (IsPending)
        {
            return string.Empty;
        }

        if (!HasValues || !double.IsFinite(value))
        {
            return NO_VALUE;
        }

        // The row's largest magnitude picks the prefix and the decimals, so a row reads in one
        // format. |Mean| is never above it; a peak-to-peak that overflowed is shown as NO_VALUE.
        var largest = Math.Max(Math.Max(Math.Abs(Min), Math.Abs(Max)), double.IsFinite(PeakToPeak) ? PeakToPeak : 0);
        var text = Text(value, largest, Unit);
        return IsExact ? text : "≈" + text;
    }

    /// <summary><paramref name="value"/> in the format of a row whose largest value is <paramref name="largest"/>.</summary>
    internal static string Text(double value, double largest, string? unit) => unit switch
    {
        RecordedChannel.VOLTS when largest < 1 => Fixed(value * 1000, 2) + " mV",
        RecordedChannel.VOLTS => Fixed(value, 3) + " V",
        null or RecordedChannel.DIGITAL_UNIT or DatabaseLogger.RAW_COUNTS_STATS_UNIT => Fixed(value, DecimalsFor(largest)),
        _ => Fixed(value, DecimalsFor(largest)) + " " + unit
    };

    /// <summary>The decimals that show <paramref name="largest"/> to 4 significant digits, from 0 to 6.</summary>
    private static int DecimalsFor(double largest) =>
        largest == 0 ? 3 : Math.Clamp(3 - (int)Math.Floor(Math.Log10(largest)), 0, 6);

    /// <summary>
    /// <paramref name="value"/> in fixed notation. A small negative value that rounds to zero is
    /// written as zero, not "-0.00", which would show a sign with no value behind it.
    /// </summary>
    private static string Fixed(double value, int decimals)
    {
        var format = "F" + decimals.ToString(CultureInfo.InvariantCulture);
        var text = value.ToString(format, CultureInfo.CurrentCulture);
        return text.Any(c => c is >= '1' and <= '9') ? text : 0.0.ToString(format, CultureInfo.CurrentCulture);
    }
}
