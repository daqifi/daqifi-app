using System.Globalization;
using Daqifi.Desktop.Logger;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The arithmetic behind the Logged Data "visible range" statistics strip. A validation engineer reads
/// a pass/fail limit off these numbers, so a wrong one is worse than none.
/// </summary>
public class VisibleRangeStatsTests
{
    private static DataPoint[] Points(params (double x, double y)[] points) =>
        [.. points.Select(p => new DataPoint(p.x, p.y))];

    [Fact]
    public void Known_points_give_min_max_mean_and_peak_to_peak()
    {
        var stats = VisibleRangeStats.Compute(
            Points((0, 2), (1, -1), (2, 5), (3, 2)), xMin: 0, xMax: 3, isExact: true);

        Assert.Equal(4, stats.Count);
        Assert.Equal(-1, stats.Min);
        Assert.Equal(5, stats.Max);
        Assert.Equal(2, stats.Mean);
        Assert.Equal(6, stats.PeakToPeak);
        Assert.True(stats.IsExact);
    }

    [Fact]
    public void Only_points_inside_the_range_count_and_its_ends_are_inclusive()
    {
        // 100 and -100 lie just outside the window; 1 and 3 sit exactly on its ends.
        var stats = VisibleRangeStats.Compute(
            Points((9.999, 100), (10, 1), (15, 2), (20, 3), (20.001, -100)), xMin: 10, xMax: 20, isExact: true);

        Assert.Equal(3, stats.Count);
        Assert.Equal(1, stats.Min);
        Assert.Equal(3, stats.Max);
        Assert.Equal(2, stats.Mean);
    }

    [Fact]
    public void Unsorted_points_are_handled()
    {
        var stats = VisibleRangeStats.Compute(
            Points((5, 4), (1, 8), (3, 0), (50, 99)), xMin: 0, xMax: 10, isExact: true);

        Assert.Equal(3, stats.Count);
        Assert.Equal(0, stats.Min);
        Assert.Equal(8, stats.Max);
        Assert.Equal(4, stats.Mean);
    }

    [Fact]
    public void An_empty_range_has_no_values_and_shows_dashes()
    {
        var stats = VisibleRangeStats.Compute(Points((0, 1), (1, 2)), xMin: 5, xMax: 6, isExact: true);

        Assert.False(stats.HasValues);
        Assert.Equal(0, stats.Count);
        Assert.All(
            new[] { stats.MinText, stats.MaxText, stats.MeanText, stats.PeakToPeakText },
            text => Assert.Equal(VisibleRangeStats.NO_VALUE, text));
        Assert.Equal("No samples in the visible range.", stats.SourceDescription);
    }

    [Fact]
    public void No_points_at_all_is_the_empty_result()
    {
        Assert.Equal(VisibleRangeStats.Empty, VisibleRangeStats.Compute([], 0, 10, isExact: true));
    }

    [Fact]
    public void A_range_with_NaN_bounds_matches_nothing()
    {
        // The time axis reports NaN until the plot has been measured once.
        var stats = VisibleRangeStats.Compute(Points((0, 1)), double.NaN, double.NaN, isExact: true);

        Assert.False(stats.HasValues);
    }

    [Fact]
    public void A_single_point_has_zero_peak_to_peak()
    {
        var stats = VisibleRangeStats.Compute(Points((1, 3.5)), 0, 2, isExact: true);

        Assert.Equal(1, stats.Count);
        Assert.Equal(3.5, stats.Min);
        Assert.Equal(3.5, stats.Max);
        Assert.Equal(3.5, stats.Mean);
        Assert.Equal(0, stats.PeakToPeak);
    }

    [Fact]
    public void NaN_and_infinite_values_are_skipped_and_counted()
    {
        var stats = VisibleRangeStats.Compute(
            Points((0, 1), (1, double.NaN), (2, double.PositiveInfinity), (3, 3), (4, double.NegativeInfinity)),
            0, 4, isExact: true);

        Assert.Equal(2, stats.Count);
        Assert.Equal(1, stats.Min);
        Assert.Equal(3, stats.Max);
        Assert.Equal(2, stats.Mean);
        Assert.Equal(3, stats.NonFiniteCount);
        Assert.EndsWith("3 non-finite value(s) ignored.", stats.SourceDescription);
    }

