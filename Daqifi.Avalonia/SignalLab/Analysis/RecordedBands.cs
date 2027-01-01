using System.Numerics;

namespace Daqifi.SignalLab.Analysis;

/// <summary>The level of a band at one time.</summary>
/// <param name="IsStart">Samples are missing between this one and the one before it, so no line goes there.</param>
public readonly record struct BandMoment(long Ticks, double Rms, bool IsStart);

/// <summary>What one band has of a signal.</summary>
/// <param name="Rms">The RMS value of the part of the signal that is in the band, over all the time.</param>
/// <param name="Highest">The highest RMS value of one frame.</param>
/// <param name="HighestTicks">The time in the middle of that frame.</param>
/// <param name="FrameSeconds">How long a frame is. A narrow band at a low frequency needs a long one.</param>
/// <param name="OverTime">How the level changes, in the order of the time.</param>
public sealed record BandLevel(FrequencyBand Band, double Rms, double Highest, long HighestTicks, double FrameSeconds, IReadOnlyList<BandMoment> OverTime)
{
    public LevelTrend Trend { get; } = new(OverTime, FrameSeconds);
}

/// <summary>A level over time, for a graph.</summary>
/// <param name="FrameSeconds">The time that one moment is made from. The time of the moment is the middle of it.</param>
/// <param name="Span">The time that the graph must show. Null is that of the moments.</param>
public sealed record LevelTrend(IReadOnlyList<BandMoment> Moments, double FrameSeconds, (long From, long To)? Span = null);

