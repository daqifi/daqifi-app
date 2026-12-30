using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;

// --scripted session-marks: no board. The user marks two moments of a recording of the simulated board.

internal static partial class HeadlessBench
{
    private static void RunSessionMarksRow(Window main, DaqifiViewModel shell)
    {
        StartSimulatedInputs(shell);
        if (!PumpUntil(() => shell.IsPreviewing && LastSample(shell) is not null, TimeSpan.FromSeconds(20)))
        {
            Step(1, "MARKS", "live", false, "the simulated board did not start", Capture(main, "marks-0-fail"));
            return;
        }

        try
        {
            shell.IsRecording = true;
            PumpUntil(() => shell.IsRecording && !shell.IsStartingRun, TimeSpan.FromSeconds(10));
            for (var i = 0; i < 2; i++)
            {
                PumpFor(TimeSpan.FromSeconds(2));
                Click(main, (Button)ByAutomationId(main, "AddMarkButton")!);
            }

            PumpFor(TimeSpan.FromSeconds(2));
            var drawn = shell.Plotter.PlotModel.Annotations.Count;
            Step(1, "MARKS", "live", drawn == 2, $"the live plot has {drawn} markers", Capture(main, "marks-1-live"));

            shell.IsRecording = false;
            PumpUntil(() => shell.IsRecordingOutcomeSaved, TimeSpan.FromSeconds(10));
            shell.OpenRecordingOutcomeCommand.Execute(null);
            var opened = PumpUntil(() => shell.DbLogger.HasSessionData && shell.DbLogger.Marks.Items.Count == 2, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromSeconds(1));
            Click(main, (Button)ByAutomationId(main, "MarksButton")!);
            PumpFor(TimeSpan.FromMilliseconds(500));
            var box = main.GetVisualDescendants().OfType<SessionMarksView>().FirstOrDefault()?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
            box?.Focus();
            box?.SelectAll();
            main.KeyTextInput("Pump on");
            PumpFor(TimeSpan.FromMilliseconds(300));
            var shot = Capture(main, "marks-2-logged");
            Click(main, (Button)ByAutomationId(main, "MarksButton")!);
            var id = shell.DbLogger.CurrentSession?.ID;
            var isStored = PumpUntil(() => StoredMarks(id).FirstOrDefault()?.Name == "Pump on", TimeSpan.FromSeconds(5));
            PumpFor(TimeSpan.FromMilliseconds(500));
            Capture(main, "marks-3-named");
            Step(1, "MARKS", "logged", opened && isStored, $"the database has {string.Join(" and ", StoredMarks(id).Select(mark => mark.Name))}", shot);

            var axis = shell.DbLogger.PlotModel.Axes.First(a => a.Key == PlotModelFactory.TIME_AXIS_KEY);
            axis.Zoom(0, 1000);
            var second = shell.DbLogger.Marks.Items[1];
            shell.DbLogger.Marks.ShowCommand.Execute(second);
            PumpFor(TimeSpan.FromMilliseconds(800));
            var middle = (axis.ActualMinimum + axis.ActualMaximum) / 2;
            CheckAddedMark(main, shell, id);
            Step(1, "MARKS", "go", Math.Abs(middle - second.X) < 5, $"the marker at {second.Time} is in the middle", Capture(main, "marks-4-go"));
        }
        finally
        {
            StopAndDisconnect(shell);
        }
    }

    /// <summary>The user adds a marker in Logged Data and types its name at once.</summary>
    private static void CheckAddedMark(Window main, DaqifiViewModel shell, int? id)
    {
        shell.DbLogger.PlotModel.Axes.First(a => a.Key == PlotModelFactory.TIME_AXIS_KEY).Zoom(200, 1000);
        Click(main, (Button)ByAutomationId(main, "MarksButton")!);
        PumpFor(TimeSpan.FromMilliseconds(500));
        Click(main, (Button)ByAutomationId(main, "AddMarkInMiddle")!);
        PumpFor(TimeSpan.FromMilliseconds(300));
        main.KeyTextInput("Valve opens");
        main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        var isStored = PumpUntil(() => StoredMarks(id).Any(mark => mark.Name == "Valve opens"), TimeSpan.FromSeconds(5));
        Step(1, "MARKS", "add", isStored && shell.DbLogger.Marks.Items.Count == 3,
            $"the database has {string.Join(" and ", StoredMarks(id).Select(mark => mark.Name))}", Capture(main, "marks-5-added"));
        Click(main, (Button)ByAutomationId(main, "MarksButton")!);
        PumpFor(TimeSpan.FromMilliseconds(300));
    }

    private static IReadOnlyList<SessionMark> StoredMarks(int? session) =>
        SessionMarks.Read(LoggingManager.Instance.LoadPersistedLoggingSessions().FirstOrDefault(s => s.ID == session)?.Marks);
}
