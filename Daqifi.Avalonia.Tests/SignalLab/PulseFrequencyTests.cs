using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

public class PulseFrequencyTests
{
    private const long Start = 638_000_000_000_000_000;
    private readonly PulseFrequency _frequency = new(new PulseLevels(1, 2.3));
    private double _phase;
    private long _ticks = Start;

    /// <summary>Square pulses of 0 and 3.3 V, and the value after the last sample.</summary>
    private double Run(double hertz, double seconds, int rate = 1000)
    {
        var value = double.NaN;
        for (var n = 0; n < seconds * rate; n++)
        {
            _ticks += TimeSpan.TicksPerSecond / rate;
            _phase += hertz / rate;
            value = _frequency.Next(_ticks, _phase % 1 < 0.5 ? 0 : 3.3);
        }

        return value;
    }

    [Theory]
    [InlineData(0.5, 12)]
    [InlineData(7.5, 3)]
    [InlineData(60, 3)]
    [InlineData(225, 3)]
    public void SteadyPulses_GiveTheirFrequency(double hertz, double seconds) =>
        Assert.InRange(Run(hertz, seconds), hertz * 0.995, hertz * 1.005);

    [Fact]
    public void NoPulse_IsZero_NotBeforeTwoSeconds()
    {
        Assert.Equal(double.NaN, Run(0, 1.9));
        Assert.Equal(0, Run(0, 0.2));
    }

    [Fact]
    public void WhenThePulsesStop_TheValueFallsAtOnce_ToZero()
    {
        Run(60, 3);
        Assert.InRange(Run(0, 0.5), 1, 2.1);
        Assert.InRange(Run(0, 4.5), 0.1, 0.21);
        Assert.Equal(0, Run(0, 5.1));
        Assert.InRange(Run(60, 2), 59.7, 60.3);
    }

    [Fact]
    public void AnotherFrequency_IsThereAfterASecond()
    {
        Run(20, 3);
        Assert.InRange(Run(100, 1.1), 99, 101);
    }

    /// <summary>At 400 Hz some pulses have two samples and some three, so an app that counts them would show too few.</summary>
    [Theory]
    [InlineData(400)]
    [InlineData(480)]
    public void TooFastForTheSampleRate_HasNoResult_AndComesBack(double hertz)
    {
        Assert.Equal(double.NaN, Run(hertz, 2));
        Assert.InRange(Run(50, 2), 49.5, 50.5);
    }

    /// <summary>The last two pulses stay until there is another one, so their distance must not hide the stop.</summary>
    [Fact]
    public void AStopAfterPulsesThatWereTooFast_IsZero_AndComesBack()
    {
        for (var n = 0; n < 6; n++) { _frequency.Next(_ticks += 10_000, n % 2 == 0 ? 0 : 3.3); }
        Assert.Equal(double.NaN, Run(0, 9.9));
        Assert.Equal(0, Run(0, 0.2));
        Assert.InRange(Run(60, 2), 59.7, 60.3);
    }

    [Fact]
    public void NoiseBetweenTheLevels_IsNoPulse()
    {
        for (var n = 0; n < 3000; n++) { _frequency.Next(_ticks += 10_000, n % 2 == 0 ? 1.2 : 2.2); }
        Assert.Equal(0, _frequency.Next(_ticks += 10_000, 1.5));
    }

    /// <summary>Half a second is lost at 60 Hz. To count over the hole would give 30 to 40 Hz.</summary>
    [Fact]
    public void LostSamples_DoNotChangeTheValue()
    {
        Run(60, 3);
        _ticks += TimeSpan.TicksPerSecond / 2;
        for (var n = 0; n < 200; n++) { Assert.InRange(Run(60, 0.005), 55, 65); }
    }

    /// <summary>
    /// A sample is missing here and there, as over WiFi. Then a pulse looks a little late, and the value must not fall for it:
    /// the flow of a water meter had dips of 5 % all over the graph.
    /// </summary>
    [Fact]
    public void AMissingSampleNowAndThen_MakesNoDip()
    {
        Run(60, 3);
        for (var n = 0; n < 300; n++)
        {
            _ticks += 2 * TimeSpan.TicksPerMillisecond;
            _phase += 0.12;
            for (var i = 0; i < 20 + n % 17; i++) { Assert.InRange(Run(60, 0.001), 59.5, 60.5); }
        }
    }

    [Fact]
    public void ANewClock_StartsAgain()
    {
        Run(60, 3);
        _ticks = Start;
        Assert.Equal(double.NaN, Run(60, 0.01));
        Assert.InRange(Run(60, 2), 59.7, 60.3);
    }

    [Fact]
    public void ASineAtALowRate_IsExact()
    {
        var value = 0.0;
        for (var n = 0; n < 300; n++) { value = _frequency.Next(_ticks += TimeSpan.TicksPerSecond / 100, 1.65 + 1.65 * Math.Sin(2 * Math.PI * 9.3 * n / 100)); }
        Assert.InRange(value, 9.1, 9.5);
    }
}
