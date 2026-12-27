namespace Daqifi.SignalLab.Analysis;

/// <summary>One time that a signal was past a limit.</summary>
/// <param name="FromTicks">The first sample past the limit.</param>
/// <param name="ToTicks">The sample that came back, or the last sample when none did.</param>
/// <param name="Extreme">The value that was the farthest past the limit.</param>
/// <param name="IsOpen">Nobody knows when it came back: the samples end, or a gap starts.</param>
public sealed record LimitEvent(long FromTicks, long ToTicks, double Extreme, bool IsOpen)
{
    public long Ticks => ToTicks - FromTicks;
}

/// <summary>Finds each time that a recorded signal was past a limit, with the rule of a live alarm.</summary>
public sealed class LimitSearch
{
    public const int MostEvents = 10_000;

    private readonly int _mostEvents;
    private readonly AlarmDetector _detector;
    private readonly RunReader _reader;
    private readonly double _sign;
    private readonly List<LimitEvent> _events = [];
    private long _from;
    private long _last;

    /// <param name="mostEvents">The events that it keeps. It counts all of them.</param>
    public LimitSearch(AlarmKind kind, double level, double hysteresis, int mostEvents = MostEvents)
    {
        _mostEvents = mostEvents;
        _detector = new AlarmDetector(kind, level, hysteresis);
        _reader = new RunReader(Take);
        _sign = kind == AlarmKind.Above ? 1 : -1;
    }

    /// <summary>The first events, in the order of their time.</summary>
    public IReadOnlyList<LimitEvent> Events => _events;

    /// <summary>All the events, also the ones that are not in <see cref="Events"/>.</summary>
    public int Count => _detector.Count;

    /// <summary>All the time past the limit. The time in a gap does not count.</summary>
    public long TotalTicks { get; private set; }

    public LimitEvent? Longest { get; private set; }

    /// <summary>The event with the value that was the farthest past the limit.</summary>
    public LimitEvent? Farthest { get; private set; }

    /// <summary>The shortest time between two samples, or 0 when there are no two.</summary>
    public long ShortestInterval { get; private set; }

    public void Feed(ReadOnlySpan<double> values, ReadOnlySpan<long> ticks) => _reader.Feed(values, ticks);

    /// <summary>There are no more samples.</summary>
    public void End()
    {
        _reader.End();
        Stop();
    }

    private void Take(double value, long tick, bool isStart)
    {
        // Nobody knows what the signal did in a gap.
        if (isStart) { Stop(); }
        var interval = _last == 0 ? 0 : tick - _last;
        if (interval > 0 && (ShortestInterval == 0 || interval < ShortestInterval)) { ShortestInterval = interval; }
        _last = tick;
        var wasActive = _detector.IsActive;
        if (!_detector.Feed([value])) { return; }
        if (wasActive) { Close(isOpen: false); }
        else { _from = tick; }
    }

    private void Stop()
    {
        if (_detector.End()) { Close(isOpen: true); }
    }

    private void Close(bool isOpen)
    {
        var limitEvent = new LimitEvent(_from, _last, _detector.Extreme, isOpen);
        _detector.ForgetExtreme();
        TotalTicks += limitEvent.Ticks;
        if (Longest is null || limitEvent.Ticks > Longest.Ticks) { Longest = limitEvent; }
        if (Farthest is null || _sign * (limitEvent.Extreme - Farthest.Extreme) > 0) { Farthest = limitEvent; }
        if (_events.Count < _mostEvents) { _events.Add(limitEvent); }
    }
}
