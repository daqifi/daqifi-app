using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// --scripted mode-change-mid-session: the LOGGING MODE buttons before, during and after a session.

internal static partial class HeadlessBench
{
    /// <summary>
    /// LOG-MODE: the two LOGGING MODE buttons in the Devices drawer, clicked with the headless
    /// window's real pointer input. With no session a click must change the mode (#578); with a
    /// session running both buttons are disabled (#536), because a mode change stops each device's
    /// stream or SD log and so ended the recording while the toggle still read LOGGING ON.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This row checks only what the user sees: the real buttons in the real drawer, found by the
    /// AutomationIds a FlaUI script uses. For each kind of session they must be enabled before it,
    /// disabled during it with the mode in force still checked, and enabled again after the stop. A
    /// dead <c>IsEnabled</c> binding leaves a button at its default of enabled, so it fails the
    /// "locked" check rather than passing the "unlocked" one.
    /// </para>
    /// <para>
    /// The <c>click</c> check comes first because the other two depend on it (#578). The buttons
    /// started the mode change from an <c>EventTriggerBehavior</c> on an event named <c>Checked</c>,
    /// which Avalonia's <c>RadioButton</c> does not have, so a click moved the button and changed
    /// nothing else. Until a click on an enabled button changes the mode, "a click on the disabled
    /// button changed nothing" passes with or without the #536 lock and proves nothing. The click
    /// goes through <c>MouseDown</c>/<c>MouseUp</c> on the window at the button's centre, so it is
    /// hit-tested and routed the way a mouse click is; calling the command would skip the control,
    /// which is the part that was broken.
    /// </para>
    /// <para>
    /// The <c>refused</c> check clicks LOG TO DEVICE with a WiFi device in the fleet. The fleet
    /// refuses, so the buttons must go back to STREAM TO APP. The setter's own refusal during a
    /// session — the backstop if a change reaches it anyway — is <c>LoggingModeMidSessionTests</c>'
    /// job, not this row's.
    /// </para>
    /// <para>
    /// The SD half runs only against <see cref="ScriptedDevice"/>, whose SD logging is a flag. It
    /// is never run against a board: on the bench an SD logging session can leave the board
    /// unresponsive until a reboot.
    /// </para>
    /// </remarks>
    private static void RunModeChangeMidSessionRow(Window main, DaqifiViewModel shell)
    {
        const string streamToApp = "Stream to App";
        const string logToDevice = "Log to Device";

        var device = new ScriptedDevice(ScriptedSerial);
        var ai = device.AddAnalogInput(0);
        ConnectScripted(shell, device);
        var wifi = new ScriptedDevice(ScriptedSerial + "-WIFI", ConnectionType.Wifi);

        using var channelsPane = new ChannelsPaneViewModel();
        try
        {
            Pump();
            channelsPane.ToggleChannelCommand.Execute(FindTile(channelsPane, ai));
            Pump();

            // The Devices tab, then the drawer on the device's tile, on the view model the pane
            // built for itself — the one its buttons are bound to.
            shell.SelectedIndex = DevicesTabIndex;
            PumpFor(TimeSpan.FromMilliseconds(500));
            var pane = main.GetVisualDescendants()
                .OfType<Daqifi.Desktop.View.Prototype.DevicesPanePrototype>()
                .FirstOrDefault()?.DataContext as DevicesPaneViewModel
                ?? throw new InvalidOperationException("the Devices tab did not build its pane");
            OpenDeviceDrawer(pane, device);
            PumpFor(TimeSpan.FromMilliseconds(300));

            var stream = ByAutomationId(main, "LoggingModeStreamToApp") as RadioButton
                ?? throw new InvalidOperationException("the STREAM TO APP button is not in the drawer");
            var sd = ByAutomationId(main, "LoggingModeLogToDevice") as RadioButton
                ?? throw new InvalidOperationException("the LOG TO DEVICE button is not in the drawer");

            string Buttons() =>
                $"STREAM TO APP enabled={stream.IsEffectivelyEnabled} checked={stream.IsChecked}, " +
                $"LOG TO DEVICE enabled={sd.IsEffectivelyEnabled} checked={sd.IsChecked}";
            bool Unlocked() => stream.IsEffectivelyEnabled && sd.IsEffectivelyEnabled;
            bool Locked() => !stream.IsEffectivelyEnabled && !sd.IsEffectivelyEnabled;

            bool InMode(string mode, DeviceMode deviceMode) =>
                shell.SelectedLoggingMode == mode && device.Mode == deviceMode;

            // The click check (#578): no session, so a real click on each button must change the
            // app's mode, the device's mode and which button is checked — there and back.
            var sw = Stopwatch.StartNew();
            var cStart = InMode(streamToApp, DeviceMode.StreamToApp) && stream.IsChecked == true;
            var cToSdClick = Click(main, sd);
            var cToSd = InMode(logToDevice, DeviceMode.LogToDevice)
                        && sd.IsChecked == true && stream.IsChecked == false;
            var cToSdState = $"app mode='{shell.SelectedLoggingMode}', device mode={device.Mode}, {Buttons()}";
            var cShot = Capture(main, "t1-logmode-clicked-log-to-device");
            var cToStreamClick = Click(main, stream);
            var cToStream = InMode(streamToApp, DeviceMode.StreamToApp)
                            && stream.IsChecked == true && sd.IsChecked == false;
            var cToStreamState = $"app mode='{shell.SelectedLoggingMode}', device mode={device.Mode}, {Buttons()}";
            sw.Stop();

            Step(1, "LOG-MODE", "click",
                 cStart && cToSd && cToStream,
                 $"started in Stream to App={cStart}. LOG TO DEVICE ({cToSdClick}) changed the mode={cToSd}: " +
                 $"{cToSdState}. STREAM TO APP ({cToStreamClick}) changed it back={cToStream}: {cToStreamState}",
                 cShot, sw.Elapsed.TotalSeconds);

            // The refused check (#578 review): add a WiFi device, which cannot log to an SD card,
            // and click LOG TO DEVICE in the USB device's drawer. The fleet refuses and stays in
            // Stream to App, so the buttons must show STREAM TO APP again. Before the fix the
            // clicked button stayed checked: the drawer promised an SD card recording that the
            // next session would not make.
            sw.Restart();
            ConnectScripted(shell, wifi);
            PumpFor(TimeSpan.FromMilliseconds(300));
            var rClick = Click(main, sd);
            PumpFor(TimeSpan.FromMilliseconds(300));
            var rHeld = InMode(streamToApp, DeviceMode.StreamToApp) && wifi.Mode == DeviceMode.StreamToApp;
            var rButtons = stream.IsChecked == true && sd.IsChecked == false;
            var rState = $"app mode='{shell.SelectedLoggingMode}', USB device={device.Mode}, WiFi device={wifi.Mode}, {Buttons()}";
            var rShot = Capture(main, "t1-logmode-refused");
            ConnectionManager.Instance.Disconnect(wifi);
            var rGone = PumpUntil(() => !shell.ConnectedDevices.Contains(wifi), TimeSpan.FromSeconds(10));
            sw.Stop();

            Step(1, "LOG-MODE", "refused",
                 rHeld && rButtons && rGone,
                 $"USB and WiFi devices connected; LOG TO DEVICE ({rClick}): the fleet stayed in Stream to App={rHeld}, " +
                 $"the buttons show STREAM TO APP again={rButtons}: {rState}. WiFi device disconnected afterwards={rGone}",
                 rShot, sw.Elapsed.TotalSeconds);

            // Procedure A: a streaming session. Control first: no session, both buttons usable.
            sw.Restart();
            var aBefore = Unlocked();
            var aBeforeButtons = Buttons();
            Capture(main, "t1-logmode-idle");

            shell.IsLogging = true;
            var streaming = PumpUntil(() => LoggingManager.Instance.Active, TimeSpan.FromSeconds(15));
            var aLocked = Locked() && stream.IsChecked == true && sd.IsChecked == false;
            var aLockedButtons = Buttons();
            var aShot = Capture(main, "t1-logmode-streaming-locked");

            // A click on the disabled LOG TO DEVICE must change nothing. Meaningful only because
            // the click check above proved that a click on the enabled button does change the mode.
            var aLockedClick = Click(main, sd);
            var aHeld = InMode(streamToApp, DeviceMode.StreamToApp) && shell.IsLogging
                        && LoggingManager.Instance.Active && stream.IsChecked == true && sd.IsChecked == false;

            shell.IsLogging = false;
            var aStopped = PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));
            var aAfter = Unlocked();
            var aAfterButtons = Buttons();
            sw.Stop();

