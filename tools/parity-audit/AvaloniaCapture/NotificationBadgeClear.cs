using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Models;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the notification count is on the bell, not on the word NOTIFICATIONS (#1305) ----
    //
    // The count was at the top right of the icon AND the word, so it covered the last letters.
    //
    // This check shows the phone's top bar with 0, 1, 12 and 100 notifications, at 360, 326 and
    // 320 px wide and in landscape, at font scale 1.0 and 1.3 (FontScale.Max). The badge must be on the bell
    // and clear of the word, and the three buttons must be whole and inside the bar. A small
    // split-screen or pop-up window may show the icons without the words, but each must still have
    // a target 48 px wide, take a tap, and have a name for a screen reader. It runs after the last
    // mobile capture and puts the list and the text size back.
    private static void CheckNotificationBadgeClear(MobileMainView mobile, Window host)
    {
        const string name = "notification-badge-clear";
        var bar = mobile.FindControl<StackPanel>("TopCommandBar");
        if (bar?.DataContext is not MobileNotificationsViewModel notifications)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no TopCommandBar, or no notifications view model on it");
            return;
        }

        var listed = notifications.NotificationList.ToList();
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                FontScale.Apply(host.Resources, scale);
                foreach (var (width, height) in new[] { (360, 740), (326, 700), (320, 640), (820, 360),
                    (300, 280), (260, 416), (250, 360) })
                {
                    Resize(host, width, height);
                    foreach (var (count, badge) in new[] { (0, null), (1, "1"), (12, "12"), (100, "99+") })
                    {
                        notifications.Clear();
                        for (var i = 0; i < count; i++) { notifications.Add(new Notifications { Message = $"Notice {i}" }); }
                        Pump();
                        var label = $"{width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)} count {count}";
                        var problem = BadgeProblem(bar, badge, wordsNeeded: width >= 320);
                        if (problem is not null) { _failed = true; }
                        Console.WriteLine(problem is null
                            ? $"[OK]   {name} {label}: the {(bar.Classes.Contains("iconsOnly") ? "icons" : "words")} are whole, and the count is on the bell"
                            : $"[FAIL] {name} {label}: {problem}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally
        {
            notifications.Clear();
            foreach (var notice in Enumerable.Reverse(listed)) { notifications.Add(notice); }
            FontScale.Apply(host.Resources, 1.0);
            Pump();
        }
    }

    private static string? BadgeProblem(StackPanel bar, string? expected, bool wordsNeeded)
    {
        var area = (Visual)bar.GetVisualParent()!;
        Rect In(Visual v) => new(v.TranslatePoint(default, area)!.Value, v.Bounds.Size);

        var root = TopLevel.GetTopLevel(bar)!;
        var buttons = bar.Children.OfType<Button>().ToList();
        var words = bar.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("topCommandLabel")).ToList();
        if (buttons.Count != 3 || words.Count != 3) { return $"{buttons.Count} buttons and {words.Count} words"; }
        var shown = words.Count(w => w.IsVisible);
        if (shown != 3 && (wordsNeeded || shown != 0)) { return $"only {shown} of the 3 words show"; }
        foreach (var (button, word) in buttons.Zip(words))
        {
            if (In(button).Left < 0 || In(button).Right > area.Bounds.Width)
            {
                return FormattableString.Invariant(
                    $"{word.Text} is at x = {In(button).Left:0.#} to {In(button).Right:0.#}, and the bar is {area.Bounds.Width:0} px wide");
            }
            // The bar cuts what is outside it, so a tap near each end of the button must reach it.
            foreach (var x in new[] { 1, button.Bounds.Width / 2, button.Bounds.Width - 1 })
            {
                var at = button.TranslatePoint(new Point(x, button.Bounds.Height / 2), root)!.Value;
                if ((root.InputHitTest(at) as Visual)?.FindAncestorOfType<Button>(includeSelf: true) != button)
                {
                    return $"a tap at x = {at.X:0} does not reach {word.Text}";
                }
            }

            if (word.IsVisible)
            {
                if (TextClipped(word, word.Bounds.Width) is { } clipped) { return clipped; }
                continue;
            }

            if (button.Bounds.Width < 48) { return $"the {word.Text} icon button is {button.Bounds.Width:0.#} px wide"; }
            if (string.IsNullOrEmpty(AutomationProperties.GetName(button))) { return $"the {word.Text} icon button has no accessible name"; }
        }

        var count = buttons[0].GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.IsEffectivelyVisible && !t.Classes.Contains("topCommandLabel") && t.Text is [>= '0' and <= '9', ..]);
        if (expected is null) { return count is null ? null : $"the badge shows {count.Text}"; }
        if (count?.Text != expected) { return $"the badge shows {count?.Text ?? "nothing"}, not {expected}"; }

        var badge = In(count.FindAncestorOfType<Border>()!);
        var bell = In(buttons[0].GetVisualDescendants().OfType<Optris.Icons.Avalonia.Icon>().Single());
        if (words[0].IsVisible && badge.Intersects(In(words[0]))) { return $"the badge at {badge} covers the word at {In(words[0])}"; }
        if (!badge.Intersects(bell)) { return $"the badge at {badge} is not on the bell at {bell}"; }
        if (!badge.Contains(In(count))) { return $"{expected} at {In(count)} is not inside its badge at {badge}"; }
        return null;
    }
}
