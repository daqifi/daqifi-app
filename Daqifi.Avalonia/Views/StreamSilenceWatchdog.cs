using Daqifi.Desktop.Device;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Decides when a running stream has been silent long enough to be declared dead (#99, #358,
/// #601). The mobile shell owns what a trip does; this class owns only the timing.
/// </summary>
/// <remarks>
/// <para>
/// Silence is measured in elapsed time on <see cref="Clock"/>, not in polls: the render timer's
/// poll rate is not fixed, and a dispatcher timer does not make up the ticks it misses (#601).
/// It is measured from when the last sample ARRIVED (<see cref="SampleArrived"/>, called on the
/// receive thread), not from the poll that first saw it, so a poll that runs late still finds the
/// silence behind it.
/// </para>
/// <para>
/// A stream is dead when either holds on a poll:
/// </para>
/// <list type="bullet">
/// <item>no sample for the window (<see cref="WindowFor"/> the stream rate; <see cref="Window"/> at
/// 4 Hz or more) in the current window. The window starts at
/// <see cref="Start"/>, moves up to every sample, and restarts at the previous poll when an
/// active channel comes back after a stretch with none — silence banked while nothing was enabled
/// is explained silence;</item>
/// <item>no sample for twice the window, whatever the channels did. Without this
/// ceiling, a channel set that changes at least once per window holds the stream open forever.</item>
/// </list>
/// <para>
/// So it never trips while the last sample is younger than the window, and with channels active
/// throughout it trips on the first poll at or after the window of silence.
/// </para>
/// <para>
/// Only silence while the app ran counts (#981). iOS suspends an app soon after it goes to the
/// background: no thread runs, but the socket stays open and the device's samples wait in it.
/// The clock does not stop, so on return the last sample looked as old as the suspension, and the
/// first poll dropped a good connection. When neither a poll nor a backstop tick ran for
/// <see cref="PauseGap"/>, the app was not running, and silence is measured again from the first
/// of them after the pause. A UI-thread stall is not a pause: the backstop timer still ticks on
/// its own thread, so a late poll still finds the silence behind it (review of #604).
/// </para>
/// <para>
/// <see cref="Poll"/> must be called from one thread (the UI thread). <see cref="Start"/> and
/// <see cref="Stop"/> must not race each other; the shell calls both under its counting lock.
/// </para>
/// </remarks>
internal sealed class StreamSilenceWatchdog(TimeProvider clock) : IDisposable
{
    /// <summary>
    /// How long a stream may go without a sample, at 4 Hz or more (see <see cref="WindowFor"/>).
    /// The device streams continuously once started, and the picker's lowest rate (10 Hz) delivers
    /// far more often than this, so eight seconds is comfortably longer than any legitimate gap (a
    /// Wi-Fi hiccup, a GC pause, a brief deschedule) and short enough that a user is not left
    /// staring at a dead plot.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(8);

    /// <summary>
    /// How long the no-data warning shows, at the least, before the watchdog trips (#1183).
    /// </summary>
    public static readonly TimeSpan WarningLead = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long a stream at <paramref name="rateHz"/> may go without a sample: <see cref="Window"/>,
    /// or the no-data warning time plus <see cref="WarningLead"/> when that is longer (#1183). A
    /// profile can set a rate below the picker's, and at 1 or 2 Hz the warning time
    /// (<see cref="StreamStallWatch.WarnAfter"/>, 20 or 10 s) is longer than <see cref="Window"/>:
    /// the stream was dropped before the user was warned.
    /// </summary>
    /// <param name="rateHz">The stream rate; 0 or less when it is not known.</param>
    public static TimeSpan WindowFor(int rateHz)
    {
        var warnedFor = StreamStallWatch.WarnAfter(rateHz) + WarningLead;
        return warnedFor > Window ? warnedFor : Window;
    }

    /// <summary>
    /// How often the backstop timer checks that somebody is still polling. See <see cref="Start"/>.
    /// </summary>
    public static readonly TimeSpan BackstopInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long the app must have shown no sign of running (no poll and no backstop tick) for the
    /// watchdog to treat the time as a pause, not as silence (#981). Several backstop intervals, so
    /// a late timer is not a pause; half the window, so a live stream never trips because of a
    /// pause: what silence counts is what came before the pause, which a live stream keeps short.
    /// </summary>
    public static readonly TimeSpan PauseGap = Window / 2;

    // Clock timestamps. Where the current window started (the stream start, or the previous poll
    // when a channel came back), the previous poll, and when the newest sample ARRIVED — the last
    // written by the receive thread, so it is only touched through Interlocked.
    private long _windowStart;
    private long _lastPollAt;
    private long _lastSampleArrivedAt;
    // The last poll or backstop tick, and where the last pause ended (long.MinValue for none).
    // Written by both the UI thread and the timer thread, and only together, under _runLock: a poll
    // that ran between the two writes saw a recent tick but not the pause, and counted the whole
    // pause as silence (review of #992).
    private readonly object _runLock = new();
    private long _lastRanAt;
    private long _pauseEndedAt = long.MinValue;
    // Whether the previous poll found any active channel.
    private bool _channelsActiveAtLastPoll;
    private ITimer? _backstop;

    /// <summary>The clock silence is measured on.</summary>
    public TimeProvider Clock { get; } = clock;

    /// <summary>
    /// Whether no poll has run for <see cref="BackstopInterval"/>. The backstop polls only then, so
    /// it does nothing while the render timer polls normally.
    /// </summary>
    public bool IsPollOverdue => Clock.GetElapsedTime(_lastPollAt) >= BackstopInterval;

    /// <summary>
    /// Opens a fresh window for a stream that is starting, and starts the backstop timer.
    /// </summary>
    /// <param name="onBackstopTick">
    /// Called every <see cref="BackstopInterval"/> on a timer thread until <see cref="Stop"/>.
    /// The render timer is the view's, and if it stops polling nothing judged the stream at all
    /// (#601); the caller runs its poll from here when <see cref="IsPollOverdue"/>.
    /// </param>
    public void Start(Action onBackstopTick)
    {
        var now = Clock.GetTimestamp();
        // Resetting the arrival time alone would do for the window (Poll moves the window up to
        // it); the window is reset too so every field reads as this stream's.
        _windowStart = _lastPollAt = now;
        Interlocked.Exchange(ref _lastSampleArrivedAt, now);
        lock (_runLock)
        {
            _lastRanAt = now;
            _pauseEndedAt = long.MinValue;
        }
        _channelsActiveAtLastPoll = false;

        _backstop?.Dispose();
        _backstop = Clock.CreateTimer(_ =>
        {
            NoteRunning();
            onBackstopTick();
        }, null, BackstopInterval, BackstopInterval);
    }

    /// <summary>Stops the backstop timer. Every path that ends a stream calls this.</summary>
    public void Stop()
    {
        _backstop?.Dispose();
        _backstop = null;
    }

    /// <summary>Records that a sample arrived now. Safe from any thread, and cheap.</summary>
    public void SampleArrived() => Interlocked.Exchange(ref _lastSampleArrivedAt, Clock.GetTimestamp());

    /// <summary>
    /// Whether the app was paused (see <see cref="PauseGap"/>) and no sample has arrived since.
    /// The shell uses it to say why a stream ended after the app came back from the background.
    /// </summary>
    public bool IsSilentSincePause
    {
        get
        {
            long pauseEndedAt;
            lock (_runLock) { pauseEndedAt = _pauseEndedAt; }
            return pauseEndedAt != long.MinValue && Interlocked.Read(ref _lastSampleArrivedAt) <= pauseEndedAt;
        }
    }

    /// <summary>
    /// Judges the stream at this poll.
    /// </summary>
    /// <param name="channelsActive">Whether any channel that should be producing samples is active.</param>
    /// <param name="rateHz">The stream rate, which sets the window (<see cref="WindowFor"/>).</param>
    /// <param name="silentFor">
    /// How long since the last sample arrived, or since the last pause ended when that is later.
    /// </param>
    /// <returns><see langword="true"/> when the stream is to be declared dead.</returns>
    public bool Poll(bool channelsActive, int rateHz, out TimeSpan silentFor)
    {
        var (now, pauseEndedAt) = NoteRunning();
        if (channelsActive && !_channelsActiveAtLastPoll)
        {
            _windowStart = _lastPollAt;
        }
        _channelsActiveAtLastPoll = channelsActive;
        _lastPollAt = now;

        // Silence while the app was paused is not the stream's: count from the end of the pause.
        var heardFrom = Math.Max(Interlocked.Read(ref _lastSampleArrivedAt), pauseEndedAt);
        _windowStart = Math.Max(_windowStart, heardFrom);
        silentFor = Clock.GetElapsedTime(heardFrom, now);
        SilenceInWindow = Clock.GetElapsedTime(_windowStart, now);
        var window = WindowFor(rateHz);
        return SilenceInWindow >= window || silentFor >= window * 2;
    }

    /// <summary>
    /// The silence the last <see cref="Poll"/> found in the current window: what counts toward the
    /// trip, so silence while no channel was active is not in it. The shell warns from it (#1152).
    /// </summary>
    public TimeSpan SilenceInWindow { get; private set; }

    /// <summary>
    /// Records that the app runs now (a poll or a backstop tick), and that it was paused until now
    /// when nothing ran for <see cref="PauseGap"/>. From either thread.
    /// </summary>
    /// <returns>The time now, and where the last pause ended.</returns>
    private (long Now, long PauseEndedAt) NoteRunning()
    {
        // The time is taken inside the lock too, so the two threads record in time order.
        lock (_runLock)
        {
            var now = Clock.GetTimestamp();
            if (Clock.GetElapsedTime(_lastRanAt, now) >= PauseGap) { _pauseEndedAt = now; }
            _lastRanAt = now;
            return (now, _pauseEndedAt);
        }
    }

    public void Dispose() => Stop();
}