/// <summary>The levels of a part of a recording in bands of frequencies.</summary>
/// <param name="Levels">The bands that the samples can show.</param>
/// <param name="TooSlow">Bands of the user that need a longer part without a gap.</param>
/// <param name="TooFast">Bands of the user that go above half of the sample rate.</param>
/// <param name="AcRms">The RMS value of all the samples without their mean.</param>
/// <param name="Used">The samples that are in a frame.</param>
/// <param name="AtOtherRates">The samples that no frame can have, because they are at another sample rate.</param>
/// <remarks>
/// The level is the sum of the power in the bins of the band, with a Hann window and frames that overlap by a half. So a band
/// has sharp ends, and the powers of bands that touch each other add up to that of the signal. An instrument with the filters of IEC 61260
/// has ends that are less sharp: it shows a tone near an end in both bands. This is not such an instrument, and nobody tested it as one.
/// </remarks>
public sealed record RecordedBands(
    IReadOnlyList<BandLevel> Levels, IReadOnlyList<FrequencyBand> TooSlow, IReadOnlyList<FrequencyBand> TooFast, double RateHz, double AcRms, long Used, long AtOtherRates)
{
    /// <summary>The longest frame. With more, one band would take most of the time.</summary>
    private const int LongestFrame = 65536;

    /// <summary>A band has this many bins. The window puts a tone in four of them, so with fewer most of a tone could be outside.</summary>
    private const double BinsInBand = 8;

    /// <summary>A frame of a fast band is not shorter than this. It is how long a sound level meter looks back in its fast mode.</summary>
    private const double ShortestSeconds = 0.125;

    /// <summary>The rate comes from the clock of the board, so a band that ends at half of it can be a hair above that.</summary>
    private const double RateTolerance = 1e-4;

    /// <summary>How long a part without a gap must be for a band.</summary>
    public static double SecondsFor(FrequencyBand band) => Math.Max(BinsInBand / band.WidthHz, 3 / band.FromHz);

    /// <summary>Whether a longer part would show the band. If not, only a lower sample rate does.</summary>
    public bool IsLongerPartEnough(FrequencyBand band) => SecondsFor(band) * RateHz <= LongestFrame;

    /// <summary>The levels of samples that are in the memory.</summary>
    public static RecordedBands? Of(double[] values, long[] ticks, BandChoice choice, int columns = 600, CancellationToken cancellationToken = default)
    {
        var parts = new SampleParts(RecordedSpectrum.ShortestFrame);
        parts.Feed(ticks);
        parts.End();
        return Of(parts, take => take(values, ticks), choice, columns, cancellationToken);
    }

    /// <summary>
    /// A frame has one sample rate and no gap, as in <see cref="RecordedSpectrum"/>. A low band needs a long frame, and in a long frame the
    /// fast bands would lose their time. So there are some lengths, and each band has the shortest one that is enough.
    /// Null when the shortest frame does not fit.
    /// </summary>
    /// <param name="all">The parts of <paramref name="source"/> with enough samples for a frame.</param>
    /// <param name="source">The samples. It is read one time.</param>
    /// <param name="columns">The most places in <see cref="BandLevel.OverTime"/>.</param>
    public static RecordedBands? Of(SampleParts all, SampleSource source, BandChoice choice, int columns, CancellationToken cancellationToken)
    {
        if (all.Parts.Count == 0) { return null; }
        var parts = RecordedSpectrum.AtTheUsualRate(all.Parts);
        var rate = parts.MaxBy(p => p.Count).RateHz;
        var longest = RecordedSpectrum.LengthFor(parts, LongestFrame);
        var (bands, tooSlow, tooFast) = Choose(choice, rate, longest);

        var columnTicks = Math.Max(1, (all.LastTicks - all.FirstTicks) / Math.Max(1, columns - 1) + 1);
        var meters = bands.GroupBy(b => FrameFor(b, rate, longest)).Select(g => new Meter(g.Key, [.. g], rate, all.FirstTicks, columnTicks, columns)).ToList();
        // All the bands are of the same samples, so that the user can compare them.
        var length = meters.Count == 0 ? RecordedSpectrum.ShortestFrame : meters.Max(m => m.Length);
        var used = parts.FindAll(p => p.Count >= length);
        var statistics = default(SampleStatistics);
        RecordedSpectrum.Cut(take => source((values, ticks) =>
        {
            statistics = statistics.With(SampleStatistics.Of(values));
            take(values, ticks);
        }), used, [.. meters.Select(m => m.Cutter(cancellationToken))], cancellationToken);

        var acRms = statistics.Count > 1 ? statistics.Deviation * Math.Sqrt((statistics.Count - 1.0) / statistics.Count) : 0;
        return new RecordedBands([.. meters.SelectMany(m => m.Levels()).OrderBy(l => bands.IndexOf(l.Band))], tooSlow, tooFast, rate, acRms,
            used.Sum(p => p.Count), all.Parts.Sum(p => p.Count) - parts.Sum(p => p.Count));
    }

    private static (List<FrequencyBand> Bands, List<FrequencyBand> TooSlow, List<FrequencyBand> TooFast) Choose(BandChoice choice, double rate, int longest)
    {
        var highest = rate / 2 * (1 + RateTolerance);
        if (choice.Kind != BandKind.Own)
        {
            return ([.. FrequencyBands.Between(choice.Kind, 1e-6 * rate, highest).Where(b => SamplesFor(b, rate) <= longest)], [], []);
        }

        var (bands, tooSlow, tooFast) = (new List<FrequencyBand>(), new List<FrequencyBand>(), new List<FrequencyBand>());
        foreach (var band in (choice.Own ?? []).Distinct())
        {
            (band.ToHz > highest ? tooFast : SamplesFor(band, rate) > longest ? tooSlow : bands).Add(band);
        }

        return (bands, tooSlow, tooFast);
    }

    /// <summary>The samples that a frame must have for the band: it is wide enough, and the slowest tone in it has three cycles.</summary>
    private static double SamplesFor(FrequencyBand band, double rate) => SecondsFor(band) * rate;

    /// <summary>Each length is four times the one before it, so there are few of them.</summary>
    private static int FrameFor(FrequencyBand band, double rate, int longest)
    {
        var needed = SamplesFor(band, rate);
        var length = Math.Max(RecordedSpectrum.ShortestFrame, (long)BitOperations.RoundUpToPowerOf2((ulong)Math.Ceiling(ShortestSeconds * rate)));
        while (length < needed) { length *= 4; }
        return (int)Math.Min(length, longest);
    }

    /// <summary>Measures the bands that have the same length of a frame.</summary>
    private sealed class Meter
    {
        private readonly FrequencyBand[] _bands;
        private readonly double _rate;
        private readonly long _firstTicks;
        private readonly long _columnTicks;
        private readonly SpectrumAnalyzer _analyzer;

        // For each band: the sum of the power with its weight, and the highest one.
        private readonly double[] _sum;
        private readonly (double Power, long Ticks)[] _highest;
        private double _weight;

        // For each column: its frames. The power has one row for each band.
        private readonly double[] _columnSum;
        private readonly double[] _columnWeight;
        private readonly double[] _columnTime;
        private readonly bool[] _isStart;
        private long _last = long.MinValue;

        public Meter(int length, FrequencyBand[] bands, double rate, long firstTicks, long columnTicks, int columns)
        {
            (Length, _bands, _rate, _firstTicks, _columnTicks) = (length, bands, rate, firstTicks, columnTicks);
            _analyzer = new SpectrumAnalyzer(new SpectrumSettings(length));
            _sum = new double[bands.Length];
            _highest = new (double, long)[bands.Length];
            _columnSum = new double[bands.Length * columns];
            (_columnWeight, _columnTime, _isStart) = (new double[columns], new double[columns], new bool[columns]);
        }

        public int Length { get; }

        public FrameCutter Cutter(CancellationToken cancellationToken) => new(Length, Length / 2, (values, middle, rest) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            // As in the spectrum: the last frame of a part has the weight of its new samples.
            Add(values, middle, rest == 0 ? 1 : rest / (Length / 2.0));
        });

        private void Add(ReadOnlySpan<double> values, long middle, double weight)
        {
            _analyzer.Transform(values);
            var column = (int)Math.Clamp((middle - _firstTicks) / _columnTicks, 0, _columnWeight.Length - 1);
            // Two frames of one part are half of a frame apart at most, and those of two parts a whole one at least.
            if (_last == long.MinValue || middle - _last > 0.75 * Length * TimeSpan.TicksPerSecond / _rate) { _isStart[column] = true; }
            _last = middle;
            _weight += weight;
            _columnWeight[column] += weight;
            _columnTime[column] += weight * (middle - _firstTicks);
            for (var b = 0; b < _bands.Length; b++)
            {
                var power = PowerIn(_bands[b]);
                _sum[b] += weight * power;
                _columnSum[b * _columnWeight.Length + column] += weight * power;
                if (power > _highest[b].Power || _highest[b].Ticks == 0) { _highest[b] = (power, middle); }
            }
        }

        /// <summary>A bin is as wide as the space to the next one. One at the end of the band gives the share that is inside.</summary>
        private double PowerIn(FrequencyBand band)
        {
            var bins = _analyzer.NewestPower;
            var from = band.FromHz * Length / _rate + 0.5;
            // The last bin is at half of the sample rate, and all of it is in a band that ends there.
            var to = band.ToHz >= _rate / 2 * (1 - RateTolerance) ? bins.Length : band.ToHz * Length / _rate + 0.5;
            var (first, last) = ((int)from, (int)to);
            // From here on, bin k is from k to k + 1.
            if (first == last) { return bins[first] * (to - from) / _analyzer.NoiseBandwidthBins; }
            var sum = bins[first] * (first + 1 - from);
            for (var k = first + 1; k < last; k++) { sum += bins[k]; }
            if (last < bins.Length) { sum += bins[last] * (to - last); }
            return sum / _analyzer.NoiseBandwidthBins;
        }

        public IEnumerable<BandLevel> Levels() => _bands.Select((band, b) => new BandLevel(
            band, _weight > 0 ? Math.Sqrt(_sum[b] / _weight) : 0, Math.Sqrt(_highest[b].Power), _highest[b].Ticks, Length / _rate, OverTime(b)));

        private BandMoment[] OverTime(int band)
        {
            var columns = _columnWeight.Length;
            return [.. Enumerable.Range(0, columns).Where(c => _columnWeight[c] > 0).Select(c => new BandMoment(
                _firstTicks + (long)(_columnTime[c] / _columnWeight[c]), Math.Sqrt(_columnSum[band * columns + c] / _columnWeight[c]), _isStart[c]))];
        }
    }
}
