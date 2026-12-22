using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;

// --fw-update (issue #329), kept out of Program.cs like SessionIdReuse.cs, so the rows other PRs
// edit there do not collide with this one.
//
//   HeadlessBench --port <p> --out <dir> --fw-update latest --dry-run
//   HeadlessBench --port <p> --out <dir> --fw-update <file.hex> --fw-expect 3.9.1 --dry-run
//   HeadlessBench --port <p> --out <dir> --fw-update latest --i-know-this-erases-wifi
//
// The row is FW-UPDATE, and it drives the same path as the Devices drawer's UPDATE button:
// shell.Firmware.UploadFirmwareCommand, its "Update firmware?" prompt (shell.Firmware.FirmwareUpdateConfirm), and the
// FirmwareUpdateCoordinator behind both. The prompt is the last thing before a write — the
// coordinator resolves the release (or checks the file) BEFORE it and touches the device only AFTER
// a "yes" — so a dry run answers CANCEL there, and has then proved everything up to the flash.
//
// A REAL FLASH IS DESTRUCTIVE AND STAYS A HUMAN-ATTENDED STEP. On the bench Nq1 (old bootloader)
// every PIC32 update erases the board's WiFi settings: it comes back as its own access point
// (DAQiFi-xxxx, 192.168.1.1) and is off the LAN until someone enters the WiFi password again. The
// v3.9.0 firmware notes say the keep-settings fix reaches newly manufactured units only. "latest"
// also includes pre-releases, as the app's own auto-update does.

internal static partial class HeadlessBench
{
    /// <summary>The <c>--fw-update</c> value that means "the release the app's auto-update resolves".</summary>
    private const string FirmwareLatest = "latest";

    /// <summary><c>--fw-update</c>: <see cref="FirmwareLatest"/> or a full path to a <c>.hex</c>; null when not given.</summary>
    private static string? _fwUpdate;

    /// <summary><c>--fw-expect</c>: the version a <c>.hex</c> carries. The app cannot read it from the file.</summary>
    private static string? _fwExpect;

    private static bool _fwDryRun;
    private static bool _fwConfirmed;

