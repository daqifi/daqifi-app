using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

public enum TriggerMode
{
    /// <summary>Shows the signal also when nothing fires.</summary>
    Auto,

    /// <summary>Keeps the last capture until the next one.</summary>
    Normal,

    /// <summary>Takes one capture and stops.</summary>
    Single,
}

/// <summary>What to wait for, and how much to keep around it.</summary>
/// <param name="Level">The level, or null for the middle of the signal.</param>
/// <param name="Hysteresis">How far the signal must go back before the next edge, or null for a part of its height.</param>
/// <param name="SamplesBefore">The samples to keep from before the trigger.</param>
/// <param name="SamplesAfter">The samples from the trigger on, with the one that fired.</param>
public sealed record CaptureSettings(
    TriggerKind Kind, TriggerMode Mode, double? Level, double? Hysteresis, int SamplesBefore, int SamplesAfter)
{
    public int Samples => SamplesBefore + SamplesAfter;
}

/// <summary>The samples of one signal in a capture. The time is in seconds from the trigger.</summary>
public sealed record CaptureTrace(SignalKey Signal, double[] Seconds, double[] Values)
{
    /// <summary>
    /// A longer time between two samples, in seconds, is a gap: some samples were lost. The stream did not stop there, so they
    /// are in one capture.
    /// </summary>
    public double LongestInterval { get; } = Seconds.Length < 2 ? 0 : 2.5 * (Seconds[^1] - Seconds[0]) / (Seconds.Length - 1);

    /// <summary>The longest part without a gap.</summary>
    public Range WithoutGap()
    {
        var (longest, start) = (0..0, 0);
        for (var i = 1; i <= Seconds.Length; i++)
        {
            if (i < Seconds.Length && Seconds[i] - Seconds[i - 1] <= LongestInterval) { continue; }
            if (i - start > longest.End.Value - longest.Start.Value) { longest = start..i; }
            start = i;
        }

        return longest;
    }

    /// <summary>
    /// The seconds from a trigger that was <paramref name="early"/> ticks before the sample at <paramref name="trigger"/>.
    /// The two whole numbers go first: a double that holds a date and time has steps of 12.8 µs.
    /// </summary>
    public static double[] SecondsFrom(long trigger, double early, ReadOnlySpan<long> ticks)
    {
        var seconds = new double[ticks.Length];
        for (var i = 0; i < seconds.Length; i++) { seconds[i] = (ticks[i] - trigger + early) / TimeSpan.TicksPerSecond; }
        return seconds;
    }
}

/// <summary>A piece of the signal around a trigger. It does not change after it is made.</summary>
/// <param name="Source">The signal that the trigger looked at. Its samples are in <paramref name="Traces"/> first.</param>
/// <param name="TriggerTicks">The device time of the trigger, in 100 ns.</param>
/// <param name="IsTriggered">False when nothing fired, and this is only what the signal does now.</param>
/// <param name="Level">The level that was used.</param>
/// <param name="Hysteresis">The hysteresis that was used.</param>
public sealed record Capture(
    SignalKey Source, long TriggerTicks, bool IsTriggered, double Level, double Hysteresis, IReadOnlyList<CaptureTrace> Traces)
{
    public CaptureTrace SourceTrace => Traces[0];
}

public enum CaptureStatus
{
    /// <summary>There are not enough samples yet for the part before the trigger.</summary>
    Filling,

    /// <summary>It waits for the trigger.</summary>
    Armed,

    /// <summary>It fired, and the samples after it are on their way.</summary>
    Fired,

    /// <summary>The one capture of <see cref="TriggerMode.Single"/> is there.</summary>
    Done,
}

/// <summary>What the capture does now, with the newest result.</summary>
public sealed record CaptureState(CaptureStatus Status, Capture? Newest, int Triggers);
