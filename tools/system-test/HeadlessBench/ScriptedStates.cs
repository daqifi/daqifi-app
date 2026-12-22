using Avalonia.Controls;
using Daqifi.Desktop.ViewModels;

// The states that --scripted knows. Each one is in States/, in the file with its name.

internal static partial class HeadlessBench
{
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
}
