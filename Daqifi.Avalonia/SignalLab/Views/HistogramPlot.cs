using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Draws one <see cref="Histogram"/>: the bars, the mean with one standard deviation on each side, and
/// the normal curve with the same mean and deviation. Bars that do not follow the curve are not noise.
/// </summary>
public sealed class HistogramPlot : LabPlot
{
    public static readonly StyledProperty<Histogram?> HistogramProperty = AvaloniaProperty.Register<HistogramPlot, Histogram?>(nameof(Histogram));

    private readonly SteadyRange _values = new();
    private readonly SteadyRange _shares = new();

    static HistogramPlot()
    {
        AffectsRender<HistogramPlot>(HistogramProperty);
        TraceProperty.Changed.AddClassHandler<HistogramPlot>((plot, _) => plot.Forget());
        UnitProperty.Changed.AddClassHandler<HistogramPlot>((plot, _) => plot.Forget());
    }

    public Histogram? Histogram { get => GetValue(HistogramProperty); set => SetValue(HistogramProperty, value); }

    protected override void Draw(DrawingContext context)
    {
        if (Histogram is not { } histogram) { return; }
        var peak = 0.0;
        for (var i = 0; i < histogram.Counts.Count; i++) { peak = Math.Max(peak, histogram.Share(i)); }
        var shareStep = AxisScale.Step(peak * 1.15, 4);
        _shares.Fit(0, Math.Ceiling(peak * 1.15 / shareStep) * shareStep, NowSeconds);
        _values.Fit(histogram.Low - histogram.BinWidth, histogram.High + histogram.BinWidth, NowSeconds);

        shareStep = AxisScale.Step(_shares.High, 4);
        var digits = Math.Clamp((int)Math.Ceiling(-Math.Log10(shareStep * 100) - 1e-9), 0, 3);
        string Percent(double share) => (share * 100).ToString("F" + digits, CultureInfo.CurrentCulture) + " %";
        var left = Math.Ceiling(Layout(Percent(_shares.High), AxisFontSize, AxisBrush).Width) + 16;
        var area = new Rect(left, TopMargin, Math.Max(0, Bounds.Width - left - RightMargin), Math.Max(0, Bounds.Height - TopMargin - BottomMargin));
        if (area.Width < 40 || area.Height < 30) { return; }

        double X(double value) => area.Left + area.Width * (value - _values.Low) / (_values.High - _values.Low);
        double Y(double share) => area.Bottom - area.Height * share / _shares.High;

        foreach (var share in AxisScale.Lines(0, _shares.High, shareStep)) { DrawValueLine(context, area, Y(share), Percent(share), withLine: share > 0); }
        var valueStep = AxisScale.Step(_values.High - _values.Low, Math.Max(2, (int)(area.Width / 64)));
        DrawPlaces(context, area, AxisScale.Lines(_values.Low, _values.High, valueStep).Select(v => (X(v), ValueName(v, valueStep), false)));

        using (context.PushClip(area))
        {
            DrawBars(context, histogram, area, X, Y);
            DrawNormalCurve(context, histogram, area, X, Y);
            DrawDeviation(context, histogram.Statistics, area, X);
        }

        DrawReadout(context, histogram, area, X);
    }

    private void Forget()
    {
        _values.Reset();
        _shares.Reset();
    }

    /// <summary>A number of the axis, with as many digits as the lines need to be different.</summary>
    private string ValueName(double value, double step)
    {
        var (factor, prefix) = Unit.Length > 0 && Math.Max(Math.Abs(_values.Low), Math.Abs(_values.High)) < 0.1 ? (1000, "m") : (1, "");
        var digits = Math.Clamp((int)Math.Ceiling(-Math.Log10(step * factor) - 1e-9), 0, 6);
        return $"{(value * factor).ToString("F" + digits, CultureInfo.CurrentCulture)} {prefix}{Unit}".TrimEnd();
    }

