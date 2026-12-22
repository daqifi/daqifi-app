using Daqifi.Core.Device;
using OxyPlot;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Breaks in the recorded signal, indexed by the first timestamp after each gap. Keep them
/// separate from real samples so range searches, statistics and min/max reduction see only data.
/// </summary>
internal sealed class LoggedPlotGaps
{
    /// <summary>How many steps set the observed period.</summary>
    private const int OBSERVED_STEPS = 257;

    private readonly Dictionary<(string, string), List<double>> _breaks = [];

    internal static LoggedPlotGaps Find(
        Dictionary<(string deviceSerial, string channelName), List<DataPoint>> channels,
        IReadOnlyDictionary<string, int> rates,
        SessionDataRepository.SeekCoverage? coverage = null)
    {
        var gaps = new LoggedPlotGaps();
        foreach (var (key, samples) in channels)
        {
            if (!rates.TryGetValue(key.deviceSerial, out var hz) || hz <= 0) { continue; }

            var period = Math.Max(1000.0 / hz, ObservedPeriod(samples, coverage));
            var threshold = TimestampGapDetector.DefaultGapThresholdMultiplier * period;
            var unreadIndex = 0;
            for (var i = 1; i < samples.Count; i++)
            {
                var left = samples[i - 1].X;
                var right = samples[i].X;
                if (right - left <= threshold) { continue; }

                // Seeks deliberately omit rows. Only break if a contiguous interval that we
                // actually read is long enough to establish that measurements were missing.
                if (coverage is not null && !coverage.ObservedGap(left, right, threshold, ref unreadIndex))
                {
                    continue;
                }

                if (!gaps._breaks.TryGetValue(key, out var times))
                {
                    gaps._breaks[key] = times = [];
                }
                times.Add(right);
            }
        }
        return gaps;
    }

    /// <summary>
    /// Older recordings can store the requested rate before the device capped it (#980).
    /// Use the median of a bounded sample of fully read steps, so neither an isolated hole
    /// nor spacing between database seeks sets the cadence. With fewer than three steps
    /// there is no majority to distinguish a gap from a typical step, so use metadata alone.
    /// </summary>
    private static double ObservedPeriod(List<DataPoint> samples, SessionDataRepository.SeekCoverage? coverage)
    {
        Span<double> steps = stackalloc double[OBSERVED_STEPS];
        var count = 0;
        var unreadIndex = 0;
        for (var i = 1; i < samples.Count && count < steps.Length; i++)
        {
            var left = samples[i - 1].X;
            var right = samples[i].X;
            if (right > left && (coverage is null || coverage.ReadThrough(left, right, ref unreadIndex)))
            {
                steps[count++] = right - left;
            }
        }

        return MedianStep(steps[..count]);
    }

    /// <summary>The median, or 0 for fewer than three steps. Sorts <paramref name="steps"/>.</summary>
    private static double MedianStep(Span<double> steps)
    {
        if (steps.Length < 3) { return 0; }
        steps.Sort();
        return steps[(steps.Length - 1) / 2];
    }

    /// <summary>Finds the gaps of one channel, by the rules of <see cref="Find"/>, while every sample of it
    /// is read in time order. So the samples do not have to be in memory.</summary>
    internal sealed class Finder(int hz)
    {
        private readonly double[] _steps = new double[OBSERVED_STEPS];
        private readonly List<(double At, double Step)> _breaks = [];
        private double _threshold = TimestampGapDetector.DefaultGapThresholdMultiplier * 1000.0 / hz;
        private int _count;

        internal void Add(double left, double right)
        {
            var step = right - left;
            if (step <= 0) { return; }

            if (step > _threshold) { _breaks.Add((right, step)); }
            if (_count < _steps.Length)
            {
                _steps[_count++] = step;
                if (_count == _steps.Length) { UseObservedPeriod(); }
            }
        }

        /// <summary>Stores the gaps in <paramref name="gaps"/>. Call it once, after the last sample.</summary>
        internal void Finish(LoggedPlotGaps gaps, (string deviceSerial, string channelName) key)
        {
            if (_count < _steps.Length) { UseObservedPeriod(); }
            if (_breaks.Count > 0) { gaps._breaks[key] = _breaks.ConvertAll(gap => gap.At); }
        }

        private void UseObservedPeriod()
        {
            _threshold = Math.Max(_threshold,
                TimestampGapDetector.DefaultGapThresholdMultiplier * MedianStep(_steps.AsSpan(0, _count)));
            _breaks.RemoveAll(gap => gap.Step <= _threshold);
        }
    }

    /// <summary>Insert OxyPlot's line breaks only in the final display list. Even when min/max
    /// reduction drops either side of a gap, no pair of retained samples can bridge it.</summary>
    internal List<DataPoint> Apply((string, string) key, List<DataPoint> displayed)
    {
        if (displayed.Count < 2 || !_breaks.TryGetValue(key, out var times)) { return displayed; }

        var next = times.BinarySearch(displayed[0].X);
        next = next < 0 ? ~next : next + 1;
        if (next == times.Count || times[next] > displayed[^1].X) { return displayed; }

        var result = new List<DataPoint>(displayed.Count + Math.Min(times.Count - next, displayed.Count));
        foreach (var point in displayed)
        {
            if (next < times.Count && point.X >= times[next])
            {
                result.Add(DataPoint.Undefined);
                do { next++; } while (next < times.Count && point.X >= times[next]);
            }
            result.Add(point);
        }
        return result;
    }
}
