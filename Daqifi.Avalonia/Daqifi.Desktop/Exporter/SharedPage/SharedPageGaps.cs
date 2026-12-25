// Avalonia-only: no upstream counterpart, so no @port marker.

using Daqifi.Core.Device;

namespace Daqifi.Desktop.Exporter.SharedPage;

/// <summary>
/// Finds the gaps of one channel by the rule of the Logged Data plot (<c>LoggedPlotGaps.Finder</c>), in
/// ticks and with both sides of each gap. <c>SharedPageExporterTests</c> holds the two rules together.
/// </summary>
/// <param name="hz">The stored rate of the device. Zero or less means unknown, and then no gap is known.</param>
internal sealed class SharedPageGaps(int hz)
{
    private const int OBSERVED_STEPS = 257;

    private readonly long[] _steps = new long[OBSERVED_STEPS];
    private readonly List<(long Left, long Right)> _gaps = [];
    private double _threshold = hz > 0
        ? TimestampGapDetector.DefaultGapThresholdMultiplier * TimeSpan.TicksPerSecond / hz
        : double.PositiveInfinity;
    private int _count;
    private long? _last;

    /// <summary>False when the session does not store the rate of the device.</summary>
    internal bool AreKnown => hz > 0;

    internal void Add(long ticks)
    {
        var last = _last;
        _last = ticks;
        if (last is not { } left || !AreKnown) { return; }

        var step = ticks - left;
        if (step <= 0) { return; }

        if (step > _threshold) { _gaps.Add((left, ticks)); }
        if (_count < _steps.Length)
        {
            _steps[_count++] = step;
            if (_count == _steps.Length) { UseObservedPeriod(); }
        }
    }

    /// <summary>The gaps, in time order. Call it once, after the last reading.</summary>
    internal IReadOnlyList<(long Left, long Right)> Finish()
    {
        if (_count < _steps.Length) { UseObservedPeriod(); }
        return _gaps;
    }

    // An older recording can store the requested rate from before the device limited it (#980).
    private void UseObservedPeriod()
    {
        _threshold = Math.Max(_threshold, TimestampGapDetector.DefaultGapThresholdMultiplier * MedianStep(_steps.AsSpan(0, _count)));
        _gaps.RemoveAll(gap => gap.Right - gap.Left <= _threshold);
    }

    /// <summary>The median, or 0 for fewer than three steps. Sorts <paramref name="steps"/>.</summary>
    internal static long MedianStep(Span<long> steps)
    {
        if (steps.Length < 3) { return 0; }
        steps.Sort();
        return steps[(steps.Length - 1) / 2];
    }
}
