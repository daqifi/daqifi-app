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
/// <param name="holdOff">
/// The samples after a trigger where no other one counts. A signal that stays above the level would fire with
/// each sample.
/// </param>
public sealed class TriggerSearch(TriggerKind kind, double level, double hysteresis, int holdOff)
{
    public const int MostPlaces = 100_000;

    private readonly TriggerDetector _detector = new(kind, level, hysteresis);
    private readonly RunStarts _runs = new();
    private readonly List<TriggerPlace> _places = [];
    private double _lastValue = double.NaN;
    private long _lastTick;
    private int _wait;

    public IReadOnlyList<TriggerPlace> Places => _places;

    /// <summary>There are more triggers than it keeps.</summary>
    public bool IsCut { get; private set; }

    public void Feed(ReadOnlySpan<double> values, ReadOnlySpan<long> ticks)
    {
        for (var i = 0; i < values.Length; i++)
        {
            var (value, tick) = (values[i], ticks[i]);
            if (_runs.IsStart(tick))
            {
                _detector.Reset();
                (_lastValue, _lastTick, _wait) = (double.NaN, 0, 0);
            }

            // The detector looks at each sample also while it waits, so that it knows where the signal is.
            var fired = _detector.Find(values.Slice(i, 1), 0) == 0;
            if (_wait > 0) { _wait--; }
            else if (fired) { Add(value, tick); }
            (_lastValue, _lastTick) = (value, tick);
        }
    }

    private void Add(double value, long tick)
    {
        if (_places.Count == MostPlaces)
        {
            IsCut = true;
            return;
        }

        _wait = holdOff;
        var interval = _lastTick == 0 ? 0 : tick - _lastTick;
        var isEdge = kind is TriggerKind.Rising or TriggerKind.Falling && double.IsFinite(_lastValue);
        _places.Add(new TriggerPlace(tick, isEdge ? -CycleTiming.Crossing(_lastTick - tick, _lastValue, 0, value, level) : 0, interval));
    }
}
