using System.Diagnostics;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>
/// Waits for a trigger in one signal and keeps the samples around it, of that signal and of the others
/// on the same device.
/// </summary>
/// <remarks>
/// The rings keep the past, so the part before the trigger is there when the trigger is found. The
/// detector looks at each sample, so an edge is not lost, and its place is exact to one sample however
/// late the worker thread sees it.
/// </remarks>
public sealed class CaptureTask : LabTask
{
    private const int BlockSize = 1024;

    /// <summary>The samples that the level and the hysteresis are taken from when the user gave none.</summary>
    private const int LeastSamplesForLevel = 32;

    /// <summary>With no trigger for this time, <see cref="TriggerMode.Auto"/> shows the signal as it is.</summary>
    private static readonly long AutoWait = Stopwatch.Frequency * 3 / 10;

    private static readonly long LeastInterval = Stopwatch.Frequency / 20;

    /// <summary>The time to wait for the other signals, which can be some milliseconds late.</summary>
    private static readonly long WaitForOthers = Stopwatch.Frequency / 4;

    private readonly CaptureSettings _settings;
    private readonly SignalKey[] _others;
    private readonly double[] _values = new double[BlockSize];
    private readonly long[] _ticks = new long[BlockSize];
    private volatile CaptureState _state = new(CaptureStatus.Filling, null, 0);
    private TriggerDetector? _detector;
    private double _hysteresis;
    private double _lowest;
    private double _highest;
    private long _measuredAt;
    private long _seen;
    private int _run;
    private long _position;
    private long _firstUsable;
    private double _lastValue = double.NaN;
    private long _lastTick;
    private long _lastInterval;
    private long _firedAt = -1;
    private double _fraction;
    private long _completeSince;
    private long _quietSince;
    private bool _goToNow;

    public CaptureTask(SignalKey signal, IEnumerable<SignalKey> others, CaptureSettings settings)
    {
        Signal = signal;
        _settings = settings;
        // Another device has another clock: its samples would be at the wrong place.
        _others = [.. OthersIn(others, signal)];
    }

    public SignalKey Signal { get; }

    /// <summary>Whether a capture has just these signals, in this order.</summary>
    public bool IsOf(IEnumerable<SignalKey> signals) => _others.SequenceEqual(OthersIn(signals, Signal));

    private static IEnumerable<SignalKey> OthersIn(IEnumerable<SignalKey> signals, SignalKey signal) =>
        signals.Where(o => o != signal && o.DeviceSerial == signal.DeviceSerial);

    /// <summary>The newest result. Any thread can read it.</summary>
    public CaptureState State => _state;

    internal override void Start(SignalLabEngine engine)
    {
        base.Start(engine);
        // What is in the ring already is the part before the first trigger. The search starts with new samples.
        var ring = engine.RingOf(Signal);
        (_position, _run) = (ring.Written, ring.Run);
        _quietSince = Stopwatch.GetTimestamp();
    }

    protected override void Run(SignalLabEngine engine)
    {
        var ring = engine.RingOf(Signal);
        ring.EnsureCapacity(4 * _settings.Samples);
        foreach (var other in _others) { engine.RingOf(other).EnsureCapacity(4 * _settings.Samples); }
        var now = Stopwatch.GetTimestamp();
        if (_state.Status == CaptureStatus.Done || now < NextAt) { return; }

        if (ring.Run != _run) { BeginRun(ring); }
        var hasNewSamples = ring.Written != _seen;
        _seen = ring.Written;
        if (_firedAt < 0) { Search(ring); }
        if (_firedAt >= 0)
        {
            Finish(engine, ring, now);
            return;
        }

        var hasEnough = ring.Written - Oldest(ring) >= _settings.Samples;
        SetStatus(ring.Written - Oldest(ring) >= _settings.SamplesBefore && _detector is not null ? CaptureStatus.Armed : CaptureStatus.Filling);
        // After a stop nothing comes any more, and the last capture must stay.
        if (_settings.Mode != TriggerMode.Auto || !(hasNewSamples || _state.Newest is null) || !hasEnough || now - _quietSince < AutoWait) { return; }
        if (Take(engine, ring, ring.Written - _settings.SamplesAfter, 0, isTriggered: false) is not { } capture) { return; }
        _state = _state with { Newest = capture };
        WaitForNext(now);
    }

    /// <summary>The first sample that belongs to this run and is still in the ring.</summary>
    private long Oldest(SampleRing ring) => Math.Max(_firstUsable, ring.First);

