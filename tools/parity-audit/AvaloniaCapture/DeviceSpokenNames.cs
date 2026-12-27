using System.Net;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Channel;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.View;
using Daqifi.Desktop.View.Prototype;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- A control that shows a device says the same device to a screen reader ----
    //
    // On a Galaxy A16, the picker of DAQiFi SD CARD showed "Kiln rig" and TalkBack got
    // "DAQiFi @ 127.0.0.1". The value of a closed ComboBox is ToString() of the selected item, and not
    // the text of its item template. A button or a row can have the same type of fault: its name comes
    // from an attribute or from its first text, which can be a different text.
    //
    // Rule: when a button, a check box, a list row or a picker draws the name of a device, its spoken
    // name (for a picker, its spoken value) has that name in it. The check poses a WiFi and a USB
    // device in each view that has such a control, in both heads. It uses its own windows and view
    // models, but for the phone's Live Graph page, which it puts back. It saves no screen.
    private static void CheckDeviceSpokenNames(MobileMainView mobile, Window mobileHost)
    {
        const string name = "device-spoken-names";
        const string device = "Kiln rig";
        IStreamingDevice wifi = new DaqifiStreamingDevice(IPAddress.Loopback, 9760, "DAQiFi") { FriendlyName = device };
        IStreamingDevice usb = new PosedSerialDevice { FriendlyName = device };

        void Report(string place, Control root)
        {
            Pump();
            var spoken = new List<string>();
            var wrong = new List<string>();
            foreach (var control in root.GetVisualDescendants().OfType<Control>()
                .Where(c => c is Button or ListBoxItem or ComboBox && c.IsEffectivelyVisible))
            {
                // The desktop channel tile draws its texts beside its toggle, not in it.
                if (control is not ChannelTileToggle && !control.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.IsEffectivelyVisible && t.Text?.Contains(device, StringComparison.Ordinal) == true)) { continue; }
                var peer = ControlAutomationPeer.CreatePeerForElement(control);
                var said = control is ComboBox ? ((IValueProvider)peer).Value : peer.GetName();
                (said?.Contains(device, StringComparison.Ordinal) == true ? spoken : wrong).Add($"{control.GetType().Name} '{said}'");
            }

            if (spoken.Count + wrong.Count == 0) { wrong.Add("no control shows the device"); }
            if (wrong.Count > 0) { _failed = true; }
            Console.WriteLine($"[{(wrong.Count == 0 ? "OK" : "FAIL")}]{(wrong.Count == 0 ? "  " : "")} {name} {place}: " +
                              string.Join(", ", (wrong.Count == 0 ? spoken : wrong).Distinct()));
        }

        void Host(string place, int width, int height, Control view)
        {
            var context = view.DataContext as IDisposable;
            var host = new Window { SizeToContent = SizeToContent.Manual, WindowDecorations = WindowDecorations.None, Content = view };
            try
            {
                Resize(host, width, height);
                Report(place, view);
            }
            finally
            {
                host.Close();
                view.DataContext = null;
                context?.Dispose();
                Pump();
            }
        }

        ChannelsPaneViewModel Channels()
        {
            var vm = new ChannelsPaneViewModel(new StreamWaitsForInput()) { TotalAnalogCount = 1, HasConnectedDevice = true, HasMultipleDevices = true };
            vm.AnalogInputs.Add(new ChannelTileViewModel(new PosedChannel("AI0", ChannelType.Analog), vm, device, true));
            return vm;
        }

        ProfilesPaneViewModel NewProfile()
        {
            var vm = new ProfilesPaneViewModel();
            vm.NewDeviceItems.Add(new NewProfileDeviceItem { Device = usb, IsSelected = true });
            vm.IsNewProfile = true;
            vm.IsDrawerOpen = true;
            return vm;
        }

        try
        {
            foreach (var selected in new[] { wifi, usb })
            {
                DeviceLogsViewModel Logs()
                {
                    var logs = new DeviceLogsViewModel();
                    logs.ConnectedDevices.Add(selected);
                    logs.SelectedDevice = selected;
                    return logs;
                }

                Host($"desktop SD card, {selected.ConnectionType}", 1100, 700, new DeviceLogsView { DataContext = Logs() });
                Host($"phone SD card, {selected.ConnectionType}", 384, 800, new DeviceLogsMobileView { DataContext = Logs() });
            }

            Host("desktop Channels", 1000, 700, new ChannelsPanePrototype { DataContext = Channels() });
            Host("phone Channels", 384, 800, new ChannelsMobileView { DataContext = Channels() });
            Host("desktop new profile", 1000, 900, new ProfilesPane { DataContext = NewProfile() });
            Host("phone new profile", 384, 900, new ProfilesMobileView { DataContext = NewProfile() });

            // The row of the Live Graph legend alone: the pane needs the shell of the main window.
            var legend = new LiveGraphPane().GetLogicalDescendants().OfType<ItemsControl>()
                .Single(l => l.Styles.OfType<Avalonia.Styling.Style>().Any(s => s.Selector?.ToString()?.Contains("legendValue", StringComparison.Ordinal) == true));
            Host("desktop Live Graph legend", 200, 80, new ContentControl
            {
                Content = new LegendChannelViewModel(new PosedChannel("AI0", ChannelType.Analog), device),
                ContentTemplate = legend.ItemTemplate,
            });

            var connect = new ConnectionDialogViewModel();
            connect.AvailableWiFiDevices.Add((DaqifiStreamingDevice)wifi);
            connect.AvailableSerialDevices.Add((PosedSerialDevice)usb);
            var dialog = new ConnectionDialog { DataContext = connect };
            try
            {
                dialog.Show();
                var tabs = dialog.GetVisualDescendants().OfType<TabControl>().First();
                foreach (var tab in new[] { "WiFi", "USB" })
                {
                    tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => t.Header as string == tab);
                    Report($"connect dialog, {tab}", dialog);
                }
            }
            finally { dialog.Close(); }

            CheckPhoneLiveGraph();
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }

        void CheckPhoneLiveGraph()
        {
            var shell = mobile.FindControl<MobileShellView>("StreamView")!;
            var vm = (MobileShellViewModel)shell.DataContext!;
            NavClick(mobile, "NavStream");
            Resize(mobileHost, 384, 800);
            var found = new MobileDeviceItem(vm, new DeviceInfo { Name = "DAQiFi", FriendlyName = device, IpAddress = IPAddress.Loopback, Port = 9760 }, "spoken");
            var (connected, shownName) = (vm.IsConnected, vm.ConnectedDeviceName);
            try
            {
                vm.IsConnected = false;
                vm.Devices.Add(found);
                Report("phone found devices", shell);
                vm.Devices.Remove(found);
                vm.ConnectedDeviceName = device;
                vm.IsConnected = true;
                Report("phone device bar", shell);
            }
            finally
            {
                vm.Devices.Remove(found);
                (vm.IsConnected, vm.ConnectedDeviceName) = (connected, shownName);
                Pump();
            }
        }
    }
}
