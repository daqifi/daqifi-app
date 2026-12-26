namespace Daqifi.SignalLab.Analysis;

public enum AlarmKind
{
    /// <summary>The value must not go above the level.</summary>
    Above,

    /// <summary>The value must not go below the level.</summary>
    Below,
}

/// <summary>Finds when a signal goes past a limit, and when it comes back.</summary>
/// <remarks>
/// A value at its limit goes past it and back with each bit of noise. So the alarm ends only when the
/// value came back by <paramref name="hysteresis"/>. A sample that is not a number changes nothing.
/// </remarks>
public sealed class AlarmDetector(AlarmKind kind, double level, double hysteresis, double extreme = double.NaN)
{
    private readonly double _sign = kind == AlarmKind.Above ? 1 : -1;

    /// <summary>Whether the signal is past the limit now.</summary>
    public bool IsActive { get; private set; }

    /// <summary>How many times it went past the limit.</summary>
    public int Count { get; private set; }

    /// <summary>The value that was the farthest past the limit since <see cref="ForgetExtreme"/>. NaN when there was none.</summary>
    public double Extreme { get; private set; } = extreme;

    /// <summary>Looks at the next samples. True when the alarm started or ended in them, also when it did both.</summary>
    public bool Feed(ReadOnlySpan<double> values)
    {
        var hasChanged = false;
        foreach (var value in values)
        {
            var past = _sign * (value - level);
            if (IsActive)
            {
                Compare(value);
                if (past > -hysteresis && (past > 0 || hysteresis > 0) || double.IsNaN(past)) { continue; }
                IsActive = false;
                hasChanged = true;
            }
            else if (past > 0)
            {
                IsActive = true;
                Count++;
                Compare(value);
                hasChanged = true;
            }
        }

        return hasChanged;
    }

    /// <summary>The user saw the alarm: the next <see cref="Extreme"/> is of what comes after this.</summary>
    public void ForgetExtreme() => Extreme = double.NaN;

    private void Compare(double value)
    {
        if (double.IsNaN(Extreme) || _sign * (value - Extreme) > 0) { Extreme = value; }
    }

    /// <summary>The signal stopped, so nobody knows whether it is past the limit. True when the alarm was on.</summary>
    public bool End()
    {
        var wasActive = IsActive;
        IsActive = false;
        return wasActive;
    }
}
