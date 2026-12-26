using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Daqifi.Desktop.ViewModels;

// HeadlessBench — the avalonia-full-test skill's T2/T3 rig. See
// ~/.claude/skills/avalonia-full-test/references/harness.md for the why; the short version:
//
//   * Boots the real app headless the way tools/parity-audit/AvaloniaCapture does.
//   * Connects through ConnectionDialogViewModel.ConnectManualSerialCommand — the user's path —
//     not by constructing a SerialStreamingDevice, so registration, duplicate check, status
//     string and hot-plug hand-off all run.
//   * Builds the Devices and Channels pane view models the way their views build them
//     (DevicesPanePrototype.axaml.cs / ChannelsPanePrototype.axaml.cs both just `new` one), so the
//     tile rows and the channel-drawer rows drive real commands and read real tiles.
//   * Every Step: drive → assert what Core/the device says → pump → assert what the UI shows →
//     capture a PNG → emit a results.jsonl line. Both assertions, always: a device that streams
//     while the graph stays flat is the lie this rig exists to catch.
//   * DAQIFI_TEST_MODE=1 swaps the firewall message box for a no-op and leaves the HID bootloader
//     watcher unstarted (it takes exclusive HID handles). It does not disable serial connection.
//   * DAQIFI_DATA_DIR is always set — under <out>/appdata — so a run can never touch the user's
//     real ~/Library/Application Support/DAQiFi.
//
// Usage:
//   HeadlessBench --port /dev/cu.usbmodemNNNN --out <run-dir> [--rate 100] [--seconds 5]
//   HeadlessBench --scripted <state> --out <run-dir>          (T1; no board — see ScriptedStates.cs)
//   HeadlessBench --scripted signal-lab --draw-nothing --out <run-dir>   (the time of the app without that of the drawing)
//   HeadlessBench --window <look|maximum> --out <run-dir>     (a real window, no board — see RealWindow.cs)
//   HeadlessBench --board <port> [--scan-late] [--same <Hz>] [--lose <percent>]  (a simulated board for the real app — see SimulatedBoard.cs)
//   HeadlessBench --list                                      (the names of the --scripted states)
//   DAQIFI_RESTORE_NAME=<name> HeadlessBench --port ... --out ...   (repair; see RunRestoreName)
//   HeadlessBench --port ... --out ... --fw-update <file.hex|latest> [--fw-expect <ver>] --dry-run
//       (FW-UPDATE; see FirmwareUpdate.cs. Without --dry-run it needs --i-know-this-erases-wifi:
//        a real flash erases the bench board's WiFi settings, so it is a human-attended step.)
//
// Exit code 1 on any [FAIL]. Rows covered with a board: CONN-USB, DEV-INFO, DEV-TILE, CH-TILE,
// DEV-RATE, CH-AI, STREAM-AI, STREAM-GAP, LOG-SESSION, GRAPH-LIVE, CH-DIO, CH-PWM, SD-LIST,
// CONN-DISC, DEV-NAME (HardwareSequence.cs). The rows that need none are in ScriptedStates.cs.
// Add a Step per matrix row; keep the shape.

internal static partial class HeadlessBench
{
    private static string _out = "";
    private static string _port = "";
    private static int _rate = 100;
    private static int _seconds = 5;
    private static string? _scripted;

    /// <summary>The time of the UI thread is then that of the app alone. The software drawing of the rig takes much more, and a
    /// real window has it on another thread and on the graphics chip.</summary>
    private static bool _drawNothing;
    private static string? _restoreName;

    /// <summary>How long the app took to start, with the load of the stored sessions.</summary>
    private static TimeSpan _boot;

    public static int Main(string[] args)
    {
        if (args is ["--list"])
        {
            foreach (var known in ScriptedStates) { Console.WriteLine($"{known.Name,-24} {known.Row,-14} {known.Proves}"); }
            return 0;
        }
        if (args is ["--board", var board, .. var options]) { return SimulatedBoard.Run(board, options); }
        if (!ParseArgs(args)) { return 2; }
        var state = ScriptedStates.FirstOrDefault(s => s.Name == _scripted);

        // Setup is inside the guard: an unwritable --out or a failed icon registration is an
        // argument problem, and exit 2 is what the usage block documents for one. Outside the
        // guard it was a stack trace instead, from a process that had not yet touched the board.
        try
        {
            Directory.CreateDirectory(Path.Combine(_out, "shots"));
            Directory.CreateDirectory(Path.Combine(_out, "appdata"));
            // Truncate rather than append. Two runs sharing an --out used to interleave their
            // verdicts in one file with nothing marking the boundary, so a reader could not tell
            // which run a [FAIL] came from; losing the older run is the lesser harm.
            File.WriteAllText(Path.Combine(_out, "results.jsonl"), "");
            Environment.SetEnvironmentVariable("DAQIFI_TEST_MODE", "1");
            Environment.SetEnvironmentVariable("DAQIFI_DATA_DIR", Path.Combine(_out, "appdata"));
            Daqifi.Avalonia.Services.AppIcons.EnsureRegistered();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"could not prepare --out '{_out}': {ex.Message}");
            return 2;
        }

        if (_window is not null) { return RunRealWindow(); }

