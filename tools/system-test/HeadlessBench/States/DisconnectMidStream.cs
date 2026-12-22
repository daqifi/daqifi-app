using System.Diagnostics;
using Avalonia.Controls;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// --scripted disconnect-mid-stream: DISCONNECT and REBOOT of the last device during a session.

internal static partial class HeadlessBench
{
    /// <summary>
    /// CONN-DISC with a session running (issue #537): the user clicks DISCONNECT, and later REBOOT,
    /// on the last device while it streams into a logging session. What the app owes is the same
    /// close <see cref="RunDropMidStreamRow"/> asserts for a drop — the session ends, and the
    /// toggle is never left reading ON while it is disabled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the end-to-end half of the unit tests in <c>DroppedDeviceSessionStopTests</c>.
    /// Those call <c>UpdateUi</c> by hand, because a bare view model is not subscribed to
    /// <c>ConnectionManager</c>; here the shell booted the real way and IS subscribed, so this row
    /// is what shows that <c>ConnectionManager.Disconnect</c> and <c>Reboot</c> really reach the
    /// close through the manager's own <c>"ConnectedDevices"</c> notification.
    /// </para>
    /// <para>
    /// The two commands run one after the other on two connects of the same scripted device. The
    /// REBOOT half therefore also shows that a new session can start after the DISCONNECT half
    /// closed the first: before the fix, the Channels pane refused the second channel toggle
    /// because a session was still "in progress".
    /// </para>
    /// <para>
    /// <see cref="ScriptedDevice.Reboot"/> does nothing. That is the right double: the command's
    /// own work is to release the channels and call <c>ConnectionManager.Reboot</c>, which removes
    /// the device whatever the hardware does next. No real board is rebooted by this row.
    /// </para>
    /// </remarks>
    private static void RunDisconnectMidStreamRow(Window main, DaqifiViewModel shell)
    {
        var (disconnectPass, disconnectEvidence, disconnectShot, disconnectSeconds) =
            RemoveLastDeviceMidSession(main, shell, "t1-conndisc-disconnect", onAtConnectExpected: false,
                                       device => shell.DisconnectDeviceCommand.Execute(device));
        Step(1, "CONN-DISC", "works", disconnectPass,
             "DISCONNECT of the last device mid-session: " + disconnectEvidence,
             disconnectShot, disconnectSeconds);

        var (rebootPass, rebootEvidence, rebootShot, rebootSeconds) =
            RemoveLastDeviceMidSession(main, shell, "t1-conndisc-reboot", onAtConnectExpected: true,
                                       device => shell.RebootDeviceCommand.Execute(device));
        Step(1, "CONN-DISC", "reboot", rebootPass,
             "REBOOT of the last device mid-session (a new session after the DISCONNECT above): " +
             rebootEvidence,
             rebootShot, rebootSeconds);
    }

    /// <summary>
    /// One connect, one channel, one streaming session, then <paramref name="remove"/> on the only
    /// device. Returns whether the device left both lists, the session closed, and the toggle was
    /// not left ON-and-disabled. <paramref name="onAtConnectExpected"/> says whether the channel must
    /// already be on when the device connects: a board that connects again in the same run gets
    /// back the set it left with (#878).
    /// </summary>
    private static (bool Pass, string Evidence, string? Shot, double Seconds) RemoveLastDeviceMidSession(
        Window main, DaqifiViewModel shell, string capturePrefix, bool onAtConnectExpected,
        Action<IStreamingDevice> remove)
    {
        var device = new ScriptedDevice(ScriptedSerial);
        var ai = device.AddAnalogInput(0);
        ConnectScripted(shell, device);

        using var channelsPane = new ChannelsPaneViewModel();
        try
        {
            Pump();
            // The REBOOT half connects the same board again after the DISCONNECT half, so its
            // channel is already on (#878), and a click would turn it off.
            var onAtConnect = ai.IsActive;
            if (!onAtConnect)
            {
                channelsPane.ToggleChannelCommand.Execute(FindTile(channelsPane, ai));
                Pump();
            }

            shell.SelectedIndex = LiveGraphTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(300));
            if (onAtConnectExpected)
            {
                CheckTraceHeader(main, shell, "CONN-DISC", "reconnected", stopped: true);
            }
            shell.IsLogging = true;
            PumpUntil(() => LoggingManager.Instance.Active, TimeSpan.FromSeconds(15));

            var startedAt = DateTime.Now;
            for (var i = 0; i < DroppedRunSamples; i++)
            {
                device.PushSample(ai, startedAt.AddMilliseconds(i * 10), Math.Sin(i / 8.0));
                Pump();
            }
            PumpFor(TimeSpan.FromMilliseconds(500));

            if (onAtConnectExpected)
            {
                CheckTraceHeader(main, shell, "CONN-DISC", "restarted");
            }
            var plottedBefore = shell.Plotter?.LoggedPoints?.Values.Sum(l => l.Count) ?? -1;
            var subscribedBefore = LoggingManager.Instance.SubscribedChannels.Count;
            var activeBefore = LoggingManager.Instance.Active;
            var midStream = activeBefore && plottedBefore > 0 && subscribedBefore > 0;
            Capture(main, capturePrefix + "-streaming");

            var sw = Stopwatch.StartNew();
            remove(device);
            var removed = PumpUntil(
                () => !shell.ConnectedDevices.Contains(device)
                      && !ConnectionManager.Instance.ConnectedDevices.Contains(device),
                TimeSpan.FromSeconds(15));
            var sessionClosed = PumpUntil(
                () => !shell.IsLogging && !LoggingManager.Instance.Active,
                TimeSpan.FromSeconds(5));
            PumpFor(TimeSpan.FromMilliseconds(500));
            sw.Stop();

            // The state the report was about: the toggle reads ON and cannot be clicked.
            var onButDisabled = shell.IsLogging && !shell.CanToggleLogging;
            if (!onAtConnectExpected)
            {
                CheckTraceHeader(main, shell, "CONN-DISC", "disconnected", stopped: true, disconnected: true);
            }
            var shot = Capture(main, capturePrefix + "-removed");

            return (onAtConnect == onAtConnectExpected && midStream && removed && sessionClosed && !onButDisabled,
                    $"channel already on at connect={onAtConnect} (expected {onAtConnectExpected}); " +
                    $"streaming when the command ran: LoggingManager.Active={activeBefore}, " +
                    $"{subscribedBefore} subscribed channel(s), {plottedBefore} live plot point(s); " +
                    $"the device left both lists={removed} in {sw.Elapsed.TotalSeconds:F1} s; the " +
                    $"session closed={sessionClosed} (shell.IsLogging={shell.IsLogging}, " +
                    $"LoggingManager.Active={LoggingManager.Instance.Active}); " +
                    $"CanToggleLogging={shell.CanToggleLogging}, so ON-and-disabled={onButDisabled}",
                    shot, sw.Elapsed.TotalSeconds);
        }
        finally
        {
            // Leave the next half (or the run's shutdown) a closed session and an empty list, the
            // same tidy-up RunDropMidStreamRow does.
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
            catch (Exception ex) { Console.WriteLine($"[WARN] cleanup after {capturePrefix}: {ex.Message}"); }
            Pump();
        }
    }
}
