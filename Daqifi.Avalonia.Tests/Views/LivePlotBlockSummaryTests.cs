using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The live plot reads the block summaries of <see cref="ChannelSeries"/> instead of every sample
/// (#1016). These tests feed real series and check that the plot keeps the same samples, starts the
/// same figures and finds the same range as when it reads every sample.
/// </summary>
public class LivePlotBlockSummaryTests
{
    /// <summary>
    /// 300 random series: some that have not filled their buffer, some that wrapped it many times
    /// (so the oldest block is cut), with non-finite samples, pauses in time, spikes, ties and flat
    /// stretches, drawn at many widths.
    /// </summary>
    [Fact]
    public void The_block_summaries_give_the_same_trace_and_range_as_every_sample()
    {
        var rng = new Random(1016);
        for (var trial = 0; trial < 300; trial++)
        {
            var capacity = rng.Next(600, 4000);
            var series = new ChannelSeries("AI0", 0xFF000000, capacity);
            var appended = rng.Next(1, 3 * capacity);
            var t = 0.0;
            for (var i = 0; i < appended; i++)
            {
                t += rng.Next(60) == 0 ? 0.001 * rng.Next(2, 30) : 0.001;
                series.Append(rng.Next(50) switch
                {
                    0 => double.NaN,
                    1 => double.NegativeInfinity,
                    2 => 100 * rng.NextDouble(),
                    >= 3 and < 12 => 1.0,
                    >= 12 and < 16 => 0.0,
                    _ => rng.NextDouble(),
                }, t);
            }

            var values = new double[capacity];
            var times = new double[capacity];
            var blocks = new ChannelSeries.Block[series.BlockCapacity];
            var n = series.CopyTo(values, times, blocks, out var firstBlockStart);
            Assert.Equal(Math.Min(appended, capacity), n);

            double expectedMin = double.MaxValue, expectedMax = double.MinValue;
            foreach (var v in values.Take(n).Where(double.IsFinite))
            {
                expectedMin = Math.Min(expectedMin, v);
                expectedMax = Math.Max(expectedMax, v);
            }
            double min = double.MaxValue, max = double.MinValue;
            LivePlot.WidenToFiniteRange(values, n, blocks, firstBlockStart, ref min, ref max);
            Assert.Equal(expectedMin, min);
            Assert.Equal(expectedMax, max);

            var width = 20 + rng.Next(800);
            var scale = n > 1 && times[n - 1] > times[0] ? width / (times[n - 1] - times[0]) : 1;
            var maxGap = 5 * 0.001;
            var expected = Decimate(values, times, n, maxGap, scale, null, 0);
            var actual = Decimate(values, times, n, maxGap, scale, blocks, firstBlockStart);
            Assert.Equal(expected, actual);
        }
    }

    /// <summary>
    /// The summary of a block that is still filling covers only the samples taken so far, and a block
    /// whose first samples left the buffer starts before the copy (a negative start).
    /// </summary>
    [Fact]
    public void The_blocks_line_up_with_the_copied_samples()
    {
        var series = new ChannelSeries("AI0", 0xFF000000, 40);
        for (var i = 0; i < 50; i++) { series.Append(i == 45 ? -7 : i, i * 0.01); }

        var blocks = new ChannelSeries.Block[series.BlockCapacity];
        var n = series.CopyTo(new double[40], new double[40], blocks, out var firstBlockStart);

        // Samples 10 to 49 are buffered. The blocks start at samples 0, 16, 32 and 48.
        Assert.Equal(40, n);
        Assert.Equal(-10, firstBlockStart);
        Assert.Equal((16.0, 31.0), (blocks[1].Min, blocks[1].Max));
        Assert.Equal((-7.0, 47.0), (blocks[2].Min, blocks[2].Max));
        Assert.Equal(45 - 32, blocks[2].MinAt);
        Assert.Equal((48.0, 49.0), (blocks[3].Min, blocks[3].Max));
    }

    private static (int, bool)[] Decimate(double[] values, double[] times, int n, double maxGap, double scale,
        ChannelSeries.Block[]? blocks, int firstBlockStart)
    {
        var kept = new int[2 * n + 2];
        var starts = new bool[2 * n + 2];
        var count = LivePlot.DecimateRuns(values, times, times, n, maxGap, times[0], 3.25, scale, kept, starts,
            blocks, firstBlockStart);
        return Enumerable.Range(0, count).Select(k => (kept[k], starts[k])).ToArray();
    }
}
