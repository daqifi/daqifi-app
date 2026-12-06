using System.Net;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using WifiStreamingDevice = Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;
using Google.Protobuf;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

// One name per device (issue #816), kept out of Program.cs like LivePlotLoad.cs so the rows other
// PRs edit there do not collide with this one.
//
//   * --scripted device-names: no board. For USB and for WiFi, the connect dialog lists a device
//     found by Core's own discovery parser, then a device built the same way connects through
//     ConnectionManager.Connect and the app's own Connect template and metadata hydrate. The row
//     reads the TEXT the real windows render: the dialog row title, the Devices tile, the device
//     drawer title and the Channels header.
//
// Why a rendered check: on 9dbb522b the unit tests passed while a real-board run reported "Nq1" in
// all four places. A unit test reads a view-model property; this reads what a TextBlock shows.

internal static partial class HeadlessBench
{
    private const string StateDeviceNames = "device-names";

    /// <summary>The bench Nq1's stored decimal serial; its display form is 7E2815916200E898.</summary>
    private const ulong DeviceNamesSerial = 9090539562006014104UL;

    /// <summary>What every place must show for <see cref="DeviceNamesSerial"/> with no friendly name.</summary>
    private const string DeviceNamesLabel = "Nyquist 1 E898";

    /// <summary>The part number and the WiFi host name: the texts #816 removed from these places.</summary>
    private const string DeviceNamesPartNumber = "Nq1";
    private const string DeviceNamesHostName = "DAQiFi-95AC";

    private const string DeviceNamesPort = "COM-DEVNAMES";
    private static readonly IPAddress DeviceNamesIp = IPAddress.Parse("192.168.4.50");

    private const int ChannelsTabIndex = 2;

    /// <summary>DEV-LABEL: the <c>usb</c> check, then the <c>wifi</c> check.</summary>
    private static void RunDeviceNamesRow(Window main, DaqifiViewModel shell)
    {
        RunDeviceNamesTransport(main, shell, "usb");
        RunDeviceNamesTransport(main, shell, "wifi");
    }

