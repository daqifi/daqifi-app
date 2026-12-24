using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Draws one <see cref="SpectrumFrame"/>: a filled curve, a label on each large peak, and a readout under
/// the pointer. The desktop and the phone use the same control.
/// </summary>
/// <remarks>
/// The curve has at most one point for each pixel column, the highest bin of that column, so a peak is
/// never lost and a frame of 65,536 samples costs the same as a short one.
/// </remarks>
public sealed class SpectrumPlot : Control
{
    public static readonly StyledProperty<SpectrumFrame?> FrameProperty = AvaloniaProperty.Register<SpectrumPlot, SpectrumFrame?>(nameof(Frame));
    public static readonly StyledProperty<IBrush?> TraceProperty = AvaloniaProperty.Register<SpectrumPlot, IBrush?>(nameof(Trace));
    public static readonly StyledProperty<string> UnitProperty = AvaloniaProperty.Register<SpectrumPlot, string>(nameof(Unit), string.Empty);
    public static readonly StyledProperty<bool> IsDecibelsProperty = AvaloniaProperty.Register<SpectrumPlot, bool>(nameof(IsDecibels), true);
    public static readonly StyledProperty<bool> IsLogFrequencyProperty = AvaloniaProperty.Register<SpectrumPlot, bool>(nameof(IsLogFrequency));
    public static readonly StyledProperty<IBrush?> TextProperty = AvaloniaProperty.Register<SpectrumPlot, IBrush?>(nameof(Text), Brushes.White);
    public static readonly StyledProperty<IBrush?> AxisTextProperty = AvaloniaProperty.Register<SpectrumPlot, IBrush?>(nameof(AxisText), Brushes.Gray);
    public static readonly StyledProperty<IBrush?> GridProperty = AvaloniaProperty.Register<SpectrumPlot, IBrush?>(nameof(Grid), Brushes.DimGray);
    public static readonly StyledProperty<IBrush?> ChipProperty = AvaloniaProperty.Register<SpectrumPlot, IBrush?>(nameof(Chip), Brushes.Black);
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = AvaloniaProperty.Register<SpectrumPlot, FontFamily>(nameof(FontFamily), FontFamily.Default);

    private const double TopMargin = 12;
    private const double RightMargin = 20;
    private const double BottomMargin = 22;
    private const double AxisFontSize = 10;
    private const double LabelFontSize = 11;
    private const int MostPeakLabels = 5;

    /// <summary>The smallest and the largest span of the decibel axis.</summary>
    private const double LeastDecibels = 60;
    private const double MostDecibels = 140;

    private readonly SteadyRange _range = new();
    private readonly Dictionary<(string, double, IBrush), FormattedText> _texts = [];
    private readonly List<Point> _points = [];
    private Point? _pointer;

    static SpectrumPlot()
    {
        AffectsRender<SpectrumPlot>(FrameProperty, TraceProperty, UnitProperty, IsDecibelsProperty, IsLogFrequencyProperty,
            TextProperty, AxisTextProperty, GridProperty, ChipProperty, FontFamilyProperty);
        IsDecibelsProperty.Changed.AddClassHandler<SpectrumPlot>((plot, _) => plot._range.Reset());
        TraceProperty.Changed.AddClassHandler<SpectrumPlot>((plot, _) => plot._range.Reset());
        ClipToBoundsProperty.OverrideDefaultValue<SpectrumPlot>(true);
    }

    public SpectrumFrame? Frame { get => GetValue(FrameProperty); set => SetValue(FrameProperty, value); }

    /// <summary>The colour of the channel.</summary>
    public IBrush? Trace { get => GetValue(TraceProperty); set => SetValue(TraceProperty, value); }

    public string Unit { get => GetValue(UnitProperty); set => SetValue(UnitProperty, value); }

    public bool IsDecibels { get => GetValue(IsDecibelsProperty); set => SetValue(IsDecibelsProperty, value); }

    public bool IsLogFrequency { get => GetValue(IsLogFrequencyProperty); set => SetValue(IsLogFrequencyProperty, value); }

    public IBrush? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public IBrush? AxisText { get => GetValue(AxisTextProperty); set => SetValue(AxisTextProperty, value); }

    public IBrush? Grid { get => GetValue(GridProperty); set => SetValue(GridProperty, value); }

