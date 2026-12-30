using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The times that a recorded signal was past a limit.</summary>
public partial class LimitsView : UserControl
{
    private const double SideWidth = 290;
    private const double WidthForSide = 520;

    /// <summary>A phone in portrait. The limit at the side of the table left 34 px for the level.</summary>
    private const double WidthOfPhone = 420;

    /// <summary>With less for the choice and the two boxes, the choice has a row of its own. For the normal text size.</summary>
    private const double WidthForOneRow = 236;

    /// <summary>What a sum needs, such as "9.0000 ms". For the normal text size.</summary>
    private const double WidthOfSum = 63;

    private const double NormalFontSize = 12;

    public LimitsView()
    {
        InitializeComponent();
        LevelBox.PropertyChanged += (_, change) => { if (change.Property == FontSizeProperty) { Place(); } };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) { Place(); }
    }

    private void Place()
    {
        var isPhone = Classes.Contains("touch");
        var isHigh = Bounds.Width < WidthForSide && (Bounds.Height > 220 || (isPhone && Bounds.Width < WidthOfPhone));
        DockPanel.SetDock(Side, isHigh ? Dock.Top : Dock.Left);
        Side.BorderThickness = isHigh ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        Side.Width = isHigh ? double.NaN : Math.Min(SideWidth, Bounds.Width * 0.55);
        // The user can make the text of the phone larger.
        var textScale = LevelBox.FontSize / NormalFontSize;
        var room = (isHigh ? Bounds.Width : Side.Width) - 32;
        Sums.Columns = isHigh && (!isPhone || room / 4 >= WidthOfSum * textScale) ? 4 : 2;
        // Above the keyboard there is room for the boxes and some rows.
        SumsPlace.IsVisible = !isPhone || !isHigh || Bounds.Height > 220;
        var isOneRow = !isPhone || room >= WidthForOneRow * textScale;
        Grid.SetColumnSpan(When, isOneRow ? 1 : 3);
        Grid.SetRow(LevelPart, isOneRow ? 0 : 1);
        Grid.SetRow(HysteresisPart, isOneRow ? 0 : 1);
        LevelPart.Margin = HysteresisPart.Margin = new Thickness(0, isOneRow ? 0 : 8, 0, 0);
        Classes.Set("wide", Bounds.Width > 2.6 * SideWidth);
    }
}
