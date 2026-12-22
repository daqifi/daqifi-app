using System.Diagnostics;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;

// How the runs on a real board connect, disconnect and connect again.

internal static partial class HeadlessBench
{
    private static readonly List<string> SetupReconnectRetries = [];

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
}
