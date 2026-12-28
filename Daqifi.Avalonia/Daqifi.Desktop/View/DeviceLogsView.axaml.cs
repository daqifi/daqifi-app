using Avalonia.Controls;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.View;

// WPF declares the UserControl base in the .xaml x:Class partial; Avalonia needs it in code-behind.
public partial class DeviceLogsView : UserControl
{
    public DeviceLogsView()
    {
        InitializeComponent();
        // Refreshes a list that went stale while hidden when it comes back into view (#780).
        ViewVisibility<DeviceLogsViewModel>.Track(this, static (vm, visible) => vm.SetViewVisible(visible));
    }
}