using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace Daqifi.SignalLab.Views;

/// <summary>The form for one alarm.</summary>
public partial class AlarmEditor : UserControl
{
    public AlarmEditor() => InitializeComponent();

    public void FocusLevel() => LevelBox.Focus();

    /// <summary>The room that a flyout needs around the form.</summary>
    private const double FlyoutEdge = 32;

    /// <summary>
    /// A flyout lets its content be higher than a phone on its side, and scrolls all of it. Then Save would be out of
    /// view. In a window of its own the flyout is as high as the form, so there is nothing to hold it to.
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        if (TopLevel.GetTopLevel(this) is { } top and not PopupRoot)
        {
            availableSize = availableSize.WithHeight(Math.Min(availableSize.Height, Math.Max(0, top.ClientSize.Height - FlyoutEdge)));
        }

        return base.MeasureOverride(availableSize);
    }

    /// <summary>Enter in a box saves. In a flyout with a window of its own, <c>IsDefault</c> of the button does not get the key.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Enter || e.Source is not TextBox || DataContext is not AlarmsViewModel alarms) { return; }
        e.Handled = true;
        if (alarms.SaveCommand.CanExecute(null)) { alarms.SaveCommand.Execute(null); }
    }
}