            Step(1, "LOG-MODE", "works",
                 aBefore && streaming && aLocked && aHeld && aStopped && aAfter,
                 $"no session: {aBeforeButtons}. Streaming session open={streaming}: {aLockedButtons}. " +
                 $"LOG TO DEVICE clicked while locked ({aLockedClick}): mode and session unchanged={aHeld}. " +
                 $"After the stop (closed={aStopped}): {aAfterButtons}",
                 aShot, sw.Elapsed.TotalSeconds);

            // Procedure B: an SD card session. Set-up: put the app in LOG TO DEVICE with a real
            // click, which the click check above has shown works.
            sw.Restart();
            var bSetUpClick = Click(main, sd);
            var bSwitched = InMode(logToDevice, DeviceMode.LogToDevice);
            var bBefore = Unlocked() && sd.IsChecked == true;
            var bBeforeButtons = Buttons();

            shell.IsLogging = true;
            var sdLogging = PumpUntil(() => device.IsLoggingToSdCard, TimeSpan.FromSeconds(10));
            var bLocked = Locked() && sd.IsChecked == true && stream.IsChecked == false;
            var bLockedButtons = Buttons();
            var bShot = Capture(main, "t1-logmode-sd-locked");

            // A click on the disabled STREAM TO APP must change nothing either.
            var bLockedClick = Click(main, stream);
            var bHeld = InMode(logToDevice, DeviceMode.LogToDevice) && shell.IsLogging
                        && device.IsLoggingToSdCard && sd.IsChecked == true && stream.IsChecked == false;

