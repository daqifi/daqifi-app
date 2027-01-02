# HeadlessBench

A system-test rig that boots the **real** Avalonia app headless and drives it against a
**real** DAQiFi board over serial, then asserts on both halves of every check: what the
device/Core layer reports, *and* what the UI actually shows.

Nothing else in the repo does this. The unit suite covers view models and services with
fakes; `tools/parity-audit/AvaloniaCapture` renders screens but never connects to
hardware. HeadlessBench is the only thing that exercises the device → Core → view-model →
rendered-window path end to end.

`--scripted` is the same boot with no board. Some of its states seed a **database** before
startup, which is what the rows about *logged* data — the session list, the session plot, a failed
export — need; the others register a **fake device** (`ScriptedDevice.cs`), which is what an
empty SD card and a connection lost mid-stream need. No state opens a serial port, so these are the
rows CI can run, and since #304 it does. See [below](#--scripted-state--the-rows-that-need-no-board).

## What makes it different from a unit test

It goes through the **user's** code path, not a convenient one:

- Connection is `ConnectionDialogViewModel.ConnectManualSerialCommand.ExecuteAsync(...)` —
  the command a user's click invokes — rather than constructing a `SerialStreamingDevice`
  directly. Device registration, the duplicate check, the status string and the hot-plug
  hand-off all run.
- Disconnection is `shell.DisconnectDeviceCommand.Execute(device)` — the command the Devices
  pane binds. `ConnectionManager.Instance.Disconnect(device)` is only one of the four things
  that command does, and `device.Disconnect()` is worse still: it closes the port but leaves
  the device registered, precisely the stale-"Connected" state `CONN-DISC` exists to catch.
