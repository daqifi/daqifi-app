using System.Globalization;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #796: the phone's live plot had no value axis, no time axis and no headroom, so a peak was
/// drawn on the top edge and cut off. These pin the range, the tick steps and the time labels that
/// the plot now draws, and the per-point times the time axis is built from.
/// </summary>
public class LivePlotAxesTests
{
    [Fact]
    public void The_range_has_five_percent_headroom_above_and_below_the_data()
    {
        var (min, max) = LivePlot.PaddedRange(0.0, 2.0);

        Assert.Equal(-0.1, min, 12);
        Assert.Equal(2.1, max, 12);
    }

    [Fact]
    public void A_flat_signal_gets_one_volt_each_side()
    {
        var (min, max) = LivePlot.PaddedRange(3.3, 3.3);

        Assert.Equal(2.3, min, 12);
        Assert.Equal(4.3, max, 12);
    }

    [Theory]
    [InlineData(0.3, 0.5)]
    [InlineData(0.2, 0.2)]
    [InlineData(0.21, 0.5)]
    [InlineData(1.0, 1.0)]
    [InlineData(1.5, 2.0)]
    [InlineData(6.0, 10.0)]
    [InlineData(0.00042, 0.0005)]
    [InlineData(0.0, 1.0)]
    [InlineData(double.NaN, 1.0)]
    public void A_value_step_is_one_two_or_five_times_a_power_of_ten(double rough, double expected) =>
        Assert.Equal(expected, LivePlot.NiceStep(rough), 12);

    [Theory]
    [InlineData(0.04, 0.05)]
    [InlineData(3.0, 5.0)]
    [InlineData(5.5, 10.0)]
    [InlineData(12.0, 15.0)]
    [InlineData(40.0, 60.0)]
    [InlineData(200.0, 300.0)]
    [InlineData(4000.0, 7200.0)]
    public void A_time_step_is_a_round_number_of_seconds_or_minutes(double rough, double expected) =>
        Assert.Equal(expected, LivePlot.NiceTimeStep(rough), 12);

    [Theory]
    [InlineData(20.0, 5.0, 28.0, "20 s")]
    [InlineData(0.0, 5.0, 28.0, "0 s")]
    [InlineData(2.5, 0.5, 3.1, "2.5 s")]
    [InlineData(2.0, 0.5, 3.1, "2.0 s")]
    [InlineData(80.0, 10.0, 95.0, "1:20")]
    [InlineData(60.0, 10.0, 95.0, "1:00")]
    [InlineData(3725.0, 300.0, 3800.0, "1:02:05")]
    public void A_time_label_is_seconds_in_the_first_minute_then_minutes_and_seconds(
        double seconds, double step, double windowEnd, string expected) =>
        Assert.Equal(expected, LivePlot.FormatElapsed(seconds, step, windowEnd, CultureInfo.InvariantCulture));

    [Fact]
    public void Ticks_are_the_multiples_of_the_step_inside_the_range()
    {
        Assert.Equal(new[] { -0.5, 0.0, 0.5, 1.0, 1.5, 2.0 }, LivePlot.Ticks(-0.6, 2.1, 0.5).Select(v => Math.Round(v, 9)));
    }

    [Theory]
    [InlineData(0.0, double.PositiveInfinity, 1.0)]
    [InlineData(double.NaN, 1.0, 1.0)]
    [InlineData(0.0, 1.0, 0.0)]
    public void Ticks_of_a_range_that_is_not_finite_or_a_step_that_is_not_positive_are_none(
        double min, double max, double step) =>
        Assert.Empty(LivePlot.Ticks(min, max, step));

    [Fact]
    public void Ticks_stop_at_one_hundred_however_large_the_range()
    {
        Assert.Equal(100, LivePlot.Ticks(0, 1e12, 1e-3).Count());
    }

    [Fact]
    public void A_gap_of_non_finite_samples_splits_the_trace_into_two_runs()
    {
        double[] values = [1, 2, double.NaN, double.PositiveInfinity, 3, 4, 5, 99];

        Assert.Equal(new[] { (0, 2), (4, 7) }, LivePlot.FiniteRuns(values, 7));
    }

    [Fact]
    public void A_trace_with_no_finite_sample_has_no_run() =>
        Assert.Empty(LivePlot.FiniteRuns([double.NaN, double.NaN], 2));

    /// <summary>
    /// One long channel name must not widen every column: 16 channels on a 340 px phone strip keep
    /// at least three columns, so six rows, not sixteen (#797 review).
    /// </summary>
    [Fact]
    public void A_long_channel_name_cannot_force_fewer_than_three_legend_columns()
    {
        var width = LivePlot.LegendColumnWidth(widest: 300, widestValue: 60, available: 340, count: 16);

        Assert.True((int)(340 / width) >= 3, $"column width {width}");
    }

    /// <summary>
    /// On a wide strip (phone landscape) a long name must not halve the columns either: the column
    /// keeps room for a 90 px name, and a longer name ends in an ellipsis.
    /// </summary>
    [Fact]
    public void A_long_channel_name_takes_no_more_than_ninety_pixels_on_a_wide_strip() =>
        Assert.Equal(60 + 90 + 16, LivePlot.LegendColumnWidth(widest: 300, widestValue: 60, available: 680, count: 16));

    [Fact]
    public void Short_labels_keep_their_own_width() =>
        Assert.Equal(110, LivePlot.LegendColumnWidth(widest: 110, widestValue: 60, available: 340, count: 16));

    [Fact]
    public void Two_channels_may_take_half_the_strip_each() =>
        Assert.Equal(170, LivePlot.LegendColumnWidth(widest: 300, widestValue: 160, available: 340, count: 2));

    [Fact]
    public void Each_point_keeps_its_time_oldest_first_across_the_ring_wrap()
    {
        var series = new ChannelSeries("AI0", 0xFF00FF00, 3);
        for (var i = 0; i < 5; i++)
        {
            series.Append(10 + i, i * 0.05);
        }

        var values = new double[3];
        var times = new double[3];
        var count = series.CopyTo(values, times);

        Assert.Equal(3, count);
        Assert.Equal(new[] { 12.0, 13.0, 14.0 }, values);
        Assert.Equal(new[] { 0.10, 0.15, 0.20 }, times.Select(t => Math.Round(t, 9)));
    }
}
