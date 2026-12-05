using Avalonia;
using Avalonia.Controls;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.View;

/// <summary>
/// Tells a view's <see cref="DeviceLogsViewModel"/> whether the user can see the file list, so a
/// list that went stale while hidden is refreshed when it comes back into view (#780).
/// </summary>
/// <remarks>
/// Shared by the desktop <c>DeviceLogsView</c> and the mobile <c>DeviceLogsMobileView</c>. Both
/// heads hide the list in two ways: by detaching it (the desktop nav <c>TabControl</c> builds only
/// the selected tab) and by setting <c>IsVisible</c> on it or on an ancestor (the DEVICE LOGS
/// segment on desktop, the Storage pivot and the shell's pane switch on mobile). So "visible" is
/// attached AND effectively visible.
/// </remarks>
internal sealed class DeviceLogsVisibility
{
    private readonly Control _view;
    private bool _attached;
    private DeviceLogsViewModel? _reportedTo;

    private DeviceLogsVisibility(Control view)
    {
        _view = view;
        view.AttachedToVisualTree += (_, _) => { _attached = true; Report(); };
        view.DetachedFromVisualTree += (_, _) => { _attached = false; Report(); };
        view.IsEffectivelyVisibleChanged += (_, _) => Report();
        view.DataContextChanged += (_, _) => Report();
    }

    /// <summary>Starts reporting <paramref name="view"/>'s visibility to its data context.</summary>
    public static void Track(Control view) => _ = new DeviceLogsVisibility(view);

    private void Report()
    {
        var vm = _view.DataContext as DeviceLogsViewModel;
        if (!ReferenceEquals(vm, _reportedTo))
        {
            // A view model this view no longer shows is no longer visible through it.
            _reportedTo?.SetViewVisible(false);
            _reportedTo = vm;
        }

        vm?.SetViewVisible(_attached && _view.IsEffectivelyVisible);
    }
}
