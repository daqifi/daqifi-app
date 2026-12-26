using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Threading;
using Daqifi.Desktop.Logger;
using OxyPlot;
using OxyPlot.Avalonia;

namespace Daqifi.SignalLab.Views;

/// <summary>A plot that can have cursors: where its picture is, and which time is at which place.</summary>
public interface ICursorSurface
{
    /// <summary>The part of the control that has the lines. Empty while there is no picture.</summary>
    Rect Area { get; }

    /// <summary>The times at the left and at the right of <see cref="Area"/>.</summary>
    (double From, double To) Range { get; }

    /// <summary>The picture is another one, or is at another place.</summary>
    event Action? PictureChanged;
}

/// <summary>
/// Draws two cursors over a plot, and lets the user drag them. Only the lines take the pointer: all other
/// gestures go through to the plot.
/// </summary>
/// <remarks>
/// It lies over the plot and is not a part of it. So a drag draws two lines and not the plot, which can
/// have a million points.
/// </remarks>
public sealed class CursorOverlay : Control, ICustomHitTest
{
    public static readonly StyledProperty<CursorsViewModel?> CursorsProperty = AvaloniaProperty.Register<CursorOverlay, CursorsViewModel?>(nameof(Cursors));
    public static readonly StyledProperty<Control?> PlotProperty = AvaloniaProperty.Register<CursorOverlay, Control?>(nameof(Plot));
    public static readonly StyledProperty<IBrush?> LineProperty = AvaloniaProperty.Register<CursorOverlay, IBrush?>(nameof(Line), Brushes.White);
    public static readonly StyledProperty<IBrush?> OnLineProperty = AvaloniaProperty.Register<CursorOverlay, IBrush?>(nameof(OnLine), Brushes.Black);
    public static readonly StyledProperty<FontFamily> FontFamilyProperty = AvaloniaProperty.Register<CursorOverlay, FontFamily>(nameof(FontFamily), FontFamily.Default);

    /// <summary>How near the pointer must be to a line. A finger is wide, so it is more than the line shows.</summary>
    private const double GrabDistance = 12;
    private const double FlagWidth = 18;
    private const double FlagHeight = 16;

    private ICursorSurface? _surface;
    private CursorsViewModel? _listened;
    private bool? _dragged;
    private bool _lastIsB;
    private bool _isQueued;

    static CursorOverlay()
    {
        AffectsRender<CursorOverlay>(LineProperty, OnLineProperty, FontFamilyProperty);
        FocusableProperty.OverrideDefaultValue<CursorOverlay>(true);
        ClipToBoundsProperty.OverrideDefaultValue<CursorOverlay>(true);
    }

    public CursorsViewModel? Cursors { get => GetValue(CursorsProperty); set => SetValue(CursorsProperty, value); }

    /// <summary>The plot below: a <see cref="PlotView"/>, or a control that is an <see cref="ICursorSurface"/>.</summary>
    public Control? Plot { get => GetValue(PlotProperty); set => SetValue(PlotProperty, value); }

    public IBrush? Line { get => GetValue(LineProperty); set => SetValue(LineProperty, value); }

