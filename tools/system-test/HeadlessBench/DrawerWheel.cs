using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.ViewModels;

// The mouse wheel over the DATA FORMAT box of the Devices drawer. It runs at the end of the
// mode-change-mid-session state, which has the drawer open.

internal static partial class HeadlessBench
{
    /// <summary>
    /// LOG-MODE/format-wheel: the user picks JSON in DATA FORMAT with the mouse, and then turns the wheel
    /// with the pointer over the box. The drawer must scroll, and the format must stay. A closed Avalonia
    /// <see cref="ComboBox"/> that has the focus takes the next or the previous item on each notch, so
    /// the next SD log was in another format.
    /// </summary>
    private static void RunFormatWheelCheck(Window main, DaqifiViewModel shell)
    {
        shell.SelectedLoggingMode = "Log to Device";
        PumpFor(TimeSpan.FromMilliseconds(300));
        var box = ByAutomationId(main, "SdCardFormatSelector") as ComboBox
            ?? throw new InvalidOperationException("the DATA FORMAT box is not in the drawer");
        var drawer = box.FindAncestorOfType<ScrollViewer>()!;
        Click(main, box);
        var item = main.GetVisualDescendants().OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.IsEffectivelyVisible && i.DataContext is SdCardLogFormat.Json);
        var picked = item is null ? "the list shows no JSON" : Click(main, item);
        var start = shell.SelectedSdCardLogFormat;
        var focused = box.IsFocused;

        var turns = new List<string>();
        var ok = item is not null && start == SdCardLogFormat.Json && !box.IsDropDownOpen;
        foreach (var delta in new[] { -1, 1 })
        {
            // In the middle, so that the drawer can scroll in both directions.
            drawer.Offset = drawer.Offset.WithY(drawer.Offset.Y + box.TranslatePoint(default, drawer)!.Value.Y - drawer.Viewport.Height / 2);
            PumpFor(TimeSpan.FromMilliseconds(100));
            var before = drawer.Offset.Y;
            main.MouseWheel(box.TranslatePoint(new Point(box.Bounds.Width / 2, box.Bounds.Height / 2), main)!.Value, new Vector(0, delta));
            PumpFor(TimeSpan.FromMilliseconds(100));
            var moved = drawer.Offset.Y - before;
            ok &= shell.SelectedSdCardLogFormat == start && Math.Sign(moved) == -delta;
            turns.Add($"wheel {(delta < 0 ? "down" : "up")}: {shell.SelectedSdCardLogFormat}, the drawer moved {moved:F0} px");
        }

        Step(1, "LOG-MODE", "format-wheel", ok,
             $"JSON picked with the mouse ({picked}): {start}, the box has the focus={focused}. {string.Join(". ", turns)}",
             Capture(main, "t1-logmode-format-wheel"));
        shell.SelectedSdCardLogFormat = SdCardLogFormat.Protobuf;
    }
}
