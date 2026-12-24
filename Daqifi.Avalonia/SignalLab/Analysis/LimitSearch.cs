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
/// <param name="mostEvents">The events that it keeps. It counts all of them.</param>
public sealed class LimitSearch(AlarmKind kind, double level, double hysteresis, int mostEvents = LimitSearch.MostEvents)
{
    public const int MostEvents = 10_000;

    private readonly AlarmDetector _detector = new(kind, level, hysteresis);
    private readonly RunStarts _runs = new();
    private readonly double _sign = kind == AlarmKind.Above ? 1 : -1;
    private readonly List<LimitEvent> _events = [];
    private long _from;
    private long _last;

    /// <summary>The first events, in the order of their time.</summary>
    public IReadOnlyList<LimitEvent> Events => _events;

    /// <summary>All the events, also the ones that are not in <see cref="Events"/>.</summary>
    public int Count => _detector.Count;

    /// <summary>All the time past the limit. The time in a gap does not count.</summary>
    public long TotalTicks { get; private set; }

    public LimitEvent? Longest { get; private set; }

    /// <summary>The event with the value that was the farthest past the limit.</summary>
    public LimitEvent? Farthest { get; private set; }

    public void Feed(ReadOnlySpan<double> values, ReadOnlySpan<long> ticks)
    {
        for (var i = 0; i < values.Length; i++)
        {
            // Nobody knows what the signal did in a gap.
            if (_runs.IsStart(ticks[i])) { End(); }
            _last = ticks[i];
            var wasActive = _detector.IsActive;
            if (!_detector.Feed(values.Slice(i, 1))) { continue; }
            if (wasActive) { Close(isOpen: false); }
            else { _from = ticks[i]; }
        }
    }

    /// <summary>There are no more samples, or none for a while.</summary>
    public void End()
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
        if (_events.Count < mostEvents) { _events.Add(limitEvent); }
    }
}