    /// <summary>The fill of a label that is drawn over the curve.</summary>
    public IBrush? Chip { get => GetValue(ChipProperty); set => SetValue(ChipProperty, value); }

    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }

    /// <summary>How long the last draw kept the UI thread, in milliseconds. For the bench.</summary>
    public double LastRenderMs { get; private set; }

    /// <summary>How many times the control was drawn. For the bench.</summary>
    public long RenderCount { get; private set; }

    public override void Render(DrawingContext context)
    {
        var start = Stopwatch.GetTimestamp();
        // A fill of the whole control, so the pointer is seen between the lines too.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (Frame is { } frame) { Draw(context, frame); }
        LastRenderMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        RenderCount++;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointer = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        // A finger has no hover: a touch shows the readout.
        _pointer = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        InvalidateVisual();
    }

    private void Draw(DrawingContext context, SpectrumFrame frame)
    {
        FitRange(frame);
        var map = new Map(this, frame);
        if (map.Area.Width < 40 || map.Area.Height < 30) { return; }
        DrawGrid(context, frame, map);
        using (context.PushClip(map.Area)) { DrawCurve(context, frame, map); }
        var taken = new List<Rect>();
        var hovered = _pointer is { } pointer && map.Area.Contains(pointer) ? (Point?)pointer : null;
        if (hovered is { } at) { DrawReadout(context, frame, map, at, taken); }
        DrawPeaks(context, frame, map, taken);
    }

    private void FitRange(SpectrumFrame frame)
    {
        var highest = 0.0;
        for (var i = 1; i < frame.Power.Count; i++) { highest = Math.Max(highest, frame.Power[i]); }
        double low = 0, high;
        if (IsDecibels)
        {
            // Room for the label of the highest peak, then the next line of 20 dB.
            var top = highest > 0 ? 10 * Math.Log10(highest) : 0;
            high = Math.Ceiling((top + 8) / 20) * 20;
            var floor = frame.NoiseFloor > 0 ? 20 * Math.Log10(frame.NoiseFloor) - 10 : high - MostDecibels;
            low = Math.Clamp(Math.Floor(floor / 20) * 20, high - MostDecibels, high - LeastDecibels);
        }
        else
        {
            var top = Math.Sqrt(2 * highest) * 1.15;
            var step = AxisScale.Step(top > 0 ? top : 1, 5);
            high = Math.Ceiling((top > 0 ? top : 1) / step) * step;
        }

        _range.Fit(low, high, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
    }

    private string DecibelUnit => $"dB{Unit}";

    private void DrawGrid(DrawingContext context, SpectrumFrame frame, Map map)
    {
        var pen = new Pen(Grid, 1, new DashStyle([2, 4], 0));
        var axis = new Pen(Grid);
        var text = AxisText ?? Brushes.Gray;
        var step = IsDecibels ? 20 : AxisScale.Step(_range.High - _range.Low, 5);
        if (IsDecibels && map.Area.Height / ((_range.High - _range.Low) / step) < 18) { step = 40; }
        foreach (var value in AxisScale.Lines(_range.Low, _range.High, step))
        {
            var y = Math.Round(map.YOfAxis(value)) + 0.5;
            if (value > _range.Low) { context.DrawLine(pen, new Point(map.Area.Left, y), new Point(map.Area.Right, y)); }
            // The unit takes the place of the top number. In the plot, the label of a peak could cover it.
            var name = !IsDecibels ? LabFormat.Value(value, Unit)
                : value > _range.High - step / 2 ? DecibelUnit
                : value.ToString("F0", CultureInfo.CurrentCulture);
            var label = Layout(name, AxisFontSize, text);
            context.DrawText(label, new Point(map.Area.Left - 8 - label.Width, Math.Clamp(y - label.Height / 2, 0, Bounds.Height - label.Height)));
        }

        context.DrawLine(axis, new Point(map.Area.Left, map.Area.Bottom + 0.5), new Point(map.Area.Right, map.Area.Bottom + 0.5));

        var free = double.NegativeInfinity;
        foreach (var (hz, isStrong) in FrequencyLines(frame, map))
        {
            var x = Math.Round(map.X(hz)) + 0.5;
            if (x > map.Area.Left + 1) { context.DrawLine(isStrong ? axis : pen, new Point(x, map.Area.Top), new Point(x, map.Area.Bottom)); }
            var label = Layout(ShortFrequency(hz), AxisFontSize, text);
            var left = Math.Clamp(x - label.Width / 2, 0, Bounds.Width - label.Width - 4);
            if (left < free) { continue; }
            context.DrawText(label, new Point(left, map.Area.Bottom + 6));
            free = left + label.Width + 10;
        }
    }

    private IEnumerable<(double Hz, bool IsStrong)> FrequencyLines(SpectrumFrame frame, Map map) => IsLogFrequency
        ? AxisScale.LogLines(frame.BinWidthHz, frame.MaximumHz)
        : AxisScale.Lines(0, frame.MaximumHz, AxisScale.Step(frame.MaximumHz, (int)(map.Area.Width / 90))).Select(hz => (hz, false));

    private static string ShortFrequency(double hz) => hz >= 1000
        ? $"{(hz / 1000).ToString("0.###", CultureInfo.CurrentCulture)} kHz"
        : $"{hz.ToString("0.###", CultureInfo.CurrentCulture)} Hz";

    private void DrawCurve(DrawingContext context, SpectrumFrame frame, Map map)
    {
        // The bins of one pixel column become its highest one.
        _points.Clear();
        var column = double.NaN;
        for (var bin = IsLogFrequency ? 1 : 0; bin < frame.Power.Count; bin++)
        {
            var point = new Point(map.X(bin * frame.BinWidthHz), map.Y(frame.Power[bin]));
            var itsColumn = Math.Floor(point.X);
            if (itsColumn != column)
            {
                _points.Add(point);
                column = itsColumn;
            }
            else if (point.Y < _points[^1].Y) { _points[^1] = point; }
        }

        if (_points.Count < 2) { return; }
        var color = (Trace as ISolidColorBrush)?.Color ?? Colors.DeepSkyBlue;
        var line = new StreamGeometry();
        using (var path = line.Open()) { Follow(path, _points[0], isFilled: false); }
        var area = new StreamGeometry();
        using (var path = area.Open())
        {
            path.BeginFigure(new Point(_points[0].X, map.Area.Bottom), isFilled: true);
            foreach (var point in _points) { path.LineTo(point); }
            path.LineTo(new Point(_points[^1].X, map.Area.Bottom));
            path.EndFigure(isClosed: true);
        }

        var fill = new ImmutableLinearGradientBrush(
            [new ImmutableGradientStop(0, Color.FromArgb(0x80, color.R, color.G, color.B)), new ImmutableGradientStop(1, Color.FromArgb(0x0A, color.R, color.G, color.B))],
            startPoint: new RelativePoint(0, map.Area.Top, RelativeUnit.Absolute),
            endPoint: new RelativePoint(0, map.Area.Bottom, RelativeUnit.Absolute));
        context.DrawGeometry(fill, null, area);
        context.DrawGeometry(null, new Pen(new ImmutableSolidColorBrush(color), 1.5, lineJoin: PenLineJoin.Round), line);

        void Follow(StreamGeometryContext path, Point first, bool isFilled)
        {
            path.BeginFigure(first, isFilled);
            for (var i = 1; i < _points.Count; i++) { path.LineTo(_points[i]); }
            path.EndFigure(isClosed: false);
        }
    }

    private void DrawPeaks(DrawingContext context, SpectrumFrame frame, Map map, List<Rect> taken)
    {
        var shown = 0;
        foreach (var peak in frame.Peaks)
        {
            if (shown == MostPeakLabels) { return; }
            if (IsLogFrequency && peak.FrequencyHz < frame.BinWidthHz) { continue; }
            var at = new Point(map.X(peak.FrequencyHz), Math.Clamp(map.Y(peak.Rms * peak.Rms), map.Area.Top, map.Area.Bottom));
            var label = Layout(LabFormat.Frequency(peak.FrequencyHz, frame.BinWidthHz), LabelFontSize, Text ?? Brushes.White);
            var chip = ChipFor(label, new Point(at.X - label.Width / 2 - 6, at.Y - label.Height - 13), map);
            if (taken.Any(r => r.Inflate(3).Intersects(chip))) { continue; }
            taken.Add(chip);
            shown++;
            context.DrawEllipse(Trace, new Pen(Text, 1.5), at, 3.5, 3.5);
            DrawChip(context, label, chip);
        }
    }

    private void DrawReadout(DrawingContext context, SpectrumFrame frame, Map map, Point pointer, List<Rect> taken)
    {
        // The highest bin close to the pointer, so the user need not hit a peak exactly.
        var from = Math.Max(IsLogFrequency ? 1 : 0, (int)Math.Floor(map.Hz(pointer.X - 6) / frame.BinWidthHz));
        var to = Math.Min(frame.Power.Count - 1, (int)Math.Ceiling(map.Hz(pointer.X + 6) / frame.BinWidthHz));
        if (from > to) { return; }
        var bin = from;
        for (var i = from; i <= to; i++) { if (frame.Power[i] > frame.Power[bin]) { bin = i; } }
        var at = new Point(map.X(bin * frame.BinWidthHz), Math.Clamp(map.Y(frame.Power[bin]), map.Area.Top, map.Area.Bottom));
        var line = Math.Round(at.X) + 0.5;
        context.DrawLine(new Pen(AxisText), new Point(line, map.Area.Top), new Point(line, map.Area.Bottom));
        context.DrawEllipse(Text, null, at, 3, 3);

        var decibels = frame.Power[bin] > 0 ? $"{(10 * Math.Log10(frame.Power[bin])).ToString("F1", CultureInfo.CurrentCulture)} dB{Unit}" : $"— dB{Unit}";
        var label = Layout($"{LabFormat.Frequency(bin * frame.BinWidthHz, frame.BinWidthHz)}   {decibels}   {LabFormat.Value(Math.Sqrt(2 * frame.Power[bin]), Unit)}",
            LabelFontSize, Text ?? Brushes.White);
        var chip = ChipFor(label, new Point(at.X + 10, map.Area.Top + 4), map);
        if (at.X + 10 + chip.Width > map.Area.Right) { chip = ChipFor(label, new Point(at.X - 10 - chip.Width, map.Area.Top + 4), map); }
        taken.Add(chip);
        DrawChip(context, label, chip);
    }

    private static Rect ChipFor(FormattedText label, Point corner, Map map)
    {
        var size = new Size(label.Width + 12, label.Height + 5);
        return new Rect(
            Math.Clamp(corner.X, map.Area.Left, Math.Max(map.Area.Left, map.Area.Right - size.Width)),
            Math.Max(0, corner.Y), size.Width, size.Height);
    }

    private void DrawChip(DrawingContext context, FormattedText label, Rect chip)
    {
        using (context.PushOpacity(0.88)) { context.DrawRectangle(Chip, new Pen(Grid), chip, 3, 3); }
        context.DrawText(label, new Point(chip.X + 6, chip.Y + 2.5));
    }

    /// <summary>The laid-out text. Most labels are the same from frame to frame, and a layout costs more than the draw.</summary>
    private FormattedText Layout(string text, double size, IBrush brush)
    {
        if (_texts.Count > 300) { _texts.Clear(); }
        if (!_texts.TryGetValue((text, size, brush), out var layout))
        {
            layout = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily), size, brush);
            _texts[(text, size, brush)] = layout;
        }

        return layout;
    }

    /// <summary>Where a frequency and a power are on the screen, for one draw.</summary>
    private readonly struct Map
    {
        private readonly double _low;
        private readonly double _high;
        private readonly double _fromHz;
        private readonly double _toHz;
        private readonly bool _isDecibels;
        private readonly bool _isLog;

        public Map(SpectrumPlot plot, SpectrumFrame frame)
        {
            _isDecibels = plot.IsDecibels;
            _isLog = plot.IsLogFrequency;
            (_low, _high) = (plot._range.Low, plot._range.High);
            _fromHz = _isLog ? frame.BinWidthHz : 0;
            _toHz = frame.MaximumHz;
            var widest = _isDecibels ? "-140" : LabFormat.Value(_high * 0.888, plot.Unit);
            var brush = plot.AxisText ?? Brushes.Gray;
            var width = plot.Layout(widest, AxisFontSize, brush).Width;
            if (_isDecibels) { width = Math.Max(width, plot.Layout(plot.DecibelUnit, AxisFontSize, brush).Width); }
            var left = Math.Ceiling(width) + 16;
            Area = new Rect(left, TopMargin, Math.Max(0, plot.Bounds.Width - left - RightMargin), Math.Max(0, plot.Bounds.Height - TopMargin - BottomMargin));
        }

        public Rect Area { get; }

        public double X(double hz) => Area.Left + Area.Width * (_isLog ? Math.Log(hz / _fromHz) / Math.Log(_toHz / _fromHz) : hz / _toHz);

        public double Hz(double x)
        {
            var part = (x - Area.Left) / Area.Width;
            return _isLog ? _fromHz * Math.Pow(_toHz / _fromHz, part) : part * _toHz;
        }

        /// <summary>The place of a power (rms²). It can be outside the area.</summary>
        public double Y(double power) => YOfAxis(_isDecibels
            ? power > 0 ? Math.Max(10 * Math.Log10(power), _low - 1) : _low - 1
            : Math.Sqrt(2 * power));

        public double YOfAxis(double value) => Area.Bottom - Area.Height * (value - _low) / (_high - _low);
    }
}
