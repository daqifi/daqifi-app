using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Loggers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Pins the phone live graph's redraw cadence (#1016): about 30 redraws a second while a redraw is
/// cheap, and fewer when it is expensive.
/// </summary>
/// <remarks>
/// The phone polled every 50 ms and redrew on every second poll, so the trace moved in steps of
/// 100 ms (9.8 fps measured on a Galaxy A16). The view now redraws on every 33 ms tick, under the
/// desktop graph's redraw budget (#595).
/// </remarks>
public class MobileShellRedrawCadenceTests
{
    private const long Interval = MobileShellView.RenderTimerIntervalMs;

    [Fact]
    public void The_render_timer_ticks_about_30_times_a_second() =>
        Assert.InRange(1000.0 / Interval, 30, 31);

    /// <summary>
    /// Avalonia restarts the timer after its handler returns, so a tick comes a little late. Each
    /// tick must still redraw while the last redraw cost the UI thread 11 ms or less.
    /// </summary>
    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(0.0, 1)]
    [InlineData(0.0, 3)]
    [InlineData(5.0, 0)]
    [InlineData(11.0, 0)]
    public void A_cheap_redraw_is_due_on_every_tick(double lastRenderMs, long lateMs) =>
        Assert.True(PlotLogger.IsRedrawDue(1000 + Interval + lateMs, 1000, lastRenderMs));

    /// <summary>
    /// A 20 ms redraw waits at least 60 ms, so it skips one tick and draws on the next: 15 fps,
    /// with the plot on at most about a third of the UI thread. A slow phone keeps its UI.
    /// </summary>
    [Fact]
    public void An_expensive_redraw_skips_ticks()
    {
        Assert.False(PlotLogger.IsRedrawDue(1000 + Interval, 1000, 20));
        Assert.True(PlotLogger.IsRedrawDue(1000 + 2 * Interval, 1000, 20));
    }

    /// <summary>A very expensive redraw still leaves the plot moving at 4 fps.</summary>
    [Fact]
    public void A_very_expensive_redraw_still_redraws_four_times_a_second() =>
        Assert.True(PlotLogger.IsRedrawDue(1000 + 250, 1000, 5000));
}
