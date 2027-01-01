namespace Daqifi.SignalLab.Analysis;

/// <summary>A peak at one time.</summary>
/// <param name="Rms">Its RMS value.</param>
/// <param name="Samples">The samples that it is made from. A moment that a gap cuts short has fewer, and counts less.</param>
/// <param name="IsStart">It was not there just before, so no line goes there.</param>
public readonly record struct PeakMoment(long Ticks, double FrequencyHz, double Rms, long Samples, bool IsStart);

/// <summary>One peak of the spectrum that the app followed through the time.</summary>
/// <param name="Moments">Where it was found, in the order of the time.</param>
/// <param name="FrequencyHz">Its mean frequency. A time when it is strong counts more.</param>
/// <param name="Rms">Its level while it is there: the root of the mean of the squares.</param>
/// <param name="Presence">The part of the recorded time that it is there, from 0 to 1. Gaps are not recorded time.</param>
public sealed record PeakTrack(IReadOnlyList<PeakMoment> Moments, double FrequencyHz, double Rms, double Presence)
{
    public double LowestHz => Moments.Min(m => m.FrequencyHz);

    public double HighestHz => Moments.Max(m => m.FrequencyHz);

    public PeakMoment Highest => Moments.MaxBy(m => m.Rms);
}

/// <summary>How the peaks of a spectrum change in a part of a recording.</summary>
/// <param name="Tracks">The peaks, the one with the most energy first.</param>
/// <param name="BinWidthHz">The width of a bin. Two peaks need some of them between them.</param>
/// <param name="MomentSeconds">The time that one moment is the mean of.</param>
/// <param name="Used">The samples that are in a frame.</param>
/// <param name="AtOtherRates">The samples that no frame can have, because they are at another sample rate.</param>
public sealed record PeakTracks(
    IReadOnlyList<PeakTrack> Tracks, double BinWidthHz, double MomentSeconds, long Used, long AtOtherRates)
{
    public const int UsualMoments = 400;

    /// <summary>From one moment to the next, a peak moves by this many bins at the most, or by this part of its frequency.</summary>
    private const double BinsToMove = 3;
    private const double PartToMove = 0.03;

    /// <summary>
    /// A peak that is more than half a bin away from the one of another recording, and more than this many times as high or as low, is another one.
    /// Else a strong new vibration is taken for weak noise beside it that grew.
    /// </summary>
    private const double TimesToChange = 10;

    /// <summary>A peak that moved goes on as it did for this many moments, so two that cross are not taken for each other.</summary>
    private const int MomentsToGoOn = 8;

    /// <summary>A peak is there this many times, and in this part of the recorded time. Noise makes one now and then.</summary>
    private const int LeastMoments = 3;
    private const double LeastPresence = 0.02;

    /// <summary>The peaks of samples that are in the memory.</summary>
    public static PeakTracks? Of(double[] values, long[] ticks, SpectrumSettings settings, int moments = UsualMoments, CancellationToken cancellationToken = default)
    {
        var parts = new SampleParts(RecordedSpectrum.ShortestFrame);
        parts.Feed(ticks);
        parts.End();
        return Of(parts, take => take(values, ticks), settings, moments, cancellationToken);
    }

    /// <summary>
    /// The time is cut into moments. Each one has the mean spectrum of its frames, and the peaks of that. Then a peak is joined to the one
    /// of the moment before it that is nearest. Null when the shortest frame does not fit.
    /// </summary>
    /// <param name="all">The parts of <paramref name="source"/> with enough samples for a frame.</param>
    /// <param name="source">The samples. It is read one time.</param>
    /// <param name="settings">The window, and the length of a frame if the parts are long enough for it.</param>
    /// <param name="moments">The most moments.</param>
    public static PeakTracks? Of(SampleParts all, SampleSource source, SpectrumSettings settings, int moments, CancellationToken cancellationToken)
    {
        if (all.Parts.Count == 0) { return null; }
        var parts = RecordedSpectrum.AtTheUsualRate(all.Parts);
        var rate = parts.MaxBy(p => p.Count).RateHz;
        var length = RecordedSpectrum.LengthFor(parts, settings.Length);
        var frameTicks = length * TimeSpan.TicksPerSecond / rate;
        var momentTicks = (long)Math.Max(frameTicks / 2, (all.LastTicks - all.FirstTicks) / Math.Max(1.0, moments));
        var follower = new Follower(rate / length);
        var analyzer = new SpectrumAnalyzer(settings with { Length = length, Averaging = SpectrumAveraging.Average, AverageFrames = int.MaxValue });
        var (moment, last, sumOfTicks, frames, samples) = (-1L, 0L, 0.0, 0, 0L);
        var isStart = true;

        void End()
        {
            if (frames == 0) { return; }
            follower.Add(all.FirstTicks + (long)(sumOfTicks / frames), samples, isStart, analyzer.Result().Peaks);
            analyzer.Reset();
            (sumOfTicks, frames, samples, isStart) = (0, 0, 0, false);
        }

        var used = parts.FindAll(p => p.Count >= length);
        RecordedSpectrum.Cut(source, used,
        [
            new FrameCutter(length, length / 2, (values, middle, rest) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var at = (long)((middle - all.FirstTicks - frameTicks / 2) / momentTicks);
                // Two frames of one part are half of a frame apart at most, and those of two parts a whole one at least.
                var isFirst = frames + follower.Count == 0;
                var isApart = !isFirst && middle - last > 0.75 * frameTicks;
                if (at != moment || isApart) { End(); }
                isStart |= isApart;
                (moment, last) = (at, middle);
                analyzer.Include(values, rate, rest == 0 ? length : 2 * rest);
                sumOfTicks += middle - all.FirstTicks;
                frames++;
                // Those that were in no frame before, so that each sample counts one time.
                samples += rest > 0 ? rest : isFirst || isApart ? length : length / 2;
            }),
        ], cancellationToken);
        End();
        return new PeakTracks(follower.Tracks(), rate / length, Math.Max(momentTicks, frameTicks) / TimeSpan.TicksPerSecond,
            used.Sum(p => p.Count), all.Parts.Sum(p => p.Count) - parts.Sum(p => p.Count));
    }

    /// <summary>
    /// The peaks of <paramref name="earlier"/> that are the same as those of this one: nearest in frequency and not of quite another level, each one
    /// used one time. The array has
    /// an index for each peak of <see cref="Tracks"/>, or -1.
    /// </summary>
    public int[] SameIn(PeakTracks earlier)
    {
        var width = Math.Max(BinWidthHz, earlier.BinWidthHz);
        return Join([.. Tracks.Select(t => t.FrequencyHz)], [.. earlier.Tracks.Select(t => t.FrequencyHz)], hz => Tolerance(hz, width),
            (i, j) => Math.Abs(Tracks[i].FrequencyHz - earlier.Tracks[j].FrequencyHz) <= width / 2
                || Tracks[i].Rms / earlier.Tracks[j].Rms is >= 1 / TimesToChange and <= TimesToChange);
    }

    /// <summary>The same peaks at other times.</summary>
    public PeakTracks Moved(long ticks) => this with
    {
        Tracks = [.. Tracks.Select(t => t with { Moments = [.. t.Moments.Select(m => m with { Ticks = m.Ticks + ticks })] })],
    };

    private static double Tolerance(double hz, double binWidthHz) => Math.Max(BinsToMove * binWidthHz, PartToMove * hz);

    /// <summary>Joins the two nearest ones first. Gives the index in <paramref name="to"/> for each of <paramref name="from"/>, or -1.</summary>
    private static int[] Join(double[] from, double[] to, Func<double, double> tolerance, Func<int, int, bool>? canBeSame = null)
    {
        var joined = new int[from.Length];
        Array.Fill(joined, -1);
        var isTaken = new bool[to.Length];
        var pairs = from.SelectMany((f, i) => to.Select((t, j) => (Distance: Math.Abs(f - t), From: i, To: j)).Where(p => p.Distance <= tolerance(f) && canBeSame?.Invoke(i, p.To) != false));
        foreach (var (_, i, j) in pairs.OrderBy(p => p.Distance))
        {
            if (joined[i] >= 0 || isTaken[j]) { continue; }
            (joined[i], isTaken[j]) = (j, true);
        }

        return joined;
    }

    /// <summary>Joins the peaks of one moment to those before them.</summary>
    private sealed class Follower(double binWidthHz)
    {
        private readonly List<Path> _paths = [];
        private long _samples;

        /// <summary>The moments until now.</summary>
        public int Count { get; private set; }

        /// <summary>A peak with the moment that it was last seen in, and how it moves from one moment to the next.</summary>
        private sealed class Path
        {
            public List<PeakMoment> Moments { get; } = [];

            public int Last { get; private set; }

            private double _slope;

            public double Expected(int now) => now - Last <= MomentsToGoOn ? Moments[^1].FrequencyHz + _slope * (now - Last) : Moments[^1].FrequencyHz;

            public void Add(int now, long ticks, long samples, SpectrumPeak peak, bool isStart)
            {
                var isNext = Moments.Count > 0 && now - Last <= MomentsToGoOn;
                // A mean of the last moves: one alone is mostly noise.
                _slope = isNext ? 0.7 * _slope + 0.3 * (peak.FrequencyHz - Moments[^1].FrequencyHz) / (now - Last) : 0;
                Moments.Add(new PeakMoment(ticks, peak.FrequencyHz, peak.Rms, samples, isStart || Moments.Count == 0 || now - Last > 1));
                Last = now;
            }
        }

        public void Add(long ticks, long samples, bool isStart, IReadOnlyList<SpectrumPeak> found)
        {
            var peaks = found.Where(p => p.IsMeasured).ToList();
            var now = Count++;
            _samples += samples;
            // A peak that was away for a long time can come back: a pump that goes on and off has one line.
            var joined = Join([.. peaks.Select(p => p.FrequencyHz)], [.. _paths.Select(p => p.Expected(now))], hz => Tolerance(hz, binWidthHz));
            for (var i = 0; i < peaks.Count; i++)
            {
                var path = joined[i] >= 0 ? _paths[joined[i]] : null;
                if (path is null) { _paths.Add(path = new Path()); }
                path.Add(now, ticks, samples, peaks[i], isStart);
            }
        }

        public IReadOnlyList<PeakTrack> Tracks()
        {
            return
            [
                .. _paths.Where(p => p.Moments.Count >= Math.Min(Count, LeastMoments)).Select(path =>
                {
                    var samples = path.Moments.Sum(m => m.Samples);
                    var energy = path.Moments.Sum(m => m.Rms * m.Rms * m.Samples);
                    return (Energy: energy, Track: new PeakTrack(path.Moments, path.Moments.Sum(m => m.FrequencyHz * m.Rms * m.Rms * m.Samples) / energy,
                        Math.Sqrt(energy / samples), samples / (double)_samples));
                }).Where(t => t.Track.Presence >= LeastPresence).OrderByDescending(t => t.Energy).Select(t => t.Track),
            ];
        }
    }
}
