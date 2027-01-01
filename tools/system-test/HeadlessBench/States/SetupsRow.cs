using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.Setups;

// --scripted setups: no board. A ready-made setup changes the simulated board, on the desktop and on the phone.

internal static partial class HeadlessBench
{
    private const int ProfilesTabIndex = 4;

    private static void RunSetupsRow(Window main, DaqifiViewModel shell)
    {
        ServeSimulatedBoard(static () => new Daqifi.Demo.SimulatedBoard.Behaviour());
        var device = ConnectSimulated(shell);
        // The desktop starts a preview by itself when a channel is on. Nothing is on yet.
        try
        {
            shell.SelectedIndex = ProfilesTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(500));
            Capture(main, "setups-0-profiles");
            Click(main, ByAutomationId(main, "SetupsButtonEmpty")!);
            PumpFor(TimeSpan.FromMilliseconds(300));
            var pane = main.GetVisualDescendants().OfType<Control>().Select(c => c.DataContext).OfType<ProfilesPaneViewModel>().First();
            var setups = pane.Setups;
            Step(1, "SETUPS", "list", setups.IsListShown && setups.Entries.Count == 4, $"{setups.Entries.Count} setups", Capture(main, "setups-1-list"));

            Choose(setups, "Freezer monitor");
            var apply = ByAutomationId(main, "SetupApply");
            Step(1, "SETUPS", "says", setups.Changes.Count > 1 && apply is { IsEffectivelyEnabled: true } && OnScreen(apply, main),
                string.Join(" ", setups.Changes), Capture(main, "setups-2-freezer"));
            SetupsPage(main).Offset = new(0, 10_000);
            PumpFor(TimeSpan.FromMilliseconds(300));
            Capture(main, "setups-3-changes");

            Click(main, apply!);
            PumpFor(TimeSpan.FromSeconds(1));
            var on = device.DataChannels.Where(c => c.IsActive).Select(c => $"{c.PhysicalName} {c.Name}").ToList();
            Step(1, "SETUPS", "applies", !setups.IsOpen && device.StreamingFrequency == 1 && shell.SignalLab!.Alarms.Alarms.Count == 3
                && on.SequenceEqual(["AI0 Freezer", "AI1 Room", "DIO0 Door open"]),
                $"{string.Join(", ", on)}, {device.StreamingFrequency} Hz, {shell.SignalLab!.Alarms.Alarms.Count} alarms; {setups.Problem}", Capture(main, "setups-4-applied"));

            shell.SelectedIndex = LiveGraphTabIndex;
            StartSimulated(shell);
            var hasUnit = PumpUntil(() => device.DataChannels[0].ActiveSample is not null, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromSeconds(5));
            Step(1, "SETUPS", "streams", hasUnit && ChannelValueFormatter.Format(device.DataChannels.First(c => c.Name == "Freezer")).EndsWith("°C", StringComparison.Ordinal),
                $"Freezer reads {ChannelValueFormatter.Format(device.DataChannels.First(c => c.Name == "Freezer"))}", Capture(main, "setups-5-live"));
            shell.IsLogging = false;
            PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));

            CheckPhoneSetups(shell);
        }
        finally
        {
            StopAndDisconnect(shell);
        }
    }

    private static void CheckPhoneSetups(DaqifiViewModel shell)
    {
        foreach (var (name, width, height) in new[] { ("phone", 384, 800), ("phone-wide", 800, 384) })
        {
            var vm = new ProfilesPaneViewModel();
            vm.Setups.Lab = () => shell.SignalLab;
            var host = new Window { Width = width, Height = height, WindowDecorations = WindowDecorations.None, Content = new ProfilesMobileView { DataContext = vm } };
            host.Show();
            try
            {
                PumpFor(TimeSpan.FromMilliseconds(300));
                Capture(host, $"setups-6-{name}-profiles");
                vm.Setups.OpenCommand.Execute(null);
                PumpFor(TimeSpan.FromMilliseconds(300));
                Capture(host, $"setups-7-{name}-list");
                Choose(vm.Setups, "Vibration monitor");
                var apply = ByAutomationId(host, "SetupApply");
                Step(1, "SETUPS", name, apply is { IsEffectivelyEnabled: true } && OnScreen(apply, host), "the setup fits on the phone", Capture(host, $"setups-8-{name}-vibration"));
                SetupsPage(host).Offset = new(0, 10_000);
                PumpFor(TimeSpan.FromMilliseconds(300));
                Capture(host, $"setups-9-{name}-changes");
                vm.Setups.GoBackCommand.Execute(null);
                vm.Setups.BeginSaveCommand.Execute(null);
                PumpFor(TimeSpan.FromMilliseconds(300));
                Capture(host, $"setups-9-{name}-save");
            }
            finally
            {
                host.Close();
                vm.Cleanup();
                Pump();
            }
        }
    }

    private static void Choose(SetupsViewModel setups, string name)
    {
        setups.SelectCommand.Execute(setups.Entries.First(e => e.Setup.Name == name));
        PumpFor(TimeSpan.FromMilliseconds(400));
    }

    private static ScrollViewer SetupsPage(Window window) => window.GetVisualDescendants().OfType<SetupsView>().First().FindControl<ScrollViewer>("Page")!;
}
