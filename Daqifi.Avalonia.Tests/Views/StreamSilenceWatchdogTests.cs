using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The timing of <see cref="StreamSilenceWatchdog"/>, on its own. The shell-level behaviour (what a
/// trip does, through a real Core device) is in <see cref="MobileShellSilentStreamWatchdogTests"/>.
/// </summary>
/// <remarks>
/// The two randomized tests drive many fixed-seed schedules of sample arrivals, render polls that
/// run late or stop, the backstop timer, and channels that come and go, and check the watchdog's
/// promises against a model kept by the test: it never trips while the last sample is younger than
/// the window, and it always trips by the first poll after the window (or after the ceiling, when
/// channels come and go). Times are whole milliseconds since the stream started.
/// </remarks>
public sealed class StreamSilenceWatchdogTests
{
    private const int WindowMs = 8_000;
    private const int BackstopMs = 1_000;

    /// <summary>A stream rate at which the window is <see cref="StreamSilenceWatchdog.Window"/>.</summary>
    private const int RateHz = 100;

    [Fact]
    public void The_window_and_backstop_are_the_documented_values()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(WindowMs), StreamSilenceWatchdog.Window);
        Assert.Equal(TimeSpan.FromMilliseconds(BackstopMs), StreamSilenceWatchdog.BackstopInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(WindowMs / 2), StreamSilenceWatchdog.PauseGap);
    }

    /// <summary>
    /// Issue #1183: at 1 or 2 Hz the no-data warning comes after 20 or 10 s, so the window is the
    /// warning time plus a lead, and the warning shows before the trip at every rate. At 4 Hz or
    /// more the window stays at 8 s.
    /// </summary>
    [Theory]
    [InlineData(1, 23_000)]
    [InlineData(2, 13_000)]
    [InlineData(3, 9_666)]
    [InlineData(4, WindowMs)]
    [InlineData(100, WindowMs)]
    [InlineData(0, WindowMs)]
    public void The_window_is_longer_than_the_no_data_warning_at_every_rate(int rateHz, int windowMs)
    {
        var window = StreamSilenceWatchdog.WindowFor(rateHz);
        Assert.Equal(windowMs, (int)window.TotalMilliseconds);
        Assert.True(window >= Daqifi.Desktop.Device.StreamStallWatch.WarnAfter(rateHz) + StreamSilenceWatchdog.WarningLead);
    }

    /// <summary>
    /// Issue #1183, through <see cref="StreamSilenceWatchdog.Poll"/>: a silent stream at 1 Hz does
    /// not trip at 8 s, and trips at the window for its rate.
    /// </summary>
    [Fact]
    public void A_silent_stream_at_one_hertz_trips_at_its_own_window_not_at_eight_seconds()
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Start(() => { });
        Assert.Equal(TimeSpan.FromSeconds(23), StreamSilenceWatchdog.WindowFor(1));

        for (var second = 1; second < 23; second++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.False(watchdog.Poll(true, 1, out _), $"Tripped after {second} s at 1 Hz.");
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(watchdog.Poll(true, 1, out var silentFor));
        Assert.Equal(TimeSpan.FromSeconds(23), silentFor);
    }

    /// <summary>
    /// Issue #981. iOS suspended the app for 30 s in the background: no poll and no backstop tick
    /// ran, and the samples waited in the socket. The first tick after the return must not trip,
    /// and the stream goes on when the waiting samples arrive.
    /// </summary>
    [Fact]
    public void A_pause_with_no_poll_and_no_tick_is_not_silence()
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        var dead = false;
        watchdog.Start(() => dead |= watchdog.Poll(true, RateHz, out _));
        clock.Advance(TimeSpan.FromMilliseconds(500));
        watchdog.SampleArrived();
        Assert.False(watchdog.Poll(true, RateHz, out _));

        clock.Advance(TimeSpan.FromSeconds(30));
        clock.FireTimers();   // the backstop runs first on return

        Assert.False(dead, "The time the app was suspended counted as silence.");
        Assert.True(watchdog.IsSilentSincePause);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        watchdog.SampleArrived();   // the samples that waited in the socket
        Assert.False(watchdog.Poll(true, RateHz, out var silentFor));
        Assert.Equal(TimeSpan.Zero, silentFor);
        Assert.False(watchdog.IsSilentSincePause);
    }

    /// <summary>
    /// The same pause, with the render timer's poll first on return instead of the backstop.
    /// </summary>
    [Fact]
    public void A_pause_is_found_by_a_poll_that_runs_before_the_backstop()
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Start(() => { });

        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.False(watchdog.Poll(true, RateHz, out var silentFor), "The time the app was suspended counted as silence.");
        Assert.Equal(TimeSpan.Zero, silentFor);
        Assert.True(watchdog.IsSilentSincePause);
    }

    /// <summary>
    /// A pause does not hide a dead stream: with no sample after the return, the watchdog trips one
    /// window after the pause ended, and says that the silence followed a pause.
    /// </summary>
    [Fact]
    public void A_stream_still_silent_a_window_after_a_pause_trips()
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Start(() => { });
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(watchdog.Poll(true, RateHz, out _));

        Run(clock, TimeSpan.FromMilliseconds(WindowMs - 1));
        Assert.False(watchdog.Poll(true, RateHz, out _));
        clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.True(watchdog.Poll(true, RateHz, out var silentFor));
        Assert.Equal(StreamSilenceWatchdog.Window, silentFor);
        Assert.True(watchdog.IsSilentSincePause);
    }

    /// <summary>
    /// A UI-thread stall is not a pause (review of #604). The backstop timer still ticks on its own
    /// thread while the polls it posts wait, so the poll that finally runs finds all the silence.
    /// </summary>
    [Fact]
    public void A_UI_stall_with_the_backstop_still_ticking_is_not_a_pause()
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Start(() => { });   // the posted poll waits behind the stalled UI thread
        clock.Advance(TimeSpan.FromSeconds(1));
        watchdog.SampleArrived();

        for (var second = 0; second < 9; second++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            clock.FireTimers();
        }

        Assert.True(watchdog.Poll(true, RateHz, out var silentFor));
        Assert.Equal(TimeSpan.FromSeconds(9), silentFor);
        Assert.False(watchdog.IsSilentSincePause);
    }

    /// <summary>
    /// Review of #992: on return, the first backstop tick and the first render poll can overlap.
    /// The tick recorded that the app ran, and was preempted before it recorded the pause. A poll
    /// in that gap saw a recent tick, no pause, and 30 s of silence, and ended the recording. The
    /// poll must see both or neither. The tick is held exactly in that gap here.
    /// </summary>
    [Fact]
    public async Task A_poll_that_overlaps_the_first_tick_after_a_pause_does_not_trip()
    {
        using var clock = new HoldingClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Start(() => { });
        clock.Advance(TimeSpan.FromSeconds(30));

        var tick = Task.Run(() =>
        {
            clock.HoldThisThread();
            clock.Tick();
        });
        Assert.True(clock.Held.Wait(TimeSpan.FromSeconds(10)), "Arrangement: the tick never reached the clock.");

        var poll = Task.Run(() => (Dead: watchdog.Poll(true, RateHz, out var silentFor), SilentFor: silentFor));
        // A poll that does not wait for the tick has finished by now. One that waits is held.
        await Task.WhenAny(poll, Task.Delay(TimeSpan.FromMilliseconds(200)));
        clock.Release.Set();
        await tick.WaitAsync(TimeSpan.FromSeconds(10));
        var (dead, silent) = await poll.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(dead, $"A poll during the first tick after a pause found {silent} of silence.");
        Assert.Equal(TimeSpan.Zero, silent);
        Assert.True(watchdog.IsSilentSincePause);
    }

    /// <summary>A restart forgets the previous stream's pause.</summary>
    [Fact]
    public void A_restart_forgets_a_pause()
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Start(() => { });
        clock.Advance(TimeSpan.FromSeconds(30));
        watchdog.Poll(true, RateHz, out _);
        Assert.True(watchdog.IsSilentSincePause);

        watchdog.Stop();
        watchdog.Start(() => { });

        Assert.False(watchdog.IsSilentSincePause);
    }

    /// <summary>
    /// Channels active throughout. For every schedule: no trip while the last sample (or the start)
    /// is younger than the window, a trip on the first poll at or after it, and — with the backstop
    /// standing in for a render timer that runs late or stops — that poll comes no later than the
    /// window plus two backstop intervals after the last sample.
    /// </summary>
    [Fact]
    public void With_channels_active_it_trips_exactly_when_the_last_sample_is_a_window_old()
    {
        var random = new Random(20261129);
        for (var run = 0; run < 2_000; run++)
        {
            var samples = SampleSchedule(random, maxGapMs: WindowMs - 1);
            var lastSampleMs = samples.Count > 0 ? samples[^1] : 0;
            var renderPolls = RenderPollSchedule(random, endMs: lastSampleMs + 3 * WindowMs);

            var tripMs = Simulate(samples, renderPolls, endMs: lastSampleMs + 3 * WindowMs,
                channelsActiveAt: _ => true,
                judge: (nowMs, lastArrivalMs, _, dead, silentFor) =>
                {
                    var silentMs = nowMs - lastArrivalMs;
                    Assert.Equal(TimeSpan.FromMilliseconds(silentMs), silentFor);
                    Assert.True(dead == silentMs >= WindowMs,
                        $"run {run}: at {nowMs} ms, {silentMs} ms after the last sample, dead={dead}.");
                });

            Assert.True(tripMs is not null, $"run {run}: a stream silent from {lastSampleMs} ms never tripped.");
            Assert.InRange(tripMs.Value, lastSampleMs + WindowMs, lastSampleMs + WindowMs + 2 * BackstopMs);
        }
    }

    /// <summary>
    /// Channels that come and go, with sample gaps that may exceed the window. For every schedule:
    /// no trip while the last sample is younger than the window; no trip for a window after a
    /// channel came back (measured from the poll before it came back) unless the ceiling has been
    /// reached; and always a trip by the first poll at or after the ceiling.
    /// </summary>
    [Fact]
    public void With_channels_coming_and_going_it_honours_the_fresh_window_and_the_ceiling()
    {
        var random = new Random(20261130);
        for (var run = 0; run < 2_000; run++)
        {
            var samples = SampleSchedule(random, maxGapMs: 2 * WindowMs);
            var lastSampleMs = samples.Count > 0 ? samples[^1] : 0;
            var endMs = lastSampleMs + 4 * WindowMs;
            var renderPolls = RenderPollSchedule(random, endMs);
            // Channels flip at random times; between flips they hold.
            var flips = new List<int>();
            for (var t = random.Next(0, 6_000); t < endMs; t += random.Next(200, 12_000)) { flips.Add(t); }
            bool ActiveAt(int ms) => flips.Count(f => f <= ms) % 2 == 0;

            var tripMs = Simulate(samples, renderPolls, endMs, ActiveAt,
                judge: (nowMs, lastArrivalMs, freshWindowFromMs, dead, _) =>
                {
                    var silentMs = nowMs - lastArrivalMs;
                    if (silentMs < WindowMs)
                    {
                        Assert.False(dead, $"run {run}: tripped at {nowMs} ms, {silentMs} ms after a sample.");
                    }
                    if (silentMs >= 2 * WindowMs)
                    {
                        Assert.True(dead, $"run {run}: at {nowMs} ms, {silentMs} ms after the last sample, past the ceiling.");
                    }
                    if (freshWindowFromMs is { } from && nowMs - from < WindowMs && silentMs < 2 * WindowMs)
                    {
                        Assert.False(dead, $"run {run}: tripped at {nowMs} ms, {nowMs - from} ms into a fresh window.");
                    }
                });

            Assert.True(tripMs is not null, $"run {run}: never tripped.");
        }
    }

    /// <summary>
    /// A restart — the same device again, or a different one — opens a fresh window, however close
    /// the previous stream came to tripping.
    /// </summary>
    [Fact]
    public void A_restart_opens_a_fresh_window()
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Start(() => { });
        Run(clock, TimeSpan.FromMilliseconds(WindowMs - 1));
        Assert.False(watchdog.Poll(true, RateHz, out _));

        watchdog.Stop();
        watchdog.Start(() => { });

        Run(clock, TimeSpan.FromMilliseconds(WindowMs - 1));
        Assert.False(watchdog.Poll(true, RateHz, out _), "The previous stream's silence carried over into the restart.");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(watchdog.Poll(true, RateHz, out var silentFor));
        Assert.Equal(StreamSilenceWatchdog.Window, silentFor);
    }

    /// <summary>
    /// A restart also forgets that the previous stream ended with its channels off: the restarted
    /// stream's window starts at the restart, not at the old stream's last poll.
    /// </summary>
    [Fact]
    public void A_restart_after_a_stream_with_no_channels_starts_its_window_at_the_restart()
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Start(() => { });
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.False(watchdog.Poll(false, RateHz, out _));
        watchdog.Stop();

        clock.Advance(TimeSpan.FromSeconds(30));
        watchdog.Start(() => { });
        Run(clock, TimeSpan.FromMilliseconds(WindowMs - 1));

        Assert.False(watchdog.Poll(true, RateHz, out _));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(watchdog.Poll(true, RateHz, out _));
    }

    /// <summary>
    /// The backstop timer lives from Start to Stop. Starting twice leaves one timer, and Stop and
    /// Dispose are safe whether or not anything was started.
    /// </summary>
    [Fact]
    public void The_backstop_timer_lives_from_start_to_stop()
    {
        var clock = new ManualClock();
        var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Stop();
        Assert.Equal(0, clock.LiveTimers);

        var ticks = 0;
        watchdog.Start(() => ticks++);
        watchdog.Start(() => ticks++);
        Assert.Equal(1, clock.LiveTimers);
        clock.FireTimers();
        Assert.Equal(1, ticks);

        watchdog.Stop();
        Assert.Equal(0, clock.LiveTimers);
        clock.FireTimers();
        Assert.Equal(1, ticks);

        watchdog.Start(() => ticks++);
        watchdog.Dispose();
        Assert.Equal(0, clock.LiveTimers);
    }

    /// <summary>
    /// A poll is overdue only once the backstop interval has passed since the last poll, or since
    /// the start when nothing has polled yet.
    /// </summary>
    [Fact]
    public void A_poll_is_overdue_one_backstop_interval_after_the_last_poll()
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        watchdog.Start(() => { });

        clock.Advance(TimeSpan.FromMilliseconds(BackstopMs - 1));
        Assert.False(watchdog.IsPollOverdue);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(watchdog.IsPollOverdue);

        watchdog.Poll(true, RateHz, out _);
        Assert.False(watchdog.IsPollOverdue);
        clock.Advance(TimeSpan.FromMilliseconds(BackstopMs));
        Assert.True(watchdog.IsPollOverdue);
    }

    /// <summary>
    /// Moves the clock while the app runs: the backstop ticks every interval, as it does while the
    /// process is scheduled. A bare <see cref="ManualClock.Advance"/> of <see cref="StreamSilenceWatchdog.PauseGap"/>
    /// or more is a pause (#981).
    /// </summary>
    private static void Run(ManualClock clock, TimeSpan span)
    {
        var step = TimeSpan.FromMilliseconds(BackstopMs);
        for (; span > step; span -= step)
        {
            clock.Advance(step);
            clock.FireTimers();
        }
        clock.Advance(span);
    }

    /// <summary>
    /// Sample arrival times, in increasing order, each gap (and the first, from the start) at most
    /// <paramref name="maxGapMs"/>. Sometimes none at all.
    /// </summary>
    private static List<int> SampleSchedule(Random random, int maxGapMs)
    {
        var samples = new List<int>();
        var count = random.Next(0, 40);
        var t = 0;
        for (var i = 0; i < count; i++)
        {
            // Mostly a healthy stream's short gaps, sometimes a gap close to the limit.
            t += random.Next(3) == 0 ? random.Next(0, maxGapMs + 1) : random.Next(0, 200);
            samples.Add(t);
        }
        return samples;
    }

    /// <summary>
    /// Render poll times: the normal 50 ms tick, polls that run seconds late, and a render timer
    /// that stops for good at a random point — sometimes before the stream even starts.
    /// </summary>
    private static List<int> RenderPollSchedule(Random random, int endMs)
    {
        var polls = new List<int>();
        var stopsAt = random.Next(0, endMs + 1);
        for (var t = 0; ;)
        {
            t += random.Next(10) switch
            {
                0 => random.Next(1_000, 10_000),
                1 or 2 => random.Next(100, 1_000),
                _ => random.Next(1, 100),
            };
            if (t > stopsAt) { break; }
            polls.Add(t);
        }
        return polls;
    }

    private delegate void Judge(int nowMs, int lastArrivalMs, int? freshWindowFromMs, bool dead, TimeSpan silentFor);

    /// <summary>
    /// Runs one stream from 0 to <paramref name="endMs"/>: samples, render polls, and the backstop
    /// firing every interval (polling only when one is overdue, as the shell does). Passes every
    /// verdict to <paramref name="judge"/> with the test's own model of the stream, and returns
    /// when the first trip happened — the shell tears the stream down there, so the run ends.
    /// </summary>
    private static int? Simulate(
        List<int> samples, List<int> renderPolls, int endMs, Func<int, bool> channelsActiveAt, Judge judge)
    {
        var clock = new ManualClock();
        using var watchdog = new StreamSilenceWatchdog(clock);
        var nowMs = 0;
        var lastArrivalMs = 0;
        int? tripMs = null;
        var lastPollMs = 0;
        var activeAtLastPoll = false;
        int? freshWindowFromMs = null;

        void PollNow()
        {
            if (tripMs is not null) { return; }
            var active = channelsActiveAt(nowMs);
            if (!active) { freshWindowFromMs = null; }
            else if (!activeAtLastPoll) { freshWindowFromMs = lastPollMs; }
            activeAtLastPoll = active;
            lastPollMs = nowMs;

            var dead = watchdog.Poll(active, RateHz, out var silentFor);
            judge(nowMs, lastArrivalMs, freshWindowFromMs, dead, silentFor);
            if (dead) { tripMs = nowMs; }
        }

        watchdog.Start(() =>
        {
            if (watchdog.IsPollOverdue) { PollNow(); }
        });

        // Events in time order. At the same instant a sample lands before a poll sees it.
        var events = samples.Select(t => (At: t, Kind: 0))
            .Concat(renderPolls.Select(t => (At: t, Kind: 1)))
            .Concat(Enumerable.Range(1, endMs / BackstopMs).Select(k => (At: k * BackstopMs, Kind: 2)))
            .OrderBy(e => e.At).ThenBy(e => e.Kind);

        foreach (var (at, kind) in events)
        {
            if (at > endMs || tripMs is not null) { break; }
            clock.Advance(TimeSpan.FromMilliseconds(at - nowMs));
            nowMs = at;
            switch (kind)
            {
                case 0:
                    watchdog.SampleArrived();
                    lastArrivalMs = nowMs;
                    break;
                case 1:
                    PollNow();
                    break;
                default:
                    clock.FireTimers();
                    break;
            }
        }

        return tripMs;
    }

    /// <summary>
    /// A manual clock that can hold one thread inside the watchdog: the first time that thread
    /// asks for <see cref="TimestampFrequency"/> (which <see cref="TimeProvider.GetElapsedTime(long, long)"/>
    /// does), it signals <see cref="Held"/> and waits for <see cref="Release"/>.
    /// </summary>
    private sealed class HoldingClock : TimeProvider, IDisposable
    {
        private readonly List<TimerCallback> _callbacks = [];
        private long _ticks;
        private int _heldThread = -1;

        public ManualResetEventSlim Held { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public override long TimestampFrequency
        {
            get
            {
                if (Interlocked.CompareExchange(ref _heldThread, -1, Environment.CurrentManagedThreadId)
                    == Environment.CurrentManagedThreadId)
                {
                    Held.Set();
                    Release.Wait(TimeSpan.FromSeconds(10));
                }
                return TimeSpan.TicksPerSecond;
            }
        }

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

        public void HoldThisThread() => Volatile.Write(ref _heldThread, Environment.CurrentManagedThreadId);

        /// <summary>Runs every timer's callback on the calling thread.</summary>
        public void Tick()
        {
            TimerCallback[] callbacks;
            lock (_callbacks) { callbacks = [.. _callbacks]; }
            foreach (var callback in callbacks) { callback(null); }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_callbacks) { _callbacks.Add(callback); }
            return new NoTimer();
        }

        public void Dispose()
        {
            Held.Dispose();
            Release.Dispose();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