    private static void RunDeviceNamesTransport(Window main, DaqifiViewModel shell, string check)
    {
        var usb = check == "usb";
        var otherName = usb ? DeviceNamesPartNumber : DeviceNamesHostName;
        var notes = new List<string>();
        var pass = true;

        // 1. The connect dialog row, from Core's own discovery parser.
        var discovered = usb ? DiscoveredUsbInfo() : DiscoveredWifiInfo();
        var dialogTexts = DialogRowTexts(discovered, usb, out var dialogShot);
        var dialogOk = dialogTexts.Contains(DeviceNamesLabel) && !dialogTexts.Contains(otherName)
            && dialogTexts.Any(t => t.Contains(usb ? DeviceNamesPort : DeviceNamesHostName, StringComparison.Ordinal));
        pass &= dialogOk;
        notes.Add($"dialog row [{string.Join(" | ", dialogTexts)}]");

        // 2. The connected device, built from the same discovery result the way the dialog builds it.
        AbstractStreamingDevice device = usb
            ? new PosedUsbNyquist(DeviceNamesPort, discovered.Name, discovered.SerialNumber, discovered.FirmwareVersion)
              { DeviceType = discovered.Type }
            : new PosedWifiNyquist(discovered);
        var connecting = ConnectionManager.Instance.Connect(device);
        if (!PumpUntil(() => connecting.IsCompleted, TimeSpan.FromSeconds(30))
            || !connecting.GetAwaiter().GetResult().IsConnected
            || !PumpUntil(() => shell.ConnectedDevices.Contains(device), TimeSpan.FromSeconds(10)))
        {
            Step(1, "DEV-LABEL", check, false,
                 $"the posed {check} device did not connect through ConnectionManager.Connect " +
                 $"(completed={connecting.IsCompleted}); {string.Join("; ", notes)}", dialogShot);
            return;
        }
        notes.Add($"ShortLabel '{device.ShortLabel}', PickerLabel '{device.PickerLabel}'");

        // 3. The Devices tile and the drawer title.
        shell.SelectedIndex = DevicesTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        var pane = main.GetVisualDescendants().OfType<Control>()
            .Select(c => c.DataContext).OfType<DevicesPaneViewModel>().FirstOrDefault();
        var tileTexts = VisibleTexts(main, t => t.DataContext is DeviceTileViewModel tile && ReferenceEquals(tile.Device, device));
        var tileOk = tileTexts.Contains(DeviceNamesLabel) && !tileTexts.Contains(DeviceNamesPartNumber);
        pass &= tileOk;
        notes.Add($"tile [{string.Join(" | ", tileTexts)}]");

        string? drawerShot = null;
        if (pane is null)
        {
            pass = false;
            notes.Add("no DevicesPaneViewModel in the window");
        }
        else
        {
            OpenDeviceDrawer(pane, device);
            PumpFor(TimeSpan.FromMilliseconds(500));
            var drawerTexts = VisibleTexts(main, t => t is SelectableTextBlock && t.DataContext is DevicesPaneViewModel);
            var drawerOk = drawerTexts.Contains(DeviceNamesLabel) && !drawerTexts.Contains(DeviceNamesPartNumber);
            pass &= drawerOk;
            notes.Add($"drawer [{string.Join(" | ", drawerTexts)}]");
            drawerShot = Capture(main, $"t1-devlabel-{check}-drawer");
            pane.CloseSettingsCommand.Execute(null);
            Pump();
        }

        // 4. The Channels header.
        shell.SelectedIndex = ChannelsTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        var channelsTexts = VisibleTexts(main, t => t.DataContext is ChannelsPaneViewModel);
        var channelsOk = channelsTexts.Contains(DeviceNamesLabel) && !channelsTexts.Contains(otherName);
        pass &= channelsOk;
        notes.Add($"channels [{string.Join(" | ", channelsTexts.Take(6))}]");
        var channelsShot = Capture(main, $"t1-devlabel-{check}-channels");

        Step(1, "DEV-LABEL", check, pass,
             $"expected '{DeviceNamesLabel}' and never '{otherName}': dialog={dialogOk}, tile={tileOk}, " +
             $"channels={channelsOk}; {string.Join("; ", notes)} ({dialogShot ?? "no dialog capture"}, " +
             $"{drawerShot ?? "no drawer capture"})",
             channelsShot);

        ConnectionManager.Instance.UnregisterConnectedDevice(device);
        PumpUntil(() => !shell.ConnectedDevices.Contains(device), TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Opens the real connect dialog on the tab for <paramref name="usb"/>, with discovery replaced by
    /// a finder that reports <paramref name="discovered"/>, and returns the visible texts of its rows.
    /// Discovery runs through the dialog's own ContinuousDeviceFinder and DeviceDiscovered handler.
    /// </summary>
    private static List<string> DialogRowTexts(IDeviceInfo discovered, bool usb, out string? shot)
    {
        var vm = new ConnectionDialogViewModel();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        if (usb)
        {
            typeof(ConnectionDialogViewModel).GetField("_createSerialFinder", flags)!
                .SetValue(vm, (Func<SerialDeviceFinder>)(() => new OneDeviceSerialFinder(discovered)));
            typeof(ConnectionDialogViewModel).GetMethod("StartSerialDiscovery", flags)!.Invoke(vm, null);
        }
        else
        {
            typeof(ConnectionDialogViewModel).GetField("_createWifiFinder", flags)!
                .SetValue(vm, (Func<WifiDeviceFinder>)(() => new OneDeviceWifiFinder(discovered)));
            typeof(ConnectionDialogViewModel).GetMethod("StartWiFiDiscovery", flags)!.Invoke(vm, null);
        }

        var dialog = new ConnectionDialog { DataContext = vm, Width = 560, Height = 500 };
        dialog.Show();
        try
        {
            if (ByAutomationId(dialog, usb ? "ConnTab_Serial" : "ConnTab_Wifi") is TabItem tab)
            {
                tab.IsSelected = true;
            }
            PumpUntil(() => (usb ? vm.AvailableSerialDevices.Count : vm.AvailableWiFiDevices.Count) > 0,
                      TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromMilliseconds(300));
            shot = Capture(dialog, $"t1-devlabel-{(usb ? "usb" : "wifi")}-dialog");
            var list = ByAutomationId(dialog, usb ? "SerialPortList" : "DiscoveredDeviceList");
            return list is null
                ? []
                : list.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
                    .Select(t => t.Text!).ToList();
        }
        finally
        {
            dialog.Close();
            Pump();
        }
    }

    private static List<string> VisibleTexts(Window main, Func<TextBlock, bool> where) =>
        main.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && where(t))
            .Select(t => t.Text!).Distinct().ToList();

    /// <summary>The status message the bench Nq1 answers a serial probe and a connect with.</summary>
    private static DaqifiOutMessage DeviceNamesStatus() => new()
    {
        DevicePn = DeviceNamesPartNumber,
        DeviceSn = DeviceNamesSerial,
        DeviceFwRev = "3.9.1",
        HostName = DeviceNamesHostName,
        DevicePort = 9760,
        AnalogInPortNum = 16,
        AnalogInRes = 4095,
        DigitalPortNum = 16,
    };

    /// <summary>What Core's SerialDeviceFinder reports for the bench Nq1, by Core's own
    /// <c>BuildDeviceInfo</c> (internal, so by reflection; a rename fails the row loudly).</summary>
    private static IDeviceInfo DiscoveredUsbInfo() =>
        (IDeviceInfo)typeof(SerialDeviceFinder)
            .GetMethod("BuildDeviceInfo", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [DeviceNamesStatus(), DeviceNamesPort, null])!;

    /// <summary>What Core's WifiDeviceFinder reports for the bench Nq1's discovery reply, by Core's
    /// own <c>ParseDeviceInfo</c> on the delimited protobuf bytes the board sends.</summary>
    private static IDeviceInfo DiscoveredWifiInfo()
    {
        using var stream = new MemoryStream();
        DeviceNamesStatus().WriteDelimitedTo(stream);
        return (IDeviceInfo)typeof(WifiDeviceFinder)
            .GetMethod("ParseDeviceInfo", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [stream.ToArray(), new IPEndPoint(DeviceNamesIp, 30303), null])!;
    }

    private sealed class OneDeviceSerialFinder(IDeviceInfo device) : SerialDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IDeviceInfo>>([device]);
    }

