using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Desktop.ViewModels;

// #1062: a graph that still has points needs a way back to a device. Exercise the
// real desktop header at both widths, including the hit target of the visible action.
internal static partial class HeadlessBench
{
    private static void CheckTraceHeader(Window main, DaqifiViewModel shell, string row, string state,
                                         bool stopped = false, bool disconnected = false, bool paused = false)
    {
        foreach (var (width, height) in new[] { (900, 575), (1440, 900) })
        {
            main.Width = width;
            main.Height = height;
            PumpFor(TimeSpan.FromMilliseconds(200));

            var chip = ByAutomationId(main, "StoppedTraceText") as TextBlock;
            var first = ByAutomationId(main, "ConnectDeviceButtonLiveGraph") as Button;
            var retained = ByAutomationId(main, "ConnectRetainedTrace") as Button;
            var action = stopped ? retained : first;
            var canConnect = false;
            if (action is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } &&
                action.Command == shell.ShowConnectionDialogCommand &&
                action.TranslatePoint(new Point(action.Bounds.Width / 2, action.Bounds.Height / 2), main) is { } centre &&
                main.InputHitTest(centre) is Visual hit)
            {
                canConnect = hit == action || action.IsVisualAncestorOf(hit);
            }
            var visible = chip?.IsEffectivelyVisible == true;
            var follow = TextShown(main, "Paused — click to follow live") == true;
            var graph = PlotShown(main, shell.Plotter.PlotModel) == true;
            var pass = visible == stopped && follow == paused &&
                       (!stopped || (graph && chip?.Text == "STOPPED" &&
                         ByAutomationId(main, "StoppedTraceTime") is TextBlock { Text.Length: > 0, IsEffectivelyVisible: true } time &&
                         time.Text == shell.LastStreamStopTime)) &&
                       first?.IsEffectivelyVisible == (disconnected && !stopped) &&
                       retained?.IsEffectivelyVisible == (disconnected && stopped) && canConnect == disconnected;
            Step(1, row, $"{state}-{width}", pass,
                 $"graph={graph}, stopped={visible}, follow={follow}, first connect={first?.IsEffectivelyVisible}, " +
                 $"retained connect={retained?.IsEffectivelyVisible}, connection action hit-test={canConnect}",
                 Capture(main, $"t1-{state}-{width}"));
        }
    }
}
