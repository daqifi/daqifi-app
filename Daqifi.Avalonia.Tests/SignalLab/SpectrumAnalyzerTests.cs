using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The numbers of the spectrum against signals whose answer is known (docs/signal-lab.md, N1 to N5).</summary>
public class SpectrumAnalyzerTests
{
    private const double Rate = 1000;

    public static TheoryData<WindowKind> Windows => [.. Enum.GetValues<WindowKind>()];

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(256)]
    [InlineData(1024)]
    public void Fft_AgreesWithADirectTransform(int length)
    {
        var input = Signals.Noise(length, 1, seed: length);
        var fft = new RealFft(length);
        var actual = new double[fft.BinCount];
        fft.Power(input, actual);

        var expected = new double[fft.BinCount];
        for (var k = 0; k < expected.Length; k++)
        {
            double re = 0, im = 0;
            for (var n = 0; n < length; n++)
            {
                // The angle from a whole number below N, so that the reference has no error of a large angle.
                var angle = 2 * Math.PI * ((long)k * n % length) / length;
                re += input[n] * Math.Cos(angle);
                im -= input[n] * Math.Sin(angle);
            }

            expected[k] = re * re + im * im;
        }

        var limit = expected.Max() * 1e-9;
        for (var k = 0; k < expected.Length; k++) { Assert.InRange(actual[k], expected[k] - limit, expected[k] + limit); }
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public void SineInTheCentreOfABin_HasItsAmplitude(WindowKind kind)
    {
        const int length = 4096;
        var frequency = 410 * Rate / length;
        var frame = Analyze(new SpectrumSettings(length, kind), Signals.Sine(length, Rate, frequency, 2.5, dc: 1.2));

        Assert.Equal(2.5, Math.Sqrt(2 * frame.Power[410]), 2.5 * 0.001);
        Assert.Equal(2.5, frame.Peaks[0].Amplitude, 2.5 * 0.001);
        Assert.Equal(frequency, frame.Peaks[0].FrequencyHz, 0.001 * frame.BinWidthHz);
        Assert.Equal(1.2, frame.Dc, 1e-3);
        Assert.Single(frame.Peaks);
    }

    [Theory]
    [InlineData(WindowKind.Hann, 0.05, 0.01)]
    [InlineData(WindowKind.BlackmanHarris, 0.05, 0.01)]
    [InlineData(WindowKind.FlatTop, 0.05, 0.002)]
    public void SineBetweenTwoBins_HasItsFrequencyAndAmplitude(WindowKind kind, double binError, double amplitudeError)
    {
        const int length = 4096;
        var settings = new SpectrumSettings(length, kind);
        for (var step = 0; step <= 40; step++)
        {
            var bins = 300 + step / 40.0;
            var frame = Analyze(settings, Signals.Sine(length, Rate, bins * Rate / length, 1, phase: step));
            var peak = frame.Peaks[0];

            Assert.InRange(peak.FrequencyHz / frame.BinWidthHz - bins, -binError, binError);
            Assert.InRange(peak.Amplitude, 1 - amplitudeError, 1 + amplitudeError);
            // A clean sine has no second peak: its side lobes are not listed.
            Assert.Single(frame.Peaks);
        }
    }

    /// <summary>
    /// A frame with less than some cycles of a sine cannot tell it from DC. Each number that is not marked as
    /// too slow is right, wherever in its cycle the frame starts.
    /// </summary>
    [Theory]
    [InlineData(WindowKind.Hann, 0.02, 0.01)]
    [InlineData(WindowKind.BlackmanHarris, 0.02, 0.01)]
    [InlineData(WindowKind.FlatTop, 0.05, 0.002)]
    public void SineNearDc_IsMeasured_OrMarkedAsTooSlow(WindowKind kind, double binError, double amplitudeError)
    {
        const int length = 1024;
        var settings = new SpectrumSettings(length, kind);
        var measured = 0;
        for (var bins = 0.5; bins < 9; bins += 0.05)
        {
            for (var phase = 0.0; phase < Math.PI; phase += Math.PI / 8)
            {
                var frame = Analyze(settings, Signals.Sine(length, Rate, bins * Rate / length, 1, phase, dc: 1.2));
                var peak = frame.Peaks[0];
                if (peak.IsTooSlow)
                {
                    Assert.True(bins * frame.BinWidthHz < frame.LowestHz);
                    continue;
                }

                measured++;
                Assert.InRange(peak.FrequencyHz / frame.BinWidthHz - bins, -binError, binError);
                Assert.InRange(peak.Amplitude, 1 - amplitudeError, 1 + amplitudeError);
                Assert.InRange(frame.Dc, 1.2 - 0.03, 1.2 + 0.03);
            }
        }

        Assert.True(measured > 500);
    }

    /// <summary>One cycle in the frame, with its top at the start. This gave a peak at 1.5 bins with 0.59 of the height.</summary>
    [Fact]
    public void OneCycle_IsTooSlow_AndALongerFrameMeasuresIt()
    {
        const double frequency = Rate / 4096;
        var signal = Signals.Sine(16384, Rate, frequency, 1, phase: Math.PI / 2, dc: 1.2);
        Assert.True(Assert.Single(Analyze(new SpectrumSettings(4096), signal[..4096]).Peaks).IsTooSlow);

        var frame = Analyze(new SpectrumSettings(16384), signal);
        var peak = Assert.Single(frame.Peaks);
        Assert.False(peak.IsTooSlow);
        Assert.Equal(frequency, peak.FrequencyHz, 0.05 * frame.BinWidthHz);
        Assert.Equal(1, peak.Amplitude, 0.01);
        Assert.Equal(1.2, frame.Dc, 0.01);
    }

    /// <summary>
    /// Near half of the rate a sine lies over its mirror image. This gave no peak at all, or one that was up to
    /// 1.5 bins and 85 % wrong.
    /// </summary>
    [Theory]
    [MemberData(nameof(Windows))]
    public void SineNearHalfOfTheRate_IsMarkedAsTooFast(WindowKind kind)
    {
        const int length = 1024;
        for (var phase = 0.0; phase < Math.PI; phase += Math.PI / 8)
        {
            var frame = Analyze(new SpectrumSettings(length, kind), Signals.Sine(length, Rate, 511.3 * Rate / length, 1, phase));
            var peak = frame.Peaks[0];
            Assert.True(peak.IsTooFast);
            Assert.False(peak.IsMeasured);
            Assert.True(frame.HighestHz < 511.3 * frame.BinWidthHz);
        }
    }

    [Fact]
    public void SmallSineNextToALargeOne_IsFoundWithBlackmanHarris()
    {
        const int length = 4096;
        var signal = Signals.Add(
            Signals.Sine(length, Rate, 100.07, 1),
            Signals.Sine(length, Rate, 130.19, 0.001));
        var frame = Analyze(new SpectrumSettings(length, WindowKind.BlackmanHarris), signal);

        Assert.Equal(2, frame.Peaks.Count);
        Assert.Equal(130.19, frame.Peaks[1].FrequencyHz, 0.05 * frame.BinWidthHz);
        Assert.InRange(20 * Math.Log10(frame.Peaks[1].Amplitude / 0.001), -0.5, 0.5);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public void WhiteNoise_HasItsPowerInEachBand(WindowKind kind)
    {
        const int length = 1024;
        const int frames = 200;
        var noise = Signals.Noise(length * frames, 0.5, seed: 7);
        var analyzer = new SpectrumAnalyzer(new SpectrumSettings(length, kind, SpectrumAveraging.Average, frames));
        SpectrumFrame frame = null!;
        for (var i = 0; i < frames; i++) { frame = analyzer.Add(noise.AsSpan(i * length, length), Rate, length); }

        // Half of the band has half of the power. In power, 3 %.
        var half = Math.Pow(frame.BandRms(125, 375), 2) / (0.25 / 2);
        Assert.InRange(half, 0.97, 1.03);
        Assert.Empty(frame.Peaks);
    }

    [Fact]
    public void Average_ReachesBackTheSameTimeAtAnyOverlap()
    {
        const int length = 1024;
        var quiet = Signals.Noise(length * 40, 0.01, seed: 1);
        var loud = Signals.Sine(length * 40, Rate, 100, 1);
        var signal = quiet.Concat(loud).ToArray();

        double PowerAfter(int hop, int framesOfLoud)
        {
            var analyzer = new SpectrumAnalyzer(new SpectrumSettings(length, WindowKind.Hann, SpectrumAveraging.Average, 8));
            SpectrumFrame frame = null!;
            for (var end = length; end <= length * (40 + framesOfLoud); end += hop)
            {
                frame = analyzer.Add(signal.AsSpan(end - length, length), Rate, hop);
            }

            return Math.Pow(frame.BandRms(90, 110), 2);
        }

        // After 8 frames of the new signal: 1 - 1/e of the way, whatever the overlap.
        Assert.Equal(PowerAfter(length, 8), PowerAfter(length / 16, 8), 0.05);
        Assert.InRange(PowerAfter(length / 16, 8), 0.27, 0.37);
    }

    [Fact]
    public void PeakHold_KeepsASineThatWentAway()
    {
        const int length = 1024;
        var analyzer = new SpectrumAnalyzer(new SpectrumSettings(length, WindowKind.Hann, SpectrumAveraging.PeakHold));
        analyzer.Add(Signals.Sine(length, Rate, 100, 1), Rate, length);
        var frame = analyzer.Add(Signals.Sine(length, Rate, 300, 0.5), Rate, length);

        Assert.Equal([100, 300], frame.Peaks.Select(p => Math.Round(p.FrequencyHz)));

        analyzer.Reset();
        frame = analyzer.Add(Signals.Sine(length, Rate, 300, 0.5), Rate, length);
        Assert.Equal(300, Assert.Single(frame.Peaks).FrequencyHz, 0.1);
    }

    [Fact]
    public void AnotherSampleRate_StartsTheAverageAgain()
    {
        const int length = 1024;
        var analyzer = new SpectrumAnalyzer(new SpectrumSettings(length, WindowKind.Hann, SpectrumAveraging.PeakHold));
        analyzer.Add(Signals.Sine(length, 1000, 100, 1), 1000, length);
        var frame = analyzer.Add(Signals.Sine(length, 500, 100, 1), 500, length);

        Assert.Equal(100, Assert.Single(frame.Peaks).FrequencyHz, 0.1);
    }

    [Fact]
    public void AConstantOrEmptySignal_HasNoPeakAndNoNaN()
    {
        foreach (var value in new[] { 0.0, 3.3 })
        {
            var frame = Analyze(new SpectrumSettings(256), [.. Enumerable.Repeat(value, 256)]);
            Assert.Empty(frame.Peaks);
            Assert.All(frame.Power, p => Assert.True(double.IsFinite(p)));
            Assert.Equal(value, frame.Dc, 1e-12);
        }
    }

    private static SpectrumFrame Analyze(SpectrumSettings settings, double[] signal) =>
        new SpectrumAnalyzer(settings).Add(signal, Rate, signal.Length);
}
