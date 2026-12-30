using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Daqifi.SignalLab.Views;

/// <summary>The limits of a test, and whether the recording passes it.</summary>
public partial class TestView : UserControl
{
    private const double SideWidth = 290;

    /// <summary>With less than this, the verdict is above the rows.</summary>
    private const double WidthForSide = 560;

    /// <summary>With less than this, what was measured is below the limit and not beside it.</summary>
    private const double WidthForOneLine = 520;

    public TestView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) { return; }
        var isOneColumn = Bounds.Width < WidthForSide;
        DockPanel.SetDock(Side, isOneColumn ? Dock.Top : Dock.Left);
        Side.BorderThickness = isOneColumn ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        Side.Width = isOneColumn ? double.NaN : SideWidth;
        Body.HorizontalAlignment = isOneColumn ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        Body.Width = isOneColumn ? double.NaN : Math.Min(Body.MaxWidth, Math.Max(0, Bounds.Width - SideWidth - Body.Margin.Left - Body.Margin.Right));
        Classes.Set("narrow", Bounds.Width - (isOneColumn ? 0 : SideWidth) < WidthForOneLine);
    }
}
