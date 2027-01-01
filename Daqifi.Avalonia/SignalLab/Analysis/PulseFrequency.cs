namespace Daqifi.SignalLab.Analysis;

/// <summary>What counts as a pulse: the signal comes from below <paramref name="Low"/> and goes above <paramref name="High"/>.</summary>
public readonly record struct PulseLevels(double Low, double High);

/// <summary>
/// The frequency of pulses, one value for each sample: the pulses of a flow meter, a speed sensor or a fan. It is the
/// mean of the last second, and of the last two pulses when they are farther apart.
/// </summary>
public sealed class PulseFrequency(PulseLevels levels)
{
    private const double TicksPerSecond = TimeSpan.TicksPerSecond;

    /// <summary>The time that one value looks back.</summary>
    private const long Window = TimeSpan.TicksPerSecond;

    /// <summary>With no pulse for this time at the start, the signal stands still: the value is 0.</summary>
    private const long LongestStart = 2 * TimeSpan.TicksPerSecond;

    /// <summary>With no pulse for this time, a signal that had pulses stands still. So 0.1 Hz is the slowest.</summary>
    private const long LongestPause = 10 * TimeSpan.TicksPerSecond;

    /// <summary>
    /// A pulse is late after this many times the mean distance. Not at once: pulses are never exactly equal, and with a
    /// missing sample one looks late that is not.
    /// </summary>
    private const double Late = 1.5;

    /// <summary>
    /// With fewer samples from one pulse to the next one, some pulses have no sample at all. The result would be lower
    /// than the truth and look right. <see cref="CycleTiming.Frequency"/> has the same limit.
    /// </summary>
    private const int FewestSamples = 3;

    /// <summary>The pulses of the last second: when they came, and how many samples after the one before.</summary>
    private readonly Queue<(double At, int Samples)> _pulses = new();
    private double _newest;
    private int _tooClose;
    private int _samples;
    private bool? _isHigh;
    private double _lastValue;
    private long _lastTicks;
    private long _shortestInterval = long.MaxValue;
    private long _startedAt;
    private double _hertz = double.NaN;

    /// <summary>Takes the next sample.</summary>
    /// <returns>
    /// The frequency in hertz. NaN when nothing is known: before the second pulse, and when the pulses come too fast
    /// for the sample rate.
    /// </returns>
    public double Next(long ticks, double value)
    {
        if (_lastTicks == 0 || ticks <= _lastTicks) { Restart(ticks); }
        else
        {
            // Nobody knows how many pulses came while samples were lost. The last value stays until there are two new ones.
            var interval = ticks - _lastTicks;
            if (interval > 3 * (double)_shortestInterval) { ForgetPulses(ticks); }
            _shortestInterval = Math.Min(_shortestInterval, interval);
        }

        _samples++;
        if (value > levels.High)
        {
            if (_isHigh == false) { AddPulse(ticks, value); }
            _isHigh = true;
        }
        else if (value < levels.Low)
        {
            _isHigh = false;
        }

        _lastTicks = ticks;
        _lastValue = value;
        while (_pulses.Count > 2 && ticks - _pulses.Peek().At > Window) { Drop(); }
        return _hertz = Frequency(ticks);
    }

    private double Frequency(long now)
    {
        if (_pulses.Count < 2)
        {
            return now - Math.Max(_startedAt, _newest) > (_pulses.Count == 0 ? LongestStart : LongestPause) ? 0 : _hertz;
        }

        // First, because the last two pulses stay here until the next one, also when they were too close.
        var pause = now - _newest;
        if (pause > LongestPause) { return 0; }
        if (_tooClose > 0) { return double.NaN; }
        var mean = (_pulses.Count - 1) / (_newest - _pulses.Peek().At) * TicksPerSecond;
        // The next pulse is late, so the signal is slower now. Without this, the last value stays for ten seconds.
        return pause * mean > Late * TicksPerSecond ? TicksPerSecond / pause : mean;
    }

    private void AddPulse(long ticks, double value)
    {
        // Between two samples on a slope, and not at the second one: at a low sample rate that would move the value.
        _newest = CycleTiming.Crossing(_lastTicks, _lastValue, ticks, value, levels.High);
        _pulses.Enqueue((_newest, _pulses.Count == 0 ? int.MaxValue : _samples));
        if (_pulses.Count > 1 && _samples < FewestSamples) { _tooClose++; }
        _samples = 0;
    }

    private void Drop()
    {
        _pulses.Dequeue();
        // The distance before the oldest pulse is not in the mean any more.
        if (_pulses.TryPeek(out var oldest) && oldest.Samples < FewestSamples) { _tooClose--; }
    }

    private void ForgetPulses(long ticks)
    {
        _pulses.Clear();
        _tooClose = _samples = 0;
        _isHigh = null;
        _newest = 0;
        _startedAt = ticks;
    }

    private void Restart(long ticks)
    {
        ForgetPulses(ticks);
        _shortestInterval = long.MaxValue;
        _hertz = double.NaN;
    }
}
