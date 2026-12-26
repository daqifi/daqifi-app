using Avalonia;

namespace Daqifi.SignalLab.Views;

/// <summary>The signal lab below the plot of a recording.</summary>
public partial class RecordedLabPanel : DockedPanel
{
    private const double WidthForNames = 700;
    private const double WidthForReadouts = 900;

    public RecordedLabPanel()
    {
        InitializeComponent();
        DragFrom(TopEdge);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        Classes.Set("compact", Bounds.Width < WidthForNames);
        Readouts.IsVisible = Bounds.Width >= WidthForReadouts;
    }
}