    private sealed class OneDeviceWifiFinder(IDeviceInfo device) : WifiDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IDeviceInfo>>([device]);
    }

    /// <summary>
    /// A Core device that answers <c>InitializeAsync</c> the way the bench Nq1 does: its status
    /// message, applied through Core's own <c>WithStatus</c> rule and <c>PopulateChannelsFromStatus</c>.
    /// Only the transport is missing.
    /// </summary>
    private sealed class PosedCoreNyquist() : CoreStreamingDevice(DeviceNamesPartNumber)
    {
        private static readonly MethodInfo WithStatus =
            typeof(DeviceMetadata).GetMethod("WithStatus", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(DaqifiOutMessage)])
            ?? throw new MissingMethodException("Daqifi.Core no longer has DeviceMetadata.WithStatus(DaqifiOutMessage)");

        public override Task InitializeAsync(TimeSpan? channelPopulationTimeout = null, CancellationToken cancellationToken = default)
        {
            var status = DeviceNamesStatus();
            UpdateMetadata(m => (DeviceMetadata)WithStatus.Invoke(m, [status])!);
            PopulateChannelsFromStatus(status);
            return Task.CompletedTask;
        }
    }

    /// <summary>The app's own USB device, built as the connect dialog builds it from discovery,
    /// whose Core device is <see cref="PosedCoreNyquist"/>. IsConnected follows Connect, because a
    /// transport-less Core device never reports connected.</summary>
    private sealed class PosedUsbNyquist(string port, string name, string serial, string firmware)
        : SerialStreamingDevice(port, name, serial, firmware)
    {
        private bool _connected;
        public override bool IsConnected => _connected;
        protected override CoreStreamingDevice CreateCoreDevice() => new PosedCoreNyquist();

        public override bool Connect()
        {
            _connected = base.Connect();
            OnPropertyChanged(nameof(IsConnected));
            return _connected;
        }
    }

    /// <summary>The WiFi counterpart of <see cref="PosedUsbNyquist"/>.</summary>
    private sealed class PosedWifiNyquist(IDeviceInfo info) : WifiStreamingDevice(info)
    {
        private bool _connected;
        public override bool IsConnected => _connected;
        protected override CoreStreamingDevice CreateCoreDevice() => new PosedCoreNyquist();

        public override bool Connect()
        {
            _connected = base.Connect();
            OnPropertyChanged(nameof(IsConnected));
            return _connected;
        }
    }
}
