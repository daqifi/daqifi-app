namespace Daqifi.SignalLab.Analysis;

/// <summary>Finds where the clock went back, or where the signal stood still for much longer than one interval.</summary>
/// <remarks>Two samples at one time are no new run: some recordings have them.</remarks>
public sealed class RunStarts
{
    private long _last;
    private long _interval;

    /// <summary>Whether a new run starts with this sample. Call it for each one, in their order.</summary>
    /// <param name="next">
    /// The time of the sample after this one, or 0 when there is none. The first interval of a run has none before it,
    /// so only the one after it can tell that it is a gap.
    /// </param>
    public bool IsStart(long tick, long next)
    {
        var interval = tick - _last;
        var normal = _interval > 0 ? _interval : next - tick;
        var isStart = _last != 0 && (interval < 0 || (normal > 0 && interval > 20 * normal));
        if (isStart || _last == 0) { _interval = 0; }
        else if (interval > 0) { _interval = interval; }
        _last = tick;
        return isStart;
    }
}

/// <summary>
/// Gives each sample of a recording to <paramref name="take"/>, with whether a new run starts there. It is one sample
/// late, because <see cref="RunStarts"/> needs the next one, which can be in the next block.
/// </summary>
public sealed class RunReader(Action<double, long, bool> take)
{
    private readonly RunStarts _runs = new();
    private double _value;
    private long _tick;

    public void Feed(ReadOnlySpan<double> values, ReadOnlySpan<long> ticks)
    {
        for (var i = 0; i < values.Length; i++)
        {
            Give(ticks[i]);
            (_value, _tick) = (values[i], ticks[i]);
        }
    }

    /// <summary>There are no more samples.</summary>
    public void End()
    {
        Give(0);
        _tick = 0;
    }

    private void Give(long next)
    {
        if (_tick != 0) { take(_value, _tick, _runs.IsStart(_tick, next)); }
    }
}
