using Avalonia;

namespace Daqifi.SignalLab.Views;

/// <summary>The signal lab below the plot of a recording.</summary>
public partial class RecordedLabPanel : DockedPanel
{
    private const double WidthForNames = 760;
    private const double WidthForReadouts = 940;

    /// <summary>The spectrum has more numbers, and the number of samples stays the longest.</summary>
    private const double WidthForLevels = 1150;
    private const double WidthForBin = 1300;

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
        // A small panel has no place for this button, so its list goes to the settings.
        KeptButton.IsVisible = !isCompact;
        KeptInSettings.IsVisible = isCompact;
        Readouts.IsVisible = Bounds.Width >= WidthForReadouts;
        Levels.IsVisible = Bounds.Width >= WidthForLevels;
        Bin.IsVisible = Bounds.Width >= WidthForBin;
    }
}
