using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using DesktopApp = Daqifi.Desktop.App;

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
//   HeadlessBench --scripted <state> --out <run-dir>          (T1; no board — see RunScripted)
//   DAQIFI_RESTORE_NAME=<name> HeadlessBench --port ... --out ...   (repair; see RunRestoreName)
//   HeadlessBench --port ... --out ... --fw-update <file.hex|latest> [--fw-expect <ver>] --dry-run
//       (FW-UPDATE; see FirmwareUpdate.cs. Without --dry-run it needs --i-know-this-erases-wifi:
//        a real flash erases the bench board's WiFi settings, so it is a human-attended step.)
//
// Exit code 1 on any [FAIL]. Rows covered with a board: CONN-USB, DEV-INFO, DEV-TILE, CH-TILE,
// DEV-RATE, CH-AI, STREAM-AI, STREAM-GAP, LOG-SESSION, GRAPH-LIVE, CH-DIO, CH-PWM, SD-LIST,
// CONN-DISC, DEV-NAME. Rows covered by --scripted, which needs none: LOGGED-LIST, LOGGED-PLOT, EXPORT-FAIL,
// LOGGED-NAME, LOGGED-DEL (their double is a seeded database) and SD-LIST, CONN-LOST, CONN-DISC, LOG-MODE, DEV-NAME
// (their double is a ScriptedDevice).
// Add a Step per matrix row; keep the shape.

internal static partial class HeadlessBench
{
    private static string _out = "";
    private static string _port = "";
    private static int _rate = 100;
    private static int _seconds = 5;
    private static string? _scripted;
    private static string? _restoreName;
    private static bool _failed;

