using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab.Views;

// --scripted signal-lab-look: no board. Three channels with signals that look like real ones, and the
// pictures of the signal lab that a reviewer looks at. The checks are for what a picture cannot show
// alone: that nothing of the panel is outside of the window.

internal static partial class HeadlessBench
{
    private static double LookValue(int channel, long frame)
    {
        var t = frame / (double)LabRateHz;
        var random = Math.Sin(frame * 12.9898 + channel * 78.233) * 43758.5453;
        var noise = random - Math.Floor(random) - 0.5;
        double Tone(double hz, double height) => height * Math.Sin(2 * Math.PI * hz * t);
        return channel switch
        {
            // A motor with an unbalance, two harmonics and the mains hum; a slow drift; a clean tone.
            0 => 2.5 + Tone(29.5, 0.9) + Tone(59, 0.25) + Tone(88.5, 0.08) + Tone(180, 0.03) + 0.05 * noise,
            1 => 1.6 + Tone(0.35, 0.5) + Tone(60, 0.03) + 0.02 * noise,
            _ => 3.4 + Tone(120, 0.2) + 0.01 * noise,
        };
    }

    private static void RunSignalLabLookRow(Window main, DaqifiViewModel shell)
    {
        var lab = shell.SignalLab ?? throw new InvalidOperationException("the shell has no signal lab");
        var device = new ScriptedDevice(ScriptedSerial) { StreamingFrequency = LabRateHz };
        var channels = Enumerable.Range(0, 3).Select(IChannel (i) => device.AddAnalogInput(i)).ToArray();
        LabSender? sender = null;
        try
        {
            ConnectScripted(shell, device);
            using (var pane = new ChannelsPaneViewModel())
            {
                Pump();
                foreach (var channel in channels) { pane.ToggleChannelCommand.Execute(FindTile(pane, channel)); }
                Pump();
            }

            shell.SelectedIndex = LiveGraphTabIndex;
            shell.Plotter.TimeWindow = shell.Plotter.TimeWindows.First(w => w.Seconds == 5);
            shell.StartLiveViewCommand.Execute(null);
            PumpUntil(() => LoggingManager.Instance.Active, TimeSpan.FromSeconds(15));
            sender = new LabSender(device, channels, LookValue);
            sender.Start();
            PumpFor(TimeSpan.FromSeconds(1));
            Capture(main, "lab-0-closed");

            Press(main, "SpectrumButton");
            PumpFor(TimeSpan.FromSeconds(5));
            var full = Capture(main, "lab-1-spectrum");
            var fits = FitsInWindow(main, out var where);
            Step(1, "LAB-LOOK", "open", fits && lab.HasFrame && lab.Peaks.Count >= 3, $"{lab.Peaks.Count} peaks; {where}", full, 0);

            Press(main, "AddMathChannel");
            Pump();
            lab.Math.EditFormula = "AI0 - AI1";
            PumpFor(TimeSpan.FromMilliseconds(300));
            var box = main.GetVisualDescendants().OfType<MathChannelsView>().First();
            var editor = EditorOf(box);
            var editorShot = editor is null ? null : CaptureVisual(editor, "lab-2-math-editor");
            Step(1, "LAB-LOOK", "editor", editor is not null && lab.Math.EditResult.StartsWith('=') && lab.Math.SaveCommand.CanExecute(null),
                $"the editor is open: {editor is not null}; result {lab.Math.EditResult}", editorShot, 0);
            lab.Math.EditFormula = "AI0 - AI9";
            Pump();
            if (editor is not null) { CaptureVisual(editor, "lab-3-math-error"); }
            lab.Math.EditFormula = "AI0 - AI1";
            lab.Math.SaveCommand.Execute(null);
            box.CloseEditor();
            PumpFor(TimeSpan.FromSeconds(3));

            lab.SelectedSignal = lab.Signals[^1];
            PumpFor(TimeSpan.FromSeconds(5));
            Capture(main, "lab-4-math");
            lab.IsDecibels = false;
            lab.IsLogFrequency = true;
            PumpFor(TimeSpan.FromMilliseconds(500));
            Capture(main, "lab-5-linear-log");
            lab.IsDecibels = true;
            lab.IsLogFrequency = false;

            main.Width = main.MinWidth;
            main.Height = main.MinHeight;
            PumpFor(TimeSpan.FromSeconds(1));
            var small = Capture(main, "lab-6-smallest");
            Step(1, "LAB-LOOK", "smallest", FitsInWindow(main, out where), where, small, 0);
        }
        finally
        {
            sender?.Stop();
            lab.IsOpen = false;
            EndScriptedRow(shell, "LAB-LOOK", device);
        }
    }

    private static void Press(Window main, string automationId)
    {
        var button = main.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && AutomationProperties.GetAutomationId(b) == automationId);
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        button.Command?.Execute(button.CommandParameter);
        Pump();
    }

    private static Visual? EditorOf(MathChannelsView view) => view.IsEditorOpen ? view.EditorContent : null;

    /// <summary>Whether the panel, each of its buttons and each of its texts is inside the window and in the panel.</summary>
    private static bool FitsInWindow(Window main, out string message)
    {
        var panel = main.GetVisualDescendants().OfType<SpectrumPanel>().First();
        var room = new Rect(main.Bounds.Size);
        var outside = panel.GetVisualDescendants().OfType<Control>().Prepend(panel)
            .Where(c => c.IsEffectivelyVisible && c is TextBlock or Button or ComboBox or RadioButton or SpectrumPlot or SpectrumPanel)
            .Where(c => c.Bounds.Width > 0 && c.TransformToVisual(main) is { } place
                && !room.Inflate(0.5).Contains(new Rect(c.Bounds.Size).TransformToAABB(place)))
            .Select(c => c is TextBlock text ? $"\"{text.Text}\"" : c.GetType().Name).ToList();
        message = $"panel {panel.Bounds.Width:F0} x {panel.Bounds.Height:F0} in a window of {room.Width:F0} x {room.Height:F0}; outside: {(outside.Count == 0 ? "nothing" : string.Join(", ", outside))}";
        return outside.Count == 0;
    }
}
