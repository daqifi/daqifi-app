using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Helpers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>The lanes of the digital inputs on the phone's live plot (issue #1313).</summary>
public class LivePlotDigitalTests
{
    /// <summary>
    /// The trace draws a horizontal line to the time of each sample that is left, then a vertical one,
    /// so it needs the first and the last sample of a run and each new level.
    /// </summary>
    [Fact]
    public void Only_the_edges_and_the_ends_of_a_digital_run_are_left()
    {
        double[] values = [0, 0, 1, 1, 1, 0, 0];
        int[] kept = [0, 1, 2, 3, 4, 5, 6];
        bool[] starts = [true, false, false, false, false, false, false];

        var count = LivePlot.KeepEdges(values, kept, starts, 7);

        Assert.Equal([0, 2, 5, 6], kept[..count]);
        Assert.Equal([true, false, false, false], starts[..count]);
    }

    /// <summary>The level before a pause is drawn up to its last sample, and the pause stays a gap.</summary>
    [Fact]
    public void Each_run_keeps_its_own_ends()
    {
        double[] values = [1, 1, 1, 1, 1, 1, 0];
        int[] kept = [0, 1, 2, 3, 4, 5, 6];
        bool[] starts = [true, false, false, true, false, false, true];

        var count = LivePlot.KeepEdges(values, kept, starts, 7);

        Assert.Equal([0, 2, 3, 5, 6], kept[..count]);
        Assert.Equal([true, false, true, false, true], starts[..count]);
    }

    /// <summary>One sample of 15,000 is HIGH. The decimation to phone width must not lose it.</summary>
    [Fact]
    public void A_pulse_of_one_sample_stays_after_the_decimation()
    {
        const int n = 15_000;
        var values = new double[n];
        var times = new double[n];
        for (var i = 0; i < n; i++) { times[i] = i * 0.001; }
        values[7_321] = 1;
        var kept = new int[n];
        var starts = new bool[n];

        var count = LivePlot.DecimateRuns(values, times, times, n, 0.005, 0, 0, 300 / 15.0, kept, starts);
        count = LivePlot.KeepEdges(values, kept, starts, count);

        Assert.Contains(7_321, kept[..count]);
        Assert.InRange(count, 4, 5);
    }

    [Theory]
    [InlineData(1, false, 1)]
    [InlineData(16, false, 1)]
    [InlineData(1, true, 0.25)]
    [InlineData(5, true, 0.35)]
    [InlineData(8, true, 0.5)]
    [InlineData(16, true, 0.5)]
    public void The_lanes_leave_half_or_more_of_the_plot_to_the_analog_inputs(int lanes, bool analogUsed, double band) =>
        Assert.Equal(band, DigitalLanes.Band(lanes, analogUsed), 12);

    /// <summary>The text of a name gets smaller with the lanes first; then some lanes have no name.</summary>
    [Theory]
    [InlineData(4, 80, 11, 11, 1)]
    [InlineData(16, 200, 11, 10, 1)]
    [InlineData(16, 130, 11, 9, 2)]
    [InlineData(16, 15, 11, 9, 11)]
    [InlineData(4, 48, 14.4, 10.8, 2)]
    [InlineData(16, 0, 11, 11, 1)]
    public void Names_that_do_not_fit_their_lanes_get_smaller_then_fewer(int lanes, double height, double fontSize,
        double size, int every)
    {
        var fit = DigitalLanes.FitLabels(lanes, height, fontSize);

        Assert.Equal(size, fit.FontSize, 6);
        Assert.Equal(every, fit.Every);
    }

    /// <summary>Review of PR #1338: the plot asks for this height, so that two columns have all names.</summary>
    [Theory]
    [InlineData(16, 11)]
    [InlineData(16, 14.3)]
    [InlineData(4, 9)]
    public void The_least_height_gives_each_lane_a_name_in_two_columns(int lanes, double fontSize)
    {
        var least = DigitalLanes.LeastHeight(lanes, 2, fontSize);

        Assert.InRange(DigitalLanes.FitLabels(lanes, least + 0.1, fontSize).Every, 1, 2);
        Assert.Equal(3, DigitalLanes.FitLabels(lanes, least - 1, fontSize).Every);
    }
}