        // The database a --scripted state needs has to exist BEFORE the app boots: the one caller
        // of LoggingManager.ReloadPersistedLoggingSessions is DaqifiViewModel's one-time init,
        // which runs inside SetupWithLifetime below. Seeding afterwards would be the rig putting
        // rows in a list the app had already finished loading — the opposite of the state being
        // scripted, which is "the app launched and found this on disk".
        if (state is not null)
        {
            try
            {
                SeedScriptedDatabase(state);
            }
            catch (Exception ex)
            {
                // A [FAIL], not exit 2: the arguments were fine and the rig got as far as writing
                // to the run directory, so this is the rig failing rather than being misused.
                Console.WriteLine($"[FAIL] seed '{state.Name}': {ex}");
                return 1;
            }
        }

        var lifetime = new ClassicDesktopStyleApplicationLifetime
        {
            Args = args,
            ShutdownMode = ShutdownMode.OnExplicitShutdown,
        };

        // Timed because for LOGGED-LIST the boot IS the check: the 500 seeded sessions are read,
        // purged, backfilled and bound during SetupWithLifetime, so this is the only stopwatch
        // that can span the load the row is about.
        var boot = Stopwatch.StartNew();
        try
        {
            AppBuilder.Configure<Daqifi.Avalonia.App>()
                .UseSkia()
                .UseHarfBuzz()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = _drawNothing })
                .SetupWithLifetime(lifetime);
            _boot = boot.Elapsed;
            Console.WriteLine("[OK]   app boot");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] app boot: {ex}");
            return 1;
        }

        try
        {
            var main = lifetime.MainWindow ?? throw new InvalidOperationException("no MainWindow after boot");
            main.Width = 1440; main.Height = 900;
            Pump();
            var shell = main.DataContext as DaqifiViewModel
                        ?? throw new InvalidOperationException($"MainWindow.DataContext is {main.DataContext?.GetType().Name ?? "null"}, expected DaqifiViewModel");

            if (_restoreName is not null)
            {
                RunRestoreName(shell);
            }
            else if (_fwUpdate is not null)
            {
                RunFirmwareUpdate(main, shell);
            }
            else if (state is not null)
            {
                RunScripted(main, shell, state);
            }
            else
            {
                RunHardwareSequence(main, shell);
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] run: {ex}");
        }
        finally
        {
            try { lifetime.Shutdown(); Pump(); }
            catch (Exception ex) { Console.WriteLine($"[WARN] shutdown: {ex.Message}"); }
        }

        ReportPumpLatency();
        Console.WriteLine($"done -> {_out}");
        return _failed ? 1 : 0;
    }

    private static bool ParseArgs(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            try
            {
                switch (args[i])
                {
                    case "--port": _port = Next(); break;
                    case "--out": _out = Path.GetFullPath(Next()); break;
                    case "--rate": _rate = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--seconds": _seconds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--scripted": _scripted = Next(); break;
                    case "--draw-nothing": _drawNothing = true; break;
                    case "--window": _window = Next(); break;
                    case "--all-ai": _allAi = true; break;
                    case "--hold-ui": _holdUiSeconds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--hold-reader": _holdReaderSeconds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--fw-update": _fwUpdate = Next(); break;
                    case "--fw-expect": _fwExpect = Next(); break;
                    case "--dry-run": _fwDryRun = true; break;
                    case "--i-know-this-erases-wifi": _fwConfirmed = true; break;
                    default: Console.WriteLine($"unknown argument '{args[i]}'"); return false;
                }
            }
            catch (Exception ex) { Console.WriteLine(ex.Message); return false; }
        }
        // An environment variable rather than a flag on purpose: the one thing that reaches for it
        // is a human or an agent pasting the recovery line DEV-NAME/cleanup prints when it could
        // not put the board back, and that line has to survive being copied out of a log.
        _restoreName = Environment.GetEnvironmentVariable("DAQIFI_RESTORE_NAME");
        if (string.IsNullOrWhiteSpace(_restoreName)) { _restoreName = null; }

        if (string.IsNullOrEmpty(_out)) { Console.WriteLine("--out <run-dir> is required"); return false; }
        // Before the generic checks, so a flash combined with a mode it must never run in is refused
        // with the reason, not with whichever generic rule happens to trip first.
        if (CheckFirmwareArgs() is { } firmwareRefusal) { Console.WriteLine(firmwareRefusal); return false; }
        if (_restoreName is not null && _scripted is not null) { Console.WriteLine("DAQIFI_RESTORE_NAME repairs a real board; it cannot be combined with --scripted"); return false; }
        if (_window is not null)
        {
            if (_window is "look" or "maximum" && _scripted is null && _port == "") { return true; }
            Console.WriteLine("--window needs look or maximum, and goes with no --port and no --scripted");
            return false;
        }

        if (_scripted is null && string.IsNullOrEmpty(_port)) { Console.WriteLine("--port <serial port> or --scripted <state> is required"); return false; }
        // A typo'd state is a bad argument, and it has to be rejected HERE: past this point the
        // next thing that would notice is the seed, and by then the run directory has been written
        // and the exit code would be 1 (a failing check) rather than 2 (a misuse).
        if (_scripted is not null && ScriptedStates.All(s => s.Name != _scripted))
        {
            Console.WriteLine($"unknown --scripted state '{_scripted}'; known states: {string.Join(", ", ScriptedStates.Select(s => s.Name))}");
            return false;
        }
        if (_rate < 1 || _seconds < 1) { Console.WriteLine("--rate and --seconds must be >= 1"); return false; }
        return true;
    }
}
