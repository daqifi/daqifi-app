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
