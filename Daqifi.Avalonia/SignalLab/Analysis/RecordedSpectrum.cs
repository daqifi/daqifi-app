using System.Numerics;

namespace Daqifi.SignalLab.Analysis;

/// <summary>The spectrum of a part of a recording, with all of its samples (the method of Welch).</summary>
/// <param name="Frame">The mean of the frames, or the highest value of each frequency.</param>
/// <param name="Frames">How many frames there are. Each one has half of the samples of the one before it.</param>
/// <param name="Used">The samples that are in a frame.</param>
/// <param name="AtOtherRates">The samples that no frame can have, because they are at another sample rate.</param>
public sealed record RecordedSpectrum(SpectrumFrame Frame, int Frames, int Used, int AtOtherRates)
{
    /// <summary>The shortest frame that is worth a look.</summary>
    public const int ShortestFrame = 256;

    /// <summary>Two parts with a smaller difference are at the same rate: the times in a short part do not tell more.</summary>
    private const double RateTolerance = 0.005;

    /// <summary>
    /// A frame has one sample rate, and a bin has the same frequency in each frame. So when the rate changes,
    /// this uses the rate that most of the samples have. No frame goes across a gap. When no part without a gap is as long as the frame of
    /// <paramref name="settings"/>, the frame is the longest one that fits. Null when that is too short.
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

            used += start - length / 2 + length - first;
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
