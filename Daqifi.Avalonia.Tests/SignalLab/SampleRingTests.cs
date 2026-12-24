using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

public class SampleRingTests
{
    [Fact]
    public void CopyNewest_GivesTheNewestInOrder_AcrossTheWrap()
    {
        var ring = Filled(8, 11);
        var values = new double[5];
        var ticks = new long[5];

        Assert.Equal(5, ring.CopyNewest(values, ticks));
        Assert.Equal([6, 7, 8, 9, 10], values);
        Assert.Equal([60, 70, 80, 90, 100], ticks);
    }

    [Fact]
    public void ReadFrom_GivesEachSampleOnce_AndSkipsWhatIsLost()
    {
        var ring = Filled(8, 3);
        long position = 0;
        var values = new double[8];
        var ticks = new long[8];

        Assert.Equal(3, ring.ReadFrom(ref position, values, ticks));
        Assert.Equal(0, ring.ReadFrom(ref position, values, ticks));

        for (var n = 3; n < 15; n++) { ring.Append(n * 10, n); }
        Assert.Equal(8, ring.ReadFrom(ref position, values, ticks));
        Assert.Equal([7, 8, 9, 10, 11, 12, 13, 14], values);
        Assert.Equal(15, position);
    }

    /// <summary>The engine forgets its rings with its last task. That task can still read one time.</summary>
    [Fact]
    public void ReadFrom_WithThePositionOfAForgottenRing_GivesNothing()
    {
        var ring = Filled(8, 3);
        long position = 5000;
        Assert.Equal(0, ring.ReadFrom(ref position, new double[8], new long[8]));
        Assert.Equal(3, position);
    }

    [Fact]
    public void EnsureCapacity_KeepsTheSamples()
    {
        var ring = Filled(8, 13);
        ring.EnsureCapacity(100);
        for (var n = 13; n < 20; n++) { ring.Append(n * 10, n); }
        var values = new double[100];

        Assert.Equal(20, ring.Written);
        ring.CopyNewest(values.AsSpan(0, 15), new long[15]);
        Assert.Equal(Enumerable.Range(5, 15).Select(n => (double)n), values.Take(15));

        // More room does not bring back the samples that the small ring had lost already.
        var ticks = new long[100];
        Assert.Equal(15, ring.CopyNewest(values, ticks));
        Assert.Equal((5.0, 50L, 5L), (values[0], ticks[0], ring.First));
        long position = 0;
        Assert.Equal(15, ring.ReadFrom(ref position, values, ticks));
        Assert.Equal((5.0, 50L, 20L), (values[0], ticks[0], position));
    }

    /// <summary>The ring keeps the numbers of the samples, so a reader that was behind goes on with the new run.</summary>
    [Fact]
    public void StartRun_HidesTheSamplesBeforeIt()
    {
        var ring = Filled(8, 13);
        var (values, ticks) = (new double[8], new long[8]);
        long position = 7;
        ring.StartRun();
        Assert.Equal(0, ring.CopyNewest(values, ticks));
        Assert.Equal((13L, 13L, 1), (ring.Written, ring.First, ring.Run));

        ring.Append(1, 100);
        ring.EnsureCapacity(64);
        Assert.Equal(1, ring.CopyNewest(values, ticks));
        Assert.Equal(1, ring.ReadFrom(ref position, values, ticks));
        Assert.Equal((100.0, 14L), (values[0], position));
        for (var n = 0; n < 100; n++) { ring.Append(n, n); }
        Assert.Equal(114 - 64, ring.First);
    }

    [Fact]
    public void Timing_StartsAfterTheLastGap_AndFindsTheRate()
    {
        // 3518 Hz: the interval is not a whole number of 100 ns steps.
        long[] Times(int count, long start) =>
            [.. Enumerable.Range(0, count).Select(n => start + (long)(n * (double)TimeSpan.TicksPerSecond / 3518))];
        var first = Times(500, 1_000_000);
        var second = Times(300, first[^1] + 3 * TimeSpan.TicksPerSecond / 3518);

        var timing = SampleTiming.Read([.. first, .. second]);

        Assert.Equal(300, timing.UniformCount);
        Assert.Equal(3518, timing.RateHz, 0.01);
        Assert.Equal(new SampleTiming(0, 0), SampleTiming.Read([]));
        Assert.Equal(new SampleTiming(1, 0), SampleTiming.Read([5]));
        Assert.Equal(0, SampleTiming.Read([5, 5, 5]).RateHz);
    }

    [Theory]
    [InlineData(1000, 0, 0)]
    [InlineData(1000, 500, 1)]
    [InlineData(1000, 100, 9)]
    [InlineData(2, 0, 0)]
    public void Timing_CountsEachGap(int count, int loseEach, int gaps)
    {
        // The last sample of all is lost too when loseEach fits, and that is no gap.
        long[] ticks = [.. Enumerable.Range(0, count).Where(n => loseEach == 0 || n % loseEach != loseEach - 1).Select(n => n * 10_000L)];
        Assert.Equal(gaps, SampleTiming.CountGaps(ticks));
        Assert.Equal(0, SampleTiming.CountGaps([5, 5, 5, 5]));
    }

    private static SampleRing Filled(int capacity, int count)
    {
        var ring = new SampleRing(capacity);
        for (var n = 0; n < count; n++) { ring.Append(n * 10, n); }
        return ring;
    }

    [Fact]
    public void CopyBetween_FindsATimeInThePast_OfTheNewestRunOnly()
    {
        var ring = new SampleRing(64);
        for (var n = 0; n < 40; n++) { ring.Append(1000 + n * 10, -1); }
        for (var n = 0; n < 50; n++) { ring.Append(n * 10, n); }
        var values = new double[20];
        var ticks = new long[20];

        Assert.Equal(6, ring.CopyBetween(100, 155, values, ticks));
        Assert.Equal([10, 11, 12, 13, 14, 15], values[..6]);
        Assert.Equal(100, ticks[0]);
        // The run before it has these times, but it is another run.
        Assert.Equal(0, ring.CopyBetween(1000, 1300, values, ticks));
        Assert.Equal(490, ring.NewestTicks);
        Assert.Null(new SampleRing(8).NewestTicks);
    }
}
