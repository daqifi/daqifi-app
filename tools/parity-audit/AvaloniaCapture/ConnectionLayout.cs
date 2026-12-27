using System.Globalization;
using System.Net;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Device.Discovery;

internal static partial class AvaloniaCapture
{
    // A real mobile shell, with one discovered board but no network activity (#1049, #1050).
    private static void CheckConnectionLayout(MobileMainView mobile, Window host)
    {
        var shell = mobile.FindControl<MobileShellView>("StreamView")!;
        var vm = (MobileShellViewModel)shell.DataContext!;
        var address = shell.FindControl<TextBox>("ManualIpBox")!;
        var saved = (vm.ManualIp, vm.Status);
        var board = new DeviceInfo { Name = "Bench", IpAddress = IPAddress.Loopback, Port = 9760 };
        var result = new MobileDeviceItem(vm, board, "Bench");
        var usb = shell.FindControl<Button>("UsbConnectButton")!;
        var lostStatus = typeof(MobileShellViewModel).GetField("_lostConnectionStatus",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var ok = true;

        bool Visible(Control? control)
        {
            if (control is not { IsEffectivelyVisible: true } || control.Bounds.Height <= 0) { return false; }
            var top = control.TranslatePoint(default, shell)?.Y ?? double.NaN;
            // The status reserves room for five lines at large text. Only the lines it
            // actually draws must be visible, even if some reserved space scrolls.
            var height = control is TextBlock text ? text.TextLayout.Height : control.Bounds.Height;
            return top >= 0 && top + height <= shell.Bounds.Height;
        }

        // The device on the USB cable drops, with and without a log to its SD card (review of PR #1466).
        // The status names the button below it, so both must be on the screen. In landscape the page
        // scrolls to the button, as before.
        string LostUsb(bool logging)
        {
            var status = MobileShellViewModel.LostConnectionText(
                "Lost connection to Nyquist 1 E898", "Tap Connect via USB to reconnect.", logging);
            MobileUsbConnector.Current = new NoUsb();
            vm.IsConnected = true;
            lostStatus.SetValue(vm, status);
            vm.IsConnected = false;
            vm.Status = status;
            Pump();
            var end = (usb.TranslatePoint(default, shell)?.Y ?? double.NaN) + usb.Bounds.Height;
            var problem = vm.IsFirstUse ? "the steps for a new device show"
                : shell.Bounds.Width < shell.Bounds.Height && !(Visible(usb) && Visible(shell.GetVisualDescendants()
                    .OfType<TextBlock>().Single(b => b.Classes.Contains("status"))))
                    ? string.Create(CultureInfo.InvariantCulture, $"the button ends at {end:0} of {shell.Bounds.Height:0}, logging {logging}")
                    : "";
            ForgetTheLoss();
            return problem;
        }

        void ForgetTheLoss()
        {
            MobileUsbConnector.Current = null;
            lostStatus.SetValue(vm, null);
            vm.IsConnected = true;
            vm.IsConnected = false;
            Pump();
        }

        try
        {
            foreach (var (width, height) in new[] { (360, 740), (384, 800), (740, 360), (820, 360), (832, 384) })
            {
                Resize(host, width, height);
                foreach (var scale in new[] { 1.0, FontScale.Max })
                {
                    FontScale.ApplyToApplication(scale);
                    vm.ManualIp = "";
                    Pump();
                    var emptyWidth = address.Bounds.Width;
                    vm.ManualIp = "222.222.222.222";
                    Pump();
                    var presenter = address.GetVisualDescendants().OfType<TextPresenter>().Single();
                    var viewport = presenter.FindAncestorOfType<ScrollViewer>()!;
                    var fits = address.Bounds.Width == emptyWidth && presenter.TextLayout.Width > 0 &&
                               presenter.TextLayout.Width <= viewport.Viewport.Width;
                    vm.IsScanning = true;
                    vm.Status = "Looking for DAQiFi devices on this WiFi network…";
                    Pump();
                    bool StatusVisible() => Visible(shell.GetVisualDescendants().OfType<TextBlock>()
                        .Single(b => b.Classes.Contains("status")));
                    var progress = StatusVisible();
                    vm.IsScanning = false;
                    vm.Status = MobileShellViewModel.NoDeviceFoundStatus;
                    Pump();
                    var noResults = StatusVisible();
                    vm.Devices.Add(result);
                    vm.Status = "Scan finished — 1 device found — tap one to connect.";
                    Pump();
                    var found = Visible(shell.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Command == result.ConnectCommand));
                    var complete = StatusVisible();
                    // A failure must not move the IP box out from under a second tap (#783).
                    vm.Status = "Connecting to 192.168.1.234:9760…";
                    Pump();
                    var connecting = address.TranslatePoint(default, shell)?.Y;
                    vm.Status = "Could not connect to 192.168.1.234:9760 — the device returned an error during setup. " +
                                "Make sure that both devices are on the same WiFi network.";
                    Pump();
                    var failed = address.TranslatePoint(default, shell)?.Y;
                    var stable = connecting != null && connecting == failed;
                    // With no device in the list: the steps for a new device show only then.
                    vm.Devices.Clear();
                    var lost = string.Join("; ", new[] { false, true }.Select(LostUsb).Where(problem => problem != ""));
                    var pass = lost == "" && fits && found && progress && noResults && complete && stable;
                    ok &= pass;
                    Console.WriteLine($"[{(pass ? "OK" : "FAIL")}] connection-layout {width}x{height} {scale}x " +
                        $"IP {presenter.TextLayout.Width:0.#}/{viewport.Viewport.Width:0.#}, scan {progress}, " +
                        $"empty {noResults}, result {found}, finished {complete}, lost USB {(lost == "" ? "OK" : lost)}, IP Y {connecting}->{failed}");
                }
            }
            FontScale.ApplyToApplication(1.0);
            Resize(host, 384, 800);
            ok &= CheckFocusedAddress(mobile, host, address, vm, result);
        }
        finally
        {
            ForgetTheLoss();
            vm.Devices.Clear();
            vm.IsScanning = false;
            (vm.ManualIp, vm.Status) = saved;
            FontScale.ApplyToApplication(1.0);
            Resize(host, 384, 800);
        }
        if (!ok) { _failed = true; }
    }

