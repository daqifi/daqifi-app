namespace Daqifi.SignalLab.Analysis;

/// <summary>What the spectrum does with the frames before the newest one.</summary>
public enum SpectrumAveraging
{
    /// <summary>Shows the newest frame only.</summary>
    None,

    /// <summary>Shows the mean power of the last frames: the noise gets smooth, and a steady sine stays.</summary>
    Average,

    /// <summary>Keeps the highest value that each frequency had.</summary>
    PeakHold
}

/// <summary>How a spectrum is made.</summary>
/// <param name="Length">Samples in a frame, a power of two. More samples give narrower bins and a slower answer.</param>
/// <param name="AverageFrames">
/// How many frames <see cref="SpectrumAveraging.Average"/> reaches back. The mean and the RMS value reach back as far also with
/// <see cref="SpectrumAveraging.PeakHold"/>.
/// </param>
public sealed record SpectrumSettings(
    int Length = 4096,
    WindowKind Window = WindowKind.Hann,
    SpectrumAveraging Averaging = SpectrumAveraging.None,
    int AverageFrames = 8)
{
    /// <summary>The lengths that the app offers.</summary>
    public static IReadOnlyList<int> Lengths { get; } = [256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536];
}

/// <summary>
/// Makes spectra of one signal, and averages them. It knows no channel and no clock. One thread at a
/// time can use it.
/// </summary>
public sealed class SpectrumAnalyzer
{
    /// <summary>The most sines that a frame lists.</summary>
    public const int MaximumPeaks = 8;

    /// <summary>A sine must have this many times the power of the noise floor: 13 dB.</summary>
    private const double PeakOverNoise = 20;

    /// <summary>A sine must have this many times the power of the side lobes of a higher sine there.</summary>
    private const double PeakOverSideLobes = 4;

    /// <summary>The power of rounding errors, as a part of the power of the signal: -240 dB.</summary>
    private const double RoundingFloor = 1e-24;

    private readonly WindowFunction _window;
    private readonly RealFft _fft;
    private readonly double[] _windowed;
    private readonly double[] _newest;
    private readonly double[] _power;
    private readonly double[] _work;
    private double _dc;
    private double _acPower;
    private double _rate;
    private long _samplesSeen;

    public SpectrumAnalyzer(SpectrumSettings settings)
    {
        Settings = settings;
        _fft = new RealFft(settings.Length);
        _window = new WindowFunction(settings.Window, settings.Length);
        _windowed = new double[settings.Length];
        _newest = new double[_fft.BinCount];
        _power = new double[_fft.BinCount];
        _work = new double[_fft.BinCount];
    }

    public SpectrumSettings Settings { get; }

    /// <summary>Forgets the average and the held peaks.</summary>
    public void Reset() => _samplesSeen = 0;

    /// <summary>
    /// Adds a frame. Frames can overlap: <paramref name="newSamples"/> says how many of the samples were
    /// not in the frame before, so the average reaches back the same time at any overlap.
    /// </summary>
    public SpectrumFrame Add(ReadOnlySpan<double> samples, double sampleRateHz, int newSamples)
    {
        Include(samples, sampleRateHz, newSamples);
        return Result();
    }

    /// <summary>Adds a frame as <see cref="Add"/> does, for a caller that wants only the <see cref="Result"/> of many of them.</summary>
    public void Include(ReadOnlySpan<double> samples, double sampleRateHz, int newSamples)
    {
        // Another rate has other frequencies in the same bins. Two estimates of one rate differ by far less.
        if (Math.Abs(sampleRateHz - _rate) > _rate * 0.001) { Reset(); }
        _rate = sampleRateHz;
        Merge(Transform(samples), Math.Clamp(newSamples, 1, Settings.Length));
    }

    /// <summary>The spectrum of the frames until now.</summary>
    public SpectrumFrame Result()
    {
        var peaks = FindPeaks(out var floor);
        var harmonics = Settings.Averaging == SpectrumAveraging.PeakHold ? null : Harmonics.Of(_power, _window, _rate / Settings.Length, peaks, floor);
        return new SpectrumFrame([.. _power], _rate, _window, _dc, Math.Sqrt(_acPower / _window.NoiseBandwidthBins), peaks, Math.Sqrt(floor), harmonics);
    }

    /// <summary>The bins of the newest frame alone, without an average. The next frame changes them.</summary>
    public ReadOnlySpan<double> NewestPower => _newest;

    /// <summary>The power of a band is the sum of its bins divided by this.</summary>
    internal double NoiseBandwidthBins => _window.NoiseBandwidthBins;

