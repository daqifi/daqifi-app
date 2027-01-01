using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// What the plots of the lab share: the colours, the text, the labels over a curve, and the pointer. A
/// plot draws a finished result and computes nothing.
/// </summary>
public abstract class LabPlot : Control
{
    public static readonly StyledProperty<IBrush?> TraceProperty = AvaloniaProperty.Register<LabPlot, IBrush?>(nameof(Trace));
    public static readonly StyledProperty<string> UnitProperty = AvaloniaProperty.Register<LabPlot, string>(nameof(Unit), string.Empty);
    public static readonly StyledProperty<IBrush?> TextProperty = AvaloniaProperty.Register<LabPlot, IBrush?>(nameof(Text), Brushes.White);
    public static readonly StyledProperty<IBrush?> AxisTextProperty = AvaloniaProperty.Register<LabPlot, IBrush?>(nameof(AxisText), Brushes.Gray);
    public static readonly StyledProperty<IBrush?> GridProperty = AvaloniaProperty.Register<LabPlot, IBrush?>(nameof(Grid), Brushes.DimGray);
    public static readonly StyledProperty<IBrush?> ChipProperty = AvaloniaProperty.Register<LabPlot, IBrush?>(nameof(Chip), Brushes.Black);
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = AvaloniaProperty.Register<LabPlot, FontFamily>(nameof(FontFamily), FontFamily.Default);

    protected const double TopMargin = 12;
    protected const double RightMargin = 20;
    protected const double BottomMargin = 22;
    protected const double AxisFontSize = 10;
    protected const double LabelFontSize = 11;

    private readonly Dictionary<(string, double, IBrush), FormattedText> _texts = [];

    static LabPlot()
    {
        AffectsRender<LabPlot>(TraceProperty, UnitProperty, TextProperty, AxisTextProperty, GridProperty, ChipProperty, FontFamilyProperty);
        ClipToBoundsProperty.OverrideDefaultValue<LabPlot>(true);
    }

    /// <summary>The colour of the channel.</summary>
    public IBrush? Trace { get => GetValue(TraceProperty); set => SetValue(TraceProperty, value); }

    public string Unit { get => GetValue(UnitProperty); set => SetValue(UnitProperty, value); }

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

    /// <summary>Where the pointer or the finger is, or null.</summary>
    protected internal Point? Pointer { get; private set; }

    protected Color TraceColor => (Trace as ISolidColorBrush)?.Color ?? Colors.DeepSkyBlue;

    protected IBrush AxisBrush => AxisText ?? Brushes.Gray;

    protected IBrush TextBrush => Text ?? Brushes.White;

    protected static double NowSeconds => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public sealed override void Render(DrawingContext context)
    {
        var start = Stopwatch.GetTimestamp();
        // A fill of the whole control, so the pointer is seen between the lines too.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        Draw(context);
        LastRenderMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        RenderCount++;
    }

