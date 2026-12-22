namespace Daqifi.Desktop.Loggers;

/// <summary>
/// The rate an SD card log or a CSV export was recorded at, found from the steps between its time
/// points (#1214, #1450). A log states the clock of its timestamps, not its sample rate, and a CSV
/// export states only times, so the steps are the only source. Downstream addition.
/// </summary>
/// <remarks>
/// The median step gives the period, so a few gaps (a slow card write) or a few substituted
/// timestamps do not move it. The rate is the mean of the steps near the median: one step is a
/// whole number of 100 ns ticks, so at 22 kHz it is 454 or 455 ticks, and only the mean of many
/// steps gives the rate to the nearest hertz. Only the first <see cref="MaxSteps"/> steps are kept,
/// so a long log costs no more memory than a short one.
/// </remarks>
internal sealed class ImportedSampleRate
{
    /// <summary>The number of steps kept, from the start of the log.</summary>
    internal const int MaxSteps = 4096;

    /// <summary>A step is regular when it is within this fraction of the median step.</summary>
    private const double Tolerance = 0.1;

    /// <summary>The fraction of the steps that must be regular, or the rate is not known.</summary>
    private const double RegularShare = 0.9;

    private readonly List<long> _steps = [];
    private long? _lastTicks;

    /// <summary>Records the timestamp of the next time point of the log.</summary>
    public void Observe(DateTime timestamp) => Observe(timestamp.Ticks);

    /// <inheritdoc cref="Observe(DateTime)"/>
    public void Observe(long ticks)
    {
        if (_steps.Count >= MaxSteps)
        {
            return;
        }

        if (_lastTicks is { } last)
        {
            _steps.Add(ticks - last);
        }

        _lastTicks = ticks;
    }

    /// <summary>
    /// The rate in whole hertz, or 0 when it is not known: fewer than two time points, a time axis
    /// that does not go forward, or steps that are not regular. Every reader of
    /// <see cref="Daqifi.Desktop.Logger.SessionDeviceMetadata.SamplingFrequencyHz"/> takes 0 as not known.
    /// </summary>
    public int Hz
    {
        get
        {
            if (_steps.Count == 0)
            {
                return 0;
            }

            var sorted = _steps.Order().ToArray();
            var median = sorted[(sorted.Length - 1) / 2];
            if (median <= 0)
            {
                return 0;
            }

            var tolerance = median * Tolerance;
            long sum = 0;
            var regular = 0;
            foreach (var step in sorted)
            {
                if (Math.Abs(step - median) <= tolerance)
                {
                    sum += step;
                    regular++;
                }
            }

            if (regular < RegularShare * sorted.Length)
            {
                return 0;
            }

            return (int)Math.Round(TimeSpan.TicksPerSecond * (double)regular / sum);
        }
    }
}
