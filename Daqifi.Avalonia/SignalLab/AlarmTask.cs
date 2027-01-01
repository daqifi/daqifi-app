using System.Diagnostics;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>What an alarm did so far.</summary>
/// <param name="Count">How many times the signal went past the limit.</param>
/// <param name="Extreme">The value that was the farthest past the limit since the user closed the notice.</param>
/// <param name="RaisedAt">When it went past the limit, the last time.</param>
/// <param name="EndedAt">When it came back, or null while it is past the limit.</param>
public sealed record AlarmState(bool IsActive, int Count, double Extreme, DateTime? RaisedAt, DateTime? EndedAt)
{
    public static AlarmState Quiet { get; } = new(false, 0, double.NaN, null, null);
}

/// <summary>Looks at each sample of one signal, so a pulse of one sample raises the alarm too.</summary>
/// <param name="changed">Called on the worker thread when <see cref="State"/> has something new to show.</param>
/// <param name="now">The clock of the computer, for the times that the user reads.</param>
public sealed class AlarmTask(SignalKey signal, AlarmDetector detector, Action? changed = null, Func<DateTime>? now = null) : LabTask
{
    private const int BlockSize = 512;

    /// <summary>The time between two calls while the alarm is on and only its value changes.</summary>
    private static readonly long ValueInterval = Stopwatch.Frequency / 4;

    private readonly object _gate = new();
    private readonly double[] _values = new double[BlockSize];
    private readonly long[] _ticks = new long[BlockSize];
    private volatile AlarmState _state = AlarmState.Quiet;
    private SampleRing? _ring;
    private long _position;
    private bool _isOver;

    public SignalKey Signal { get; } = signal;

    /// <summary>Any thread can read it.</summary>
    public AlarmState State => _state;

    /// <summary>Starts with the next sample. The ring can still have samples of the run before this one.</summary>
    internal override void Start(SignalLabEngine engine)
    {
        _ring = engine.RingOf(Signal);
        _position = _ring.Written;
    }

    protected override void Run(SignalLabEngine engine)
    {
        bool isNew;
        lock (_gate) { isNew = LookAtNewSamples(engine.RingOf(Signal)); }

        if (isNew) { changed?.Invoke(); }
    }

    internal override void EndRun(SignalLabEngine engine) => EndRun();

    /// <summary>The stream stopped. The alarm stays in <see cref="State"/> as one that is over.</summary>
    public void EndRun() => End(untilNextRun: false);

    /// <summary>The device left the stream. A late sample of it must not raise the alarm: there is none after it to end it.</summary>
    internal void EndUntilNextRun() => End(untilNextRun: true);

    internal override void StartRun()
    {
        lock (_gate) { _isOver = false; }
    }

    private void End(bool untilNextRun)
    {
        lock (_gate)
        {
            // The last samples first. After the stop the alarm would start with them, and never end.
            var isNew = _ring is not null && LookAtNewSamples(_ring);
            _isOver |= untilNextRun;
            if (detector.End()) { Publish(hasChanged: true, isRaised: false); }
            else if (!isNew) { return; }
        }

        changed?.Invoke();
    }

    /// <summary>The user closed the notice.</summary>
    public void ForgetExtreme()
    {
        lock (_gate) { detector.ForgetExtreme(); }
    }

    private bool LookAtNewSamples(SampleRing ring)
    {
        if (_isOver)
        {
            _position = ring.Written;
            return false;
        }

        var (before, count) = (detector.Count, 0);
        var hasChanged = false;
        while ((count = ring.ReadFrom(ref _position, _values, _ticks)) > 0) { hasChanged |= detector.Feed(_values.AsSpan(0, count)); }
        return Publish(hasChanged, detector.Count > before);
    }

    private bool Publish(bool hasChanged, bool isRaised)
    {
        if (!hasChanged)
        {
            // Only a new extreme, which can come with each sample. The samples themselves do not wait.
            if (!detector.IsActive || detector.Extreme == _state.Extreme || Stopwatch.GetTimestamp() < NextAt) { return false; }
        }

        var at = now?.Invoke() ?? DateTime.Now;
        NextAt = Stopwatch.GetTimestamp() + ValueInterval;
        _state = new AlarmState(detector.IsActive, detector.Count, detector.Extreme,
            isRaised ? at : _state.RaisedAt, detector.IsActive ? null : hasChanged ? at : _state.EndedAt);
        return true;
    }
}
