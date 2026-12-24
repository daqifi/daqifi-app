namespace Daqifi.SignalLab.Analysis;

/// <summary>A sine that stands out of the spectrum.</summary>
/// <param name="FrequencyHz">Its frequency, finer than one bin.</param>
/// <param name="Rms">Its RMS value, in the unit of the signal.</param>
/// <param name="IsTooSlow">
/// The frame has too few cycles of it to measure it: it is slower than <see cref="SpectrumFrame.LowestHz"/>.
/// The two numbers are only its place in the picture then.
/// </param>
/// <param name="IsTooFast">The same for one that is faster than <see cref="SpectrumFrame.HighestHz"/>.</param>
public readonly record struct SpectrumPeak(double FrequencyHz, double Rms, bool IsTooSlow = false, bool IsTooFast = false)
{
    public bool IsMeasured => !IsTooSlow && !IsTooFast;

    /// <summary>The height of the sine: half of its peak-to-peak value.</summary>
    public double Amplitude => Rms * Math.Sqrt(2);
}

/// <summary>One finished spectrum. It does not change, so any thread can read it.</summary>
public sealed class SpectrumFrame
{
    internal SpectrumFrame(double[] power, double sampleRateHz, WindowFunction window, double dc, double acRms, SpectrumPeak[] peaks, double noiseFloor, Harmonics? harmonics)
    {
        Power = power;
        SampleRateHz = sampleRateHz;
        Window = window.Kind;
        NoiseBandwidthBins = window.NoiseBandwidthBins;
        LowestHz = window.LowestBin * BinWidthHz;
        Dc = dc;
        AcRms = acRms;
        Peaks = peaks;
        NoiseFloor = noiseFloor;
        Harmonics = harmonics;
    }

    /// <summary>The square of the RMS value in each bin, from 0 Hz to half of the sample rate.</summary>
    public IReadOnlyList<double> Power { get; }

    public double SampleRateHz { get; }

    public WindowKind Window { get; }

    /// <summary>The width of a bin.</summary>
    public double BinWidthHz => SampleRateHz / (2 * (Power.Count - 1));

    /// <summary>The highest frequency that this sample rate can show.</summary>
    public double MaximumHz => SampleRateHz / 2;

    /// <summary>The lowest frequency of a sine that the frame can measure. It has some cycles in the frame.</summary>
    public double LowestHz { get; }

    /// <summary>
    /// The highest frequency of a sine that the frame can measure. Near half of the sample rate, a sine and its
    /// mirror image above that lie over each other, as they do near 0 Hz.
    /// </summary>
    public double HighestHz => MaximumHz - LowestHz;

    public double NoiseBandwidthBins { get; }

    /// <summary>The mean value of the signal. It is not in <see cref="Power"/>, where it would hide low frequencies.</summary>
    public double Dc { get; }

    /// <summary>
    /// The RMS value of the signal without <see cref="Dc"/>. With <see cref="SpectrumAveraging.PeakHold"/> it is not the sum of
    /// <see cref="Power"/>: the highest values of the bins are of many times, and no signal has all of them.
    /// </summary>
    public double AcRms { get; }

    /// <summary>The highest sines, the highest first.</summary>
    public IReadOnlyList<SpectrumPeak> Peaks { get; }

    /// <summary>The usual level between the sines: the median of the bins, as an RMS value.</summary>
    public double NoiseFloor { get; }

    /// <summary>
    /// The harmonics of the highest sine and the noise. Null when the frame cannot tell them, and with
    /// <see cref="SpectrumAveraging.PeakHold"/>, which has no noise of one time.
    /// </summary>
    public Harmonics? Harmonics { get; }

    /// <summary>The RMS value of the part of the signal between two frequencies, without <see cref="Dc"/>.</summary>
    public double BandRms(double fromHz, double toHz)
    {
        var first = Math.Max(0, (int)Math.Ceiling(fromHz / BinWidthHz));
        var last = Math.Min(Power.Count - 1, (int)Math.Floor(toHz / BinWidthHz));
        var sum = 0.0;
        for (var k = first; k <= last; k++) { sum += Power[k]; }
        return Math.Sqrt(sum / NoiseBandwidthBins);
    }
}
