using Daqifi.Desktop.Logger;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>The shift that puts one recording on top of another.</summary>
public class RecordingAlignmentTests
{
    /// <summary>A start after <paramref name="on"/> ms that settles, with 100 Hz, and noise that is another one in each recording.</summary>
    private static List<DataPoint> Start(double on, double top, int seed, double seconds = 10)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, (int)(seconds * 100)).Select(i =>
        {
            var t = (i * 10 - on) / 1000;
            var value = t < 0 ? 0.2 : top - (top - 0.2) * Math.Exp(-t) * Math.Cos(4 * t);
            return new DataPoint(i * 10, value + 0.02 * random.NextDouble());
        })];
    }

    private static List<DataPoint> Line(Func<double, double> value, double seconds = 10) =>
        [.. Enumerable.Range(0, (int)(seconds * 100)).Select(i => new DataPoint(i * 10, value(i / 100.0)))];

    private static double? Shift(double from, double to, params RecordingAlignment.Pair[] pairs) =>
        RecordingAlignment.Find(pairs, from, to) is { } near ? RecordingAlignment.Refine(pairs, from, to, near).Shift : null;

    [Theory]
    [InlineData(2000, 1600, 400)]
    [InlineData(1600, 2000, -400)]
    [InlineData(2000, 2000, 0)]
    [InlineData(6003, 1500, 4503)]
    public void Finds_the_start_also_with_another_height_and_noise(double openOn, double otherOn, double expected)
    {
        var shift = Shift(0, 9990, new RecordingAlignment.Pair(Start(openOn, 2.8, 1), Start(otherOn, 2.5, 2)));
        Assert.InRange(shift!.Value, expected - 5, expected + 5);
    }

    /// <summary>The user zooms to the event of one second in the open recording. The other one is a minute long.</summary>
    [Fact]
    public void Finds_the_event_that_shows_in_a_longer_recording()
    {
        var shift = Shift(1500, 3500, new RecordingAlignment.Pair(Start(2000, 2.8, 1), Start(41_000, 2.5, 2, seconds: 60)));
        Assert.InRange(shift!.Value, -39_005, -38_995);
    }

    /// <summary>A signal that repeats fits each period, and the nearest one is right.</summary>
    [Fact]
    public void A_repeating_signal_moves_by_less_than_a_period()
    {
        var pair = new RecordingAlignment.Pair(Line(t => Math.Sin(2 * Math.PI * t)), Line(t => Math.Sin(2 * Math.PI * (t + 0.2))));
        Assert.InRange(Shift(0, 9990, pair)!.Value, 195, 205);
    }

    [Fact]
    public void A_constant_channel_does_not_disturb_and_does_not_decide()
    {
        var constant = new RecordingAlignment.Pair(Line(_ => 3), Line(_ => 1));
        Assert.Null(Shift(0, 9990, constant));
        var shift = Shift(0, 9990, constant, new RecordingAlignment.Pair(Start(2000, 2.8, 1), Start(1600, 2.5, 2)));
        Assert.InRange(shift!.Value, 395, 405);
    }

    /// <summary>The room warms up and cools down in both at the same time, and that says nothing about the start.</summary>
    [Fact]
    public void A_slow_curve_that_does_not_belong_to_the_event_does_not_pull_the_result()
    {
        var slow = new RecordingAlignment.Pair(Line(Math.Sin), Line(Math.Sin));
        var shift = Shift(0, 9990, slow, new RecordingAlignment.Pair(Start(2000, 2.8, 1), Start(1600, 2.5, 2)));
        Assert.InRange(shift!.Value, 395, 405);
    }

    [Fact]
    public void Two_recordings_with_nothing_alike_have_no_shift()
    {
        var (one, two) = (new Random(1), new Random(2));
        Assert.Null(Shift(0, 9990, new RecordingAlignment.Pair(Line(_ => one.NextDouble()), Line(_ => two.NextDouble()))));
        Assert.Null(Shift(0, 9990));
        Assert.Null(Shift(5, 5, new RecordingAlignment.Pair(Start(2000, 2.8, 1), Start(1600, 2.5, 2))));
    }

    /// <summary>Only the pauses have the same shape. Nobody saw when the value changed, also not with noise on it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(0.02)]
    public void A_change_during_a_gap_gives_no_shift(double noise)
    {
        var random = new Random(3);
        List<DataPoint> Gap(double from, double to)
        {
            var points = Line(t => (t < from ? 0 : 1) + noise * random.NextDouble());
            var first = points.FindIndex(point => point.X >= from * 1000);
            points.RemoveRange(first, points.FindIndex(point => point.X >= to * 1000) - first);
            points.Insert(first, DataPoint.Undefined);
            return points;
        }

        var pair = new RecordingAlignment.Pair(Gap(2, 6), Gap(4, 8));
        Assert.Null(Shift(0, 9990, pair));
        Assert.Null(Shift(0, 9990, pair with { HoldsValue = true }));

        // An event that both have still counts.
        var shift = Shift(0, 9990, pair, new RecordingAlignment.Pair(Start(2000, 2.8, 1), Start(1600, 2.5, 2)));
        Assert.InRange(shift!.Value, 395, 405);
    }

    /// <summary>Two ramps fit everywhere, because another level does not matter.</summary>
    [Theory]
    [InlineData(9990)]
    [InlineData(7000)]
    [InlineData(1234)]
    public void Two_ramps_have_no_shift(double to) =>
        Assert.Null(Shift(0, to, new RecordingAlignment.Pair(Line(t => t), Line(t => 5 + t))));

    /// <summary>A digital channel that has a point only where it changes keeps its value up to there.</summary>
    [Fact]
    public void Finds_the_edge_between_two_distant_points()
    {
        var pair = new RecordingAlignment.Pair(
            [new(0, 0), new(3000, 1), new(9990, 1)], [new(0, 0), new(5000, 1), new(9990, 1)], HoldsValue: true);
        Assert.InRange(Shift(0, 9990, pair)!.Value, -2005, -1995);
    }

    /// <summary>A digital channel alone is enough: its edge.</summary>
    [Fact]
    public void Finds_the_edge_of_a_digital_channel()
    {
        var pair = new RecordingAlignment.Pair(Line(t => t < 3 ? 0 : 1), Line(t => t < 5 ? 0 : 1));
        Assert.InRange(Shift(0, 9990, pair)!.Value, -2005, -1995);
    }
}
