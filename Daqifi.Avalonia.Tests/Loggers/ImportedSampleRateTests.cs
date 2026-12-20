using Daqifi.Desktop.Loggers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1214: an SD import stored no sample rate, because the log states its timestamp clock and
/// not its rate. The rate now comes from the steps between the timestamps of the log.
/// </summary>
public sealed class ImportedSampleRateTests
{
    private static readonly DateTime Start = new(2026, 12, 17, 18, 57, 44, DateTimeKind.Utc);

    private static int RateOf(IEnumerable<long> stepTicks)
    {
        var rate = new ImportedSampleRate();
        var ticks = Start.Ticks;
        rate.Observe(new DateTime(ticks, DateTimeKind.Utc));
        foreach (var step in stepTicks)
        {
            ticks += step;
            rate.Observe(new DateTime(ticks, DateTimeKind.Utc));
        }

        return rate.Hz;
    }

    private static readonly long TwoMs = TimeSpan.FromMilliseconds(2).Ticks;

    /// <summary>The log of the issue: 2 ms between samples is 500 Hz.</summary>
    [Fact]
    public void Regular_2_ms_steps_are_500_Hz() =>
        Assert.Equal(500, RateOf(Enumerable.Repeat(TwoMs, 1000)));

    /// <summary>Two time points are one step, which is enough.</summary>
    [Fact]
    public void Two_samples_give_a_rate() =>
        Assert.Equal(500, RateOf([TwoMs]));

    /// <summary>One sample has no step, so the rate is not known.</summary>
    [Fact]
    public void One_sample_gives_no_rate() =>
        Assert.Equal(0, RateOf([]));

    [Fact]
    public void No_sample_gives_no_rate() =>
        Assert.Equal(0, new ImportedSampleRate().Hz);

    /// <summary>Steps of 2 ms and 5 ms in turn are not one rate, so none is stored.</summary>
    [Fact]
    public void Irregular_steps_give_no_rate() =>
        Assert.Equal(0, RateOf(Enumerable.Range(0, 1000).Select(i => i % 2 == 0 ? TwoMs : 5 * TwoMs / 2)));

    /// <summary>
    /// The boundary of "regular": 9 of 10 steps near the median is regular, 8 of 10 is not.
    /// </summary>
    [Theory]
    [InlineData(10, 500)]
    [InlineData(20, 0)]
    public void Regular_means_nine_of_ten_steps_near_the_median(int irregularPercent, int expected) =>
        Assert.Equal(expected, RateOf(Enumerable.Range(0, 100).Select(i => i < irregularPercent ? 3 * TwoMs : TwoMs)));

    /// <summary>A few gaps (a slow card write) do not move the rate.</summary>
    [Fact]
    public void A_few_gaps_do_not_change_the_rate() =>
        Assert.Equal(500, RateOf(Enumerable.Range(0, 1000).Select(i => i % 100 == 99 ? 50 * TwoMs : TwoMs)));

    /// <summary>Timestamps that do not go forward (a flat time axis) give no rate.</summary>
    [Fact]
    public void A_flat_time_axis_gives_no_rate() =>
        Assert.Equal(0, RateOf(Enumerable.Repeat(0L, 100)));

    /// <summary>
    /// At 22 kHz one step is 454 or 455 ticks, which alone is 22,026 or 21,978 Hz. The mean of the
    /// steps gives the rate to the hertz.
    /// </summary>
    [Fact]
    public void A_fast_rate_is_exact_to_the_hertz()
    {
        var rate = new ImportedSampleRate();
        for (var i = 0; i < 5000; i++)
        {
            rate.Observe(Start.AddTicks(i * TimeSpan.TicksPerSecond / 22_000));
        }

        Assert.Equal(22_000, rate.Hz);
    }

    /// <summary>Only the first <see cref="ImportedSampleRate.MaxSteps"/> steps count.</summary>
    [Fact]
    public void Steps_after_the_first_ones_are_not_kept() =>
        Assert.Equal(500, RateOf(Enumerable.Repeat(TwoMs, ImportedSampleRate.MaxSteps)
            .Concat(Enumerable.Repeat(10 * TwoMs, 3 * ImportedSampleRate.MaxSteps))));

    /// <summary>Rounded to a whole hertz.</summary>
    [Fact]
    public void The_rate_is_rounded_to_a_whole_hertz() =>
        Assert.Equal(3, RateOf(Enumerable.Repeat(TimeSpan.TicksPerSecond / 3, 10)));
}
