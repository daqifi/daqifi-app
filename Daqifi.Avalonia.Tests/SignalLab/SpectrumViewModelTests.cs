using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>What the numbers of the spectrum say about the largest peak. ReferenceTests has their values.</summary>
public class SpectrumViewModelTests
{
    private const int Length = 4096;
    private readonly SpectrumViewModel _spectrum = new(null, new SignalLabSettings(), () => 0);

    [Fact]
    public void Harmonics_AreMarkedInTheList_AndAreTheThd()
    {
        _spectrum.ShowRecorded(Frame(Sum(Tone(50.07, 1), Tone(100.14, 0.01), Tone(333, 0.05), Signals.Noise(Length, 0.0005, 1))));

        Assert.Equal(["", "", "×2"], _spectrum.Peaks.Take(3).Select(p => p.Order));
        // The noise adds to the harmonic or takes from it.
        Assert.Equal("0.997 %", _spectrum.Thd);
        // The tone that is no harmonic counts as noise: 1 / 0.05 is 26 dB.
        Assert.Equal("26.0 dB", _spectrum.SignalToNoise);
        Assert.Equal("5.10 %", _spectrum.ThdAndNoise);
        Assert.True(_spectrum.HasPurity);
    }

    [Fact]
    public void SineWithNoHarmonic_HasAnUpperLimit()
    {
        _spectrum.ShowRecorded(Frame(Sum(Tone(50.07, 1), Signals.Noise(Length, 0.0005, 1))));
        Assert.StartsWith("< 0.0", _spectrum.Thd);

        // A computed sine has no noise at all. That is no reason to say 0.
        _spectrum.ShowRecorded(Frame(Tone(50.07, 1)));
        Assert.Equal(("< 0.00010 %", "—"), (_spectrum.Thd, _spectrum.SignalToNoise));
    }

    /// <summary>Noise that is higher at low frequencies has no harmonics, although it is far above the usual level there.</summary>
    [Fact]
    public void NoiseThatIsNotFlat_HasNoHarmonics()
    {
        var found = 0;
        for (var seed = 1; seed <= 100; seed++)
        {
            var noise = Signals.Noise(Length, 0.01, seed);
            for (var n = 1; n < Length; n++) { noise[n] += 0.95 * noise[n - 1]; }
            found += Frame(Sum(Tone(8.07, 1), noise)).Harmonics!.Lines.Count(h => h.IsFound);
        }

        // 900 harmonics that are not there.
        Assert.InRange(found, 0, 9);
    }

    /// <summary>A tone beside the place of a harmonic is a tone of its own, and part of the noise. A bin is 0.24 Hz.</summary>
    [Theory]
    [InlineData(100.0, true)]
    [InlineData(100.4, false)]
    [InlineData(99.6, false)]
    [InlineData(101.0, false)]
    public void ToneBesideAHarmonic_IsNoHarmonic(double hz, bool isHarmonic)
    {
        foreach (var window in new[] { WindowKind.Hann, WindowKind.BlackmanHarris, WindowKind.FlatTop })
        {
            var frame = Frame(Sum(Tone(50, 1), Tone(hz, 0.05), Signals.Noise(Length, 0.0005, 1)), window);
            Assert.Equal(isHarmonic, frame.Harmonics!.HasFound);
            Assert.InRange(frame.Harmonics.SignalToNoise, isHarmonic ? 60 : 25.5, isHarmonic ? 66 : 26.5);
            _spectrum.ShowRecorded(frame);
            Assert.Equal(isHarmonic ? "×2" : "", _spectrum.Peaks[1].Order);
            Assert.Equal(!isHarmonic, _spectrum.Thd.StartsWith('<'));
        }
    }

