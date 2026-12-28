using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.View;

/// <summary>
/// Interaction logic for ConnectionDialog.xaml
/// </summary>
public partial class ConnectionDialog : Window
{
    private ConnectionDialogViewModel? _subscribedViewModel;

    public ConnectionDialog()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        // Tunnel, not the bubbling KeyDown attribute that Escape uses: a list handles Enter itself on
        // the way back up, so a bubbling handler never sees it.
        AddHandler(KeyDownEvent, Window_EnterKeyDown, RoutingStrategies.Tunnel);
    }

    // WPF's DependencyPropertyChangedEventArgs (with NewValue) → Avalonia's plain EventHandler;
    // the new value is read from DataContext directly.
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.CloseRequested -= OnCloseRequested;
            _subscribedViewModel = null;
        }

        if (DataContext is ConnectionDialogViewModel viewModel)
        {
            _subscribedViewModel = viewModel;
            viewModel.CloseRequested += OnCloseRequested;
        }
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        // Marshal to the UI thread — connect commands complete on a worker thread.
        Dispatcher.UIThread.Post(() =>
        {
            if (IsLoaded) { Close(); }
        });
    }

    // Wired to the Window Closing event (WPF MetroWindow_Closing; Avalonia passes
    // WindowClosingEventArgs, a CancelEventArgs subtype).
    private void MetroWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.CloseRequested -= OnCloseRequested;
            _subscribedViewModel = null;
        }

        if (DataContext is ConnectionDialogViewModel vm)
        {
            vm.Close();
        }
    }

    // Escape closes the dialog, as its close button does — except while one of its commands is
    // running (see ConnectionDialogViewModel.IsCommandRunning for why).
    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is ConnectionDialogViewModel { IsCommandRunning: true }) { return; }

        e.Handled = true;
        Close();
    }

    // A double-click on a discovered device connects to it, through the same command as the
    // Connect button below the list.
    private void DeviceList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not ListBox list) { return; }

        // The row that was double-clicked, not the selection: the list is multi-select, where each
        // click toggles a row, so the second click of the double-click can just have deselected it.
        var device = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext;
        if (device == null) { return; }

        list.SelectedItem = device;
        e.Handled = true;
        TryExecute(ConnectCommandFor(list), new[] { device });
    }

    // Enter presses the Connect button of the tab that shows, wherever the focus is (#1306). Not
    // IsDefault on the buttons: a focused list row takes Enter before a default button does.
    private void Window_EnterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not ConnectionDialogViewModel vm) { return; }

        // Each tab has its own command, so a connect that runs does not stop the one of another tab.
        if (vm.IsCommandRunning)
        {
            e.Handled = true;
            return;
        }

        // A focused button keeps its own Enter.
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) != null) { return; }

        e.Handled = vm.SelectedTabIndex switch
        {
            ConnectionDialogViewModel.WiFiTabIndex => TryExecute(vm.ConnectCommand, vm.SelectedWiFiDevices),
            ConnectionDialogViewModel.ManualWiFiTabIndex => TryExecute(vm.ConnectManualWifiCommand, null),
            ConnectionDialogViewModel.UsbTabIndex => TryExecute(vm.ConnectSerialCommand, vm.SelectedSerialDevices),
            ConnectionDialogViewModel.ManualUsbTabIndex => TryExecute(vm.ConnectManualSerialCommand, null),
            // The Firmware tab: Enter must not lead to an update.
            _ => false,
        };
        FocusEmptyManualBox();
    }

    private void ManualConnect_Click(object? sender, RoutedEventArgs e) => FocusEmptyManualBox();

    // The user connects with an empty box: the view model says what to enter, and the cursor goes
    // into the box (#1317).
    private void FocusEmptyManualBox()
    {
        var box = (DataContext as ConnectionDialogViewModel)?.SelectedTabIndex switch
        {
            ConnectionDialogViewModel.ManualWiFiTabIndex => ManualIpBox,
            ConnectionDialogViewModel.ManualUsbTabIndex => ManualPortBox,
            _ => null,
        };
        if (box is not null && string.IsNullOrWhiteSpace(box.Text)) { box.Focus(); }
    }

    private ICommand? ConnectCommandFor(ListBox list) =>
        DataContext is not ConnectionDialogViewModel vm ? null
        : ReferenceEquals(list, SerialList) ? vm.ConnectSerialCommand
        : vm.ConnectCommand;

    // CanExecute first, as a button does: an async command refuses while it is already running, so a
    // second Enter during a connect does not start a second one.
    private static bool TryExecute(ICommand? command, object? parameter)
    {
        if (command?.CanExecute(parameter) != true) { return false; }

        command.Execute(parameter);
        return true;
    }
}
