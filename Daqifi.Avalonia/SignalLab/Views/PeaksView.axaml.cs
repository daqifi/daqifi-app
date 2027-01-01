using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The peaks of a recorded signal over time.</summary>
public partial class PeaksView : UserControl
{
    private const double TableWidth = 340;

    public PeaksView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) { LevelsLayout.Place(Bounds.Size, Table, TableWidth, Pictures, TrendTitle, Trend); }
    }
}
