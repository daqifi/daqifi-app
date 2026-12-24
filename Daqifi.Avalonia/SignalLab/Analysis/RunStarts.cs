namespace Daqifi.SignalLab.Analysis;

/// <summary>Finds where the clock went back, or where the signal stood still for much longer than one interval.</summary>
public sealed class RunStarts
{
    private long _last;
    private long _interval;

    /// <summary>Whether a new run starts with this sample. Call it for each one, in their order.</summary>
    public bool IsStart(long tick)
    {
        var interval = tick - _last;
        var isStart = _last != 0 && (interval <= 0 || (_interval > 0 && interval > 20 * _interval));
        _interval = isStart || _last == 0 ? 0 : interval;
        _last = tick;
        return isStart;
    }
}