    // This host has no IME. Apply the keyboard rectangles the Galaxy A16 reports (#589)
    // and leave the old margin in place across each resize, as on phone rotation (#1052).
    private static bool CheckFocusedAddress(MobileMainView mobile, Window host, TextBox address,
                                            MobileShellViewModel vm, MobileDeviceItem result)
    {
        var apply = typeof(MobileMainView).GetMethod("ApplyKeyboardInset",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var area = mobile.FindControl<Panel>("ContentArea")!;
        var ok = true;
        try
        {
            address.Focus();
            foreach (var (width, height, keyboardTop) in new[] { (384, 800, 474), (832, 384, 176), (384, 800, 474) })
            {
                Resize(host, width, height);
                apply.Invoke(mobile, [new Rect(0, keyboardTop, width, height - keyboardTop)]);
                Pump();
                CheckVisible("rotated");
                // The scan can still be running while the user types. A result appearing
                // above the focused box must not push it into the unchanged keyboard.
                vm.Devices.Add(result);
                Pump();
                CheckVisible("discovered");
                vm.Devices.Clear();
                Pump();

                void CheckVisible(string step)
                {
                    var top = address.TranslatePoint(default, host)?.Y ?? double.NaN;
                    var visible = address.IsFocused && top >= area.TranslatePoint(default, host)?.Y &&
                                  top + address.Bounds.Height <= keyboardTop;
                    ok &= visible;
                    Console.WriteLine($"[{(visible ? "OK" : "FAIL")}] focused-address {step} {width}x{height} " +
                        $"box {top}..{top + address.Bounds.Height}, keyboard starts at {keyboardTop}");
                }
            }
        }
        finally
        {
            host.FocusManager?.Focus(null);
            apply.Invoke(mobile, [default(Rect)]);
            Pump();
        }
        return ok && area.Margin.Bottom == 0;
    }
}
