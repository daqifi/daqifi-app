using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// --scripted demo-board: no board. TRY THE DEMO on the desktop and on the phone, over the real link to the demo board
// inside the app.

internal static partial class HeadlessBench
{
    private static void RunDemoBoardRow(Window main, DaqifiViewModel shell)
    {
        shell.SelectedIndex = LiveGraphTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(300));
        var before = Capture(main, "demo-0-no-device");
        var offered = ByAutomationId(main, "TryDemoButtonLiveGraph") is Button { IsEffectivelyVisible: true };
        Step(1, "DEMO", "offered", offered, "Live Graph with no device has TRY THE DEMO", before);

        var clock = Stopwatch.StartNew();
        shell.TryDemoCommand.Execute(null);
        var isLive = PumpUntil(() => shell.IsPreviewing && shell.ConnectedDevices.Count == 1 && LastSample(shell) is not null, TimeSpan.FromSeconds(20));
        Step(1, "DEMO", "one-click", isLive && !shell.IsRecording,
            $"a live preview {clock.Elapsed.TotalSeconds:0.0} s after one click, and no recording", null, clock.Elapsed.TotalSeconds);
        if (!isLive) { return; }

        try
        {
            var device = shell.ConnectedDevices[0];
            shell.Plotter.TimeWindow = shell.Plotter.TimeWindows.First(w => w.Seconds == 5);
            PumpFor(TimeSpan.FromSeconds(6));
            Step(1, "DEMO", "signals", device.DataChannels.Count(c => c.ActiveSample is { Value: > 0.1 and < 4.8 }) == 3,
                "AI0 to AI2 have the values of the simulated signals", Capture(main, "demo-1-live"));

            shell.IsRecording = true;
            PumpUntil(() => shell.IsRecording && !shell.IsStartingRun, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromSeconds(3));
            shell.IsLogging = false;
            PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromSeconds(1));
            var session = LoggingManager.Instance.LoggingSessions.LastOrDefault();
            Step(1, "DEMO", "records", session is not null, $"a recording of the demo board is in the list: {session?.Name}", null);

            shell.SelectedIndex = DevicesTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(500));
            var pane = main.GetVisualDescendants().OfType<Control>().Select(c => c.DataContext).OfType<DevicesPaneViewModel>().FirstOrDefault();
            Step(1, "DEMO", "tile", pane?.Devices.Count == 1, "the Devices tab has a tile", null);
            if (pane is not null)
            {
                pane.OpenSettingsCommand.Execute(pane.Devices[0]);
                PumpFor(TimeSpan.FromMilliseconds(500));
                Step(1, "DEMO", "drawer", pane.SelectedTile is { IsDemo: true, ConnectionLabel: "DEMO" }
                    && ByAutomationId(main, "RebootSelectedButton") is not Button { IsEffectivelyVisible: true },
                    "the drawer says DEMO and has no reboot", Capture(main, "demo-2-drawer"));
            }
        }
        finally
        {
            StopAndDisconnect(shell);
        }

        CheckPhoneDemo();
    }

    private static void CheckPhoneDemo()
    {
        var view = new MobileMainView();
        var host = new Window { Width = 384, Height = 800, WindowDecorations = WindowDecorations.None, Content = view };
        host.Show();
        PumpFor(TimeSpan.FromMilliseconds(500));
        try
        {
            var stream = view.FindControl<MobileShellView>("StreamView")!;
            var shell = (MobileShellViewModel)stream.DataContext!;
            var shot = Capture(host, "demo-3-phone-no-device");
            Step(1, "DEMO", "phone-offered", OnScreen(stream.FindControl<Button>("TryDemoButton")!, host), "the button is on the screen", shot);
            Click(host, stream.FindControl<Button>("TryDemoButton")!);
            var isConnected = PumpUntil(() => shell.IsConnected, TimeSpan.FromSeconds(20));
            shell.StreamToggleCommand.Execute(null);
            var isLive = isConnected && PumpUntil(() => shell.IsStreaming && shell.TotalSamples > 0, TimeSpan.FromSeconds(20));
            PumpFor(TimeSpan.FromSeconds(4));
            Step(1, "DEMO", "phone-live", isLive, $"connected: {shell.Status}", Capture(host, "demo-4-phone-live"));
            shell.StreamToggleCommand.Execute(null);
            PumpFor(TimeSpan.FromSeconds(1));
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
