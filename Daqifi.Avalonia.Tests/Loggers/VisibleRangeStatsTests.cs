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

    /// <summary>
    /// Issue #862: the QA session's AI0 row read 0.0097656, 0.013428, 0.011253, 0.0036621 with no
    /// unit. Below 1 V a row is written in mV with 2 decimals.
    /// </summary>
    [Fact]
    public void Volts_below_one_volt_are_written_in_millivolts_with_two_decimals()
    {
        using var _ = new InvariantCulture();
        var stats = Row(0.0097656, 0.013428, 0.011253, RecordedChannel.VOLTS);

        Assert.Equal(["9.77 mV", "13.43 mV", "11.25 mV", "3.66 mV"], Texts(stats));
    }

    /// <summary>
    /// Issue #862: the AI2 row put 1.0952E-05 beside 0.0012207. The row's largest value picks the
    /// prefix for every cell, so the small mean reads 0.01 mV, not in scientific notation.
    /// </summary>
    [Fact]
    public void One_prefix_holds_for_the_whole_row()
    {
        using var _ = new InvariantCulture();
        var stats = Row(0, 0.0012207, 1.0952E-05, RecordedChannel.VOLTS);

        Assert.Equal(["0.00 mV", "1.22 mV", "0.01 mV", "1.22 mV"], Texts(stats));
    }

    [Fact]
    public void Volts_from_one_volt_up_are_written_in_volts_with_three_decimals()
    {
        using var _ = new InvariantCulture();
        var stats = Row(0.0012207, 2.5, 1.25, RecordedChannel.VOLTS);

        Assert.Equal(["0.001 V", "2.500 V", "1.250 V", "2.499 V"], Texts(stats));
    }

    /// <summary>A peak-to-peak of 1.2 V in a row whose readings stay below 1 V moves the row to V.</summary>
    [Fact]
    public void A_peak_to_peak_of_one_volt_or_more_moves_the_row_to_volts()
    {
        using var _ = new InvariantCulture();
        var stats = Row(-0.6, 0.6, 0, RecordedChannel.VOLTS);

        Assert.Equal(["-0.600 V", "0.600 V", "0.000 V", "1.200 V"], Texts(stats));
    }

    /// <summary>A reading of -1 µV rounds to zero and must not read "-0.00 mV".</summary>
    [Fact]
    public void A_negative_value_that_rounds_to_zero_has_no_sign()
    {
        using var _ = new InvariantCulture();
        var stats = Row(-0.000001, 0.0012207, 0.0006, RecordedChannel.VOLTS);

        Assert.Equal("0.00 mV", stats.MinText);
    }

    /// <summary>A scaled channel's unit is not known: no unit, and 4 significant digits on the row's largest value.</summary>
    [Fact]
    public void A_channel_with_no_unit_gets_fixed_decimals_and_no_unit()
    {
        using var _ = new InvariantCulture();
        var stats = VisibleRangeStats.Compute(Points((0, 0.125), (1, 4.98764)), 0, 1, isExact: true);

        Assert.Null(stats.Unit);
        Assert.Equal(["0.125", "4.988", "2.556", "4.863"], Texts(stats));
        Assert.StartsWith("Exact: computed from all 2 recorded samples", stats.SourceDescription);
    }

    /// <summary>The row says "counts" one time, before the first number: after each value the numbers touched (#1437).</summary>
    [Fact]
    public void Raw_counts_are_written_as_bare_numbers()
    {
        using var _ = new InvariantCulture();
        var stats = Row(12, 4095, 2047.6, DatabaseLogger.RAW_COUNTS_STATS_UNIT);

        Assert.Equal(["12", "4095", "2048", "4083"], Texts(stats));
    }

    [Fact]
    public void A_digital_channel_is_written_as_a_bare_number()
    {
        using var _ = new InvariantCulture();
        var stats = Row(0, 1, 0.25, RecordedChannel.DIGITAL_UNIT);

        Assert.Equal(["0.000", "1.000", "0.250", "1.000"], Texts(stats));
    }

    [Theory]
    [InlineData(1, 3, "V", new[] { "≈1.000 V", "≈3.000 V", "≈2.000 V", "≈2.000 V" })]
    [InlineData(0.001, 0.003, "V", new[] { "≈1.00 mV", "≈3.00 mV", "≈2.00 mV", "≈2.00 mV" })]
    [InlineData(1, 3, null, new[] { "≈1.000", "≈3.000", "≈2.000", "≈2.000" })]
    public void Estimated_values_are_marked_approximate_everywhere(double min, double max, string? unit, string[] expected)
    {
        using var _ = new InvariantCulture();
        var stats = VisibleRangeStats.Compute(Points((0, min), (1, max)), 0, 1, isExact: false) with { Unit = unit };

        Assert.Equal(expected, Texts(stats));
        Assert.StartsWith("Approximate: computed from the 2 plotted points", stats.SourceDescription);
    }

    /// <summary>Issue #862: one column held both 0.011253 and 1.0952E-05. No size of value gives an exponent.</summary>
    [Theory]
    [InlineData("V")]
    [InlineData("counts")]
    [InlineData(RecordedChannel.DIGITAL_UNIT)]
    [InlineData(null)]
    public void No_value_is_written_in_scientific_notation(string? unit)
    {
        using var _ = new InvariantCulture();
        foreach (var largest in new[] { 1e-12, 1e-6, 1.0952E-05, 0.5, 1, 1234.5, 1e6, 1e12, 1e20 })
        {
            foreach (var text in Texts(Row(-largest / 3, largest, largest / 1e7, unit)))
            {
                Assert.DoesNotContain("E", text.ToUpperInvariant());
            }
        }
    }

    /// <summary>
    /// Issue #862: every cell read "—" ("no samples") for about a second while a session opened.
    /// Until the first statistics arrive the cells are empty.
    /// </summary>
    [Fact]
    public void Statistics_not_yet_computed_show_empty_cells_not_the_no_samples_dash()
    {
        Assert.All(Texts(VisibleRangeStats.Pending), text => Assert.Equal(string.Empty, text));
        Assert.StartsWith("Computing", VisibleRangeStats.Pending.SourceDescription);
        Assert.All(Texts(VisibleRangeStats.Empty), text => Assert.Equal(VisibleRangeStats.NO_VALUE, text));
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

    /// <summary>A row with the given statistics, as the logger sets it: <paramref name="unit"/> from the channel.</summary>
    private static VisibleRangeStats Row(double min, double max, double mean, string? unit) =>
        new(Count: 10, min, max, mean, NonFiniteCount: 0, IsExact: true) { Unit = unit };

    private static string[] Texts(VisibleRangeStats stats) =>
        [stats.MinText, stats.MaxText, stats.MeanText, stats.PeakToPeakText];

    /// <summary>Pins the current culture for the formatting assertions, then restores it.</summary>
    private sealed class InvariantCulture : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;

        public InvariantCulture() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}
