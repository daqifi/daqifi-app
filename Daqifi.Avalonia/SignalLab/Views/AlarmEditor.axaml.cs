using Avalonia.Controls;
using Avalonia.Input;

namespace Daqifi.SignalLab.Views;

/// <summary>The form for one alarm.</summary>
public partial class AlarmEditor : UserControl
{
    public AlarmEditor() => InitializeComponent();

    public void FocusLevel() => LevelBox.Focus();

    /// <summary>Enter in a box saves. In a flyout with a window of its own, <c>IsDefault</c> of the button does not get the key.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Enter || e.Source is not TextBox || DataContext is not AlarmsViewModel alarms) { return; }
        e.Handled = true;
        if (alarms.SaveCommand.CanExecute(null)) { alarms.SaveCommand.Execute(null); }
    }
}
