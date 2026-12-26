using System.Globalization;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Draws one <see cref="Capture"/>: the signal of the trigger in front, the other signals behind it, the
/// trigger, and its level. The user drags the level.
/// </summary>
public sealed class CapturePlot : LabPlot, ICursorSurface
{
    public static readonly StyledProperty<Capture?> CaptureProperty = AvaloniaProperty.Register<CapturePlot, Capture?>(nameof(Capture));
    public static readonly StyledProperty<IReadOnlyList<LabSignal>?> SignalsProperty = AvaloniaProperty.Register<CapturePlot, IReadOnlyList<LabSignal>?>(nameof(Signals));
    public static readonly StyledProperty<double?> LevelProperty = AvaloniaProperty.Register<CapturePlot, double?>(nameof(Level), defaultBindingMode: global::Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<bool> IsKeptProperty = AvaloniaProperty.Register<CapturePlot, bool>(nameof(IsKept));
    public static readonly StyledProperty<IBrush?> AccentProperty = AvaloniaProperty.Register<CapturePlot, IBrush?>(nameof(Accent), Brushes.DeepSkyBlue);

    /// <summary>How close a finger or the pointer must be to the level to take it.</summary>
    private const double GrabDistance = 14;
    private const double HandleWidth = 12;

    private readonly SteadyRange _range = new();
    private Rect _area;
    private double? _dragged;

    static CapturePlot()
    {
        AffectsRender<CapturePlot>(CaptureProperty, SignalsProperty, LevelProperty, IsKeptProperty, AccentProperty);
        TraceProperty.Changed.AddClassHandler<CapturePlot>((plot, _) => plot._range.Reset());
    }

    public Capture? Capture { get => GetValue(CaptureProperty); set => SetValue(CaptureProperty, value); }

    /// <summary>The signals of the lab, for the colours of the traces.</summary>
    public IReadOnlyList<LabSignal>? Signals { get => GetValue(SignalsProperty); set => SetValue(SignalsProperty, value); }

    /// <summary>The level that the user chose, or null for the one of the capture.</summary>
    public double? Level { get => GetValue(LevelProperty); set => SetValue(LevelProperty, value); }

    /// <summary>The capture is not of this stream. Its level is the one that it had, and the user cannot change it.</summary>
    public bool IsKept { get => GetValue(IsKeptProperty); set => SetValue(IsKeptProperty, value); }

    private double? ChosenLevel => IsKept ? null : Level;

    /// <summary>The colour of the trigger and its level.</summary>
    public IBrush? Accent { get => GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    /// <inheritdoc />
    public event Action? PictureChanged;

    Rect ICursorSurface.Area => Capture is null ? default : _area;

    (double From, double To) ICursorSurface.Range => Capture is { SourceTrace.Seconds: var seconds } ? (seconds[0], seconds[^1]) : default;

    private double ShownLevel => _dragged ?? ChosenLevel ?? Capture?.Level ?? double.NaN;

    private double ValueAt(double y) => _range.Low + (_range.High - _range.Low) * (_area.Bottom - y) / _area.Height;

    private double YOf(double value) => _area.Bottom - _area.Height * (value - _range.Low) / (_range.High - _range.Low);

    protected override void Draw(DrawingContext context)
    {
        if (Capture is not { } capture) { return; }
        var source = capture.SourceTrace;
        FitRange(source);
        var step = AxisScale.Step(_range.High - _range.Low, 5);
        var names = AxisScale.Lines(_range.Low, _range.High, step).Select(v => (Value: v, Name: Numbers.Of(v, step, _range.Low, _range.High, Unit))).ToList();
        var left = Math.Ceiling(names.Count == 0 ? 0 : names.Max(n => Layout(n.Name, AxisFontSize, AxisBrush).Width)) + 16;
        _area = new Rect(left, TopMargin, Math.Max(0, Bounds.Width - left - RightMargin), Math.Max(0, Bounds.Height - TopMargin - BottomMargin));
        if (_area.Width < 40 || _area.Height < 30) { return; }

        var (from, to) = (source.Seconds[0], source.Seconds[^1]);
        double X(double seconds) => _area.Left + _area.Width * (seconds - from) / (to - from);
        foreach (var (value, name) in names) { DrawValueLine(context, _area, YOf(value), name, withLine: true); }
        var timeStep = AxisScale.Step(to - from, Math.Max(2, (int)(_area.Width / 80)));
        DrawPlaces(context, _area, AxisScale.Lines(from, to, timeStep).Select(t => (X(t), Numbers.Time(t, timeStep), false)));

        using (context.PushClip(_area))
        {
            using (context.PushOpacity(0.35))
            {
                foreach (var trace in capture.Traces.Skip(1)) { DrawTrace(context, trace, BrushOf(trace.Signal), 1, X); }
            }

            if (capture.IsTriggered)
            {
                var x = Math.Round(X(0)) + 0.5;
                context.DrawLine(new Pen(Accent, 1, new DashStyle([4, 3], 0)), new Point(x, _area.Top), new Point(x, _area.Bottom));
            }

            DrawTrace(context, source, Trace ?? Brushes.DeepSkyBlue, 1.6, X);
        }

        DrawLevel(context);
        DrawReadout(context, source, X, from, to);
        PictureChanged?.Invoke();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var at = e.GetPosition(this);
        if (!double.IsFinite(ShownLevel) || _area.Height <= 0 || !IsOnLevel(at)) { return; }
        _dragged = ShownLevel;
        e.Pointer.Capture(this);
        // On the phone the page around the plot would scroll with the finger.
        e.PreventGestureRecognition();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        if (_dragged is not null)
        {
            _dragged = Math.Clamp(ValueAt(at.Y), _range.Low, _range.High);
            InvalidateVisual();
            return;
        }

        Cursor = double.IsFinite(ShownLevel) && IsOnLevel(at) ? new Cursor(StandardCursorType.SizeNorthSouth) : Cursor.Default;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        EndDrag(keep: true);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag(keep: false);
    }

    private void EndDrag(bool keep)
    {
        if (_dragged is not { } level) { return; }
        _dragged = null;
        if (!keep) { return; }
        // Three digits of what the user sees: 2.4871234 would be a number that nobody chose.
        var digit = Math.Pow(10, Math.Floor(Math.Log10(_range.High - _range.Low)) - 2);
        SetCurrentValue(LevelProperty, Math.Round(level / digit) * digit);
    }

    private bool IsOnLevel(Point at) => !IsKept && at.X >= _area.Left && Math.Abs(at.Y - LevelY()) <= GrabDistance;

    /// <summary>A level outside of the picture is at its edge, so the user can still take it.</summary>
    private double LevelY() => Math.Clamp(YOf(ShownLevel), _area.Top, _area.Bottom);

    private void FitRange(CaptureTrace source)
    {
        var (low, high) = (source.Values.Min(), source.Values.Max());
        if (ChosenLevel is { } level) { (low, high) = (Math.Min(low, level), Math.Max(high, level)); }
        var span = high - low;
        if (span <= 0) { span = Math.Max(1e-3, Math.Abs(high) / 100); }
        var step = AxisScale.Step(span * 1.1, 8);
        _range.Fit(Math.Floor((low - span * 0.05) / step) * step, Math.Ceiling((high + span * 0.05) / step) * step, NowSeconds);
    }

    private IBrush BrushOf(SignalKey key) => Signals?.FirstOrDefault(s => s.Key == key)?.Color ?? AxisBrush;

    /// <summary>One line, with at most the lowest and the highest sample of each pixel column.</summary>
    private void DrawTrace(DrawingContext context, CaptureTrace trace, IBrush brush, double width, Func<double, double> x)
    {
        var line = new StreamGeometry();
        using (var path = line.Open())
        {
            path.BeginFigure(At(0), isFilled: false);
            // A long capture has many samples in one column, and 16 traces. To look for the end of the column is
            // much faster than to place each sample.
            var columnsPerSecond = x(1) - x(0);
            var i = 1;
            while (i < trace.Values.Length)
            {
                // A line through a gap would be a signal that nobody measured.
                if (trace.Seconds[i] - trace.Seconds[i - 1] > trace.LongestInterval)
                {
                    path.EndFigure(isClosed: false);
                    path.BeginFigure(At(i), isFilled: false);
                }

                var column = Math.Floor(x(trace.Seconds[i]));
                var end = Columns.EndOf(trace.Seconds, i, trace.Seconds[i] + (column + 1 - x(trace.Seconds[i])) / columnsPerSecond);
                var (lowest, highest) = Columns.Extremes(trace.Values, i, end);
                path.LineTo(At(Math.Min(lowest, highest)));
                if (lowest != highest) { path.LineTo(At(Math.Max(lowest, highest))); }
                i = end;
            }

            path.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, new Pen(brush, width, lineJoin: PenLineJoin.Round), line);
        // With few samples the user wants to see where they are.
        if (trace.Values.Length * 8 > _area.Width || width < 1.5) { return; }
        for (var i = 0; i < trace.Values.Length; i++) { context.DrawEllipse(brush, null, At(i), 2.2, 2.2); }

        Point At(int i) => new(x(trace.Seconds[i]), YOf(trace.Values[i]));
    }

    private void DrawLevel(DrawingContext context)
    {
        if (!double.IsFinite(ShownLevel)) { return; }
        var y = Math.Round(LevelY()) + 0.5;
        using (context.PushOpacity(_dragged is null ? 0.6 : 1))
        {
            context.DrawLine(new Pen(Accent, 1), new Point(_area.Left, y), new Point(_area.Right, y));
        }

        // A handle at the right edge that points to the line.
        var handle = new StreamGeometry();
        using (var path = handle.Open())
        {
            path.BeginFigure(new Point(_area.Right, y), isFilled: true);
            path.LineTo(new Point(_area.Right + HandleWidth / 2, y - 6));
            path.LineTo(new Point(_area.Right + HandleWidth, y - 6));
            path.LineTo(new Point(_area.Right + HandleWidth, y + 6));
            path.LineTo(new Point(_area.Right + HandleWidth / 2, y + 6));
            path.EndFigure(isClosed: true);
        }

        context.DrawGeometry(Accent, null, handle);
        if (_dragged is null) { return; }
        var label = Layout(LabFormat.Value(ShownLevel, Unit), LabelFontSize, TextBrush);
        DrawChip(context, label, ChipFor(label, new Point(_area.Right - label.Width - 20, y < _area.Top + 30 ? y + 6 : y - label.Height - 11), _area));
    }

    private void DrawReadout(DrawingContext context, CaptureTrace source, Func<double, double> x, double from, double to)
    {
        if (_dragged is not null || Pointer is not { } pointer || !_area.Contains(pointer)) { return; }
        var seconds = from + (to - from) * (pointer.X - _area.Left) / _area.Width;
        var i = Array.BinarySearch(source.Seconds, seconds);
        if (i < 0) { i = Math.Min(~i, source.Seconds.Length - 1); }
        if (i > 0 && seconds - source.Seconds[i - 1] < source.Seconds[i] - seconds) { i--; }
        var at = new Point(x(source.Seconds[i]), YOf(source.Values[i]));
        context.DrawLine(new Pen(AxisBrush), new Point(at.X, _area.Top), new Point(at.X, _area.Bottom));
        context.DrawEllipse(TextBrush, null, at, 3, 3);
        var label = Layout($"{Numbers.Time(source.Seconds[i], (to - from) / 1000)}   {LabFormat.Value(source.Values[i], Unit)}", LabelFontSize, TextBrush);
        var chip = ChipFor(label, new Point(at.X + 10, _area.Top + 4), _area);
        if (at.X + 10 + chip.Width > _area.Right) { chip = ChipFor(label, new Point(at.X - 10 - chip.Width, _area.Top + 4), _area); }
        DrawChip(context, label, chip);
    }
}
