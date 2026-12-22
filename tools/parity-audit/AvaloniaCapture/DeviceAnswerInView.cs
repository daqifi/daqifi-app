using System.Globalization;
using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Device.WiFiDevice;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the answer to a tap on the Device sheet is on the screen ----
    //
    // The sheet is one long page. The result of APPLY NETWORK SETTINGS, the REBOOT question and the
    // refusals show below their button. With the button at the bottom edge of the screen, the answer was
    // below the edge, and a tap on REBOOT only made the button go away.
    //
    // For each button this check scrolls the real sheet until the button is at the bottom edge, and then
    // changes the sheet as the tap does. The whole answer must be on the screen. It runs in its own
    // window, registers no device, sends nothing and saves no screen.
    private static void CheckDeviceAnswerInView(MobileMainView mobile)
    {
        const string name = "device-answer-in-view";
        const string refused = "The device did not accept the change. Check the connection of the device, then try again.";
        const string passwordNotConfirmed = "The device has the network name and the security. It cannot confirm the password. " +
            "If it does not join the network in one minute, check the password.";
        const string sentOverWifi = "Settings sent. The device now joins \"Lab\", so this connection ends. Connect to it again from that network. " +
            "If you cannot find it, connect it over USB and check the network name and the password.";
        const string joinFailed = "Not connected to WiFi. The device did not join the network. Check the network name and the password, " +
            "and that the network is in range and uses 2.4 GHz.";
        if (mobile.FindControl<MobileShellView>("StreamView")?.DataContext is not MobileShellViewModel shell)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model");
            return;
        }

        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                foreach (var (width, height) in new[] { (360, 800), (320, 640), (820, 360) })
                {
                    var sheet = new MobileDeviceSheetViewModel(shell, new DaqifiStreamingDevice(IPAddress.Parse("192.168.1.30"), 9760, "Nyquist 1"));
                    var view = new DeviceMobileView { DataContext = sheet };
                    InPhoneWindow(view, width, height, scale, () =>
                    {
                        var page = view.GetVisualDescendants().OfType<ScrollViewer>().First();
                        var problems = new List<string>();

                        void Check(string button, Action tap, Action undo, params string[] answers)
                        {
                            page.Offset = default;
                            Pump();
                            view.GetVisualDescendants().OfType<Button>()
                                .First(b => b.IsEffectivelyVisible && (b.Content as string == button || AutomationProperties.GetName(b) == button))
                                .BringIntoView();
                            Pump();
                            tap();
                            Pump();
                            foreach (var answer in answers)
                            {
                                if (!view.GetVisualDescendants().OfType<Control>().Any(c => c.IsEffectivelyVisible && IsInside(c, page)
                                        && (c is TextBlock text ? text.Text : AutomationProperties.GetName(c)) == answer))
                                {
                                    problems.Add($"after '{button}', '{answer}' is not in view");
                                }
                            }
                            undo();
                            Pump();
                        }

                        var network = sheet.NetworkSettings;
                        Check("Stream to app", () => sheet.LoggingModeError = refused, () => sheet.LoggingModeError = null, refused);
                        Check("Apply network settings", () => network.IsApplying = true, () => network.IsApplying = false, "The device restarts its WiFi now. This takes a few seconds.");
                        Check("Apply network settings", () => network.Note = sentOverWifi, () => network.Note = null, sentOverWifi);
                        Check("Apply network settings", () => network.Note = passwordNotConfirmed, () => network.Note = null, passwordNotConfirmed);
                        // The result of the join comes later, below the note. The sheet's device is on WiFi and
                        // has no join, so the text goes straight into the line.
                        var join = view.FindControl<Grid>("NetworkJoin")!;
                        void Join(string? text)
                        {
                            view.FindControl<TextBlock>("NetworkJoinText")!.SetCurrentValue(TextBlock.TextProperty, text);
                            join.SetCurrentValue(Visual.IsVisibleProperty, text is not null);
                        }
                        network.Note = passwordNotConfirmed;
                        Check("Apply network settings", () => Join(joinFailed), () => Join(null), joinFailed);
                        network.Note = null;
                        Check("Apply network settings", () => network.Applied = true, () => network.Applied = false, "Settings applied");
                        Check("Apply network settings", () => network.Error = refused, () => network.Error = null, refused);
                        Check("Reboot", () => sheet.IsRebootConfirmationShown = true, () => sheet.IsRebootConfirmationShown = false,
                            "Reboot the device? The app disconnects from it. Connect again when it has restarted.", "Confirm reboot");
                        Check("Reboot", () => sheet.RebootError = refused, () => sheet.RebootError = null, refused);

                        if (problems.Count > 0) { _failed = true; }
                        var at = string.Create(CultureInfo.InvariantCulture, $"{name} {width}x{height} font {scale:0.0}");
                        Console.WriteLine(problems.Count == 0
                            ? $"[OK]   {at}: each answer is on the screen"
                            : $"[FAIL] {at}: {string.Join("; ", problems)}");
                    });
                    sheet.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }
}