    /// <summary>
    /// The stream stopped and started again. The time between the two can look like some lost samples when the
    /// rate is low, so the ring says it. What the signal did before is no part of an edge or of a picture.
    /// </summary>
    private void BeginRun(SampleRing ring)
    {
        _run = ring.Run;
        _firstUsable = _position = ring.First;
        _firedAt = -1;
        _lastInterval = 0;
        _goToNow = false;
        _measuredAt = 0;
        _quietSince = Stopwatch.GetTimestamp();
        _state = new CaptureState(CaptureStatus.Filling, null, 0);
        if (_detector is not null) { Forget(); }
        if (_settings.Level is null || _settings.Hysteresis is null) { _detector = null; }
    }

    private void Search(SampleRing ring)
    {
        // One spike can put an automatic level where the signal never comes again.
        if (_settings.Level is null && ring.Written - _measuredAt > 8L * _settings.Samples) { _detector = null; }
        if (_detector is null && !SetLevel(ring)) { return; }
        // After a capture: when the signal fires faster than the user can see, the search leaves out what
        // came in the meantime. Without this the picture would get older and older.
        if (_goToNow) { SkipTo(Math.Max(_position, ring.Written - _settings.Samples)); }
        _goToNow = false;
        while (true)
        {
            var expected = _position;
            var count = ring.ReadFrom(ref _position, _values, _ticks);
            if (ring.Run != _run)
            {
                // It started while this looked at the end of the last one. The next look begins with it.
                return;
            }

            if (count == 0) { return; }
            var start = _position - count;
            if (start != expected) { Forget(); }
            Follow(_values.AsSpan(0, count), _lastValue);

            var searched = 0;
            for (var i = 0; i < count; i++)
            {
                if (!IsNewRun(_ticks[i])) { continue; }
                // What is before the restart still counts: it is looked at first.
                if (Find(ring, start, searched, i)) { return; }
                _detector!.Reset();
                _firstUsable = start + i;
                searched = i;
                (_lowest, _highest) = (double.PositiveInfinity, double.NegativeInfinity);
                Follow(_values.AsSpan(i, count - i), double.NaN);
            }

            if (Find(ring, start, searched, count)) { return; }
            _lastValue = _values[count - 1];
        }
    }

    private void SkipTo(long position)
    {
        if (position != _position) { Forget(); }
        _position = position;
    }

    /// <summary>Some samples were not looked at, so the ones before them say nothing about the next ones.</summary>
    private void Forget()
    {
        _detector!.Reset();
        _lastValue = double.NaN;
        _lastTick = 0;
    }

    private bool Find(SampleRing ring, long start, int from, int to)
    {
        for (var at = _detector!.Find(_values.AsSpan(0, to), from); at >= 0; at = _detector.Find(_values.AsSpan(0, to), at + 1))
        {
            if (start + at - Oldest(ring) < _settings.SamplesBefore) { continue; }
            _firedAt = start + at;
            _position = _firedAt + 1;
            _completeSince = 0;
            // An edge is between two samples. Without this the picture of a steady signal would shake by one sample.
            var before = at > 0 ? _values[at - 1] : _lastValue;
            _fraction = _detector.Kind is TriggerKind.Rising or TriggerKind.Falling && double.IsFinite(before)
                ? 1 - CycleTiming.Crossing(0, before, 1, _values[at], _detector.Level)
                : 0;
            _lastValue = _values[at];
            _lastTick = _ticks[at];
            SetStatus(CaptureStatus.Fired);
            return true;
        }

        return false;
    }

    /// <summary>Whether the clock went back or the stream stood still before this sample.</summary>
    private bool IsNewRun(long tick)
    {
        var interval = tick - _lastTick;
        var isNew = _lastTick != 0 && (interval <= 0 || (_lastInterval > 0 && interval > 20 * _lastInterval));
        _lastInterval = isNew ? 0 : interval;
        _lastTick = tick;
        return isNew;
    }

    private void Finish(SignalLabEngine engine, SampleRing ring, long now)
    {
        if (ring.Written < _firedAt + _settings.SamplesAfter) { return; }
        if (_completeSince == 0) { _completeSince = now; }
        var canWait = now - _completeSince < WaitForOthers;
        if (Take(engine, ring, _firedAt, _fraction, isTriggered: true, canWait) is not { } capture)
        {
            // Null while it waits for the others, and when the ring has lost the samples.
            if (!canWait) { _firedAt = -1; }
            return;
        }

        var isDone = _settings.Mode == TriggerMode.Single;
        _state = new CaptureState(isDone ? CaptureStatus.Done : CaptureStatus.Armed, capture, _state.Triggers + 1);
        // Two captures have no sample in common.
        SkipTo(_firedAt + _settings.SamplesAfter);
        _firedAt = -1;
        _goToNow = true;
        WaitForNext(now);
    }

