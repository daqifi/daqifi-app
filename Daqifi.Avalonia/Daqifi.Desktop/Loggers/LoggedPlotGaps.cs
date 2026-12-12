using Daqifi.Core.Device;
using OxyPlot;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Breaks in the recorded signal, indexed by the first timestamp after each gap. Keep them
/// separate from real samples so range searches, statistics and min/max reduction see only data.
/// </summary>
internal sealed class LoggedPlotGaps
{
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

            // Use Core's gap tolerance with the device's recorded nominal period (X is in ms).
            var threshold = TimestampGapDetector.DefaultGapThresholdMultiplier * 1000.0 / hz;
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
