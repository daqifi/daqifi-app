namespace Daqifi.SignalLab.Analysis;

/// <summary>A place where a recorded signal fired a trigger.</summary>
/// <param name="Ticks">The time of the sample that fired.</param>
/// <param name="Early">
/// How much before <paramref name="Ticks"/> the signal met the level, in ticks. Not the time of that place: a double that
/// holds a date and time has steps of 128 ticks.
/// </param>
/// <param name="Interval">The time between the sample before and this one, or 0 when there is none.</param>
public readonly record struct TriggerPlace(long Ticks, double Early, long Interval);

/// <summary>Finds each trigger in a recorded signal, with the rule of a live capture.</summary>
public sealed class TriggerSearch
{
    public const int MostPlaces = 100_000;

    private readonly TriggerKind _kind;
    private readonly double _level;
    private readonly int _holdOff;
    private readonly TriggerDetector _detector;
    private readonly RunReader _reader;
    private readonly List<TriggerPlace> _places = [];
    private double _lastValue = double.NaN;
    private long _lastTick;
    private int _wait;

    /// <param name="holdOff">
    /// The samples after a trigger where no other one counts. A signal that stays above the level would fire with
    /// each sample.
    /// </param>
    public TriggerSearch(TriggerKind kind, double level, double hysteresis, int holdOff)
    {
        (_kind, _level, _holdOff) = (kind, level, holdOff);
        _detector = new TriggerDetector(kind, level, hysteresis);
        _reader = new RunReader(Take);
    }

    public IReadOnlyList<TriggerPlace> Places => _places;

    /// <summary>There are more triggers than it keeps.</summary>
    public bool IsCut { get; private set; }

    public void Feed(ReadOnlySpan<double> values, ReadOnlySpan<long> ticks) => _reader.Feed(values, ticks);

    /// <summary>There are no more samples.</summary>
    public void End() => _reader.End();

    private void Take(double value, long tick, bool isStart)
    {
        if (isStart)
        {
            _detector.Reset();
            (_lastValue, _lastTick, _wait) = (double.NaN, 0, 0);
        }

        // The detector looks at each sample also while it waits, so that it knows where the signal is.
        var fired = _detector.Find([value], 0) == 0;
        if (_wait > 0) { _wait--; }
        else if (fired) { Add(value, tick); }
        (_lastValue, _lastTick) = (value, tick);
    }

    private void Add(double value, long tick)
    {
        if (_places.Count == MostPlaces)
        {
            IsCut = true;
            return;
        }

        _wait = _holdOff;
        var interval = _lastTick == 0 ? 0 : tick - _lastTick;
        var isEdge = _kind is TriggerKind.Rising or TriggerKind.Falling && double.IsFinite(_lastValue);
        _places.Add(new TriggerPlace(tick, isEdge ? -CycleTiming.Crossing(_lastTick - tick, _lastValue, 0, value, _level) : 0, interval));
    }
}
