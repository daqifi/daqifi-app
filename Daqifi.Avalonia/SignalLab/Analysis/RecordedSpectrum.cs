using System.Numerics;

namespace Daqifi.SignalLab.Analysis;

/// <summary>Gives all the samples of a part of a recording, in blocks and in the order of their time. Each call gives the same ones.</summary>
public delegate void SampleSource(SampleTaker take);

public delegate void SampleTaker(ReadOnlySpan<double> values, ReadOnlySpan<long> ticks);

/// <summary>The spectrum of a part of a recording, with all of its samples (the method of Welch).</summary>
/// <param name="Frame">The mean of the frames, or the highest value of each frequency.</param>
/// <param name="Frames">How many frames there are. Each one has half of the samples of the one before it, or more at the end of a part.</param>
/// <param name="Used">The samples that are in a frame.</param>
/// <param name="AtOtherRates">The samples that no frame can have, because they are at another sample rate.</param>
/// <param name="OverTime">How the spectrum changes in the part, when that was asked for.</param>
public sealed record RecordedSpectrum(SpectrumFrame Frame, int Frames, long Used, long AtOtherRates, Spectrogram? OverTime = null)
{
    /// <summary>The shortest frame that is worth a look.</summary>
    public const int ShortestFrame = 256;

    /// <summary>The frames must hold this part of the samples, or they get shorter.</summary>
    private const double EnoughUsed = 0.8;

    /// <summary>Two parts with a smaller difference are at the same rate: the times in a short part do not tell more.</summary>
    private const double RateTolerance = 0.005;

    /// <summary>The spectrum of samples that are in the memory.</summary>
    public static RecordedSpectrum? Of(
        double[] values, long[] ticks, SpectrumSettings settings, CancellationToken cancellationToken = default, int columns = 0, FrequencyRange range = default)
    {
        var parts = new SampleParts(ShortestFrame);
        parts.Feed(ticks);
        parts.End();
        return Of(parts, take => take(values, ticks), settings, cancellationToken, columns, range);
    }

    /// <summary>
    /// A frame has one sample rate, and a bin has the same frequency in each frame. So when the rate changes,
    /// this uses the rate that most of the samples have. No frame goes across a gap. A frame as long as in <paramref name="settings"/>
    /// can be too long for many parts between the gaps. Then it is the longest one that leaves few samples out.
    /// Null when the shortest frame does not fit.
    /// </summary>
    /// <param name="all">The parts of <paramref name="source"/> that have <see cref="ShortestFrame"/> samples or more.</param>
    /// <param name="source">The samples. It is read one time.</param>
    /// <param name="columns">The columns of <see cref="OverTime"/>, or 0 for none.</param>
    /// <param name="range">The frequencies of <see cref="OverTime"/>. <see cref="Frame"/> has all of them.</param>
    public static RecordedSpectrum? Of(
        SampleParts all, SampleSource source, SpectrumSettings settings, CancellationToken cancellationToken, int columns = 0, FrequencyRange range = default)
    {
        if (all.Parts.Count == 0) { return null; }

        var measured = all.Parts.Sum(p => p.Count);
        var parts = AtTheUsualRate(all.Parts);
        var rate = parts.MaxBy(p => p.Count).RateHz;
        var length = LengthFor(parts, settings.Length);

        var isHeld = settings.Averaging == SpectrumAveraging.PeakHold;
        var analyzer = new SpectrumAnalyzer(settings with
        {
            Length = length, Averaging = isHeld ? SpectrumAveraging.PeakHold : SpectrumAveraging.Average, AverageFrames = int.MaxValue,
        });
        var frames = 0;
        // Each frame has the same weight, so each one counts as new. The weight of the last one of a part is that of its new samples.
        var cutters = new List<FrameCutter>
        {
            new(length, length / 2, (values, _, rest) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                analyzer.Include(values, rate, rest == 0 ? length : 2 * rest);
                frames++;
            }),
        };

