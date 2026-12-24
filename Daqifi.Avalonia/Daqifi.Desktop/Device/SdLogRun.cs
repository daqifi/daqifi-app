namespace Daqifi.Desktop.Device;

/// <summary>A log to the SD card that the app stopped: how long it ran for the app, and at which rate.</summary>
/// <remarks>
/// The device ends a log by itself when it can write no file for 60 s (a full card, a card that
/// failed or was taken out). It puts nothing in its error queue then, and it accepts the later stop
/// as if the log still ran. But it counts one timer tick for each sample time of the log, and it keeps
/// that count until the next start. So the count gives the time that the device recorded.
/// </remarks>
// Downstream-only: no upstream counterpart.
internal readonly record struct SdLogRun(TimeSpan Elapsed, int RateHz)
{
    /// <summary>
    /// How long the device recorded, when it ended the log clearly before the stop; otherwise null,
    /// also when the device did not give its count.
    /// </summary>
    /// <remarks>
    /// The margin is for the two clocks and for the timer of the device: it runs at approximately
    /// 10 MHz and its period is a whole number, so a high rate is up to 0.4 % lower than asked.
    /// </remarks>
    internal TimeSpan? EndedEarlyAfter(ulong? timerTicks)
    {
        if (timerTicks is not { } ticks || RateHz <= 0) { return null; }

        var recorded = TimeSpan.FromSeconds(ticks / (double)RateHz);
        var margin = TimeSpan.FromSeconds(5) + Elapsed * (0.0005 + RateHz / 5e6);
        return recorded + margin < Elapsed ? recorded : null;
    }
}