    /// <summary>The bench flashes took 48-65 s from the click to "Complete" (3.8.0 -> 3.9.0 -> 3.9.1).
    /// Ten minutes is the "it hung" line, not an estimate.</summary>
    private static readonly TimeSpan FirmwareRunTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The <c>SelectedIndex</c> of the Devices tab (<c>DaqifiViewModel.DevicesTabIndex</c>,
    /// which is internal). The prompt lives in the Devices pane, and the user is on that tab when
    /// they click UPDATE.</summary>
    private const int DevicesTab = 3;

    /// <summary>The argument rules for <c>--fw-update</c>. Null when the arguments are acceptable,
    /// otherwise the line to print before exit 2. Runs before anything opens a port.</summary>
    private static string? CheckFirmwareArgs()
    {
        if (_fwUpdate is null)
        {
            return _fwDryRun || _fwConfirmed || _fwExpect is not null
                ? "--dry-run, --fw-expect and --i-know-this-erases-wifi belong to --fw-update <path|latest>"
                : null;
        }

        if (_scripted is not null) { return "--fw-update reprograms a real board; it cannot be combined with --scripted"; }
        if (_restoreName is not null) { return "--fw-update cannot be combined with DAQIFI_RESTORE_NAME; repair the name first, then flash"; }
        if (string.IsNullOrEmpty(_port)) { return "--fw-update needs --port <serial port>"; }

        if (_fwUpdate == FirmwareLatest)
        {
            if (_fwExpect is not null) { return "--fw-expect is for a .hex file; with 'latest' the expected version is the one the app's prompt names"; }
        }
        else
        {
            _fwUpdate = Path.GetFullPath(_fwUpdate);
            if (!File.Exists(_fwUpdate)) { return $"--fw-update: no such file '{_fwUpdate}' (give a .hex path or 'latest')"; }
            if (_fwExpect is null) { return "--fw-update <file> needs --fw-expect <version>: the app cannot read a version out of a .hex, and the persists check compares against it"; }
        }

        if (_fwExpect is not null && !FirmwareVersion.TryParse(_fwExpect, out _))
        {
            return $"--fw-expect '{_fwExpect}' is not a firmware version";
        }

        if (!_fwDryRun && !_fwConfirmed)
        {
            return "--fw-update flashes the attached board and ERASES its WiFi settings (old bootloader: the board " +
                   "comes back as its own access point and is off the LAN until the WiFi password is entered again). " +
                   "Add --dry-run to stop at the prompt, or --i-know-this-erases-wifi to flash.";
        }

        return null;
    }

    /// <summary>
    /// FW-UPDATE. <c>ready</c>: the device is connected over USB, selected, and the app's prompt opens
    /// naming its installed version and the version it would write. Then either <c>dry-run</c> (CANCEL,
    /// and nothing changed) or the flash: <c>works</c> (the PIC32 bar reached 100 %, no error, the run
    /// completed), <c>wifi</c> (the WiFi-module step, on its own row because it can fail or be skipped
    /// for reasons that say nothing about the PIC32 image) and <c>persists</c> (a fresh connection
    /// reads the expected version back off the board).
    /// </summary>
    private static void RunFirmwareUpdate(Window main, DaqifiViewModel shell)
    {
        using var devicesPane = new DevicesPaneViewModel(shell);
        Pump();

        var maxPic32 = 0;
        var maxWifi = 0;
        var statuses = new List<string>();
        void Watch(object? _, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                // UploadFirmwareProgress goes back to 0 when a run ends (#570), so the peak is the record.
                case nameof(FirmwareUpdateViewModel.UploadFirmwareProgress): maxPic32 = Math.Max(maxPic32, shell.Firmware.UploadFirmwareProgress); break;
                case nameof(FirmwareUpdateViewModel.UploadWiFiProgress): maxWifi = Math.Max(maxWifi, shell.Firmware.UploadWiFiProgress); break;
                case nameof(FirmwareUpdateViewModel.FirmwareUpdateStatusText):
                    if (!string.IsNullOrEmpty(shell.Firmware.FirmwareUpdateStatusText) && (statuses.Count == 0 || statuses[^1] != shell.Firmware.FirmwareUpdateStatusText))
                    {
                        statuses.Add(shell.Firmware.FirmwareUpdateStatusText);
                    }
                    break;
            }
        }

        shell.Firmware.PropertyChanged += Watch;
        Task? flashRun = null;
        try
        {
            // Setup, not the check: CONN-USB is the row about connecting.
            var device = ReconnectForSetup(shell, "FW-UPDATE", out var connectSeconds);
            if (device is null)
            {
                Step(2, "FW-UPDATE", "ready", false, $"could not connect {_port} in two attempts totalling {connectSeconds:F1} s", null);
                return;
            }

            var before = device.DeviceVersion;
            var serial = device.DeviceSerialNo;

            // The user's path to UPDATE: the Devices tab, the device's tile (which selects it), and for
            // a file, the path the drawer's file picker writes.
            shell.SelectedIndex = DevicesTab;
            OpenDeviceDrawer(devicesPane, device);
            shell.Firmware.FirmwareFilePath = _fwUpdate == FirmwareLatest ? string.Empty : _fwUpdate!;
            Pump();

            // The coordinator returns WITHOUT A WORD for a device that is not USB or not a serial
            // device, and the shell refuses during a run. Name each, so a prompt that never opens is
            // not a mystery.
            var blockers = new List<string>();
            if (device.ConnectionType != ConnectionType.Usb) { blockers.Add($"connection is {device.ConnectionType}, not USB"); }
            if (device is not SerialStreamingDevice) { blockers.Add($"device is a {device.GetType().Name}, not a SerialStreamingDevice"); }
            if (!ReferenceEquals(shell.SelectedDevice, device)) { blockers.Add("the drawer did not select the device"); }
            if (shell.IsLogging) { blockers.Add("a run is in progress"); }
            if (shell.Firmware.IsFirmwareUploading) { blockers.Add("an update is already running"); }
            if (!shell.Firmware.UploadFirmwareCommand.CanExecute(null)) { blockers.Add("UPDATE is disabled"); }
            if (blockers.Count > 0)
            {
                Step(2, "FW-UPDATE", "ready", false,
                     $"'{device.DeviceDisplayName}' (serial {serial}, fw {before}) is not in a flashable state: {string.Join("; ", blockers)}",
                     Capture(main, "fw-01-not-flashable"));
                return;
            }

            var sw = Stopwatch.StartNew();
            var run = shell.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
            // "latest" asks GitHub for the release before the prompt can name it.
            PumpUntil(() => shell.Firmware.FirmwareUpdateConfirm.IsOpen || run.IsCompleted, TimeSpan.FromSeconds(60));
            var promptSeconds = sw.Elapsed.TotalSeconds;
            var promptShot = Capture(main, "fw-01-prompt");
            if (!shell.Firmware.FirmwareUpdateConfirm.IsOpen)
            {
                // No prompt: the release lookup failed, the file was refused, or the command is
                // still waiting. The error dialog says which.
                var dialog = TakeDialogText(main);
                shell.Firmware.CancelFirmwareUpdatePreparation();
                PumpUntil(() => run.IsCompleted, TimeSpan.FromSeconds(10));
                Step(2, "FW-UPDATE", "ready", false,
                     $"the 'Update firmware?' prompt did not open within {promptSeconds:F1} s; command ended={run.IsCompleted}; " +
                     $"dialog: {dialog ?? "none"}",
                     promptShot);
                return;
            }

            var title = shell.Firmware.FirmwareUpdateConfirm.Title;
            var message = shell.Firmware.FirmwareUpdateConfirm.Message;
            var offered = message.Split('\n').FirstOrDefault(l => l.StartsWith("New version: ", StringComparison.Ordinal))?["New version: ".Length..].Trim();
            var expected = _fwExpect ?? offered;
            var namesInstalled = message.Contains($"Installed version: {(string.IsNullOrWhiteSpace(before) ? "unknown" : before)}", StringComparison.Ordinal);
            var warnsWifi = message.Contains("erase the WiFi settings", StringComparison.Ordinal);
            var ready = namesInstalled && warnsWifi && FirmwareVersion.TryParse(expected, out _);
            Step(2, "FW-UPDATE", "ready", ready,
                 $"'{title}' prompt opened {promptSeconds:F1} s after UPDATE for '{device.DeviceDisplayName}' (serial {serial}): " +
                 $"installed {before}, new '{offered}'" +
                 (_fwUpdate == FirmwareLatest ? " (latest release, pre-releases included)" : $" (file, expected {_fwExpect})") +
                 $"; names the installed version={namesInstalled}; WiFi-erase warning={warnsWifi}",
                 promptShot, promptSeconds);

            if (_fwDryRun || !ready)
            {
                shell.Firmware.FirmwareUpdateConfirm.NegativeCommand.Execute(null);
                var ended = PumpUntil(() => run.IsCompleted, TimeSpan.FromSeconds(10));
                if (_fwDryRun)
                {
                    var untouched = ended && !shell.Firmware.IsFirmwareUploading && maxPic32 == 0
                                    && shell.ConnectedDevices.Contains(device) && device.DeviceVersion == before;
                    Step(2, "FW-UPDATE", "dry-run", untouched,
                         $"answered CANCEL: command ended={ended}; IsFirmwareUploading={shell.Firmware.IsFirmwareUploading}; " +
                         $"PIC32 bar peak {maxPic32} %; still connected={shell.ConnectedDevices.Contains(device)}; " +
                         $"reports {device.DeviceVersion} (was {before}). Nothing was written.",
                         Capture(main, "fw-02-declined"));
                }
                DisconnectQuiet(shell, device);
                return;
            }

            Console.WriteLine($"[WARN] FW-UPDATE: flashing '{device.DeviceDisplayName}' (serial {serial}) {before} -> {offered}. " +
                              "Do not unplug the board. Its WiFi settings will be erased.");
            var noticesBefore = shell.NotificationList.ToList();
            sw.Restart();
            shell.Firmware.FirmwareUpdateConfirm.AffirmativeCommand.Execute(null);
            flashRun = run;
            string? dialogText = null;
            var completed = PumpUntil(() =>
            {
                dialogText ??= TakeDialogText(main);
                return run.IsCompleted;
            }, FirmwareRunTimeout);
            var runSeconds = sw.Elapsed.TotalSeconds;
            dialogText ??= TakeDialogText(main);

            // The two phases, judged apart (#329). A release run writes the PIC32 image, then runs the
            // WiFi-module step, and sets IsUploadComplete only after both; a WiFi failure therefore
            // also raises HasErrorOccured and leaves IsUploadComplete false. So the PIC32 phase is
            // judged by the bar at 100 % and by the run having moved on: to the WiFi step, which the
            // coordinator starts only after the write has returned, or (no WiFi step) to a clean end.
            // "Reading the WiFi settings" is the read after both phases, not the WiFi step.
            var wifiStarted = statuses.Any(s => s.Contains("WiFi", StringComparison.Ordinal) && s != ReadingWifiSettingsStatus);
            var pic32Done = maxPic32 == 100 && (wifiStarted || (!shell.Firmware.HasErrorOccured && shell.Firmware.IsUploadComplete));
            var works = completed && pic32Done;
            Step(2, "FW-UPDATE", "works", works,
                 $"run {(completed ? "ended" : $"STILL RUNNING at the {FirmwareRunTimeout.TotalMinutes:F0}-minute limit")} after {runSeconds:F1} s; " +
                 $"PIC32 bar peak {maxPic32} %; PIC32 complete={pic32Done}; WiFi step reached={wifiStarted}; " +
                 $"HasErrorOccured={shell.Firmware.HasErrorOccured}; IsUploadComplete={shell.Firmware.IsUploadComplete}; " +
                 $"dialog: {dialogText ?? "none"}; status lines: {string.Join(" > ", statuses)}",
                 Capture(main, "fw-03-after"), runSeconds);

            if (!completed)
            {
                // A read-back during a write is no read-back, and a disconnect or an exit can break
                // the write the timeout is reporting. Wait for the run instead; see WaitForFirmwareRun.
                Emit(2, "FW-UPDATE", "wifi", "not-run", "the update had not ended when the time limit passed");
                Emit(2, "FW-UPDATE", "persists", "not-run", "the update had not ended when the time limit passed");
                var late = WaitForFirmwareRun(run, main);
                Console.WriteLine($"[WARN] FW-UPDATE: the update ended {sw.Elapsed.TotalSeconds:F0} s after UPDATE; " +
                                  $"HasErrorOccured={shell.Firmware.HasErrorOccured}; IsUploadComplete={shell.Firmware.IsUploadComplete}; dialog: {late ?? "none"}");
                return;
            }

            ReportWifiStep(pic32Done, wifiStarted, maxWifi, shell.Firmware.HasErrorOccured, dialogText, statuses);

            // persists: the board, not the app's object. The coordinator copies the version it read
            // after the restart onto the device object, so only a fresh connection is a read-back.
            var notices = shell.NotificationList.Except(noticesBefore).Select(n => n.Message).ToList();
            foreach (var stale in shell.ConnectedDevices.ToList()) { DisconnectQuiet(shell, stale); }
            PumpFor(TimeSpan.FromSeconds(1));
            var again = ReconnectForSetup(shell, "FW-UPDATE persists", out var reconnectSeconds);
            var readBack = again?.DeviceVersion;
            var matches = FirmwareVersion.TryParse(readBack, out var got)
                          && FirmwareVersion.TryParse(expected, out var want)
                          && got.CompareTo(want) == 0;
            Step(2, "FW-UPDATE", "persists", matches,
                 again is null
                     ? $"could not reconnect {_port} after the flash ({reconnectSeconds:F1} s)"
                     : $"after a fresh connect the board reports '{readBack}', expected '{expected}' (was '{before}'); " +
                       $"reconnect {reconnectSeconds:F1} s; notifications the run raised: " +
                       (notices.Count == 0 ? "none" : string.Join(" | ", notices)),
                 Capture(main, "fw-04-reconnected"));
            if (again is not null) { DisconnectQuiet(shell, again); }
        }
        finally
        {
            // Also for an exception thrown while the write runs: never disconnect or shut down under it.
            WaitForFirmwareRun(flashRun, main);
            shell.Firmware.PropertyChanged -= Watch;
            StopAndDisconnect(shell);
            EmitSetupReconnectSummary();
        }
    }

