using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1230: the phone's Live Graph did nothing on a drag, a pinch or a long press. These raise the
/// pointer events on a real <see cref="LivePlot"/> and check the window and the cursor that the plot
/// then draws. The plot cannot render here (no platform), so each test copies the series
/// (<see cref="LivePlot.CopySeries"/>) and puts the traces where a render would
/// (<see cref="LivePlot.SetTraceArea"/>), as Render does.
/// </summary>
/// <remarks>
/// The traces are 1000 px wide from x = 0, and the data is 0 to 10 s at 100 Hz, so 1 px is 10 ms
/// and x = 500 is 5 s.
/// </remarks>
public class LivePlotTouchTests
{
    private const double Width = 1000;
    private const double Y = 50;

    [Fact]
    public void A_drag_along_the_time_axis_freezes_the_plot_and_pans_it()
    {
        var (plot, _) = NewPlot();
        var finger = Touch();

        Press(plot, finger, 500);
        Move(plot, finger, 600);

        Assert.True(plot.IsFrozen);
        // The time under x = 500 (5 s) is now under x = 600: 1 s back, up to the 10 % margin.
        AssertWindow((-1, 9), plot.FrozenWindow);
        // The page's scroll viewer does not get the finger.
        Assert.True(finger.IsGestureRecognitionSkipped);
    }

    [Fact]
    public void A_drag_cannot_move_more_than_the_margin_past_the_data()
    {
        var (plot, _) = NewPlot();
        var finger = Touch();

        Press(plot, finger, 100);
        Move(plot, finger, 900);

        AssertWindow((-1, 9), plot.FrozenWindow);
    }

    /// <summary>In portrait the plot is in the page's scroll viewer: a vertical drag scrolls the page.</summary>
    [Fact]
    public void A_drag_along_the_value_axis_is_left_to_the_page()
    {
        var (plot, _) = NewPlot();
        var finger = Touch();

        Press(plot, finger, 500, Y);
        Move(plot, finger, 501, Y + 40);

        Assert.False(plot.IsFrozen);
        Assert.False(finger.IsGestureRecognitionSkipped);
        // And the rest of the drag does not pan either.
        Move(plot, finger, 800, Y + 40);
        Assert.False(plot.IsFrozen);
    }

    [Fact]
    public void A_small_move_does_not_freeze_the_plot()
    {
        var (plot, _) = NewPlot();
        var finger = Touch();

        Press(plot, finger, 500);
        Move(plot, finger, 505);
        Release(plot, finger, 505);

        Assert.False(plot.IsFrozen);
    }

    [Fact]
    public void A_long_press_freezes_the_plot_and_shows_the_nearest_recorded_sample()
    {
        var (plot, hold) = NewPlot();
        var finger = Touch();

        Press(plot, finger, 123.4);
        Assert.False(plot.HasCursor);
        hold.Elapse();

        Assert.True(plot.IsFrozen);
        Assert.True(finger.IsGestureRecognitionSkipped);
        // 1.234 s is between the samples at 1.23 and 1.24 s: the cursor is on a sample (#1193).
        Assert.Equal(1.23, plot.CursorTime, 9);
        AssertWindow((0, 10), plot.FrozenWindow);
    }

    [Fact]
    public void The_cursor_follows_the_finger_and_goes_when_it_lifts()
    {
        var (plot, hold) = NewPlot();
        var finger = Touch();
        Press(plot, finger, 100);
        hold.Elapse();

        Move(plot, finger, 500);
        Assert.Equal(5.0, plot.CursorTime, 9);
        // A move with the cursor does not pan.
        AssertWindow((0, 10), plot.FrozenWindow);

        Release(plot, finger, 500);
        Assert.False(plot.HasCursor);
        // The plot stays frozen until the user goes back to live.
        Assert.True(plot.IsFrozen);
    }

    [Fact]
    public void A_drag_before_the_hold_ends_cancels_the_long_press()
    {
        var (plot, hold) = NewPlot();
        var finger = Touch();

        Press(plot, finger, 500);
        Move(plot, finger, 600);

        Assert.True(hold.Cancelled);
        // A timer that fires late shows no cursor.
        hold.Elapse();
        Assert.False(plot.HasCursor);
    }

