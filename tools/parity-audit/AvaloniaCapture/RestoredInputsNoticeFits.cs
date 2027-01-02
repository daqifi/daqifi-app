using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- The notice that the inputs of an earlier run are on again: whole on the desktop and on the phone ----
    //
    // Its text, START CLEAN and the close button must be on the screen, with no one over another, at each
    // window size, and on the phone at the smallest and the largest text. The page of the phone scrolls, so
    // there only the sides count. The notice is the app's own, for two boards whose inputs are not on yet,
    // which is its longest text. START CLEAN must close it. It saves no screen.
    private static void CheckRestoredInputsNoticeFits(Window window, RestoredInputsNotice notice, Control root,
        (int Width, int Height)[] sizes, double[] scales, Action select)
    {
        const string name = "restored-inputs-notice";
        var add = typeof(RestoredInputsNotice).GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Show()
        {
            foreach (var board in new[] { "Nyquist 1", "Nyquist 3" })
            {
                var device = new PosedSerialDevice { Name = board };
                for (var i = 0; i < 8; i++) { device.DataChannels.Add(new AnalogChannel(device, new Daqifi.Core.Channel.AnalogChannel(i))); }
                add.Invoke(notice, [(IStreamingDevice)device, device.DataChannels.ToList(), (Action)(static () => { })]);
            }
        }

        var (savedWidth, savedHeight) = ((int)window.Width, (int)window.Height);
        try
        {
            select();
            foreach (var (width, height) in sizes)
            foreach (var scale in scales)
            {
                FontScale.ApplyToApplication(scale);
                Resize(window, width, height);
                Show();
                Pump();

                var problems = new List<string>();
                var box = root.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "RestoredInputsNotice");
                var text = box?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == notice.Text);
                var buttons = box?.GetVisualDescendants().OfType<Button>().ToList() ?? [];
                if (box is not { IsEffectivelyVisible: true } || text is null || buttons.Count != 2)
                {
                    problems.Add($"not shown: box {box?.IsEffectivelyVisible}, text {text?.Text}, {buttons.Count} buttons");
                }
                else
                {
                    Rect On(Control control) => new(control.TranslatePoint(default, window) ?? default, control.Bounds.Size);
                    Control[] parts = [text, .. buttons];
                    foreach (var part in parts)
                    {
                        var at = On(part);
                        var what = part is Button button ? AutomationProperties.GetName(button) ?? "START CLEAN" : "text";
                        if (at.Left < 0 || at.Right > width || at.Width < 24) { problems.Add($"{what} is cut at the side: {at}"); }
                        if (scales.Length == 1 && (at.Top < 0 || at.Bottom > height)) { problems.Add($"{what} is off the window: {at}"); }
                        if (parts.Any(other => other != part && On(other).Intersects(at))) { problems.Add($"{what} is over another part"); }
                    }

                    var lines = text.TextLayout.TextLines.Count;
                    if (lines > 4) { problems.Add($"the text has {lines} lines"); }
                    buttons[0].Command!.Execute(null);
                    Pump();
                    if (notice.IsShown || box.IsEffectivelyVisible) { problems.Add("START CLEAN does not close it"); }
                }

                if (problems.Count > 0) { _failed = true; }
                Console.WriteLine($"[{(problems.Count == 0 ? "OK" : "FAIL")}]{(problems.Count == 0 ? "  " : "")} {name} {width}x{height} " +
                                  $"@{scale.ToString("0.0", CultureInfo.InvariantCulture)}x {string.Join("; ", problems)}");
                notice.DismissCommand.Execute(null);
            }
        }
        finally
        {
            notice.DismissCommand.Execute(null);
            FontScale.ApplyToApplication(FontScale.Min);
            Resize(window, savedWidth, savedHeight);
            Pump();
        }
    }

    private static void CheckRestoredInputsNoticeFits(Window? main)
    {
        if (main?.DataContext is not DaqifiViewModel vm || MinimumWindowSize(main) is not { } minimum)
        {
            _failed = true;
            Console.WriteLine("[FAIL] restored-inputs-notice: no MainWindow DaqifiViewModel or minimum size");
            return;
        }

        CheckRestoredInputsNoticeFits(main, vm.RestoredInputs, main, [DesktopSize, minimum], [FontScale.Min], () => Set(vm, "SelectedIndex", 0));
    }

    private static void CheckRestoredInputsNoticeFits(MobileMainView mobile, Window host)
    {
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        if (shell?.DataContext is not MobileShellViewModel vm)
        {
            _failed = true;
            Console.WriteLine("[FAIL] restored-inputs-notice: no StreamView view model");
            return;
        }

        var wasConnected = vm.IsConnected;
        vm.IsConnected = true;
        try
        {
            CheckRestoredInputsNoticeFits(host, vm.RestoredInputs, shell, [(384, 800), (320, 568), (874, 402)],
                [FontScale.Min, FontScale.Max], static () => { });
        }
        finally
        {
            vm.IsConnected = wasConnected;
            Pump();
        }
    }
}
