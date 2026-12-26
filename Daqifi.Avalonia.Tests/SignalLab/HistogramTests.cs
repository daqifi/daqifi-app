using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

[Collection(Signals.SignalLabWorker)]
public class HistogramTests
{
    /// <summary>A step of the 12-bit converter of the Nyquist 1 on its 5 V range.</summary>
    private const double Lsb = 5.0 / 4096;

    [Fact]
    public void Statistics_OfAKnownBlock()
    {
        var statistics = SampleStatistics.Of([2, 4, 4, 4, 5, 5, 7, 9]);
        Assert.Equal(8, statistics.Count);
        Assert.Equal(5, statistics.Mean, 1e-15);
        Assert.Equal(Math.Sqrt(32.0 / 7), statistics.Deviation, 1e-15);
        Assert.Equal(Math.Sqrt(29), statistics.Rms, 1e-14);
        Assert.Equal((2, 9, 7), (statistics.Minimum, statistics.Maximum, statistics.PeakToPeak));
    }

    /// <summary>One microvolt of noise on a million volts: a sum of squares would have lost it.</summary>
    [Fact]
    public void Statistics_KeepASmallNoiseOnALargeValue()
    {
        double[] values = [.. Enumerable.Range(0, 10001).Select(n => 1e6 + (n % 2 == 0 ? 0.001 : -0.001))];
        Assert.Equal(0.001, SampleStatistics.Of(values).Deviation, 1e-7);
        Assert.Equal(1e6, SampleStatistics.Of(values).Mean, 1e-6);
    }

    [Fact]
    public void Statistics_OfOneSampleAndOfNone()
    {
        Assert.Equal(new SampleStatistics(1, 3, 0, 3, 3, 3), SampleStatistics.Of([3]));
        Assert.Equal(default, SampleStatistics.Of([]));
    }

    [Fact]
    public void Histogram_CountsEachSampleOnce_AndFollowsTheNormalCurve()
    {
        const int count = 200_000;
        var histogram = Histogram.Build(Signals.Noise(count, 0.5, seed: 4))!;
        Assert.Equal(count, histogram.Counts.Sum());
        Assert.Equal(0, histogram.Step);
        for (var bin = 0; bin < histogram.Counts.Count; bin++)
        {
            var z = (histogram.EdgeOf(bin) + histogram.BinWidth / 2) / 0.5;
            var expected = histogram.BinWidth / (0.5 * Math.Sqrt(2 * Math.PI)) * Math.Exp(-z * z / 2);
            Assert.Equal(expected, histogram.Share(bin), 0.002);
        }
    }

    /// <summary>With bins that do not agree with the converter, a flat signal looks like a comb.</summary>
    [Theory]
    [InlineData(200)]
    [InlineData(1000)]
    [InlineData(4096)]
    public void Histogram_OfConverterSteps_HasNoComb(int levels)
    {
        // A ramp that has each step the same number of times, with a calibration.
        double[] values = [.. Enumerable.Range(0, levels * 20).Select(n => 0.9987 * Lsb * (n * 7 % levels) - 1.2345)];
        var histogram = Histogram.Build(values)!;
        Assert.Equal(0.9987 * Lsb, histogram.Step, 1e-9);
        var steps = histogram.BinWidth / histogram.Step;
        Assert.Equal(Math.Round(steps), steps, 1e-6);
        // Each bin but the last is full: the same count in all of them.
        Assert.All(histogram.Counts.Take(histogram.Counts.Count - 1).Skip(1), c => Assert.Equal(20 * (int)Math.Round(steps), c));
    }

    /// <summary>The rounding of a double at a million is not a converter step.</summary>
    [Fact]
    public void Histogram_FindsNoStep_InASmallSignalOnALargeValue()
    {
        var values = Signals.Sine(4096, 1000, 50.05, 0.001, dc: 1e6);
        Assert.Equal(0, Histogram.FindStep(values, 0.002));
        Assert.Equal(0.0001, Histogram.Build(values)!.BinWidth, 1e-12);
    }

    [Fact]
    public void Histogram_FindsTheStep_WhenNoTwoSamplesAreOneStepApart()
    {
        // Differences of 2 and 3 steps only.
        double[] values = [0, 2 * Lsb, 5 * Lsb, 7 * Lsb, 10 * Lsb];
        Assert.Equal(Lsb, Histogram.FindStep(values, 10 * Lsb), 1e-9);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3.3)]
    [InlineData(-0.001)]
    public void Histogram_OfAConstant_HasOneBarAroundIt(double value)
    {
        var histogram = Histogram.Build([value, value, value])!;
        Assert.Equal([3], histogram.Counts);
        Assert.InRange(value, histogram.Low - 1e-12, histogram.High + 1e-12);
    }

    [Fact]
    public void Histogram_KeepsItsBinWidth_WhenTheSignalChangesALittle()
    {
        var first = Histogram.Build(Signals.Noise(10_000, 1, seed: 1))!;
        for (var seed = 2; seed < 30; seed++)
        {
            Assert.Equal(first.BinWidth, Histogram.Build(Signals.Noise(10_000, 1.1, seed), first)!.BinWidth);
        }
    }

    [Fact]
    public void Histogram_OfNothing_IsNothing()
    {
        Assert.Null(Histogram.Build([]));
        Assert.Null(Histogram.Build([1, double.NaN]));
    }

    [Fact]
    public void Task_CountsTheLastSecondsOnly()
    {
        using var engine = new SignalLabEngine();
        var key = new SignalKey("SN1", "AI0");
        var task = new HistogramTask(key, TimeSpan.FromSeconds(1));
        engine.Add(task);
        for (var n = 0; n < 5000; n++)
        {
            engine.Log(new Daqifi.Desktop.Channel.DataSample
            {
                DeviceSerialNo = "SN1", ChannelName = "AI0", Value = n < 4000 ? 100 : n % 2, TimestampTicks = 1 + n * TimeSpan.TicksPerSecond / 1000,
            });
        }

        Assert.True(SpinWait.SpinUntil(() => task.Newest is { Statistics: { Count: 1000, Maximum: 1 } }, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void FirstWithin_StartsAfterAClockThatWentBack()
    {
        Assert.Equal(3, HistogramTask.FirstWithin([100, 200, 300, 10, 20, 30], 1000));
        Assert.Equal(1, HistogramTask.FirstWithin([100, 200, 300], 150));
        Assert.Equal(0, HistogramTask.FirstWithin([], 150));
    }
}
