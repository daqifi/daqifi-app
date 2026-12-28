using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.ViewModels;

// --scripted compare-sessions: no board. Two recordings of the simulated board, the first pale under the second.

internal static partial class HeadlessBench
{
    private static void RunCompareSessionsRow(Window main, DaqifiViewModel shell)
    {
        StartSimulatedInputs(shell);
        if (!PumpUntil(() => shell.IsPreviewing && LastSample(shell) is not null, TimeSpan.FromSeconds(20)))
        {
            Step(1, "COMPARE", "shown", false, "the simulated board did not start", Capture(main, "compare-0-fail"));
            return;
        }

        try
        {
            for (var i = 0; i < 2; i++)
            {
                shell.IsRecording = true;
                PumpUntil(() => shell.IsRecording && !shell.IsStartingRun, TimeSpan.FromSeconds(10));
                PumpFor(TimeSpan.FromSeconds(5));
                shell.IsRecording = false;
                PumpUntil(() => shell.IsRecordingOutcomeSaved, TimeSpan.FromSeconds(10));
                PumpFor(TimeSpan.FromMilliseconds(700));
            }

            shell.OpenRecordingOutcomeCommand.Execute(null);
            PumpUntil(() => shell.DbLogger.HasSessionData, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromSeconds(1));
            var open = shell.DbLogger.CurrentSession!;
            var button = main.GetVisualDescendants().OfType<Button>().First(b =>
                AutomationProperties.GetAutomationId(b) == "CompareSessionButton" && b.CommandParameter is Daqifi.Desktop.Logger.LoggingSession s && s.ID != open.ID);
            Click(main, button);
            var shown = PumpUntil(() => shell.DbLogger.PlotModel.Series.Count == 6, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromSeconds(1));
            Step(1, "COMPARE", "shown", shown, $"{shell.DbLogger.ComparedSession?.Name} is under {open.Name}", Capture(main, "compare-1-shown"));

            shell.DbLogger.ComparisonShift = "0.4";
            PumpFor(TimeSpan.FromMilliseconds(500));
            Capture(main, "compare-2-shift");
            Click(main, (Button)ByAutomationId(main, "StopComparingButton")!);
            PumpFor(TimeSpan.FromMilliseconds(500));
            Step(1, "COMPARE", "ended", shell.DbLogger.PlotModel.Series.Count == 3 && !shell.DbLogger.IsComparing, "the close button takes it away", null);
        }
        finally
        {
            StopAndDisconnect(shell);
        }
    }
}
