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
/// <item>no sample for <see cref="Window"/> in the current window. The window starts at
/// <see cref="Start"/>, moves up to every sample, and restarts at the previous poll when an
/// active channel comes back after a stretch with none — silence banked while nothing was enabled
/// is explained silence;</item>
/// <item>no sample for twice <see cref="Window"/>, whatever the channels did. Without this
/// ceiling, a channel set that changes at least once per window holds the stream open forever.</item>
/// </list>
/// <para>
/// So it never trips while the last sample is younger than <see cref="Window"/>, and with channels
/// active throughout it trips on the first poll at or after <see cref="Window"/> of silence.
/// </para>
/// <para>
/// <see cref="Poll"/> must be called from one thread (the UI thread). <see cref="Start"/> and
/// <see cref="Stop"/> must not race each other; the shell calls both under its counting lock.
/// </para>
/// </remarks>
internal sealed class StreamSilenceWatchdog(TimeProvider clock) : IDisposable
{
    /// <summary>
    /// How long a stream may go without a sample. The device streams continuously once started,
    /// and the lowest selectable rate still delivers far more often than this, so eight seconds is
    /// comfortably longer than any legitimate gap (a Wi-Fi hiccup, a GC pause, a brief deschedule)
    /// and short enough that a user is not left staring at a dead plot.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(8);

    /// <summary>
    /// How often the backstop timer checks that somebody is still polling. See <see cref="Start"/>.
    /// </summary>
    public static readonly TimeSpan BackstopInterval = TimeSpan.FromSeconds(1);

    // Clock timestamps. Where the current window started (the stream start, or the previous poll
    // when a channel came back), the previous poll, and when the newest sample ARRIVED — the last
    // written by the receive thread, so it is only touched through Interlocked.
    private long _windowStart;
    private long _lastPollAt;
    private long _lastSampleArrivedAt;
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
        _channelsActiveAtLastPoll = false;

        _backstop?.Dispose();
        _backstop = Clock.CreateTimer(_ => onBackstopTick(), null, BackstopInterval, BackstopInterval);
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
    /// Judges the stream at this poll.
    /// </summary>
    /// <param name="channelsActive">Whether any channel that should be producing samples is active.</param>
    /// <param name="silentFor">How long since the last sample arrived.</param>
    /// <returns><see langword="true"/> when the stream is to be declared dead.</returns>
    public bool Poll(bool channelsActive, out TimeSpan silentFor)
    {
        var now = Clock.GetTimestamp();
        if (channelsActive && !_channelsActiveAtLastPoll)
        {
            _windowStart = _lastPollAt;
        }
        _channelsActiveAtLastPoll = channelsActive;
        _lastPollAt = now;

        var lastSampleAt = Interlocked.Read(ref _lastSampleArrivedAt);
        _windowStart = Math.Max(_windowStart, lastSampleAt);
        silentFor = Clock.GetElapsedTime(lastSampleAt, now);
        return Clock.GetElapsedTime(_windowStart, now) >= Window || silentFor >= Window * 2;
    }

    public void Dispose() => Stop();
}
