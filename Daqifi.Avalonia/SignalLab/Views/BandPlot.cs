using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Draws the level of each band as a bar, and the highest level as a line above it. A click or a touch selects a band. The bars are equally
/// wide, also when the bands are not.
/// </summary>
public sealed class BandPlot : LabPlot
{
    public static readonly StyledProperty<IReadOnlyList<BandRow>?> RowsProperty = AvaloniaProperty.Register<BandPlot, IReadOnlyList<BandRow>?>(nameof(Rows));
    public static readonly StyledProperty<BandRow?> SelectedProperty = AvaloniaProperty.Register<BandPlot, BandRow?>(nameof(Selected), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<LevelScale?> ScaleProperty = AvaloniaProperty.Register<BandPlot, LevelScale?>(nameof(Scale));

    private Rect _area;

    static BandPlot() => AffectsRender<BandPlot>(RowsProperty, SelectedProperty, ScaleProperty);

    public IReadOnlyList<BandRow>? Rows { get => GetValue(RowsProperty); set => SetValue(RowsProperty, value); }

    public BandRow? Selected { get => GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }

    public LevelScale? Scale { get => GetValue(ScaleProperty); set => SetValue(ScaleProperty, value); }

    protected override void Draw(DrawingContext context)
    {
        _area = default;
        if (Rows is not { Count: > 0 } rows || Scale is not { } scale) { return; }
        var axis = new LevelAxis(scale, [.. rows.Select(r => r.Level.Rms), .. rows.Select(r => r.Level.Highest)], Bounds.Height - TopMargin - BottomMargin);
        var left = Math.Ceiling(axis.Names.Max(n => Layout(n, AxisFontSize, AxisBrush).Width)) + 16;
        var area = new Rect(left, TopMargin, Math.Max(0, Bounds.Width - left - RightMargin), Math.Max(0, Bounds.Height - TopMargin - BottomMargin));
        if (area.Width < 40 || area.Height < 20) { return; }
        _area = area;

        foreach (var (value, name) in axis.Lines) { DrawValueLine(context, area, axis.YOf(value, area), name, withLine: value > axis.Low); }

        var width = area.Width / rows.Count;
        var gap = Math.Min(4, width * 0.2);
        var (fill, strong) = (FadingFill(area, 0x90, 0x40), FadingFill(area, 0xFF, 0xA0));
        var held = new Pen(TextBrush, 1.5);
        for (var i = 0; i < rows.Count; i++)
        {
            var (from, to) = (area.Left + i * width + gap / 2, area.Left + (i + 1) * width - gap / 2);
            var isSelected = rows[i] == Selected;
            if (isSelected) { context.FillRectangle(Grid!, new Rect(area.Left + i * width, area.Top, width, area.Height)); }
            var top = axis.Y(rows[i].Level.Rms, area);
            context.FillRectangle(isSelected ? strong : fill, new Rect(from, top, Math.Max(1, to - from), area.Bottom - top));
            var highest = Math.Round(axis.Y(rows[i].Level.Highest, area)) + 0.5;
            context.DrawLine(held, new Point(from, highest), new Point(to, highest));
        }

        DrawNames(context, rows, area, width);
        if (Pointer is { } pointer && area.Contains(pointer)) { DrawReadout(context, rows[IndexAt(pointer.X, rows.Count)], pointer, area); }
    }

    /// <summary>The names that have room, at equal steps. The selected one is in the line above the other graph.</summary>
    private void DrawNames(DrawingContext context, IReadOnlyList<BandRow> rows, Rect area, double width)
    {
        context.DrawLine(new Pen(Grid), new Point(area.Left, area.Bottom + 0.5), new Point(area.Right, area.Bottom + 0.5));
        var labels = rows.Select(r => Layout(r.Name.Replace(" Hz", string.Empty).Replace(" kHz", "k"), AxisFontSize, AxisBrush)).ToList();
        var each = Math.Max(1, (int)Math.Ceiling((labels.Max(l => l.Width) + 8) / width));
        for (var i = 0; i < rows.Count; i += each)
        {
            var at = area.Left + (i + 0.5) * width - labels[i].Width / 2;
            context.DrawText(labels[i], new Point(Math.Clamp(at, 0, Math.Max(0, Bounds.Width - labels[i].Width)), area.Bottom + 6));
        }
    }

    private void DrawReadout(DrawingContext context, BandRow row, Point pointer, Rect area)
    {
        var label = Layout($"{row.Name}   mean {row.Mean}   highest {row.Highest}", LabelFontSize, TextBrush);
        DrawChip(context, label, ChipFor(label, new Point(pointer.X - label.Width / 2 - 6, area.Top + 4), area));
    }

    private int IndexAt(double x, int count) => Math.Clamp((int)((x - _area.Left) / _area.Width * count), 0, count - 1);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RowsProperty || change.Property == BoundsProperty) { ForgetPointer(); }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var at = e.GetPosition(this);
        if (Rows is { Count: > 0 } rows && _area.Width > 0 && at.X >= _area.Left && at.X <= _area.Right) { SetCurrentValue(SelectedProperty, rows[IndexAt(at.X, rows.Count)]); }
    }
}
