using System.Numerics;

namespace Daqifi.SignalLab.Analysis;

/// <summary>The spectrum of a part of a recording, with all of its samples (the method of Welch).</summary>
/// <param name="Frame">The mean of the frames, or the highest value of each frequency.</param>
/// <param name="Frames">How many frames there are. Each one has half of the samples of the one before it, or more at the end of a part.</param>
/// <param name="Used">The samples that are in a frame.</param>
/// <param name="AtOtherRates">The samples that no frame can have, because they are at another sample rate.</param>
public sealed record RecordedSpectrum(SpectrumFrame Frame, int Frames, int Used, int AtOtherRates)
{
    /// <summary>The shortest frame that is worth a look.</summary>
    public const int ShortestFrame = 256;

    /// <summary>The frames must hold this part of the samples, or they get shorter.</summary>
    private const double EnoughUsed = 0.8;

    /// <summary>Two parts with a smaller difference are at the same rate: the times in a short part do not tell more.</summary>
    private const double RateTolerance = 0.005;

    /// <summary>
    /// A frame has one sample rate, and a bin has the same frequency in each frame. So when the rate changes,
    /// this uses the rate that most of the samples have. No frame goes across a gap. A frame as long as in <paramref name="settings"/>
    /// can be too long for many parts between the gaps. Then it is the longest one that leaves few samples out.
    /// Null when the shortest frame does not fit.
    /// </summary>
    public static RecordedSpectrum? Of(
        ReadOnlySpan<double> values, ReadOnlySpan<long> ticks, SpectrumSettings settings, CancellationToken cancellationToken = default)
    {
        var parts = new List<(int First, int Count, double RateHz)>();
        for (var end = ticks.Length; end >= ShortestFrame;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var timing = SampleTiming.Read(ticks[..end]);
            var count = Math.Max(1, timing.UniformCount);
            // The sample before a gap is in the part before it.
            if (count >= ShortestFrame) { parts.Add((end - count, count, timing.RateHz)); }
            end -= count;
        }

        if (parts.Count == 0) { return null; }

        var measured = parts.Sum(p => p.Count);
        parts = AtTheUsualRate(parts);
        var (_, longest, rate) = parts.MaxBy(p => p.Count);
        var length = Math.Min(settings.Length, 1 << BitOperations.Log2((uint)longest));
        var enough = EnoughUsed * parts.Sum(p => (double)p.Count);
        while (length > ShortestFrame && parts.Where(p => p.Count >= length).Sum(p => (double)p.Count) < enough) { length /= 2; }
        var isHeld = settings.Averaging == SpectrumAveraging.PeakHold;
        var analyzer = new SpectrumAnalyzer(settings with
        {
            Length = length, Averaging = isHeld ? SpectrumAveraging.PeakHold : SpectrumAveraging.Average, AverageFrames = int.MaxValue,
        });
        SpectrumFrame? newest = null;
        var (frames, used) = (0, 0);
        for (var p = parts.Count - 1; p >= 0; p--)
        {
            var (first, count, _) = parts[p];
            if (count < length) { continue; }
            var start = first;
            for (; start + length <= first + count; start += length / 2)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Each frame has the same weight, so each one counts as new.
                newest = analyzer.Add(values.Slice(start, length), rate, length);
                frames++;
            }

            // The samples after the last frame get one that ends with them. Its weight is that of the new samples in it.
            var rest = first + count - (start + length / 2);
            if (rest > 0)
            {
                newest = analyzer.Add(values.Slice(first + count - length, length), rate, 2 * rest);
                frames++;
            }

            used += count;
        }

        return new RecordedSpectrum(newest!, frames, used, measured - parts.Sum(p => p.Count));
    }

    private static List<(int First, int Count, double RateHz)> AtTheUsualRate(List<(int First, int Count, double RateHz)> parts)
    {
        var byRate = parts.OrderBy(p => p.RateHz).ToArray();
        var (from, samples, most, low, high) = (0, 0, 0, 0.0, 0.0);
        foreach (var part in byRate)
        {
            samples += part.Count;
            while (part.RateHz > byRate[from].RateHz * (1 + RateTolerance)) { samples -= byRate[from++].Count; }
            if (samples > most) { (most, low, high) = (samples, byRate[from].RateHz, part.RateHz); }
        }

        return parts.FindAll(p => p.RateHz >= low && p.RateHz <= high);
    }
}
