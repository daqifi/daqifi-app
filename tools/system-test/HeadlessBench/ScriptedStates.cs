using Avalonia.Controls;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

// The states that --scripted knows. Each one is in States/, in the file with its name.

internal static partial class HeadlessBench
{
    /// <summary>One state of <c>--scripted</c>. No state needs a board or opens a serial port. The
    /// runs that need a board are in HardwareSequence.cs, FriendlyName.cs and FirmwareUpdate.cs.</summary>
    /// <param name="Name">The name on the command line.</param>
    /// <param name="Row">The row of the test matrix that the state checks.</param>
    /// <param name="Proves">What <c>--list</c> says about the state.</param>
    /// <param name="Run">The checks, after the app started.</param>
    /// <param name="Seed">Writes the database that the app finds at its start, and returns what it
    /// wrote. Null for a state that connects a <see cref="ScriptedDevice"/> instead.</param>
    private sealed record ScriptedState(
        string Name, string Row, string Proves,
        Action<Window, DaqifiViewModel> Run,
        Func<LoggingContext, DateTime, (int Sessions, long Samples)>? Seed = null);

    /// <summary>Add a new state here, in README.md, and in the job of build.yml that runs the states.</summary>
    private static readonly ScriptedState[] ScriptedStates =
    [
        new("sessions-500", "LOGGED-LIST", "500 stored sessions show in the list",
            RunSessionListRow, SeedSessions500),
        new("session-10h", "LOGGED-PLOT", "a session of ten hours shows its full range in the plot",
            RunSessionPlotRow, SeedSession10H),
        new("export-readonly", "EXPORT-FAIL", "an export to a read-only folder says why it failed; the keys of the export and connect dialogs; the question before a take-over",
            RunExportFailureRow, SeedExportReadonly),
        new("sd-empty", "SD-LIST", "an empty SD card shows NO FILES, not an error",
            RunSdEmptyRow),
        new("phone-pwm-frequency", "PHONE-PWM", "the phone sends a new PWM frequency once, when the user finishes it",
            RunPhonePwmFrequencyRow),
        new("drop-mid-stream", "CONN-LOST", "a lost link closes the session and tells the user once",
            RunDropMidStreamRow),
        new("disconnect-mid-stream", "CONN-DISC", "DISCONNECT and REBOOT of the last device close the session",
            RunDisconnectMidStreamRow),
        new("mode-change-mid-session", "LOG-MODE", "the LOGGING MODE buttons work, and are locked during a session",
            RunModeChangeMidSessionRow),
        new("rec-refused", "REC-REFUSED", "the REC switch goes back to off when the app refuses to record",
            RunRecRefusedRow),
        new("name-refused", "DEV-NAME", "a bad device name is refused, and nothing goes to the device",
            RunNameRefusedRow),
        new("plot-ingest", "GRAPH-INGEST", "the thread of the device never waits for the plot",
            RunPlotIngestRow),
        new("session-name-box", "LOGGED-NAME", "the NAME box of a session stores what the user typed",
            RunSessionNameBoxRow, SeedSessionNameBox),
        new("session-id-reuse", "LOGGED-DEL", "a new session with the ID of a deleted one is not taken for it",
            RunSessionIdReuseRow, SeedSessionIdReuse),
        new("session-list-keys", "LOGGED-KEYS", "search, keys, focus and dates of the session list",
            RunSessionListKeysRow, SeedSessionListKeys),
        new("legend-chip-trim", "LOGGED-LEGEND", "long names, many channels and image export in Logged Data",
            RunLegendChipTrimRow, SeedLegendChipTrim),
        new("first-live-trace", "LIVE-FIRST", "the empty Live Graph leads a new user to a first trace",
            RunFirstLiveTraceRow),
        new("profile-names", "PROFILE-NAMES", "long profile names, and the keys and focus of the profile drawer",
            RunProfileNames),
        new("number-box-kept-value", "NUMBER-BOX", "a rate or frequency box shows the number that the app kept",
            RunNumberBoxKeptValueRow),
        new("quit-during-recording", "APP-QUIT", "a quit during a recording saves the session first",
            RunQuitDuringRecordingRow),
        new("pending-drawer-value", "DEV-RATE", "a new rate or PWM duty is kept when the drawer closes, or the tab changes, at once",
            RunPendingDrawerValueRow),
        new("simulated-board", "SIM-BOARD", "the app starts, stops and starts the simulated board again, over the real link",
            RunSimulatedBoardRow),
        new("sensor-setup", "SENSOR", "the sensor setup gives a channel its scale and its unit, on the desktop and on the phone",
            RunSensorSetupRow),
        new("setups", "SETUPS", "a ready-made setup gives the board its inputs, scales, rate and alarms, on the desktop and on the phone",
            RunSetupsRow),
        new("custom-board", "CUSTOM", "a board that is not a Nyquist shows its own name, and its pressure input reads psi",
            RunCustomBoardRow),
        new("demo-board", "DEMO", "TRY THE DEMO shows live signals after one click, on the desktop and on the phone",
            RunDemoBoardRow),
        new("assistant", "ASSISTANT", "an AI assistant reads, records and switches an output, with the yes of the person, and STOP ends it",
            RunAssistantRow),
        new("session-marks", "MARKS", "a marker of a recording shows on the live plot, and Logged Data names it and goes to it",
            RunSessionMarksRow),
        new("recording-plan", "PLAN", "an alarm starts a recording, which stops after its length, and the preview goes on",
            RunRecordingPlanRow),
        new("compare-sessions", "COMPARE", "Logged Data shows another recording under the open one, and what changed",
            RunCompareSessionsRow, SeedCompareSessions),
        new("signal-lab", "LAB-LOAD", "the signal lab gets every sample and slows neither the recording nor the graph",
            RunSignalLabRow),
        new("signal-lab-look", "LAB-LOOK", "the signal lab in a large and in the smallest window, and the editor of a math channel",
            RunSignalLabLookRow, SeedSignalLabLook),
        new("signal-lab-link", "LAB-LINK", "what the time of the samples of a board does to a math channel, over the real link",
            RunSignalLabLinkRow),
    ];

    private static void RunScripted(Window main, DaqifiViewModel shell, ScriptedState state)
    {
        UiProbe = (1, state.Row);
        state.Run(main, shell);
    }
}
