using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Desktop: a long notice over the plot wraps inside its box ----
    //
    // The text stood beside its icon in a horizontal StackPanel, which gives it endless room, so it never
    // wrapped and the box cut it: "No data from ... If another program uses the devi". This check shows
    // both notices with a long device name at 1440x900 and at the smallest window, and requires
    // the whole text inside the box. It saves no screen, and puts the notices and the window back.
    private static void CheckNoticeTextWraps(Window? main)
    {
        const string name = "livegraph-notice-wraps";
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var stall = typeof(DaqifiViewModel).GetField("_streamStallMessage", hidden);
        if (main?.DataContext is not DaqifiViewModel vm || stall is null || MinimumWindowSize(main) is not { } minimum)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no MainWindow DaqifiViewModel, _streamStallMessage or minimum size");
            return;
        }

        const string device = "Test stand 4, left bearing, E898";
        void Show(string stallText, string cardText)
        {
            stall.SetValue(vm, stallText);
            Set(vm, nameof(DaqifiViewModel.CardLogRetryMessage), cardText);
            foreach (var changed in new[] { nameof(vm.StreamStallMessage), nameof(vm.IsStreamStalled), nameof(vm.CardLogRetryMessage), nameof(vm.IsCardLogRetried) })
            {
                typeof(DaqifiViewModel).GetMethod("OnPropertyChanged", hidden, [typeof(string)])!.Invoke(vm, [changed]);
            }

            Pump();
        }

        try
        {
            Set(vm, "SelectedIndex", 0);
            Show($"No data from {device} for 5 s. Check the USB cable. If another program uses the device, stop it there.",
                $"{device} did not start the log on its SD card the first time. The app starts it again now, which can take some seconds.");
            foreach (var (width, height) in new[] { DesktopSize, minimum })
            {
                Resize(main, width, height);
                foreach (var id in new[] { "StreamStallText", "CardLogRetryText" })
                {
                    var text = main.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == id);
                    var box = text?.FindAncestorOfType<Border>();
                    var end = box is null ? null : text!.TranslatePoint(new Point(text.Bounds.Width, text.Bounds.Height), box);
                    var problem = text is not { IsEffectivelyVisible: true } || end is null ? "is not shown"
                        : end.Value.X > box!.Bounds.Width + 0.5 || end.Value.Y > box.Bounds.Height + 0.5
                            ? $"ends at {end.Value.X:0} x {end.Value.Y:0}, the box at {box.Bounds.Width:0} x {box.Bounds.Height:0}"
                        : text.TextLayout.Height > text.Bounds.Height + 0.5 ? "is cut" : null;
                    if (problem is not null) { _failed = true; }
                    Console.WriteLine($"[{(problem is null ? "OK" : "FAIL")}]   {name} {id} {width}x{height}: {problem ?? "the whole text is in its box"}");
                }
            }
        }
        finally
        {
            Show("", "");
            Resize(main, DesktopSize.Width, DesktopSize.Height);
        }
    }
}