    private void WaitForNext(long now)
    {
        _quietSince = now;
        var points = (long)_settings.Samples * (1 + _others.Length);
        NextAt = now + LeastInterval + points * Stopwatch.Frequency / 2_000_000;
        if (_settings.Level is null) { _detector = null; }
    }

    private bool SetLevel(SampleRing ring)
    {
        var values = new double[Math.Clamp(_settings.Samples, LeastSamplesForLevel, 1 << 14)];
        var copied = ring.CopyNewest(values, new long[values.Length]);
        var count = (int)Math.Min(copied, ring.Written - _firstUsable);
        var isKnown = _settings is { Level: not null, Hysteresis: not null };
        if (!isKnown && count < LeastSamplesForLevel) { return false; }
        (_lowest, _highest) = (double.PositiveInfinity, double.NegativeInfinity);
        _measuredAt = ring.Written;
        if (isKnown) { UseLevel(_settings.Level!.Value, _settings.Hysteresis!.Value, double.NaN); }
        else { Follow(values.AsSpan(copied - count, count), _lastValue); }
        return true;
    }

    /// <summary>
    /// Keeps an automatic level in the middle of the signal. A pulse after a flat line, or a slow signal, is
    /// larger than what the first samples had.
    /// </summary>
    /// <param name="before">The value before <paramref name="values"/>. The new detector starts from it.</param>
    private void Follow(ReadOnlySpan<double> values, double before)
    {
        if (_settings is { Level: not null, Hysteresis: not null }) { return; }
        foreach (var value in values)
        {
            _lowest = Math.Min(_lowest, value);
            _highest = Math.Max(_highest, value);
        }

        var least = (_highest - _lowest) / 20;
        var level = _settings.Level ?? (_lowest + _highest) / 2;
        var hysteresis = _settings.Hysteresis ?? least;
        // Noise makes it a little larger all the time. That is no reason to start again.
        if (_detector is { } detector && Math.Abs(level - detector.Level) <= least && hysteresis <= 2 * _hysteresis) { return; }
        UseLevel(level, hysteresis, before);
    }

    private void UseLevel(double level, double hysteresis, double before)
    {
        _hysteresis = hysteresis;
        _detector = new TriggerDetector(_settings.Kind, level, hysteresis);
        if (double.IsFinite(before)) { _detector.Find([before], 0); }
    }

    private Capture? Take(SignalLabEngine engine, SampleRing ring, long at, double fraction, bool isTriggered, bool canWait = false)
    {
        var values = new double[_settings.Samples];
        var ticks = new long[_settings.Samples];
        if (!ring.TryCopyAt(at - _settings.SamplesBefore, values, ticks) || !IsOneRun(ticks)) { return null; }
        var trigger = ticks[_settings.SamplesBefore];
        var before = _settings.SamplesBefore > 0 ? trigger - ticks[_settings.SamplesBefore - 1] : 0;
        var zero = trigger - fraction * before;
        var traces = new List<CaptureTrace> { new(Signal, SecondsFrom(zero, ticks), values) };
        foreach (var other in _others)
        {
            var itsRing = engine.RingOf(other);
            if (itsRing.NewestTicks is not { } newest) { continue; }
            if (canWait && newest < ticks[^1]) { return null; }
            // One frame has one sample of each signal, so this one has no more samples than the source.
            var itsValues = new double[values.Length];
            var itsTicks = new long[values.Length];
            var count = itsRing.CopyBetween(ticks[0], ticks[^1], itsValues, itsTicks);
            if (count < 2) { continue; }
            traces.Add(new CaptureTrace(other, SecondsFrom(zero, itsTicks.AsSpan(0, count)), count == itsValues.Length ? itsValues : itsValues[..count]));
        }

        return new Capture(Signal, trigger, isTriggered, _detector?.Level ?? double.NaN, _hysteresis, traces);
    }

    /// <summary>Whether the stream did not stop and start again between these samples.</summary>
    private static bool IsOneRun(ReadOnlySpan<long> ticks)
    {
        long longest = 0;
        for (var i = 1; i < ticks.Length; i++)
        {
            if (ticks[i] <= ticks[i - 1]) { return false; }
            longest = Math.Max(longest, ticks[i] - ticks[i - 1]);
        }

        var rest = ticks.Length < 3 ? longest : (ticks[^1] - ticks[0] - longest) / (ticks.Length - 2);
        return longest <= 20 * rest;
    }

    private static double[] SecondsFrom(double zero, ReadOnlySpan<long> ticks)
    {
        var seconds = new double[ticks.Length];
        for (var i = 0; i < seconds.Length; i++) { seconds[i] = (ticks[i] - zero) / TimeSpan.TicksPerSecond; }
        return seconds;
    }

    private void SetStatus(CaptureStatus status)
    {
        if (_state.Status != status) { _state = _state with { Status = status }; }
    }
}
