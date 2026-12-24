using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>All the triggers in a part of a recording, and the capture around each one.</summary>
public sealed class RecordedTriggers
{
    private readonly IRecording _recording;
    private readonly SignalKey _signal;
    private readonly CaptureSettings _settings;
    private readonly double _level;
    private readonly double _hysteresis;

    private RecordedTriggers(
        IRecording recording, SignalKey signal, CaptureSettings settings, double level, double hysteresis, TriggerSearch search, RecordedStatistics samples)
    {
        (_recording, _signal, _settings, _level, _hysteresis) = (recording, signal, settings, level, hysteresis);
        (Places, IsCut, Samples) = (search.Places, search.IsCut, samples);
    }

    public IReadOnlyList<TriggerPlace> Places { get; }

    /// <summary>There are more triggers than <see cref="Places"/> has.</summary>
    public bool IsCut { get; }

    /// <summary>The samples that were searched.</summary>
    public RecordedStatistics Samples { get; }

    /// <summary>
    /// Looks at each sample from <paramref name="fromTicks"/> to <paramref name="toTicks"/>. Null when the
    /// recording is not there any more. A level that the user did not give is the middle of the signal, as in a live capture.
    /// </summary>
    /// <param name="known">The statistics of the part, when an earlier search has them.</param>
    public static RecordedTriggers? Find(
        IRecording recording, SignalKey signal, long fromTicks, long toTicks, CaptureSettings settings, RecordedStatistics? known,
        CancellationToken cancellationToken)
    {
        if ((known ?? RecordedStatistics.Read(recording, signal, fromTicks, toTicks, cancellationToken)) is not { } samples) { return null; }
        var level = settings.Level ?? (samples.Minimum + samples.Maximum) / 2;
        var hysteresis = settings.Hysteresis ?? (samples.Maximum - samples.Minimum) / 20;
        // An edge comes one time. A level is there for as long as the signal stays.
        var holdOff = settings.Kind is TriggerKind.Above or TriggerKind.Below ? settings.Samples : 0;
        var search = new TriggerSearch(settings.Kind, level, hysteresis, holdOff);
        if (samples.Count > 0 && !recording.ReadAll(signal, fromTicks, toTicks, block => search.Feed(block.Values, block.Ticks), cancellationToken)) { return null; }
        return new RecordedTriggers(recording, signal, settings, level, hysteresis, search, samples);
    }

    /// <summary>
    /// The samples around <paramref name="place"/>, of the signal and of <paramref name="others"/>. Near the start of
    /// the recording, or near a gap, there are fewer samples. Null when the recording is not there any more.
    /// </summary>
    public Capture? Take(TriggerPlace place, IEnumerable<SignalKey> others, CancellationToken cancellationToken)
    {
        if (ReadAround(place, cancellationToken) is not { } around) { return null; }
        var (block, at) = around;
        var (from, to) = OneRunAround(block.Ticks, at, at - _settings.SamplesBefore, at + _settings.SamplesAfter);
        var traces = new List<CaptureTrace> { TraceOf(_signal, block, from, to) };
        // Another device has another clock: its samples would be at the wrong place.
        foreach (var other in others.Where(o => o != _signal && o.DeviceSerial == _signal.DeviceSerial))
        {
            if (_recording.Read(other, block.Ticks[from], block.Ticks[to - 1], RecordedLabViewModel.MostSamples, cancellationToken) is not { } its) { return null; }
            if (its.Values.Length > 1) { traces.Add(TraceOf(other, its, 0, its.Values.Length)); }
        }

        return new Capture(_signal, place.Ticks, IsTriggered: true, _level, _hysteresis, traces);

        CaptureTrace TraceOf(SignalKey key, RecordedSamples samples, int first, int end)
        {
            var seconds = new double[end - first];
            for (var i = 0; i < seconds.Length; i++) { seconds[i] = (samples.Ticks[first + i] - place.ZeroTicks) / TimeSpan.TicksPerSecond; }
            return new CaptureTrace(key, seconds, samples.Values[first..end]);
        }
    }

    /// <summary>
    /// Reads enough samples before and after <paramref name="place"/>, and tells which one it is. The interval at the trigger
    /// tells the time that they need. When the times are not even, that can be too short, so it tries again with more.
    /// </summary>
    private (RecordedSamples Block, int At)? ReadAround(TriggerPlace place, CancellationToken cancellationToken)
    {
        // The first sample of a recording has none before it. What comes after tells the interval then.
        var interval = place.Interval > 0 ? place.Interval : IntervalAfter(place, cancellationToken);
        var (lastBefore, lastAfter) = (-1, -1);
        for (var factor = 1.25;; factor *= 4)
        {
            var (from, to) = (place.Ticks - Span(_settings.SamplesBefore), place.Ticks + Span(_settings.SamplesAfter));
            if (_recording.Read(_signal, from, to, RecordedLabViewModel.MostSamples, cancellationToken) is not { } block) { return null; }
            var at = Array.BinarySearch(block.Ticks, place.Ticks);
            // No sample there: it was deleted in the meantime.
            if (at < 0) { return null; }
            var after = block.Ticks.Length - at;
            // When a longer time has no more samples, the recording starts or ends there.
            var hasBefore = at >= _settings.SamplesBefore || at == lastBefore;
            var hasAfter = after >= _settings.SamplesAfter || after == lastAfter;
            if (factor > 50 || (hasBefore && hasAfter)) { return (block, at); }
            (lastBefore, lastAfter) = (at, after);
            long Span(int samples) => (long)(interval * (samples + 1) * factor);
        }
    }

    private long IntervalAfter(TriggerPlace place, CancellationToken cancellationToken) =>
        _recording.Read(_signal, place.Ticks, long.MaxValue, 2, cancellationToken) is { Ticks: [var first, var second, ..] } ? second - first : 0;

    /// <summary>The samples from <paramref name="from"/> to <paramref name="to"/> that are in the same run as <paramref name="at"/>.</summary>
    private static (int From, int To) OneRunAround(long[] ticks, int at, int from, int to)
    {
        var runs = new RunStarts();
        (from, to) = (Math.Max(0, from), Math.Min(ticks.Length, to));
        var start = from;
        for (var i = from; i < to; i++)
        {
            if (!runs.IsStart(ticks[i])) { continue; }
            if (i > at) { return (start, i); }
            start = i;
        }

        return (start, to);
    }
}
