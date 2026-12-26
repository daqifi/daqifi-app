using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OxyPlot.Avalonia;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Draws a line over a plot at the place that the lab shows a detail of. As <see cref="CursorOverlay"/>, it is no
/// part of the plot, so a step to the next place does not draw the plot again.
/// </summary>
public sealed class PlotMarker : Control
{
    public static readonly StyledProperty<PlotView?> PlotProperty = AvaloniaProperty.Register<PlotMarker, PlotView?>(nameof(Plot));
    public static readonly StyledProperty<double> AtProperty = AvaloniaProperty.Register<PlotMarker, double>(nameof(At), double.NaN);
    public static readonly StyledProperty<IBrush?> LineProperty = AvaloniaProperty.Register<PlotMarker, IBrush?>(nameof(Line), Brushes.White);

    private OxyCursorSurface? _surface;

    static PlotMarker()
    {
        AffectsRender<PlotMarker>(AtProperty, LineProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<PlotMarker>(false);
        ClipToBoundsProperty.OverrideDefaultValue<PlotMarker>(true);
    }

    public PlotView? Plot { get => GetValue(PlotProperty); set => SetValue(PlotProperty, value); }

    /// <summary>The place on the time axis of the plot. NaN draws nothing.</summary>
    public double At { get => GetValue(AtProperty); set => SetValue(AtProperty, value); }

    public IBrush? Line { get => GetValue(LineProperty); set => SetValue(LineProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (_surface is not { Area: { Width: > 0 } area, Range: var (from, to) } || !(At >= from && At <= to) || to <= from) { return; }
        var x = Math.Round(area.Left + area.Width * (At - from) / (to - from)) + 0.5;
        context.DrawLine(new Pen(Line, 1, new DashStyle([4, 3], 0)), new Point(x, area.Top), new Point(x, area.Bottom));
        // The line alone is hard to find in a dense signal.
        var tip = new StreamGeometry();
        using (var drawing = tip.Open())
        {
            drawing.BeginFigure(new Point(x - 5, area.Top), isFilled: true);
            drawing.LineTo(new Point(x + 5, area.Top));
            drawing.LineTo(new Point(x, area.Top + 7));
            drawing.EndFigure(isClosed: true);
        }

        context.DrawGeometry(Line, null, tip);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PlotProperty) { Connect(); }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Connect();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Disconnect();
    }

    private void Connect()
    {
        Disconnect();
        if (TopLevel.GetTopLevel(this) is null || Plot is null) { return; }
        _surface = new OxyCursorSurface(Plot);
        _surface.PictureChanged += InvalidateVisual;
        InvalidateVisual();
    }

    private void Disconnect()
    {
        if (_surface is null) { return; }
        _surface.PictureChanged -= InvalidateVisual;
        _surface.Dispose();
        _surface = null;
    }
}
