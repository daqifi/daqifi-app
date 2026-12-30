using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.View.Flyouts;
using Daqifi.Desktop.ViewModels;

// The mouse wheel over a box of a panel that scrolls: DATA FORMAT in the Devices drawer, and the three
// boxes of Plot Settings. Both run at the end of the mode-change-mid-session state, which has the
// drawer open. A closed Avalonia ComboBox that has the focus takes the next or the previous item on
// each notch, so a scroll of the panel changed the setting that the user just made.

internal static partial class HeadlessBench
{
    /// <summary>
    /// LOG-MODE/format-wheel: the user picks JSON in DATA FORMAT with the mouse, and then turns the wheel
    /// with the pointer over the box. The drawer must scroll, and the format must stay: the next SD log
    /// was in another format.
    /// </summary>
    private static void RunFormatWheelCheck(Window main, DaqifiViewModel shell)
    {
        shell.SelectedLoggingMode = "Log to Device";
        PumpFor(TimeSpan.FromMilliseconds(300));
        var box = ByAutomationId(main, "SdCardFormatSelector") as ComboBox
            ?? throw new InvalidOperationException("the DATA FORMAT box is not in the drawer");

        var (ok, seen) = PickThenTurnTheWheel(main, box, SettingChoice.SdCardFormats[1],
            () => SettingChoice.SdCardFormats.Single(choice => choice.Value.Equals(shell.SelectedSdCardLogFormat)));

        Step(1, "LOG-MODE", "format-wheel", ok, seen, Capture(main, "t1-logmode-format-wheel"));
        shell.SelectedSdCardLogFormat = SdCardLogFormat.Protobuf;
    }

    /// <summary>
    /// LOG-MODE/plot-settings-wheel: the same for the boxes of Plot Settings, at the minimum height of
    /// the window, where the panel scrolls.
    /// </summary>
    private static void RunPlotSettingsWheelCheck(Window main, DaqifiViewModel shell)
    {
        var (height, plot) = (main.Height, shell.Plotter);
        var (display, window, labels) = (plot.Display, plot.TimeWindow, plot.TimeLabels);
        main.Height = main.MinHeight;
        shell.OpenLiveGraphSettingsCommand.Execute(null);
        PumpFor(TimeSpan.FromMilliseconds(500));
        var panel = main.GetVisualDescendants().OfType<LiveGraphFlyout>().Single();
        ComboBox Box(string name) => panel.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == name);

        // The second of its items each time, so that a notch in either direction has an item to go to.
        // MODE comes last: Sweep switches TIME LABELS off.
        var results = new[]
        {
            PickThenTurnTheWheel(main, Box("Time window"), LiveGraphWindow.All[1], () => plot.TimeWindow),
            PickThenTurnTheWheel(main, Box("Time labels"), LiveGraphTimeLabels.All[1], () => plot.TimeLabels),
            PickThenTurnTheWheel(main, Box("Display mode"), LiveGraphDisplay.All[1], () => plot.Display)
        };

        Step(1, "LOG-MODE", "plot-settings-wheel", results.All(result => result.Ok),
             string.Join(" | ", results.Select(result => result.Seen)), Capture(main, "t1-logmode-plot-settings-wheel"));
        (plot.Display, plot.TimeWindow, plot.TimeLabels) = (display, window, labels);
        shell.CloseLiveGraphSettingsCommand.Execute(null);
        main.Height = height;
        PumpFor(TimeSpan.FromMilliseconds(500));
    }

    /// <summary>
    /// Picks <paramref name="wanted"/> in <paramref name="box"/> with the mouse, then turns the wheel one
    /// notch down and one up over the closed box. Right when the panel scrolls both times and
    /// <paramref name="setting"/> stays.
    /// </summary>
    private static (bool Ok, string Seen) PickThenTurnTheWheel(Window main, ComboBox box, object wanted, Func<object?> setting)
    {
        var panel = box.FindAncestorOfType<ScrollViewer>()!;
        // In the middle, so that the panel can scroll in both directions where it has the room.
        void ToTheMiddle()
        {
            panel.Offset = panel.Offset.WithY(
                panel.Offset.Y + box.TranslatePoint(default, panel)!.Value.Y - panel.Viewport.Height / 2);
            PumpFor(TimeSpan.FromMilliseconds(100));
        }

        ToTheMiddle();
        Click(main, box);
        var item = main.GetVisualDescendants().OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.IsEffectivelyVisible && Equals(i.DataContext, wanted));
        var picked = item is null ? $"the list shows no {wanted}" : Click(main, item);
        var start = setting();
        var focused = box.IsFocused;

        var turns = new List<string>();
        var ok = item is not null && Equals(start, wanted) && !box.IsDropDownOpen;
        foreach (var delta in new[] { -1, 1 })
        {
            ToTheMiddle();
            // The first box of a panel is at its top: scroll down a little, or a notch up has no room.
            if (delta > 0 && panel.Offset.Y < 1)
            {
                panel.Offset = panel.Offset.WithY(20);
                PumpFor(TimeSpan.FromMilliseconds(100));
            }

            var before = panel.Offset.Y;
            main.MouseWheel(box.TranslatePoint(new Point(box.Bounds.Width / 2, box.Bounds.Height / 2), main)!.Value, new Vector(0, delta));
            PumpFor(TimeSpan.FromMilliseconds(100));
            var moved = panel.Offset.Y - before;
            ok &= Equals(setting(), start) && Math.Sign(moved) == -delta;
            turns.Add($"wheel {(delta < 0 ? "down" : "up")}: {setting()}, the panel moved {moved:F0} px");
        }

        return (ok, $"{AutomationProperties.GetName(box)}: {wanted} picked with the mouse ({picked}): {start}, " +
                    $"the box has the focus={focused}. {string.Join(". ", turns)}");
    }
}