        Spectrogram? overTime = null;
        if (columns > 0)
        {
            overTime = new Spectrogram(columns, Math.Max(1, (all.LastTicks - all.FirstTicks) / Math.Max(1, columns - 1) + 1), range);
            cutters.Add(CutterOf(overTime, settings with { Length = length }, rate, cancellationToken));
        }

        var used = parts.FindAll(p => p.Count >= length);
        Cut(source, used, cutters, cancellationToken);
        overTime?.EndAt(all.LastTicks);
        return new RecordedSpectrum(analyzer.Result(), frames, used.Sum(p => p.Count), measured - parts.Sum(p => p.Count), overTime);
    }

    /// <summary>The length of a frame: <paramref name="wanted"/>, or the longest one that leaves few samples of the parts out.</summary>
    internal static int LengthFor(List<SamplePart> parts, int wanted)
    {
        var length = (int)Math.Min(wanted, 1L << BitOperations.Log2((ulong)parts.Max(p => p.Count)));
        var enough = EnoughUsed * parts.Sum(p => (double)p.Count);
        while (length > ShortestFrame && parts.Where(p => p.Count >= length).Sum(p => (double)p.Count) < enough) { length /= 2; }
        return length;
    }

    /// <summary>
    /// The columns have all of the time from the first sample to the last one. A frame is at the time of its middle, so half
    /// of a frame at each end of a part is empty.
    /// </summary>
    private static FrameCutter CutterOf(Spectrogram overTime, SpectrumSettings settings, double rate, CancellationToken cancellationToken)
    {
        // Each column has a frame, and each sample is in two frames or more.
        var hop = (int)Math.Clamp(overTime.SecondsPerColumn * rate, 1, settings.Length / 2);
        var analyzer = new SpectrumAnalyzer(settings with { Averaging = SpectrumAveraging.None });
        var last = long.MinValue;
        return new FrameCutter(settings.Length, hop, (values, middle, _) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            analyzer.Transform(values);
            // Two frames of one part are half of a frame apart at most, and those of two parts a whole one at least.
            var isContinuous = last != long.MinValue && middle > last && middle - last < 0.75 * settings.Length * TimeSpan.TicksPerSecond / rate;
            overTime.Add(middle, analyzer.NewestPower, rate, isContinuous);
            last = middle;
        });
    }

    /// <summary>Gives the samples of <paramref name="parts"/> to each of <paramref name="cutters"/>.</summary>
    internal static void Cut(SampleSource source, List<SamplePart> parts, List<FrameCutter> cutters, CancellationToken cancellationToken)
    {
        var (at, next) = (0L, 0);
        source((values, ticks) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blockEnd = at + values.Length;
            while (next < parts.Count && parts[next].First < blockEnd)
            {
                var end = parts[next].First + parts[next].Count;
                var from = (int)Math.Max(0, parts[next].First - at);
                var to = (int)Math.Min(values.Length, end - at);
                foreach (var cutter in cutters) { cutter.Feed(values[from..to], ticks[from..to]); }
                if (end > blockEnd) { break; }
                foreach (var cutter in cutters) { cutter.EndPart(); }
                next++;
            }

            at = blockEnd;
        });
    }

    /// <summary>The parts at the sample rate that most of the samples have.</summary>
    internal static List<SamplePart> AtTheUsualRate(IReadOnlyList<SamplePart> parts)
    {
        var byRate = parts.OrderBy(p => p.RateHz).ToArray();
        var (from, samples, most, low, high) = (0, 0L, 0L, 0.0, 0.0);
        foreach (var part in byRate)
        {
            samples += part.Count;
            while (part.RateHz > byRate[from].RateHz * (1 + RateTolerance)) { samples -= byRate[from++].Count; }
            if (samples > most) { (most, low, high) = (samples, byRate[from].RateHz, part.RateHz); }
        }

        return [.. parts.Where(p => p.RateHz >= low && p.RateHz <= high)];
    }
}
