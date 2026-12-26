using System.ComponentModel;
using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The alarms in the legend of the live graph, with their editor in a flyout.</summary>
public partial class AlarmsView : UserControl
{
    private AlarmsViewModel? _alarms;

    public AlarmsView()
    {
        InitializeComponent();
        // Also a click beside the flyout closes the editor.
        Editor.Closed += (_, _) => { if (_alarms is not null) { _alarms.IsEditorOpen = false; } };
    }

    private Flyout Editor => (Flyout)Resources["Editor"]!;

    /// <summary>The form while it shows. For the bench.</summary>
    public Control? OpenEditor => Editor.IsOpen ? Editor.Content as Control : null;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_alarms is not null) { _alarms.PropertyChanged -= OnAlarmsChanged; }
        _alarms = DataContext as AlarmsViewModel;
        if (_alarms is not null) { _alarms.PropertyChanged += OnAlarmsChanged; }
    }

    private void OnAlarmsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AlarmsViewModel.IsEditorOpen)) { return; }
        if (_alarms is not { IsEditorOpen: true })
        {
            Editor.Hide();
            return;
        }

        if (!IsEffectivelyVisible) { return; }
        Editor.ShowAt(AddButton);
        EditorForm.FocusLevel();
    }
}
