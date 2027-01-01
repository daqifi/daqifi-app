using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.SignalLab.Views;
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

    /// <summary>A math channel has a trace on the phone too, and a row under the bell that hides it.</summary>
    private static void CheckPhoneMath(Window host, MobileShellView stream, MobileShellViewModel shell)
    {
        var (width, height) = (host.Width, host.Height);
        var math = shell.SignalLab.Math;
        math.Load([new("Sum (V)", "AI0 + AI1", "#FFFFD54F")]);
        PumpFor(TimeSpan.FromSeconds(3));
        var trace = shell.Series.FirstOrDefault(s => s.Name == "Sum (V)");
        var values = trace is null ? 0 : trace.CopyTo(new double[trace.Capacity], new double[trace.Capacity]);
        Capture(host, "demo-5-phone-math");
        var bell = stream.FindControl<Button>("AlarmsPill")!;
        foreach (var isWide in new[] { false, true })
        {
            (host.Width, host.Height) = isWide ? (height, width) : (width, height);
            PumpFor(TimeSpan.FromMilliseconds(500));
            Click(host, bell);
            PumpFor(TimeSpan.FromMilliseconds(500));
            var list = ((bell.Flyout as Flyout)?.Content as Control)?.GetVisualDescendants().OfType<MathPhoneList>().FirstOrDefault();
            var row = list?.GetVisualDescendants().OfType<Button>().FirstOrDefault();
            var tag = isWide ? "-wide" : "";
            Step(1, "DEMO", "phone-math" + tag, values > 0 && row is { IsEffectivelyVisible: true, Bounds.Height: >= 44 },
                $"{values} values on the trace, and the row is {row?.Bounds.Height:0} high", Capture(host, "demo-6-phone-math-row" + tag));
            bell.Flyout?.Hide();
            PumpFor(TimeSpan.FromMilliseconds(200));
        }

        (host.Width, host.Height) = (width, height);
        math.BeginEdit(math.Channels[0]);
        math.DeleteCommand.Execute(null);
        math.DeleteCommand.Execute(null);
        Step(1, "DEMO", "phone-math-deleted", shell.Series.All(s => s.Name != "Sum (V)"), "its trace goes with it", null);
    }

    /// <summary>A water meter is of use only if the phone shows the flow.</summary>
    private static void CheckPhoneSetup(Window host, MobileMainView view, MobileShellViewModel shell)
    {
        Click(host, view.FindControl<Button>("NavProfiles")!);
        PumpFor(TimeSpan.FromMilliseconds(500));
        var pane = view.GetVisualDescendants().OfType<ProfilesMobileView>().First().DataContext as ProfilesPaneViewModel;
        pane!.Setups.OpenCommand.Execute(null);
        pane.Setups.SelectCommand.Execute(pane.Setups.Entries.First(e => e.Setup.Name == "Water flow meter"));
        PumpFor(TimeSpan.FromMilliseconds(300));
        pane.Setups.ApplyCommand.Execute(null);
        PumpFor(TimeSpan.FromMilliseconds(500));
        var notice = pane.Notice;
        Capture(host, "demo-7-phone-setup");
        Click(host, view.FindControl<Button>("NavStream")!);
        int Values() => shell.Series.FirstOrDefault(t => t.Name == "Flow (L/min)") is { } trace
            ? trace.CopyTo(new double[trace.Capacity], new double[trace.Capacity]) : 0;
        PumpUntil(() => Values() > 0, TimeSpan.FromSeconds(15));
        PumpFor(TimeSpan.FromSeconds(2));
        Step(1, "DEMO", "phone-setup", Values() > 0 && notice == "Water flow meter is on.", $"{notice} {Values()} values of the flow",
            Capture(host, "demo-8-phone-flow"));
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
            // One click, as on the desktop: the stream starts by itself, and nothing records.
            var isLive = PumpUntil(() => shell is { IsStreaming: true, IsRecording: false } && shell.TotalSamples > 0, TimeSpan.FromSeconds(20));
            PumpFor(TimeSpan.FromSeconds(4));
            Step(1, "DEMO", "phone-live", isLive, $"connected: {shell.Status}", Capture(host, "demo-4-phone-live"));
            CheckPhoneMath(host, stream, shell);
            CheckPhoneSetup(host, view, shell);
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
