namespace Daqifi.SignalLab.Analysis;

/// <summary>One harmonic of the largest sine.</summary>
/// <param name="Order">2 for the one at twice the frequency.</param>
/// <param name="FrequencyHz">Its frequency.</param>
/// <param name="Rms">Its RMS value. When it is not found, the largest one that could hide in the noise there.</param>
/// <param name="IsFound">Whether it stands out of the noise.</param>
public readonly record struct Harmonic(int Order, double FrequencyHz, double Rms, bool IsFound);

/// <summary>
/// How pure the largest sine of a spectrum is: its harmonics, and all the rest. The definitions are the usual ones
/// for converters and amplifiers.
/// </summary>
/// <remarks>
/// A harmonic above half of the sample rate shows at another frequency. It is not looked for there: it counts as noise.
/// </remarks>
/// <param name="FundamentalHz">The frequency of the largest sine.</param>
/// <param name="FundamentalRms">Its RMS value.</param>
/// <param name="Lines">The harmonics from the second one, up to the tenth one or half of the sample rate.</param>
/// <param name="NoiseRms">The RMS value of all that is no harmonic. Not a number when the largest sine hides too much of it.</param>
public sealed record Harmonics(double FundamentalHz, double FundamentalRms, IReadOnlyList<Harmonic> Lines, double NoiseRms)
{
    /// <summary>The highest harmonic that is looked for.</summary>
    public const int HighestOrder = 10;

    /// <summary>A harmonic must have this many times the power of what is there without it.</summary>
    private const double OverBackground = 4;

    /// <summary>The bins on each side of a harmonic that tell the noise there, and the fewest that do.</summary>
    private const int NoiseBins = 12;
    private const int LeastNoiseBinsAtHarmonic = 8;

    /// <summary>The side lobes of a sine must be this far below the noise before a bin counts as noise.</summary>
    private const double LobesInNoise = 0.1;

    /// <summary>With fewer bins than this part, the noise of the others is a guess.</summary>
    private const double LeastNoiseBins = 0.25;

    /// <summary>Whether one harmonic was found. Else <see cref="Thd"/> is the largest value that it can have.</summary>
    public bool HasFound => Lines.Any(h => h.IsFound);

    /// <summary>Total harmonic distortion: the RMS value of the harmonics as a part of the largest sine.</summary>
    public double Thd => Lines.Count == 0 ? double.NaN : HarmonicRms / FundamentalRms;

    /// <summary>The harmonics and the noise together, as a part of the largest sine.</summary>
    public double ThdAndNoise => Math.Sqrt((HasFound ? HarmonicRms * HarmonicRms : 0) + NoiseRms * NoiseRms) / FundamentalRms;

    /// <summary>Signal to noise in decibels, without the harmonics.</summary>
    public double SignalToNoise => 20 * Math.Log10(FundamentalRms / NoiseRms);

    private double HarmonicRms
    {
        get
        {
            var hasFound = HasFound;
            return Math.Sqrt(Lines.Where(h => h.IsFound == hasFound).Sum(h => h.Rms * h.Rms));
        }
    }

    /// <summary>
    /// Null when the largest sine cannot be measured, or when it is so slow that the lobes of its harmonics touch each other.
    /// </summary>
    internal static Harmonics? Of(double[] power, WindowFunction window, double binWidthHz, IReadOnlyList<SpectrumPeak> peaks, double floor)
    {
        if (peaks.Count == 0 || !peaks[0].IsMeasured) { return null; }
        var sine = peaks[0];
        var half = window.HalfLobeBins;
        var last = power.Length - 1;
        var place = sine.FrequencyHz / binWidthHz;
        if (place < 2 * half + 2) { return null; }

        var meanOfMedian = MeanOfMedian(power, floor);
        var isTaken = new bool[power.Length];
        isTaken[0] = true;
        Take(isTaken, window, place, sine.Rms * sine.Rms, floor);
        var lines = new List<Harmonic>();
        for (var order = 2; order <= HighestOrder && order * place <= last - window.LowestBin; order++)
        {
            var bin = (int)Math.Round(order * place);
            var (sum, share) = (0.0, 0.0);
            for (var k = bin - half; k <= bin + half; k++)
            {
                sum += power[k];
                share += Square(window.Lobe(k - order * place));
            }

            var distance = Math.Max(0, bin - half - (int)Math.Round(place));
            // Noise is often higher at low frequencies. The level of only some bins can be too low by chance, so the usual one is the least.
            var noise = MedianBeside(power, bin, half, Math.Min(NoiseBins, (int)(place / 2) - half), floor) * meanOfMedian;
            var background = (2 * half + 1) * (Math.Max(noise, floor * meanOfMedian) + Square(window.SideLobeLimit(distance) * sine.Rms));
            var isFound = sum > OverBackground * background && IsAt(order * place, power, window, bin);
            // With another sine beside it, a harmonic can be as high as all that is there.
            var rms = Math.Sqrt((isFound ? sum - (2 * half + 1) * noise : Math.Max(sum, OverBackground * background)) / share);
            lines.Add(new Harmonic(order, order * sine.FrequencyHz, rms, isFound));
            if (isFound) { Take(isTaken, window, order * place, rms * rms, floor); }
        }

        return new Harmonics(sine.FrequencyHz, sine.Rms, lines, NoiseOf(power, isTaken, window, meanOfMedian));
    }

