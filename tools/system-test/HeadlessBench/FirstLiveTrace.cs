using Avalonia.Controls;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// The Live Graph empty states as the first step to a live trace (issue #835), kept out of
// Program.cs like LegendChipTrim.cs so the rows other PRs edit there do not collide with this one.
//
//   * --scripted first-live-trace: no board. Connects a ScriptedDevice with AI0 and AI1 and stays
//     on Live Graph, where the empty state must offer the next step as a button.
//
// Before #835 both empty states were text only: "Enable channels in the Channels tab" and "Turn on
// logging to see live data". A new user needed the Channels tab, a tile, and the LOGGING switch.

internal static partial class HeadlessBench
{
    private const string StateFirstLiveTrace = "first-live-trace";

    private const string ChooseChannelsId = "ChooseChannelsButtonLiveGraph";
    private const string StartWithAi0Id = "StartWithAi0ButtonLiveGraph";
    private const string StartLiveViewId = "StartLiveViewButtonLiveGraph";

    /// <summary>Readings pushed after a start, so the plot has points to draw.</summary>
    private const int FirstTraceSamples = 60;

    /// <summary>
    /// LIVE-FIRST, three checks, all on Live Graph with a fresh connect:
    /// <c>works</c> — one click on START WITH AI0 turns AI0 (and only AI0) on, starts a live preview (no session, #845),
    /// and the samples that follow are drawn; <c>start</c> — with a channel on and no session, the
    /// empty state offers START and hides the no-channel buttons, and one click starts a preview;
    /// <c>choose</c> — CHOOSE CHANNELS opens the Channels tab.
    /// </summary>
    /// <remarks>
    /// Each visibility check asserts both directions (a button shown in its state AND hidden in the
    /// other), because a dead <c>IsVisible</c> binding leaves a control visible: a check of the
    /// shown side alone passes against a broken binding.
    /// </remarks>
    private static void RunFirstLiveTraceRow(Window main, DaqifiViewModel shell)
    {
        var device = new ScriptedDevice(ScriptedSerial);
        var ai0 = device.AddAnalogInput(0);
        var ai1 = device.AddAnalogInput(1);
        ConnectScripted(shell, device);

        try
        {
            shell.SelectedIndex = LiveGraphTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(300));
            var livePlot = shell.Plotter.PlotModel;

            // ---- connected, no channel on: CHOOSE CHANNELS and START WITH AI0, no START.
            var noChannel = EmptyStateButtons(main);
            var plotShownNoChannel = PlotShown(main, livePlot);
            var noChannelShot = Capture(main, "t1-firsttrace-no-channel");

            // ---- works: one click from a fresh connect to a drawn trace.
            var clicks = 0;
            var startWithAi0 = ByAutomationId(main, StartWithAi0Id);
            var landed = "no START WITH AI0 button in the window";
            if (startWithAi0 is not null)
            {
                landed = Click(main, startWithAi0);
                clicks++;
            }
            var started = PumpUntil(() => LoggingManager.Instance.Active, TimeSpan.FromSeconds(15));
            var subscribed = LoggingManager.Instance.SubscribedChannels;
            var onlyAi0 = ai0.IsActive && !ai1.IsActive
                          && subscribed.Count == 1 && ReferenceEquals(subscribed[0], ai0);
            var at = DateTime.Now;
            for (var i = 0; i < FirstTraceSamples; i++)
            {
                device.PushSample(ai0, at.AddMilliseconds(i * 10), Math.Sin(i / 6.0));
                Pump();
            }
            PumpFor(TimeSpan.FromMilliseconds(500));
            var points = shell.Plotter.LoggedPoints.Values.Sum(l => l.Count);
            var plotShownStreaming = PlotShown(main, livePlot);
            var streamingButtons = EmptyStateButtons(main);
            var streamingShot = Capture(main, "t1-firsttrace-streaming");

            Step(1, "LIVE-FIRST", "works",
                 noChannel is { Choose: true, StartWithAi0: true, Start: false } && plotShownNoChannel == false
                     && clicks == 1 && started && onlyAi0 && shell.IsLogging && shell.IsPreviewing && shell.SelectedIndex == LiveGraphTabIndex
                     && points > 0 && plotShownStreaming == true
                     && streamingButtons is { Choose: false, StartWithAi0: false, Start: false },
                 $"after connect, no channel on: {noChannel} (plot shown={Shown(plotShownNoChannel)}, " +
                 $"shot {noChannelShot}); START WITH AI0 click {landed}; {clicks} click(s); " +
                 $"stream started={started}, preview (no session)={shell.IsPreviewing}; AI0 active={ai0.IsActive}, AI1 active={ai1.IsActive}, " +
                 $"{subscribed.Count} subscribed channel(s); still on tab {shell.SelectedIndex}; " +
                 $"{points} live plot point(s), plot shown={Shown(plotShownStreaming)}; " +
                 $"empty-state buttons while streaming: {streamingButtons}",
                 streamingShot);

            // ---- start: the LOGGING switch stops the session, the channel stays on. The plot
            // keeps the trace it drew, so START WITH AI0 is not the way back; the empty state shows
            // again only when the plot is empty, which a fresh start does. Clear it the way the
            // next session's start does, so the empty state of "channel on, no session" shows.
            shell.IsLogging = false;
            PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));
            shell.Plotter.ClearPlot();
            PumpFor(TimeSpan.FromMilliseconds(300));
            var channelOn = EmptyStateButtons(main);
            var channelOnShot = Capture(main, "t1-firsttrace-channel-on");
            var start = ByAutomationId(main, StartLiveViewId);
            var startLanded = "no START button in the window";
            if (start is not null)
            {
                startLanded = Click(main, start);
            }
            var restarted = PumpUntil(() => LoggingManager.Instance.Active, TimeSpan.FromSeconds(15));
            var afterStart = EmptyStateButtons(main);
            var waitingShown = TextShown(main, "Waiting for the first sample from the device.");

            Step(1, "LIVE-FIRST", "start",
                 channelOn is { Choose: false, StartWithAi0: false, Start: true }
                     && restarted && shell.IsLogging && shell.IsPreviewing && ai0.IsActive && !ai1.IsActive
                     && afterStart is { Start: false } && waitingShown == true,
                 $"channel on, no session: {channelOn} (shot {channelOnShot}); START click {startLanded}; " +
                 $"stream started={restarted}, preview (no session)={shell.IsPreviewing}; then {afterStart}, 'waiting' shown={Shown(waitingShown)}",
                 Capture(main, "t1-firsttrace-started"));

            // ---- choose: back to "no channel on", then CHOOSE CHANNELS.
            shell.IsLogging = false;
            PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));
            device.RemoveChannel(ai0);
            LoggingManager.Instance.Unsubscribe(ai0);
            shell.Plotter.ClearPlot();
            PumpFor(TimeSpan.FromMilliseconds(300));
            var choose = ByAutomationId(main, ChooseChannelsId);
            var chooseLanded = "no CHOOSE CHANNELS button in the window";
            if (choose is not null)
            {
                chooseLanded = Click(main, choose);
            }

            Step(1, "LIVE-FIRST", "choose",
                 choose is not null && shell.SelectedIndex == ChannelsTabIndex && !LoggingManager.Instance.Active,
                 $"CHOOSE CHANNELS click {chooseLanded}; tab is now {shell.SelectedIndex} " +
                 $"(Channels is {ChannelsTabIndex}); session active={LoggingManager.Instance.Active}",
                 Capture(main, "t1-firsttrace-choose"));
        }
        finally
        {
            try
            {
                if (shell.IsLogging)
                {
                    shell.IsLogging = false;
                    PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));
                }

                if (ConnectionManager.Instance.ConnectedDevices.Contains(device))
                {
                    ConnectionManager.Instance.Disconnect(device);
                }
            }
            catch (Exception ex) { Console.WriteLine($"[WARN] cleanup after LIVE-FIRST: {ex.Message}"); }
            Pump();
        }
    }

    /// <summary>Positions in MainWindow's nav TabControl: 2 is Channels.</summary>
    private const int ChannelsTabIndex = 2;

    /// <summary>Which of the three empty-state buttons are on screen.</summary>
    private sealed record EmptyStateButtonState(bool Choose, bool StartWithAi0, bool Start)
    {
        public override string ToString() =>
            $"CHOOSE CHANNELS shown={Choose}, START WITH AI0 shown={StartWithAi0}, START shown={Start}";
    }

    private static EmptyStateButtonState EmptyStateButtons(Window main) => new(
        ByAutomationId(main, ChooseChannelsId)?.IsEffectivelyVisible == true,
        ByAutomationId(main, StartWithAi0Id)?.IsEffectivelyVisible == true,
        ByAutomationId(main, StartLiveViewId)?.IsEffectivelyVisible == true);
}
