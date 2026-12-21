using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: an export or a share shows its percentage in the bar, and Cancel (#1327) ----
    //
    // The bar of the phone Logged Data overlay moved from side to side while the text said 72%, and
    // there was no Cancel. This check hosts the phone view in portrait and in landscape, at font
    // scale 1.0 and 1.3, and poses a share at 72%: the bar must be filled to 72%, and Cancel must
    // be whole inside the window and at least 44 px high. A delete has no percentage: its bar must
    // move, with no Cancel. It uses its own window and saves no screen.
    private static void CheckBusyOverlayInView()
    {
        const string name = "busy-overlay-in-view";
        const int percent = 72;
        var vm = new LoggedSessionsMobileViewModel();
        var view = new LoggedSessionsMobileView { DataContext = vm };
        var host = new Window
        {
            SizeToContent = SizeToContent.Manual,
            WindowDecorations = WindowDecorations.None,
            Content = view,
        };
        try
        {
            // The first load of the list ends with IsBusy false, so it must end before the pose.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while ((!vm.Loaded || vm.IsBusy) && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }

            foreach (var scale in new[] { FontScale.Min, FontScale.Max })
            {
                FontScale.Apply(host.Resources, scale);
                foreach (var (width, height) in new[] { (384, 800), (820, 360) })
                {
                    Resize(host, width, height);
                    foreach (var share in new[] { true, false })
                    {
                        vm.IsBusy = true;
                        vm.CanCancelBusy = share;
                        vm.IsBusyBarMoving = !share;
                        vm.BusyPercent = share ? percent : 0;
                        vm.BusyMessage = share ? $"Preparing to share… {percent}%" : "Deleting…";
                        Pump();

                        var problem = BusyOverlayProblem(view, host, share ? percent : null);
                        if (problem is not null) { _failed = true; }
                        var label = $"{width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)} {(share ? "share" : "delete")}";
                        Console.WriteLine(problem is null ? $"[OK]   {name} {label}" : $"[FAIL] {name} {label}: {problem}");
                        vm.IsBusy = false;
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
            host.Close();
            view.DataContext = null;
            Pump();
        }
    }

    /// <summary>What is wrong with the overlay, or null. <paramref name="percent"/> is null for an
    /// operation with no percentage, which has no Cancel.</summary>
    private static string? BusyOverlayProblem(LoggedSessionsMobileView view, Window host, int? percent)
    {
        var cancel = Find<Button>(view, "LoggedSessionsCancelButton");
        var bar = view.GetVisualDescendants().OfType<ProgressBar>().SingleOrDefault(b => b.IsEffectivelyVisible);
        if (bar is null) { return "not one progress bar shows"; }
        if (percent is null)
        {
            return cancel is not null ? "Cancel shows" : bar.IsIndeterminate ? null : "the bar does not move";
        }

        if (cancel is null) { return "no Cancel shows"; }
        if (OutsideWindow(cancel, host) is { } outside) { return outside; }
        if (cancel.Bounds.Height < 44) { return $"Cancel is {cancel.Bounds.Height:0} px high"; }
        if (bar.IsIndeterminate) { return "the bar moves from side to side"; }
        var filled = bar.GetVisualDescendants().OfType<Border>().SingleOrDefault(b => b.Name == "PART_Indicator");
        if (filled is null) { return "the bar has no PART_Indicator"; }
        var share = 100 * filled.Bounds.Width / bar.Bounds.Width;
        return Math.Abs(share - percent.Value) > 2 ? $"the bar is filled to {share:0}%, not {percent}%" : null;
    }
}