    [Fact]
    public void A_range_of_only_non_finite_values_has_no_values_but_reports_them()
    {
        var stats = VisibleRangeStats.Compute(Points((0, double.NaN), (1, double.NaN)), 0, 1, isExact: true);

        Assert.False(stats.HasValues);
        Assert.Equal(2, stats.NonFiniteCount);
        Assert.Equal(VisibleRangeStats.NO_VALUE, stats.MeanText);
    }

    /// <summary>Review on #733: a plain running sum rounded the 1 away and reported a mean of 0.</summary>
    [Fact]
    public void The_mean_survives_values_that_cancel()
    {
        var stats = VisibleRangeStats.Compute(Points((0, 1e16), (1, 1), (2, -1e16)), 0, 2, isExact: true);

        Assert.Equal(1.0 / 3, stats.Mean);
    }

    /// <summary>Review on #733: a plain running sum overflowed to infinity and the strip showed a dash.</summary>
    [Theory]
    [InlineData(1e308)]
    [InlineData(-1e308)]
    public void The_mean_survives_a_sum_that_would_overflow(double reading)
    {
        var stats = VisibleRangeStats.Compute(Points((0, reading), (1, reading)), 0, 1, isExact: true);

        Assert.Equal(reading, stats.Mean);
        Assert.NotEqual(VisibleRangeStats.NO_VALUE, stats.MeanText);
    }

    [Fact]
    public void The_mean_of_huge_readings_of_both_signs_is_finite()
    {
        var stats = VisibleRangeStats.Compute(
            Points((0, double.MaxValue), (1, double.MaxValue), (2, -double.MaxValue), (3, 0)), 0, 3, isExact: true);

        Assert.Equal(double.MaxValue / 4, stats.Mean, double.MaxValue / 4 * 1e-15);
    }

    [Fact]
    public void Points_with_a_NaN_time_are_outside_every_range()
    {
        var stats = VisibleRangeStats.Compute(Points((double.NaN, 100), (1, 2)), 0, 10, isExact: true);

        Assert.Equal(1, stats.Count);
        Assert.Equal(2, stats.Max);
    }

    [Fact]
    public void Exact_values_are_written_plainly_with_no_unit()
    {
        using var _ = new InvariantCulture();
        var stats = VisibleRangeStats.Compute(Points((0, 0.125), (1, 4.98764)), 0, 1, isExact: true);

        Assert.Equal("0.125", stats.MinText);
        Assert.Equal("4.9876", stats.MaxText);
        Assert.Equal("2.5563", stats.MeanText);
        Assert.Equal("4.8626", stats.PeakToPeakText);
        Assert.StartsWith("Exact: computed from all 2 recorded samples", stats.SourceDescription);
    }

    [Fact]
    public void Estimated_values_are_marked_approximate_everywhere()
    {
        using var _ = new InvariantCulture();
        var stats = VisibleRangeStats.Compute(Points((0, 1), (1, 3)), 0, 1, isExact: false);

        Assert.Equal("≈1", stats.MinText);
        Assert.Equal("≈3", stats.MaxText);
        Assert.Equal("≈2", stats.MeanText);
        Assert.Equal("≈2", stats.PeakToPeakText);
        Assert.StartsWith("Approximate: computed from the 2 plotted points", stats.SourceDescription);
    }

    [Fact]
    public void Equal_results_compare_equal_so_a_rebind_raises_no_change()
    {
        var points = Points((0, 1), (1, 3));

        Assert.Equal(
            VisibleRangeStats.Compute(points, 0, 1, isExact: true),
            VisibleRangeStats.Compute(points, 0, 1, isExact: true));
    }

    [Fact]
    public void Null_points_throw()
    {
        Assert.Throws<ArgumentNullException>(() => VisibleRangeStats.Compute(null!, 0, 1, isExact: true));
    }

    /// <summary>Pins the current culture for the formatting assertions, then restores it.</summary>
    private sealed class InvariantCulture : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;

        public InvariantCulture() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}
