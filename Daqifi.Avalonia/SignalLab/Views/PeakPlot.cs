using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Draws the frequency of each peak over time, on the clock of the plot of the recording. The peaks of an earlier recording are
/// dashed. A click or a touch selects the nearest peak.
/// </summary>
public sealed class PeakPlot : LabPlot
{
    public static readonly StyledProperty<IReadOnlyList<PeakRow>?> RowsProperty = AvaloniaProperty.Register<PeakPlot, IReadOnlyList<PeakRow>?>(nameof(Rows));
    public static readonly StyledProperty<PeakRow?> SelectedProperty = AvaloniaProperty.Register<PeakPlot, PeakRow?>(nameof(Selected), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<LevelScale?> ScaleProperty = AvaloniaProperty.Register<PeakPlot, LevelScale?>(nameof(Scale));
    public static readonly StyledProperty<long> OriginProperty = AvaloniaProperty.Register<PeakPlot, long>(nameof(Origin));
    public static readonly StyledProperty<(long From, long To)> SpanProperty = AvaloniaProperty.Register<PeakPlot, (long From, long To)>(nameof(Span));

    private Rect _area;
    private double _highest;

    static PeakPlot() => AffectsRender<PeakPlot>(RowsProperty, SelectedProperty, ScaleProperty, OriginProperty, SpanProperty);

    public IReadOnlyList<PeakRow>? Rows { get => GetValue(RowsProperty); set => SetValue(RowsProperty, value); }

    public PeakRow? Selected { get => GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }

    public LevelScale? Scale { get => GetValue(ScaleProperty); set => SetValue(ScaleProperty, value); }

    /// <summary>The time that is 0 on the axis.</summary>
    public long Origin { get => GetValue(OriginProperty); set => SetValue(OriginProperty, value); }

    /// <summary>The time from the left to the right side.</summary>
    public (long From, long To) Span { get => GetValue(SpanProperty); set => SetValue(SpanProperty, value); }

    protected override void Draw(DrawingContext context)
    {
        _area = default;
        if (Rows is not { Count: > 0 } rows || Span.To <= Span.From) { return; }
        var height = Math.Max(0, Bounds.Height - TopMargin - BottomMargin);
        var most = rows.Max(r => Math.Max(r.Now?.HighestHz ?? 0, r.Earlier?.HighestHz ?? 0)) * 1.1;
        var step = AxisScale.Step(most, (int)Math.Clamp(height / 20, 2, 6));
        _highest = Math.Ceiling(most / step) * step;
        var names = AxisScale.Lines(0, _highest, step).Select(hz => (Hz: hz, Name: $"{hz.ToString("G6", CultureInfo.CurrentCulture)} Hz")).ToList();
        var left = Math.Ceiling(names.Max(n => Layout(n.Name, AxisFontSize, AxisBrush).Width)) + 16;
        var area = new Rect(left, TopMargin, Math.Max(0, Bounds.Width - left - RightMargin), height);
        if (area.Width < 40 || area.Height < 20) { return; }
        _area = area;

        foreach (var (hz, name) in names) { DrawValueLine(context, area, area.Bottom - area.Height * hz / _highest, name, withLine: hz > 0); }
        var (from, to) = (MsOf(Span.From), MsOf(Span.To));
        var time = ElapsedTimeFormat.ChooseMajorStep(to - from, area.Width, maxIntervalSize: 90);
        var hasHours = ElapsedTimeFormat.NeedsHours(from, to);
        DrawPlaces(context, area, AxisScale.Lines(from, to, time)
            .Select(ms => (area.Left + area.Width * (ms - from) / (to - from), ElapsedTimeFormat.Format(ms, time, hasHours, CultureInfo.CurrentCulture), false)));

        using (context.PushClip(area.Inflate(2)))
        {
            foreach (var row in rows) { DrawTrack(context, row.Earlier, EarlierPen); }
            var color = TraceColor;
            var pale = new Pen(new SolidColorBrush(Color.FromArgb(0xA0, color.R, color.G, color.B)), 1.5, lineJoin: PenLineJoin.Round);
            foreach (var row in rows) { if (row != Selected) { DrawTrack(context, row.Now, pale); } }
            DrawTrack(context, Selected?.Now, new Pen(Trace ?? Brushes.DeepSkyBlue, 3, lineJoin: PenLineJoin.Round));
            if (Selected is { IsGone: true }) { DrawTrack(context, Selected.Earlier, new Pen(TextBrush, 2, new DashStyle([3, 2], 0))); }
        }

        if (Pointer is { } pointer && Nearest(pointer) is { } nearest) { DrawReadout(context, nearest.Row, nearest.Moment, area); }
    }

    private void DrawTrack(DrawingContext context, PeakTrack? track, Pen pen)
    {
        if (track is not null) { DrawLine(context, pen, track.Moments.Select(m => (PlaceOf(m), m.IsStart))); }
    }

    private void DrawReadout(DrawingContext context, PeakRow row, PeakMoment moment, Rect area)
    {
        var at = PlaceOf(moment);
        context.DrawEllipse(row.IsGone ? AxisText : Trace, new Pen(TextBrush), at, 3, 3);
        // The time of a moment is good to a part of its length.
        var label = Layout(
            $"{moment.FrequencyHz.ToString("G5", CultureInfo.CurrentCulture)} Hz   {Scale?.Text(moment.Rms)}   {ElapsedTimeFormat.FormatPrecise(MsOf(moment.Ticks), CultureInfo.CurrentCulture, sampleIntervalMs: (Span.To - Span.From) / (double)TimeSpan.TicksPerMillisecond / 2000)}",
            LabelFontSize, TextBrush);
        var above = at.Y - label.Height - 16;
        DrawChip(context, label, ChipFor(label, new Point(at.X - label.Width / 2 - 6, above >= area.Top ? above : at.Y + 10), area));
    }

    private double MsOf(long ticks) => (ticks - Origin) / (double)TimeSpan.TicksPerMillisecond;

    private Point PlaceOf(PeakMoment moment) => new(
        _area.Left + _area.Width * (moment.Ticks - Span.From) / (Span.To - Span.From), _area.Bottom - _area.Height * moment.FrequencyHz / _highest);

    private (PeakRow Row, PeakMoment Moment)? Nearest(Point at)
    {
        if (Rows is not { Count: > 0 } rows || _area.Width <= 0 || !_area.Contains(at)) { return null; }
        // Across the time a finger can be farther away: a peak that is there now and then is still that line.
        return rows.Select(row => (Row: row, Moment: (row.Now ?? row.Earlier)!.Moments.MinBy(m => Distance(PlaceOf(m)))))
            .MinBy(found => Distance(PlaceOf(found.Moment)));

        double Distance(Point place) => Math.Abs(place.X - at.X) / 4 + Math.Abs(place.Y - at.Y);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RowsProperty || change.Property == BoundsProperty) { ForgetPointer(); }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Nearest(e.GetPosition(this)) is { } nearest) { SetCurrentValue(SelectedProperty, nearest.Row); }
    }
}