    /// <summary>The colour of the letters on the lines.</summary>
    public IBrush? OnLine { get => GetValue(OnLineProperty); set => SetValue(OnLineProperty, value); }

    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }

    public bool HitTest(Point point) => _dragged is not null || LineAt(point) is not null;

    public override void Render(DrawingContext context)
    {
        if (!TryGetPlaces(out var area, out var a, out var b)) { return; }
        using var clip = context.PushClip(new Rect(area.Left - FlagWidth / 2, area.Top, area.Width + FlagWidth, area.Height));
        var (left, right) = (Math.Clamp(Math.Min(a, b), area.Left, area.Right), Math.Clamp(Math.Max(a, b), area.Left, area.Right));
        using (context.PushOpacity(0.07)) { context.FillRectangle(Line ?? Brushes.White, new Rect(left, area.Top, right - left, area.Height)); }
        if (IsIn(a, area)) { DrawCursor(context, area, a, "A"); }
        if (IsIn(b, area)) { DrawCursor(context, area, b, "B"); }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CursorsProperty || change.Property == PlotProperty) { Connect(); }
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

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || LineAt(e.GetPosition(this)) is not { } isB) { return; }
        _dragged = _lastIsB = isB;
        e.Pointer.Capture(this);
        // On the phone the page around the plot would scroll with the finger.
        e.PreventGestureRecognition();
        Focus();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Cursor ??= new Cursor(StandardCursorType.SizeWestEast);
        if (_dragged is not { } isB || _surface is not { } surface || surface.Area.Width <= 0) { return; }
        var (from, to) = surface.Range;
        var x = Math.Clamp(e.GetPosition(this).X, surface.Area.Left, surface.Area.Right);
        Cursors?.Move(isB, from + (to - from) * (x - surface.Area.Left) / surface.Area.Width);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragged = null;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragged = null;
    }

    /// <summary>The arrow keys move the cursor that the user had last, by one sample or by ten.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Left or Key.Right) || Cursors is not { IsOn: true } cursors) { return; }
        cursors.Step(_lastIsB, (e.Key == Key.Left ? -1 : 1) * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1));
        e.Handled = true;
    }

    private void Connect()
    {
        Disconnect();
        if (TopLevel.GetTopLevel(this) is null) { return; }
        _surface = Plot switch
        {
            ICursorSurface surface => surface,
            PlotView view => new OxyCursorSurface(view),
            _ => null,
        };
        if (_surface is not null) { _surface.PictureChanged += Queue; }
        _listened = Cursors;
        if (_listened is not null) { _listened.PropertyChanged += OnCursorsChanged; }
        Queue();
    }

    private void Disconnect()
    {
        if (_surface is not null) { _surface.PictureChanged -= Queue; }
        (_surface as IDisposable)?.Dispose();
        _surface = null;
        if (_listened is not null) { _listened.PropertyChanged -= OnCursorsChanged; }
        _listened = null;
    }

    private void OnCursorsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(CursorsViewModel.IsOn) or nameof(CursorsViewModel.A) or nameof(CursorsViewModel.B))) { return; }
        InvalidateVisual();
        Queue();
    }

    /// <summary>
    /// Measures after the pointer and the picture had their turn. A drag that moves faster than the numbers
    /// can follow moves the line all the same.
    /// </summary>
    private void Queue()
    {
        if (_isQueued) { return; }
        _isQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isQueued = false;
            if (_surface is not { } surface || Cursors is not { IsOn: true } cursors) { return; }
            var (from, to) = surface.Range;
            if (surface.Area.Width > 0 && to > from && double.IsNaN(cursors.A)) { cursors.Place(from, to); }
            cursors.Measure();
            InvalidateVisual();
        }, DispatcherPriority.Background);
    }

    private void DrawCursor(DrawingContext context, Rect area, double at, string letter)
    {
        var x = Math.Round(at) + 0.5;
        context.DrawLine(new Pen(Line, 1), new Point(x, area.Top), new Point(x, area.Bottom));
        var flag = new Rect(x - FlagWidth / 2, area.Top, FlagWidth, FlagHeight);
        context.DrawRectangle(Line, null, flag, 3, 3);
        var text = new FormattedText(letter, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily, weight: FontWeight.Bold), 10, OnLine);
        context.DrawText(text, new Point(flag.Center.X - text.Width / 2, flag.Center.Y - text.Height / 2));
    }

    /// <summary>The cursor under a point: false for A, true for B, null for none.</summary>
    private bool? LineAt(Point point)
    {
        if (!TryGetPlaces(out var area, out var a, out var b) || point.Y < area.Top || point.Y > area.Bottom) { return null; }
        var toA = IsIn(a, area) ? Math.Abs(point.X - a) : double.PositiveInfinity;
        var toB = IsIn(b, area) ? Math.Abs(point.X - b) : double.PositiveInfinity;
        if (Math.Min(toA, toB) > GrabDistance) { return null; }
        // When they lie on each other, the user can take each of them from its own side.
        return toA == toB ? point.X > b : toB < toA;
    }

    private bool TryGetPlaces(out Rect area, out double a, out double b)
    {
        (area, a, b) = (_surface?.Area ?? default, double.NaN, double.NaN);
        if (_surface is null || Cursors is not { IsOn: true } cursors || area.Width <= 0) { return false; }
        var (from, to) = _surface.Range;
        if (to <= from || double.IsNaN(cursors.A) || double.IsNaN(cursors.B)) { return false; }
        a = area.Left + area.Width * (cursors.A - from) / (to - from);
        b = area.Left + area.Width * (cursors.B - from) / (to - from);
        return true;
    }

    private static bool IsIn(double x, Rect area) => x >= area.Left - 0.5 && x <= area.Right + 0.5;

    /// <summary>An OxyPlot plot with a time axis at the bottom.</summary>
    private sealed class OxyCursorSurface : ICursorSurface, IDisposable
    {
        private readonly PlotView _view;
        private PlotModel? _model;

        public OxyCursorSurface(PlotView view)
        {
            _view = view;
            view.PropertyChanged += OnViewChanged;
            Listen();
        }

        public event Action? PictureChanged;

        public Rect Area => _model is { PlotArea: var area } && _view.IsEffectivelyVisible
            ? new Rect(area.Left, area.Top, Math.Max(0, area.Width), Math.Max(0, area.Height))
            : default;

        public (double From, double To) Range =>
            _model?.Axes.FirstOrDefault(axis => axis.Key == PlotModelFactory.TIME_AXIS_KEY) is { } axis ? (axis.ActualMinimum, axis.ActualMaximum) : default;

        public void Dispose()
        {
            _view.PropertyChanged -= OnViewChanged;
            StopListening();
        }

        private void OnViewChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == PlotView.ModelProperty) { Listen(); }
            if (e.Property == BoundsProperty || e.Property == PlotView.ModelProperty) { PictureChanged?.Invoke(); }
        }

        private void Listen()
        {
            StopListening();
            _model = _view.Model;
#pragma warning disable CS0618 // Obsolete in OxyPlot 2.2 but still raised after each update.
            if (_model is not null) { _model.Updated += OnUpdated; }
#pragma warning restore CS0618
        }

        private void StopListening()
        {
#pragma warning disable CS0618
            if (_model is not null) { _model.Updated -= OnUpdated; }
#pragma warning restore CS0618
        }

        private void OnUpdated(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() => PictureChanged?.Invoke(), DispatcherPriority.Background);
    }
}
