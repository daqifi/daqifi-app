using Daqifi.Desktop.Device;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the first start tells the user how to reach a new device (#1270) ----
    //
    // A new Nyquist makes its own WiFi network, and the phone never said so. This check shows the
    // real shell with no device that connected before, as an Android phone (the USB button and Open
    // WiFi settings) and as an iPhone (neither), in the three states of a first scan. The steps must
    // be on the screen without a scroll, the scan must show its progress bar, the "no device" text
    // must be whole, and the IP box must not move when the scan ends by itself (#783). At 640 x 360,
    // and at 360 x 420 (a keyboard is open), there is no room for the steps beside the IP row, so
    // the page scrolls to them there. The check has its own window and saves no screen.
    private static void CheckFirstUseGuide()
    {
        const string name = "first-use-guide";
        var saved = (WifiSettings.Open, MobileUsbConnector.Current);
        try
        {
            foreach (var android in new[] { true, false })
            {
                WifiSettings.Open = android ? () => { } : null;
                MobileUsbConnector.Current = android ? new NoUsb() : null;
                var mobile = new MobileMainView();
                var host = new Window
                {
                    SizeToContent = SizeToContent.Manual, WindowDecorations = WindowDecorations.None, Content = mobile,
                };
                try
                {
                    foreach (var scale in new[] { 1.0, FontScale.Max })
                    {
                        FontScale.ApplyToApplication(scale);
                        foreach (var (width, height) in new[] { (384, 800), (360, 740), (740, 360), (820, 360), (640, 360), (360, 420) })
                        {
                            Resize(host, width, height);
                            var label = $"{(android ? "Android" : "iPhone")} {width}x{height} " +
                                        $"{scale.ToString("0.0", CultureInfo.InvariantCulture)}x";
                            var problems = FirstUseProblems(mobile, android, label);
                            if (problems.Count > 0) { _failed = true; }
                            Console.WriteLine($"[{(problems.Count == 0 ? "OK" : "FAIL")}] {name} {label} " +
                                              string.Join("; ", problems));
                        }
                    }
                }
                finally { host.Close(); Pump(); }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally
        {
            (WifiSettings.Open, MobileUsbConnector.Current) = saved;
            FontScale.ApplyToApplication(1.0);
        }
    }

    private static List<string> FirstUseProblems(MobileMainView mobile, bool android, string label)
    {
        var shell = mobile.FindControl<MobileShellView>("StreamView")!;
        var vm = (MobileShellViewModel)shell.DataContext!;
        var address = shell.FindControl<TextBox>("ManualIpBox")!;
        var problems = new List<string>();

        double Bottom(Visual v) => (v.TranslatePoint(default, shell)?.Y ?? double.NaN) + v.Bounds.Height;
        bool OnScreen(Visual v) => v is { IsEffectivelyVisible: true, Bounds.Height: > 0 } && Bottom(v) <= shell.Bounds.Height;
        IEnumerable<T> All<T>() where T : Control => shell.GetVisualDescendants().OfType<T>();
        double IpTop() => address.TranslatePoint(default, shell)?.Y ?? double.NaN;

        // On a short screen with no room for the second column, the steps are under the IP row.
        var fits = !shell.Classes.Contains("short") || shell.Classes.Contains("guideBeside");

        void CheckGuide(string state)
        {
            var steps = All<TextBlock>().Where(b => b.Classes.Contains("step") && b.IsEffectivelyVisible).ToList();
            if (steps.Count != 3) { problems.Add($"{state}: {steps.Count} steps show"); }
            foreach (var step in steps.Where(s => fits && !OnScreen(s))) { problems.Add($"{state}: '{step.Text}' ends at {Bottom(step):0} of {shell.Bounds.Height:0}"); }
            var button = shell.FindControl<Button>("WifiSettingsButton")!;
            if (button.IsEffectivelyVisible != android) { problems.Add($"{state}: Open WiFi settings visible = {!android}"); }
            if (android && fits && !OnScreen(button)) { problems.Add($"{state}: the button ends at {Bottom(button):0} of {shell.Bounds.Height:0}"); }
            if (android && ButtonTextClipped(button) is { } clipped) { problems.Add($"{state}: {clipped}"); }
        }

        var idle = vm.Status;
        CheckGuide("first start");
        var idleTop = IpTop();

        vm.IsScanning = true;
        vm.Status = "Looking for DAQiFi devices on this WiFi network…";
        Pump();
        if (!All<TextBlock>().Any(b => b.IsEffectivelyVisible && b.Text == "LOOKING FOR DEVICES")) { problems.Add("scanning: no title"); }
        if (fits && !All<ProgressBar>().Any(OnScreen)) { problems.Add("scanning: no progress bar on the screen"); }
        // At the designed size the whole screen fits; larger text can put the USB button under the fold.
        if (android && fits && label.EndsWith("1.0x", StringComparison.Ordinal) && !OnScreen(shell.FindControl<Button>("UsbConnectButton")!)) { problems.Add("scanning: the USB button is below the fold"); }
        if (address.Bounds.Width < 200) { problems.Add($"scanning: the IP box is {address.Bounds.Width:0} px wide"); }
        if (fits && !OnScreen(address)) { problems.Add($"scanning: the IP box ends at {Bottom(address):0} of {shell.Bounds.Height:0}"); }
        var scanTop = IpTop();

        vm.IsScanning = false;
        vm.ScanFoundNothing = true;
        vm.Status = MobileShellViewModel.NoDeviceFoundStatus;
        Pump();
        CheckGuide("not found");
        var status = All<TextBlock>().Single(b => b.Classes.Contains("status"));
        if (fits && status.TranslatePoint(default, shell)?.Y + status.TextLayout.Height > shell.Bounds.Height)
        {
            problems.Add("not found: the status is below the fold");
        }
        if (status.TextLayout.Height > status.MinHeight) { problems.Add($"not found: the status needs {status.TextLayout.Height:0} px, {status.MinHeight:0} px reserved"); }
        if (Math.Abs(IpTop() - scanTop) > 0.5 || Math.Abs(idleTop - scanTop) > 0.5) { problems.Add($"the IP box moves: {idleTop:0} {scanTop:0} {IpTop():0}"); }

        vm.ScanFoundNothing = false;
        vm.Status = idle;
        Pump();
        return problems;
    }

    /// <summary>Shows the USB button, as on Android. Nothing taps it.</summary>
    private sealed class NoUsb : IMobileUsbConnector
    {
        public bool IsDeviceAttached => false;
        public Task<UsbConnectResult> ConnectAsync(Func<TakeOverQuestion, CancellationToken, Task<bool>> askToTakeOver) => throw new NotSupportedException();
    }
}
