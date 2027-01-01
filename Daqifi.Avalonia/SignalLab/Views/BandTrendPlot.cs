using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab.Views;

/// <summary>Draws how the level of one band changes, on the clock of the plot of the recording.</summary>
public sealed class BandTrendPlot : LabPlot
{
    public static readonly StyledProperty<BandLevel?> LevelProperty = AvaloniaProperty.Register<BandTrendPlot, BandLevel?>(nameof(Level));
    public static readonly StyledProperty<LevelScale?> ScaleProperty = AvaloniaProperty.Register<BandTrendPlot, LevelScale?>(nameof(Scale));
    public static readonly StyledProperty<long> OriginProperty = AvaloniaProperty.Register<BandTrendPlot, long>(nameof(Origin));

    static BandTrendPlot() => AffectsRender<BandTrendPlot>(LevelProperty, ScaleProperty, OriginProperty);

    public BandLevel? Level { get => GetValue(LevelProperty); set => SetValue(LevelProperty, value); }

    public LevelScale? Scale { get => GetValue(ScaleProperty); set => SetValue(ScaleProperty, value); }

    /// <summary>The time that is 0 on the axis.</summary>
    public long Origin { get => GetValue(OriginProperty); set => SetValue(OriginProperty, value); }

    protected override void Draw(DrawingContext context)
    {
        if (Level is not { OverTime: { Count: > 0 } moments } level || Scale is not { } scale) { return; }
        var axis = new LevelAxis(scale, [.. moments.Select(m => m.Rms)], Bounds.Height - TopMargin - BottomMargin);
        var left = Math.Ceiling(axis.Names.Max(n => Layout(n, AxisFontSize, AxisBrush).Width)) + 16;
        var area = new Rect(left, TopMargin, Math.Max(0, Bounds.Width - left - RightMargin), Math.Max(0, Bounds.Height - TopMargin - BottomMargin));
        if (area.Width < 40 || area.Height < 20) { return; }

        // A moment is the middle of a frame, so the first and the last one are half of a frame from the ends.
        var half = level.FrameSeconds / 2 * ElapsedTimeFormat.MS_PER_SECOND;
        var (from, to) = (MsOf(moments[0]) - half, MsOf(moments[^1]) + half);
        double X(BandMoment m) => area.Left + area.Width * (MsOf(m) - from) / (to - from);

        foreach (var (value, name) in axis.Lines) { DrawValueLine(context, area, axis.YOf(value, area), name, withLine: value > axis.Low); }
        var step = ElapsedTimeFormat.ChooseMajorStep(to - from, area.Width, maxIntervalSize: 90);
        var hasHours = ElapsedTimeFormat.NeedsHours(from, to);
        DrawPlaces(context, area, AxisScale.Lines(from, to, step)
            .Select(ms => (area.Left + area.Width * (ms - from) / (to - from), ElapsedTimeFormat.Format(ms, step, hasHours, CultureInfo.CurrentCulture), false)));

        var line = new StreamGeometry();
        using (var path = line.Open())
        {
            for (var i = 0; i < moments.Count; i++)
            {
                var at = new Point(X(moments[i]), axis.Y(moments[i].Rms, area));
                var isLast = i + 1 == moments.Count || moments[i + 1].IsStart;
                if (i == 0 || moments[i].IsStart) { path.BeginFigure(at, isFilled: false); }
                else { path.LineTo(at); }
                // One frame between two gaps has no line, and must still show.
                if (isLast && (i == 0 || moments[i].IsStart)) { path.LineTo(at + new Vector(2, 0)); }
                if (isLast) { path.EndFigure(isClosed: false); }
            }
        }

        context.DrawGeometry(null, new Pen(Trace ?? Brushes.DeepSkyBlue, 1.5, lineJoin: PenLineJoin.Round), line);
        if (Pointer is not { } pointer || !area.Contains(pointer)) { return; }

        var nearest = moments.MinBy(m => Math.Abs(X(m) - pointer.X));
        var place = new Point(X(nearest), axis.Y(nearest.Rms, area));
        context.DrawLine(new Pen(AxisText), new Point(place.X, area.Top), new Point(place.X, area.Bottom));
        context.DrawEllipse(Trace, new Pen(TextBrush), place, 3, 3);
        var label = Layout(
            $"{scale.Text(nearest.Rms)}   {ElapsedTimeFormat.FormatPrecise(MsOf(nearest), CultureInfo.CurrentCulture, sampleIntervalMs: half / 5)}", LabelFontSize, TextBrush);
        DrawChip(context, label, ChipFor(label, new Point(place.X - label.Width / 2 - 6, area.Top + 4), area));
    }

    private double MsOf(BandMoment moment) => (moment.Ticks - Origin) / (double)TimeSpan.TicksPerMillisecond;
}
