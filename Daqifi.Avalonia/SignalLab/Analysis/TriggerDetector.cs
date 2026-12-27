namespace Daqifi.SignalLab.Analysis;

public enum TriggerKind
{
    /// <summary>The signal goes up through the level.</summary>
    Rising,

    /// <summary>The signal goes down through the level.</summary>
    Falling,

    /// <summary>The signal is above the level. It need not have been below it.</summary>
    Above,

    /// <summary>The signal is below the level.</summary>
    Below,
}

/// <summary>Finds the sample where a signal does what the user waits for.</summary>
/// <remarks>
/// Noise makes a slow signal cross its level many times. So after an edge the signal must first go back
/// past the level by <paramref name="hysteresis"/> before the next edge counts. A sample that is not a number
/// changes nothing.
/// </remarks>
public sealed class TriggerDetector(TriggerKind kind, double level, double hysteresis)
{
    private readonly double _sign = kind is TriggerKind.Rising or TriggerKind.Above ? 1 : -1;
    private bool _isArmed;

    public TriggerKind Kind => kind;

    public double Level => level;

    /// <summary>Forgets where the signal was. After a gap nobody knows whether it crossed the level.</summary>
    public void Reset() => _isArmed = false;

    /// <summary>The first sample from <paramref name="from"/> on that fires, or -1. The next call goes on after it.</summary>
    public int Find(ReadOnlySpan<double> values, int from)
    {
        for (var i = from; i < values.Length; i++)
        {
            var above = _sign * (values[i] - level);
            if (kind is TriggerKind.Above or TriggerKind.Below)
            {
                if (above > 0) { return i; }
            }
            else if (_isArmed)
            {
                if (!(above >= 0)) { continue; }
                _isArmed = false;
                return i;
            }
            else
            {
                _isArmed = above < 0 && above <= -hysteresis;
            }
        }

        return -1;
    }
}
