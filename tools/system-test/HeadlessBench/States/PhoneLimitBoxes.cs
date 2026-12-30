using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.SignalLab.Views;

internal static partial class HeadlessBench
{
    /// <summary>
    /// LAB-LOOK/phone-limit-boxes: the limits of a recording on the phone, with and without the on-screen keyboard. On a
    /// Galaxy A16 the LEVEL box showed "2." for "2.5" and the title HYSTERESIS was cut, and with the keyboard open the box
    /// was gone. The host has the size of the page above the keyboard.
    /// </summary>
    private static void CheckPhoneLimitBoxes(Window host, LoggedSessionsMobileView page, LoggedSessionsMobileViewModel viewer, int id)
    {
        var (width, height, level) = (host.Width, host.Height, viewer.Lab.Limits.LevelText);
        foreach (var (w, h, hasKeyboard) in new[] { (384, 660, false), (360, 560, false), (360, 500, false), (320, 568, false), (320, 470, false), (740, 307, false), (384, 390, true), (360, 230, true), (740, 125, true) })
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                FontScale.Apply(host.Resources, scale);
                KeyboardState.SetIsOpen(page, hasKeyboard);
                (host.Width, host.Height) = (w, h);
                PumpFor(TimeSpan.FromMilliseconds(200));
                var problems = new List<string>();
                var limits = host.GetVisualDescendants().OfType<LimitsView>().Single();
                foreach (var box in limits.GetVisualDescendants().OfType<TextBox>().Where(b => AutomationProperties.GetName(b)?.EndsWith("of the limit", StringComparison.Ordinal) == true).ToList())
                {
                    var name = AutomationProperties.GetName(box);
                    box.Focus();
                    box.BringIntoView();
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    var place = new Rect(box.Bounds.Size).TransformToAABB(box.TransformToVisual(host)!.Value);
                    if (!box.IsFocused || !box.IsEffectivelyVisible || !new Rect(host.Bounds.Size).Contains(place)) { problems.Add($"'{name}' is at {place}"); }
                    var last = box.Text;
                    box.Text = "-12.5";
                    PumpFor(TimeSpan.FromMilliseconds(50));
                    var text = box.GetVisualDescendants().OfType<TextPresenter>().Single();
                    if (text.TextLayout.WidthIncludingTrailingWhitespace > text.GetVisualParent()!.Bounds.Width + 0.5)
                    {
                        problems.Add($"'{name}' has {text.GetVisualParent()!.Bounds.Width:F0} px for a text of {text.TextLayout.WidthIncludingTrailingWhitespace:F0}");
                    }

                    box.Text = last;
                }

                foreach (var text in limits.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.TextWrapping == Avalonia.Media.TextWrapping.NoWrap))
                {
                    if (text.TextLayout.WidthIncludingTrailingWhitespace > text.Bounds.Width + 0.5) { problems.Add($"'{text.Text}' is cut"); }
                }

                // The table can never be out of sight: at least one whole row is.
                var rows = limits.GetVisualDescendants().OfType<ListBox>().Single(l => AutomationProperties.GetAutomationId(l) == "LimitRows");
                var firstRow = rows.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault();
                var shown = rows.Bounds.Height;
                if (firstRow == null || shown + 0.5 < firstRow.Bounds.Height || firstRow.Bounds.Height < 43.5) { problems.Add($"the table has {shown:F0} px, a row {firstRow?.Bounds.Height:F0}"); }

                var at = $"{w}x{h}{(hasKeyboard ? "-keyboard" : "")}-{scale:0.0}-{id}";
                Step(1, "LAB-LOOK", $"phone-limit-boxes-{at}", problems.Count == 0,
                    problems.Count == 0 ? "both boxes, one row and all texts are whole" : string.Join("; ", problems.Distinct()), Capture(host, $"lab-phone-limit-boxes-{at}"), 0);
            }
        }

        FontScale.Apply(host.Resources, 1.0);
        KeyboardState.SetIsOpen(page, false);
        viewer.Lab.Limits.LevelText = level;
        (host.Width, host.Height) = (width, height);
        PumpFor(TimeSpan.FromMilliseconds(300));
    }
}
