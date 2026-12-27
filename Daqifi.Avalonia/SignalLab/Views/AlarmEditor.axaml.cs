using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The form for one alarm.</summary>
public partial class AlarmEditor : UserControl
{
    public AlarmEditor() => InitializeComponent();

    public void FocusLevel() => LevelBox.Focus();
}