            shell.IsLogging = false;
            var bStopped = PumpUntil(() => !device.IsLoggingToSdCard && !shell.IsLogging,
                                     TimeSpan.FromSeconds(10));
            var bAfter = Unlocked();
            var bAfterButtons = Buttons();
            sw.Stop();

            Step(1, "LOG-MODE", "sd",
                 bSwitched && bBefore && sdLogging && bLocked && bHeld && bStopped && bAfter,
                 $"set-up: LOG TO DEVICE clicked with no session ({bSetUpClick}) switched={bSwitched}: " +
                 $"{bBeforeButtons}. SD session on the scripted device={sdLogging}: {bLockedButtons}. " +
                 $"STREAM TO APP clicked while locked ({bLockedClick}): mode and SD session unchanged={bHeld}. " +
                 $"After the stop (SD logging off={bStopped}): {bAfterButtons}",
                 bShot, sw.Elapsed.TotalSeconds);

            RunFormatWheelCheck(main, shell);
            RunPlotSettingsWheelCheck(main, shell);
        }
        finally
        {
            // Leave the run's shutdown a closed session, the default mode and an empty list.
            try
            {
                if (shell.IsLogging)
                {
                    shell.IsLogging = false;
                    PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));
                }
                shell.SelectedLoggingMode = streamToApp;
                foreach (var scripted in new[] { wifi, device })
                {
                    if (ConnectionManager.Instance.ConnectedDevices.Contains(scripted))
                    {
                        ConnectionManager.Instance.Disconnect(scripted);
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine($"[WARN] cleanup after LOG-MODE: {ex.Message}"); }
            Pump();
        }
    }
}
