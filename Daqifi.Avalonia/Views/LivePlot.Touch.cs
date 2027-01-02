using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Touch on the live plot (#1230). The phone's Logged Data viewer (<see cref="TouchPlotController"/>)
/// and the desktop Live Graph can be panned and zoomed; this plot only drew. Now:
/// <list type="bullet">
/// <item>A one-finger drag along the time axis or a pinch freezes the plot (<see cref="IsFrozen"/>)
/// and pans or zooms the time axis, as a pan or zoom pauses the desktop Live Graph.</item>
/// <item>A long press freezes the plot and shows a cursor on the recorded sample nearest to the
/// finger: its time under the time axis, and each channel's value at that time in the legend. The
/// cursor follows the finger until it lifts. Never a point between two samples (#1193).</item>
/// <item>A double tap, or the Live pill of the view (<see cref="ResumeLive"/>), goes back to the
/// moving trace. A new stream or a new channel set also does.</item>
/// </list>
/// A frozen plot draws the copies of the last live render, so it shows what was on the screen when
/// the finger went down. The series go on filling, and the stream and a recording do not stop.
/// </summary>
/// <remarks>
/// The plot is in the page's scroll viewer in portrait. A drag that starts more along the value axis
/// is left to the scroll viewer, so the page still scrolls from the plot. A drag along the time axis,
/// a long press and a pinch take the finger from it (<see cref="Claim"/>): its scroll gesture starts
/// after 5 px, and a drag that is not quite level would scroll the page.
/// </remarks>
public sealed partial class LivePlot
{
    /// <summary>How long a finger stays down without a move for the cursor: Android's long press.</summary>
    internal static readonly TimeSpan HoldDuration = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// How far (px) a finger moves along the time axis before the plot takes it from the scroll
    /// viewer. Less than the scroll viewer's start distance (5 px), and less than the pan slop
    /// (<see cref="TouchPlotController.TouchSlop"/>), so a held finger that moves a little still
    /// gets the cursor.
    /// </summary>
    internal const double ClaimDistance = 3;

    /// <summary>The least distance (px) between two fingers that a pinch measures a scale from.</summary>
    internal const double MinimumPinchDistance = 20;

    /// <summary>The fewest sample periods that a zoom leaves in view.</summary>
    internal const int MinimumVisiblePeriods = 10;

    /// <summary>Defines the <see cref="IsFrozen"/> property.</summary>
    public static readonly DirectProperty<LivePlot, bool> IsFrozenProperty =
        AvaloniaProperty.RegisterDirect<LivePlot, bool>(nameof(IsFrozen), o => o.IsFrozen);

    private bool _isFrozen;

    /// <summary>
    /// True while the plot holds a window for a closer look and does not follow the stream. The view
    /// shows its Live pill while it is true.
    /// </summary>
    public bool IsFrozen
    {
        get => _isFrozen;
        private set => SetAndRaise(IsFrozenProperty, ref _isFrozen, value);
    }

    // The value and time ranges and the unit of the last live render: what a frozen render draws.
    private (double Min, double Max, double TMin, double TMax, bool ShowVolts) _held;
    // The time window a frozen plot shows.
    private double _viewStart, _viewEnd;
    // Where the last render drew the traces. A width of zero means no traces, and no gesture.
    private double _traceLeft, _traceWidth;
    // The time of the cursor's sample; NaN when there is no cursor.
    private double _cursorTime = double.NaN;
    // The cursor came, moved or went since the last render: the legend values must change.
    private bool _cursorChanged;
    // Whether each held series' times go up in order: a frame that arrived out of order can carry
    // an older time (#1029), and a binary search then misses samples. Found once per freeze.
    private bool[] _timesInOrder = [];

    private enum Gesture { None, Pending, Pan, Pinch, Cursor, Ignored }

    private Gesture _gesture;
    private readonly List<(IPointer Pointer, Point Position)> _fingers = new(2);
    private Point _pressedAt;

    /// <summary>Whether the finger that is down has moved, and whether the one before it did.</summary>
    private bool _hasMoved, _lastTouchMoved;

    private bool _claimed;
    private IDisposable? _hold;

    /// <summary>Starts the long-press wait. A seam for the tests, which have no running dispatcher.</summary>
    internal Func<Action, TimeSpan, IDisposable> ScheduleHold { get; set; } =
        static (action, delay) => DispatcherTimer.RunOnce(action, delay);

    /// <summary>True while the long-press cursor shows.</summary>
    internal bool HasCursor => !double.IsNaN(_cursorTime);

    /// <summary>The time of the cursor's sample, in seconds; NaN when there is no cursor.</summary>
    internal double CursorTime => _cursorTime;

    /// <summary>The time window of a frozen plot, in seconds.</summary>
    internal (double Start, double End) FrozenWindow => (_viewStart, _viewEnd);

    public LivePlot()
    {
        AddHandler(DoubleTappedEvent, OnDoubleTapped);
    }

    /// <summary>Goes back to the moving trace: the Live pill, a double tap, a new stream.</summary>
    public void ResumeLive()
    {
        if (!IsFrozen) { return; }
        Unfreeze();
        InvalidateVisual();
    }

    /// <summary>
    /// Where the render drew the traces, in the plot's coordinates: what a finger's x is read
    /// against. Render calls it; so do the tests, which cannot render.
    /// </summary>
    internal void SetTraceArea(double left, double width) => (_traceLeft, _traceWidth) = (left, width);

    private void Unfreeze()
    {
        if (!IsFrozen) { return; }
        IsFrozen = false;
        _cursorTime = double.NaN;
        _cursorChanged = true;
        // A finger that is still down does nothing more.
        if (_fingers.Count > 0) { _gesture = Gesture.Ignored; }
        CancelHold();
    }

    /// <summary>
    /// Holds the copies of the last render: what was on the screen when the first finger went down.
    /// The render takes no new copies while a touch is pending (<see cref="RefreshCopies"/>).
    /// </summary>
    private bool Freeze()
    {
        if (IsFrozen) { return true; }
        if (_traceWidth <= 0 || !(_held.TMax > _held.TMin)) { return false; }
        (_viewStart, _viewEnd) = (_held.TMin, _held.TMax);
        var count = Math.Min(Series?.Count ?? 0, _sampleCounts.Length);
        if (_timesInOrder.Length < count) { _timesInOrder = new bool[count]; }
        for (var si = 0; si < count; si++) { _timesInOrder[si] = InOrder(_times[si], _sampleCounts[si]); }
        IsFrozen = true;
        return true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled) { return; }
        if (e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { return; }
        if (FingerDown(e.Pointer, e.GetPosition(this))) { e.Handled = true; }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (FingerMoved(e.Pointer, e.GetPosition(this))) { e.Handled = true; }
    }

    /// <summary>
    /// A finger (or the mouse button) goes down at <paramref name="position"/>. Returns true when the
    /// plot handles it: a second finger, which starts a pinch. The pointer overrides call this; so do
    /// the tests, where a control in no window reads every position as (0, 0).
    /// </summary>
    internal bool FingerDown(IPointer pointer, Point position)
    {
        if (_fingers.Count >= 2 || _traceWidth <= 0) { return false; }
        pointer.Capture(this);
        _fingers.Add((pointer, position));
        if (_fingers.Count == 1)
        {
            _gesture = Gesture.Pending;
            _lastTouchMoved = _hasMoved;
            _hasMoved = false;
            _pressedAt = position;
            _claimed = false;
            CancelHold();
            _hold = ScheduleHold(OnHoldElapsed, HoldDuration);
            return false;
        }

        _hasMoved = true;
        // A second finger: a pinch, unless the first one already went to the page.
        CancelHold();
        if (_gesture == Gesture.Ignored || !Freeze())
        {
            _gesture = Gesture.Ignored;
            return false;
        }
        HideCursor();
        foreach (var finger in _fingers) { Claim(finger.Pointer); }
        _gesture = Gesture.Pinch;
        return true;
    }

    /// <summary>A finger moves to <paramref name="position"/>. Returns true when the plot handles it.</summary>
    internal bool FingerMoved(IPointer pointer, Point position)
    {
        var index = IndexOf(pointer);
        if (index < 0) { return false; }

        var previous = _fingers[index].Position;
        _fingers[index] = (pointer, position);
        switch (_gesture)
        {
            case Gesture.Pending:
                var moved = position - _pressedAt;
                if (!_claimed && Math.Abs(moved.X) > Math.Abs(moved.Y) && Math.Abs(moved.X) >= ClaimDistance)
                {
                    Claim(pointer);
                }
                if (Math.Sqrt(moved.X * moved.X + moved.Y * moved.Y) < TouchPlotController.TouchSlop) { return false; }
                _hasMoved = true;
                CancelHold();
                // Along the value axis: the page's scroll, not a pan.
                if (!_claimed || !Freeze())
                {
                    _gesture = Gesture.Ignored;
                    return false;
                }
                _gesture = Gesture.Pan;
                // From where the finger went down, so the plot does not stay the slop behind it.
                MoveView(_pressedAt.X, position.X, 1);
                return true;
            case Gesture.Pan:
                MoveView(previous.X, position.X, 1);
                return true;
            case Gesture.Pinch when _fingers.Count == 2:
                var other = _fingers[1 - index].Position;
                var before = Distance(previous, other);
                var after = Distance(position, other);
                if (before >= MinimumPinchDistance && after >= MinimumPinchDistance)
                {
                    // The time under the midpoint of the fingers stays under it.
                    MoveView((previous.X + other.X) / 2, (position.X + other.X) / 2, after / before);
                }
                return true;
            case Gesture.Cursor:
                ShowCursorAt(position.X);
                return true;
            default:
                return false;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        FingerUp(e.Pointer);
    }

    /// <summary>A finger lifts.</summary>
    internal void FingerUp(IPointer pointer)
    {
        if (!RemoveFinger(pointer)) { return; }
        // After the finger is out of the list: the release raises PointerCaptureLost, which must not
        // remove it a second time (as in the vendored PlotBase, #1174).
        pointer.Capture(null);
    }

    /// <summary>
    /// A touch that ends with no release: the system cancelled it (an edge swipe, a call), or the
    /// scroll viewer took it for a scroll of the page.
    /// </summary>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        RemoveFinger(e.Pointer);
    }

    private bool RemoveFinger(IPointer pointer)
    {
        var index = IndexOf(pointer);
        if (index < 0) { return false; }
        _fingers.RemoveAt(index);
        if (_fingers.Count == 1)
        {
            // One finger of a pinch is left: it pans from where it is now.
            if (_gesture == Gesture.Pinch) { _gesture = Gesture.Pan; }
            return true;
        }

        CancelHold();
        if (_gesture == Gesture.Cursor) { HideCursor(); }
        _gesture = Gesture.None;
        return true;
    }

    private void OnHoldElapsed()
    {
        _hold = null;
        if (_gesture != Gesture.Pending || _fingers.Count != 1) { return; }
        if (!Freeze())
        {
            _gesture = Gesture.Ignored;
            return;
        }
        Claim(_fingers[0].Pointer);
        _gesture = Gesture.Cursor;
        ShowCursorAt(_fingers[0].Position.X);
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Two quick flicks start in one place within the time of a double tap, and Avalonia raises this for them too.
        if (!IsFrozen || _lastTouchMoved) { return; }
        ResumeLive();
        e.Handled = true;
    }

    /// <summary>
    /// Takes the finger from the gesture recognizers of the elements above the plot: the page's
    /// scroll viewer then does not scroll while the finger pans, zooms or moves the cursor.
    /// </summary>
    private void Claim(IPointer pointer)
    {
        _claimed = true;
        // Not the mouse: its pointer lives on after the button is up, and the scroll viewer does
        // not scroll by mouse drag anyway.
        if (pointer is Pointer { Type: not PointerType.Mouse } concrete) { concrete.IsGestureRecognitionSkipped = true; }
    }

    /// <summary>
    /// The copies the render draws. While the plot is frozen, or while a finger is down and could
    /// still start a long press or a pan, the render keeps the copies it has (review of PR #1250).
    /// The trace moves on during the 400 ms of a long press, and samples at the left edge leave the
    /// buffer: the cursor came up on a later sample than the one under the finger. A tap or a page
    /// scroll ends the wait, and the next render copies the series again.
    /// </summary>
    internal ((double Min, double Max, double TMin, double TMax, bool ShowVolts) Ranges, bool UnitsChanged)
        RefreshCopies(IReadOnlyList<ChannelSeries> series) =>
        IsFrozen || _gesture == Gesture.Pending ? (_held, false) : CopySeries(series);

    /// <summary>A new stream or channel set ends a touch that is waiting for a long press.</summary>
    private void EndPendingTouch()
    {
        if (_gesture != Gesture.Pending) { return; }
        _gesture = Gesture.Ignored;
        CancelHold();
    }

    private void CancelHold()
    {
        _hold?.Dispose();
        _hold = null;
    }

    private int IndexOf(IPointer pointer)
    {
        for (var i = 0; i < _fingers.Count; i++)
        {
            if (ReferenceEquals(_fingers[i].Pointer, pointer)) { return i; }
        }
        return -1;
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private void MoveView(double fromX, double toX, double scale)
    {
        if (!IsFrozen || _traceWidth <= 0) { return; }
        var dataSpan = _held.TMax - _held.TMin;
        var minimumSpan = PointPeriod > 0 ? MinimumVisiblePeriods * PointPeriod : dataSpan / 1000;
        (_viewStart, _viewEnd) = MovedWindow(_viewStart, _viewEnd, _traceLeft, _traceWidth, fromX, toX, scale,
            _held.TMin, _held.TMax, minimumSpan);
        InvalidateVisual();
    }

    /// <summary>
    /// The time window after a finger at <paramref name="fromX"/> moves to <paramref name="toX"/> and
    /// the fingers spread by <paramref name="scale"/> (1 for a one-finger pan): the time that was
    /// under <paramref name="fromX"/> is under <paramref name="toX"/>, and the span is divided by the
    /// scale. The span stays between <paramref name="minimumSpan"/> and the data's span, and the
    /// window keeps the data in view as on the session plot (<see cref="TouchPlotController.KeptViewMinimum"/>).
    /// </summary>
    internal static (double Start, double End) MovedWindow(double start, double end, double left, double width,
        double fromX, double toX, double scale, double dataStart, double dataEnd, double minimumSpan)
    {
        var span = end - start;
        var dataSpan = dataEnd - dataStart;
        if (!(width > 0) || !(span > 0) || !(dataSpan > 0) || !(scale > 0) || !double.IsFinite(scale))
        {
            return (start, end);
        }

        var newSpan = Math.Clamp(span / scale, Math.Min(Math.Max(minimumSpan, 0), dataSpan), dataSpan);
        var anchor = start + (fromX - left) / width * span;
        var newStart = TouchPlotController.KeptViewMinimum(anchor - (toX - left) / width * newSpan, newSpan,
            dataStart, dataEnd);
        return (newStart, newStart + newSpan);
    }

    private void ShowCursorAt(double x)
    {
        if (!IsFrozen || _traceWidth <= 0) { return; }
        var t = _viewStart + Math.Clamp((x - _traceLeft) / _traceWidth, 0, 1) * (_viewEnd - _viewStart);
        var nearest = double.NaN;
        var series = Series;
        var count = Math.Min(series?.Count ?? 0, _sampleCounts.Length);
        for (var si = 0; si < count; si++)
        {
            var n = _sampleCounts[si];
            if (n == 0) { continue; }
            var time = _times[si][NearestIndex(_times[si], n, t, InOrderAt(si))];
            if (double.IsNaN(nearest) || Math.Abs(time - t) < Math.Abs(nearest - t)) { nearest = time; }
        }
        if (nearest.Equals(_cursorTime)) { return; }
        _cursorTime = nearest;
        _cursorChanged = true;
        InvalidateVisual();
    }

    private void HideCursor()
    {
        if (!HasCursor) { return; }
        _cursorTime = double.NaN;
        _cursorChanged = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Whether the cursor came, moved or went since the last render, so the legend values change at
    /// once. Clears the flag.
    /// </summary>
    private bool TakeCursorChanged()
    {
        var changed = _cursorChanged;
        _cursorChanged = false;
        return changed;
    }

    private bool InOrderAt(int si) => si >= _timesInOrder.Length || _timesInOrder[si];

    /// <summary>
    /// The sample of series <paramref name="si"/> at the cursor, or -1 when there is no cursor or the
    /// series has no sample within half a sample period of the cursor's time. A channel with a gap
    /// there (a scale expression can drop its samples while the others go on) reads "—", not an
    /// older value (review of PR #1250).
    /// </summary>
    internal int CursorIndex(int si)
    {
        if (!HasCursor || si >= _sampleCounts.Length || _sampleCounts[si] == 0) { return -1; }
        var times = _times[si];
        var i = NearestIndex(times, _sampleCounts[si], _cursorTime, InOrderAt(si));
        var tolerance = PointPeriod > 0 ? PointPeriod / 2 : 0;
        return Math.Abs(times[i] - _cursorTime) <= tolerance + 1e-9 ? i : -1;
    }

    /// <summary>
    /// The legend's reading for series <paramref name="si"/>: its latest value, or with the cursor
    /// its value at the cursor, with the unit of that sample or the level of a digital input.
    /// </summary>
    internal string LegendReading(int si)
    {
        var count = _sampleCounts[si];
        // A digital input reads HIGH or LOW, as in the Channels tab.
        if (Series![si].IsDigital)
        {
            var index = HasCursor ? CursorIndex(si) : count - 1;
            return " " + ChannelValueFormatter.Format(index < 0 ? null : _samples[si][index], isAnalog: false, isScaled: false);
        }
        if (count == 0) { return " waiting…"; }
        if (!HasCursor) { return FormatReading(_samples[si][count - 1], _latestIsScaled[si], CultureInfo.CurrentCulture, SampleDecimals(si, count - 1), Series[si].ScaledUnit); }
        var at = CursorIndex(si);
        return at < 0 ? " —" : FormatReading(_samples[si][at], SampleIsScaled(si, at), CultureInfo.CurrentCulture, SampleDecimals(si, at), Series[si].ScaledUnit);
    }

    /// <summary>
    /// Whether sample <paramref name="at"/> of series <paramref name="si"/> is a scaled value, from
    /// its bit in its block (review of PR #1250). The scaling can be turned on or off between two
    /// samples of one block.
    /// </summary>
    private bool SampleIsScaled(int si, int at)
    {
        var offset = at - _firstBlockStarts[si];
        return (_blocks[si][offset / ChannelSeries.BlockSize].ScaledMask & (1 << (offset % ChannelSeries.BlockSize))) != 0;
    }

    /// <summary>The decimals of scaled sample <paramref name="at"/>: its expression can differ from the latest one.</summary>
    private int SampleDecimals(int si, int at)
    {
        var offset = at - _firstBlockStarts[si];
        return 3 + (int)((_blocks[si][offset / ChannelSeries.BlockSize].DecimalsCode >> (2 * (offset % ChannelSeries.BlockSize))) & 3);
    }

    /// <summary>The first of the first <paramref name="count"/> times that is at or after <paramref name="t"/>; <paramref name="count"/> when none is.</summary>
    internal static int FirstAtOrAfter(double[] times, int count, double t)
    {
        int low = 0, high = count;
        while (low < high)
        {
            var mid = (low + high) >>> 1;
            if (times[mid] < t) { low = mid + 1; }
            else { high = mid; }
        }
        return low;
    }

    /// <summary>
    /// The index of the sample whose time is nearest to <paramref name="t"/>; <paramref name="count"/>
    /// must be at least 1. Times that are not <paramref name="inOrder"/> are searched one by one.
    /// </summary>
    internal static int NearestIndex(double[] times, int count, double t, bool inOrder = true)
    {
        if (!inOrder)
        {
            var nearest = 0;
            for (var i = 1; i < count; i++)
            {
                if (Math.Abs(times[i] - t) < Math.Abs(times[nearest] - t)) { nearest = i; }
            }
            return nearest;
        }
        var after = FirstAtOrAfter(times, count, t);
        if (after == 0) { return 0; }
        if (after == count) { return count - 1; }
        return t - times[after - 1] <= times[after] - t ? after - 1 : after;
    }

    /// <summary>
    /// The samples a frozen window draws: from the last one before <paramref name="start"/> to the
    /// first one after <paramref name="end"/>, so the line reaches both edges. End is exclusive.
    /// Times that are not <paramref name="inOrder"/> draw every sample: a run that goes back into
    /// the window can be anywhere in the buffer.
    /// </summary>
    internal static (int First, int End) VisibleRange(double[] times, int count, double start, double end,
        bool inOrder = true) =>
        inOrder
            ? (Math.Max(0, FirstAtOrAfter(times, count, start) - 1), Math.Min(count, FirstAtOrAfter(times, count, end) + 1))
            : (0, count);

    /// <summary>Whether the first <paramref name="count"/> times never go back.</summary>
    internal static bool InOrder(double[] times, int count)
    {
        for (var i = 1; i < count; i++)
        {
            if (times[i] < times[i - 1]) { return false; }
        }
        return true;
    }

    /// <summary>
    /// The cursor's time: in seconds, with the decimals of the sample period's decade, "12.345 s" at
    /// 1 kHz and "12.3 s" at 10 Hz, so two samples next to each other never read the same.
    /// </summary>
    internal static string FormatCursorTime(double seconds, double period, IFormatProvider culture)
    {
        var step = period > 0 && double.IsFinite(period) ? Math.Pow(10, Math.Floor(Math.Log10(Math.Min(period, 1)) + 1e-9)) : 0.001;
        return $"{AnalogAxis.Format(seconds, step, culture)} s";
    }

    /// <summary>The cursor's line, and a dot on each channel's sample at the cursor.</summary>
    private void DrawCursorLine(DrawingContext ctx, IReadOnlyList<ChannelSeries> series,
        Rect plotArea, double viewStart, double scale)
    {
        if (!HasCursor) { return; }
        var x = plotArea.Left + (_cursorTime - viewStart) * scale;
        ctx.DrawLine(CursorPen, new Point(x, plotArea.Top), new Point(x, plotArea.Bottom));
        for (var si = 0; si < series.Count; si++)
        {
            var i = CursorIndex(si);
            if (i < 0) { continue; }
            var v = _samples[si][i];
            if (!double.IsFinite(v)) { continue; }
            var point = new Point(plotArea.Left + (_times[si][i] - viewStart) * scale,
                _valueScales[si].Y(v));
            ctx.DrawEllipse(BrushFor(series[si].ColorArgb), null, point, 3, 3);
        }
    }

    /// <summary>The cursor's time, on a plate over the time axis labels under the cursor.</summary>
    private void DrawCursorLabel(DrawingContext ctx, Rect plotArea, double viewStart, double scale,
        double axisSize, CultureInfo culture)
    {
        if (!HasCursor) { return; }
        const double pad = 4;
        var label = Text(FormatCursorTime(_cursorTime, PointPeriod, culture), axisSize, AxisText);
        var width = label.Width + 2 * pad;
        var x = plotArea.Left + (_cursorTime - viewStart) * scale;
        var left = Math.Clamp(x - width / 2, plotArea.Left, Math.Max(plotArea.Left, plotArea.Right - width));
        ctx.FillRectangle(CursorLabelFill, new Rect(left, plotArea.Bottom + 1, width, label.Height + 2), 4);
        DrawText(ctx, label, new Point(left + pad, plotArea.Bottom + 2));
    }
}