    /// <summary>Makes <see cref="NewestPower"/> of <paramref name="samples"/>, and nothing else.</summary>
    /// <returns>The mean, with the weights of the window.</returns>
    public double Transform(ReadOnlySpan<double> samples)
    {
        var length = Settings.Length;
        if (samples.Length != length) { throw new ArgumentException($"Needs {length} samples.", nameof(samples)); }

        // The mean with the weights of the window. Taking it away makes the bin at 0 Hz exactly 0, so a
        // large constant voltage does not leak into the low frequencies.
        var window = _window.Values;
        var weighted = 0.0;
        for (var n = 0; n < length; n++) { weighted += window[n] * samples[n]; }
        var mean = weighted / _window.Sum;
        for (var n = 0; n < length; n++) { _windowed[n] = window[n] * (samples[n] - mean); }

        _fft.Power(_windowed, _newest);

        // To the square of an RMS value. A sine has half of itself at the negative frequency, but the
        // bins at 0 Hz and at half of the rate have no such partner.
        var scale = 1 / (_window.Sum * _window.Sum);
        _newest[0] *= scale;
        _newest[^1] *= scale;
        for (var k = 1; k < _newest.Length - 1; k++) { _newest[k] *= 2 * scale; }
        return mean;
    }

    private void Merge(double mean, int newSamples)
    {
        var first = _samplesSeen == 0;
        _samplesSeen = first ? Settings.Length : _samplesSeen + newSamples;
        var acPower = 0.0;
        for (var k = 1; k < _newest.Length; k++) { acPower += _newest[k]; }
        if (first || Settings.Averaging == SpectrumAveraging.None)
        {
            _newest.CopyTo(_power, 0);
            (_dc, _acPower) = (mean, acPower);
            return;
        }

        // A reach of one frame is the newest one, also when it has samples of the one before it.
        // Else the plain mean of all the frames until there are enough, then the older ones fade.
        var reach = Math.Min(_samplesSeen, (long)Settings.AverageFrames * Settings.Length);
        var share = Settings.AverageFrames == 1 ? 1 : (double)newSamples / reach;
        _dc += (mean - _dc) * share;
        _acPower += (acPower - _acPower) * share;
        if (Settings.Averaging == SpectrumAveraging.PeakHold)
        {
            for (var k = 0; k < _power.Length; k++) { _power[k] = Math.Max(_power[k], _newest[k]); }
            return;
        }

        for (var k = 0; k < _power.Length; k++) { _power[k] += (_newest[k] - _power[k]) * share; }
    }

    private SpectrumPeak[] FindPeaks(out double floor)
    {
        _power.CopyTo(_work, 0);
        floor = OrderStatistics.Median(_work);
        var highest = 0.0;
        foreach (var power in _power) { highest = Math.Max(highest, power); }
        // Below this the bins hold only the rounding of the numbers, in which a clean signal has "peaks" too.
        var threshold = Math.Max(floor * PeakOverNoise, (_dc * _dc + highest) * RoundingFloor);

        // The highest local maximum, then the next one that is not a side lobe of those before it.
        Span<(int Bin, double Power)> found = stackalloc (int, double)[MaximumPeaks];
        var count = 0;
        var halfLobe = _window.HalfLobeBins;
        while (count < MaximumPeaks)
        {
            var best = -1;
            for (var k = 1; k < _power.Length; k++)
            {
                var power = _power[k];
                if (power <= threshold || (best >= 0 && power <= _power[best])
                    || power < _power[k - 1] || (k + 1 < _power.Length && power <= _power[k + 1])) { continue; }
                if (IsPartOfHigher(k, power, found[..count], halfLobe)) { continue; }
                best = k;
            }

            if (best < 0) { break; }
            found[count++] = (best, _power[best]);
        }

        var peaks = new SpectrumPeak[count];
        for (var i = 0; i < count; i++)
        {
            var (bin, power) = found[i];
            // It still hides its own side lobes from the search, and the user must know that it is there.
            var isTooSlow = bin < _window.LowestBin;
            var isTooFast = bin > _power.Length - 1 - _window.LowestBin;
            peaks[i] = isTooSlow || isTooFast
                ? new SpectrumPeak(bin * _rate / Settings.Length, Math.Sqrt(power), isTooSlow, isTooFast)
                : Interpolate(bin);
        }

        return peaks;
    }

    private bool IsPartOfHigher(int bin, double power, ReadOnlySpan<(int Bin, double Power)> higher, int halfLobe)
    {
        foreach (var (at, peak) in higher)
        {
            var distance = Math.Abs(bin - at);
            if (distance <= halfLobe) { return true; }
            // The sine at the negative frequency has side lobes too.
            var lobes = _window.SideLobeLimit(distance) + _window.SideLobeLimit(bin + at);
            if (power < peak * lobes * lobes * PeakOverSideLobes) { return true; }
        }

        return false;
    }

    private SpectrumPeak Interpolate(int bin)
    {
        var offset = OffsetOf(_power, _window, bin);
        return new SpectrumPeak((bin + offset) * _rate / Settings.Length, Math.Sqrt(_power[bin]) / _window.Lobe(offset));
    }

    /// <summary>How far, in bins, the sine is from <paramref name="bin"/>, which is higher than the two beside it.</summary>
    internal static double OffsetOf(double[] power, WindowFunction window, int bin)
    {
        var side = power[bin + 1] > power[bin - 1] ? 1 : -1;
        return side * window.OffsetFromRatio(Math.Sqrt(power[bin + side] / power[bin]));
    }
}
