using Avalonia;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>Keeps and exports the capture that shows, with the list of the kept ones.</summary>
public partial class KeptCapturesView : UserControl
{
    public KeptCapturesView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        (DataContext as KeptCapturesViewModel)?.LoadCommand.Execute(null);
    }
}
