namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// A clock that moves only when the test moves it. Its timers fire only when the test calls
/// <see cref="FireTimers"/> or <see cref="FireDueTimers"/>.
/// </summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _ticks;

    public void Advance(TimeSpan by) => _ticks += by.Ticks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        _timers.Add(timer);
        return timer;
    }

    public int LiveTimers => _timers.Count(t => !t.IsDisposed);

    public void FireTimers()
    {
        foreach (var timer in _timers.Where(t => !t.IsDisposed).ToList()) { timer.Fire(); }
    }

    /// <summary>Fires the timers whose time has come. For one-shot timers, as <c>Task.Delay</c> makes.</summary>
    public void FireDueTimers()
    {
        foreach (var timer in _timers.Where(t => !t.IsDisposed && t.DueAt <= _ticks).ToList()) { timer.Fire(); }
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        public bool IsDisposed { get; private set; }

        public long DueAt { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            DueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock._ticks + dueTime.Ticks;
            return !IsDisposed;
        }

        public void Dispose() => IsDisposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
