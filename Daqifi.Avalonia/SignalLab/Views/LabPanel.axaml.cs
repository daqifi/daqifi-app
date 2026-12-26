using Avalonia;

namespace Daqifi.SignalLab.Views;

/// <summary>The signal lab below the live graph.</summary>
public partial class LabPanel : DockedPanel
{
    /// <summary>A narrower panel shows icons only in its header, or no numbers there.</summary>
    private const double WidthForNames = 680;
    private const double WidthForReadouts = 1000;

    public LabPanel()
    {
        InitializeComponent();
        LabPoll.Attach(this);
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
