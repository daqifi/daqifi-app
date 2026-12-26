using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The signal lab below the live graph.</summary>
public partial class LabPanel : UserControl
{
    /// <summary>The least height of the panel, and what it leaves for the graph above it.</summary>
    private const double LeastHeight = 150;
    private const double LeastGraphHeight = 140;

    /// <summary>A narrower panel shows icons only in its header, or no numbers there.</summary>
    private const double WidthForNames = 620;
    private const double WidthForReadouts = 900;

    private double _wantedHeight = 280;

    public LabPanel()
    {
        InitializeComponent();
        LabPoll.Attach(this);
        TopEdge.DragDelta += (_, e) =>
        {
            _wantedHeight = Math.Clamp(Bounds.Height - e.Vector.Y, LeastHeight, Math.Max(LeastHeight, Room()));
            InvalidateMeasure();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        Classes.Set("compact", Bounds.Width < WidthForNames);
        Readouts.IsVisible = Bounds.Width >= WidthForReadouts;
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
}