    [Fact]
    public void A_pinch_zooms_the_time_axis_around_the_fingers()
    {
        var (plot, _) = NewPlot();
        var first = Touch();
        var second = Touch();

        Press(plot, first, 400);
        Press(plot, second, 600);
        Assert.True(plot.IsFrozen);
        Move(plot, second, 800);

        // The fingers spread from 200 to 400 px: half the span. The time under the old midpoint
        // (500 px, 5 s) is under the new one (600 px): 5 - 0.6 x 5 = 2 s.
        AssertWindow((2, 7), plot.FrozenWindow);
        Assert.True(first.IsGestureRecognitionSkipped);
        Assert.True(second.IsGestureRecognitionSkipped);
    }

    [Fact]
    public void A_pinch_cannot_zoom_out_past_the_data()
    {
        var (plot, _) = NewPlot();
        var first = Touch();
        var second = Touch();
        Press(plot, first, 100);
        Press(plot, second, 900);

        Move(plot, second, 200);

        Assert.Equal(10, Span(plot.FrozenWindow), 9);
    }

    [Fact]
    public void A_pinch_cannot_zoom_in_past_ten_samples()
    {
        var (plot, _) = NewPlot();
        var first = Touch();
        var second = Touch();
        Press(plot, first, 500);
        Press(plot, second, 520);

        // 20 px to 2020 px apart: 100 times, 0.1 s, which is ten samples at 100 Hz.
        Move(plot, second, 2520);
        Assert.Equal(0.1, Span(plot.FrozenWindow), 9);
        Move(plot, second, 5000);
        Assert.Equal(0.1, Span(plot.FrozenWindow), 9);
    }

    [Fact]
    public void A_finger_left_from_a_pinch_pans_from_where_it_is()
    {
        var (plot, _) = NewPlot();
        var first = Touch();
        var second = Touch();
        Press(plot, first, 400);
        Press(plot, second, 600);
        Move(plot, second, 800);
        var window = plot.FrozenWindow;

        Release(plot, second, 800);
        Move(plot, first, 450);

        // 50 px of a 5 s window on 1000 px: 0.25 s, with no jump to where the finger went down.
        AssertWindow((window.Start - 0.25, window.End - 0.25), plot.FrozenWindow);
    }

