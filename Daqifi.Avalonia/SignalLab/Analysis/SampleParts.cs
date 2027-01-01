namespace Daqifi.SignalLab.Analysis;

/// <summary>Samples at equal intervals, with no gap between them.</summary>
/// <param name="First">How many samples of the recording are before it.</param>
public readonly record struct SamplePart(long First, long Count, double RateHz);

/// <summary>
/// Finds the parts of a recording that have no gap, from the times of its samples. The times come in blocks, so a recording of
/// hours needs no more memory than one of minutes. A gap is what <see cref="SampleTiming"/> calls one.
/// </summary>
/// <param name="shortest">A part with fewer samples is not in <see cref="Parts"/>.</param>
public sealed class SampleParts(int shortest)
{
    private readonly List<SamplePart> _parts = [];

    // The times that are not in a part yet, because the usual interval of their part is not known.
    private long[] _waiting = new long[2 * SampleTiming.IntervalsRead];
    private int _waitingCount;

    // The part that the newest sample is in. With no usual interval, the next part did not start yet.
    private long _usual;
    private long _first;
    private long _count;
    private long _firstTicks;
    private long _newest;

    /// <summary>The parts, in the order of their time. All of them are there after <see cref="End"/>.</summary>
    public IReadOnlyList<SamplePart> Parts => _parts;

    /// <summary>All the samples, also those in no part.</summary>
    public long Count { get; private set; }

    public long FirstTicks { get; private set; }

    public long LastTicks { get; private set; }

    public void Feed(ReadOnlySpan<long> ticks)
    {
        if (ticks.IsEmpty) { return; }
        if (Count == 0) { FirstTicks = ticks[0]; }
        Count += ticks.Length;
        LastTicks = ticks[^1];
        // Almost always the block goes on with the part before it, and nothing waits.
        if (_waitingCount == 0) { ticks = ticks[GoOn(ticks)..]; }
        if (ticks.IsEmpty) { return; }
        if (_waiting.Length < _waitingCount + ticks.Length) { Array.Resize(ref _waiting, _waitingCount + ticks.Length); }
        ticks.CopyTo(_waiting.AsSpan(_waitingCount));
        _waitingCount += ticks.Length;
        Divide(isEnd: false);
    }

    /// <summary>There are no more samples.</summary>
    public void End()
    {
        Divide(isEnd: true);
        Close();
    }

    private void Divide(bool isEnd)
    {
        var at = 0;
        while (at < _waitingCount)
        {
            var rest = _waiting.AsSpan(at, _waitingCount - at);
            if (_usual == 0)
            {
                if (rest.Length <= SampleTiming.IntervalsRead && !isEnd) { break; }
                // The intervals after the start tell the usual one, as those before the end do for a live signal.
                _usual = rest.Length < 2 ? 0 : SampleTiming.UsualInterval(rest[..Math.Min(rest.Length, SampleTiming.IntervalsRead + 1)]);
                (_firstTicks, _newest, _count) = (rest[0], rest[0], 1);
                at++;
                if (_usual <= 0) { Close(); }
                continue;
            }

            at += GoOn(rest);
        }

        _waiting.AsSpan(at, _waitingCount - at).CopyTo(_waiting);
        _waitingCount -= at;
    }

    /// <summary>Adds the samples to the part until there is a gap, which ends it.</summary>
    /// <returns>How many samples came into the part.</returns>
    private int GoOn(ReadOnlySpan<long> ticks)
    {
        if (_usual == 0) { return 0; }
        for (var i = 0; i < ticks.Length; i++)
        {
            if (SampleTiming.IsGap(ticks[i] - _newest, _usual))
            {
                Close();
                return i;
            }

            _newest = ticks[i];
            _count++;
        }

        return ticks.Length;
    }

    private void Close()
    {
        if (_count >= shortest) { _parts.Add(new SamplePart(_first, _count, (_count - 1) * (double)TimeSpan.TicksPerSecond / (_newest - _firstTicks))); }
        _first += _count;
        _usual = _count = 0;
    }
}
