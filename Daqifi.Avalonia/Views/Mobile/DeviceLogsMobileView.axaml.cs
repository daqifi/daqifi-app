// Projected by portomatic from Daqifi.Desktop.View.DeviceLogsView over shared VM Daqifi.Desktop.ViewModels.DeviceLogsViewModel.
//
// SKELETON code-behind for a projected mobile view. The binding contract
// it reproduces is fixed by the projection spec; layout is authored by the
// apply loop from the mobile dialect brief.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Daqifi.Desktop.View;

namespace Daqifi.Avalonia.Views.Mobile;

public partial class DeviceLogsMobileView : UserControl
{
    /// <summary>
    /// Raised, bubbling, by the no-device empty state's "Connect a device" button (#819). The connect
    /// controls are on the Live Graph home, which this view cannot reach: <see cref="MobileMainView"/>
    /// handles the event and shows that tab.
    /// </summary>
    public static readonly RoutedEvent<RoutedEventArgs> ConnectDeviceRequestedEvent =
        RoutedEvent.Register<DeviceLogsMobileView, RoutedEventArgs>(
            "ConnectDeviceRequested", RoutingStrategies.Bubble);

    public DeviceLogsMobileView()
    {
        InitializeComponent();
        // Refreshes a list that went stale while hidden when it comes back into view (#780).
        DeviceLogsVisibility.Track(this);
    }

    private void OnConnectDevice(object? sender, RoutedEventArgs e) =>
        RaiseEvent(new RoutedEventArgs(ConnectDeviceRequestedEvent));
}
