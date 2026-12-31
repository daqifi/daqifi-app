using Avalonia.Controls;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>The card of a <see cref="SpreadsheetChoiceViewModel"/>, over the whole pane.</summary>
public partial class SpreadsheetChoice : UserControl
{
    public SpreadsheetChoice()
    {
        InitializeComponent();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) { CardScroll.Offset = default; }
        };
    }
}
