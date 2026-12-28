using System.Globalization;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Helpers;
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

    /// <summary>Issue #861: a flat signal draws as a line across the middle of the minimum span.</summary>
    [Fact]
    public void A_flat_signal_gets_the_minimum_span_centred_on_its_value()
    {
        var (min, max) = LivePlot.PaddedRange(3.3, 3.3);

        Assert.Equal(3.25, min, 12);
        Assert.Equal(3.35, max, 12);
    }

    /// <summary>
    /// Issue #861: an unconnected input that moves between three ADC steps (about 4 mV) filled the
    /// whole plot. Its range is now the minimum span, centred on the data.
    /// </summary>
    [Fact]
    public void A_quiet_input_gets_the_minimum_span_centred_on_the_data()
    {
        var (min, max) = LivePlot.PaddedRange(0.0098, 0.0134);

        Assert.Equal(AnalogAxis.LIVE_MINIMUM_SPAN, max - min, 12);
        Assert.Equal(0.0116, (min + max) / 2, 12);
    }

    /// <summary>A span that pads past the floor keeps its 5 % padding, not the floor.</summary>
    [Fact]
    public void A_span_that_pads_past_the_floor_keeps_its_padding()
    {
        var (min, max) = LivePlot.PaddedRange(1.0, 1.1);

        Assert.Equal(0.995, min, 12);
        Assert.Equal(1.105, max, 12);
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
    // #1230: a frozen window zoomed in after the first minute has ticks below one second apart.
    [InlineData(75.25, 0.05, 75.5, "1:15.25")]
    [InlineData(75.0, 0.5, 76.0, "1:15.0")]
    [InlineData(119.999, 0.01, 121.0, "2:00.00")]
    [InlineData(3725.5, 0.5, 3726.0, "1:02:05.5")]
    // After a day the hours go on, as in the REC timer.
    [InlineData(86399.0, 60.0, 86410.0, "23:59:59")]
    [InlineData(90123.0, 60.0, 90130.0, "25:02:03")]
    [InlineData(90123.5, 0.5, 90130.0, "25:02:03.5")]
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

        Assert.Equal(new[] { (0, 2), (4, 7) }, LivePlotRuns.Of(values, SampleTimes(8), 7, double.PositiveInfinity));
    }

    [Fact]
    public void A_trace_with_no_finite_sample_has_no_run() =>
        Assert.Empty(LivePlotRuns.Of([double.NaN, double.NaN], SampleTimes(2), 2, double.PositiveInfinity));

    /// <summary>
    /// Issue #799: no sample in device time for 1 s at 100 Hz. The points on each side of the pause
    /// must not be joined by a straight line.
    /// </summary>
    [Fact]
    public void A_one_second_pause_in_device_time_at_100_Hz_splits_the_trace_into_two_runs()
    {
        var times = SampleTimes(40);
        for (var i = 20; i < times.Length; i++) { times[i] += 1.0; }

        Assert.Equal(new[] { (0, 20), (20, 40) }, LivePlotRuns.Of(new double[40], times, 40, MaxGapAt100Hz));
    }

    [Fact]
    public void A_steady_100_Hz_stream_is_one_run() =>
        Assert.Equal(new[] { (0, 40) }, LivePlotRuns.Of(new double[40], SampleTimes(40), 40, MaxGapAt100Hz));

    /// <summary>A gap under five periods is joined (jitter); a gap over five periods is not.</summary>
    [Fact]
    public void A_gap_under_five_periods_does_not_split_the_trace_and_a_longer_one_does()
    {
        var times = SampleTimes(10);
        for (var i = 5; i < times.Length; i++) { times[i] += 0.035; }
        Assert.Equal(new[] { (0, 10) }, LivePlotRuns.Of(new double[10], times, 10, MaxGapAt100Hz));

        for (var i = 5; i < times.Length; i++) { times[i] += 0.015; }
        Assert.Equal(new[] { (0, 5), (5, 10) }, LivePlotRuns.Of(new double[10], times, 10, MaxGapAt100Hz));
    }

    [Fact]
    public void A_pause_and_a_non_finite_gap_each_end_a_run()
    {
        double[] values = [1, 2, 3, double.NaN, 5, 6, 7, 8];
        var times = SampleTimes(8);
        for (var i = 6; i < times.Length; i++) { times[i] += 2.0; }

        Assert.Equal(new[] { (0, 3), (4, 6), (6, 8) }, LivePlotRuns.Of(values, times, 8, MaxGapAt100Hz));
    }

    /// <summary>
    /// 3,000 points across 20 px (ten 2 px columns): at most two per column, in time order, and the
    /// lowest and the highest point of each column are kept, so no peak is lost.
    /// </summary>
    [Fact]
    public void Decimation_keeps_the_lowest_and_highest_point_of_each_column()
    {
        const int n = 3000;
        var rng = new Random(7);
        var values = Enumerable.Range(0, n).Select(_ => rng.NextDouble()).ToArray();
        var xs = Enumerable.Range(0, n).Select(i => 20.0 * i / n).ToArray();
        var indices = LivePlotRuns.Decimate(values, xs);

        Assert.Equal(20, indices.Length);
        Assert.Equal(indices.OrderBy(i => i).Distinct(), indices);
        for (var column = 0; column < 10; column++)
        {
            var inColumn = Enumerable.Range(column * 300, 300).ToArray();
            Assert.Contains(inColumn.MinBy(i => values[i]), indices);
            Assert.Contains(inColumn.MaxBy(i => values[i]), indices);
        }
    }

    [Fact]
    public void Decimation_keeps_every_point_when_there_are_fewer_points_than_columns()
    {
        double[] values = [3, 1, 2, 5];
        double[] xs = [0, 10, 20, 30];
        Assert.Equal(new[] { 0, 1, 2, 3 }, LivePlotRuns.Decimate(values, xs));
    }

    /// <summary>
    /// A point on a column's right edge starts the next column (#1016: the column now ends at the
    /// first x at or past its edge, where it was a floor of each x).
    /// </summary>
    [Fact]
    public void Decimation_starts_a_new_column_at_the_column_edge()
    {
        double[] values = [5, 1, 9, 3, 4, 8];
        double[] xs = [0, 1, 1.999, 2, 3.5, 3.999];
        Assert.Equal(new[] { 1, 2, 3, 5 }, LivePlotRuns.Decimate(values, xs));
    }

    /// <summary>
    /// The one-pass <see cref="LivePlot.DecimateRuns"/> keeps the same samples, and starts the same
    /// figures, as the three passes it replaced (#1016): the x of each sample, the runs, and the
    /// decimation of each run. 200 random traces of 16 channels' worth of points, with non-finite
    /// samples, pauses in time, steps back in time, spikes and flat stretches.
    /// </summary>
    [Fact]
    public void The_one_pass_decimation_keeps_what_the_three_passes_kept()
    {
        var rng = new Random(1016);
        for (var trace = 0; trace < 200; trace++)
        {
            var n = rng.Next(2, 3000);
            var values = new double[n];
            var times = new double[n];
            var t = 0.0;
            for (var i = 0; i < n; i++)
            {
                // Now and then a pause, and now and then a step back in time (an out-of-order frame).
                t += rng.Next(50) switch { 0 => 0.01 * rng.Next(2, 20), 1 => -0.01 * rng.Next(1, 4), _ => 0.01 };
                times[i] = t;
                values[i] = rng.Next(40) switch
                {
                    0 => double.NaN,
                    1 => double.PositiveInfinity,
                    2 => 100 * rng.NextDouble(),
                    3 or 4 => 1.0,
                    _ => rng.NextDouble(),
                };
            }
            var width = 20 + rng.Next(600);
            var scale = width / Math.Max(0.01, times.Max() - times[0]);
            var maxGap = 5 * 0.01;

            var expected = LivePlotRuns.Reference(values, times, n, maxGap, times[0], 7.5, scale);
            var kept = new int[2 * n];
            var starts = new bool[2 * n];
            var count = LivePlot.DecimateRuns(values, times, times, n, maxGap, times[0], 7.5, scale, kept, starts);

            Assert.Equal(expected, Enumerable.Range(0, count).Select(k => (kept[k], starts[k])).ToArray());
        }
    }


    /// <summary>The gap the plot allows at 100 Hz: five sample periods.</summary>
    private const double MaxGapAt100Hz = 5 * 0.01;

    /// <summary>The device times of <paramref name="count"/> samples at 100 Hz.</summary>
    private static double[] SampleTimes(int count) =>
        Enumerable.Range(0, count).Select(i => i * 0.01).ToArray();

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

    /// <summary>
    /// Issue #1020: at 1.3x text on a 384 dp phone (a 332 px strip), "AI10 0.000 V" is wider than
    /// one third of the strip, and the legend showed "AI…" for AI10 to AI15. A short name is never
    /// cut: the column holds the whole label, so 16 channels take two columns, not three.
    /// </summary>
    [Fact]
    public void A_short_channel_name_is_never_cut_the_legend_takes_fewer_columns()
    {
        // Measured headless at 16.9 px: "AI10" is 34.8 px and " 0.000 V" is 63 px; the gap is 16 px.
        const double label = 34.8 + 63 + 16;
        var width = LivePlot.LegendColumnWidth(widest: label, widestValue: 63, available: 332, count: 16,
            maximumNameWidth: 117, shortNameWidth: 34.8);

        Assert.Equal(label, width);
        Assert.Equal(2, (int)(332 / width));
    }

    /// <summary>
    /// #1020 review: a wide six-character name ("PWMOUT") at 1.3x on a 360 dp phone made one column,
    /// so 16 rows, and the legend took all the plot's height. A short name can force two columns,
    /// not one; past that it ends in an ellipsis.
    /// </summary>
    [Fact]
    public void A_wide_short_name_cannot_force_fewer_than_two_legend_columns()
    {
        var width = LivePlot.LegendColumnWidth(widest: 75 + 63 + 16, widestValue: 63, available: 300, count: 16,
            maximumNameWidth: 117, shortNameWidth: 75);

        Assert.Equal(150, width);
        Assert.Equal(2, (int)(300 / width));
    }

    /// <summary>A long custom name beside short ones still ends in an ellipsis in three columns (#797).</summary>
    [Fact]
    public void A_long_channel_name_beside_short_ones_still_keeps_three_legend_columns()
    {
        var width = LivePlot.LegendColumnWidth(widest: 300, widestValue: 60, available: 340, count: 16,
            shortNameWidth: 30);

        Assert.True((int)(340 / width) >= 3, $"column width {width}");
    }

    /// <summary>
    /// Issue #1351, measured headless: "AI3" is 25.4 px and " -0.012 V" 68.6 px at 1.3x text. In a small
    /// pop-up window two columns had no room for the name, so the legend takes one. Where two columns
    /// hold both, as on a phone, nothing changes.
    /// </summary>
    [Theory]
    [InlineData(332, 25.4, 68.6, 4, 3)]
    [InlineData(332, 34.8, 68.6, 16, 2)]
    [InlineData(185, 25.4, 68.6, 4, 1)]
    [InlineData(99, 19.5, 52.8, 4, 1)]
    [InlineData(80, 19.5, 52.8, 1, 1)]
    public void The_strip_takes_fewer_columns_before_a_name_goes(double available, double name, double value, int count, int columns)
    {
        var strip = LivePlot.LegendStrip(name + value + 16, value, available, count, 117, name, 46.8);

        Assert.Equal(columns, strip.Columns);
        Assert.True(strip.Width - 16 - value >= name - 0.01, $"{strip.Width - 16 - value:F1} px for a name of {name} px");
        Assert.True(strip.Columns * strip.Width <= available + 16, $"{strip.Columns} x {strip.Width}");
    }

    /// <summary>
    /// Issue #1351: REC and the traces come first in a low window, so the legend leaves names out and says
    /// how many. One place is then for "+12 more". Where the rows fit, it names each input.
    /// </summary>
    [Theory]
    [InlineData(16, 3, double.PositiveInfinity, 16)]
    [InlineData(16, 2, 8, 16)]
    [InlineData(16, 2, 7.9, 13)]
    [InlineData(4, 1, 3.4, 2)]
    [InlineData(4, 1, 4, 4)]
    [InlineData(4, 1, 2, 1)]
    [InlineData(2, 1, 2, 2)]
    [InlineData(16, 2, 1, 1)]
    public void A_low_window_leaves_names_out_of_the_strip(int count, int columns, double rowsThatFit, int shown) =>
        Assert.Equal(shown, LivePlot.ShownInStrip(count, columns, rowsThatFit));

    /// <summary>
    /// One long name among 16 on a phone at 1.3x text: the short names set two columns of 119 px, and the
    /// long one needs more. Two columns of half the strip hold it, so one column of 16 rows is wrong.
    /// </summary>
    [Fact]
    public void Columns_get_wider_before_there_are_fewer()
    {
        var strip = LivePlot.LegendStrip(140 + 68.6 + 16, 68.6, 332, 16, 117, 34.8, 46.8);

        Assert.Equal((2, 166.0), strip);
    }

    /// <summary>A long name keeps as much as a legend at the side gives it, not only an ellipsis (#1351).</summary>
    [Fact]
    public void A_long_name_in_a_small_window_keeps_its_start()
    {
        var strip = LivePlot.LegendStrip(300, 68.6, 260, 16, 117, 0, 46.8);

        Assert.Equal(1, strip.Columns);
        Assert.True(strip.Width - 16 - 68.6 >= 46.8);
    }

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