    private void DrawBars(DrawingContext context, Histogram histogram, Rect area, Func<double, double> x, Func<double, double> y)
    {
        var fill = FadingFill(area, 0xD0, 0x60);
        for (var bin = 0; bin < histogram.Counts.Count; bin++)
        {
            if (histogram.Counts[bin] == 0) { continue; }
            var (from, to) = (x(histogram.EdgeOf(bin)), x(histogram.EdgeOf(bin + 1)));
            // A gap of one pixel between two bars, when they are wide enough to lose it.
            var gap = to - from > 4 ? 1 : 0;
            // One sample in a million is still a bar that shows.
            var top = Math.Min(y(histogram.Share(bin)), area.Bottom - 1.5);
            context.FillRectangle(fill, new Rect(from, top, Math.Max(1, to - from - gap), area.Bottom - top));
        }
    }

    private void DrawNormalCurve(DrawingContext context, Histogram histogram, Rect area, Func<double, double> x, Func<double, double> y)
    {
        var statistics = histogram.Statistics;
        if (statistics.Deviation < histogram.BinWidth / 2) { return; }
        var line = new StreamGeometry();
        using (var path = line.Open())
        {
            const int points = 120;
            for (var i = 0; i <= points; i++)
            {
                var value = _values.Low + (_values.High - _values.Low) * i / points;
                var z = (value - statistics.Mean) / statistics.Deviation;
                var share = histogram.BinWidth / (statistics.Deviation * Math.Sqrt(2 * Math.PI)) * Math.Exp(-z * z / 2);
                var at = new Point(x(value), y(share));
                if (i == 0) { path.BeginFigure(at, isFilled: false); }
                else { path.LineTo(at); }
            }

            path.EndFigure(isClosed: false);
        }

        using (context.PushOpacity(0.75)) { context.DrawGeometry(null, new Pen(TextBrush, 1.2, lineJoin: PenLineJoin.Round), line); }
    }

    private void DrawDeviation(DrawingContext context, SampleStatistics statistics, Rect area, Func<double, double> x)
    {
        var mean = Math.Round(x(statistics.Mean)) + 0.5;
        context.DrawLine(new Pen(TextBrush, 1.2), new Point(mean, area.Top), new Point(mean, area.Bottom));
        foreach (var side in (double[])[-1, 1])
        {
            var at = Math.Round(x(statistics.Mean + side * statistics.Deviation)) + 0.5;
            if (Math.Abs(at - mean) < 3) { continue; }
            context.DrawLine(new Pen(AxisBrush, 1, new DashStyle([4, 3], 0)), new Point(at, area.Top), new Point(at, area.Bottom));
        }
    }

    private void DrawReadout(DrawingContext context, Histogram histogram, Rect area, Func<double, double> x)
    {
        if (Pointer is not { } pointer || !area.Contains(pointer)) { return; }
        var value = _values.Low + (_values.High - _values.Low) * (pointer.X - area.Left) / area.Width;
        var bin = (int)Math.Floor((value - histogram.Low) / histogram.BinWidth);
        if (bin < 0 || bin >= histogram.Counts.Count) { return; }
        var (from, to) = (x(histogram.EdgeOf(bin)), x(histogram.EdgeOf(bin + 1)));
        context.FillRectangle(new ImmutableSolidColorBrush(Colors.White, 0.12), new Rect(from, area.Top, Math.Max(1, to - from), area.Height));
        // With one converter step in a bin the bin is one value, and not a range.
        var isOneStep = histogram.Step > 0 && histogram.BinWidth < histogram.Step * 1.5;
        var name = isOneStep
            ? ValueName(histogram.EdgeOf(bin) + histogram.BinWidth / 2, histogram.BinWidth / 10)
            : $"{ValueName(histogram.EdgeOf(bin), histogram.BinWidth)} to {ValueName(histogram.EdgeOf(bin + 1), histogram.BinWidth)}";
        var label = Layout($"{name}   {histogram.Counts[bin].ToString("N0", CultureInfo.CurrentCulture)} samples   {histogram.Share(bin) * 100:F2} %", LabelFontSize, TextBrush);
        DrawChip(context, label, ChipFor(label, new Point((from + to) / 2 - label.Width / 2 - 6, area.Top + 4), area));
    }
}
