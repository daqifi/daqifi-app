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

    /// <summary>What a sum needs, such as "9.0000 ms", with its margin. For the normal text size.</summary>
    private const double WidthOfSum = 70;

    /// <summary>The titles of the table with their margins. For the normal text size.</summary>
    private const double HeightOfTitles = 30;

    /// <summary>A row of the table on the phone.</summary>
    private const double HeightOfRow = 44;

    /// <summary>A box with its title. For the normal text size.</summary>
    private const double HeightOfBox = 52;

    /// <summary>Above and below what the user sets.</summary>
    private const double HeightOfPadding = 15;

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
        var isOneRow = !isPhone || room >= WidthForOneRow * textScale;
        Grid.SetColumnSpan(When, isOneRow ? 1 : 3);
        Grid.SetRow(LevelPart, isOneRow ? 0 : 1);
        Grid.SetRow(HysteresisPart, isOneRow ? 0 : 1);
        LevelPart.Margin = HysteresisPart.Margin = new Thickness(0, isOneRow ? 0 : 8, 0, 0);
        // One row of the table always has room, and two if the boxes fit then. The rest above it scrolls.
        var roomForOne = Bounds.Height - (HeightOfTitles * textScale) - HeightOfRow;
        var boxes = HeightOfPadding + (HeightOfBox * textScale * (isOneRow ? 1 : 2));
        Side.MaxHeight = !isPhone || !isHigh ? double.PositiveInfinity
            : roomForOne - HeightOfRow >= boxes ? roomForOne - HeightOfRow
            : Math.Max(0, roomForOne);
        Classes.Set("wide", Bounds.Width > 2.6 * SideWidth);
    }
}
