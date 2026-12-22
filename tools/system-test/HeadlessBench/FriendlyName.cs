using System.Globalization;
using Avalonia.Controls;
using Daqifi.Desktop.ViewModels;

// DEV-NAME on a real board: the row, and the repair of a name that an aborted run left behind.

internal static partial class HeadlessBench
{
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

    /// <summary>POSIX single-quoting for a value going into a shell command the evidence line asks
    /// a human to paste. Friendly names may contain an apostrophe — the validator rejects only
    /// non-printable ASCII, <c>"</c> and <c>\</c> — and one of those inside naive single quotes
    /// produces a command that does not run.</summary>
    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