    /// <summary>
    /// Whether the highest bin of a lobe at <paramref name="bin"/> is of a sine at <paramref name="place"/>, less than one bin
    /// away. The list of peaks uses the same limit. Another sine beside it is no harmonic: it is part of the noise.
    /// </summary>
    private static bool IsAt(double place, double[] power, WindowFunction window, int bin)
    {
        var highest = bin;
        for (var k = bin - window.HalfLobeBins; k <= bin + window.HalfLobeBins; k++)
        {
            if (power[k] > power[highest]) { highest = k; }
        }

        // Else it is the side of a sine that is farther away.
        if (highest + 1 >= power.Length || power[highest - 1] > power[highest] || power[highest + 1] > power[highest]) { return false; }
        return Math.Abs(highest + SpectrumAnalyzer.OffsetOf(power, window, highest) - place) < 1;
    }

    /// <summary>
    /// The mean of noise as a part of its median: 1 / ln 2 in one frame, and nearer to 1 in a mean of many frames.
    /// </summary>
    private static double MeanOfMedian(double[] power, double median)
    {
        if (!(median > 0)) { return 1; }
        // The bins of the sines are far above this, and those of noise are not.
        var (sum, count) = (0.0, 0);
        for (var k = 1; k < power.Length; k++)
        {
            if (power[k] > 12 * median) { continue; }
            sum += power[k];
            count++;
        }

        return Math.Clamp(sum / count / median, 1, 1 / Math.Log(2));
    }

    /// <summary>The median of the bins on both sides of the lobe at <paramref name="bin"/>, or <paramref name="usual"/> when there are too few.</summary>
    /// <param name="reach">How many bins on each side: not as far as the lobe of the next harmonic.</param>
    private static double MedianBeside(double[] power, int bin, int half, int reach, double usual)
    {
        Span<double> beside = stackalloc double[2 * NoiseBins];
        var count = 0;
        for (var distance = half + 1; distance <= half + reach; distance++)
        {
            if (bin - distance > 0) { beside[count++] = power[bin - distance]; }
            if (bin + distance < power.Length) { beside[count++] = power[bin + distance]; }
        }

        return count < LeastNoiseBinsAtHarmonic ? usual : OrderStatistics.Median(beside[..count]);
    }

    /// <summary>Takes the bins that a sine reaches out of the noise.</summary>
    private static void Take(bool[] isTaken, WindowFunction window, double place, double power, double floor)
    {
        var bin = (int)Math.Round(place);
        for (var distance = 0; distance < isTaken.Length; distance++)
        {
            // Also the sine at the negative frequency, whose lobes come back from 0 Hz.
            if (distance > window.HalfLobeBins && power * Square(2 * window.SideLobeLimit(distance)) < LobesInNoise * floor) { return; }
            if (bin - distance >= 0) { isTaken[bin - distance] = true; }
            if (bin + distance < isTaken.Length) { isTaken[bin + distance] = true; }
        }
    }

    /// <summary>The bins that are taken have noise too: as much as the bins on both sides of them.</summary>
    private static double NoiseOf(double[] power, bool[] isTaken, WindowFunction window, double meanOfMedian)
    {
        var sum = 0.0;
        var free = 0;
        for (var k = 1; k < power.Length; k++)
        {
            if (isTaken[k]) { continue; }
            sum += power[k];
            free++;
        }

        if (free < LeastNoiseBins * power.Length) { return double.NaN; }
        var beside = new double[power.Length];
        for (var first = 1; first < power.Length; first++)
        {
            if (!isTaken[first]) { continue; }
            var end = first;
            while (end < power.Length && isTaken[end]) { end++; }
            var count = 0;
            var width = Math.Max(16, end - first);
            for (var k = Math.Max(1, first - width); k < Math.Min(power.Length, end + width); k++)
            {
                if (isTaken[k]) { continue; }
                beside[count++] = power[k];
            }

            // Not the mean: a tone in these bins is counted already, where it is.
            if (count > 0) { sum += OrderStatistics.Median(beside.AsSpan(0, count)) * meanOfMedian * (end - first); }
            first = end;
        }

        return Math.Sqrt(sum / window.NoiseBandwidthBins);
    }

    private static double Square(double value) => value * value;
}
