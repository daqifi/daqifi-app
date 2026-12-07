using System.Net;
using System.Reflection;
using System.Xml.Linq;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #772: the first connection on desktop. With one Nyquist on USB, the dialog opened on the
/// WiFi tab, the USB tab listed the device without selecting it, and Connect was enabled but did
/// nothing until a row was clicked. Now the dialog moves to the USB tab when only USB finds a device,
/// a list of one device has that device selected, and Connect is disabled while nothing is selected.
/// </summary>
/// <remarks>
/// In the <c>ConnectionManager</c> singleton collection because the view model's constructor
/// subscribes to that singleton and the discovery starts read its firmware gate. Both finder seams
/// are replaced by finders that report nothing, so nothing here opens a port or binds a socket.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public class ConnectionDialogFirstConnectTests
{
    #region USB tab
    [Fact]
    public void One_usb_device_is_selected_and_the_dialog_moves_to_the_usb_tab()
    {
        using var viewModel = CreateStartedViewModel();
        Assert.Equal(ConnectionDialogViewModel.WiFiTabIndex, viewModel.Value.SelectedTabIndex);

        RaiseSerialDiscovery(viewModel.Value, "COM-ONLY");

        var listed = Assert.Single(viewModel.Value.AvailableSerialDevices);
        Assert.Same(listed, Assert.Single(viewModel.Value.SelectedSerialDevices));
        Assert.Equal(ConnectionDialogViewModel.UsbTabIndex, viewModel.Value.SelectedTabIndex);
        Assert.True(viewModel.Value.ConnectSerialCommand.CanExecute(viewModel.Value.SelectedSerialDevices));
    }

    /// <summary>The guard in the other direction: Connect is not enabled before there is a row to connect.</summary>
    [Fact]
    public void Connect_is_disabled_while_nothing_is_selected()
    {
        using var viewModel = CreateStartedViewModel();

        Assert.False(viewModel.Value.ConnectSerialCommand.CanExecute(viewModel.Value.SelectedSerialDevices));
        Assert.False(viewModel.Value.ConnectCommand.CanExecute(viewModel.Value.SelectedWiFiDevices));
    }

    /// <summary>
    /// The button re-reads <c>CanExecute</c> only when the command says it changed, so a selection
    /// change must raise <c>CanExecuteChanged</c> or the button stays disabled after a click on a row.
    /// </summary>
    [Fact]
    public void Selecting_a_row_enables_connect_and_says_so()
    {
        using var viewModel = CreateStartedViewModel();
        RaiseSerialDiscovery(viewModel.Value, "COM-A");
        RaiseSerialDiscovery(viewModel.Value, "COM-B");
        // The user clicks the selected row off, as a multi-select list lets them.
        viewModel.Value.SelectedSerialDevices.Clear();
        Assert.False(viewModel.Value.ConnectSerialCommand.CanExecute(viewModel.Value.SelectedSerialDevices));
        var raised = 0;
        viewModel.Value.ConnectSerialCommand.CanExecuteChanged += (_, _) => raised++;

        viewModel.Value.SelectedSerialDevices.Add(viewModel.Value.AvailableSerialDevices[1]);

        Assert.True(raised > 0);
        Assert.True(viewModel.Value.ConnectSerialCommand.CanExecute(viewModel.Value.SelectedSerialDevices));
    }

    /// <summary>A change in the other list re-runs the selection, and must not pick the same device twice.</summary>
    [Fact]
    public void A_later_change_does_not_select_the_device_a_second_time()
    {
        using var viewModel = CreateStartedViewModel();
        RaiseSerialDiscovery(viewModel.Value, "COM-ONLY");

        RaiseWifiDiscovery(viewModel.Value, "AA:BB:CC:00:07:75");

        Assert.Single(viewModel.Value.SelectedSerialDevices);
    }

    /// <summary>With two devices the choice is the user's: neither is selected for them.</summary>
    [Fact]
    public void Two_usb_devices_are_left_for_the_user_to_pick()
    {
        using var viewModel = CreateStartedViewModel();

        RaiseSerialDiscovery(viewModel.Value, "COM-A");
        RaiseSerialDiscovery(viewModel.Value, "COM-B");

        // The first find selected COM-A; the second does not take that away, nor add COM-B.
        Assert.Equal("COM-A", Assert.Single(viewModel.Value.SelectedSerialDevices).PortName);
    }

    [Fact]
    public void A_device_that_leaves_the_list_leaves_the_selection()
    {
        using var viewModel = CreateStartedViewModel();
        RaiseSerialDiscovery(viewModel.Value, "COM-GONE");
        Assert.Single(viewModel.Value.SelectedSerialDevices);

        RaiseSerialLoss(viewModel.Value, "COM-GONE");

        Assert.Empty(viewModel.Value.SelectedSerialDevices);
        Assert.False(viewModel.Value.ConnectSerialCommand.CanExecute(viewModel.Value.SelectedSerialDevices));
    }

    /// <summary>When one of two devices leaves, the one left is the only choice, so it is selected.</summary>
    [Fact]
    public void The_device_left_when_another_leaves_is_selected()
    {
        using var viewModel = CreateStartedViewModel();
        RaiseSerialDiscovery(viewModel.Value, "COM-A");
        RaiseSerialDiscovery(viewModel.Value, "COM-B");

        RaiseSerialLoss(viewModel.Value, "COM-A");

        Assert.Equal("COM-B", Assert.Single(viewModel.Value.SelectedSerialDevices).PortName);
    }

    /// <summary>The firmware-resume restart clears the list, and the selection must not outlive it.</summary>
    [Fact]
    public async Task Starting_discovery_afresh_clears_the_selection()
    {
        using var viewModel = CreateStartedViewModel();
        RaiseSerialDiscovery(viewModel.Value, "COM-STALE");
        Assert.Single(viewModel.Value.SelectedSerialDevices);

        await InvokePrivateAsync(viewModel.Value, "StopSerialDiscoveryAsync");
        InvokePrivate(viewModel.Value, "StartSerialDiscovery");

        Assert.Empty(viewModel.Value.SelectedSerialDevices);
    }
    #endregion

    #region Which tab
    /// <summary>A device on WiFi as well: the WiFi tab the dialog opened on is still a right answer.</summary>
    [Fact]
    public void A_usb_find_with_a_wifi_device_listed_stays_on_the_wifi_tab()
    {
        using var viewModel = CreateStartedViewModel();
        RaiseWifiDiscovery(viewModel.Value, "AA:BB:CC:00:07:72");

        RaiseSerialDiscovery(viewModel.Value, "COM-ALSO");

        Assert.Equal(ConnectionDialogViewModel.WiFiTabIndex, viewModel.Value.SelectedTabIndex);
    }

    /// <summary>The user went to another tab first: the dialog never takes them away from it.</summary>
    [Fact]
    public void A_usb_find_does_not_move_a_user_who_left_the_wifi_tab()
    {
        using var viewModel = CreateStartedViewModel();
        viewModel.Value.SelectedTabIndex = 1; // Manual WiFi
        viewModel.Value.SelectedTabIndex = ConnectionDialogViewModel.WiFiTabIndex;

        RaiseSerialDiscovery(viewModel.Value, "COM-LATE");

        Assert.Equal(ConnectionDialogViewModel.WiFiTabIndex, viewModel.Value.SelectedTabIndex);
    }

    /// <summary>A TabControl can report -1 while it builds its items; that is not the user leaving.</summary>
    [Fact]
    public void A_transient_no_tab_does_not_count_as_leaving_the_wifi_tab()
    {
        using var viewModel = CreateStartedViewModel();
        viewModel.Value.SelectedTabIndex = -1;
        viewModel.Value.SelectedTabIndex = ConnectionDialogViewModel.WiFiTabIndex;

        RaiseSerialDiscovery(viewModel.Value, "COM-ONLY");

        Assert.Equal(ConnectionDialogViewModel.UsbTabIndex, viewModel.Value.SelectedTabIndex);
    }

    /// <summary>The move happens once: a user who goes back to WiFi after it is not moved again.</summary>
    [Fact]
    public void The_dialog_moves_to_the_usb_tab_only_once()
    {
        using var viewModel = CreateStartedViewModel();
        RaiseSerialDiscovery(viewModel.Value, "COM-A");
        Assert.Equal(ConnectionDialogViewModel.UsbTabIndex, viewModel.Value.SelectedTabIndex);

        viewModel.Value.SelectedTabIndex = ConnectionDialogViewModel.WiFiTabIndex;
        RaiseSerialDiscovery(viewModel.Value, "COM-B");

        Assert.Equal(ConnectionDialogViewModel.WiFiTabIndex, viewModel.Value.SelectedTabIndex);
    }

    /// <summary>
    /// The two index constants are positions in the markup, and nothing compiles them against it: a
    /// tab moved in the XAML would send the dialog to the wrong tab with every build green.
    /// </summary>
    [Fact]
    public void The_tab_indexes_match_the_tabs_in_the_markup()
    {
        var tabs = DialogMarkup().Descendants(AvaloniaNs + "TabItem").ToList();

        Assert.Equal("ConnTab_Wifi", (string?)tabs[ConnectionDialogViewModel.WiFiTabIndex].Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("ConnTab_Serial", (string?)tabs[ConnectionDialogViewModel.UsbTabIndex].Attribute("AutomationProperties.AutomationId"));
    }

    /// <summary>The view model's selection only reaches the screen through these four bindings.</summary>
    [Theory]
    [InlineData("TabControl", "SelectedIndex", "{Binding SelectedTabIndex, Mode=TwoWay}")]
    [InlineData("ListBox", "SelectedItems", "{Binding SelectedWiFiDevices, Mode=OneWay}")]
    [InlineData("ListBox", "SelectedItems", "{Binding SelectedSerialDevices, Mode=OneWay}")]
    [InlineData("Button", "CommandParameter", "{Binding SelectedWiFiDevices}")]
    [InlineData("Button", "CommandParameter", "{Binding SelectedSerialDevices}")]
    public void The_dialog_binds_the_view_models_selection(string element, string attribute, string binding) =>
        Assert.Single(
            DialogMarkup().Descendants(AvaloniaNs + element),
            e => (string?)e.Attribute(attribute) == binding);
    #endregion

    #region WiFi tab
    [Fact]
    public void One_wifi_device_is_selected()
    {
        using var viewModel = CreateStartedViewModel();

        RaiseWifiDiscovery(viewModel.Value, "AA:BB:CC:00:07:73");

        var listed = Assert.Single(viewModel.Value.AvailableWiFiDevices);
        Assert.Same(listed, Assert.Single(viewModel.Value.SelectedWiFiDevices));
        Assert.True(viewModel.Value.ConnectCommand.CanExecute(viewModel.Value.SelectedWiFiDevices));
    }

    [Fact]
    public void A_wifi_device_that_leaves_the_list_leaves_the_selection()
    {
        using var viewModel = CreateStartedViewModel();
        RaiseWifiDiscovery(viewModel.Value, "AA:BB:CC:00:07:74");

        RaiseWifiLoss(viewModel.Value, "AA:BB:CC:00:07:74");

        Assert.Empty(viewModel.Value.SelectedWiFiDevices);
        Assert.False(viewModel.Value.ConnectCommand.CanExecute(viewModel.Value.SelectedWiFiDevices));
    }
    #endregion

    #region Harness
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";

    private static XElement DialogMarkup() =>
        XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/View/ConnectionDialog.axaml")).Root!;

    private static void RaiseWifiDiscovery(ConnectionDialogViewModel viewModel, string mac) =>
        viewModel.HandleCoreWifiDeviceDiscovered(
            GetPrivateField(viewModel, "_wifiFinder"), new DeviceDiscoveredEventArgs(WifiInfo(mac)));

    private static void RaiseWifiLoss(ConnectionDialogViewModel viewModel, string mac) =>
        InvokePrivate(viewModel, "HandleCoreWifiDeviceLost",
            GetPrivateField(viewModel, "_wifiFinder"), new DeviceLostEventArgs(WifiInfo(mac)));

    private static DeviceInfo WifiInfo(string mac) => new()
    {
        Name = "Nq1 " + mac,
        SerialNumber = "SN-" + mac,
        MacAddress = mac,
        IpAddress = IPAddress.Parse("192.0.2.10"),
        Port = 9760,
    };

    private static void RaiseSerialDiscovery(ConnectionDialogViewModel viewModel, string port) =>
        InvokePrivate(viewModel, "HandleCoreSerialDeviceDiscovered",
            GetPrivateField(viewModel, "_serialFinder"), new DeviceDiscoveredEventArgs(SerialInfo(port)));

    private static void RaiseSerialLoss(ConnectionDialogViewModel viewModel, string port) =>
        InvokePrivate(viewModel, "HandleCoreSerialDeviceLost",
            GetPrivateField(viewModel, "_serialFinder"), new DeviceLostEventArgs(SerialInfo(port)));

    private static DeviceInfo SerialInfo(string port) => new()
    {
        Name = port,
        SerialNumber = "SN-" + port,
        FirmwareVersion = "1.0.1.24",
        PortName = port,
    };

    /// <summary>
    /// A view model with its UI marshal run inline (the test host never pumps
    /// <c>Dispatcher.UIThread</c>), both finders replaced by ones that touch no hardware, and both
    /// scans started, as the dialog's opening does.
    /// </summary>
    private static ClosingViewModel CreateStartedViewModel()
    {
        var viewModel = new ConnectionDialogViewModel(null!, null);
        SetPrivateField(viewModel, "_marshalToUiThread", (Action<Action>)(action => action()));
        SetPrivateField(viewModel, "_createSerialFinder", (Func<SerialDeviceFinder>)(() => new SilentSerialFinder()));
        SetPrivateField(viewModel, "_createWifiFinder", (Func<WifiDeviceFinder>)(() => new SilentWiFiFinder()));
        SetPrivateField(viewModel, "_createMdnsFinder", (Func<Daqifi.Core.Device.Discovery.IDeviceFinder?>)(static () => null));
        InvokePrivate(viewModel, "StartWiFiDiscovery");
        InvokePrivate(viewModel, "StartSerialDiscovery");
        return new ClosingViewModel(viewModel);
    }

    private sealed class ClosingViewModel(ConnectionDialogViewModel value) : IDisposable
    {
        public ConnectionDialogViewModel Value { get; } = value;

        public void Dispose() => Value.Close();
    }

    private sealed class SilentSerialFinder : SerialDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
    }

    private sealed class SilentWiFiFinder : WifiDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
    }

    private static void InvokePrivate(ConnectionDialogViewModel viewModel, string methodName, params object?[] args)
    {
        var method = typeof(ConnectionDialogViewModel).GetMethod(
            methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(viewModel, args.Length == 0 ? null : args);
    }

    private static async Task InvokePrivateAsync(ConnectionDialogViewModel viewModel, string methodName)
    {
        var method = typeof(ConnectionDialogViewModel).GetMethod(
            methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        await Assert.IsAssignableFrom<Task>(method.Invoke(viewModel, null));
    }

    private static object? GetPrivateField(ConnectionDialogViewModel viewModel, string fieldName)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field.GetValue(viewModel);
    }

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }
    #endregion
}
