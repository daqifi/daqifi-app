using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// --scripted drop-mid-stream: the link to the device goes away during a stream.

internal static partial class HeadlessBench
{
    /// <summary>Readings <see cref="StateDropMidStream"/> streams before dropping the link. Enough
    /// that the live plot has points and the session has rows — which is what makes the drop
    /// "mid-stream" rather than "while idle" — and few enough to deliver in well under a second.
    /// </summary>
    private const int DroppedRunSamples = 120;

    /// <summary>
    /// How many <c>NotifyConnection</c> changes ONE user-visible connection notification is worth:
    /// the manager sets the flag true, and <c>DaqifiViewModel</c>'s handler shows the dialog and
    /// sets it back to false, synchronously, inside the same dispatch.
    /// </summary>
    /// <remarks>
    /// Pinned to the exact number rather than asserted as "more than zero", because the failure
    /// this row is about is a SECOND notification for one drop — and `&gt; 0` accepts two
    /// notifications (four changes) as its baseline and then only asks that the repeat drop add
    /// none, which is a check that cannot see the defect it names (Qodo round 1 on #324).
    /// </remarks>
    private const int ChangesPerNotification = 2;

    /// <summary>
    /// CONN-LOST at the matrix's stated edge case: the link goes away <em>mid-stream</em>. What the
    /// app owes the user is a teardown, a closed session and one notification — not a device stuck
    /// in the list, not channels left subscribed to a device that is gone, not a run still reading
    /// LOGGING ON with nothing behind it, and not a dialog per drop report.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The channels half is the substance rather than bookkeeping: left subscribed they stay in
    /// <c>LoggingManager</c> marked active for the process lifetime, still counting toward
    /// <c>CanToggleLogging</c> and still listed as live inputs for hardware that has been unplugged.
    /// That leak is what <c>ConnectionManager</c>'s drop teardown exists to close.
    /// </para>
    /// <para>
    /// The drop is raised TWICE on purpose. A real unplug is reported on more than one path —
    /// Core's status transition and the port-presence watcher — and "the notification appears once,
    /// not repeatedly" is the matrix's expectation for this row. A rig that can only raise it once
    /// cannot check that.
    /// </para>
    /// </remarks>
    private static void RunDropMidStreamRow(Window main, DaqifiViewModel shell)
    {
        var device = new ScriptedDevice(ScriptedSerial);
        var ai = device.AddAnalogInput(0);
        ConnectScripted(shell, device);

        // How many times the manager moved the notification flag. That is a proxy for "how many
        // notifications the app raised", and the proxy is deliberate — the row cannot count the
        // dialogs themselves, for two reasons worth writing down rather than rediscovering:
        //
        //   * The DIALOG is out of reach. DaqifiViewModel shows it with
        //     DialogService.ShowDialogAsync, which parents it to the window registered for the
        //     shell — and this rig never runs the lifetime, so the headless MainWindow is not in
        //     ClassicDesktopStyleApplicationLifetime.Windows (measured: it is empty even after
        //     main.Show()). The show therefore fails into a fire-and-forget task and no window
        //     appears to count.
        //   * The REASON TEXT is gone by the time any later subscriber sees it. The shell's handler
        //     clears LastDisconnectReason and puts NotifyConnection back REENTRANTLY, from inside
        //     the same PropertyChanged dispatch, and it subscribed at boot (DaqifiViewModel:899)
        //     while this rig subscribes afterwards — so this handler always reads the settled
        //     values, never the raised ones.
        //
        // What survives both is the number of raises, which is exactly what "once, not repeatedly"
        // is about, plus the fact that they were consumed. The sentence the user reads is NOT
        // asserted here; the rig README says so under Known gaps.
        var raises = 0;
        void CountNotifications(object? _, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ConnectionManager.NotifyConnection)) { raises++; }
        }
        ConnectionManager.Instance.PropertyChanged += CountNotifications;

        try
        {
            // Issue #616: with no input channel active, the Live Graph pane hides its plot and shows
            // the empty state, so it does not draw an invented 0 to 100 V grid. Read here, before
            // the channel is enabled; the mid-stream read below is the other side.
            shell.SelectedIndex = LiveGraphTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(300));
            var livePlot = shell.Plotter.PlotModel; // built once, at boot
            var plotShownBefore = PlotShown(main, livePlot);

            // Clicking the channel's tile: ToggleChannelCommand both enables the channel on the
            // device AND subscribes it in LoggingManager, and only the second half is what the drop
            // teardown has to release. The pane is built the way ChannelsPanePrototype.axaml.cs
            // builds it, and populates itself from ConnectionManager.
            var channelsPane = new ChannelsPaneViewModel();
            Pump();
            var tile = FindTile(channelsPane, ai);
            channelsPane.ToggleChannelCommand.Execute(tile);
            PumpFor(TimeSpan.FromMilliseconds(300));

            // The premise of the teardown check below: the click turned the channel on, so the drop
            // has an active, subscribed channel to release. A device that never activated it would
            // leave a channel subscribed for a reason that has nothing to do with the drop.
            var activeBeforeDrop = ai.IsActive;

            // A channel is on but no sample has arrived, so there is still nothing to draw: the
            // empty state stays (#616 review). The plot follows its points, not the channel count.
            var pointsChannelOn = shell.Plotter.LoggedPoints.Values.Sum(l => l.Count);
            var plotShownChannelOn = PlotShown(main, livePlot);
            var emptyShownChannelOn = TextShown(main, "Start streaming to see live data.");
            Capture(main, "t1-connlost-channel-on");

            // The LOGGING toggle — disk-space check, session creation, LoggingFleet.Start.
            shell.IsLogging = true;
            PumpUntil(() => LoggingManager.Instance.Active, TimeSpan.FromSeconds(15));
            var waitingShown = TextShown(main, "Waiting for the first sample from the device.");

            // Stream. Samples arrive the way the streaming path delivers them — by assigning
            // ActiveSample, which is what raises OnChannelUpdated — so LoggingManager, the live
            // plot and the database writer are all really running when the link goes away.
            var startedAt = DateTime.Now;
            for (var i = 0; i < DroppedRunSamples; i++)
            {
                device.PushSample(ai, startedAt.AddMilliseconds(i * 10), Math.Sin(i / 8.0));
                Pump();
            }
            PumpFor(TimeSpan.FromMilliseconds(500));

            // Read the plot BEFORE the drop: this row has to be able to say it was genuinely
            // mid-stream rather than asserting a teardown against an idle app.
            var plottedBefore = shell.Plotter?.LoggedPoints?.Values.Sum(l => l.Count) ?? -1;
            var subscribedBefore = LoggingManager.Instance.SubscribedChannels.Count;
            var activeBefore = LoggingManager.Instance.Active;
            var plotShownMidStream = PlotShown(main, livePlot);
            var emptyShownMidStream = TextShown(main, "NO CHANNELS STREAMING");
            var midStream = activeBefore && plottedBefore > 0 && subscribedBefore > 0;
            Capture(main, "t1-connlost-streaming");

            // The drop.
            const string reason = "the scripted transport went away";
            var sw = Stopwatch.StartNew();
            device.Drop(reason);
            var removed = PumpUntil(
                () => !shell.ConnectedDevices.Contains(device)
                      && !ConnectionManager.Instance.ConnectedDevices.Contains(device),
                TimeSpan.FromSeconds(15));
            PumpFor(TimeSpan.FromMilliseconds(500));
            sw.Stop();

            // How many channels are left holding a device that is gone. This asserts the OUTCOME,
            // and it is backstopped: DaqifiViewModel's ConnectedDevices handler sweeps orphaned
            // subscriptions for exactly the auto-removal paths this row drives (DaqifiViewModel
            // :2062). Measured — deleting TearDownDroppedDevice's own unsubscribe loop leaves this
            // row green, and the same shape is already recorded for CONN-DISC in the rig README. So
            // it says "no channel was left stranded", not "the teardown released them".
            var subscribedAfter = LoggingManager.Instance.SubscribedChannels.Count;
            var raisedByDrop = raises;
            // Consumed, not merely raised: DaqifiViewModel's NotifyConnection handler is the only
            // thing on this path that puts the flag back and clears the reason, so finding both
            // settled is how the rig knows the shell's notification handler ran rather than the
            // manager having raised into nothing.
            var consumed = !ConnectionManager.Instance.NotifyConnection
                           && ConnectionManager.Instance.LastDisconnectReason.Length == 0;
            // The SESSION, which this row used to measure and then decline to judge (issue #525).
            // That drop took the last device, so the run is over and the app owes the user the same
            // close its own toggle performs: writer flushed, SampleCount persisted,
            // LoggingManager.Active down, toggle OFF. Left running it read LOGGING ON over a toggle
            // that CanToggleLogging had just disabled — the channels the drop released are what
            // disables it — so there was no way out but to reconnect the device AND re-enable a
            // channel, or restart the app.
            var sessionClosed = PumpUntil(
                () => !shell.IsLogging && !LoggingManager.Instance.Active,
                TimeSpan.FromSeconds(5));
            // The drop released the only channel, but the trace the user just recorded is still in
            // the plot, so the plot stays (#616 review).
            var pointsAfterDrop = shell.Plotter?.LoggedPoints?.Values.Sum(l => l.Count) ?? -1;
            var plotShownAfterDrop = PlotShown(main, livePlot);
            var shot = Capture(main, "t1-connlost-dropped");

            Step(1, "CONN-LOST", "works",
                 activeBeforeDrop && midStream && removed && subscribedAfter == 0
                     && raisedByDrop == ChangesPerNotification && consumed && sessionClosed
                     && plotShownBefore == false
                     && pointsChannelOn == 0 && plotShownChannelOn == false && emptyShownChannelOn == true
                     && waitingShown == true && plotShownMidStream == true && emptyShownMidStream == false
                     && pointsAfterDrop > 0 && plotShownAfterDrop == true,
                 $"channel active after its tile was clicked={activeBeforeDrop}; " +
                 $"streaming when the link went: LoggingManager.Active={activeBefore}, " +
                 $"{subscribedBefore} subscribed channel(s), {plottedBefore} live plot point(s); " +
                 $"live plot view shown with no channel={Shown(plotShownBefore)}, " +
                 $"with the channel on and {pointsChannelOn} point(s)={Shown(plotShownChannelOn)} " +
                 $"(empty state={Shown(emptyShownChannelOn)}, then 'waiting' with logging on=" +
                 $"{Shown(waitingShown)}), mid-stream={Shown(plotShownMidStream)} " +
                 $"(empty state={Shown(emptyShownMidStream)}), after the drop with {pointsAfterDrop} " +
                 $"point(s)={Shown(plotShownAfterDrop)}; " +
                 $"after the drop the device left both lists in {sw.Elapsed.TotalSeconds:F1} s " +
                 $"(shell.ConnectedDevices={shell.ConnectedDevices.Count}, " +
                 $"manager.ConnectedDevices={ConnectionManager.Instance.ConnectedDevices.Count}) and " +
                 $"{subscribedAfter} channel(s) were left subscribed; the manager raised " +
                 $"{raisedByDrop} NotifyConnection change(s) against the " +
                 $"{ChangesPerNotification} that one notification is worth, and the shell " +
                 $"consumed the notification={consumed}; the session that drop ended was closed " +
                 $"with it (shell.IsLogging={shell.IsLogging}, " +
                 $"LoggingManager.Active={LoggingManager.Instance.Active})",
                 shot, sw.Elapsed.TotalSeconds);

            CheckTraceHeader(main, shell, "CONN-LOST", "dropped", stopped: true, disconnected: true);

            // Once, not repeatedly. TWO mechanisms hold this up and the check cannot tell them
            // apart, which is worth saying rather than leaving to be rediscovered: Disconnect's
            // UnsubscribeDeviceEvents detaches this very handler, so a later report reaches nobody,
            // and OnDeviceConnectionLost's `if (!ConnectedDevices.Contains(device)) { return; }`
            // catches the race where a second path arrives before that. Measured: removing either
            // one alone leaves this green; removing both raises a second notification and fails it.
            device.Drop(reason);
            PumpFor(TimeSpan.FromSeconds(1));
            Step(1, "CONN-LOST", "limits",
                 raisedByDrop == ChangesPerNotification && raises == raisedByDrop
                     && shell.ConnectedDevices.Count == 0,
                 $"a second drop report on the same device raised {raises - raisedByDrop} further " +
                 $"notification change(s) against the {raisedByDrop} the first one raised, and left " +
                 $"ConnectedDevices at {shell.ConnectedDevices.Count}",
                 Capture(main, "t1-connlost-second-drop"));
        }
        finally
        {
            ConnectionManager.Instance.PropertyChanged -= CountNotifications;
            // Nothing here is board state or user state — it is all inside <out> — but the session
            // outlives the row, and the run's shutdown is tidier with the writer drained.
            try
            {
                if (shell.IsLogging)
                {
                    shell.IsLogging = false;
                    PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));
                }
            }
            catch (Exception ex) { Console.WriteLine($"[WARN] cleanup stop logging: {ex.Message}"); }
            Pump();
        }
    }
}
