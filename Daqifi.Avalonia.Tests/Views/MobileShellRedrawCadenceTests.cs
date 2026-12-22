using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Pins the phone live graph's redraw cadence (#1016): about 30 redraws a second while a redraw
/// costs up to about 16 ms, and fewer when it costs more.
/// </summary>
/// <remarks>
/// The phone polled every 50 ms and redrew on every second poll, so the trace moved in steps of
/// 100 ms (9.8 fps measured on a Galaxy A16). The view now redraws on every 33 ms tick, under a
/// redraw budget of twice the last redraw's cost. With the desktop's factor of 3 (#595), a 16 channel
/// redraw of 15 to 18 ms on the A16 got only every second tick, 15 fps.
/// </remarks>
public class MobileShellRedrawCadenceTests
{
    private const long Interval = MobileShellView.RenderTimerIntervalMs;

    [Fact]
    public void The_render_timer_ticks_about_30_times_a_second() =>
        Assert.InRange(1000.0 / Interval, 30, 31);

    /// <summary>
    /// Avalonia restarts the timer after its handler returns, so a tick comes a little late. Each
    /// tick must still redraw while the last redraw cost the UI thread 16 ms or less (the A16 at
    /// 16 channels x 1 kHz measured 8.5 to 10.4 ms median, 13.5 ms p95).
    /// </summary>
    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(0.0, 1)]
    [InlineData(0.0, 3)]
    [InlineData(5.0, 0)]
    [InlineData(13.5, 0)]
    [InlineData(16.0, 0)]
    public void A_cheap_redraw_is_due_on_every_tick(double lastRenderMs, long lateMs) =>
        Assert.True(MobileShellView.IsRedrawDue(1000 + Interval + lateMs, 1000, lastRenderMs));

    /// <summary>
    /// A 25 ms redraw waits at least 50 ms, so it skips one tick and draws on the next: 15 fps, with
    /// the plot on at most about half of the UI thread. A slow phone keeps its UI.
    /// </summary>
    [Fact]
    public void An_expensive_redraw_skips_ticks()
    {
        Assert.False(MobileShellView.IsRedrawDue(1000 + Interval, 1000, 25));
        Assert.True(MobileShellView.IsRedrawDue(1000 + 2 * Interval, 1000, 25));
    }

    /// <summary>
    /// A redraw of 125 ms or less still leaves the plot moving at 4 fps. A dearer one leaves the UI thread
    /// free for as long as it took, up to 1 s, also while the plot is frozen (#1434).
    /// </summary>
    [Theory]
    [InlineData(125, false, 250)]
    [InlineData(400, false, 800)]
    [InlineData(400, true, 800)]
    [InlineData(5000, false, 6000)]
    public void A_very_expensive_redraw_leaves_time_for_a_touch(double lastRenderMs, bool frozen, long intervalMs)
    {
        Assert.False(MobileShellView.IsRedrawDue(1000 + intervalMs - 1, 1000, lastRenderMs, frozen));
        Assert.True(MobileShellView.IsRedrawDue(1000 + intervalMs, 1000, lastRenderMs, frozen));
    }

    /// <summary>
    /// A render of 5 s makes one redraw wait. The redraw after it, and the first one of a new stream, do
    /// not wait for that render again.
    /// </summary>
    [Fact]
    public void A_render_is_paid_for_once()
    {
        var cost = new MobileShellView.RenderCostOnce();
        Assert.Equal(5000, cost.Read(1, 5000));
        Assert.Equal(5000, cost.Read(1, 5000)); // a tick that was not due

        cost.Forget(1); // the redraw is asked for, or no stream runs

        Assert.Equal(0, cost.Read(1, 5000));
        Assert.Equal(12, cost.Read(2, 12));
    }

    /// <summary>Two redraws are never closer than the desktop floor, however cheap.</summary>
    [Fact]
    public void Redraws_are_never_closer_than_24_ms() =>
        Assert.False(MobileShellView.IsRedrawDue(1000 + 23, 1000, 0));
}
