using Avalonia.Controls;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>The card of a <see cref="FileTypeChoiceViewModel"/>, over the whole pane.</summary>
public partial class FileTypeChoice : UserControl
{
    public FileTypeChoice()
    {
        InitializeComponent();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) { CardScroll.Offset = default; }
        };
    }
}