    /// <summary>With no window the side lobes of the sine cover the noise everywhere.</summary>
    [Fact]
    public void Noise_IsNoNumber_WhenTheWindowHidesIt()
    {
        _spectrum.ShowRecorded(Frame(Sum(Tone(50.07, 1), Signals.Noise(Length, 0.0005, 1)), WindowKind.Rectangular));
        Assert.Equal(("—", "—"), (_spectrum.SignalToNoise, _spectrum.ThdAndNoise));
    }

    [Fact]
    public void Purity_IsNotThere_WhenTheFrameCannotTell()
    {
        double[][] signals = [Tone(1.1, 1), Signals.Noise(Length, 1, 1)];
        foreach (var signal in signals)
        {
            _spectrum.ShowRecorded(Frame(signal));
            Assert.False(_spectrum.HasPurity);
        }

        _spectrum.ShowRecorded(Frame(Tone(50.07, 1), averaging: SpectrumAveraging.PeakHold));
        Assert.False(_spectrum.HasPurity);
        _spectrum.ShowRecorded(Frame(Tone(50.07, 1)));
        Assert.True(_spectrum.HasPurity);
        _spectrum.ShowRecorded(null);
        Assert.False(_spectrum.HasPurity);
    }

    /// <summary>No harmonic is below half of the rate then, so there is no THD. The noise has a value.</summary>
    [Fact]
    public void FastSine_HasNoThd()
    {
        _spectrum.ShowRecorded(Frame(Sum(Tone(300.07, 1), Signals.Noise(Length, 0.001, 1))));
        Assert.Equal("—", _spectrum.Thd);
        Assert.EndsWith(" dB", _spectrum.SignalToNoise);
    }

    /// <summary>The phone has one button for the three views, and a computer has one button for each.</summary>
    [Fact]
    public void Views_AreOneAtATime()
    {
        List<string> names = [];
        for (var n = 0; n < 4; n++)
        {
            names.Add(_spectrum.ViewName);
            Assert.Single(new[] { _spectrum.IsDecibelCurve, _spectrum.IsLinearCurve, _spectrum.IsOverTime }, isOn => isOn);
            _spectrum.NextViewCommand.Execute(null);
        }

        Assert.Equal(["dB", "LINEAR", "TIME", "dB"], names);

        // A group of buttons turns the old one off, and that must change nothing.
        _spectrum.IsOverTime = true;
        _spectrum.IsLinearCurve = false;
        Assert.True(_spectrum.IsOverTime);
    }

    /// <summary>The boxes take what the axis can show. What they can't show, the lab says.</summary>
    [Theory]
    [InlineData("20", "150", 20.0, 150.0, "")]
    [InlineData("", "", null, null, "")]
    [InlineData("0", "150", null, 150.0, "")]
    [InlineData("-5", "fast", null, null, "")]
    [InlineData("150", "20", 150.0, 20.0, "The first number must be lower")]
    [InlineData("600", "", 600.0, null, "At this sample rate there is nothing above 500.0 Hz")]
    public void Range_IsWhatTheUserTyped(string from, string to, double? fromHz, double? toHz, string hint)
    {
        _spectrum.ShowRecorded(Frame(Tone(50, 1)));
        (_spectrum.FromText, _spectrum.ToText) = (from, to);
        Assert.Equal(new FrequencyRange(fromHz, toHz), _spectrum.Range);
        Assert.StartsWith(hint, _spectrum.RangeHint);
        Assert.Equal(hint.Length == 0, _spectrum.RangeHint.Length == 0);
    }

    private static SpectrumFrame Frame(double[] signal, WindowKind window = WindowKind.Hann, SpectrumAveraging averaging = SpectrumAveraging.None) =>
        new SpectrumAnalyzer(new SpectrumSettings(Length, window, averaging)).Add(signal, 1000, Length);

    private static double[] Tone(double hz, double height) => Signals.Sine(Length, 1000, hz, height);

    private static double[] Sum(params double[][] signals) =>
        [.. Enumerable.Range(0, Length).Select(n => signals.Sum(s => s[n]))];
}