    /// <summary>Which row the end-of-run UI-stall probe belongs to. GRAPH-LIVE is the live plot,
    /// which is what a hardware run stalls on; a --scripted run never opens it, so each state
    /// re-points this at the row it actually exercised rather than filing its latency under a row
    /// the run did not run.</summary>
    private static (int Tier, string Row) UiProbe = (2, "GRAPH-LIVE");
    private static readonly List<double> PumpLatenciesMs = [];
    private static readonly List<string> SetupReconnectRetries = [];
    private static readonly Vector Dpi = new(96, 96);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static int Main(string[] args)
    {
        if (!ParseArgs(args)) { return 2; }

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

        // The database a --scripted state needs has to exist BEFORE the app boots: the one caller
        // of LoggingManager.ReloadPersistedLoggingSessions is DaqifiViewModel's one-time init,
        // which runs inside SetupWithLifetime below. Seeding afterwards would be the rig putting
        // rows in a list the app had already finished loading — the opposite of the state being
        // scripted, which is "the app launched and found this on disk".
        if (_scripted is not null)
        {
            try
            {
                SeedScriptedDatabase();
            }
            catch (Exception ex)
            {
                // A [FAIL], not exit 2: the arguments were fine and the rig got as far as writing
                // to the run directory, so this is the rig failing rather than being misused.
                Console.WriteLine($"[FAIL] seed '{_scripted}': {ex}");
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
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithLifetime(lifetime);
            boot.Stop();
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
            else if (_scripted is not null)
            {
                RunScripted(main, shell, boot.Elapsed);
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

    // ---------------------------------------------------------------- the T2 sequence

    private static void RunHardwareSequence(Window main, DaqifiViewModel shell)
    {
        try
        {
            RunHardwareSteps(main, shell);
        }
        finally
        {
            // The normal path stops logging and disconnects itself, so this is only for the paths
            // that never reach it. Without it, an exception after IsLogging=true leaves the board
            // streaming into a process that has already exited, and the NEXT run connects to a
            // device that is still pushing samples — on a shared bench board, somebody else's
            // mystery failure.
            StopAndDisconnect(shell);
        }
    }

    /// <summary>Best-effort undo of anything the sequence left running. Idempotent: on the normal
    /// path both halves are already done and this does nothing.</summary>
    private static void StopAndDisconnect(DaqifiViewModel shell)
    {
        try
        {
            if (shell.IsLogging)
            {
                Console.WriteLine("[WARN] cleanup: logging still on, stopping it");
                shell.IsLogging = false;
                PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(5));
            }
        }
        catch (Exception ex) { Console.WriteLine($"[WARN] cleanup stop logging: {ex.Message}"); }

        foreach (var stranded in shell.ConnectedDevices.ToList())
        {
            try
            {
                Console.WriteLine($"[WARN] cleanup: disconnecting '{stranded.DeviceSerialNo}' left connected by an aborted run");
                shell.DisconnectDeviceCommand.Execute(stranded);
                PumpUntil(() => !shell.ConnectedDevices.Contains(stranded), TimeSpan.FromSeconds(10));
            }
            catch (Exception ex) { Console.WriteLine($"[WARN] cleanup disconnect: {ex.Message}"); }
        }
    }

    private static void RunHardwareSteps(Window main, DaqifiViewModel shell)
    {
        var threadsBefore = Process.GetCurrentProcess().Threads.Count;

        // CONN-USB — through the dialog's manual-port path, the same code a user's click runs.
        var device = ConnectSerial(shell, out var connectSeconds);
        Step(2, "CONN-USB", "works", device is not null,
             device is not null
                 ? $"connected {_port} in {connectSeconds:F1} s; ConnectedDevices={shell.ConnectedDevices.Count}; status='{ConnectionManager.Instance.ConnectionStatusString}'"
                 : $"no device in ConnectedDevices after 20 s; status='{ConnectionManager.Instance.ConnectionStatusString}'",
             Capture(main, "t2-01-connected"), connectSeconds);
        if (device is null) { return; }
        var sw = new Stopwatch();

        // DEV-INFO — what the app knows about the board. The UI half of this row is the PNG.
        var serial = device.DeviceSerialNo;
        var fw = device.DeviceVersion;
        Step(2, "DEV-INFO", "works", !string.IsNullOrWhiteSpace(serial) && !string.IsNullOrWhiteSpace(fw),
             $"serial='{serial}' fw='{fw}' name='{device.DeviceDisplayName}' channels={device.DataChannels.Count}",
             Capture(main, "t2-02-devices"));

        // The two panes, built exactly as their views build them: DevicesPanePrototype.axaml.cs does
        // `new DevicesPaneViewModel(shell)` and ChannelsPanePrototype.axaml.cs does
        // `new ChannelsPaneViewModel()`, each on attach. #260 assumed reaching these
        // needed a helper layer because the shell does not expose them; it does not — constructing
        // one IS the user's path, and both populate themselves from ConnectionManager. They stay
        // alive for the rest of the run, as they do in the app, so the tiles below are live.
        using var devicesPane = new DevicesPaneViewModel(shell);
        using var channelsPane = new ChannelsPaneViewModel();
        Pump();

        // DEV-TILE — one tile per connected device, and the drawer that opens on a tile click reads
        // the device's own rate back. FrequencyHz is a device read, so a tile bound to a stale or
        // duplicated device object shows the wrong board's rate.
        devicesPane.OpenSettingsCommand.Execute(devicesPane.Devices.FirstOrDefault());
        Pump();
        Step(2, "DEV-TILE", "works",
             devicesPane.Devices.Count == shell.ConnectedDevices.Count
                 && devicesPane.HasConnectedDevice
                 && devicesPane.Devices.Any(t => ReferenceEquals(t.Device, device))
                 && ReferenceEquals(devicesPane.SelectedDevice, device),
             $"{devicesPane.Devices.Count} tile(s) for {shell.ConnectedDevices.Count} connected device(s); " +
             $"HasConnectedDevice={devicesPane.HasConnectedDevice}; drawer open on '{devicesPane.SelectedDevice?.DeviceSerialNo}' " +
             $"showing FrequencyHz={devicesPane.FrequencyHz}",
             Capture(main, "t2-03-device-tile"));
        devicesPane.CloseSettingsCommand.Execute(null);
        Pump();

        // CH-TILE — every channel the device reports gets exactly one tile, shelved by kind. The
        // count is the check: a channel with no tile is unreachable in the UI, and the pane drops
        // analog OUTPUTS on the floor by design (an Nq1 reports none), so they are excluded here
        // rather than counted as missing.
        var expectedAnalogIn = device.DataChannels.Count(c => c.IsAnalog && c.Direction == ChannelDirection.Input);
        var expectedDigitalOut = device.DataChannels.Count(c => c.IsDigital && (c.Direction == ChannelDirection.Output || c.IsPwmEnabled));
        var expectedDigitalIn = device.DataChannels.Count(c => c.IsDigital) - expectedDigitalOut;
        Step(2, "CH-TILE", "works",
             channelsPane.AnalogInputs.Count == expectedAnalogIn
                 && channelsPane.DigitalInputs.Count == expectedDigitalIn
                 && channelsPane.DigitalOutputs.Count == expectedDigitalOut
                 && channelsPane.HasConnectedDevice,
             $"tiles AI={channelsPane.AnalogInputs.Count}/{expectedAnalogIn} " +
             $"DI={channelsPane.DigitalInputs.Count}/{expectedDigitalIn} " +
             $"DO={channelsPane.DigitalOutputs.Count}/{expectedDigitalOut} " +
             $"against {device.DataChannels.Count} channels on '{device.DeviceDisplayName}' " +
             $"({device.DataChannels.Count(c => c.IsAnalog && c.IsOutput)} analog outputs, which the pane does not tile)",
             Capture(main, "t2-04-channel-tiles"));

        // DEV-RATE — the drawer's FREQUENCY control binds DevicesPaneViewModel.FrequencyHz, which
        // writes DaqifiViewModel.SelectedStreamingFrequency; that setter is guarded (it refuses a
        // change mid-session) and it writes back the value the device settled on. Assigning
        // device.StreamingFrequency directly, as this rig used to before streaming, skips the guard
        // and leaves the shell's own value stale — the STREAM-AI rate below now comes from here.
        // Selecting the device first is what clicking its tile does.
        // Assert against the rate the device will accept, not the one --rate asked for. The
        // wrapper holds an assignment to 1..MaxStreamingFrequency, so on a board whose advertised
        // ceiling is below --rate a correct clamp would read as the control failing to take. What
        // this row actually claims is that the write reached the device and that the shell reports
        // what the device holds; both survive the clamp. Same shape as the STREAM-AI comparison
        // below, one layer earlier (#281) — this one trips only above the board ceiling, because
        // the channel-set cap is not applied until the handoff to Core.
        shell.SelectedDevice = device;
        Pump();
        shell.SelectedStreamingFrequency = _rate;
        Pump();
        var rateCeiling = device.MaxStreamingFrequency;
        var acceptedRate = Math.Min(_rate, rateCeiling);
        Step(2, "DEV-RATE", "works",
             device.StreamingFrequency == acceptedRate && shell.SelectedStreamingFrequency == device.StreamingFrequency,
             $"asked for {_rate} Hz through SelectedStreamingFrequency, expected {acceptedRate} Hz" +
             (acceptedRate == _rate ? "" : $" (held under the {rateCeiling} Hz ceiling this device advertises)") +
             $"; device.StreamingFrequency={device.StreamingFrequency}, shell.SelectedStreamingFrequency={shell.SelectedStreamingFrequency}",
             Capture(main, "t2-05-rate"));

        var ai = device.DataChannels.FirstOrDefault(c => !c.IsDigital && !c.IsOutput);
        if (ai is null)
        {
            Emit(2, "CH-AI", "works", "not-run", $"device reports no analog inputs ({device.DataChannels.Count} channels total)");
            Emit(2, "STREAM-AI", "works", "not-run", "no analog input to stream");
            Emit(2, "GRAPH-LIVE", "works", "not-run", "no analog input to stream");
            Emit(2, "LOG-SESSION", "works", "not-run", "no analog input to stream");
        }
        else
        {
            // CH-AI — clicking the channel's tile runs ChannelsPaneViewModel.ToggleChannelCommand,
            // which gives the device the channel AND subscribes it in the logging manager. Only the
            // second half feeds the live plot; AddChannel alone streams into nothing, which is how
            // the first run of this rig produced a "No channels streaming" graph while samples
            // arrived. This rig used to make both calls itself, hand-mirroring a private method —
            // now the pane exists, the command is reachable and the copy is gone.
            var aiTile = channelsPane.AnalogInputs.FirstOrDefault(t => ReferenceEquals(t.Channel, ai));
            var toggled = Stopwatch.StartNew();
            channelsPane.ToggleChannelCommand.Execute(aiTile);

            // Core 2.0 records a channel switch when its command goes out, and a command sent while
            // another operation holds the device (the connect's own status read, right after a
            // connect) is parked until that operation ends. Measured here at about 1 s. The app
            // announces the switch when it lands, so wait for that rather than read it at once.
            PumpUntil(() => ai.IsActive && channelsPane.ActiveAnalogCount > 0, TimeSpan.FromSeconds(10));
            var landedAfter = toggled.Elapsed;
            if (_allAi) { EnableEveryOtherAnalogInput(channelsPane, ai); }
            var subscribed = LoggingManager.Instance.SubscribedChannels.Any(c => ReferenceEquals(c, ai));
            Step(2, "CH-AI", "works", ai.IsActive && subscribed && aiTile is { IsActive: true },
                 $"'{ai.Name}' IsActive={ai.IsActive} subscribed={subscribed}; tile IsActive={aiTile?.IsActive.ToString() ?? "no tile"}; " +
                 $"pane ActiveAnalogCount={channelsPane.ActiveAnalogCount}/{channelsPane.TotalAnalogCount}; " +
                 $"CanToggleLogging={shell.CanToggleLogging}; landed {landedAfter.TotalSeconds:F1} s after the click",
                 Capture(main, "t2-06-channel-on"));

            // STREAM-AI + LOG-SESSION + GRAPH-LIVE — the user path is the LOGGING toggle: it checks
            // disk space, opens a session, and LoggingFleet.Start streams every connected device.
            // Count samples AND record when each one reached the app's channel object, plus the
            // device's own timestamp. A bare count over a window under-reads when delivery is batched
            // (a 1 s batch missing from a 5 s window looks like an 80 Hz device); the max arrival gap
            // and the device-clock span separate "the device sampled slower" from "the app got the
            // samples late", which are different findings against different layers.
            var samples = 0;
            // One entry per sample, in delivery order, in both lists: when it reached the app's
            // channel object (ms on arrivalSw) and the device's own timestamp for it. Both rates
            // below are taken over the same samples from these, so the two clocks compare directly.
            var arrivals = new List<long>(_rate * (_seconds + 2));
            var stamps = new List<long>(_rate * (_seconds + 2));
            var deviceGaps = new DeviceGapTally();
            var arrivalSw = Stopwatch.StartNew();
            OnChannelUpdatedHandler counter = (_, sample) =>
            {
                Interlocked.Increment(ref samples);
                lock (arrivals)
                {
                    if (stamps.Count > 0) { deviceGaps.Note(sample.TimestampTicks - stamps[^1]); }
                    arrivals.Add(arrivalSw.ElapsedMilliseconds);
                    stamps.Add(sample.TimestampTicks);
                }
            };
            sw.Restart();
            shell.IsLogging = true;
            // Subscribe AFTER the toggle, and the ordering is load-bearing. The setter assigns
            // LoggingManager.Active synchronously, and OnActiveChanged re-adds HandleChannelUpdate
            // to every subscribed channel — so a handler added here runs AFTER it in the multicast
            // delegate, and anything this counter has seen, the logger was already offered.
            // Subscribing before the toggle put this counter FIRST, which made `counted` unsound as
            // the persistence floor below: the stop can land between the two callbacks, so a sample
            // could increment `counted` and then be dropped by HandleChannelUpdate's own guard —
            // reading out as database loss that never happened. The reverse order is safe, because
            // a sample that arrives before this line is missed by `counted` and only makes the
            // floor lower.
            ai.OnChannelUpdated += counter;
            var started = PumpUntil(() => Volatile.Read(ref samples) > 0, TimeSpan.FromSeconds(10));
            var latency = sw.Elapsed.TotalSeconds;
            // The rate this session is actually running at, read after the start because that is
            // when it is decided. InitializeStreaming re-reads the device's capability document and
            // holds the rate under current_max_rate_hz — the cap for the channel set enabled right
            // now, 7746 Hz on the bench Nq1 with one analog input against a 22000 Hz board ceiling
            // — and runs at the lowered value, RunningStreamingFrequency (#272, #1254). Measuring delivery
            // against --rate therefore reported a device honouring its own cap as a streaming
            // failure, and the row could not be told apart from one where nothing streamed at
            // all (#281).
            var commandedRate = device.RunningStreamingFrequency;
            var streamPumpsFrom = FrameLatenciesMs.Count;
            if (started) { PumpStreamWindow(shell, ai); }
            var streamPumpsTo = FrameLatenciesMs.Count;
            var redraw = started ? MeasureLiveRedraw(main) : default;
            var counted = samples;
            // Read the plot BEFORE stopping: LoggingManager clears the PlotLogger when Active goes false.
            // LoggedPoints, not LoggedChannels[..].Points: the LineSeries render through ItemsSource,
            // so their own Points lists stay empty while the plot is visibly drawing.
            var plotted = shell.Plotter?.LoggedPoints?.Values.Sum(l => l.Count) ?? -1;
            // A line break is a NaN point: one for each gap Core found in the stream (#629), and one
            // for each time the plot queue overflowed. A clean stream has none.
            var plotBreaks = shell.Plotter?.LoggedPoints?.Values.Sum(l => l.Count(p => double.IsNaN(p.X))) ?? -1;
            var plotSeries = shell.Plotter?.LoggedChannels?.Count ?? 0;
            // Hold the session BEFORE stopping — LoggingManager.Session is this run's row, and
            // LOG-SESSION below waits for its persisted sample count.
            var session = LoggingManager.Instance.Session;
            shell.IsLogging = false;
            PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(5));
            ai.OnChannelUpdated -= counter;
            // Session finalization is a fire-and-forget Task.Run that counts the session's rows in
            // the database and marshals the result back onto the UI thread, so it needs the pump to
            // land. SampleCount stays null until that COUNT returns: it is the one signal in the app
            // that the samples actually reached disk, which is what LOG-SESSION claims to check.
            //
            // Require it to account for every sample seen before the stop, not merely to be
            // positive: PersistSessionSampleCount waits a bounded 10 s for the database writer to
            // drain and then stores whatever COUNT returns, so a half-written session persists a
            // positive undercount and would satisfy a > 0 test. The comparison is >= and not ==
            // deliberately — `counted` is snapshotted before IsLogging goes false, so every sample
            // in it was delivered while the session was active and must be on disk, while samples
            // arriving during the stop itself may also land. The boundary can only add rows, so
            // equality would be flaky in the direction that does not indicate a bug.
            var persisted = started && PumpUntil(() => session?.SampleCount >= counted, TimeSpan.FromSeconds(30));
            Pump();

            var shot = Capture(main, "t2-07-streamed");
            // A rate is intervals over time. N samples hold N - 1 intervals, so each rate here is
            // (N - 1) / the span from the first to the last of those same N samples, on both clocks.
            // N / span over-reads by 1 / (N - 1) — invisible at 100 Hz, but at --rate 1 it read nine
            // samples one second apart as "1.1 Hz" and failed a board that was on time. The span
            // used to run from the first arrival to after the redraw probe, which also let the
            // window grow by up to one period past the last sample. N is `counted`, the samples seen
            // before the stop; the counter records until it is unsubscribed, so the lists may hold
            // a few more, and those stay out of both spans.
            double window, deviceSpan;
            int spanned;
            lock (arrivals)
            {
                spanned = Math.Min(counted, arrivals.Count);
                window = spanned > 1 ? (arrivals[spanned - 1] - arrivals[0]) / 1000.0 : 0;
                deviceSpan = spanned > 1 ? (stamps[spanned - 1] - stamps[0]) / (double)TimeSpan.TicksPerSecond : double.NaN;
            }
            var effective = window > 0 ? (spanned - 1) / window : 0;
            var asked = commandedRate == _rate ? "" : $" after --rate asked for {_rate} Hz";
            var within = started && commandedRate > 0 && Math.Abs(effective - commandedRate) <= commandedRate * 0.1;
            Step(2, "STREAM-AI", "works", within,
                 started
                     ? $"{counted} samples, first to last {window:F2} s apart, after a {latency:F1} s start latency -> {effective:F2} Hz effective " +
                       $"against {commandedRate} Hz commanded{asked} on '{ai.Name}'; " +
                       $"IsStreaming after stop={(device as AbstractStreamingDevice)?.IsStreaming}"
                     : $"no sample within 10 s of IsLogging=true at {commandedRate} Hz{asked}; " +
                       $"LoggingManager.Active={LoggingManager.Instance.Active}",
                 shot, window);
            var listed = session is not null && LoggingManager.Instance.LoggingSessions.Any(s => s.ID == session.ID);
            Step(2, "LOG-SESSION", "works",
                 started && !LoggingManager.Instance.Active && !shell.IsLogging && persisted && listed,
                 session is null
                     ? $"no LoggingSession was created; SessionStartFailure='{LoggingManager.Instance.SessionStartFailure}'"
                     : $"IsLogging toggled on/off; LoggingManager.Active={LoggingManager.Instance.Active}; IsLogging={shell.IsLogging}; " +
                       $"session {session.ID} '{session.Name}' persisted SampleCount=" +
                       $"{session.SampleCount?.ToString(CultureInfo.InvariantCulture) ?? "null (finalization did not report within 30 s)"} " +
                       $"counted in the database, against {counted} samples seen before the stop — " +
                       $"{(session.SampleCount is { } n ? (n >= counted ? $"all accounted for (+{n - counted} across the stop boundary)" : $"SHORT BY {counted - n}") : "not comparable")}; " +
                       $"listed in LoggingSessions={listed}",
                 shot);
            Step(2, "GRAPH-LIVE", "works", plotted > 0,
                 plotted >= 0
                     ? $"PlotLogger had {plotted} points across {plotSeries} series while streaming, {plotBreaks} of them line breaks (read before stop clears it)"
                     : "shell.Plotter is null — live plot not constructed",
                 shot);

            // Delivery shape — the "unexpected" half of STREAM-AI. An arrival gap is judged by how
            // late it is: how far it runs past the sample period, not how long it is. The bars were
            // absolute (100 ms counted, 250 ms a finding), which held only while the period was
            // negligible; at --rate 1 every gap is a 1000 ms period and an on-time stream read as
            // a finding. At 100 Hz and up the period is 10 ms or less, so the bars are within
            // 10 ms of what they were. A dropped sample still counts: it leaves a gap one whole
            // period late.
            var periodMs = commandedRate > 0 ? 1000.0 / commandedRate : 0;
            long maxGap = 0, lateGaps = 0;
            lock (arrivals)
            {
                for (var i = 1; i < arrivals.Count; i++)
                {
                    var g = arrivals[i] - arrivals[i - 1];
                    if (g > maxGap) { maxGap = g; }
                    if (g - periodMs > 100) { lateGaps++; }
                }
            }
            var maxLateMs = Math.Max(0, maxGap - periodMs);
            // DataSample.TimestampTicks are DateTime ticks (100 ns) — Core has already converted the
            // device's counter (TimestampFrequency, 42 MHz on an Nq1) into a DateTime. So deviceSpan
            // is "how much time the device *claims* passed" between the first and last counted
            // sample; the wall-clock window is how much actually did between the same two. When
            // the two disagree the finding is about the device's timebase.
            var tsFreq = (device as AbstractStreamingDevice)?.TimestampFrequency ?? 0;
            var deviceRate = double.IsNaN(deviceSpan) || deviceSpan <= 0 ? double.NaN : (spanned - 1) / deviceSpan;
            var clockSkew = double.IsNaN(deviceSpan) || window <= 0 ? double.NaN : deviceSpan / window;
            Emit(2, "STREAM-AI", "unexpected", maxLateMs > 250 || Math.Abs(clockSkew - 1) > 0.05 ? "finding" : "pass",
                 $"arrival gaps: max {maxGap} ms against a {periodMs:F1} ms sample period ({maxLateMs:F0} ms late), " +
                 $"{lateGaps} more than 100 ms late across {arrivals.Count} samples; " +
                 $"device-stamped span {deviceSpan:F2} s vs wall-clock {window:F2} s over the same {spanned} samples " +
                 $"(ratio {clockSkew:F3}; device counter {tsFreq} Hz) " +
                 $"-> {deviceRate:F2} Hz by device timestamps, {effective:F2} Hz by wall clock");
            ReportStreamGap(main, shell, device, deviceGaps, commandedRate, shot);
            ReportStreamLoad(device, ai, started, counted, window, commandedRate, deviceSpan, deviceGaps,
                             streamPumpsFrom, streamPumpsTo, redraw, session, shot);
            if (_allAi)
            {
                // A load run ends here: the rows below rename the board and drive its pins, which a
                // repeated stress run has no business doing. Leave the shared board with no channel on.
                DisableEveryAnalogInput(channelsPane);
                shell.DisconnectDeviceCommand.Execute(device);
                PumpUntil(() => !shell.ConnectedDevices.Contains(device), TimeSpan.FromSeconds(10));
                return;
            }
        }

        // CH-DIO — the drawer's DIRECTION and OUTPUT STATE radios bind SelectedChannel.IsOutput and
        // SelectedChannel.IsDigitalOn (ChannelsPanePrototype.axaml), and the drawer opens on the
        // tile's gear — ChannelsPaneViewModel.OpenSettingsCommand. Calling device.SetChannelDirection
        // / device.SetChannelOutputValue instead sends the SCPI write WITHOUT moving the bound
        // property, so the tile keeps showing the old state: the second trap in this rig's README,
        // and the one that produced two false failures the last time these rows were written.
        // A PWM-capable line is preferred so CH-PWM below can use the same channel.
        var dio = device.DataChannels.FirstOrDefault(c => c.IsDigital && c.IsPwmCapable)
                  ?? device.DataChannels.FirstOrDefault(c => c.IsDigital);
        if (dio is null)
        {
            Emit(2, "CH-DIO", "works", "not-run", $"device reports no digital channels ({device.DataChannels.Count} channels total)");
            Emit(2, "CH-PWM", "works", "not-run", "no digital channel to drive");
        }
        else
        {
            // Everything this pair touches — direction, drive state, PWM mode, duty — is state the
            // BOARD keeps across a host disconnect. So snapshot all four, not just the two these
            // rows write directly, and restore from a `finally`: an exception between the PWM
            // enable and disable below would otherwise leave a shared bench board driving a pin
            // nobody asked it to drive, which is the same harm the run-level StopAndDisconnect
            // exists to prevent for streaming.
            var dioWasOutput = dio.IsOutput;
            var dioWasOn = dio.IsDigitalOn;
            var dioWasPwm = dio.IsPwmEnabled;
            var dioWasDuty = dio.PwmDutyCyclePercent;
            try
            {
                if (dio.IsPwmEnabled)
                {
                    // Same persistence, read the other way: this row can be HANDED a pin already in
                    // PWM by a previous run or another user of the bench. While PWM is on the tile
                    // renders "PWM n%" and hides the drive toggle, so CH-DIO's assertions below
                    // would fail on inherited state rather than on anything this run did. Establish
                    // the state the row is about; the finally puts PWM back.
                    Console.WriteLine($"[WARN] '{dio.Name}' arrived with PWM enabled; disabling it for CH-DIO");
                    dio.IsPwmEnabled = false;
                    Pump();
                }

                channelsPane.OpenSettingsCommand.Execute(FindTile(channelsPane, dio));
                Pump();
                var opened = channelsPane.IsSettingsOpen && ReferenceEquals(channelsPane.SelectedChannel, dio);
                dio.IsOutput = true;
                // Flipping direction re-shelves the tile, and the pane posts that rebuild at
                // Background priority — so the tile object is disposed and replaced on a later pump,
                // and every read below re-fetches rather than holding the one from before the flip.
                PumpUntil(() => channelsPane.DigitalOutputs.Any(t => ReferenceEquals(t.Channel, dio)), TimeSpan.FromSeconds(5));
                dio.IsDigitalOn = true;
                Pump();
                var dioTile = FindTile(channelsPane, dio);
                Step(2, "CH-DIO", "works",
                     opened && dio.IsOutput && dio.Direction == ChannelDirection.Output && dio.IsDigitalOn
                         && dioTile is { Value: "HIGH", TypeLabel: "DIGITAL OUT", ShowDriveToggle: true }
                         && channelsPane.DigitalOutputs.Contains(dioTile),
                     $"'{dio.Name}': drawer open on it={opened}; IsOutput={dio.IsOutput} Direction={dio.Direction} " +
                     $"IsDigitalOn={dio.IsDigitalOn}; tile label='{dioTile?.TypeLabel}' value='{dioTile?.Value}', " +
                     $"shelved in {(dioTile is not null && channelsPane.DigitalOutputs.Contains(dioTile) ? "DigitalOutputs" : "the wrong section")}",
                     Capture(main, "t2-08-digital-out"));

                if (!dio.IsPwmCapable)
                {
                    Emit(2, "CH-PWM", "works", "not-run",
                         $"no PWM-capable digital channel on this board ('{dio.Name}' is not one; " +
                         $"{device.DataChannels.Count(c => c.IsDigital)} digital channels)");
                }
                else
                {
                    // CH-PWM — the drawer's PWM toggle and DUTY CYCLE slider bind
                    // SelectedChannel.IsPwmEnabled and .PwmDutyCyclePercent. IsPwmEnabled reads
                    // Core's mirror of the last state it actually commanded, so a command the device
                    // refuses leaves it false: that is the assertion doing the work here, not the
                    // write. Two different write paths, so both are checked: with PWM off the setter
                    // only updates Core's bookkeeping and the value is applied by the next enable;
                    // with PWM on it is commanded live.
                    dio.PwmDutyCyclePercent = 25;
                    var seeded = dio.PwmDutyCyclePercent;
                    dio.IsPwmEnabled = true;
                    Pump();
                    var pwmOn = dio.IsPwmEnabled;
                    dio.PwmDutyCyclePercent = 60;
                    PumpUntil(() => channelsPane.DigitalOutputs.Any(t => ReferenceEquals(t.Channel, dio)), TimeSpan.FromSeconds(5));
                    var pwmTile = FindTile(channelsPane, dio);
                    Step(2, "CH-PWM", "works",
                         pwmOn && seeded == 25 && dio.PwmDutyCyclePercent == 60
                             && pwmTile is { IsPwmActive: true, ShowDriveToggle: false, Value: "PWM 60%" },
                         $"'{dio.Name}' seeded {seeded}% before enabling, IsPwmEnabled={pwmOn}, then " +
                         $"duty={dio.PwmDutyCyclePercent}% commanded live at the device-wide " +
                         $"{device.PwmFrequencyHz} Hz; tile value='{pwmTile?.Value}' IsPwmActive={pwmTile?.IsPwmActive} " +
                         $"ShowDriveToggle={pwmTile?.ShowDriveToggle} (the drive toggle is hidden while PWM runs — " +
                         "the hardware ignores digital state writes on a PWM-active channel)",
                         Capture(main, "t2-09-pwm"));

                    // Limits. The slider is 1-100, but the property is what a binding writes, and
                    // Core rejects a duty of 0 outright (the firmware stores it and never applies
                    // it, so the old duty keeps toggling). Both ends must coerce rather than command.
                    dio.PwmDutyCyclePercent = 0;
                    var coercedLow = dio.PwmDutyCyclePercent;
                    dio.PwmDutyCyclePercent = 101;
                    var coercedHigh = dio.PwmDutyCyclePercent;
                    Step(2, "CH-PWM", "limits", coercedLow == 1 && coercedHigh == 100,
                         $"duty 0 -> {coercedLow}%, duty 101 -> {coercedHigh}% (commandable range is 1-100)", null);

                    dio.IsPwmEnabled = false;
                    Pump();
                    // Disabling PWM leaves the pin transiently high-impedance and Core zeroes the
                    // channel's stored output value; the app hydrates IsDigitalOn from that, so the
                    // tile cannot go on claiming HIGH for a pin nothing is driving.
                    var settledTile = FindTile(channelsPane, dio);
                    Emit(2, "CH-PWM", "unexpected", !dio.IsPwmEnabled && !dio.IsDigitalOn ? "pass" : "finding",
                         $"after disabling PWM: IsPwmEnabled={dio.IsPwmEnabled} IsDigitalOn={dio.IsDigitalOn}, " +
                         $"tile value='{settledTile?.Value}'");
                }
            }
            finally
            {
                // Restore in an order the hardware accepts: PWM off first, because the firmware
                // ignores direction and state writes while it drives the pin; then the duty, which
                // with PWM off is bookkeeping only; then the drive state and the direction, so the
                // pin is taken low before it is released back to an input; and PWM last, since
                // re-enabling it re-commands the duty just restored in Core's documented
                // duty → frequency → enable order.
                //
                // Each step is guarded on its OWN, not the five together: a single guard means the
                // first setter that throws skips the four after it, and the ones after it are the
                // steps that stop the pin being driven. Nothing here rethrows, so cleanup can never
                // mask the failure that brought us into this finally.
                var restoreErrors = new List<string>();
                void Restore(string what, Action set)
                {
                    try { set(); }
                    catch (Exception ex) { restoreErrors.Add($"{what} ({ex.Message})"); }
                }

                Restore("PWM off", () => dio.IsPwmEnabled = false);
                Restore("duty", () => dio.PwmDutyCyclePercent = dioWasDuty);
                Restore("drive state", () => dio.IsDigitalOn = dioWasOn);
                Restore("direction", () => dio.IsOutput = dioWasOutput);
                Restore("PWM mode", () => dio.IsPwmEnabled = dioWasPwm);
                Restore("close drawer", () => channelsPane.CloseSettingsCommand.Execute(null));
                Pump();

                // Then check the restore rather than assuming it. Only partly observable from here,
                // and the row says which half is which: IsPwmEnabled and PwmDutyCyclePercent read
                // Core's mirror of the last state it successfully COMMANDED, so they carry real
                // signal; IsOutput and IsDigitalOn are local properties holding whatever was last
                // assigned, so they cannot. The device layer logs and swallows a failed command
                // rather than returning one (AbstractStreamingDevice.ExecuteDeviceCommand), so this
                // read-back is the strongest evidence available without changing the app for the
                // benefit of its own test rig.
                //
                // This is a Step, not an unexpected-probe: leaving a shared bench board driving a
                // pin is worth a red run, and the next agent finding out from the exit code beats
                // finding out from their own mystery failure.
                var restored = dio.IsPwmEnabled == dioWasPwm && dio.PwmDutyCyclePercent == dioWasDuty;
                Step(2, "CH-DIO", "cleanup", restored && restoreErrors.Count == 0,
                     $"'{dio.Name}' left at IsPwmEnabled={dio.IsPwmEnabled} (was {dioWasPwm}) and " +
                     $"duty={dio.PwmDutyCyclePercent}% (was {dioWasDuty}) — both read back from Core's " +
                     $"commanded-state mirror; IsOutput={dio.IsOutput} (was {dioWasOutput}) and " +
                     $"IsDigitalOn={dio.IsDigitalOn} (was {dioWasOn}) are local properties, so they " +
                     "echo the assignment rather than confirm the device took it" +
                     (restoreErrors.Count == 0 ? "" : $"; restore threw on {string.Join(", ", restoreErrors)}"),
                     null);
            }
        }

        // SD-LIST — the Logged Data pane's device-file list. shell.DeviceLogsViewModel is the
        // instance that pane binds (LoggedDataPanePrototype.axaml) and RefreshFilesCommand is its
        // REFRESH button. It runs here, after the stream has stopped, because the app refuses SD
        // file access while the device is streaming or logging to its card
        // (SdOperationBlockedException -> SdCardState.Busy). The visible pane can refresh on
        // selection, so wait for the command to come free rather than racing it: a second
        // ExecuteAsync while the first is in flight is dropped, and this row would then be
        // asserting on the earlier listing without saying so.
        var logs = shell.DeviceLogsViewModel;
        logs.SelectedDevice = device;
        PumpUntil(() => !logs.IsBusy && logs.RefreshFilesCommand.CanExecute(null), TimeSpan.FromSeconds(60));
        sw.Restart();
        var listing = logs.RefreshFilesCommand.ExecuteAsync(null);
        PumpUntil(() => listing.IsCompleted, TimeSpan.FromSeconds(60));
        Pump();
        var sdShot = Capture(main, "t2-10-sd-files");
        if (logs.SdCardState == SdCardState.NotPresent)
        {
            Emit(2, "SD-LIST", "works", "not-run",
                 $"device reports no SD card installed; status line '{logs.SdCardStatusLine}'", sdShot);
        }
        else
        {
            Step(2, "SD-LIST", "works",
                 logs.SdCardState == SdCardState.Ok && logs.DeviceFiles.Count == device.SdCardFiles.Count,
                 $"listed {logs.DeviceFiles.Count} file(s) in {sw.Elapsed.TotalSeconds:F1} s against the " +
                 $"{device.SdCardFiles.Count} the device layer holds; SdCardState={logs.SdCardState}; " +
                 $"HasFiles={logs.HasFiles} HasNoFiles={logs.HasNoFiles}; status line '{logs.SdCardStatusLine}'" +
                 (logs.SdCardState == SdCardState.Ok ? "" : $"; error='{logs.SdCardErrorMessage}'"),
                 sdShot, sw.Elapsed.TotalSeconds);
        }

        // CONN-DISC — through DaqifiViewModel.DisconnectDeviceCommand, the command the Devices pane
        // binds (DevicesPanePrototype.axaml and DevicesPaneViewModel.DisconnectSelected). ConnectionManager.Instance.Disconnect is only ONE of the four things
        // that command does — it also unsubscribes every active channel from LoggingManager, removes
        // the firmware notification and clears SelectedDevice — and this rig used to call the
        // manager directly, so those three went untested. Note which assertion below actually
        // discriminates: SelectedDevice. The unsubscribe reads clean either way, because
        // DaqifiViewModel's ConnectedDevices handler sweeps orphaned subscriptions for the
        // auto-removal paths and catches this one in passing (measured on the bench, #260).
        // Calling device.Disconnect() is worse than either: it closes the port but leaves the
        // device registered in the UI, exactly the stale-"Connected" state this row exists to catch.
        sw.Restart();
        shell.DisconnectDeviceCommand.Execute(device);
        PumpUntil(() => shell.ConnectedDevices.Count == 0 && ConnectionManager.Instance.ConnectedDevices.Count == 0, TimeSpan.FromSeconds(10));
        Pump();
        var threadsAfter = Process.GetCurrentProcess().Threads.Count;
        var leftSubscribed = LoggingManager.Instance.SubscribedChannels.Count;
        var selectionCleared = shell.SelectedDevice is null;
        Step(2, "CONN-DISC", "works",
             shell.ConnectedDevices.Count == 0 && ConnectionManager.Instance.ConnectedDevices.Count == 0
                 && leftSubscribed == 0 && selectionCleared,
             $"shell.ConnectedDevices={shell.ConnectedDevices.Count}; manager.ConnectedDevices={ConnectionManager.Instance.ConnectedDevices.Count}; " +
             $"SubscribedChannels left={leftSubscribed}; SelectedDevice cleared={selectionCleared}; " +
             $"status='{ConnectionManager.Instance.ConnectionStatusString}' (a per-connect status, not per-device — see #212)",
             Capture(main, "t2-11-disconnected"), sw.Elapsed.TotalSeconds);
        Emit(2, "CONN-DISC", "unexpected", threadsAfter > threadsBefore + 2 ? "finding" : "pass",
             $"threads before connect={threadsBefore}, after disconnect={threadsAfter}");
        Emit(2, "CONN-DISC", "unexpected", "not-run",
             "port-free check runs outside the process: `lsof /dev/cu.usbmodem*` after exit");

        // DEV-NAME — the Devices drawer's NAME box and its SAVE NAME button (DevicesPanePrototype
        // .axaml binds Shell.PendingFriendlyName and Shell.SetFriendlyNameCommand). It runs LAST
        // and takes its own connections, for one reason: SetFriendlyName updates the device
        // object's FriendlyName optimistically the moment it has written SYSTem:DEVice:NAME — the
        // board never echoes the name back — so reading that property proves only that the rig
        // assigned it. The board reports its name exactly once per connection, in the
        // SYSTem:SYSInfoPB? response Core asks for during connect (OnStatusMessageReceived), so
        // the only check that can tell a landed NVM write from a swallowed one lives on the far
        // side of a reconnect. Running after CONN-DISC also leaves every row above measuring
        // exactly what it measured before — including CONN-DISC's thread probe, which is still
        // spanning one connect/disconnect cycle rather than four.
        RunFriendlyNameRow(main, shell, devicesPane);
        EmitSetupReconnectSummary();
    }

    /// <summary>One <c>DEV-NAME</c>/<c>unexpected</c> line saying whether any setup reconnect in
    /// this run needed its retry.</summary>
    /// <remarks>
    /// A retry that worked leaves no trace otherwise, and a rig that quietly needed two goes at the
    /// port is one whose next red is harder to read. Not a failure — the mechanism doing its job is
    /// exactly what this records (#287). Called by BOTH modes that can retry: the hardware sequence
    /// and <see cref="RunRestoreName"/>, which reaches <see cref="ReconnectForSetup"/> through its
    /// own connect and through <see cref="Bounce"/>. A repair run is the one an agent is least able
    /// to re-run — the board is already misnamed — so its retries are the last ones that should go
    /// unrecorded.
    /// </remarks>
    private static void EmitSetupReconnectSummary()
    {
        Emit(2, "DEV-NAME", "unexpected", SetupReconnectRetries.Count > 0 ? "finding" : "pass",
             SetupReconnectRetries.Count == 0
                 ? "every setup reconnect in this run connected on the first attempt"
                 : $"{SetupReconnectRetries.Count} setup reconnect(s) needed a retry — " +
                   string.Join("; ", SetupReconnectRetries));
    }

    /// <summary>DEV-NAME. Called last from <see cref="RunHardwareSteps"/>, with nothing connected.
    /// </summary>
    /// <remarks>
    /// <c>SYSTem:DEVice:NAME:SAVE</c> writes the board's NVM, so the friendly name is
    /// board-persistent state and gets the discipline CH-DIO's four properties get: snapshot,
    /// restore from a <c>finally</c>, and a cleanup <c>Step</c> that reddens the run when the board
    /// was not left as found. This one can do what CH-DIO could not — read the restore back from
    /// the <em>board</em> instead of from Core's mirror of what it last commanded — because a
    /// reconnect makes the device re-report the name. When even that fails, the evidence line says
    /// how to repair it out of band (<c>DAQIFI_RESTORE_NAME</c>), which is the only way back once
    /// this process is gone.
    /// </remarks>
    private static void RunFriendlyNameRow(Window main, DaqifiViewModel shell, DevicesPaneViewModel devicesPane)
    {
        // Keep pumping while the OS lets go of the port CONN-DISC has just closed, so this connect
        // is not racing that close. Same reason as Bounce below, which is where the rest of the
        // row's reconnects go.
        PumpFor(TimeSpan.FromSeconds(1));
        var device = ReconnectForSetup(shell, "DEV-NAME setup", out var reconnectSeconds);
        if (device is null)
        {
            // A failing Step, not a not-run: the port was connectable a moment ago, so failing to
            // get it back is the rig's own precondition breaking, and Emit does not touch _failed —
            // a run that never checked the rename would otherwise exit 0. The nameless-board case
            // below IS a not-run, because that is a board this row deliberately declines to touch.
            Step(2, "DEV-NAME", "works", false,
                 $"could not reconnect {_port} in two attempts totalling {reconnectSeconds:F1} s, so none of the " +
                 "friendly-name checks ran; ConnectedDevices=" + shell.ConnectedDevices.Count, null, reconnectSeconds);
            return;
        }

        // Take the name from THIS connection: it has just been re-read from the board's NVM, so it
        // is the value that has to be there when the run ends.
        var originalName = device.FriendlyName;
        if (string.IsNullOrWhiteSpace(originalName))
        {
            // Refusing rather than renaming: the app can set a name but cannot clear one —
            // ScpiMessageProducer.IsFriendlyNameValid rejects the empty string, so
            // SetFriendlyNameCommand has no way to put a nameless board back to nameless, and this
            // row would strand a shared bench board named after the rig with no undo. Reachable in
            // practice: a factory-fresh board.
            Emit(2, "DEV-NAME", "works", "not-run",
                 $"board '{device.DeviceSerialNo}' reports no friendly name, and the app cannot clear one " +
                 "(ScpiMessageProducer.IsFriendlyNameValid rejects the empty string), so this row has no " +
                 "way to undo itself");
            DisconnectQuiet(shell, device);
            return;
        }

        var testName = "HeadlessBench-" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
        var wroteNvm = false;
        try
        {
            OpenDeviceDrawer(devicesPane, device);
            // Opening the drawer seeds the NAME box from the device (DevicesPaneViewModel
            // .OpenSettings -> SeedPendingFriendlyName). A box that does not agree with the device
            // is a field the user edits blind, so it is asserted rather than assumed.
            var seeded = shell.PendingFriendlyName;

            // No Devices tile shows the friendly name (#448 removed the tile's unread FriendlyName
            // relay), so the device, its display name and the drawer's NAME box are what to check.
            wroteNvm = true;
            var saveError = ApplyFriendlyName(shell, testName);

            Step(2, "DEV-NAME", "works",
                 saveError is null && seeded == originalName && device.FriendlyName == testName
                     && device.DeviceDisplayName == testName && shell.PendingFriendlyName == testName
                     && shell.FriendlyNameApplied,
                 $"drawer opened seeded with NAME='{seeded}' (device said '{originalName}'); saved '{testName}' -> " +
                 $"FriendlyName='{device.FriendlyName}' DeviceDisplayName='{device.DeviceDisplayName}'; " +
                 $"box re-seeded to '{shell.PendingFriendlyName}' with the 'Name saved' tick showing={shell.FriendlyNameApplied}" +
                 (saveError is null ? "" : $"; the drawer reported '{saveError}'"),
                 Capture(main, "t2-12-device-named"));

            // The row's one real question: did that reach the board? Bounce the connection and read
            // what the board itself says. This runs BEFORE the limits check below on purpose — a
            // validator that leaks writes a bad name to the device, and a cascade into this check
            // would report the leak twice while looking like two independent failures.
            device = Bounce(shell, device, out var bounceSeconds);
            Step(2, "DEV-NAME", "persists", device?.FriendlyName == testName,
                 device is null
                     ? $"could not reconnect {_port} after the rename, so the board's own name could not be read back"
                     : $"reconnected in {bounceSeconds:F1} s and the board reported name='{device.FriendlyName}' " +
                       $"(wrote '{testName}') in its SYSTem:SYSInfoPB? response — a device read-back, " +
                       $"not the optimistic local update SetFriendlyName also does; DeviceDisplayName='{device.DeviceDisplayName}'",
                 Capture(main, "t2-13-name-persisted"), bounceSeconds);

            // DEV-NAME/limits — firmware takes 1-31 printable ASCII with no '"' or '\', and
            // ScpiMessageProducer.IsFriendlyNameValid mirrors daqifi_settings_FriendlyNameIsValid
            // exactly so that a name the app accepts is one the board will. The TextBox caps length
            // at 31, but the property is what a binding writes, and an empty box and an embedded
            // quote are both reachable by typing. Each has to surface in the drawer's inline error
            // AND leave the device's name alone: a validator that let one through would write it to
            // the board's NVM, and the quote would break the SCPI string literal it is spliced into.
            if (device is not null)
            {
                OpenDeviceDrawer(devicesPane, device);
                // Measured against whatever the device is called on the way IN, not against the
                // name the rename asked for: this check is "a rejected name does not move the
                // device's name", and pinning it to testName would make it fail a second time for
                // whatever already made DEV-NAME/persists fail.
                var before = device.FriendlyName;
                var outcomes = new List<string>();
                var leaked = 0;
                foreach (var (label, bad) in new[]
                         {
                             ("empty", ""),
                             ("32 chars", new string('x', 32)),
                             ("embedded quote", "bad\"name"),
                         })
                {
                    var error = ApplyFriendlyName(shell, bad);
                    var held = device.FriendlyName == before;
                    if (error is null || !held) { leaked++; }
                    outcomes.Add($"{label} -> {(error is null ? "ACCEPTED" : "rejected")}" +
                                 (held ? "" : $", and the device name moved to '{device.FriendlyName}'"));
                }
                Step(2, "DEV-NAME", "limits", leaked == 0,
                     $"{string.Join("; ", outcomes)}; device still named '{device.FriendlyName}' (was '{before}')", null);
            }
        }
        finally
        {
            if (!wroteNvm)
            {
                if (device is not null) { DisconnectQuiet(shell, device); }
            }
            else
            {
                // The restore lives ONLY here, so the aborted path and the normal path run the same
                // code — the normal path simply arrives with the board already renamed too.
                var problems = new List<string>();
                string? left = null;
                double? seconds = null;
                try
                {
                    // Whatever is connected now, or a fresh connection when the run left none —
                    // ConnectSerial refuses to answer while anything is still connected, so the
                    // two cases cannot be confused.
                    var current = shell.ConnectedDevices.FirstOrDefault()
                                  ?? ReconnectForSetup(shell, "DEV-NAME restore", out _);
                    if (current is null)
                    {
                        problems.Add($"could not connect {_port} to put the name back");
                    }
                    else
                    {
                        if (current.FriendlyName != originalName)
                        {
                            OpenDeviceDrawer(devicesPane, current);
                            var error = ApplyFriendlyName(shell, originalName);
                            if (error is not null) { problems.Add($"the drawer rejected the restore: {error}"); }
                        }
                        // Read it back from the BOARD. Core's FriendlyName is whatever
                        // SetFriendlyName last assigned, so checking it here would only confirm the
                        // rig's own arithmetic; a reconnect is what makes the device answer.
                        current = Bounce(shell, current, out var s);
                        seconds = s;
                        left = current?.FriendlyName;
                        if (current is null) { problems.Add("could not bounce the connection to read the restored name back"); }
                        else { DisconnectQuiet(shell, current); }
                    }
                }
                catch (Exception ex) { problems.Add(ex.Message); }

                var restored = left == originalName && problems.Count == 0;
                Step(2, "DEV-NAME", "cleanup", restored,
                     restored
                         ? $"board left named '{left}', read back from its own SYSTem:SYSInfoPB? response after a " +
                           "reconnect rather than from Core's optimistic copy"
                         : $"BOARD LEFT NAMED '{left ?? "unknown"}', not '{originalName}'" +
                           (problems.Count == 0 ? "" : $" ({string.Join("; ", problems)})") +
                           $" — put it back with: DAQIFI_RESTORE_NAME={ShellQuote(originalName)} dotnet run --project " +
                           $"tools/system-test/HeadlessBench/HeadlessBench.csproj --no-restore -- --port {ShellQuote(_port)} --out <dir>",
                     null, seconds);
            }
        }
    }

    /// <summary>
    /// <c>DAQIFI_RESTORE_NAME=&lt;name&gt;</c> — put a bench board's friendly name back after a run
    /// that died before its <c>finally</c> could. DEV-NAME writes the board's NVM, and a SIGKILL, a
    /// closed lid or a port that went away between the rename and the restore leaves a board that
    /// several agents share named <c>HeadlessBench-nnnnnn</c>, with nothing anywhere recording what
    /// it used to be called. This is the way back, and it is DEV-NAME's own restore path and
    /// nothing more: connect, type the name into the drawer, save, bounce the connection, and read
    /// the name back off the board.
    /// </summary>
    private static void RunRestoreName(DaqifiViewModel shell)
    {
        using var devicesPane = new DevicesPaneViewModel(shell);
        Pump();
        try
        {
            var wanted = _restoreName!;
            // Setup, not the check — and the connect this whole repair mode depends on: a board
            // whose name could not be put back is the state this tool exists to leave behind.
            var device = ReconnectForSetup(shell, "DEV-NAME repair", out var seconds);
            if (device is null)
            {
                Step(2, "DEV-NAME", "repair", false,
                     $"could not connect {_port} in two attempts totalling {seconds:F1} s; the board's name is unchanged", null);
                return;
            }

            var was = device.FriendlyName;
            OpenDeviceDrawer(devicesPane, device);
            var error = ApplyFriendlyName(shell, wanted);
            device = Bounce(shell, device, out _);
            Step(2, "DEV-NAME", "repair", error is null && device?.FriendlyName == wanted,
                 $"board was reporting '{was}'; asked it for '{wanted}' through the drawer, and after a " +
                 $"reconnect it reports '{device?.FriendlyName ?? "nothing — the connection could not be bounced"}'" +
                 (error is null ? "" : $"; the drawer rejected the name: {error}"),
                 null);
            if (device is not null) { DisconnectQuiet(shell, device); }
        }
        finally
        {
            // Same net the hardware sequence uses, and idempotent for the same reason: on the
            // normal path the disconnect above has already happened and this does nothing.
            StopAndDisconnect(shell);
            // In the finally, not after the try: the early return above — the repair connect that
            // never came back — is exactly the run whose retries are worth recording.
            EmitSetupReconnectSummary();
        }
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>Connect the bench port the way a user does — the connection dialog's manual-serial
    /// command — and return the device the shell registered, or null if none arrived in 20 s.
    /// Two callers: CONN-USB, and DEV-NAME, which bounces the connection to make the board
    /// re-report a name it never echoes.</summary>
    private static IStreamingDevice? ConnectSerial(DaqifiViewModel shell, out double seconds)
    {
        seconds = 0;
        // Every caller means "connect afresh", and the only thing this returns is
        // ConnectedDevices' first entry — so a device that was ALREADY connected would be handed
        // back as if it were this connection's. That is not hypothetical: ConnectionManager
        // .Disconnect catches a teardown exception before it reaches ConnectedDevices.Remove, so a
        // disconnect can fail silently, and the object left behind is the one whose FriendlyName
        // SetFriendlyName has already optimistically updated. DEV-NAME/persists would then read
        // that copy and report it as a board read-back — precisely the lie the row exists to
        // prevent. Refuse instead.
        if (shell.ConnectedDevices.Count > 0)
        {
            Console.WriteLine($"[WARN] connect: {shell.ConnectedDevices.Count} device(s) still connected; refusing to " +
                              "report a stale device as a fresh connection");
            return null;
        }

        var sw = Stopwatch.StartNew();
        var dialog = new ConnectionDialogViewModel { ManualPortName = _port };
        var connectTask = dialog.ConnectManualSerialCommand.ExecuteAsync(null);
        PumpUntil(() => connectTask.IsCompleted && shell.ConnectedDevices.Count > 0, TimeSpan.FromSeconds(20));
        seconds = sw.Elapsed.TotalSeconds;
        return shell.ConnectedDevices.FirstOrDefault();
    }

    /// <summary>Connect the bench port for a step's SETUP, retrying once when the port does not
    /// come back. Never for the connect a row is itself checking: CONN-USB calls
    /// <see cref="ConnectSerial"/> directly, because retrying the thing under test is how a rig
    /// comes to report a broken connect as a working one.</summary>
    /// <remarks>
    /// One retry, deliberately, rather than a longer deadline. Every reconnect here follows a port
    /// this same process has just closed, and one run in five failed to get the board back inside
    /// the 20 s deadline while the other four took 5.3-5.6 s (#287). At ~4x the typical connect the
    /// deadline was not what failed — the port did not come back at all — so widening it would buy
    /// nothing and would slow every genuine failure. A retry tells a transient port-release race
    /// apart from a port that is really gone, and the run says which.
    /// <para>
    /// The cleanup between attempts is load-bearing. The first attempt's connect can land AFTER its
    /// deadline, and <see cref="ConnectSerial"/> deliberately refuses to hand back a device it did
    /// not just connect — it cannot tell that device from one a silently-failed disconnect
    /// stranded. Without the disconnect below, the retry would meet that refusal and fail a run
    /// that had a perfectly good device in hand.
    /// </para>
    /// </remarks>
    private static IStreamingDevice? ReconnectForSetup(DaqifiViewModel shell, string purpose, out double seconds)
    {
        var device = ConnectSerial(shell, out seconds);
        if (device is not null) { return device; }

        Console.WriteLine($"[WARN] {purpose}: {_port} did not come back after {seconds:F1} s; retrying the connect once (#287)");
        // Let the abandoned attempt finish arriving BEFORE clearing up after it, and look twice.
        // A connect that missed its deadline is not cancelled, and can still register a device
        // seconds later; disconnecting first and retrying straight away would leave a window for
        // that late device to land in between, and ConnectSerial — which cannot tell it from one a
        // silently-failed disconnect stranded — would then refuse the retry as stale. Pumping first
        // moves the window past the cleanup, and the second pass catches an arrival during the
        // first. It cannot be closed completely here: ConnectSerial does not hand back the task it
        // abandoned, so there is nothing at this layer to await. Also longer overall than the 1 s
        // the callers settle for before their first attempt, which is the state the flake was seen
        // in. StopAndDisconnect is idempotent and silent when there is nothing to clear.
        for (var settle = 0; settle < 2; settle++)
        {
            PumpFor(TimeSpan.FromSeconds(2));
            StopAndDisconnect(shell);
        }
        device = ConnectSerial(shell, out var retrySeconds);
        SetupReconnectRetries.Add(
            $"{purpose}: first attempt gave up after {seconds:F1} s, retry " +
            $"{(device is null ? "also failed after" : "connected in")} {retrySeconds:F1} s");
        seconds += retrySeconds;
        return device;
    }

    /// <summary>Disconnect through the Devices pane's own command, without asserting on it —
    /// CONN-DISC is the row that does that, and it drives the same command itself so this helper
    /// cannot stand in for it. Returns whether the device actually left the shell's list.</summary>
    private static bool DisconnectQuiet(DaqifiViewModel shell, IStreamingDevice device)
    {
        shell.DisconnectDeviceCommand.Execute(device);
        PumpUntil(() => !shell.ConnectedDevices.Contains(device), TimeSpan.FromSeconds(10));
        Pump();
        return !shell.ConnectedDevices.Contains(device);
    }

    /// <summary>Disconnect and reconnect the bench port. The only way to make the board re-report
    /// state it does not echo: the friendly name arrives in the SYSTem:SYSInfoPB? response Core
    /// requests during connect, and nowhere else. Null when either half did not happen, because a
    /// bounce that did not happen must never satisfy a check that claims to have read the board.
    /// </summary>
    private static IStreamingDevice? Bounce(DaqifiViewModel shell, IStreamingDevice device, out double seconds)
    {
        seconds = 0;
        if (!DisconnectQuiet(shell, device))
        {
            Console.WriteLine($"[WARN] bounce: '{device.DeviceSerialNo}' is still in ConnectedDevices 10 s after " +
                              "DisconnectDeviceCommand, so the connection was never bounced");
            return null;
        }
        // Keep pumping while the OS lets go of the CDC port, so the reconnect below is not racing
        // the close. Pumping rather than sleeping: the disconnect's own continuations land here.
        PumpFor(TimeSpan.FromSeconds(1));
        // Setup, not the check: every caller bounces in order to make the board re-report something,
        // and none of them is testing whether connecting works.
        return ReconnectForSetup(shell, "DEV-NAME bounce", out seconds);
    }

    /// <summary>POSIX single-quoting for a value going into a shell command the evidence line asks
    /// a human to paste. Friendly names may contain an apostrophe — the validator rejects only
    /// non-printable ASCII, <c>"</c> and <c>\</c> — and one of those inside naive single quotes
    /// produces a command that does not run.</summary>
    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    /// <summary>Open the Devices drawer on a device, as clicking its tile does. Also what seeds the
    /// drawer's NAME box and points SetFriendlyNameCommand at the device (it reads
    /// DaqifiViewModel.SelectedDevice, which OpenSettings sets).</summary>
    private static void OpenDeviceDrawer(DevicesPaneViewModel pane, IStreamingDevice device)
    {
        // The pane rebuilds its tiles from ConnectionManager on a posted notification, so a device
        // that has only just connected may not have one yet. Executing the command with a null tile
        // would close the drawer and leave the shell's SelectedDevice pointing at the previous one,
        // which is a confusing way to fail a rename.
        PumpUntil(() => pane.Devices.Any(t => ReferenceEquals(t.Device, device)), TimeSpan.FromSeconds(5));
        pane.OpenSettingsCommand.Execute(pane.Devices.FirstOrDefault(t => ReferenceEquals(t.Device, device)));
        Pump();
    }

    /// <summary>Type a name into the open drawer's NAME box and press SAVE NAME — the two things a
    /// user does. Returns the drawer's inline error text, or null when the command reported
    /// success. Never blocks on the command: headless, the UI thread is this thread.</summary>
    private static string? ApplyFriendlyName(DaqifiViewModel shell, string name)
    {
        shell.PendingFriendlyName = name;
        var save = shell.SetFriendlyNameCommand.ExecuteAsync(null);
        var completed = PumpUntil(() => save.IsCompleted, TimeSpan.FromSeconds(20));
        Pump();
        // A wait that ran out is an error, not a success. SetFriendlyName does the SCPI write on an
        // uncancellable Task.Run, so there is nothing to call off — but every caller bounces the
        // connection next, and returning null here would let the run disconnect underneath a write
        // that is still going and then report the read-back as if it had been ordered after it.
        if (!completed)
        {
            return $"SAVE NAME had not returned 20 s after it was pressed, and the device write it " +
                   "started cannot be cancelled — anything read back after this is racing it";
        }
        // The command itself only catches ArgumentException (the validator). Anything else — an
        // IOException out of the serial write, say — faults the task and would otherwise be
        // invisible here, since FriendlyNameError is only written on the validation path.
        if (save.IsFaulted)
        {
            return $"SAVE NAME threw: {save.Exception?.GetBaseException().Message}";
        }
        return shell.FriendlyNameError;
    }

    // ---------------------------------------------------------------- the T1 (--scripted) states

    // The states --scripted understands, in two kinds. The first three fabricate a DATABASE the
    // app finds at boot; the last five fabricate a DEVICE (ScriptedDevice) and put it in front of
    // the app through ConnectionManager.Connect. Neither kind opens a serial port, which is what
    // makes all eight runnable with no hardware — and therefore runnable in CI.
    private const string StateSessions500 = "sessions-500";
    private const string StateSession10H = "session-10h";
    private const string StateExportReadonly = "export-readonly";
    private const string StateSdEmpty = "sd-empty";
    private const string StateDropMidStream = "drop-mid-stream";
    private const string StateDisconnectMidStream = "disconnect-mid-stream";
    private const string StateModeChangeMidSession = "mode-change-mid-session";
    private const string StateNameRefused = "name-refused";
    private static readonly string[] ScriptedStates =
        [StateSessions500, StateSession10H, StateExportReadonly, StateSdEmpty, StateDropMidStream,
         StateDisconnectMidStream, StateModeChangeMidSession, StateNameRefused, StatePlotIngest,
         StateSessionNameBox, StateSessionIdReuse, StateSessionListKeys, StateLegendChipTrim,
         StateFirstLiveTrace, StateProfileNames, StateQuitDuringRecording];

    /// <summary>Serial number the two device states give their <see cref="ScriptedDevice"/>. It
    /// reaches the UI — the drop notification names the device by it — so the rows assert against
    /// this constant rather than against whatever string happened to be passed.</summary>
    private const string ScriptedSerial = "SCRIPTED-DEV-1";

    /// <summary>Sessions <see cref="StateSessions500"/> writes — the matrix's stated limit for
    /// LOGGED-LIST.</summary>
    private const int SeededSessionCount = 500;

    /// <summary>Sample rate and span of the <see cref="StateSession10H"/> session. 3 Hz over ten
    /// hours is 108 000 rows, deliberately past SessionDataRepository.INITIAL_LOAD_POINTS
    /// (100 000), so the load runs its Phase 2 full-range pass instead of stopping at the fast
    /// first batch. A denser rate would only make the seed slower without reaching new code.
    /// </summary>
    private const int TenHourRateHz = 3;
    private const int TenHourSeconds = 10 * 60 * 60;
    private const int TenHourSampleCount = TenHourRateHz * TenHourSeconds;

    /// <summary>Samples in the small session <see cref="StateExportReadonly"/> exports — enough
    /// that the control export writes a file with real rows in it, few enough to seed instantly.
    /// </summary>
    private const int ExportSampleCount = 600;

    /// <summary>Positions in MainWindow's nav TabControl, whose SelectedIndex binds
    /// <c>DaqifiViewModel.SelectedIndex</c>: 0 Live Graph, 1 Logged Data, 2 Channels.</summary>
    private const int LiveGraphTabIndex = 0;
    private const int LoggedDataTabIndex = 1;
    private const int DevicesTabIndex = 3;

    private const string SeedSerial = "SCRIPTED-0001";
    private const string SeedDeviceName = "Scripted Nyquist";
    private const string SeedChannelName = "AI0";

    /// <summary>
    /// Writes <c>&lt;out&gt;/appdata/DAQiFiDatabase.db</c> for the requested <c>--scripted</c>
    /// state, before the app boots.
    /// </summary>
    /// <remarks>
    /// <para>Schema comes from the app's own migrator, and the samples go in through
    /// <see cref="SeedSamples"/>, so the rows the app reads back are shaped by the app's own write
    /// path rather than by this rig's idea of the schema.</para>
    /// <para>Every seeded session gets at least one sample on purpose:
    /// <c>LoggingManager.LoadPersistedLoggingSessions</c> DELETES sample-less sessions at startup
    /// as litter from an abandoned run, so a 500-session seed with no samples would arrive as a
    /// zero-session app and the row would be measuring the purge.</para>
    /// <para><see cref="LoggingSession.SampleCount"/> is left NULL for the 500, which is what a
    /// database written before that column existed looks like. That makes the backfill
    /// (<c>BackfillMissingSampleCounts</c>) part of what LOGGED-LIST checks rather than an
    /// untested step on the way.</para>
    /// </remarks>
    private static void SeedScriptedDatabase()
    {
        // The two device states have nothing to seed: their double is a ScriptedDevice, and the
        // database they do touch (drop-mid-stream opens a real logging session) is the one the app
        // creates and migrates for itself at boot, under <out>/appdata.
        if (_scripted is StateNameRefused or StateProfileNames) { return; }
        if (_scripted is StateSdEmpty or StateDropMidStream or StateDisconnectMidStream
            or StateModeChangeMidSession or StatePlotIngest or StateFirstLiveTrace
            or StateQuitDuringRecording) { return; }

        var sw = Stopwatch.StartNew();
        var factory = new SeedContextFactory(DesktopApp.DatabasePath);
        Directory.CreateDirectory(Daqifi.Desktop.Common.AppDataPaths.DataDirectory);
        if (DatabaseMigrator.PrepareMigration(factory, DesktopApp.DatabasePath))
        {
            DatabaseMigrator.ApplyMigrations(factory, DesktopApp.DatabasePath);
        }

        using var db = factory.CreateDbContext();
        db.ChangeTracker.AutoDetectChangesEnabled = false;

        var start = DateTime.Now.AddHours(-11);
        int sessions;
        long samples;
        switch (_scripted)
        {
            case StateSessions500:
                for (var i = 1; i <= SeededSessionCount; i++)
                {
                    db.Sessions.Add(NewSession(i, start.AddMinutes(i), $"Scripted session {i}", sampleCount: null));
                    db.SessionDeviceMetadata.Add(NewMetadata(i));
                }
                db.SaveChanges();
                SeedSamples(Enumerable.Range(1, SeededSessionCount)
                    .Select(i => NewSample(i, start.AddMinutes(i), i / 100.0)));
                sessions = SeededSessionCount;
                samples = SeededSessionCount;
                break;

            case StateSession10H:
                db.Sessions.Add(NewSession(1, start, "Ten-hour session", TenHourSampleCount));
                db.SessionDeviceMetadata.Add(NewMetadata(1, TenHourRateHz));
                db.SaveChanges();
                SeedSamples(Enumerable.Range(0, TenHourSampleCount)
                    .Select(i => NewSample(1, start.AddSeconds(i / (double)TenHourRateHz),
                                           Math.Sin(i / 500.0))));
                sessions = 1;
                samples = TenHourSampleCount;
                break;

            case StateExportReadonly:
                db.Sessions.Add(NewSession(1, start, "Export target", ExportSampleCount));
                db.SessionDeviceMetadata.Add(NewMetadata(1));
                db.SaveChanges();
                SeedSamples(Enumerable.Range(0, ExportSampleCount)
                    .Select(i => NewSample(1, start.AddSeconds(i), i * 0.001)));
                sessions = 1;
                samples = ExportSampleCount;
                break;

            case StateSessionNameBox:
                (sessions, samples) = SeedSessionNameBox(db, start);
                break;

            case StateSessionIdReuse:
                (sessions, samples) = SeedSessionIdReuse(db, start);
                break;

            case StateSessionListKeys:
                (sessions, samples) = SeedSessionListKeys(db);
                break;

            case StateLegendChipTrim:
                (sessions, samples) = SeedLegendChipTrim(db, start);
                break;

            default:
                throw new ArgumentException($"unknown --scripted state '{_scripted}'");
        }

        Console.WriteLine($"[OK]   seeded '{_scripted}': {sessions} session(s), {samples} sample(s) " +
                          $"in {sw.Elapsed.TotalSeconds:F1} s -> {DesktopApp.DatabasePath}");
    }

    /// <summary>Stores <paramref name="samples"/> through <see cref="SessionSampleWriter"/>, as a
    /// recording does. Their sessions must be saved first.</summary>
    private static void SeedSamples(IEnumerable<DataSample> samples)
    {
        using var writer = new SessionSampleWriter(new SeedContextFactory(DesktopApp.DatabasePath), AppLogger.Instance);
        foreach (var sample in samples) { writer.Add(sample); }
        if (!writer.WaitForIdle(TimeSpan.FromMinutes(1)))
        {
            throw new TimeoutException("the seeded samples were not in the database after 1 min; the app log says why");
        }
    }

    private static LoggingSession NewSession(int id, DateTime startedAt, string name, long? sampleCount) => new()
    {
        ID = id,
        Name = name,
        SessionStart = startedAt,
        SampleCount = sampleCount,
        Status = SessionStatus.Complete,
        // As the app gives a recording when it creates its row, and the migration gives every
        // older row (#693 review).
        RecordingId = Guid.NewGuid(),
    };

    private static SessionDeviceMetadata NewMetadata(int sessionId, int frequencyHz = 1) => new()
    {
        LoggingSessionID = sessionId,
        DeviceSerialNo = SeedSerial,
        DeviceName = SeedDeviceName,
        SamplingFrequencyHz = frequencyHz,
    };

    private static DataSample NewSample(int sessionId, DateTime at, double value) => new()
    {
        LoggingSessionID = sessionId,
        DeviceName = SeedDeviceName,
        DeviceSerialNo = SeedSerial,
        ChannelName = SeedChannelName,
        Type = ChannelType.Analog,
        Color = "#FF1E88E5",
        Value = value,
        TimestampTicks = at.Ticks,
    };

    /// <summary>The factory the seed writes through. The app's own is inside its DI container,
    /// which does not exist until <c>AppBuilder.Configure</c> — and the seed has to be on disk
    /// before that — so these two lines mirror the registration in <c>Daqifi.Desktop.App</c>.
    /// Keep them the same.</summary>
    private sealed class SeedContextFactory(string databasePath) : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() => new(
            new DbContextOptionsBuilder<LoggingContext>()
                .UseSqlite($"Data source={databasePath}")
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options);
    }

    private static void RunScripted(Window main, DaqifiViewModel shell, TimeSpan boot)
    {
        switch (_scripted)
        {
            case StateNameRefused: UiProbe = (1, "DEV-NAME"); RunNameRefusedRow(main, shell); break;
            case StateSessions500: UiProbe = (1, "LOGGED-LIST"); RunSessionListRow(main, shell, boot); break;
            case StateSession10H: UiProbe = (1, "LOGGED-PLOT"); RunSessionPlotRow(main, shell); break;
            case StateExportReadonly: UiProbe = (1, "EXPORT-FAIL"); RunExportFailureRow(main, shell); break;
            case StateSdEmpty: UiProbe = (1, "SD-LIST"); RunSdEmptyRow(main, shell); break;
            case StateDropMidStream: UiProbe = (1, "CONN-LOST"); RunDropMidStreamRow(main, shell); break;
            case StateDisconnectMidStream: UiProbe = (1, "CONN-DISC"); RunDisconnectMidStreamRow(main, shell); break;
            case StateModeChangeMidSession: UiProbe = (1, "LOG-MODE"); RunModeChangeMidSessionRow(main, shell); break;
            case StateProfileNames: UiProbe = (1, "PROFILE-NAMES"); RunProfileNames(main, shell); break;
            case StatePlotIngest: UiProbe = (1, "GRAPH-INGEST"); RunPlotIngestRow(main, shell); break;
            case StateSessionNameBox: UiProbe = (1, "LOGGED-NAME"); RunSessionNameBoxRow(main, shell); break;
            case StateSessionIdReuse: UiProbe = (1, "LOGGED-DEL"); RunSessionIdReuseRow(main, shell); break;
            case StateSessionListKeys: UiProbe = (1, "LOGGED-KEYS"); RunSessionListKeysRow(main, shell); break;
            case StateLegendChipTrim: UiProbe = (1, "LOGGED-LEGEND"); RunLegendChipTrimRow(main, shell); break;
            case StateFirstLiveTrace: UiProbe = (1, "LIVE-FIRST"); RunFirstLiveTraceRow(main, shell); break;
            case StateQuitDuringRecording: UiProbe = (1, "APP-QUIT"); RunQuitDuringRecordingRow(main, shell); break;
            default: throw new ArgumentException($"unknown --scripted state '{_scripted}'");
        }
    }

    /// <summary>
    /// LOGGED-LIST at the matrix's stated limit: 500 persisted sessions. The load itself happens
    /// during boot — nothing the rig can click reloads the desktop list — so what this drives is
    /// the navigation that puts those sessions in front of a user, and what it asserts is the
    /// pane's own ListBox as well as the collection behind it.
    /// </summary>
    private static void RunSessionListRow(Window main, DaqifiViewModel shell, TimeSpan boot)
    {
        // Show the Logged Data pane. Without this the row would assert against the view model while
        // the window still shows the Live Graph tab, and the TabControl would never have built the
        // pane at all — so a broken ItemsSource binding or a row template that throws on 500 items
        // would leave every count correct and the check green. Same trap LOGGED-PLOT hits, and it
        // applies here for the same reason.
        shell.SelectedIndex = LoggedDataTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        var shot = Capture(main, "t1-loggedlist-500");
        PumpFor(TimeSpan.FromMilliseconds(500));

        // shell.LoggedData.LoggingSessions is LoggingManager's own list, not a copy of it.
        var listed = shell.LoggedData.LoggingSessions;
        var backfilled = listed.Count(s => s.SampleCount == 1);
        var withFrequency = listed.Count(s => s.HasFrequencyDisplay);
        // Exact names, not a prefix count: "Scripted session 7" repeated 500 times would satisfy a
        // prefix test, and a rename or a truncation past the prefix is exactly the kind of damage
        // this row exists to notice.
        var expectedNames = Enumerable.Range(1, SeededSessionCount).Select(i => $"Scripted session {i}");
        var namesIntact = listed.Select(s => s.Name).ToHashSet(StringComparer.Ordinal)
                                .SetEquals(expectedNames);

        // The pane's own list control (LoggedDataPanePrototype.axaml, x:Name="SessionList"), which
        // is where the binding either resolved or did not. ItemCount is what the ListBox took from
        // the binding; the realised container count is smaller because the list virtualises, so it
        // is asserted as "some rows were built", not as 500.
        var listBox = main.GetVisualDescendants().OfType<ListBox>()
            .FirstOrDefault(l => l.Name == "SessionList");
        var boundToPane = listBox?.ItemCount ?? -1;
        var realised = listBox?.ItemsPanelRoot?.Children.Count ?? -1;
        // Newest first (#1225): session N starts N minutes after the seed start, so the last one
        // seeded is the top row and the first one seeded the bottom row.
        var rows = listBox?.Items.OfType<LoggingSession>().ToList() ?? [];
        var newestFirst = rows.Count > 0 && rows[0].ID == SeededSessionCount && rows[^1].ID == 1;

        Step(1, "LOGGED-LIST", "limits",
             listed.Count == SeededSessionCount && shell.LoggedData.HasLoggingSessions
                 && backfilled == SeededSessionCount && namesIntact
                 && withFrequency == SeededSessionCount
                 && boundToPane == SeededSessionCount && realised > 0 && newestFirst,
             $"{listed.Count} of {SeededSessionCount} seeded sessions reached the bound list in " +
             $"{boot.TotalSeconds:F1} s of app boot; HasLoggingSessions={shell.LoggedData.HasLoggingSessions}; " +
             $"names intact={namesIntact}; {backfilled} had their NULL SampleCount backfilled to 1; " +
             $"{withFrequency} show a frequency from session metadata; the pane's SessionList holds " +
             $"{boundToPane} item(s) with {realised} row container(s) realised (it virtualises); " +
             $"top row '{rows.FirstOrDefault()?.Name}', bottom row '{rows.LastOrDefault()?.Name}' (newest first={newestFirst}); " +
             $"EXPORT ALL enabled={shell.LoggedData.ExportAllLoggingSessionCommand.CanExecute(null)}",
             shot, boot.TotalSeconds);
    }

    /// <summary>
    /// LOGGED-PLOT at the matrix's stated limit: a ten-hour session. Driven through
    /// <c>DisplayLoggingSessionCommand</c> — the command each session row's PLOT button binds —
    /// and asserted on the plot the pane actually shows.
    /// </summary>
    private static void RunSessionPlotRow(Window main, DaqifiViewModel shell)
    {
        var session = shell.LoggedData.LoggingSessions.FirstOrDefault();
        if (session is null)
        {
            Step(1, "LOGGED-PLOT", "limits", false, "the seeded session did not survive startup", null);
            return;
        }

        // Show the Logged Data pane first. MainWindow's nav TabControl binds SelectedIndex, and
        // Avalonia only realises the selected tab's content, so until this runs the pane's PlotView
        // does not exist — and an OxyPlot model with no view attached never gets an actual axis
        // range, which is what every viewport-driven redraw below is computed from.
        shell.SelectedIndex = LoggedDataTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        // Issue #616: with sessions in the list but none open, the plot view is hidden and the
        // empty state shows; it must come back once the session loads. Read both sides, because a
        // dead IsVisible binding leaves the view at its default, visible, and "shown after" alone
        // would pass on it.
        var plotShownBefore = PlotShown(main, shell.DbLogger.PlotModel);

        var sw = Stopwatch.StartNew();
        var plotting = shell.LoggedData.DisplayLoggingSessionCommand.ExecuteAsync(session);
        // Never block: headless, Dispatcher.UIThread is this thread, and the load marshals onto it.
        PumpUntil(() => plotting.IsCompleted, TimeSpan.FromMinutes(2));
        PumpUntil(() => !shell.DbLogger.IsRefiningData, TimeSpan.FromSeconds(30));
        sw.Stop();
        // The pane re-downsamples for the visible window on a 60 fps throttle and again 200 ms
        // after the last viewport change (DatabaseLogger's throttle and settle timers), both on
        // dispatcher timers. Pump past both, or this row reads the plot mid-redraw.
        PumpFor(TimeSpan.FromSeconds(2));

        var db = shell.DbLogger;
        // Read what the plot DRAWS, which is the series' ItemsSource, not Points: SetupUiCollections
        // hands each LineSeries a min/max-downsampled list rather than filling Points, so a check
        // on Points reads zero against a plot that is drawing perfectly well.
        var drawn = Drawn(db.PlotModel).ToList();
        var minimap = Drawn(db.MinimapPlotModel).Count();
        // X is milliseconds since the session's first sample (SessionDataRepository builds every
        // DataPoint as (ticks - firstTicks) / 10000.0), so the last point of a ten-hour session
        // sits at ~3.6e7. Asserting the SPAN rather than the point count is what makes this a
        // ten-hour check: a load that stopped at the fast first batch would draw plenty of points
        // and cover only the first minutes of the session.
        var spanHours = drawn.Select(p => p.X).DefaultIfEmpty(0).Max() / 3_600_000.0;
        var expectedHours = TenHourSeconds / 3600.0;
        // Issue #585: the labels the time axis draws. A ten-hour session read 0, 2e+06 ... 3.6e+07
        // under "Time (ms)"; any label with an exponent fails the row.
        var timeLabels = TimeLabels(db.PlotModel);
        var scientific = timeLabels.Any(l => l.Contains('e', StringComparison.OrdinalIgnoreCase));
        var plotShownAfter = PlotShown(main, db.PlotModel);

        Step(1, "LOGGED-PLOT", "limits",
             db.IsSessionOpen && db.HasSessionData && drawn.Count > 0
                 && Math.Abs(spanHours - expectedHours) < 0.1
                 && db.CurrentSessionSampleCount == TenHourSampleCount
                 && timeLabels.Count > 0 && !scientific
                 && plotShownBefore == false && plotShownAfter == true,
             $"{TenHourSampleCount} samples at {TenHourRateHz} Hz loaded in {sw.Elapsed.TotalSeconds:F1} s; " +
             $"IsSessionOpen={db.IsSessionOpen} HasSessionData={db.HasSessionData}; " +
             $"plot view shown before the load={Shown(plotShownBefore)}, after={Shown(plotShownAfter)}; " +
             $"{db.PlotModel.Series.Count} series drawing {drawn.Count} downsampled point(s) " +
             $"(minimap {minimap}) spanning {spanHours:F2} h of the seeded {expectedHours:F2} h; " +
             $"time axis {AxisRange(db.PlotModel)}; " +
             $"titled '{db.PlotModel.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom)?.ActualTitle}' " +
             $"with labels [{string.Join(", ", timeLabels)}]{(scientific ? " IN SCIENTIFIC NOTATION" : "")}; " +
             $"header reads '{db.CurrentSessionSampleCountDisplay}' ({db.CurrentSessionSampleCount}); " +
             $"{db.LegendItems.Count} legend item(s)",
             Capture(main, "t1-loggedplot-10h"), sw.Elapsed.TotalSeconds);
    }

    /// <summary>Every point a plot model is actually drawing. <c>LineSeries.ItemsSource</c> is where
    /// <c>DatabaseLogger.SetupUiCollections</c> puts the downsampled buckets; <c>Points</c> is the
    /// other way of filling a LineSeries and is left empty by this path, so read both.</summary>
    private static IEnumerable<DataPoint> Drawn(PlotModel model) =>
        model.Series.OfType<LineSeries>()
            .SelectMany(s => s.ItemsSource?.OfType<DataPoint>() ?? s.Points);

    /// <summary>Whether the plot view that draws <paramref name="model"/> is on screen (#616: a plot
    /// with nothing to draw is hidden, and the pane's empty state shows in its place). Null when no
    /// view in the window draws that model, so a "hidden" check cannot pass on a view that was
    /// never built.</summary>
    private static bool? PlotShown(Window main, PlotModel model) =>
        main.GetVisualDescendants().OfType<OxyPlot.Avalonia.PlotView>()
            .FirstOrDefault(v => ReferenceEquals(v.Model, model))?.IsEffectivelyVisible;

    private static bool? TextShown(Window main, string text) =>
        main.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Text == text)?.IsEffectivelyVisible;

    private static string Shown(bool? shown) => shown?.ToString() ?? "NO VIEW FOUND";

    /// <summary>The horizontal window the plot is showing, in hours. Reported alongside the point
    /// count because the two answer different questions: a plot can hold the whole session and be
    /// SHOWING a sliver of it, and only the axis says which.</summary>
    private static string AxisRange(PlotModel model)
    {
        var axis = model.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom);
        return axis is null
            ? "absent"
            : $"{axis.ActualMinimum / 3_600_000.0:F2}..{axis.ActualMaximum / 3_600_000.0:F2} h";
    }

