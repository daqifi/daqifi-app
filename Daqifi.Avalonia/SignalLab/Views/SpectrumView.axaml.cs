using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The spectrum of one signal.</summary>
public partial class SpectrumView : UserControl
{
    /// <summary>A narrower view shows no list of peaks: they have labels on the curve too.</summary>
    private const double WidthForPeakList = 620;

    public SpectrumView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        PeakList.IsVisible = Bounds.Width >= WidthForPeakList;
        HintBelow.IsVisible = !PeakList.IsVisible;
    }
}
