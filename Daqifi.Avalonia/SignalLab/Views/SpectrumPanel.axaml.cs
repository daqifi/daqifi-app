using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Daqifi.SignalLab.Views;

/// <summary>The spectrum of one live channel, below the live graph.</summary>
public partial class SpectrumPanel : UserControl
{
    /// <summary>The time between two looks for a new frame. The worker makes at most 20 in a second.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(33);

    /// <summary>The least height of the panel, and what it leaves for the graph above it.</summary>
    private const double LeastHeight = 150;
    private const double LeastGraphHeight = 140;

    /// <summary>A narrower panel shows no list of peaks: they have labels on the curve too.</summary>
    private const double WidthForPeakList = 620;
    private const double WidthForReadouts = 700;

    private readonly DispatcherTimer _timer;
    private double _wantedHeight = 280;

    public SpectrumPanel()
    {
        InitializeComponent();
        _timer = new DispatcherTimer(PollInterval, DispatcherPriority.Background, (_, _) => (DataContext as SignalLabViewModel)?.Refresh());
        _timer.Stop();
        TopEdge.DragDelta += (_, e) =>
        {
            _wantedHeight = Math.Clamp(Bounds.Height - e.Vector.Y, LeastHeight, Math.Max(LeastHeight, Room()));
            InvalidateMeasure();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) { RunWhileShown(); }
        if (change.Property == BoundsProperty)
        {
            PeakList.MaxWidth = Bounds.Width < WidthForPeakList ? 0 : double.PositiveInfinity;
            Readouts.MaxWidth = Bounds.Width < WidthForReadouts ? 0 : double.PositiveInfinity;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RunWhileShown();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
    }

    // The parent row has no height of its own, so the panel says how high it is: what the user chose,
    // or less in a small window, so the graph always keeps some room.
    protected override Size MeasureOverride(Size availableSize)
    {
        var height = Math.Clamp(_wantedHeight, LeastHeight, Math.Max(LeastHeight, Room()));
        base.MeasureOverride(new Size(availableSize.Width, height));
        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, height);
    }

    private double Room() => (Parent as Control)?.Bounds.Height is > 0 and var height ? height - LeastGraphHeight : _wantedHeight;

    private void RunWhileShown()
    {
        if (IsVisible && TopLevel.GetTopLevel(this) is not null) { _timer.Start(); }
        else { _timer.Stop(); }
    }
}