    /// <summary>The tick labels the plot's time axis draws for its visible range, as the axis itself
    /// formats them — the text a user reads under the plot. Empty when the axis has not been laid out
    /// by a render yet (no tick step), which fails the row rather than throwing.</summary>
    private static List<string> TimeLabels(PlotModel model)
    {
        var axis = model.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom);
        if (axis is null || !(axis.ActualMajorStep > 0))
        {
            return [];
        }

        axis.GetTickValues(out var majorLabelValues, out _, out _);
        return majorLabelValues
            .Where(v => v >= axis.ActualMinimum && v <= axis.ActualMaximum)
            .Select(axis.FormatValue)
            .ToList();
    }

    /// <summary>
    /// EXPORT-FAIL: a destination the app cannot write. Runs the SAME export twice — once to a
    /// writable directory, then to a read-only one — because "no file appeared" is not evidence
    /// on its own. The control run is what makes the second one mean "the destination stopped it"
    /// rather than "nothing was ever going to be written".
    /// </summary>
    /// <remarks>
    /// The dialog's own view model is constructed the way <c>DaqifiViewModel.
    /// ShowExportDialogForSessionAsync</c> constructs it, and driven the way the dialog drives it:
    /// <c>ExportFilePath</c> is what the Browse picker assigns, and
    /// <c>ExportLoggingSessionsCommand</c> is the EXPORT button. Going through the shell's
    /// <c>ExportLoggingSessionCommand</c> instead would run the same code but drop the view model
    /// on the floor, and the failure message this row is about lives on it.
    /// </remarks>
    private static void RunExportFailureRow(Window main, DaqifiViewModel shell)
    {
        var session = shell.LoggedData.LoggingSessions.FirstOrDefault();
        if (session is null)
        {
            Step(1, "EXPORT-FAIL", "works", false, "the seeded session did not survive startup", null);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Emit(1, "EXPORT-FAIL", "works", "not-run",
                 "the read-only destination is made with a POSIX mode; on Windows the equivalent is an ACL " +
                 "denial this rig does not set up");
            return;
        }

        var writable = Path.Combine(_out, "export-ok");
        var readOnly = Path.Combine(_out, "export-readonly");
        Directory.CreateDirectory(writable);
        Directory.CreateDirectory(readOnly);

        // Control: the same session, the same command, a destination that works.
        var okPath = Path.Combine(writable, "session.csv");
        var control = RunExport(session.ID, okPath);
        var okBytes = File.Exists(okPath) ? new FileInfo(okPath).Length : 0;

        RunExportKeysCheck(main, session.ID, writable);
        RunDialogKeysCheck(main);

        try
        {
            File.SetUnixFileMode(readOnly,
                UnixFileMode.UserRead | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            // Root ignores the mode bits, and so would a filesystem that does not honour them.
            // Say the check could not run rather than reporting a pass it did not earn.
            if (CanStillWriteTo(readOnly))
            {
                Emit(1, "EXPORT-FAIL", "works", "not-run",
                     $"'{readOnly}' is still writable after chmod 555 — running as root, or a filesystem " +
                     "that ignores POSIX modes; there is no unwritable destination to test against");
                return;
            }

            var blockedPath = Path.Combine(readOnly, "session.csv");
            var blocked = RunExport(session.ID, blockedPath);
            var shot = Capture(main, "t1-exportfail-readonly");
            var leftBehind = Directory.EnumerateFileSystemEntries(readOnly).ToList();

            // "Classified" is the point of the row: DestinationFailureClassifier turns the denial
            // into a sentence naming the file and saying what to do, and the alternative is the
            // dialog's generic "Export failed. Please try again." — which is what a regression
            // here looks like, not a crash.
            var classified = blocked.Message is not null
                             && blocked.Message.Contains("access was denied", StringComparison.Ordinal)
                             && blocked.Message.Contains("session.csv", StringComparison.Ordinal);

            Step(1, "EXPORT-FAIL", "works",
                 control is { Completed: true, Succeeded: true } && okBytes > 0
                     && blocked is { Completed: true, Succeeded: false } && classified,
                 $"control export to a writable folder: Succeeded={control.Succeeded}, " +
                 $"{okBytes} byte(s) written, message '{control.Message}'; the same export to a " +
                 $"chmod-555 folder: Succeeded={blocked.Succeeded}, IsExportComplete={blocked.Completed}, " +
                 $"message '{blocked.Message}'",
                 shot);

            // Atomicity, and exactly as much of it as this destination can show. The exporter
            // stages each CSV beside its destination and renames it into place, so the interesting
            // case is a staged file that failed at the rename — and a read-only DIRECTORY cannot
            // produce one, because the staging file is refused by the same permission that refuses
            // the destination. So this says "nothing was created", not "a staged file was cleaned
            // up". A probe rather than a Step for that reason: with this destination it has no way
            // to fail, and a check that cannot fail should not be able to redden a run.
            Emit(1, "EXPORT-FAIL", "unexpected", leftBehind.Count == 0 ? "pass" : "finding",
                 leftBehind.Count == 0
                     ? "the blocked destination was left empty — though a read-only directory also " +
                       "refuses the staging file, so this confirms nothing was written rather than " +
                       "that a partial write was rolled back"
                     : $"the blocked destination holds {leftBehind.Count} leftover entr(y/ies): " +
                       string.Join(", ", leftBehind.Select(Path.GetFileName)));
        }
        finally
        {
            // A directory the run cannot delete is the filesystem equivalent of leaving the bench
            // board driving a pin: everything downstream — the next run, the user's `rm -rf` of
            // --out — trips over it. Restore, then check the restore rather than assuming it.
            string? restoreError = null;
            try
            {
                File.SetUnixFileMode(readOnly,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch (Exception ex) { restoreError = ex.Message; }

            Step(1, "EXPORT-FAIL", "cleanup", restoreError is null && CanStillWriteTo(readOnly),
                 restoreError is null
                     ? $"'{readOnly}' is writable again, verified by writing to it"
                     : $"could not restore '{readOnly}' to writable ({restoreError}) — remove it with " +
                       $"chmod u+w before deleting {_out}",
                 null);
        }
    }

    /// <summary>
    /// EXPORT-FAIL <c>keys</c> (#1266): the real dialog, driven only by the keyboard. Return on the form
    /// exports, and Return or Escape on the result page closes the dialog.
    /// </summary>
    private static void RunExportKeysCheck(Window main, int sessionId, string folder)
    {
        var ok = true;
        var evidence = new List<string>();
        string? shot = null;
        foreach (var (key, physical) in new[] { (Key.Enter, PhysicalKey.Enter), (Key.Escape, PhysicalKey.Escape) })
        {
            var vm = new ExportDialogViewModel(sessionId) { ExportFilePath = Path.Combine(folder, $"keys-{key}.csv") };
            var dialog = new ExportDialog { DataContext = vm };
            var closed = false;
            dialog.Closed += (_, _) => closed = true;
            dialog.Show(main);
            Pump();

            PressKey(dialog, Key.Enter, PhysicalKey.Enter);
            var exported = PumpUntil(() => vm.IsExportComplete, TimeSpan.FromSeconds(30)) && vm.ExportSucceeded && !closed;
            Pump();
            shot ??= Capture(dialog, "t1-export-complete");
            // The press closes the window, so there is no window left to send a release to.
            dialog.KeyPress(key, RawInputModifiers.None, physical, null);
            Pump();
            ok &= exported && closed;
            evidence.Add($"Return on the form exported={exported}, {key} on the result page closed the dialog={closed}");
            if (!closed) { dialog.Close(); }
        }
        Step(1, "EXPORT-FAIL", "keys", ok, string.Join("; ", evidence), shot);
    }

    /// <summary>Drives one export to <paramref name="destination"/> through the export dialog's own
    /// view model and returns what the dialog would be showing when it finishes.</summary>
    /// <remarks>
    /// A wait that ran out is an error, not a result. Disposing the view model cancels the export's
    /// token, and the caller goes straight on to read the destination and put its permissions back —
    /// so returning here with the command still in flight would have the cleanup racing an export
    /// that is still writing. So on a timeout this waits for the task to actually finish before
    /// returning, and says in the message that the wait ran out; the row fails either way, but it
    /// fails describing what happened rather than reporting whatever the half-finished dialog held.
    /// </remarks>
    private static (bool Completed, bool Succeeded, string? Message) RunExport(int sessionId, string destination)
    {
        using var dialog = new ExportDialogViewModel(sessionId)
        {
            // What BrowseExportPathAsync assigns when the save picker returns a path.
            ExportFilePath = destination,
        };
        var export = dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);
        if (!PumpUntil(() => export.IsCompleted && dialog.IsExportComplete, TimeSpan.FromMinutes(2)))
        {
            var settled = PumpUntil(() => export.IsCompleted, TimeSpan.FromMinutes(1));
            return (false, false,
                    $"the export to '{destination}' had not reported a result 2 min after it was " +
                    $"started; the command task {(settled ? "has since finished" : "is STILL running, and " +
                    "anything read from the destination after this is racing it")}");
        }
        Pump();
        return (dialog.IsExportComplete, dialog.ExportSucceeded, dialog.ExportResultMessage);
    }

    // -------------------------------------------- the T1 states whose double is a DEVICE (#304)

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
    /// Puts <paramref name="device"/> in front of the app the way the desktop puts a real one
    /// there: <c>ConnectionManager.Connect</c>, which every desktop connect path ends in —
    /// <c>ConnectionDialogViewModel.ConnectManualSerialCommand</c> included. The only layer above
    /// it that these rows skip is the one that opens a serial port, and replacing that layer is
    /// what a device double is for.
    /// </summary>
    /// <remarks>
    /// <c>RegisterConnectedDevice</c> is the wrong door, and choosing it would quietly gut
    /// CONN-LOST rather than fail visibly: it is the MOBILE entry point and wires diagnostics only,
    /// deliberately leaving <c>IDevice.ConnectionLost</c> unsubscribed because the mobile shell
    /// owns its own drop teardown. A device registered that way can be dropped all day and
    /// <c>ConnectionManager.OnDeviceConnectionLost</c> never runs — the row would pass by
    /// exercising nothing.
    /// </remarks>
    private static void ConnectScripted(DaqifiViewModel shell, ScriptedDevice device)
    {
        // Never block on it: headless, Dispatcher.UIThread IS this thread, and Connect marshals
        // its continuation after the awaited device.Connect() back onto it.
        var connecting = ConnectionManager.Instance.Connect(device);
        if (!PumpUntil(() => connecting.IsCompleted, TimeSpan.FromSeconds(30)))
        {
            throw new InvalidOperationException(
                "ConnectionManager.Connect had not returned 30 s after the scripted device was offered");
        }

        var result = connecting.GetAwaiter().GetResult();
        if (!result.IsConnected)
        {
            throw new InvalidOperationException(
                $"the scripted device was not accepted by ConnectionManager: status={result.Status}");
        }

        // The shell's own list follows from ConnectionManager's "ConnectedDevices" notification, so
        // wait for the app to have caught up rather than assuming the manager and the shell agree.
        if (!PumpUntil(() => shell.ConnectedDevices.Contains(device), TimeSpan.FromSeconds(10)))
        {
            throw new InvalidOperationException(
                "the scripted device was accepted by ConnectionManager but never reached the shell's " +
                "ConnectedDevices");
        }
    }

    /// <summary>
    /// SD-LIST at the matrix's stated edge case: a card the device can read that has nothing on it.
    /// The three-way distinction is the whole row — an empty card is not "no SD card installed" and
    /// not "the listing failed", and all three land on the same corner of the same pane.
    /// </summary>
    /// <remarks>
    /// An empty listing is also what an unreachable device produces, so the row asserts that the
    /// app actually asked (<see cref="ScriptedDevice.SdListingRequests"/>) as well as what came
    /// back. Without that half, deleting the <c>RefreshSdCardFiles</c> call would leave it green.
    /// </remarks>
    private static void RunSdEmptyRow(Window main, DaqifiViewModel shell)
    {
        // SdCardListing is left empty: that IS the state.
        var device = new ScriptedDevice(ScriptedSerial);
        ConnectScripted(shell, device);

        // The Logged Data tab, then its DEVICE LOGS segment. Both are required and neither is
        // dressing: MainWindow's nav TabControl builds only the selected tab's content, and inside
        // the pane DeviceLogsView is gated on the DeviceLogsTab radio button
        // (LoggedDataPanePrototype.axaml), so without both the empty-state panel is either not
        // built or not effectively visible while every view-model flag still reads correctly. That
        // is the false green #305's first Qodo round found on LOGGED-LIST.
        shell.SelectedIndex = LoggedDataTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        // #1077: connecting and opening the local sessions must not touch the card.
        var logs = shell.DeviceLogsViewModel;
        var beforeVisit = device.SdListingRequests;
        var deviceLogsTab = ByAutomationId(main, "DeviceLogsTab") as RadioButton;
        if (deviceLogsTab is not null) { deviceLogsTab.IsChecked = true; }
        PumpUntil(() => device.SdListingRequests > 0 && !logs.IsBusy, TimeSpan.FromSeconds(15));
        var onVisit = device.SdListingRequests;

        // REFRESH, on the instance the pane binds.
        var sw = Stopwatch.StartNew();
        var listing = logs.RefreshFilesCommand.ExecuteAsync(null);
        PumpUntil(() => listing.IsCompleted, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        sw.Stop();
        var shot = Capture(main, "t1-sdlist-empty");

        // The pane, not only the view model: NO FILES is what a user sees for an empty card, and
        // the file grid is what must not be showing beside it.
        var statusText = ByAutomationId(main, "SdCardStatusText") as TextBlock;
        var emptyPanelShown = NoFilesPanelVisible(main);
        var gridShown = FileGridVisible(main);
        // Snapshotted, because the control refresh below overwrites every one of them.
        var emptyCount = logs.DeviceFiles.Count;
        var emptyState = logs.SdCardState;
        var emptyHasNoFiles = logs.HasNoFiles;
        var emptyHasFiles = logs.HasFiles;
        var emptyNotPresent = logs.HasSdCardNotPresent;
        var emptyError = logs.HasSdCardError;
        var emptyStatusLine = logs.SdCardStatusLine;
        var emptyStatusText = statusText?.Text;

        // Then the SAME pane with one file on the card, because "the NO FILES panel is showing" is
        // not on its own evidence that the binding works. A binding that cannot resolve — a typo'd
        // path, a renamed property — leaves IsVisible at its DEFAULT, which is true, so the panel
        // stays on screen for the wrong reason and an empty-card-only check reads green. Measured,
        // not assumed: typing HasNoFiles as HasNoFilez in DeviceLogsView.axaml left this row green
        // until this second phase existed. One file is also the other half of what the matrix asks
        // of SD-LIST — the row has to tell an empty card from a card with something on it, and that
        // needs both.
        device.SdCardListing = [new SdCardFile { FileName = "control.bin", CreatedDate = DateTime.Now }];
        PumpUntil(() => logs.RefreshFilesCommand.CanExecute(null), TimeSpan.FromSeconds(10));
        var second = logs.RefreshFilesCommand.ExecuteAsync(null);
        PumpUntil(() => second.IsCompleted, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        var controlShot = Capture(main, "t1-sdlist-one-file");
        var emptyPanelHidden = !NoFilesPanelVisible(main);
        var gridShownWithFile = FileGridVisible(main);

        Step(1, "SD-LIST", "limits",
             beforeVisit == 0 && onVisit == 1 && device.SdListingRequests == 3
                 && emptyCount == 0 && emptyState == SdCardState.Ok
                 && emptyHasNoFiles && !emptyHasFiles && !emptyNotPresent && !emptyError
                 && emptyStatusLine == " · SD card OK · 0 files"
                 && emptyPanelShown && !gridShown
                 && logs.DeviceFiles.Count == 1 && logs.SdCardState == SdCardState.Ok
                 && !logs.HasNoFiles && logs.HasFiles
                 && logs.SdCardStatusLine == " · SD card OK · 1 file"
                 && emptyPanelHidden && gridShownWithFile,
             $"listings before DEVICE LOGS={beforeVisit}, on opening={onVisit}, after two manual refreshes={device.SdListingRequests}; " +
             $"first manual refresh got {emptyCount} file(s) back in {sw.Elapsed.TotalSeconds:F1} s; " +
             $"SdCardState={emptyState} (an empty card has to read Ok — NotPresent and Error are the " +
             $"two other panels this one is told apart from); HasNoFiles={emptyHasNoFiles} " +
             $"HasFiles={emptyHasFiles} HasSdCardNotPresent={emptyNotPresent} " +
             $"HasSdCardError={emptyError}; status line '{emptyStatusLine}'; the DEVICE LOGS segment " +
             $"was {(deviceLogsTab is null ? "NOT FOUND in the pane" : "selected")} and the pane shows " +
             $"the NO FILES panel={emptyPanelShown} beside a hidden file grid={!gridShown}" +
             (emptyStatusText is null ? "; the status line control was not found" : $"; it reads '{emptyStatusText}'") +
             $". Control — one file on the same card ({controlShot ?? "no capture"}): " +
             $"{logs.DeviceFiles.Count} file(s), SdCardState={logs.SdCardState}, " +
             $"HasNoFiles={logs.HasNoFiles} HasFiles={logs.HasFiles}, status line " +
             $"'{logs.SdCardStatusLine}', NO FILES panel hidden={emptyPanelHidden}, " +
             $"file grid shown={gridShownWithFile}",
             shot, sw.Elapsed.TotalSeconds);
    }

    /// <summary>
    /// DEV-NAME at the edge case issue #596 measured on the bench board: a name the device refuses.
    /// The drawer used to wait for SAVE NAME, then show Core's exception text, which ends in
    /// "(Parameter 'name')". It must instead say, in the app's own words, what is wrong while the
    /// name is still in the box, keep SAVE NAME disabled, and send nothing to the device.
    /// </summary>
    /// <remarks>
    /// The drawer is opened on the window's OWN pane view model (the one
    /// <c>DevicesPanePrototype</c> builds for itself), not on a second instance, because the PNGs
    /// are the point: a drawer opened on another instance changes the shell's state and leaves the
    /// window showing no drawer. SAVE NAME is pressed through <see cref="ApplyFriendlyName"/>,
    /// which executes the command without asking <c>CanExecute</c> - what the button did before
    /// #596 - so the command's own guard is exercised too.
    /// </remarks>
    private static void RunNameRefusedRow(Window main, DaqifiViewModel shell)
    {
        const string deviceName = "Lab Nyquist";
        const string refused = "Lab \"A\"";
        var device = new ScriptedDevice(ScriptedSerial) { FriendlyName = deviceName };
        ConnectScripted(shell, device);

        shell.SelectedIndex = DevicesTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        var pane = main.GetVisualDescendants().OfType<Control>()
            .Select(c => c.DataContext).OfType<DevicesPaneViewModel>().FirstOrDefault();
        if (pane is null)
        {
            Step(1, "DEV-NAME", "limits", false,
                 "the Devices tab is showing but no control in the window has a DevicesPaneViewModel", null);
            return;
        }
        OpenDeviceDrawer(pane, device);
        PumpFor(TimeSpan.FromMilliseconds(800));
        var seeded = shell.PendingFriendlyName;
        var errorOnOpen = shell.FriendlyNameError;

        // Typing, as the NAME box's two-way binding does it.
        shell.PendingFriendlyName = refused;
        PumpFor(TimeSpan.FromMilliseconds(300));
        var typedShot = Capture(main, "t1-devname-typed");
        var errorWhileTyping = shell.FriendlyNameError;
        var saveButton = main.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Content as string == "SAVE NAME");
        var saveEnabled = saveButton?.IsEffectivelyEnabled;
        var errorShown = errorWhileTyping is not null
            && main.GetVisualDescendants().OfType<TextBlock>()
                   .Any(t => t.IsEffectivelyVisible && t.Text == errorWhileTyping);

        var errorAfterSave = ApplyFriendlyName(shell, refused);
        PumpFor(TimeSpan.FromMilliseconds(300));
        var savedShot = Capture(main, "t1-devname-refused");

        static bool ForPeople(string? text) =>
            !string.IsNullOrEmpty(text) && !text.Contains("Parameter", StringComparison.Ordinal)
            && !text.Contains("ASCII", StringComparison.Ordinal);

        Step(1, "DEV-NAME", "limits",
             seeded == deviceName && errorOnOpen is null
                 && ForPeople(errorWhileTyping) && errorShown && saveEnabled == false
                 && ForPeople(errorAfterSave)
                 && device.FriendlyNameWrites.Count == 0 && device.FriendlyName == deviceName,
             $"drawer opened on '{seeded}' with error={(errorOnOpen is null ? "none" : $"'{errorOnOpen}'")}; " +
             $"typing '{refused}' showed '{errorWhileTyping ?? "(nothing)"}' (rendered in the drawer={errorShown}) " +
             $"with SAVE NAME enabled={(saveEnabled is null ? "BUTTON NOT FOUND" : saveEnabled)} " +
             $"({typedShot ?? "no capture"}); pressing SAVE NAME anyway showed '{errorAfterSave ?? "(nothing)"}'; " +
             $"{device.FriendlyNameWrites.Count} name write(s) reached the device, which is still named " +
             $"'{device.FriendlyName}'",
             savedShot);
    }

    /// <summary>Whether the Logged Data pane is showing its "NO FILES" empty state.</summary>
    private static bool NoFilesPanelVisible(Window main) =>
        ByAutomationId(main, "DeviceLogsNoFilesTitle")?.IsEffectivelyVisible == true;

    /// <summary>Whether the Logged Data pane is showing the SD file grid. Found by name rather
    /// than by type so the rig does not have to name Avalonia's DataGrid.</summary>
    private static bool FileGridVisible(Window main) =>
        main.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => c.Name == "DeviceFilesList")?.IsEffectivelyVisible == true;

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

    /// <summary>
    /// A real left click at the centre of <paramref name="target"/>: <c>MouseDown</c> and
    /// <c>MouseUp</c> on the headless window, so the click is hit-tested and routed through the
    /// same pointer pipeline as a mouse click. Returns where the click landed, for the evidence.
    /// </summary>
    /// <remarks>The drawer scrolls, so the target is brought into view first; a click on a point
    /// outside the viewport would land on whatever is drawn there instead. A disabled control is
    /// not hit-testable, so a click on one reports the element under it.</remarks>
    private static string Click(Window main, Control target)
    {
        target.BringIntoView();
        PumpFor(TimeSpan.FromMilliseconds(200));
        var centre = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), main)
            ?? throw new InvalidOperationException(
                $"'{AutomationProperties.GetAutomationId(target)}' is not in the window, so it cannot be clicked");
        var hit = main.InputHitTest(centre) as Visual;
        var onTarget = hit is not null && (ReferenceEquals(hit, target) || target.IsVisualAncestorOf(hit));
        main.MouseDown(centre, MouseButton.Left);
        main.MouseUp(centre, MouseButton.Left);
        PumpFor(TimeSpan.FromMilliseconds(300));
        return $"at ({centre.X:0},{centre.Y:0}), landed on {(onTarget ? "the button" : hit?.GetType().Name ?? "nothing")}";
    }

    /// <summary>The control the app tagged with <paramref name="id"/>. Reading the same
    /// <c>AutomationProperties.AutomationId</c> a UI-automation script would means a row and a
    /// FlaUI selector cannot drift apart silently.</summary>
    private static Control? ByAutomationId(Window w, string id) =>
        w.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == id);

    private static bool CanStillWriteTo(string directory)
    {
        var probe = Path.Combine(directory, $".probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The pane's live tile for a channel, from whichever section it is shelved in. Always
    /// re-fetch after a change that can re-shelve it: the pane disposes and rebuilds every tile.</summary>
    private static ChannelTileViewModel? FindTile(ChannelsPaneViewModel pane, IChannel channel) =>
        pane.AnalogInputs.Concat(pane.DigitalInputs).Concat(pane.DigitalOutputs)
            .FirstOrDefault(t => ReferenceEquals(t.Channel, channel));

    private static void Step(int tier, string row, string check, bool pass, string evidence, string? artifact, double? seconds = null)
    {
        Emit(tier, row, check, pass ? "pass" : "fail", evidence, artifact, seconds);
        if (!pass) { _failed = true; }
        Console.WriteLine($"[{(pass ? "OK]  " : "FAIL]")} {row}/{check}: {evidence}");
    }

    private static void Emit(int tier, string row, string check, string status, string evidence, string? artifact = null, double? seconds = null)
    {
        var rec = new Dictionary<string, object?>
        {
            ["tier"] = tier, ["row"] = row, ["check"] = check, ["status"] = status, ["evidence"] = evidence,
        };
        if (artifact is not null) { rec["artifact"] = artifact; }
        if (seconds is not null) { rec["seconds"] = Math.Round(seconds.Value, 2); }
        File.AppendAllText(Path.Combine(_out, "results.jsonl"), JsonSerializer.Serialize(rec, Json) + "\n");
    }

    /// <summary>Drain the dispatcher and tick the headless render timer. Also the UI-stall probe:
    /// a single RunJobs that takes long is exactly what a user experiences as a freeze.</summary>
    private static void Pump()
    {
        for (var i = 0; i < 4; i++)
        {
            var sw = Stopwatch.StartNew();
            // Fire the DispatcherTimers that are due, as the app's real dispatcher loop does. RunJobs
            // only runs queued jobs, and a timer becomes a job only after some other job has run, so
            // on an idle UI the live plot's 16 ms render timer almost never ticked here: the plot did
            // not redraw during a stream, and since #595 it would not even take in its samples. One
            // empty job per pump lets the dispatcher promote whatever timers are due.
            Dispatcher.UIThread.Post(static () => { }, DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
            PumpLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            FrameLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
        }
    }

    private static void PumpFor(TimeSpan duration)
    {
        var deadline = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(10); }
    }

    private static bool PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            Pump();
            if (condition()) { return true; }
            Thread.Sleep(20);
        }
        return condition();
    }

    private static void ReportPumpLatency()
    {
        if (PumpLatenciesMs.Count == 0) { return; }
        var max = PumpLatenciesMs.Max();
        var over100 = PumpLatenciesMs.Count(l => l > 100);
        Emit(UiProbe.Tier, UiProbe.Row, "unexpected", max > 250 ? "finding" : "pass",
             $"UI pump max {max:F0} ms; {over100} of {PumpLatenciesMs.Count} pumps over 100 ms");
    }

    /// <summary>Render the window to an opaque PNG, as AvaloniaCapture.Encode does. Returns the
    /// run-relative path for results.jsonl, or null (and a [WARN]) if rendering failed — a missing
    /// screenshot is worth knowing about but is not itself the test.</summary>
    private static string? Capture(Window w, string name)
    {
        try
        {
            Pump();
            var size = new PixelSize((int)Math.Max(1, w.Bounds.Width), (int)Math.Max(1, w.Bounds.Height));
            using var rendered = new RenderTargetBitmap(size, Dpi);
            rendered.Render(w);
            using var opaque = new WriteableBitmap(size, Dpi, PixelFormat.Rgba8888, AlphaFormat.Opaque);
            using (var locked = opaque.Lock())
            {
                rendered.CopyPixels(new PixelRect(size), locked.Address, locked.RowBytes * locked.Size.Height, locked.RowBytes);
            }
            var rel = Path.Combine("shots", name + ".png");
            using var fs = File.Create(Path.Combine(_out, rel));
            opaque.Save(fs);
            return rel;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WARN] capture {name}: {ex.Message}");
            return null;
        }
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
        if (_scripted is null && string.IsNullOrEmpty(_port)) { Console.WriteLine("--port <serial port> or --scripted <state> is required"); return false; }
        // A typo'd state is a bad argument, and it has to be rejected HERE: past this point the
        // next thing that would notice is the seed, and by then the run directory has been written
        // and the exit code would be 1 (a failing check) rather than 2 (a misuse).
        if (_scripted is not null && !ScriptedStates.Contains(_scripted))
        {
            Console.WriteLine($"unknown --scripted state '{_scripted}'; known states: {string.Join(", ", ScriptedStates)}");
            return false;
        }
        if (_rate < 1 || _seconds < 1) { Console.WriteLine("--rate and --seconds must be >= 1"); return false; }
        return true;
    }
}
