using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: no text of a page is over a different text or a button ----
    //
    // In Channels, "0 / 4 ACTIVE" went below SELECT ALL on a narrow phone with large text. A row with
    // a text and a button gave the text no limit, and the row draws a text that is too wide.
    //
    // This check hosts Channels with 16 of 16 channels on, which makes the longest count, and Profiles,
    // at the usual phone widths. As with phone-controls-aligned, it uses its own windows and saves no screen.
    private static void CheckPhoneHeadersFit()
    {
        const string name = "phone-headers-fit";
        try
        {
            foreach (var scale in new[] { 1.0, 1.15, FontScale.Max })
            {
                foreach (var (width, height) in new[] { (320, 640), (360, 740), (384, 800), (412, 892), (820, 360) })
                {
                    var label = $"{width}x{height} font {scale.ToString("0.0#", CultureInfo.InvariantCulture)}";
                    var vm = new ChannelsPaneViewModel(null);
                    Pose(vm);
                    foreach (var tile in vm.AnalogInputs.Concat(vm.DigitalInputs)) { ((PosedChannel)tile.Channel).SetActive(true); }
                    (vm.ActiveAnalogCount, vm.ActiveDigitalInCount) = (16, 16);
                    var channels = new ChannelsMobileView { DataContext = vm };
                    InPhoneWindow(channels, width, height, scale, () => ReportTexts(name, $"{label} Channels", channels));
                    vm.Dispose();

                    var profiles = new ProfilesPaneViewModel();
                    PoseProfiles(profiles, PinNames);
                    profiles.Profiles.Add(profiles.SelectedProfile!);
                    profiles.IsDrawerOpen = false;
                    (profiles.ActiveProfileName, profiles.IsLoggingActive) = (LongName, true);
                    var page = new ProfilesMobileView { DataContext = profiles };
                    InPhoneWindow(page, width, height, scale, () => ReportTexts(name, $"{label} Profiles", page));
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static void ReportTexts(string name, string label, Control page)
    {
        var problems = TextsOverOthers(page);
        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine(problems.Count == 0
            ? $"[OK]   {name} {label}: no text is over a different one"
            : $"[FAIL] {name} {label}: {string.Join("; ", problems)}");
    }

    /// <summary>The texts that are drawn over a different text, or over a button that they are not in.</summary>
    private static List<string> TextsOverOthers(Control page)
    {
        var texts = page.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(ShownText(t)))
            .Select(t => (Block: t, Shows: DrawnPart(t, new Size(t.TextLayout.TextLines.Max(l => l.Width), t.TextLayout.Height), page)))
            .Where(t => t.Shows is { Width: > 0, Height: > 0 }).ToList();
        var buttons = page.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        var problems = new List<string>();
        foreach (var (block, shows) in texts)
        {
            problems.AddRange(texts.Where(t => t.Block != block && t.Shows.Intersects(shows))
                .Select(t => $"'{ShownText(block)}' is over '{ShownText(t.Block)}'"));
            problems.AddRange(buttons.Where(b => !b.IsVisualAncestorOf(block) && DrawnPart(b, b.Bounds.Size, page).Intersects(shows))
                .Select(b => $"'{ShownText(block)}' is over the button {b.Content}"));
        }

        return [.. problems.Distinct()];
    }

    /// <summary>The part of the control that the controls around it do not clip, less one pixel at each side.</summary>
    private static Rect DrawnPart(Control control, Size size, Control page)
    {
        var part = new Rect(control.TranslatePoint(default, page) ?? default, size).Deflate(1);
        foreach (var around in control.GetVisualAncestors().OfType<Control>().TakeWhile(a => a != page).Where(a => a.ClipToBounds))
        {
            part = part.Intersect(new Rect(around.TranslatePoint(default, page) ?? default, around.Bounds.Size));
        }

        return part;
    }
}
