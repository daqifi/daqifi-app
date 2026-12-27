using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The times that a recorded signal was past a limit.</summary>
public partial class LimitsView : UserControl
{
    private const double SideWidth = 290;
    private const double WidthForSide = 520;

    public LimitsView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        var isHigh = Bounds.Width < WidthForSide && Bounds.Height > 220;
        DockPanel.SetDock(Side, isHigh ? Dock.Top : Dock.Left);
        Side.BorderThickness = isHigh ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        Side.Width = isHigh ? double.NaN : Math.Min(SideWidth, Bounds.Width * 0.55);
        Sums.Columns = isHigh ? 4 : 2;
        Classes.Set("wide", Bounds.Width > 2.6 * SideWidth);
    }
}
