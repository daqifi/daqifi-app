using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// --scripted split-plots: no board. The channels of the simulated board on one plot, on three, and moved between them.

internal static partial class HeadlessBench
{
    private static void RunSplitPlotsRow(Window main, DaqifiViewModel shell)
    {
        StartSimulatedInputs(shell);
        if (!PumpUntil(() => shell.IsPreviewing && LastSample(shell) is not null, TimeSpan.FromSeconds(20)))
        {
            Step(1, "PLOTS", "split", false, "the simulated board did not start", Capture(main, "plots-0-fail"));
            return;
        }

        int Plots() => shell.Plotter.PlotModel.Axes.Count(PlotModelFactory.IsAnalogAxis);
        try
        {
            shell.Plotter.TimeWindow = shell.Plotter.TimeWindows.First(w => w.Seconds == 5);
            PumpFor(TimeSpan.FromSeconds(3));
            var before = Plots();
            Click(main, (Button)ByAutomationId(main, "SplitPlotsButton")!);
            PumpFor(TimeSpan.FromSeconds(3));
            Step(1, "PLOTS", "split", before == 1 && Plots() == 3 && shell.LegendChannels.All(row => row.ShowsPlot),
                $"one click makes {Plots()} plots of {before}", Capture(main, "plots-1-split"));

            // The number is a button on a button: a click must not hide the channel too.
            Click(main, main.GetVisualDescendants().OfType<Button>()
                .Where(button => AutomationProperties.GetAutomationId(button) == "NextPlotButton").ElementAt(1));
            PumpFor(TimeSpan.FromSeconds(1));
            Step(1, "PLOTS", "move", Plots() == 2 && shell.LegendChannels.All(row => row.Channel.IsVisible), $"AI1 is with AI2 now: {Plots()} plots", Capture(main, "plots-2-moved"));

            Click(main, (Button)ByAutomationId(main, "SplitPlotsButton")!);
            PumpFor(TimeSpan.FromSeconds(1));
            Step(1, "PLOTS", "one", Plots() == 1 && !shell.LegendChannels.Any(row => row.ShowsPlot), "the same button makes one plot again", null);
        }
        finally
        {
            StopAndDisconnect(shell);
        }
    }
}