- Connects a row makes to **set itself up** — every `DEV-NAME` reconnect, including the one that
  puts the board's name back — retry once if the port does not come back, and the run records that
  it happened in a `DEV-NAME`/`unexpected` line. The connect `CONN-USB` is *checking* does not
  retry, because retrying the thing under test is how a rig comes to report a broken connect as a
  working one. One run in five used to redden here for a rig reason: the port failed to come back
  inside 20 s where the other four took 5.3-5.6 s (#287).
- The sampling rate is set through `shell.SelectedStreamingFrequency`, the guarded setter the
  drawer's FREQUENCY control writes, rather than assigning `device.StreamingFrequency`, which
  skips the guard and leaves the shell's own value stale.
- `DEV-RATE` and `STREAM-AI` then judge against the rate the device **settled on**, not the
  `--rate` that was asked for. Two things legitimately lower it: the wrapper holds any rate to
  the board's advertised ceiling, and `InitializeStreaming` lowers it again to the cap the device
  publishes for the channel set enabled at that moment (`current_max_rate_hz` — 7746 Hz on the
  bench Nq1 with one analog input, against a 22000 Hz ceiling). Both are the app working, and
  measuring delivery against `--rate` reported them as failures indistinguishable from nothing
  having streamed at all (#281). The evidence string names both numbers whenever they differ.
- `STREAM-AI` measures a rate as intervals over time: (N - 1) / the span from the first to the
  last of the same N samples, by arrival time and by device timestamp alike. N / span read nine
  samples one second apart as 1.1 Hz and failed `--rate 1`. Its `unexpected` probe judges an
  arrival gap by how far it runs past the sample period (over 100 ms counted, over 250 ms a
  finding), so a 1 Hz stream's normal 1000 ms gaps are not reported.
- Streaming is driven by toggling `shell.IsLogging`, so the disk-space check, session
  creation and `LoggingFleet.Start` all happen the way they do in the app.
- The Devices and Channels panes are the real pane view models, built the way their own views
  build them — `DevicesPanePrototype.axaml.cs` does `new DevicesPaneViewModel(shell)` and
  `ChannelsPanePrototype.axaml.cs` does `new ChannelsPaneViewModel()`, each in
  `OnAttachedToVisualTree`, and both populate themselves from `ConnectionManager`. So the tile
  rows read live tiles, the channel rows drive `ToggleChannelCommand` / `OpenSettingsCommand`
  and then write the drawer's own bound properties, and `CH-AI` no longer hand-mirrors the
  private `ToggleChannel` it used to copy. Constructing a pane view model *is* the user's
  path; no test-only accessor on the shell was needed.
- SD card listing is `shell.DeviceLogsViewModel.RefreshFilesCommand`, the Logged Data pane's
  REFRESH button on the instance that pane binds, not `device.RefreshSdCardFiles()`.
- Renaming a board is `shell.PendingFriendlyName` + `shell.SetFriendlyNameCommand` — the drawer's
  NAME box and its SAVE NAME button — not `device.SetFriendlyName(name)`, which skips the
  validation, the inline error and the re-seed the user actually sees.
- The `--scripted` rows keep the same rule with no device in sight. Plotting a session is
  `shell.SelectedIndex` (the nav tab) then `shell.LoggedData.DisplayLoggingSessionCommand`, the command each
  session row's PLOT button binds. Exporting is the export dialog's own `ExportDialogViewModel`,
  built the way `LoggedDataViewModel.ShowExportDialogForSessionAsync` builds it, with `ExportFilePath`
  set the way the Browse picker sets it and `ExportLoggingSessionsCommand` standing in for the
  EXPORT button — going through the shell's `ExportLoggingSessionCommand` instead runs the same
  code but drops the view model on the floor, and the failure message `EXPORT-FAIL` is about
  lives on it. The four device states hold the same line: listing an empty card is
  `shell.DeviceLogsViewModel.RefreshFilesCommand` on the instance the pane binds, after the Logged
  Data tab and its DEVICE LOGS segment have been selected the way a user selects them, and enabling
  the channel that `drop-mid-stream` streams is the Channels pane's own `ToggleChannelCommand` on
  the channel's tile — the call that both enables it on the device and subscribes it in the logging
  manager, which is the half the drop teardown has to release. `disconnect-mid-stream` removes the
  device with the shell's own `DisconnectDeviceCommand` and `RebootDeviceCommand`, the commands the
  Devices drawer's DISCONNECT and REBOOT buttons bind. `mode-change-mid-session` reads the LOGGING
  MODE buttons in the drawer the Devices tab built for itself, found by their AutomationIds.

Every step renders the live window to a PNG and appends one JSON line to
`<out>/results.jsonl`, so a run leaves behind evidence rather than a verdict.

A run that throws part-way through still stops logging and disconnects on the way out, so an
aborted run cannot leave the bench board streaming into a process that has already exited. The two
rows that write state the *board* keeps — `CH-DIO`/`CH-PWM` (direction, drive state, PWM mode,
duty) and `DEV-NAME` (the friendly name, which `…:NAME:SAVE` puts in NVM) — snapshot it, restore it
from a `finally`, and then **fail the run** if the restore did not hold, because the next agent
finding out from an exit code beats finding out from their own mystery failure.

## Running it

```bash
# Restore separately — it is deliberately NOT in Daqifi.Avalonia.slnx (see below).
dotnet restore tools/system-test/HeadlessBench/HeadlessBench.csproj
dotnet run   --project tools/system-test/HeadlessBench/HeadlessBench.csproj --no-restore -- \
  --port /dev/cu.usbmodem1101 --out "/tmp/headlessbench-$(date +%Y%m%d-%H%M%S)" \
  --rate 100 --seconds 5
```

**Give every run a fresh `--out`** — the example above stamps the directory with the time.
`results.jsonl` is truncated at startup, so reusing a path silently discards the previous
run's verdicts rather than interleaving them; `shots/` and `appdata/` are *not* cleared, so a
reused directory also mixes two runs' PNGs and two runs' databases.

| flag | meaning | default |
| --- | --- | --- |
| `--port` | serial port of the board (required unless `--scripted`) | — |
| `--out` | run directory for `results.jsonl`, `shots/` and `appdata/` (required) | — |
| `--rate` | streaming frequency in Hz | `100` |
| `--seconds` | how long to stream once the first sample arrives | `5` |
| `--list` | alone: prints the `--scripted` states, with the row and one line about what each one proves | — |
| `--draw-nothing` | with `--scripted signal-lab`: the time of the UI thread is then that of the app alone. The software drawing of the rig takes most of the time, and a real window does it on the graphics chip. There are no pictures | off |
| `--window look` | opens the app in a real window, with a fake device that sends four signals while the stream is on. For a person who tries the app; it ends when the window closes. The data folder is `<out>/appdata`. The display must be on | — |
| `--window maximum` | the same with 16 channels at 3518 Hz, recorded: prints for each tool of the signal lab how often the screen gets a picture and how long a click waits, measures each one for `--seconds`, and closes (`RealWindow.cs`) | — |
| `--board <port>` | alone: a simulated Nyquist 1 on a TCP port of this computer, with known signals. The real app connects to it by IP at `127.0.0.1`, also in the iOS simulator; an Android device needs `adb reverse tcp:9760 tcp:9760` (`BoardCommand.cs`). After the port: `--scan-late` gives the scanned inputs the value of the tick before, as the firmware reads them; `--same <Hz>` puts one sine on all the inputs; `--lose <percent>` loses that part of the frames | — |
| `--scripted <state>` | T1 mode — runs one row against a seeded database or a fake device, no board (see below) | — |
| `--fw-update <file.hex\|latest>` | `FW-UPDATE` mode — drives the app's firmware update on the board (see below) | — |
| `--fw-expect <version>` | the version a `.hex` carries; required with a file, refused with `latest` | — |
| `--dry-run` | with `--fw-update`: stop at the app's confirmation prompt and answer CANCEL | off |
| `--i-know-this-erases-wifi` | with `--fw-update`: required to flash for real | off |

Exit codes: `0` all checks passed · `1` at least one `[FAIL]`, or the run threw ·
`2` bad arguments (including an unknown `--scripted` state and every `--fw-update` refusal), or an
`--out` the rig could not prepare.

### `--scripted <state>` — the rows that need no board

```bash
dotnet run --project tools/system-test/HeadlessBench/HeadlessBench.csproj --no-restore -- \
  --scripted sessions-500 --out "/tmp/headlessbench-t1-$(date +%Y%m%d-%H%M%S)"
```

Each state checks one matrix row. `ScriptedStates.cs` has the list, and `States/` has one file for
each state: `sessions-500` is in `States/Sessions500.cs`. `--port` is not used and no serial port is opened, so these
are the only rows that can run on a machine with no hardware attached:

| state | row | what it fabricates | what it checks |
| --- | --- | --- | --- |
| `profile-names` | `PROFILE-NAMES` | four profiles, two differing only by the final digit | #1074 checks the desktop rows at 1260, 860 and 720 px, full tooltips and accessible names, keyboard settings and cancellation, and the phone edit heading at 360 px. #1267: with one scripted device connected, `new-profile` checks that the new-profile form selects it, and `focus-ring` checks that the control that opened a drawer gets the focus back without the focus rectangle after mouse clicks and with it after keys. Captures `profile-names-<width>`, `profile-drawer`, `profile-mobile`, `profile-new` and `profile-saved`. |
| `sessions-500` | `LOGGED-LIST` | 500 persisted sessions, one sample each, `SampleCount` NULL | all 500 reach the Logged Data pane's own `SessionList`, keep their exact names and their metadata, and get their counts backfilled |
| `session-10h` | `LOGGED-PLOT` | one session, 108 000 samples at 3 Hz across ten hours | the Logged Data pane plots it and the drawn range covers all ten hours. The plot view is hidden before the load (the empty state shows) and shown after it (#616) |
| `export-readonly` | `EXPORT-FAIL` | one 600-sample session, plus a `chmod 555` destination | the export fails with the *classified* message and leaves the destination empty — measured against a control export to a writable folder in the same run. `keys`: in the real dialog, Return exports, and Return or Escape closes the result page (#1266). `dialog-keys` (`DialogKeys.cs`, #1306): in the real connect dialog, with the connect itself replaced, Return connects once on each of the four connect tabs, wherever the focus is; during a connect it starts no second one, also from another tab; with nothing to connect, and on the Firmware tab, it does nothing; Escape closes the dialog. On the manual tabs, Return or a click on Connect with an empty box says what to enter and puts the focus in the box, which shows one frame (#1317). In each set of message box buttons, Return and Escape give the expected answer, and Escape never gives Yes. Captures `t1-connect-return`, `t1-connect-manual-wifi` and `t1-connect-manual-usb` `take-over` (`TakeOver.cs`): the real connect, over a loopback socket, to a scripted board that streams to another program or records to its SD card. The question opens over the connect dialog and names the board; with two boards selected, each question names its own. A click on Cancel, Return and Escape each send the board nothing that changes it, show no error and leave the dialog ready for the next connect. Only a click on Take Over lets the connect go on, after a second question to the board. Captures `t1-take-over-program` and `t1-take-over-sd`. |
| `session-name-box` | `LOGGED-NAME` | three sessions named `Bench run 1`–`3`, 20 samples each | real key events in each session drawer's NAME box (`States/SessionNameBox.cs`, #681). `empty`: select all + Backspace, Backspace to the start, and select all + Delete each leave the box empty while the user is still in it — before #681 the box filled with `Session {ID}` at once, caret first. `works`: the name typed next is exactly what the box, the session, its list row and the database hold (not `Pump testSession 2`). `commit`: an empty box committed by Enter, by Tab, and by the drawer closing shows `Session {ID}` and stores an empty name (the #427 case); a name typed after Enter replaces the default; a fresh database read renders the defaults. `leave`: with the drawer closed, a visit to Live Graph (the pane really unloads) and back, then a drawer reopen, changes no stored name — in review of #684 that visit erased a saved `Kiln`. `pending`: a rename still inside the 250 ms debounce (typed with Enter, and typed with no Enter) is stored when the drawer closes and the tab changes at once — in review of #684 the unload cancelled that write. Captures `t1-namebox-emptied`, `t1-namebox-typed` and `t1-namebox-committed` |
| `session-id-reuse` | `LOGGED-DEL` | three sessions `Old zero`, `Old one` and `Old two` (IDs 0, 1 and 2), 20 samples each | sessions that get the ID of a deleted session (`States/SessionIdReuse.cs`, #680). `reused`: the row DELETE of `Old two` deletes it, and a CSV log imported through the app's own `SdCardSessionImporter` gets ID 2 again; the third row then shows the new session, its DELETE asks about the new session, and that DELETE removes only the new session from the list and the database — before #680 the row kept `Old two`, its name and its DELETE parameter, and that DELETE deleted the new session. `after-all`: DELETE ALL, then three imports that get IDs 0, 1 and 2 again; each row shows its own session and has it as its DELETE parameter. `replaced` (#693 review): while row 3's DELETE confirmation is open, a second writer deletes that recording and imports a new one, which gets the same ID; accepting the confirmation deletes nothing, the dialog says so, the replacement keeps its 50 samples, and the row then shows it. Captures `t1-reuse-row`, `t1-reuse-after-all` and `t1-reuse-replaced` |
| `session-list-keys` | `LOGGED-KEYS` | four sessions `Pump test`, `Kiln ramp`, `Tank 4 overnight` and `Oven soak` on fixed dates, 20 samples each; the app boots in the de-DE culture | the Logged Data session list's search box and keys, with real key events (`States/SessionListKeys.cs`). `search`: `KILN` finds `Kiln ramp`; its de-DE date finds it; `furnace` finds nothing and shows `No sessions match 'furnace'`; Escape and the × each empty the box and give the list back its live collection; the × and the message show only when they apply. `enter`: Down in the search box moves into the list; Down moves the highlight and opens nothing; Enter opens the highlighted session, and a second Enter while it loads starts no second load (#732 review), and the busy state clears after it. The rig holds the first load's worker thread until the second Enter is in, so the second key always arrives during the load (#956); Enter on a row's focused cog opens that row's settings and no session. `delete`: Delete asks first and cancel keeps the session in the list and the database; Backspace (the Mac delete key) asks too, and accepting deletes only that session. `f2`: with the search `Pump` on, F2 opens the session's drawer with its whole name selected in the focused NAME box, and the name typed next replaces it in the database; the renamed session stays listed while the drawer is open, and when the drawer closes the search runs again and shows `No sessions match 'Pump'` (#732 review). `dates`: the row, the open session's header and the drawer's STARTED and TIME show the de-DE short date and time, not the old fixed `M/d/yyyy h:mm tt`. `drawer` checks Tab and Shift+Tab stay in the editor, Escape restores the row and losing the session closes the drawer. `focus-ring` (#1267) checks that the row and the drawer's DELETE get the focus back without the focus rectangle after mouse clicks, and the row with it after keys. `ui-thread` checks that calls from a worker thread through `UiThread.App`, and the lists that a session load and the debug data change, run on the UI thread. `layout` checks that long names are ellipsized with full tooltips and accessible names and that the trace has room for the voltage title with Visible Range open and closed at 800×600 and 720×480. Captures `t1-keys-search`, `t1-keys-nomatch`, `t1-keys-enter`, `t1-keys-f2`, `t1-keys-focus-ring` and `t1-keys-dates` |
| `legend-chip-trim` | `LOGGED-LEGEND` | one session with two channels, 20 samples each; the first channel is named `Garage door light sensor, north` (31 characters). A second session has 16 channels, `AI0` to `AI15`. Two more have two analog channels with four and with eight digital ones | the Logged Data legend chip of the long name (`States/LegendChipTrim.cs`, #824). `trim`: the chip's name is trimmed with an ellipsis, it is no wider than its chip, and the chip's tooltip starts with the full name. `stats-fit` (`StatsCardFit.cs`, #1148): with the 16-channel session and VISIBLE RANGE open at 1210x737, 1280x690, 1366x728, 1280x720, 1024x640, 1280x800, 1440x900 and 720x480, no statistics row is cut by the top or bottom of its box, also at each stop of single mouse-wheel notches; those stops together show all 16 rows; and the scroll bar and its thumb show while rows are out of view. `plot-share` (#1213): at the same sizes, the main plot is taller than the session header, the overview and the VISIBLE RANGE card, has at least 45 % of the plot area, and has at least 65 px of trace for the `Analog (V)` title. Before #1213 the 1210x737 first-run window on macOS gave it 33 %, less than the card. `lane-names` (`LaneNames.cs`, #1278): at 1200x700, each of the four and of the eight digital lanes has its name. Captures `t1-logged-legend-trim`, `t1-logged-lanes-<count>` and `t1-logged-stats-<width>x<height>` |
| `sd-empty` | `SD-LIST` | a device whose SD card answers with nothing on it | an empty card reads `Ok` with zero files and the pane shows its NO FILES panel — not "no SD card installed" and not an error — then flips to the file grid when one file appears. Then, with the list marked as partial, the file stays below a notice |
| `phone-pwm-frequency` | `PHONE-PWM` | a device with one PWM pin at 1000 Hz, in the phone's Channels view | the board gets nothing while the user types 2000 in the frequency box, and gets 2000 one time when the user presses Done, goes to another control, goes back or changes the tab. After `50,000`, an empty box, or a number past the limit, the board gets nothing and the box shows the frequency that applies (`States/PhonePwmFrequency.cs`). Capture `phone-pwm-typed` |
| `name-refused` | `DEV-NAME` | a device named `Lab Nyquist`, whose `SetFriendlyName` refuses a name through Core's own `ScpiMessageProducer.SetDeviceName` | typing `Lab "A"` into the drawer's NAME box shows a message in the app's own words (no `(Parameter 'name')`, no "ASCII") and disables SAVE NAME; pressing it anyway shows the same kind of message and writes nothing to the device (#596). Captures `t1-devname-typed` and `t1-devname-refused` |
| `drop-mid-stream` | `CONN-LOST` | a device that loses its transport while a logging session is streaming | the device leaves both lists, no channel is left subscribed to it, the session that drop ended is closed with it, and the app raises exactly one notification however many times the drop is reported. The Live Graph plot view follows its points, not the channel count (#616): hidden with no channel, still hidden (empty state shown) with the channel on and no sample, with its "waiting" sentence once logging is on, shown mid-stream (empty state hidden), and still shown after the drop, which keeps the recorded trace |
| `rec-refused` | `REC-REFUSED` | a device with AI0 on; each reason to refuse a recording in turn: a full disk, DELETE ALL in progress, a session row that cannot be saved | a real click on the REC switch leaves the switch off when the app refuses to record, from idle (`idle`) and during a live preview (`preview`). When the reason is gone, one click records and the next one stops. On a failure it also takes the picture `t1-recrefused-<idle or preview>-stuck` (`States/RecRefused.cs`) |
| `disconnect-mid-stream` | `CONN-DISC` | a device the user removes with **DISCONNECT**, then (on a second connect) with **REBOOT**, while a logging session is streaming | for each command: the device leaves both lists, the session closes, and the toggle is not left reading ON while it is disabled (#537). The second half also shows that a new session can start after the first one closed. `ScriptedDevice.Reboot` does nothing, so no board is rebooted |
| `mode-change-mid-session` | `LOG-MODE` | a device that streams into a session, then (after a stop) logs to its SD card in a session | with no session, a real headless click on LOG TO DEVICE changes the app's mode and the device's mode, and a click on STREAM TO APP changes them back (`click`, #578). With a WiFi device added, a click on LOG TO DEVICE is refused and the buttons show STREAM TO APP again (`refused`). The two LOGGING MODE buttons are enabled before each session, disabled during it with the mode in force still checked, a click on the disabled button changes nothing, and they are enabled again after the stop (#536). After a pick of JSON in DATA FORMAT, the mouse wheel over that box scrolls the drawer and does not change the format (`format-wheel`, `DrawerWheel.cs`). The three boxes of Plot Settings do the same (`plot-settings-wheel`). The setter's refusal is covered by `LoggingModeMidSessionTests`. The SD card is `ScriptedDevice`'s flag only; never run this half on a board |
| `pending-drawer-value` | `DEV-RATE`, `CH-PWM` | a device with one PWM pin | the FREQUENCY box and slider and the DUTY CYCLE slider write 500 ms after the last change. A value changed with real keys is kept when the drawer closes, or the tab changes, before that (`States/PendingDrawerValue.cs`). Each case first checks that the value is not written yet. A value written before the close, and an empty box, are the controls |
| `first-live-trace` | `LIVE-FIRST` | a device with AI0 and AI1, all off, connected while Live Graph shows | the Live Graph empty states offer the next step as a button (`States/FirstLiveTrace.cs`, #835), each checked shown in its own state and hidden in the others. `works`: with no channel on, CHOOSE CHANNELS and START WITH AI0 show and START does not; one real click on START WITH AI0 turns on AI0 (not AI1), starts the session and stays on Live Graph, and the samples that follow are drawn. Each state also has its own headline (#860), checked shown and the other two hidden: NO CHANNELS STREAMING with no channel on, READY TO STREAM with a channel on and no stream, and STARTING STREAM with its progress bar after a start and before the first sample. `start`: with the channel on and no session, only START shows, and one click starts the session (the 'waiting' sentence follows). `choose`: CHOOSE CHANNELS opens the Channels tab. Captures `t1-firsttrace-no-channel`, `t1-firsttrace-starting`, `t1-firsttrace-streaming`, `t1-firsttrace-channel-on`, `t1-firsttrace-started` and `t1-firsttrace-choose` |
| `quit-during-recording` | `APP-QUIT` | a device with AI0 on, recording 120 readings | a quit through the lifetime's `TryShutdown()`, the call the macOS Quit item and Cmd+Q make (`States/QuitDuringRecording.cs`, #1218). `try-shutdown`: the first call is cancelled and the window stays open while the run ends; then the quit closes the window by itself, the session's `SampleCount` in the database equals its rows, `LoggingManager` is stopped and the device is disconnected. Test mode answers Stop and Quit. Not in the CI list yet: that list is in `build.yml`. Captures `t1-quit-recording` |
| `sensor-setup` | `SENSOR` | the simulated board of `--board`, in this process, at an address of its own on Linux and at 127.0.0.1 elsewhere, port 9760 | `States/SensorSetupRow.cs`: two points with almost the same voltage give a warning. Two known points, one of them measured, give AI1 a scale and `°C`. The tile, the legend and the axis of the live graph show the unit; the phone has the same setup |
| `custom-board` | `CUSTOM` | a simulated board that is not a Nyquist (`Daqifi.Avalonia.Tests/Device/CustomBoard.cs`) | `States/CustomBoardRow.cs`: the Devices drawer shows the board's own name. Its pressure input has its name and reads psi, and its outputs have their names. Captures `custom-1-device` to `custom-3-live`. CI doesn't run it: `CustomBoardTests` checks the same without pictures |
| `setups` | `SETUPS` | the simulated board, as in `sensor-setup` | `States/SetupsRow.cs`: READY-MADE SETUPS lists three setups. The freezer monitor says what it changes, and then the board has its inputs, names, scale, rate and alarms, and streams in °C. The phone has the same pages, in both orientations. Captures `setups-0-profiles` to `setups-9-phone-wide-save` |
| `demo-board` | `DEMO` | nothing: the demo board is in the app | `States/DemoBoardRow.cs`: Live Graph with no device offers TRY THE DEMO. One click gives a live preview of three inputs, and no recording. A recording of the demo board is in the list. Its drawer has no network settings, no firmware and no reboot. The same button works on the phone. Captures `demo-0-no-device` to `demo-4-phone-live` |
| `assistant` | `ASSISTANT` | nothing: the demo board is in the app, and the state itself is the assistant | `States/AssistantRow.cs`: calls the app over the real pipe of an AI assistant (rules: `model/slices/connect-assistant.md`). It is off at first. A test with limits gives the assistant and Logged Data the same result. It knows an input that got its name during the live view, and a board that sends nothing makes the result incomplete. An input is not made an output. NO does nothing, and YES does the steps of the question, with a marker for each. STOP during a question keeps a recording of the person. STOP in a test sets the output to its level for the end and saves the recording, and STOP while a recording starts leaves none running. It takes about 3 minutes. Captures `assistant-0-off` to `assistant-4-stopped` |
| `compare-sessions` | `COMPARE` | 2 seeded recordings of 10 s | `States/CompareSessionsRow.cs`: the button of a row shows that recording under the open one, with the change of each channel. A shift in seconds moves it, the magnet finds that shift, and the close button takes it away. The same in the session viewer of the phone, in both orientations |
| `session-marks` | `MARKS` | the simulated board of `--board`, in this process, at an address of its own on Linux and at 127.0.0.1 elsewhere, port 9760 | `States/SessionMarksRow.cs`: two markers during a recording, their names in Logged Data, and the database has them. `add`: the user adds one there and types its name at once |
| `recording-plan` | `PLAN` | the simulated board of `--board`, in this process, at an address of its own on Linux and at 127.0.0.1 elsewhere, port 9760 | `States/RecordingPlanRow.cs`: the user gives a length and an alarm (Enter saves it), the alarm starts a recording, and it stops after its length. `header`: in the window of the first start the toolbar does not cover the elapsed time, also with a pause. `output`: the alarm switches DIO3 and back, and the stop of the stream sets it to LOW. `rec-off`: the user switches off a recording that an alarm started, and the next alarms leave it off. `phone-editor`: the buttons of the form are in view, also on a phone on its side |
| `simulated-board` | `SIM-BOARD` | the simulated board of `--board`, in this process, at an address of its own on Linux and at 127.0.0.1 elsewhere, port 9760; the app connects to it by IP | the app takes the simulated board as a free one (`States/SimulatedBoardLink.cs`): `start`: samples of AI0 come. `stop`: no more come, and the app is not recording. `restart`: new ones come. The app asks the board who streams before each start, so a board that does not answer gets no start |
| `signal-lab` | `LAB-LOAD` | a device that sends 16 channels at 1 kHz from its own thread, and is recorded | the signal lab against the limits in `docs/signal-lab.md` (`States/SignalLab.cs`). `ingest`: every sample reaches the lab, at 1 µs or less each and with no steady use of memory. `limits`: the lab's own work on the UI thread and on its worker thread, and the redraw rate of the graph with the lab closed and open. `recording`: the same input recorded with the lab closed and open gives equal rows. `maximum-*`: the same at 16 channels x 3518 Hz with four math channels, four alarms and each tool at its largest setting; the limits for the UI thread count only with `--draw-nothing`. A measurement: run it in Release on a machine that does nothing else. It is not in the CI list. Captures `t1-signal-lab` |
| `signal-lab-look` | `LAB-LOOK` | a device that sends three signals, and a posed phone shell | what the signal lab looks like (`States/SignalLabLook.cs`). `phone-upright`, `phone-side`, `phone-small`: the lab is whole on the screen in place of the trace. `phone-histogram-*`: the same for the histogram. `phone-no-data`: the no-data warning shows over it. `open`: the spectrum below the live graph, with its peaks. `editor`: a math channel is made in the editor and gives a value. `math-buttons`: the pointer saves, changes and deletes it with the real buttons. `histogram`: it counts the samples and finds the step of the converter. `capture`: it triggers on each cycle and measures the frequency. `phone-capture-*`: the same on the phone. `live-cursors`, `capture-cursors`, `logged-cursors`: the mouse drags a cursor, the numbers follow, and the rest of the plot keeps the pointer. `alarm`: a signal past its limit gives a notice on the graph and in the bell, and to close it in the bell closes both. `phone-alarm`: the same on the phone. `alarm-signals`, `alarm-refused`: the sound and the notification are off at first, go on with a click, and the notification goes off again when the system refuses it; the rig plays no sound. `phone-alarm-flyout-*`: the alarms of the phone with a long list are reachable to the last button. `recorded-spectrum-*`, `recorded-histogram-*`: the lab below a recording uses each sample of the plot, and of the part between the cursors. `recorded-first-window-*`: in the window of the first start the peaks do not cover THD and SNR, and the scroll bar does not cover the peaks. `phone-recorded-*`: the same in the session viewer of the phone. `longest-capture`: 16 channels of 20,000 samples draw in less than 8 ms. `smallest`: in the smallest window nothing of the panel is cut off, for each tool. It is not in the CI list. Captures `lab-*` and `lab-phone-*` |
| `signal-lab-link` | `LAB-LINK` | the simulated board of `--board`, in this process, at an address of its own on Linux and at 127.0.0.1 elsewhere, port 9760; the app connects to it by IP | what the board does to the lab, through the real link and decoder (`States/SignalLabLink.cs`). `scan-in-time`: the same sine on AI0, AI4 and AI8 gives 0 for each difference. `scan-late`: with the scanned inputs one tick late, `AI0 - AI4` has 0.309 V of a sine of 1 V and 50 Hz at 1 kHz, and `AI4 - AI8` has none. `note`: the editor of a math channel says it. It is not in the CI list. Captures `link-*` |
| `number-box-kept-value` | `NUMBER-BOX` | a device whose rate and PWM frequency are at their limits | `limit`: each rate box, on the desktop and on the phone, and the PWM frequency box of the desktop: the user types a number past the limit and leaves the box, and the box shows the limit again. Then 150 is taken and shown, and after `1,000` or an empty box, the app keeps 150 and the box shows it. `ways-out`: the rate boxes of a new and of a saved profile write nothing while the user types, and each way out (SAVE, Tab, Enter, close, Escape, the scrim, Back, another profile, another tab, a press from a screen reader) puts the typed rate in the profiles file (`States/NumberBoxKeptValue.cs`). Capture `t1-numberbox` |

The `session-list-keys` run also checks shell drawer focus over a populated list (#1086). The
`drawer-focus` step exercises forward and reverse Tab across all four drawers and checks that
Enter and Escape restore focus to the opener.

The `legend-chip-trim` run also has the check `stats-names` (`StatsNameFit.cs`, #1279). One more session has channel names of 3, 81 and 260 characters. At 720x480, 884x640, 1100x800 and 1440x900, the four titles and the four numbers of each VISIBLE RANGE row are inside the card, each long name ends in an ellipsis, and the row tooltip starts with the full name. Captures `t1-logged-stats-names-<width>x<height>`. `stats-counts` (#1437) shows a session of raw ADC counts with the same names and sizes: the four numbers of each row have at least 6 px between them, each row says "counts", and a long name keeps at least 30 px. Captures `t1-logged-stats-counts-<width>x<height>`.

The `profile-names` run also taps ACTIVATE in a phone profile row (#1290, `MobileProfileRows.cs`).
The `mobile-rows` step runs at 360 px and text size 1.0 and 1.3, first with no device and then with
a scripted one. Captures `profile-rows*`.

The `legend-chip-trim` run also checks hiding all channels, restoring them and the availability of image export. The `GRAPH-IMAGE` checks inspect the dark frame and title and key of the saved PNGs from the two-channel and filtered plots. The `first-live-trace` run exercises the same renderer during preview.

The states about logged data seed `<out>/appdata/DAQiFiDatabase.db` **before** the app boots, because the one
caller of `LoggingManager.ReloadPersistedLoggingSessions` is `DaqifiViewModel`'s one-time init:
seeding afterwards would be the rig adding rows to a list the app had finished loading, which is
the opposite of the state being scripted. The schema comes from the app's own
`DatabaseMigrator`, and the samples go in through `SessionSampleWriter`, the writer that stores
a recording.

The states about a device seed nothing and register a `ScriptedDevice` through
**`ConnectionManager.Instance.Connect`**, which is where every desktop connect path ends up —
`ConnectionDialogViewModel.ConnectManualSerialCommand` included. The only layer above it these
states skip is the one that opens a serial port, and replacing that layer is what a device double
is for. `RegisterConnectedDevice` would be the wrong door and would gut `CONN-LOST` silently: it is
the *mobile* entry point and wires diagnostics only, deliberately leaving `IStreamingDevice.ConnectionLost`
unsubscribed, so a device registered that way can be dropped all day with nothing happening.

**Why the double lives here rather than being shared with `Daqifi.Avalonia.Tests`.** #304 posed the
choice as a shared `Daqifi.Avalonia.TestDoubles` library or a copy of the test project's
`RecordingStreamingDevice` that drifts. Both assume the rig has to reuse that double. It does not:
`IStreamingDevice`, `IChannel`, `AnalogChannel`, `DataSample` and `ConnectionManager` are all public
production API, so `ScriptedDevice.cs` implements the interface directly — no new project, no
`packages.lock.json`, no CI restore line, no `InternalsVisibleTo`, and nothing in the app made
public for a test's benefit. `RecordingStreamingDevice` would not have served either row anyway: it
answers #214's fan-out question, hardcodes `SdCardFiles => []` with a no-op `RefreshSdCardFiles`
(an empty list that was never published is not a card that answered), and declares `ConnectionLost`
only to suppress CS0067. Subclassing `AbstractStreamingDevice` instead — the shape
`DroppedDeviceTestDoubles` uses — does not work for `sd-empty` either: `RefreshSdCardFiles` there is
non-virtual and goes through `GetConnectedCoreDevice`, so a subclass with no Core device throws and
the row would be measuring the SD classifier's error path. The interface drifting out from under
the file is caught by the compiler, because CI builds this project.

The channels the device carries are the app's own `AnalogChannel` over Core's own channel, and a
reading is delivered by assigning `ActiveSample` — the same property the streaming path assigns —
so `LoggingManager`, the live plot and the database writer are all really running when
`drop-mid-stream` pulls the link. What is simulated is exactly the transport.

### `--all-ai` and `--scripted plot-ingest` — the live-plot load rows (#595)

```bash
# Board: every analog input on, the rate at the device's cap, then stop and disconnect.
dotnet run --project tools/system-test/HeadlessBench/HeadlessBench.csproj --no-restore -- \
  --port /dev/cu.usbmodem1101 --rate 22000 --seconds 180 --all-ai --out "/tmp/hb-load-$(date +%H%M%S)"
# No board: 16 channels at 3518 Hz fed straight into the live plot from a producer thread.
dotnet run --project tools/system-test/HeadlessBench/HeadlessBench.csproj --no-restore -- \
  --scripted plot-ingest --seconds 30 --out "/tmp/hb-ingest-$(date +%H%M%S)"
```

`--all-ai` adds `STREAM-LOAD/limits`: sample loss by the device's own timestamps on the counted
channel, the UI frame maximum while streaming, and what one live-plot redraw costs. It ends the run
after streaming, with every analog input turned off again, because the rows after it rename the
board and drive its pins. `plot-ingest` (`GRAPH-INGEST/limits`) measures the longest
`PlotLogger.Log` call while the UI thread holds the plot lock for 2 s on purpose; `--hold-ui N` does
the same on a board run, for N seconds halfway through the stream (over 10 s is what lost samples); before #595 the
call waited the whole 2 s, which on a board is the USB reader stopping. It is not in CI's list,
because its timings depend on the machine's load.

Since #600 the reader no longer waits for the plot, so `--hold-ui` cannot make a gap any more.
`--hold-reader N` can: halfway through the stream it holds the device reader thread for N seconds,
inside one sample callback. That thread is Core's consumer, and it also reads the port, so the
firmware drops what its buffer cannot keep and the stream has a real gap. Every board run reports
`STREAM-GAP/works`: Core's gap count, the rig's own device-timestamp tally, and the gap notices in
the bell for the device. It passes when the bell holds exactly one notice if Core found any gap and
none if it found none, and with `--hold-reader`, only if there was a gap (#595). On the bench Nq1
(fw 3.9.1, 16 inputs at 3518 Hz) a 5 s hold lost nothing, because the host buffers several seconds
of USB data; a 20 s hold gave 13 to 15 gaps, about 7.5 s in all:

```bash
dotnet run --project tools/system-test/HeadlessBench/HeadlessBench.csproj --no-restore -- \
  --port /dev/cu.usbmodem1101 --rate 22000 --seconds 40 --all-ai --hold-reader 20 \
  --out "/tmp/hb-gap-$(date +%H%M%S)"
```

A *frame* here is one dispatcher drain plus the render tick after it. Avalonia lays out, and OxyPlot
draws, on the render tick, so the older "UI pump" number (the drain alone) never sees the plot's draw.
And since #595 `Pump` posts one empty job per drain: headless, `RunJobs` only runs queued jobs and a
`DispatcherTimer` is promoted to a job only after some other job runs, so on an idle UI the live
plot's 16 ms render timer almost never ticked and the plot never took in its samples.

### `DAQIFI_RESTORE_NAME` — putting a board's name back

```bash
DAQIFI_RESTORE_NAME='UITest-191020' dotnet run \
  --project tools/system-test/HeadlessBench/HeadlessBench.csproj --no-restore -- \
  --port /dev/cu.usbmodem1101 --out "/tmp/headlessbench-repair-$(date +%H%M%S)"
```

`DEV-NAME` writes the board's NVM, and its `finally` puts the name back — but a `SIGKILL`, a
closed lid or a port that goes away in between kills the process before that can run, and then a
board several agents share is called `HeadlessBench-nnnnnn` with nothing anywhere recording what it
used to be. This is the way back, and it is nothing but `DEV-NAME`'s own restore path: connect, type
the name into the drawer, save, bounce the connection and read the name back off the board. It runs
that one repair and exits, so it needs no `--rate`/`--seconds` and touches nothing else; it cannot be
combined with `--scripted`. When the rig can put the name back itself, `DEV-NAME/cleanup` does — and
when it cannot, the `[FAIL]` line prints the exact command above with the right name already in it.

### `--fw-update` — the firmware update, and why a real flash needs a human

```bash
# Safe: goes as far as the "Update firmware?" prompt, answers CANCEL, writes nothing.
dotnet run --project tools/system-test/HeadlessBench/HeadlessBench.csproj --no-restore -- \
  --port /dev/cu.usbmodem1101 --out "/tmp/headlessbench-fw-$(date +%H%M%S)" --fw-update latest --dry-run

# Destructive: flashes the board. Attended only, under the board lock.
dotnet run --project tools/system-test/HeadlessBench/HeadlessBench.csproj --no-restore -- \
  --port /dev/cu.usbmodem1101 --out "/tmp/headlessbench-fw-$(date +%H%M%S)" --fw-update latest \
  --i-know-this-erases-wifi
```

> **A PIC32 update ERASES the board's WiFi settings on the old bootloader, and the bench Nq1 has
> the old bootloader.** Measured on the bench: the board comes back as its own access point
> (`DAQiFi-xxxx`, 192.168.1.1) instead of joining the LAN, and WiFi discovery finds nothing until
> someone enters the WiFi password in the app again. The v3.9.0 firmware notes say the fix reaches
> newly manufactured units only. Calibration can be erased too. Every other agent that shares the
> board loses WiFi with it — so a real flash is a human-attended step, never part of an unattended
> run, and the rig refuses it without `--i-know-this-erases-wifi`.

It drives the same path as the Devices drawer's UPDATE button: the Devices tab, a click on the
device's tile, then `shell.UploadFirmwareCommand` and its `shell.FirmwareUpdateConfirm` prompt,
with the `FirmwareUpdateCoordinator` behind both. Nothing is reimplemented. `latest` is what the
app's own update resolves — **pre-releases included**. A file is written to `shell.FirmwareFilePath`
the way the drawer's file picker writes it, and is a PIC32-only upload by design (#599).

| check | what it asserts |
| --- | --- |
| `FW-UPDATE/ready` | the device is connected over USB, selected, not in a run and UPDATE is enabled (each blocker is named — the coordinator itself returns without a word); then the prompt opens, names the installed version and the version it would write, and carries the WiFi-erase warning |
| `FW-UPDATE/dry-run` | `--dry-run` only: CANCEL ends the command, the PIC32 bar never moved, the device is still connected and still reports the same version |
| `FW-UPDATE/works` | the PIC32 phase alone: the bar peaked at 100 % and the run moved on — to the WiFi step, which the app starts only after the write has returned, or (with no WiFi step) to a clean end with `IsUploadComplete` true and `HasErrorOccured` false. The run must end inside 10 minutes. If it does not, `wifi` and `persists` are `not-run` and the rig keeps pumping until the update ends: it never cancels, disconnects or exits under a write. The evidence carries the dialog text and every status line |
| `FW-UPDATE/wifi` | the WiFi-module step, on its own line because it can fail or be skipped for reasons that say nothing about the PIC32 image: `pass` when the WiFi bar reached 100 % with no error (a current module fills it without a flash); `fail` for an error after the WiFi step started (the dialog text names it); `not-run` for a `.hex`, for a PIC32 step that did not complete, for a device with no separate WiFi module, and off Windows when the module needed a flash the app cannot do (#330) |
| `FW-UPDATE/persists` | after a disconnect and a fresh connect, the board reports the expected version (the one the prompt named, or `--fw-expect`). Only a fresh connection is a read-back: the coordinator copies the version onto the app's device object itself |

The prompt is the last thing before a write: the coordinator resolves the release (or checks the
file) before it, and touches the device only after a yes. That is why `--dry-run` proves everything
up to the flash, and why `--fw-update` refuses `--scripted` and `DAQIFI_RESTORE_NAME` — it reprograms
whatever board is attached. With a file, the file is not parsed; a dry run accepts any existing
path, so a dry run proves nothing about the image itself.

### Output

```
<out>/results.jsonl     one JSON object per check: tier, row, check, status, evidence,
                        and optionally artifact + seconds
<out>/shots/*.png       the live window rendered at each step
<out>/appdata/          the app's data directory for this run (see below), and where
                        --scripted writes the database it seeds before boot
<out>/export-ok/        --scripted export-readonly only: the control export's destination
<out>/export-readonly/  --scripted export-readonly only: the chmod 555 destination, put
                        back to writable before the run ends
```

### It never touches your real app data

The rig sets `DAQIFI_DATA_DIR` to `<out>/appdata` before boot, so a run cannot write to —
or delete from — the user's real `~/Library/Application Support/DAQiFi`, which holds their
live `DAQiFiDatabase.db`, `DAQifiConfiguration.xml` and logs. It also sets
`DAQIFI_TEST_MODE=1`, which swaps the firewall message box for a no-op and leaves the HID
bootloader watcher unstarted (it takes exclusive HID handles). Neither disables the serial
connection — the hardware path is the point.

## Rows covered

**With a board** (`--port`): `CONN-USB`, `DEV-INFO`, `DEV-TILE`, `CH-TILE`, `DEV-RATE`, `CH-AI`,
`STREAM-AI`, `LOG-SESSION`, `GRAPH-LIVE`, `CH-DIO`, `CH-PWM`, `SD-LIST`, `CONN-DISC`, `DEV-NAME`
— plus `limits` checks on `CH-PWM` and `DEV-NAME`, a `persists` check on `DEV-NAME`, `cleanup`
checks on `CH-DIO` and `DEV-NAME`, and four `unexpected`-check probes (sample-arrival gaps and
device-clock skew, the pin state a channel is left in after PWM is disabled, thread growth across
connect/disconnect, and UI pump latency).

**With a board, opt-in** (`--fw-update`): `FW-UPDATE` — `ready` plus either `dry-run` or
`works`, `wifi` and `persists`. Run on its own; it does not run the rows above.

**With no board** (`--scripted`): `LOGGED-LIST`, `LOGGED-PLOT`, `EXPORT-FAIL`, `SD-LIST`,
`CONN-LOST`, `CONN-DISC`, `LOG-MODE`, `REC-REFUSED`, `DEV-NAME`, `LOGGED-NAME`, `LOGGED-DEL`, `LOGGED-KEYS`, `LOGGED-LEGEND`,
`GRAPH-INGEST`, `LIVE-FIRST`, `PROFILE-NAMES` and `APP-QUIT` — one per state, plus `EXPORT-FAIL`'s atomicity probe and
its `cleanup` check, `CONN-LOST`'s `limits` check that a repeated drop report raises no second
notification, `CONN-DISC`'s `reboot` check that REBOOT closes a session the same way DISCONNECT
does, `LOG-MODE`'s `click` check that a real click on each button changes the mode, its `refused` check
that a refused click puts the buttons back, and its `sd`
check that locks the buttons during an SD-card session the same way. `LOGGED-KEYS`'s `dialog-focus`
check (`DialogFocus.cs`, #1277) opens the real Export and Connect dialogs from their buttons: the
focus goes back to the button after the async command completes, with the focus rectangle only after
keys, and it is not taken from another control, another dialog or another page. Captures
`t1-dialog-focus-keys` and `t1-dialog-focus-mouse`.

Add a row by adding a `Step`; keep the shape — drive, assert the device (or the service layer),
pump, assert the UI, capture, emit.

The full matrix has more rows than this — `DEV-NET` and `DEV-DEBUG` are not implemented, and each
was inspected and rejected for a reason rather than left undone. Reasons in Known gaps below.

`DEV-NAME` runs **last and on its own connections**, which is why the sequence ends with three
connect/disconnect cycles rather than one. `SetFriendlyName` updates the device object's
`FriendlyName` optimistically the moment it has written `SYSTem:DEVice:NAME` — the board never
echoes it — so reading that property back proves only that the rig assigned it. The board reports
its name exactly once per connection, in the `SYSTem:SYSInfoPB?` response Core asks for during
connect, so the check that the NVM write landed (`DEV-NAME/persists`) has to sit on the far side of
a reconnect, and so does the check that the restore landed (`DEV-NAME/cleanup`). Running after
`CONN-DISC` leaves every row above it measuring exactly what it measured before, including
`CONN-DISC`'s thread probe, which still spans one connect cycle rather than four.

## Known gaps — read before trusting a green run

These are real limits of the current rig, not of the app.

- **`CONN-LOST` does not assert the sentence the user reads.** The app tells the user by setting
  `ConnectionManager.LastDisconnectReason` and raising `NotifyConnection`; `DaqifiViewModel`'s
  handler turns that into an `ErrorDialog`. The row counts the raises and checks that they were
  consumed, and asserts nothing about the message text, for two measured reasons. The **dialog** is
  out of reach: the rig never runs the lifetime, so the headless `MainWindow` is not in
  `ClassicDesktopStyleApplicationLifetime.Windows` — it is empty even after `main.Show()` — and
  `DialogService` has no owner window to parent to, so the show fails into a fire-and-forget task.
  The **reason text** is gone by the time any later subscriber sees it: the shell's handler clears
  `LastDisconnectReason` and puts `NotifyConnection` back *reentrantly*, from inside the same
  `PropertyChanged` dispatch, and it subscribed at boot while the rig subscribes afterwards.
- **`CONN-LOST`'s "no channel left subscribed" is backstopped, so it does not name the mechanism.**
  Deleting `TearDownDroppedDevice`'s own unsubscribe loop leaves the row green, because
  `DaqifiViewModel`'s `ConnectedDevices` handler sweeps orphaned subscriptions for exactly the
  auto-removal paths this state drives. The row therefore says "no channel was left stranded", not
  "the teardown released them". Same shape as the `CONN-DISC` trap below, one layer down.
- **`CONN-LOST`'s "once, not repeatedly" cannot say which mechanism held.** Two do:
  `ConnectionManager.Disconnect` detaches the drop handler (`UnsubscribeDeviceEvents`), so a later
  report reaches nobody, and `OnDeviceConnectionLost`'s `ConnectedDevices.Contains` guard catches
  the race where a second path arrives before that. Measured: removing either alone leaves the
  check green; removing both raises a second notification and fails it.
- **`CONN-LOST` judges the session only for the LAST device.** Since #525 the row asserts that a
  drop which empties `ConnectedDevices` closes the run (`shell.IsLogging` and
  `LoggingManager.Active` both false) — that was the state it used to measure and decline to judge.
  The other half of that decision, that a drop with siblings still streaming must *keep* the
  session, is not driven here: every scripted state connects a single `ScriptedDevice`, and a
  second one would change what this row's `midStream` and removal checks mean. It is pinned in
  `Daqifi.Avalonia.Tests` instead (`DroppedDeviceSessionStopTests`), where the view model's
  notification handler can be called directly with a fleet behind it.
- **`sd-empty` needs its one-file control, and it is not padding.** A binding that cannot resolve
  leaves `IsVisible` at its **default**, which is `true` — so a typo'd `HasNoFiles` leaves the NO
  FILES panel on screen for the wrong reason and an empty-card-only check reads green. Measured:
  spelling it `HasNoFilez` in `DeviceLogsView.axaml` kept the row green until the second phase
  existed. The control publishes one file and requires the panel to go away and the grid to appear.
- **`EXPORT-FAIL`'s atomicity probe proves less than its name.** The exporter stages each CSV
  beside its destination and renames it into place, so the case worth catching is a staged file
  orphaned by a failed rename — and a read-only *directory* cannot produce one, because the same
  permission that refuses the destination refuses the staging file. The probe therefore confirms
  that nothing was written, not that a partial write was rolled back, and it is an
  `unexpected`-check rather than a `Step` for exactly that reason.
- **`EXPORT-FAIL` exercises the export's catch, not its pre-flight.**
  `DescribeUnwritableDestination` returns early on a destination that does not exist yet
  (`if (!File.Exists(filepath)) { return null; }`), so a read-only folder with no file in it
  passes the pre-flight and is caught by the write instead. Both paths classify through
  `DestinationFailureClassifier`, so the message is the same either way — but a change aimed at
  the pre-flight will not be measured by this row. Verified by mutation: nulling the pre-flight's
  `failureReason` left the row green; nulling the catch's turned the message generic and failed it.
- **`STREAM-AI` fails against fw-3.7.2 and that is not a regression.** The board reports
  ~99.8 Hz by its own timestamps and ~79.7 Hz by wall clock at a set rate of 100. The row's
  companion `unexpected` probe prints both spans precisely so the two layers can be told
  apart; the discrepancy is a long-known firmware timebase issue.
- **`CONN-DISC` does not check `RemoveFirmwareNotification`.** It now drives
  `DaqifiViewModel.DisconnectDeviceCommand` and asserts three of that command's four effects
  (the device leaves both device lists, no channel is left subscribed, `SelectedDevice` is
  cleared). The firmware-notification removal is not asserted.
- **One device, one analog channel, one digital channel, one rate.** The streaming rows run
  against the first analog input of the first connected device at `--rate`; `CH-DIO` and
  `CH-PWM` run against its first PWM-capable digital channel (its first digital channel if
  none is PWM-capable). Multi-device fleets and rate limits are untested. Everything those two
  rows touch — direction, drive state, PWM mode, duty — is state the *board* keeps across a
  host disconnect, so they snapshot all four, disable an inherited PWM before asserting, and
  restore from a `finally` (each step guarded on its own, so one failure cannot skip the steps
  that stop the pin being driven); an aborted run must not leave a shared bench board driving a
  pin. `CH-DIO/cleanup` then reads the restore back and **fails the run** if it did not hold —
  but only `IsPwmEnabled` and `PwmDutyCyclePercent` carry real signal there, because they read
  Core's mirror of the last state it successfully *commanded*, while `IsOutput` and
  `IsDigitalOn` are local properties that echo whatever was assigned. The device layer logs and
  swallows a failed command rather than returning one, so that read-back is as far as the rig
  can see without changing the app for the benefit of its own test harness.
- **`DEV-NAME` skips a board that has no name.** The app can set a friendly name but cannot clear
  one — `ScpiMessageProducer.IsFriendlyNameValid` rejects the empty string, so
  `SetFriendlyNameCommand` has no way to put a nameless board back to nameless. Rather than strand a
  shared board named after the rig with no undo, the row emits `not-run` and says so. A
  factory-fresh board reaches this.
- **`DEV-NAME` does not cover the WiFi-connected case, and cannot see a partial write.** It runs
  against the USB board `--port` names. `SetFriendlyName` sends two SCPI writes,
  `SYSTem:DEVice:NAME` then `…:NAME:SAVE`, and neither is acknowledged; a board that took the first
  and not the second would report the new name until it lost power, and this rig never power-cycles
  a board, so it cannot tell that apart from a clean save.
- **`DEV-NET` is not implemented, because there is nothing here it could assert.** The app
  never reads network configuration back from the device; `NetworkConfiguration` is hydrated
  from the status metadata `DEV-INFO` already covers (`HydrateDeviceMetadata`), and the only
  Core read path, `LoadNetworkConfigurationAsync`, is not wired up. Writing configuration is
  `DEV-NET-W`, a T4 row that needs a human.
- **`DEV-DEBUG` is not implemented, deliberately.** Enabling debug mode fires
  `TriggerWifiFirmwareProbe`, whose WINC chip-info query the app itself gates behind debug
  mode because it *"can choke a device with a blank/erased WINC"*. That is not something to
  run unattended against a shared bench board for the sake of a checkbox row.

## Eight traps it encodes, for whoever edits it

- **An optimistic local update is not a device read-back.** `SetFriendlyName` assigns
  `FriendlyName = name` itself, right after sending the SCPI write and without waiting for anything
  from the board, because the device does not echo the name and may not send another status frame
  for a long time. So a row that writes a name and reads the property back asserts its own
  arithmetic and would pass against a board that was unplugged mid-run. `DEV-NAME` bounces the
  connection instead: the name comes back in the `SYSTem:SYSInfoPB?` response Core requests during
  connect, and that is the only place it comes back at all. `IsPwmEnabled` and
  `PwmDutyCyclePercent` are the same shape one layer down — Core's mirror of what it last
  *commanded* — which is why `CH-DIO/cleanup` says out loud how much of its read-back is real.
- **An assertion can be satisfied by a safety net rather than by the path you meant to test.**
  Driving `ConnectionManager.Instance.Disconnect` instead of `DisconnectDeviceCommand` still
  ends the run with zero subscribed channels — `DaqifiViewModel`'s `ConnectedDevices` handler
  sweeps orphaned subscriptions for the auto-removal paths (unplug, WiFi timeout) and catches
  this one on the way past. Measured on the bench, not assumed: of the command's four effects,
  only the `SelectedDevice` clearing actually distinguishes the two call sites. Assert the
  effect that is *unique* to the path, or the row passes either way.
- **Call the property the view binds, not the device method.** `Channel.IsDigitalOn` and
  `SelectedChannel.PwmDutyCyclePercent` are what the tiles bind;
  `device.SetChannelOutputValue` / `device.SetChannelPwmDutyCycle` send the SCPI write
  *without* updating the bound property. Probing the device method reads a stale value and
  reports a bug that is not there.
- **Never block on an async command.** Headless, `Dispatcher.UIThread` *is* the calling
  thread, so `.GetAwaiter().GetResult()` on a command's `Task` deadlocks forever. Start the
  task, then `PumpUntil` it completes.
- **A tile you are holding may already have been thrown away.** Anything that re-shelves a
  channel — flipping its direction, enabling PWM — posts `ChannelsPaneViewModel.Rebuild` at
  Background priority, which disposes every tile and builds new ones. Read a tile through
  `FindTile` after each such change rather than reusing the reference from before it, or the
  row asserts against a dead object that will never update again. The same goes for a command
  that is already running. `DeviceLogsViewModel` first lists a USB card when DEVICE LOGS
  is visible and the device is idle (#1077). `SD-LIST` waits for that listing to finish
  before driving the REFRESH button.

- **An unrealised pane reads as a broken one — and, worse, as a working one.** Avalonia's
  `TabControl` only builds the selected tab's content, so a row that does not set
  `shell.SelectedIndex` first is asserting against view models while the window shows a different
  pane. It fails both ways:
  - *False red.* An OxyPlot `PlotModel` with no `PlotView` attached never gets an actual axis
    range, so every viewport-driven redraw computes against a degenerate window. `LOGGED-PLOT`
    measured **one** drawn point over **0.00 h** of a ten-hour session until the tab was selected;
    with it selected the same session draws 4000 downsampled points over 10.00 h.
  - *False green.* `LOGGED-LIST` read 500 sessions out of `LoggingManager` and passed with the
    pane never built. Measured: breaking the `ItemsSource` binding on the pane's own `SessionList`
    leaves every view-model count at 500 and only the pane's `ItemCount` drops to 0. Assert the
    control, not just the collection behind it.

  Read the plot's `ItemsSource` too, not `Points`: `DatabaseLogger.SetupUiCollections` hands each
  series a downsampled list and leaves `Points` empty, so a check on `Points` reads zero against a
  plot that is drawing correctly. The session list virtualises, so its realised container count is
  a handful, not 500 — assert `ItemCount` for the binding and `> 0` containers for the template.
- **A control that is visible may be visible because its binding BROKE.** `IsVisible` defaults to
  `true`, and a binding whose path does not resolve leaves the default in place rather than
  throwing — so "the empty-state panel is on screen" is satisfied both by the app working and by
  the binding that decides it having been typo'd away. Any row that asserts a control is SHOWN
  needs a second phase in which the same control must be HIDDEN, or it is asserting Avalonia's
  default. Measured on `sd-empty`: spelling `HasNoFiles` as `HasNoFilez` in `DeviceLogsView.axaml`
  left the row green until the one-file control existed. The reverse direction is safe on its own —
  `DeviceFilesList` must be hidden for an empty card, and a broken binding there would show it.
- **A count you compute is not a count you asserted.** `LOGGED-LIST` had `withFrequency` in its
  evidence string and not in its pass condition, so dropping
  `LoadPersistedLoggingSessions`'s `.Include(session => session.DeviceMetadata)` printed
  `0 show a frequency` **in a green row**. Same shape as a prefix match standing in for an equality
  one: `Name.StartsWith("Scripted session")` counts 500 whether the names are 1..500 or the same
  name 500 times. Both now sit in the predicate.

## Two build constraints it shares with `AvaloniaCapture`

- **Not in `Daqifi.Avalonia.slnx`**, like every other project under `tools/` and
  `third_party/`. Restore and build it by path.
- **Never build it with an explicit `-r`.** A RID-specific restore rewrites
  `packages.lock.json` to hold that one RID, and CI's locked restore then fails `NU1004`
  (#85). The long note at the top of `Directory.Build.props` has the detail.

## What CI does with it

The `desktop` job in `.github/workflows/build.yml` builds it, and then **runs the
`--scripted` states** — one process and one `--out` per state under `RUNNER_TEMP`, because
`results.jsonl` is truncated at startup and a shared `--out` would discard the previous state's
verdicts. The hardware rows are not run and cannot be: they drive a real board over serial.

Two things about that step are deliberate:

- **A `not-run` fails the step**, even though it does not fail the run. The rig emits `not-run`
  when a check could not be attempted at all — `export-readonly` reports it when its `chmod 555`
  destination turns out to still be writable, which is what running as root looks like — and a step
  that accepted it would report green for a job that measured nothing. A healthy scripted run emits
  none.
- **Each state's own row and check are named in the step, and must appear exactly once with a
  `pass`.** "The file is not empty" is *not* evidence that the state ran its row: `ReportPumpLatency`
  files an `unexpected` record under the state's row on the way out of every run, so a state whose
  `Step` stopped being reached would still leave a record behind and satisfy a non-emptiness test.
  Same failure shape as the `Test` step reading its TRX counters back — a run that asserts nothing
  exits 0 — and the same shape this rig exists to catch, one level up. **Add a state and you must
  add its row to that list**, or CI will run it and check nothing about what it reported.
  **The two halves are counted in that order — one record, then that record passing — and the order
  is the point.** Counting the *passing* records alone answers the second question and silently drops
  the first: `Emit` writes whatever status it is given and, unlike `Step`, never sets `_failed`, so a
  `finding` record leaves the process exit 0. One `pass` plus a duplicate `finding` under the same
  row/check would filter down to a single passing record and be accepted, against the contract this
  bullet states. Nothing does that today — every `finding` is filed under the check name `unexpected`,
  which no required pair uses — so it is a door closed rather than an escape found (Qodo round 3).
- **It runs on `ubuntu-latest`, which had never rendered this app.** Headless Skia and font
  availability there were open questions (the same ones the `Build` step's note raises about
  `tools/parity-audit/AvaloniaCapture`, which is still compile-only for exactly that reason). The
  run directories upload as an artifact on failure, because the PNG of the window the rig was
  looking at is what says whether the app rendered at all.

The compile on its own is still worth having: it is what stops the app's internals moving out from
under the hardware rows unnoticed.
