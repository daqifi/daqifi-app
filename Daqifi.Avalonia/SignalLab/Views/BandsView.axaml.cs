using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The levels of a recorded signal in bands of frequencies.</summary>
public partial class BandsView : UserControl
{
    private const double TableWidth = 290;

    public BandsView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) { LevelsLayout.Place(Bounds.Size, Table, TableWidth, Pictures, TrendTitle, Trend); }
    }
}
