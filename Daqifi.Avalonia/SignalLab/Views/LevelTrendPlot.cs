using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab.Views;

/// <summary>Draws how the level of a band or of a peak changes, on the clock of the plot of the recording.</summary>
public sealed class LevelTrendPlot : LabPlot
{
    public static readonly StyledProperty<LevelTrend?> TrendProperty = AvaloniaProperty.Register<LevelTrendPlot, LevelTrend?>(nameof(Trend));
    public static readonly StyledProperty<LevelTrend?> EarlierProperty = AvaloniaProperty.Register<LevelTrendPlot, LevelTrend?>(nameof(Earlier));
    public static readonly StyledProperty<LevelScale?> ScaleProperty = AvaloniaProperty.Register<LevelTrendPlot, LevelScale?>(nameof(Scale));
    public static readonly StyledProperty<long> OriginProperty = AvaloniaProperty.Register<LevelTrendPlot, long>(nameof(Origin));

    static LevelTrendPlot() => AffectsRender<LevelTrendPlot>(TrendProperty, EarlierProperty, ScaleProperty, OriginProperty);

    public LevelTrend? Trend { get => GetValue(TrendProperty); set => SetValue(TrendProperty, value); }

    /// <summary>The same level in another recording, as a pale line under this one. Its times are those of this recording.</summary>
    public LevelTrend? Earlier { get => GetValue(EarlierProperty); set => SetValue(EarlierProperty, value); }

    public LevelScale? Scale { get => GetValue(ScaleProperty); set => SetValue(ScaleProperty, value); }

    /// <summary>The time that is 0 on the axis.</summary>
    public long Origin { get => GetValue(OriginProperty); set => SetValue(OriginProperty, value); }

    protected override void Draw(DrawingContext context)
    {
        if (Scale is not { } scale || (Trend ?? Earlier) is not { Moments.Count: > 0 } main) { return; }
        var (moments, earlier) = (Trend?.Moments ?? [], Earlier?.Moments ?? []);
        var axis = new LevelAxis(scale, [.. moments.Concat(earlier).Select(m => m.Rms)], Bounds.Height - TopMargin - BottomMargin);
        var left = Math.Ceiling(axis.Names.Max(n => Layout(n, AxisFontSize, AxisBrush).Width)) + 16;
        var area = new Rect(left, TopMargin, Math.Max(0, Bounds.Width - left - RightMargin), Math.Max(0, Bounds.Height - TopMargin - BottomMargin));
        if (area.Width < 40 || area.Height < 20) { return; }

        // A moment is the middle of a frame, so the first and the last one are half of a frame from the ends.
        var half = main.FrameSeconds / 2 * ElapsedTimeFormat.MS_PER_SECOND;
        var (from, to) = main.Span is { } span && span.To > span.From ? (MsOf(span.From), MsOf(span.To)) : (MsOf(main.Moments[0].Ticks) - half, MsOf(main.Moments[^1].Ticks) + half);
        double X(BandMoment m) => area.Left + area.Width * (MsOf(m.Ticks) - from) / (to - from);

        foreach (var (value, name) in axis.Lines) { DrawValueLine(context, area, axis.YOf(value, area), name, withLine: value > axis.Low); }
        var step = ElapsedTimeFormat.ChooseMajorStep(to - from, area.Width, maxIntervalSize: 90);
        var hasHours = ElapsedTimeFormat.NeedsHours(from, to);
        DrawPlaces(context, area, AxisScale.Lines(from, to, step)
            .Select(ms => (area.Left + area.Width * (ms - from) / (to - from), ElapsedTimeFormat.Format(ms, step, hasHours, CultureInfo.CurrentCulture), false)));

        using (context.PushClip(area.Inflate(2)))
        {
            DrawLine(context, EarlierPen, earlier.Select(m => (new Point(X(m), axis.Y(m.Rms, area)), m.IsStart)));
            DrawLine(context, new Pen(Trace ?? Brushes.DeepSkyBlue, 1.5, lineJoin: PenLineJoin.Round), moments.Select(m => (new Point(X(m), axis.Y(m.Rms, area)), m.IsStart)));
        }

        if (Pointer is not { } pointer || !area.Contains(pointer)) { return; }

        var nearest = main.Moments.MinBy(m => Math.Abs(X(m) - pointer.X));
        var place = new Point(X(nearest), axis.Y(nearest.Rms, area));
        context.DrawLine(new Pen(AxisText), new Point(place.X, area.Top), new Point(place.X, area.Bottom));
        context.DrawEllipse(Trace, new Pen(TextBrush), place, 3, 3);
        var label = Layout(
            $"{scale.Text(nearest.Rms)}   {ElapsedTimeFormat.FormatPrecise(MsOf(nearest.Ticks), CultureInfo.CurrentCulture, sampleIntervalMs: half / 5)}", LabelFontSize, TextBrush);
        DrawChip(context, label, ChipFor(label, new Point(place.X - label.Width / 2 - 6, area.Top + 4), area));
    }

    private double MsOf(long ticks) => (ticks - Origin) / (double)TimeSpan.TicksPerMillisecond;
}
