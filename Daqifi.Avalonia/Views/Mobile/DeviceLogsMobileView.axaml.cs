// Projected by portomatic from Daqifi.Desktop.View.DeviceLogsView over shared VM Daqifi.Desktop.ViewModels.DeviceLogsViewModel.
//
// SKELETON code-behind for a projected mobile view. The binding contract
// it reproduces is fixed by the projection spec; layout is authored by the
// apply loop from the mobile dialect brief.
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Daqifi.Desktop.View;

namespace Daqifi.Avalonia.Views.Mobile;

public partial class DeviceLogsMobileView : UserControl
{
    public DeviceLogsMobileView()
    {
        InitializeComponent();
        // Refreshes a list that went stale while hidden when it comes back into view (#780).
        DeviceLogsVisibility.Track(this);
        // Each question starts at its first line, not where the user scrolled the one before (#1286).
        DeleteQuestion.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) { DeleteQuestionScroll.Offset = default; }
        };
    }
}
