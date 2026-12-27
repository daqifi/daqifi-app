using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;

internal static partial class AvaloniaCapture
{
    // ---- Both heads: a web link that cannot open shows its address (#1417) ----
    //
    // This check shows the answer over the Settings page of the phone, and in a window of the smallest
    // desktop size. Each text and the button must be whole on the screen. It taps the button, reads the
    // clipboard, and closes the answer as the Back gesture does. It opens no link and saves no screen.
    private static void CheckWebLinkAnswerInView(MobileMainView mobile, Window host)
    {
        const string name = "web-link-answer-in-view";
        var settings = mobile.FindControl<Control>("SettingsOverlay")!;
        try
        {
            settings.IsVisible = true;
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (360, 800), (320, 640), (820, 360) })
                {
                    Resize(host, width, height);
                    ReportWebLinkAnswer($"{name} phone {width}x{height}", scale, mobile);
                }
                var button = new Button { Content = "HELP" };
                InPhoneWindow(new Panel { Children = { button } }, 720, 480, scale,
                    () => ReportWebLinkAnswer($"{name} desktop 720x480", scale, button));
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally
        {
            WebLinkAnswer.CloseOpen();
            settings.IsVisible = false;
            FontScale.ApplyToApplication(1.0);
            Resize(host, 820, 360);
        }
    }

    private static void ReportWebLinkAnswer(string at, double scale, Control clicked)
    {
        // The longest address of the app is the one of a firmware release.
        const string address = "https://github.com/daqifi/daqifi-nyquist-firmware/releases/tag/v3.10.0-beta.12";
        var top = TopLevel.GetTopLevel(clicked)!;
        var problems = new List<string>();
        WebLinkAnswer.Show(address, clicked);
        Pump();
        var answer = top.GetVisualDescendants().OfType<WebLinkAnswer>().SingleOrDefault();
        if (answer is null)
        {
            problems.Add("no answer shows");
        }
        else
        {
            var texts = answer.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
            if (texts.All(t => t.Text != address)) { problems.Add("the address does not show"); }
            problems.AddRange(texts.Where(t => !IsInside(t, top) || TextClipped(t, t.Bounds.Width) is not null).Select(t => $"'{t.Text}' is not whole"));
            var copy = answer.GetVisualDescendants().OfType<Button>().Single();
            if (!IsInside(copy, top)) { problems.Add("the button is not whole"); }
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            if (copy.Content as string != "Copied" || top.Clipboard?.TryGetTextAsync().GetAwaiter().GetResult() != address)
            {
                problems.Add($"after a tap the button says '{copy.Content}'");
            }
            if (!WebLinkAnswer.CloseOpen()) { problems.Add("Back does not close it"); }
            Pump();
            if (TopLevel.GetTopLevel(answer) is not null) { problems.Add("it stays after Back"); }
        }

        if (problems.Count > 0) { _failed = true; }
        var label = string.Create(CultureInfo.InvariantCulture, $"{at} font {scale:0.0}");
        Console.WriteLine(problems.Count == 0
            ? $"[OK]   {label}: the address and the button show, and the button copies it"
            : $"[FAIL] {label}: {string.Join("; ", problems)}");
    }
}
