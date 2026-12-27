using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>#1108: the clock of a stream counts from its first sample, not from the start.</summary>
public sealed class RunClockTests
{
    private readonly ManualClock _time = new();

    [Fact]
    public void A_run_that_waits_counts_only_from_its_first_sample()
    {
        var clock = new RunClock(_time, waitForSample: true);
        _time.Advance(TimeSpan.FromSeconds(12));
        Assert.True(clock.IsWaiting);
        Assert.Equal(TimeSpan.FromSeconds(12), clock.Waited);
        Assert.Equal(TimeSpan.Zero, clock.Elapsed);

        Assert.True(clock.SampleArrived());
        Assert.False(clock.IsWaiting);
        Assert.Equal(TimeSpan.Zero, clock.Elapsed);

        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(5), clock.Elapsed);
        Assert.Equal(TimeSpan.Zero, clock.Waited);
    }

    [Fact]
    public void Only_the_first_sample_starts_the_clock()
    {
        var clock = new RunClock(_time, waitForSample: true);
        clock.SampleArrived();
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.False(clock.SampleArrived());
        Assert.Equal(TimeSpan.FromSeconds(5), clock.Elapsed);
    }

    [Fact]
    public void A_run_that_does_not_wait_counts_from_its_start()
    {
        var clock = new RunClock(_time, waitForSample: false);
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.False(clock.IsWaiting);
        Assert.Equal(TimeSpan.FromSeconds(5), clock.Elapsed);

        clock.Restart(waitForSample: true);
        Assert.True(clock.IsWaiting);
        Assert.Equal(TimeSpan.Zero, clock.Elapsed);
    }
}
