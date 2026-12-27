namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The clock of one run of the Live Graph: the time it waits for its first sample, and then the time
/// it has data (#1108).
/// </summary>
/// <remarks>
/// A stream sends its first sample 2 to 3 s after the start, or never. <see cref="Elapsed"/> counts
/// from that sample, so it agrees with the DURATION in Logged Data, which is the time from a
/// session's first sample to its last. The phone counts a recording the same way (#1144). A run that
/// logs to the device's SD card sends no samples to the app, so it does not wait.
/// </remarks>
// Downstream-only: no upstream counterpart.
internal sealed class RunClock
{
    private readonly TimeProvider _clock;
    private long _startedAt;
    private bool _isWaiting;

    public RunClock(TimeProvider clock, bool waitForSample)
    {
        _clock = clock;
        Restart(waitForSample);
    }

    /// <summary>True until the first sample, for a run that waits for one.</summary>
    public bool IsWaiting => _isWaiting;

    /// <summary>How long the run has waited for its first sample. Zero when it does not wait.</summary>
    public TimeSpan Waited => _isWaiting ? SinceStart : TimeSpan.Zero;

    /// <summary>How long the run has had data. Zero while it waits.</summary>
    public TimeSpan Elapsed => _isWaiting ? TimeSpan.Zero : SinceStart;

    private TimeSpan SinceStart => _clock.GetElapsedTime(_startedAt);

    /// <summary>Counts again from zero.</summary>
    /// <param name="waitForSample">True to count only from the next <see cref="SampleArrived"/>.</param>
    public void Restart(bool waitForSample)
    {
        _startedAt = _clock.GetTimestamp();
        _isWaiting = waitForSample;
    }

    /// <summary>Ends the wait, and <see cref="Elapsed"/> counts from now.</summary>
    /// <returns>False when the run did not wait. Nothing changes then.</returns>
    public bool SampleArrived()
    {
        if (!_isWaiting)
        {
            return false;
        }

        Restart(waitForSample: false);
        return true;
    }
}