    protected abstract void Draw(DrawingContext context);

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        // A finger that began elsewhere, for example in a list over the plot, asks for nothing here.
        if (e.Pointer.Type == PointerType.Touch && e.Pointer.Captured != this) { return; }
        MovePointer(e.GetPosition(this));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        // A finger has no hover: a touch shows the readout.
        MovePointer(e.GetPosition(this));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        MovePointer(null);
    }

    /// <summary>Removes the readout. After a touch it stays, but it says nothing true once the picture is another one.</summary>
    internal void ForgetPointer() => MovePointer(null);

    private void MovePointer(Point? to)
    {
        Pointer = to;
        InvalidateVisual();
    }

    /// <summary>The laid-out text. Most labels are the same from frame to frame, and a layout costs more than the draw.</summary>
    protected FormattedText Layout(string text, double size, IBrush brush)
    {
        if (_texts.Count > 300) { _texts.Clear(); }
        if (!_texts.TryGetValue((text, size, brush), out var layout))
        {
            layout = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily), size, brush);
            _texts[(text, size, brush)] = layout;
        }

        return layout;
    }

    /// <summary>The place of a label with its upper left corner at <paramref name="corner"/>, moved to stay in <paramref name="area"/>.</summary>
    protected static Rect ChipFor(FormattedText label, Point corner, Rect area)
    {
        var size = new Size(label.Width + 12, label.Height + 5);
        return new Rect(
            Math.Clamp(corner.X, area.Left, Math.Max(area.Left, area.Right - size.Width)),
            Math.Max(0, corner.Y), size.Width, size.Height);
    }

    protected void DrawChip(DrawingContext context, FormattedText label, Rect chip)
    {
        using (context.PushOpacity(0.88)) { context.DrawRectangle(Chip, new Pen(Grid), chip, 3, 3); }
        context.DrawText(label, new Point(chip.X + 6, chip.Y + 2.5));
    }

    /// <summary>One line of the grid with its number to the left of <paramref name="area"/>.</summary>
    protected void DrawValueLine(DrawingContext context, Rect area, double at, string name, bool withLine)
    {
        var y = Math.Round(at) + 0.5;
        if (withLine) { context.DrawLine(GridPen, new Point(area.Left, y), new Point(area.Right, y)); }
        var label = Layout(name, AxisFontSize, AxisBrush);
        context.DrawText(label, new Point(area.Left - 8 - label.Width, Math.Clamp(y - label.Height / 2, 0, Math.Max(0, Bounds.Height - label.Height))));
    }

    /// <summary>
    /// The lines that go down, with their names below <paramref name="area"/>. A name that has no room is left out.
    /// </summary>
    protected void DrawPlaces(DrawingContext context, Rect area, IEnumerable<(double X, string Name, bool IsStrong)> places)
    {
        context.DrawLine(new Pen(Grid), new Point(area.Left, area.Bottom + 0.5), new Point(area.Right, area.Bottom + 0.5));
        var free = double.NegativeInfinity;
        foreach (var (at, name, isStrong) in places)
        {
            var x = Math.Round(at) + 0.5;
            if (x > area.Left + 1) { context.DrawLine(isStrong ? new Pen(Grid) : GridPen, new Point(x, area.Top), new Point(x, area.Bottom)); }
            var label = Layout(name, AxisFontSize, AxisBrush);
            var left = Math.Clamp(x - label.Width / 2, 0, Math.Max(0, Bounds.Width - label.Width - 4));
            if (left < free) { continue; }
            context.DrawText(label, new Point(left, area.Bottom + 6));
            free = left + label.Width + 10;
        }
    }

    /// <summary>The line of another recording that the user compares with.</summary>
    protected Pen EarlierPen => new(AxisBrush, 1.2, new DashStyle([3, 2], 0));

    /// <summary>A line through the points. It begins again at each start, and a point alone is a dot.</summary>
    protected static void DrawLine(DrawingContext context, Pen pen, IEnumerable<(Point At, bool IsStart)> points)
    {
        var line = new StreamGeometry();
        using (var path = line.Open())
        {
            var (isOpen, length, last) = (false, 0, default(Point));
            foreach (var (at, isStart) in points)
            {
                if (isOpen && !isStart) { path.LineTo(at); }
                else
                {
                    End();
                    path.BeginFigure(at, isFilled: false);
                    (isOpen, length) = (true, 0);
                }

                length++;
                last = at;
            }

            End();

            void End()
            {
                if (!isOpen) { return; }
                if (length == 1) { path.LineTo(last + new Vector(2, 0)); }
                path.EndFigure(isClosed: false);
            }
        }

        context.DrawGeometry(null, pen, line);
    }

    /// <summary>The colour of the channel, from <paramref name="top"/> to almost nothing at the bottom.</summary>
    protected IBrush FadingFill(Rect area, byte top, byte bottom)
    {
        var color = TraceColor;
        return new ImmutableLinearGradientBrush(
            [new ImmutableGradientStop(0, Color.FromArgb(top, color.R, color.G, color.B)), new ImmutableGradientStop(1, Color.FromArgb(bottom, color.R, color.G, color.B))],
            startPoint: new RelativePoint(0, area.Top, RelativeUnit.Absolute),
            endPoint: new RelativePoint(0, area.Bottom, RelativeUnit.Absolute));
    }

    private Pen GridPen => new(Grid, 1, new DashStyle([2, 4], 0));
}
