using Avalonia;

namespace Daqifi.SignalLab.Views;

/// <summary>The signal lab below the plot of a recording.</summary>
public partial class RecordedLabPanel : DockedPanel
{
    /// <summary>A new tool needs more room in all of them. The state signal-lab-look of the HeadlessBench checks the header at each of these widths.</summary>
    public const double WidthForNames = 1019;
    public const double WidthForBeta = 1129;
    public const double WidthForReadouts = 1299;

    /// <summary>The spectrum has more numbers, and the number of samples stays the longest.</summary>
    public const double WidthForLevels = 1444;
    public const double WidthForBin = 1589;

    public RecordedLabPanel()
    {
        InitializeComponent();
        DragFrom(TopEdge);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        var isCompact = Bounds.Width < WidthForNames;
        Classes.Set("compact", isCompact);
        Classes.Set("tight", Bounds.Width < WidthForBeta);
        // A small panel has no place for this button, so its list goes to the settings.
        KeptButton.IsVisible = !isCompact;
        KeptInSettings.IsVisible = isCompact;
        Readouts.IsVisible = Bounds.Width >= WidthForReadouts;
        Levels.IsVisible = Bounds.Width >= WidthForLevels;
        Bin.IsVisible = Bounds.Width >= WidthForBin;
        SignalBox.MaxWidth = RoomForName(Bounds.Width, WidthForNames, WidthForBeta, WidthForReadouts, WidthForLevels, WidthForBin);
    }
}
