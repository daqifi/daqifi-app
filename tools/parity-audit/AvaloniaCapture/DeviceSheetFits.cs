using System.Globalization;
using System.Net;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Device.WiFiDevice;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the Device sheet shows the whole text of each button and the address ----
    //
    // On a Galaxy A16 (384 dp wide) at 1.3x text, the Device sheet cut "STREAM TO APP" to
    // "STREAM TO APF": the text was wider than its half of the LOGGING MODE row, and the pill
    // clipped it. No unit test can see that: it is a question of text measurement, and the test
    // project builds no controls.
    //
    // This check opens the real Device sheet for a WiFi device in its own window, at 384 x 800,
    // 360 x 740 and 820 x 360, at font scale 1.0 and 1.3 (FontScale.Max). For each visible
    // button with text, the widest line of the text must fit in the button's width less its
    // padding and border, and no line can end in an ellipsis. The device address must also be
    // whole on the sheet: the device bar on Live Graph can cut the address at 1.3x (the firmware
    // comes first there, #1020), and the sheet, which the bar opens, is where the full address
    // shows. It uses its own window and its own sheet view-model, registers no device and saves
    // no screen, so the captures are unchanged.
    private static void CheckDeviceSheetFits(MobileMainView mobile)
    {
        const string name = "device-sheet-fits";
        const string address = "192.168.1.30";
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
                foreach (var (width, height) in new[] { (384, 800), (360, 740), (820, 360) })
                {
                    var device = new DaqifiStreamingDevice(IPAddress.Parse(address), 9760, "Nyquist 1 E898");
                    var sheet = new MobileDeviceSheetViewModel(shell, device);
                    var view = new DeviceMobileView { DataContext = sheet };
                    var host = new Window
                    {
                        SizeToContent = SizeToContent.Manual,
                        WindowDecorations = WindowDecorations.None,
                        Content = view,
                    };
                    try
                    {
                        // On the window, not the application: the captures read the application's
                        // sizes, which must stay at 1.0.
                        FontScale.Apply(host.Resources, scale);
                        Resize(host, width, height);
                        var label = $"{width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)}";
                        var problems = view.GetVisualDescendants().OfType<Button>()
                            .Where(b => b.IsEffectivelyVisible)
                            .Select(ButtonTextClipped)
                            .OfType<string>()
                            .ToList();
                        var shown = view.GetVisualDescendants().OfType<TextBlock>()
                            .FirstOrDefault(b => b.IsEffectivelyVisible && b.Text == address);
                        if (shown is null || TextClipped(shown, shown.Bounds.Width) is not null)
                        {
                            problems.Add($"the address {address} is {(shown is null ? "not shown" : "cut")}");
                        }

                        if (problems.Count > 0) { _failed = true; }
                        Console.WriteLine(problems.Count == 0
                            ? $"[OK]   {name} {label}: the text of each button fits its button, and the address is whole"
                            : $"[FAIL] {name} {label}: {string.Join("; ", problems)}");
                    }
                    finally
                    {
                        host.Close();
                        view.DataContext = null;
                        sheet.Dispose();
                        Pump();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    /// <summary>
    /// Null when the text of <paramref name="button"/> fits inside it, else what is wrong. A button
    /// with no text (an icon) passes.
    /// </summary>
    private static string? ButtonTextClipped(Button button)
    {
        if (button.Content is not (string or TextBlock)) { return null; }
        var text = button.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
        if (text is null) { return $"button '{button.Content}' shows no text"; }
        var room = button.Bounds.Width - button.Padding.Left - button.Padding.Right
                   - button.BorderThickness.Left - button.BorderThickness.Right;
        return TextClipped(text, room) is { } problem ? $"button '{text.Text}': {problem}" : null;
    }

    /// <summary>Null when every line of <paramref name="text"/> is whole and fits in <paramref name="room"/> px.</summary>
    private static string? TextClipped(TextBlock text, double room)
    {
        var lines = text.TextLayout.TextLines;
        if (lines.Any(l => l.HasCollapsed)) { return "ends in an ellipsis"; }
        var widest = lines.Count == 0 ? 0 : lines.Max(l => l.Width);
        return widest > room + 0.5
            ? string.Create(CultureInfo.InvariantCulture, $"needs {widest:0.0} px, has {room:0.0} px")
            : null;
    }
}