    /// <summary>The status line of the WiFi-settings read after both phases
    /// (<c>FirmwareUpdateCoordinator.ReadingWifiSettingsStatus</c>, which is internal).</summary>
    private const string ReadingWifiSettingsStatus = "Reading the WiFi settings of the device...";

    /// <summary>
    /// Pumps until <paramref name="run"/> has ended, however long that takes, and returns the text of
    /// a dialog that opened meanwhile. A no-op for a run that has ended or never started. The rig does
    /// not cancel: a cancel in the middle of a PIC32 write leaves the board in its bootloader, and that
    /// choice belongs to the person who attends the flash, not to a timer. It also never disconnects
    /// or exits under a write, which could break the write.
    /// </summary>
    private static string? WaitForFirmwareRun(Task? run, Window main)
    {
        if (run is null || run.IsCompleted) { return null; }
        string? dialogText = null;
        Console.WriteLine("[WARN] FW-UPDATE: the update is still running. The rig waits for it to end before it " +
                          "disconnects or exits. Do not unplug the board.");
        while (!PumpUntil(() =>
               {
                   dialogText ??= TakeDialogText(main);
                   return run.IsCompleted;
               }, TimeSpan.FromMinutes(1)))
        {
            Console.WriteLine("[WARN] FW-UPDATE: still waiting for the update to end.");
        }
        return dialogText ?? TakeDialogText(main);
    }

