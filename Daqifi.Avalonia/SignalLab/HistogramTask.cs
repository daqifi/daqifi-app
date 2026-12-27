using System.Diagnostics;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>Keeps the histogram and the statistics of the last seconds of one live signal up to date.</summary>
public sealed class HistogramTask(SignalKey signal, TimeSpan span) : LabTask
{
    /// <summary>The time between two results: 10 in a second.</summary>
    private static readonly long Interval = Stopwatch.Frequency / 10;

    private const int CostFactor = 10;

    /// <summary>60 s at the highest rate of one channel, with room to spare.</summary>
    private const int MostSamples = 1 << 20;

    /// <summary>The room before the rate is known, so that the start of a fast signal is not lost.</summary>
    private const int LeastSamples = 1 << 14;

    private double[] _values = [];
    private long[] _ticks = [];
    private long _seen;
    private volatile Histogram? _newest;

    public SignalKey Signal { get; } = signal;

    /// <summary>The newest result, or null before the first sample. Any thread can read it.</summary>
    public Histogram? Newest => _newest;

    protected override void Run(SignalLabEngine engine)
    {
        var now = Stopwatch.GetTimestamp();
        if (now < NextAt) { return; }
        var ring = engine.RingOf(Signal);
        var written = ring.Written;
        if (written == _seen) { return; }
        _seen = written;

        MakeRoom(ring);
        var count = ring.CopyNewest(_values, _ticks);
        var first = FirstWithin(_ticks.AsSpan(0, count), span.Ticks);
        _newest = Histogram.Build(_values.AsSpan(first, count - first), _newest);
        NextAt = now + Math.Max(Interval, (Stopwatch.GetTimestamp() - now) * CostFactor);
    }

    /// <summary>The first of the newest samples that are not older than <paramref name="span"/>. A clock that went back starts again.</summary>
    internal static int FirstWithin(ReadOnlySpan<long> ticks, long span)
    {
        if (ticks.IsEmpty) { return 0; }
        var first = ticks.Length - 1;
        while (first > 0 && ticks[first - 1] <= ticks[first] && ticks[^1] - ticks[first - 1] < span) { first--; }
        return first;
    }

    private void MakeRoom(SampleRing ring)
    {
        Span<double> values = stackalloc double[64];
        Span<long> ticks = stackalloc long[64];
        var timing = SampleTiming.Read(ticks[..ring.CopyNewest(values, ticks)]);
        var needed = (int)Math.Clamp(timing.RateHz * span.TotalSeconds * 1.1, LeastSamples, MostSamples);
        if (needed <= _values.Length) { return; }
        _values = new double[needed];
        _ticks = new long[needed];
        ring.EnsureCapacity(needed);
    }
}
