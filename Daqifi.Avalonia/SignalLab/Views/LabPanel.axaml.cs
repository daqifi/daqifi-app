using Avalonia;

namespace Daqifi.SignalLab.Views;

/// <summary>The signal lab below the live graph.</summary>
public partial class LabPanel : DockedPanel
{
    /// <summary>
    /// A narrower panel shows icons only in its header, has the Beta mark in its corner, or shows no numbers.
    /// The state signal-lab-look of the HeadlessBench checks the header at each of these widths.
    /// </summary>
    public const double WidthForNames = 680;
    public const double WidthForBeta = 770;
    public const double WidthForReadouts = 1100;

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
        Classes.Set("tight", Bounds.Width < WidthForBeta);
        Readouts.IsVisible = Bounds.Width >= WidthForReadouts;
        SignalBox.MaxWidth = RoomForName(Bounds.Width, WidthForNames, WidthForBeta, WidthForReadouts);
    }
}
