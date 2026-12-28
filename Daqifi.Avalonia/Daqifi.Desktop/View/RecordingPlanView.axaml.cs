using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.View;

public partial class RecordingPlanView : UserControl
{
    private RecordingPlan? _plan;

    public RecordingPlanView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // A flyout can take the data context away before the view leaves the tree.
        if (DataContext is RecordingPlan plan) { _plan = plan; }
    }

    /// <summary>Enter is the same as a click beside the flyout: the user is done.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Enter || e.Source is not TextBox || this.FindLogicalAncestorOfType<Popup>() is not { } popup) { return; }
        popup.IsOpen = false;
        e.Handled = true;
    }

    /// <summary>The flyout closed.</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _plan?.Apply();
    }
}
