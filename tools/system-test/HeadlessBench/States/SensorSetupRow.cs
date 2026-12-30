using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.Sensors;

// --scripted sensor-setup: no board. A channel of the simulated board gets its scale and its unit from the sensor setup.

internal static partial class HeadlessBench
{
    private static void RunSensorSetupRow(Window main, DaqifiViewModel shell)
    {
        StartSimulatedInputs(shell);
        if (!PumpUntil(() => shell.IsPreviewing && LastSample(shell) is not null, TimeSpan.FromSeconds(20)))
        {
            Step(1, "SENSOR", "opens", false, "the simulated board did not start", Capture(main, "sensor-0-fail"));
            return;
        }

        try
        {
            shell.SelectedIndex = ChannelsTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(500));
            var pane = main.GetVisualDescendants().OfType<Control>().Select(c => c.DataContext).OfType<ChannelsPaneViewModel>().First();
            pane.OpenSettingsCommand.Execute(pane.AnalogInputs.First(tile => tile.Channel.Index == 1));
            pane.OpenSensorSetupCommand.Execute(null);
            var setup = pane.SensorSetup!;
            var isWarned = FillAlmostTheSame(setup);
            BringIntoView(main);
            Step(1, "SENSOR", "warns", isWarned && ByAutomationId(main, "SensorWarning") is { IsEffectivelyVisible: true },
                setup.Warning ?? "no warning", Capture(main, "sensor-0-warning"));

            var isMeasured = Fill(setup) && setup.Warning is null;
            BringIntoView(main);
            Step(1, "SENSOR", "opens", isMeasured && setup.Expression.Length > 0 && SensorView(main) is not null,
                $"the setup is in the drawer; {setup.Expression}; {setup.Now}", Capture(main, "sensor-1-setup"));

            setup.ApplyCommand.Execute(null);
            PumpFor(TimeSpan.FromSeconds(1));
            var channel = pane.SelectedChannel!;
            Step(1, "SENSOR", "scaled", pane.SensorSetup is null && channel.AppliesScaling
                && ChannelValueFormatter.Format(channel).EndsWith(" °C", StringComparison.Ordinal),
                $"the channel reads {ChannelValueFormatter.Format(channel)}", Capture(main, "sensor-2-drawer"));

            // Only this channel on the graph, so that the axis can have its unit.
            foreach (var other in pane.AnalogInputs.Where(tile => tile.IsActive && tile.Channel.Index != 1).ToList())
            {
                // Each change starts the live graph again, and a start in progress refuses the next change.
                PumpUntil(() => !shell.IsStartingRun && pane.ToggleChannelCommand.CanExecute(other), TimeSpan.FromSeconds(10));
                pane.ToggleChannelCommand.Execute(other);
                PumpUntil(() => !other.IsActive, TimeSpan.FromSeconds(5));
                PumpFor(TimeSpan.FromSeconds(2));
            }
            pane.CloseSettingsCommand.Execute(null);
            shell.SelectedIndex = LiveGraphTabIndex;
            shell.Plotter.ClearPlot();
            PumpFor(TimeSpan.FromSeconds(4));
            var axis = shell.Plotter.PlotModel.Axes.First(a => a.Key == PlotModelFactory.ANALOG_AXIS_KEY).Title;
            Step(1, "SENSOR", "graph", axis == "Analog (°C)", $"the axis says {axis}", Capture(main, "sensor-3-graph"));

            CheckPhoneSensorSetup();
        }
        finally
        {
            StopAndDisconnect(shell);
        }
    }

    /// <summary>Two known points: the voltage now is 21.5 °C, and 4 V is 80 °C.</summary>
    private static bool Fill(SensorSetupViewModel setup)
    {
        setup.Fields[0].Text = string.Empty;
        setup.Fields[0].MeasureCommand.Execute(null);
        var isMeasured = PumpUntil(() => setup.Fields[0].Text.Length > 0, TimeSpan.FromSeconds(5));
        setup.Fields[1].Text = "21.5";
        setup.Fields[2].Text = "4";
        setup.Fields[3].Text = "80";
        setup.Unit = "°C";
        PumpFor(TimeSpan.FromMilliseconds(500));
        return isMeasured;
    }

    /// <summary>Two points that only the last digits of the converter tell apart.</summary>
    private static bool FillAlmostTheSame(SensorSetupViewModel setup)
    {
        string[] texts = ["0.0124", "20", "0.0118", "80"];
        for (var i = 0; i < texts.Length; i++) { setup.Fields[i].Text = texts[i]; }
        setup.Unit = "°C";
        PumpFor(TimeSpan.FromMilliseconds(300));
        return setup.Warning is not null && setup.ApplyCommand.CanExecute(null);
    }

    private static SensorSetupView? SensorView(Window window) =>
        window.GetVisualDescendants().OfType<SensorSetupView>().FirstOrDefault(view => view.IsEffectivelyVisible);

    private static void BringIntoView(Window window)
    {
        SensorView(window)?.BringIntoView();
        PumpFor(TimeSpan.FromMilliseconds(400));
    }

    private static void CheckPhoneSensorSetup()
    {
        var vm = new ChannelsPaneViewModel();
        var host = new Window
        {
            Width = 384, Height = 800, WindowDecorations = WindowDecorations.None, Content = new ChannelsMobileView { DataContext = vm },
        };
        host.Show();
        try
        {
            PumpFor(TimeSpan.FromMilliseconds(300));
            vm.OpenSettingsCommand.Execute(vm.AnalogInputs.First(tile => tile.Channel.Index == 1));
            vm.OpenSensorSetupCommand.Execute(null);
            var isMeasured = Fill(vm.SensorSetup!);
            BringIntoView(host);
            var apply = ByAutomationId(host, "SensorApply");
            Step(1, "SENSOR", "phone", isMeasured && apply is Button { IsEffectivelyEnabled: true } && OnScreen(apply, host),
                $"the setup fits on the phone; {vm.SensorSetup!.Now}", Capture(host, "sensor-4-phone"));
        }
        finally
        {
            host.Close();
            vm.Dispose();
            Pump();
        }
    }
}