    [Fact]
    public void A_double_tap_goes_back_to_live()
    {
        var (plot, _) = NewPlot();
        var finger = Touch();
        Press(plot, finger, 500);
        Move(plot, finger, 600);
        Release(plot, finger, 600);

        var tap = Touch();
        plot.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, PressArgs(plot, tap)));

        Assert.False(plot.IsFrozen);
    }

    /// <summary>Two flicks start in one place within the time of a double tap, so Avalonia raises DoubleTapped too.</summary>
    [Fact]
    public void Two_quick_flicks_are_no_double_tap()
    {
        var (plot, _) = NewPlot();
        var finger = Touch();
        Press(plot, finger, 500);
        Move(plot, finger, 600);
        Release(plot, finger, 600);

        var second = Touch();
        Press(plot, second, 500);
        plot.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, PressArgs(plot, second)));
        Assert.True(plot.IsFrozen);
        Release(plot, second, 500);

        // That one did not move, so with the next it is a double tap.
        var third = Touch();
        Press(plot, third, 500);
        plot.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, PressArgs(plot, third)));
        Assert.False(plot.IsFrozen);
    }

    [Fact]
    public void The_live_pill_goes_back_to_live_and_hides_the_cursor()
    {
        var (plot, hold) = NewPlot();
        var finger = Touch();
        Press(plot, finger, 500);
        hold.Elapse();

        plot.ResumeLive();

        Assert.False(plot.IsFrozen);
        Assert.False(plot.HasCursor);
        // The finger that is still down does nothing more.
        Move(plot, finger, 800);
        Assert.False(plot.IsFrozen);
    }

    [Fact]
    public void A_new_stream_or_a_hidden_plot_goes_back_to_live()
    {
        var (plot, _) = NewPlot();
        plot.SampleCount = 5000;
        Freeze(plot);

        plot.SampleCount = 6000;
        Assert.True(plot.IsFrozen);
        // A new stream counts from zero.
        plot.SampleCount = 10;
        Assert.False(plot.IsFrozen);

        Freeze(plot);
        // A stopped stream hides the plot.
        plot.IsVisible = false;
        Assert.False(plot.IsFrozen);
    }

    /// <summary>Issue #1174's lesson: a touch the system cancels must not stay as a finger.</summary>
    [Fact]
    public void A_cancelled_touch_leaves_no_finger_and_the_next_drag_pans()
    {
        var (plot, _) = NewPlot();
        var cancelled = Touch();
        Press(plot, cancelled, 400);

        // Avalonia's TouchDevice on TouchCancel: it disposes the pointer and sends no release.
        cancelled.Dispose();

        var next = Touch();
        Press(plot, next, 500);
        Move(plot, next, 600);
        // A one-finger pan, not a pinch with a stale finger at 400 px.
        AssertWindow((-1, 9), plot.FrozenWindow);
    }

    [Fact]
    public void Before_the_first_render_a_touch_does_nothing()
    {
        var plot = new LivePlot { Series = [Series()] };
        var finger = Touch();

        Press(plot, finger, 500);
        Move(plot, finger, 600);

        Assert.False(plot.IsFrozen);
        Assert.Null(finger.Captured);
    }

    /// <summary>
    /// The pointer overrides call the gesture methods: a press takes the pointer, a second finger
    /// starts a pinch (frozen, and the event is handled), a move of it is handled, and a release
    /// lets the pointer go. Positions are all (0, 0) here, so only the wiring is checked.
    /// </summary>
    [Fact]
    public void The_pointer_events_reach_the_gestures()
    {
        var (plot, _) = NewPlot();
        var first = Touch();
        var second = Touch();

        plot.RaiseEvent(PressArgs(plot, first));
        Assert.Same(plot, first.Captured);
        Assert.False(plot.IsFrozen);

        var pinch = PressArgs(plot, second);
        plot.RaiseEvent(pinch);
        Assert.True(pinch.Handled);
        Assert.True(plot.IsFrozen);

        var move = new PointerEventArgs(InputElement.PointerMovedEvent, plot, second, plot, default, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None);
        plot.RaiseEvent(move);
        Assert.True(move.Handled);

        foreach (var finger in new[] { first, second })
        {
            plot.RaiseEvent(new PointerReleasedEventArgs(plot, finger, plot, default, 0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));
            Assert.Null(finger.Captured);
        }
    }

    [Fact]
    public void A_right_click_does_not_take_the_mouse()
    {
        var (plot, _) = NewPlot();
        var mouse = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);

        plot.RaiseEvent(new PointerPressedEventArgs(plot, mouse, plot, default, 0,
            new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
            KeyModifiers.None));

        Assert.Null(mouse.Captured);
    }

    [Theory]
    [InlineData(1.234, 1)]   // between 1 and 2: the nearer one
    [InlineData(1.6, 2)]
    [InlineData(-5, 0)]
    [InlineData(50, 3)]
    public void The_nearest_sample_is_found_by_time(double t, int expected)
    {
        Assert.Equal(expected, LivePlot.NearestIndex([0, 1, 2, 3, 99], 4, t));
    }

    [Fact]
    public void A_frozen_window_draws_its_samples_and_one_at_each_side()
    {
        double[] times = [0, 1, 2, 3, 4, 5, 6];

        Assert.Equal((2, 6), LivePlot.VisibleRange(times, times.Length, 2.5, 4.5));
        Assert.Equal((0, 7), LivePlot.VisibleRange(times, times.Length, -1, 10));
        // Exactly on a sample: that sample, and one more before the start.
        Assert.Equal((1, 5), LivePlot.VisibleRange(times, times.Length, 2, 4));
    }

    [Theory]
    [InlineData(12.3449, 0.001, "12.345 s")]
    [InlineData(12.3449, 0.1, "12.3 s")]
    [InlineData(12.3449, 1.0 / 3, "12.3 s")]
    [InlineData(12.3449, 0, "12.345 s")]
    [InlineData(75.5, 2, "76 s")]
    public void The_cursor_time_has_the_decimals_of_the_sample_period(double seconds, double period, string expected)
    {
        Assert.Equal(expected, LivePlot.FormatCursorTime(seconds, period, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_moved_window_with_no_room_or_a_bad_scale_does_not_change()
    {
        Assert.Equal((2.0, 4.0), LivePlot.MovedWindow(2, 4, 0, 0, 10, 20, 1, 0, 10, 0.1));
        Assert.Equal((2.0, 4.0), LivePlot.MovedWindow(2, 4, 0, 100, 10, 20, double.NaN, 0, 10, 0.1));
        Assert.Equal((2.0, 4.0), LivePlot.MovedWindow(2, 4, 0, 100, 10, 20, 0, 0, 10, 0.1));
    }

    /// <summary>
    /// Review of PR #1250: the trace moves on during the 400 ms of a long press. The cursor must be
    /// on the sample that was under the finger when it went down, not on a later one. At the left
    /// edge the pressed sample leaves the buffer during the wait, so holding only the window was not
    /// enough: the render takes no new copies while the touch is pending.
    /// </summary>
    /// <param name="capacity">The buffer, full when the finger goes down.</param>
    /// <param name="rateHz">The sample rate.</param>
    /// <param name="width">The width of the trace, in px.</param>
    /// <param name="x">Where the finger goes down, in px from the left of the trace.</param>
    /// <param name="appended">The samples that come during the wait.</param>
    /// <param name="pressed">The time of the sample under the finger, in seconds.</param>
    [Theory]
    // The centre of a 10 s buffer at 100 Hz, 1 px a sample.
    [InlineData(1000, 100, 999, 500, 40, 5.0)]
    // Codex on 8c222ba1: 2 channels at 100 Hz, 3,000 samples on 845 px, 5.64 px in. It read 0.40 s.
    [InlineData(3000, 100, 845, 5.64, 40, 0.20)]
    // Codex on 8c222ba1: 15,000 samples at 1 kHz, pressed at 0.150 s, 400 samples in the wait.
    [InlineData(15000, 1000, 1000, 10.0007, 400, 0.15)]
    public void A_long_press_shows_the_sample_under_the_finger_when_it_went_down(
        int capacity, int rateHz, double width, double x, int appended, double pressed)
    {
        var hold = new FakeHold();
        var period = 1.0 / rateHz;
        var channels = new[] { new ChannelSeries("AI0", 0xFF00FF00, capacity), new ChannelSeries("AI1", 0xFFFF0000, capacity) };
        void Fill(int from, int to)
        {
            for (var i = from; i < to; i++)
            {
                foreach (var channel in channels) { channel.Append(Math.Sin(i / 50.0), i * period); }
            }
        }
        Fill(0, capacity);
        var plot = new LivePlot { Series = channels, PointPeriod = period, ScheduleHold = hold.Schedule };
        plot.RefreshCopies(plot.Series!);
        plot.SetTraceArea(0, width);
        var finger = Touch();

        Press(plot, finger, x);
        // Samples come during the wait, and the renders go on.
        Fill(capacity, capacity + appended);
        plot.RefreshCopies(plot.Series!);
        hold.Elapse();

        Assert.Equal(pressed, plot.CursorTime, 9);
        AssertWindow((0, (capacity - 1) * period), plot.FrozenWindow);
        Assert.Equal((int)Math.Round(pressed * rateHz), plot.CursorIndex(0));
        Assert.Equal((int)Math.Round(pressed * rateHz), plot.CursorIndex(1));
    }

    /// <summary>A tap or a page scroll ends the wait: the next render follows the stream again.</summary>
    [Fact]
    public void After_a_tap_or_a_page_scroll_the_render_copies_the_stream_again()
    {
        var (plot, _) = NewPlot();
        var series = plot.Series![0];
        var finger = Touch();

        Press(plot, finger, 500);
        series.Append(0, 10.01);
        Assert.Equal(10.0, plot.RefreshCopies(plot.Series!).Ranges.TMax, 9);
        Release(plot, finger, 500);
        Assert.Equal(10.01, plot.RefreshCopies(plot.Series!).Ranges.TMax, 9);

        var scroll = Touch();
        Press(plot, scroll, 500);
        Move(plot, scroll, 502, Y + 40);
        series.Append(0, 10.02);
        Assert.Equal(10.02, plot.RefreshCopies(plot.Series!).Ranges.TMax, 9);
    }

    /// <summary>A new stream during the wait ends it: the held copies are of the old stream.</summary>
    [Fact]
    public void A_new_stream_during_a_long_press_ends_the_wait()
    {
        var (plot, hold) = NewPlot();
        plot.SampleCount = 1000;
        var finger = Touch();

        Press(plot, finger, 500);
        plot.SampleCount = 0;
        hold.Elapse();

        Assert.False(plot.IsFrozen);
        Assert.False(plot.HasCursor);
        Assert.Equal(10.0, plot.RefreshCopies(plot.Series!).Ranges.TMax, 9);
    }

    /// <summary>
    /// Review of PR #1250: a frame that arrived out of order (#1029) puts an older time after a newer
    /// one. A search that takes the times as sorted gave 20 ms for a touch on the sample at 30 ms.
    /// </summary>
    [Fact]
    public void The_cursor_finds_a_sample_in_times_out_of_order()
    {
        var hold = new FakeHold();
        var series = new ChannelSeries("AI0", 0xFF00FF00, 100);
        foreach (var time in new[] { 0, 0.03, 0.01, 0.02, 0.04 }) { series.Append(time * 10, time); }
        var plot = new LivePlot { Series = [series], PointPeriod = 0.01, ScheduleHold = hold.Schedule };
        plot.CopySeries(plot.Series!);
        plot.SetTraceArea(0, 1000);
        var finger = Touch();

        // 0 to 0.04 s on 1000 px: 750 px is 30 ms.
        Press(plot, finger, 750);
        hold.Elapse();

        Assert.Equal(0.03, plot.CursorTime, 9);
        Assert.Equal(1, plot.CursorIndex(0));
    }

    [Fact]
    public void Times_out_of_order_are_searched_one_by_one_and_drawn_whole()
    {
        double[] times = [0, 0.03, 0.01, 0.02, 0.04];

        Assert.False(LivePlot.InOrder(times, times.Length));
        Assert.True(LivePlot.InOrder([0, 0.01, 0.01, 0.02], 4));
        Assert.Equal(1, LivePlot.NearestIndex(times, times.Length, 0.03, inOrder: false));
        Assert.Equal(2, LivePlot.NearestIndex(times, times.Length, 0.011, inOrder: false));
        // A run that goes back into the window can be anywhere, so every sample is drawn.
        Assert.Equal((0, 5), LivePlot.VisibleRange(times, times.Length, 0.025, 0.035, inOrder: false));
    }

    /// <summary>
    /// Review of PR #1250: a frozen window can end inside a block of 16 samples. The block's summary
    /// took in a peak after the end, and the line to it crossed the edge of the window.
    /// </summary>
    [Fact]
    public void A_window_that_ends_inside_a_block_keeps_no_sample_after_it()
    {
        var series = new ChannelSeries("AI0", 0xFF00FF00, 100);
        for (var i = 0; i < 64; i++) { series.Append(i == 40 ? 5.0 : 0.1 * (i % 3), i * 0.001); }
        var values = new double[series.Capacity];
        var times = new double[series.Capacity];
        var blocks = new ChannelSeries.Block[series.BlockCapacity];
        series.CopyTo(values, times, blocks, out var firstBlockStart);
        const int end = 35;   // inside the block of samples 32 to 47
        var kept = new int[64];
        var starts = new bool[64];
        var expected = new int[64];

        // 1 px a second: every sample is in one 2 px column.
        var n = LivePlot.DecimateRuns(values, times, times, end, double.PositiveInfinity, 0, 0, 1, kept, starts,
            blocks, firstBlockStart);
        var m = LivePlot.DecimateRuns(values, times, times, end, double.PositiveInfinity, 0, 0, 1, expected,
            new bool[64]);

        Assert.All(kept.Take(n), i => Assert.True(i < end, $"sample {i} is after the end {end}"));
        Assert.Equal(expected.Take(m), kept.Take(n));
    }

    /// <summary>
    /// Review of PR #1250: the cursor read each sample with the unit of the newest one. After the
    /// scaling was turned off, a scaled value at the cursor read as volts.
    /// </summary>
    [Fact]
    public void The_cursor_reads_each_sample_with_its_own_unit()
    {
        var hold = new FakeHold();
        var series = new ChannelSeries("AI0", 0xFF00FF00, 2000);
        // Scaled to 5 s, then the scaling is off.
        for (var i = 0; i <= 1000; i++) { series.Append(1.5, i * 0.01, isScaled: i < 500); }
        var plot = new LivePlot { Series = [series], PointPeriod = 0.01, ScheduleHold = hold.Schedule };
        plot.CopySeries(plot.Series!);
        plot.SetTraceArea(0, Width);
        Assert.EndsWith(" V", plot.LegendReading(0));

        var finger = Touch();
        Press(plot, finger, 200);
        hold.Elapse();
        Assert.Equal(2.0, plot.CursorTime, 9);
        Assert.DoesNotContain("V", plot.LegendReading(0));

        Move(plot, finger, 800);
        Assert.EndsWith(" V", plot.LegendReading(0));
    }

    /// <summary>
    /// Review of PR #1250 on 8c222ba1: one flag for a block of 16 samples took the unit of a scaled
    /// sample for the whole block. Scaling is turned off between two samples of one block here, and
    /// each sample keeps its own unit.
    /// </summary>
    /// <param name="scaledUntil">The first sample that is not scaled.</param>
    /// <param name="held">The sample under the finger.</param>
    /// <param name="volts">Whether that sample reads in volts.</param>
    [Theory]
    // Codex: scaled 0 to 4, raw from 5; a hold on 10 read "10.000", not "10.000 V".
    [InlineData(5, 10, true)]
    [InlineData(5, 3, false)]
    [InlineData(5, 4, false)]
    [InlineData(5, 5, true)]
    // Codex: scaling off at 1397, a hold on 1402 (the same block, 1392 to 1407) lost its V.
    [InlineData(1397, 1402, true)]
    [InlineData(1397, 1396, false)]
    public void Each_sample_in_a_block_keeps_its_own_unit(int scaledUntil, int held, bool volts)
    {
        var hold = new FakeHold();
        var series = new ChannelSeries("AI0", 0xFF00FF00, 3000);
        for (var i = 0; i < 2000; i++) { series.Append(i, i * 0.01, isScaled: i < scaledUntil); }
        var plot = new LivePlot { Series = [series], PointPeriod = 0.01, ScheduleHold = hold.Schedule };
        plot.RefreshCopies(plot.Series!);
        // 1 px a sample.
        plot.SetTraceArea(0, 1999);
        var finger = Touch();

        Press(plot, finger, held);
        hold.Elapse();

        Assert.Equal(held, plot.CursorIndex(0));
        var reading = plot.LegendReading(0);
        if (volts) { Assert.EndsWith(" V", reading); }
        else { Assert.DoesNotContain("V", reading); }
    }

    /// <summary>
    /// Review of PR #1591: after a change of the expression, the cursor read a small value of the
    /// earlier expression as 0.000. Three expressions scale the samples of one block here.
    /// </summary>
    [Theory]
    [InlineData(0, "0.000200")]
    [InlineData(4, "0.000200")]
    [InlineData(5, "0.000")]
    [InlineData(9, "0.000")]
    [InlineData(10, "0.0002")]
    [InlineData(1999, "0.0002")]
    public void Each_sample_in_a_block_keeps_the_decimals_of_its_expression(int held, string reading)
    {
        var hold = new FakeHold();
        var series = new ChannelSeries("AI0", 0xFF00FF00, 3000);
        for (var i = 0; i < 2000; i++)
        {
            series.ScaledDecimals = i < 5 ? 6 : i < 10 ? 3 : 4;
            series.Append(0.0002, i * 0.01, isScaled: true);
        }
        var plot = new LivePlot { Series = [series], PointPeriod = 0.01, ScheduleHold = hold.Schedule };
        plot.RefreshCopies(plot.Series!);
        plot.SetTraceArea(0, 1999);

        Press(plot, Touch(), held);
        hold.Elapse();

        Assert.Equal(held, plot.CursorIndex(0));
        Assert.Equal(" " + reading, plot.LegendReading(0).Replace(',', '.'));
    }

    /// <summary>The unit bits follow the samples when the oldest leave a full buffer.</summary>
    [Fact]
    public void The_unit_of_each_sample_holds_in_a_rolling_buffer()
    {
        var series = new ChannelSeries("AI0", 0xFF00FF00, 100);
        // 1,000 samples through a 100-sample buffer: the oldest kept is 900, and 900 is mid-block.
        for (var i = 0; i < 1003; i++) { series.Append(i, i * 0.01, isScaled: i % 3 == 0); }
        var values = new double[series.Capacity];
        var times = new double[series.Capacity];
        var blocks = new ChannelSeries.Block[series.BlockCapacity];
        var count = series.CopyTo(values, times, blocks, out var firstBlockStart);

        for (var at = 0; at < count; at++)
        {
            var offset = at - firstBlockStart;
            var bit = (blocks[offset / ChannelSeries.BlockSize].ScaledMask >> (offset % ChannelSeries.BlockSize)) & 1;
            Assert.Equal((int)values[at] % 3 == 0 ? 1 : 0, bit);
        }
    }

    /// <summary>
    /// Review of PR #1250: a channel with no sample at the cursor's time (a scale expression can drop
    /// its samples while the others go on) read an older value. It reads "—" now, with no dot.
    /// </summary>
    [Fact]
    public void A_channel_with_no_sample_at_the_cursor_reads_a_dash()
    {
        var hold = new FakeHold();
        var full = new ChannelSeries("AI0", 0xFF00FF00, 2000);
        var gap = new ChannelSeries("AI1", 0xFFFF0000, 2000);
        for (var i = 0; i <= 1000; i++)
        {
            full.Append(1.0, i * 0.01);
            if (i < 400 || i >= 600) { gap.Append(2.0, i * 0.01); }
        }
        var plot = new LivePlot { Series = [full, gap], PointPeriod = 0.01, ScheduleHold = hold.Schedule };
        plot.CopySeries(plot.Series!);
        plot.SetTraceArea(0, Width);
        var finger = Touch();

        Press(plot, finger, 500);
        hold.Elapse();

        Assert.Equal(5.0, plot.CursorTime, 9);
        Assert.Equal(500, plot.CursorIndex(0));
        Assert.Equal(-1, plot.CursorIndex(1));
        Assert.Equal(" —", plot.LegendReading(1));
        // Outside the gap the channel reads its value.
        Move(plot, finger, 700);
        Assert.True(plot.CursorIndex(1) >= 0);
    }

    /// <summary>
    /// Issue #1313: a digital input has a trace too. The long press works with no analog input, reads
    /// the level at the cursor, and the levels are no part of the value axis of the analog inputs.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_cursor_reads_the_level_of_a_digital_input(bool withAnalog)
    {
        var hold = new FakeHold();
        var digital = new ChannelSeries("DIO5", 0xFF00FF00, 2000, isDigital: true);
        var analog = new ChannelSeries("AI0", 0xFFFF0000, 2000);
        for (var i = 0; i <= 1000; i++)
        {
            digital.Append(i is >= 400 and < 600 ? 1 : 0, i * 0.01);
            analog.Append(2.5, i * 0.01);
        }
        var plot = new LivePlot
        {
            Series = withAnalog ? [analog, digital] : [digital], PointPeriod = 0.01, ScheduleHold = hold.Schedule,
        };
        var at = withAnalog ? 1 : 0;
        var (ranges, _) = plot.CopySeries(plot.Series!);
        plot.SetTraceArea(0, Width);
        Assert.Equal(withAnalog, ranges.ShowVolts);
        Assert.Equal(withAnalog, ranges.Min <= ranges.Max);
        if (withAnalog) { Assert.Equal((2.5, 2.5), (ranges.Min, ranges.Max)); }
        Assert.Equal((0, 10), (ranges.TMin, ranges.TMax));
        Assert.Equal(" LOW", plot.LegendReading(at));

        var finger = Touch();
        Press(plot, finger, 399);
        hold.Elapse();
        Assert.Equal(" LOW", plot.LegendReading(at));

        Move(plot, finger, 400);
        Assert.Equal(" HIGH", plot.LegendReading(at));
    }

    /// <summary>
    /// A frozen plot changes only its sample count, which it shapes four times a second, so the
    /// render timer redraws it that often. A gesture redraws it at once.
    /// </summary>
    [Fact]
    public void The_render_timer_redraws_a_frozen_plot_four_times_a_second()
    {
        Assert.True(MobileShellView.IsRedrawDue(1000 + 40, 1000, 1));
        Assert.False(MobileShellView.IsRedrawDue(1000 + 249, 1000, 1, frozen: true));
        Assert.True(MobileShellView.IsRedrawDue(1000 + 250, 1000, 1, frozen: true));
    }

    /// <summary>
    /// The LIVE pill shows while the plot is frozen and takes it back to live. It is in the REC row,
    /// which the sample count in the plot's strip ends before.
    /// </summary>
    [Fact]
    public void The_live_pill_is_in_the_rec_row_and_shows_while_the_plot_is_frozen()
    {
        XNamespace avalonia = "https://github.com/avaloniaui";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Views/MobileShellView.axaml")).Root!;
        var pill = Assert.Single(root.Descendants(avalonia + "Button"),
            b => ((string?)b.Attribute("Classes"))?.Split(' ').Contains("livePill") == true);

        Assert.Contains(pill.Ancestors(), e => (string?)e.Attribute(x + "Name") == "RecRow");
        Assert.Equal("{Binding #Plot.IsFrozen}", (string?)pill.Attribute("IsVisible"));
        Assert.Equal("OnResumeLiveTapped", (string?)pill.Attribute("Click"));
        Assert.NotNull(typeof(MobileShellView).GetMethod("OnResumeLiveTapped",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic));
    }

    private static double Span((double Start, double End) window) => window.End - window.Start;

    private static void AssertWindow((double Start, double End) expected, (double Start, double End) actual)
    {
        Assert.Equal(expected.Start, actual.Start, 9);
        Assert.Equal(expected.End, actual.End, 9);
    }

    private static ChannelSeries Series()
    {
        var series = new ChannelSeries("AI0", 0xFF00FF00, 2000);
        for (var i = 0; i <= 1000; i++) { series.Append(Math.Sin(i / 50.0), i * 0.01); }
        return series;
    }

    /// <summary>A plot with one channel of 0 to 10 s at 100 Hz, copied and placed as a render would.</summary>
    private static (LivePlot Plot, FakeHold Hold) NewPlot()
    {
        var hold = new FakeHold();
        var plot = new LivePlot { Series = [Series()], PointPeriod = 0.01, ScheduleHold = hold.Schedule };
        plot.CopySeries(plot.Series!);
        plot.SetTraceArea(0, Width);
        return (plot, hold);
    }

    private static void Freeze(LivePlot plot)
    {
        var finger = Touch();
        Press(plot, finger, 500);
        Move(plot, finger, 600);
        Release(plot, finger, 600);
        Assert.True(plot.IsFrozen);
    }

    private static Pointer Touch() => new(Pointer.GetNextFreeId(), PointerType.Touch, true);

    private static readonly PointerPointProperties Pressed =
        new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);

    private static PointerPressedEventArgs PressArgs(LivePlot plot, IPointer pointer) =>
        new(plot, pointer, plot, default, 0, Pressed, KeyModifiers.None);

    // A control in no window reads every pointer position as (0, 0), so the gestures are driven
    // through the methods the pointer overrides call, with the positions. The wiring tests below
    // raise the events themselves.
    private static void Press(LivePlot plot, IPointer pointer, double x, double y = Y) =>
        plot.FingerDown(pointer, new Point(x, y));

    private static void Move(LivePlot plot, IPointer pointer, double x, double y = Y) =>
        plot.FingerMoved(pointer, new Point(x, y));

    private static void Release(LivePlot plot, IPointer pointer, double x, double y = Y) =>
        plot.FingerUp(pointer);

    /// <summary>The long-press wait, which the test ends by hand.</summary>
    private sealed class FakeHold
    {
        private Action? _action;
        public bool Cancelled { get; private set; }

        public IDisposable Schedule(Action action, TimeSpan delay)
        {
            Assert.Equal(LivePlot.HoldDuration, delay);
            _action = action;
            Cancelled = false;
            return new Cancel(this);
        }

        public void Elapse() => _action?.Invoke();

        private sealed class Cancel(FakeHold owner) : IDisposable
        {
            public void Dispose() => owner.Cancelled = true;
        }
    }
}
