using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;

// --scripted recording-plan: no board. An alarm on the slow swing of the simulated board starts a recording of 3 seconds.

internal static partial class HeadlessBench
{
    private static void RunRecordingPlanRow(Window main, DaqifiViewModel shell)
    {
        StartSimulatedInputs(shell);
        if (!PumpUntil(() => shell.IsPreviewing && LastSample(shell) is not null, TimeSpan.FromSeconds(20)))
        {
            Step(1, "PLAN", "set", false, "the simulated board did not start", Capture(main, "plan-0-fail"));
            return;
        }

        try
        {
            var plan = shell.RecordingPlan;
            Click(main, (Button)ByAutomationId(main, "RecordingPlanButton")!);
            PumpFor(TimeSpan.FromMilliseconds(500));
            var view = main.GetVisualDescendants().OfType<RecordingPlanView>().FirstOrDefault();
            if (view is null)
            {
                Step(1, "PLAN", "set", false, "the button opened nothing", Capture(main, "plan-1-fail"));
                return;
            }

            plan.Unit = RecordingPlan.Units[0];
            view.GetVisualDescendants().OfType<TextBox>().First().Focus();
            main.KeyTextInput("3");
            PumpFor(TimeSpan.FromMilliseconds(200));
            var early = plan.Length;
            var shot = Capture(main, "plan-1-set");
            // A click on the button again closes the flyout, and what the user typed counts.
            Click(main, (Button)ByAutomationId(main, "RecordingPlanButton")!);
            PumpFor(TimeSpan.FromMilliseconds(500));
            Step(1, "PLAN", "set", early is null && plan.Length == TimeSpan.FromSeconds(3),
                $"the length is '{plan.Summary}' when the flyout is closed", shot);

            var alarms = shell.SignalLab!.Alarms;
            plan.StartsOnAlarm = true;
            Click(main, (Button)ByAutomationId(main, "AddAlarm")!);
            PumpFor(TimeSpan.FromMilliseconds(300));
            alarms.EditSignal = alarms.Signals[1];
            main.KeyTextInput("2");
            main.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpFor(TimeSpan.FromMilliseconds(200));
            Step(1, "PLAN", "enter", !alarms.IsEditorOpen && alarms.Alarms.Count == 1, "Enter in the box of the level saves the alarm", null);
            var records = PumpUntil(() => shell.IsRecording, TimeSpan.FromSeconds(30));
            PumpFor(TimeSpan.FromMilliseconds(1500));
            Step(1, "PLAN", "alarm", records && shell.IsRecording, "the alarm started a recording", Capture(main, "plan-2-alarm"));

            CheckHeaderFits(main, shell);

            var stops = PumpUntil(() => !shell.IsRecording, TimeSpan.FromSeconds(6));
            var saved = PumpUntil(() => shell.IsRecordingOutcomeSaved, TimeSpan.FromSeconds(10));
            Step(1, "PLAN", "stop", stops && saved && shell.IsPreviewing,
                $"it stopped by itself: {shell.RecordingOutcome}", Capture(main, "plan-3-stopped"));
        }
        finally
        {
            StopAndDisconnect(shell);
        }

        CheckPhonePlan();
    }

    /// <summary>The window of the first start, with everything that makes the toolbar wide: a recording, its plan and a pause.</summary>
    private static void CheckHeaderFits(Window main, DaqifiViewModel shell)
    {
        var (width, height) = (main.Width, main.Height);
        (main.Width, main.Height) = (1088, 688);
        shell.Plotter.PauseCommand.Execute(null);
        PumpFor(TimeSpan.FromMilliseconds(300));
        var elapsed = ByAutomationId(main, "LoggingElapsedText")!;
        var pause = main.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.Command, shell.Plotter.FollowLiveCommand) && b.IsEffectivelyVisible);
        var end = elapsed.TranslatePoint(new Point(elapsed.Bounds.Width, 0), main)!.Value.X;
        var start = pause.TranslatePoint(default, main)!.Value.X;
        Step(1, "PLAN", "header", elapsed.IsEffectivelyVisible && end < start,
            $"the elapsed time ends at {end:0} px and the toolbar starts at {start:0} px", Capture(main, "plan-2-header"));
        shell.Plotter.FollowLiveCommand.Execute(null);
        (main.Width, main.Height) = (width, height);
        PumpFor(TimeSpan.FromMilliseconds(200));
    }

    private static void CheckPhonePlan()
    {
        var view = new MobileMainView();
        var host = new Window { Width = 384, Height = 800, WindowDecorations = WindowDecorations.None, Content = view };
        host.Show();
        PumpFor(TimeSpan.FromMilliseconds(500));
        try
        {
            var stream = view.FindControl<MobileShellView>("StreamView")!;
            var shell = (MobileShellViewModel)stream.DataContext!;
            shell.ManualIp = BoardAddress.ToString();
            shell.ManualConnectCommand.Execute(null);
            PumpUntil(() => shell.IsConnected, TimeSpan.FromSeconds(20));
            PumpFor(TimeSpan.FromSeconds(1));
            shell.RecordingPlan.Unit = RecordingPlan.Units[0];
            shell.RecordStream = true;
            Click(host, (Button)ByAutomationId(host, "RecordingPlanButton")!);
            PumpFor(TimeSpan.FromMilliseconds(500));
            host.GetVisualDescendants().OfType<RecordingPlanView>().Single().GetVisualDescendants().OfType<TextBox>().First().Focus();
            host.KeyTextInput("3");
            PumpFor(TimeSpan.FromMilliseconds(200));
            var shot = Capture(host, "plan-4-phone");
            // Enter closes the flyout, and what the user typed counts.
            host.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            PumpFor(TimeSpan.FromMilliseconds(500));
            shell.StreamToggleCommand.Execute(null);
            var records = PumpUntil(() => shell.ShowRecordingIndicator, TimeSpan.FromSeconds(20));
            var stops = PumpUntil(() => !shell.IsStreaming && shell.RecordingSaved, TimeSpan.FromSeconds(12));
            Step(1, "PLAN", "phone", records && stops, $"the phone stops too: {shell.RecordingOutcome}", shot);
            shell.DisconnectCommand.Execute(null);
            PumpUntil(() => !shell.IsConnected, TimeSpan.FromSeconds(10));
        }
        finally
        {
            host.Close();
            Pump();
        }
    }
}