    /// <summary>
    /// FW-UPDATE/wifi. A <c>.hex</c> upload is PIC32-only by design (#599), and off Windows the app
    /// skips an outdated or unreadable WINC module and says so (#330) — both are <c>not-run</c>, not a
    /// failure. A module that is already current fills the WiFi bar without a flash. Once the WiFi
    /// step has started, an error belongs to the WiFi step (or to the settings read after it, which the
    /// dialog names), never to the PIC32 write.
    /// </summary>
    private static void ReportWifiStep(bool pic32Done, bool wifiStarted, int maxWifi, bool errored, string? dialogText, List<string> statuses)
    {
        var wifiLines = statuses.Where(s => s.Contains("WiFi", StringComparison.Ordinal)).ToList();
        var said = wifiLines.Count == 0 ? "no WiFi status line" : string.Join(" > ", wifiLines);
        if (_fwUpdate != FirmwareLatest)
        {
            Emit(2, "FW-UPDATE", "wifi", "not-run", "a .hex upload is PIC32-only; the app runs the WiFi-module step only for a release (#599)");
        }
        else if (!pic32Done)
        {
            Emit(2, "FW-UPDATE", "wifi", "not-run", $"the PIC32 step did not complete, so the WiFi step did not run; {said}");
        }
        else if (!wifiStarted)
        {
            Emit(2, "FW-UPDATE", "wifi", "not-run", $"the app ran no WiFi step (a device with no separate WiFi module skips it); {said}");
        }
        else if (statuses.Contains(FirmwareUpdateCoordinator.WifiFlashUnavailableMessage))
        {
            Emit(2, "FW-UPDATE", "wifi", "not-run", $"this computer cannot flash the WINC module and the app skipped it (#330): {said}");
        }
        else
        {
            Step(2, "FW-UPDATE", "wifi", maxWifi == 100 && !errored,
                 $"WiFi bar peak {maxWifi} %; HasErrorOccured={errored}; dialog: {dialogText ?? "none"}; {said}", null);
        }
    }

    /// <summary>The text of the first dialog the shell has opened over <paramref name="main"/> (a
    /// success or error dialog), which is then closed as the user's OK would; null when none is open.</summary>
    private static string? TakeDialogText(Window main)
    {
        if (main.OwnedWindows.FirstOrDefault() is not { } dialog) { return null; }
        var text = string.Join(" | ", dialog.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => !string.IsNullOrEmpty(t.Text)).Select(t => t.Text!.Replace('\n', ' ')));
        dialog.Close();
        Pump();
        return text;
    }
}
