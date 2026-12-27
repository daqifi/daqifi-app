using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;

// The run on a real board: each row that needs one, in the order of the test matrix (tier 2).

internal static partial class HeadlessBench
{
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
}
