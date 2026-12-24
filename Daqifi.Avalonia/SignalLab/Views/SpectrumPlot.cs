using System.Globalization;
using Avalonia;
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
public sealed class SpectrumPlot : LabPlot
{
    public static readonly StyledProperty<SpectrumFrame?> FrameProperty = AvaloniaProperty.Register<SpectrumPlot, SpectrumFrame?>(nameof(Frame));
    public static readonly StyledProperty<bool> IsDecibelsProperty = AvaloniaProperty.Register<SpectrumPlot, bool>(nameof(IsDecibels), true);
    public static readonly StyledProperty<bool> IsLogFrequencyProperty = AvaloniaProperty.Register<SpectrumPlot, bool>(nameof(IsLogFrequency));

    private const int MostPeakLabels = 5;

    /// <summary>The smallest and the largest span of the decibel axis.</summary>
    private const double LeastDecibels = 60;
    private const double MostDecibels = 140;

    private readonly SteadyRange _range = new();
    private readonly List<Point> _points = [];

    static SpectrumPlot()
    {
        AffectsRender<SpectrumPlot>(FrameProperty, IsDecibelsProperty, IsLogFrequencyProperty);
        IsDecibelsProperty.Changed.AddClassHandler<SpectrumPlot>((plot, _) => plot._range.Reset());
        TraceProperty.Changed.AddClassHandler<SpectrumPlot>((plot, _) => plot._range.Reset());
    }

    public SpectrumFrame? Frame { get => GetValue(FrameProperty); set => SetValue(FrameProperty, value); }

    public bool IsDecibels { get => GetValue(IsDecibelsProperty); set => SetValue(IsDecibelsProperty, value); }

    public bool IsLogFrequency { get => GetValue(IsLogFrequencyProperty); set => SetValue(IsLogFrequencyProperty, value); }

    protected override void Draw(DrawingContext context)
    {
        if (Frame is not { } frame) { return; }
        FitRange(frame);
        var map = new Map(this, frame);
        if (map.Area.Width < 40 || map.Area.Height < 30) { return; }
        DrawGrid(context, frame, map);
        using (context.PushClip(map.Area)) { DrawCurve(context, frame, map); }
        var taken = new List<Rect>();
        var hovered = Pointer is { } pointer && map.Area.Contains(pointer) ? (Point?)pointer : null;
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

        _range.Fit(low, high, NowSeconds);
    }

    private string DecibelUnit => $"dB{Unit}";

    private void DrawGrid(DrawingContext context, SpectrumFrame frame, Map map)
    {
        var step = IsDecibels ? 20 : AxisScale.Step(_range.High - _range.Low, 5);
        if (IsDecibels && map.Area.Height / ((_range.High - _range.Low) / step) < 18) { step = 40; }
        foreach (var value in AxisScale.Lines(_range.Low, _range.High, step))
        {
            // The unit takes the place of the top number. In the plot, the label of a peak could cover it.
            var name = !IsDecibels ? LabFormat.Value(value, Unit)
                : value > _range.High - step / 2 ? DecibelUnit
                : value.ToString("F0", CultureInfo.CurrentCulture);
            DrawValueLine(context, map.Area, map.YOfAxis(value), name, withLine: value > _range.Low);
        }

        DrawPlaces(context, map.Area, FrequencyLines(frame, map).Select(line => (map.X(line.Hz), ShortFrequency(line.Hz), line.IsStrong)));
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

        context.DrawGeometry(FadingFill(map.Area, 0x80, 0x0A), null, area);
        context.DrawGeometry(null, new Pen(new ImmutableSolidColorBrush(TraceColor), 1.5, lineJoin: PenLineJoin.Round), line);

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
            var label = Layout(LabFormat.Frequency(peak.FrequencyHz, frame.BinWidthHz), LabelFontSize, TextBrush);
            var chip = ChipFor(label, new Point(at.X - label.Width / 2 - 6, at.Y - label.Height - 13), map.Area);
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
            LabelFontSize, TextBrush);
        var chip = ChipFor(label, new Point(at.X + 10, map.Area.Top + 4), map.Area);
        if (at.X + 10 + chip.Width > map.Area.Right) { chip = ChipFor(label, new Point(at.X - 10 - chip.Width, map.Area.Top + 4), map.Area); }
        taken.Add(chip);
        DrawChip(context, label, chip);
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
            var brush = plot.AxisBrush;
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
