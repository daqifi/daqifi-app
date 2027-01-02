# Architecture

This document is a map for a person who must change the code. It tells you where a thing happens,
on which thread, and where to start. If you change something that this document describes, change
the document in the same pull request.

It says where a thing is. What must be true for the person when they connect, record or import is in
[model/](../model/README.md), and this document does not repeat it.

## The parts

The app is one shared library and three heads. A head is the program for one group of platforms.
`Daqifi.Core` is a NuGet package. It owns discovery, transport, the device protocol, the decode of
samples, the parse of SD card logs and the firmware update. If the fault is there, correct it there.

| Project | What it holds |
| --- | --- |
| `Daqifi.Avalonia` | Almost all code: views, view models, device layer, database, export |
| `Daqifi.Avalonia.Desktop` | Start of the process and the updater (Velopack) for Windows, macOS and Linux |
| `Daqifi.Avalonia.Android` | USB transport, foreground service, multicast lock, file save and share |
| `Daqifi.Avalonia.iOS` | Background time, file share, folder access, text size |

There are two user interfaces in the shared library. `App.axaml.cs` selects one by the lifetime:

- **Desktop:** `Daqifi.Desktop.App.Initialize` makes the services and shows `MainWindow`. The views
  are in `Daqifi.Avalonia/Daqifi.Desktop/View`. A view with `Prototype` in its name is a real view.
- **Phone:** `Daqifi.Desktop.App.InitializeMobile` makes only the database services. `MobileMainView`
  is the main view. The views are in `Daqifi.Avalonia/Views`.

Both use `ChannelsPaneViewModel`, `ProfilesPaneViewModel` and `DeviceLogsViewModel` (the SD card), so
a change in one of these changes both. The first two speak to the shell through
`IChannelSelectionHost`. The phone has its own list of recorded sessions,
`LoggedSessionsMobileViewModel`.

```mermaid
flowchart LR
  subgraph UI["Views and view models"]
    D["Desktop: MainWindow, DaqifiViewModel"]
    P["Phone: MobileMainView, MobileShellViewModel"]
    S["Used by both: channels, profiles, SD card"]
  end
  UI --> SET["DaqifiSettings, ProfileLibrary"] --> F[("Settings files")]
  UI --> CM["ConnectionManager"] --> DEV["AbstractStreamingDevice, AbstractChannel"] --> CORE["Daqifi.Core"]
  UI --> LM["LoggingManager"] --> DB[("SQLite: LoggingContext")]
  DEV -- samples --> LM
```

## The path of a sample

Core reads each device on its own thread, the **device thread**. Work there must be short and must
not wait for the UI thread. If it waits, the buffer of the board overflows and samples are lost.

| Step | Where | Thread |
| --- | --- | --- |
| 1. Core decodes a frame and raises `SampleReceived` for each channel | Daqifi.Core | device |
| 2. Refuse a value that is not finite, add the device and channel identity | `AbstractStreamingDevice.PublishToChannel` | device |
| 3. Apply the scale expression. A sample with no finite result is dropped | `AbstractChannel.ActiveSample` | device |
| 4. Give the sample to each logger | `LoggingManager.HandleChannelUpdate` | device |
| 5. End the frame. Only a full frame goes to the database | `LoggingManager.HandleDeviceMessage` | device |
| 6. Desktop plot: put the sample in a queue, then draw on a timer | `PlotLogger`, `LivePointBuffers` | device, then UI |
| 7. Phone plot: add the sample to a ring buffer, then draw on a timer | `MobileShellViewModel`, `ChannelSeries`, `LivePlot` | device, then UI |
| 8. Database: put the sample in a queue, then write in batches | `DatabaseLogger`, `SessionSampleWriter` | device, then a writer thread |
| 9. Signal lab: copy the value to a ring buffer, then compute on a worker thread | `SignalLabEngine`, `SampleRing` | device, then the lab's thread |
| 10. Export: read the database in time order and write the CSV | `LoggingSessionSampleSource`, `OptimizedLoggingSessionExporter` | pool |

Rules that are easy to break:

- `ActiveSample` raises no `PropertyChanged`. Do not bind to it: read it on a timer. One event for
  each sample filled the queue of the UI thread.
- `LoggingManager.Active` is true while a desktop run is on, also for a preview that records nothing.
  `IsPreview` and `IsRecording` tell these apart. A phone stream with no recording does not set it.
- The phone has no `PlotLogger`. `MobileStreamRecorder.cs` adds the `DatabaseLogger` at the first
  recording.
- A recording holds the scale expression of its start (`AbstractChannel.HoldScaling`) and the channel
  names of its start.
- Core's `CsvExporter` makes the CSV text. The app supplies the samples and the column names. A picked
  file on a phone can have no path, so `StorageExportWriter` writes through the storage item.

## Connect and reconnect

| Transport | Device class | How the app finds the board |
| --- | --- | --- |
| USB, desktop | `SerialStreamingDevice` | `ConnectionDialogViewModel` with a `DiscoveryScan` |
| WiFi, desktop | `DaqifiStreamingDevice` | the same, with `RecentWifiDeviceFinder` |
| WiFi, phone | `DaqifiStreamingDevice` | `DiscoverySweep`, with `RecentWifiDeviceFinder` |
| USB, Android | `UsbStreamingDevice` | `AndroidUsbConnector` in the Android head |
| Demo board, inside the app | `DemoDevice` | It does not. `TryDemoCommand` connects to `DemoBoard`, a `SimulatedBoard` on a port of the computer itself |

iOS has no USB connection. `RecentWifiDeviceFinder` sends the usual broadcast, asks the boards of
earlier connections by their address, and uses mDNS.

All device classes use `AbstractStreamingDevice.Connect`. It makes the Core device, waits for Core's
`InitializeAsync`, and blocks. Do not call it on the UI thread.

- **Desktop:** `ConnectionManager.Connect` refuses a duplicate board, connects, and then gives back
  the rate, the channels (`ChannelSetMemory`, only for this run of the app) and the name, scaling and
  colour of each channel (`DaqifiSettings`).
- **Phone:** `MobileShellViewModel` connects the device and then calls
  `ConnectionManager.RegisterConnectedDevice`. `ConnectDefault` turns the channels on. The shell can
  hold several devices (`MobileShellViewModel.Boards.cs`): one is selected, and a stream runs on all.
- **Both:** active profiles are applied after this (`ProfilesPaneViewModel.ReapplyActiveProfiles`),
  so a profile wins.

When a connection is lost:

- **WiFi, no run and no SD work:** Core tries one time again, and the user sees nothing
  (`AbstractStreamingDevice.SilentReconnect.cs`).
- **Other losses on the desktop:** `ConnectionManager` removes the device and the bell tells the user.
  For USB, `UsbReplugReconnector` then connects the same board again if its cable comes back.
- **Other losses on the phone:** `MobileShellViewModel` closes the device, and a run goes on with the
  other devices. The user connects again.
- **The link is open but no data arrives:** `StreamStallWatch` (desktop) and `StreamSilenceWatchdog`
  (phone) decide when this is a loss.

A Nyquist accepts one WiFi client, so the old connection must be closed before the next one to the
same board. On the phone, `PendingDeviceReleases` makes the next connect wait.

Core can hold ("park") a command until another operation ends. Thus a channel can go on after the
call returns. `ParkedCommandFollower` tells the app when the command has gone out.

## The SD card

1. `AbstractStreamingDevice.StartSdCardLogging` starts a log. It needs USB. The log file does not
   contain the scale expressions, names or colours: `SdCardLogChannelStore` keeps them in the app.
2. `DeviceLogsViewModel` shows the files of the card, on the desktop and on the phone. It starts the
   import, the CSV export and the delete on a pool thread.
3. `SdCardFileDownloader` gets the file. It adds a stall limit and sees a lost device.
4. `SdCardSessionImporter` parses the file with Core. `SdCardSampleWriter` gives each reading its name,
   colour, scale and unit, and `ImportedSessionStore` writes the session to the database. On the
   desktop the importer also imports a file from the disk (`SdCardLogFileImport`).
   When an import fails after its first batch, the part stays. `KeptImport` puts it in the session list.
   A log with a complete session shows IMPORTED, and Import All skips it. The database decides
   (`ImportedSessionStore.CompleteImportsFrom`).
5. `SdCardCsvExporter` does the same import into a private database, and then the usual export. There
   is only one set of import rules and one set of export rules.
6. `SdCardFailureClassifier` and `SdCardImportReport.cs` make the text that the user reads.

On the desktop, DELETE ALL replaces the database file. `SessionStoreGate` stops DELETE ALL and an
import, or a late save of a sample count, from working at the same time. The phone deletes the rows. Its gate
(`SessionStoreGate.Phone`) stops "Delete all" during an import, and the delete of the session that the
import writes.

A delete of one session removes its row at once. `DeletedSamplePurge` removes the samples in the
background, and then `FreePages` gives the space back to the disk in small steps. A database from an
earlier version needs one rewrite before that (`DatabaseMigrator.EnableIncrementalVacuum`). The rewrite
runs only when nothing records or imports, and it stops when something wants to write.

## Settings, profiles and files

`AppDataPaths.DataDirectory` is the only source for the data folder. The default is the `DAQiFi`
folder in the local application data of the user. Settings on the desktop has a button that shows it: a copy
of the folder is the backup, and it opens on any computer with the same or a newer version of the app.
So no file in it may need a path of the computer that wrote it.
The copy must take the place of the other folder. Merged into it, a `DAQiFiDatabase.db-wal` that an
interrupted run left there brings back the recordings of that folder.

| File | Owner |
| --- | --- |
| `DAQiFiDatabase.db` | `LoggingContext`, `DatabaseMigrator`, `SessionDataRepository` |
| `DAQifiConfiguration.xml` | `DaqifiSettings`: rates, recent WiFi boards, channel settings, the inputs that were on |
| `DAQifiProfilesConfiguration.xml` | `ProfileLibrary`, `ProfileXmlStore` |
| `SdCardLogChannels.txt` | `SdCardLogChannelStore` |
| `LiveGraphSettings.txt`, `ExportChoices.xml`, `ManualConnection.xml`, `window-placement.json`, `SignalLab.json`, `LimitTests.json`, `Assistant.json` | the class with the same purpose |
| `Logs/DAQifiAppLog.log` | `AppLogger` |

**Set `DAQIFI_DATA_DIR` to an empty folder when you run the app for a test.** Use a full path.
Without it, the app opens, and can migrate, your real database. On macOS, `HOME` has no effect.

```bash
DAQIFI_DATA_DIR="$(mktemp -d)" dotnet run --project Daqifi.Avalonia.Desktop
```

Write files through `AppDataFile`. It replaces a file in one step and keeps a damaged file under a
different name. An older version of the app must be able to read a file that you change: add an
attribute, and do not give an old one a new meaning.

A change of the database needs an EF Core migration in `Daqifi.Desktop/Migrations`. Keep the `DbSet`
properties of `LoggingContext` without a setter: with a setter, iOS cannot open the database.

## Two MVVM styles

The code has two styles, because most of it came from a WPF app.

- **Old:** the constructor sets the commands, and hand-written properties call `OnPropertyChanged`.
  Example: `DevicesPaneViewModel`.
- **New:** `[ObservableProperty]` and `[RelayCommand]` of the CommunityToolkit. Example:
  `MobileDeviceSheetViewModel`.

Use the new style for new code. In an old class, do not mix a style change with a behaviour change.

Set `x:DataType` and `x:CompileBindings="True"` on each new view. They are off by default, and a
wrong name in a binding then shows an empty control and no build error.

Set `BusyCover.IsCover` on a cover that shows while a pane is busy, and `BusyCover.IsQuestion` on a yes/no
question. A cover that only draws over the pane does not stop Tab and Enter. Give the safe answer of a
question `IsCancel="True"`: it gets the focus. If the question covers its pane, set
`KeyboardNavigation.TabNavigation="Cycle"` on it: the bars of the window stay on, and Tab must not go there.
A question that goes off the screen with its page is answered no.

A phone page that opens over another one goes into a `CoverGrid`, with `CoverGrid.IsCover="True"`. A screen
reader otherwise also reads the page below it: Avalonia gives it all that is visible, covered or not.

Avalonia moves a `PropertyChanged` from a different thread to the UI thread. It does not do this for
`CollectionChanged`. Change a bound collection only on the UI thread.

## Tests and their traps

The test project starts no Avalonia application. Thus:

- `Dispatcher.UIThread.Invoke` can wait forever. In a new class, go to the UI thread through an
  instance property of the type `UiThread`, and give it a `TestUiThread` in the test. Some older
  classes have their own replaceable member, for example `MobileShellViewModel.PostToUiThread`.
- `LoggingManager.Instance` throws until `App.ServiceProvider` exists. Make a `LoggingManager` with
  its internal constructor and a `TestDatabase`. If the code under test reads the instance, call
  `Daqifi.Desktop.App.InitializeMobile()` first.
- A test that uses `ConnectionManager.Instance` must be in `ConnectionManagerSingletonCollection`.
  That collection also starts the app host.
- `TestDataDirectory` sets `DAQIFI_DATA_DIR` for the full test process.
- `CoreBackedBenchDevice` is a device on a real Core device with no hardware. `CapturingTransport`
  shows the commands that went to the board.
- `BindingFacts` examines the text of the `.axaml` files.

Tests do not see a layout. `tools/parity-audit` draws the real app with no window and compares the
pictures. `tools/system-test/HeadlessBench` operates the real app with a real board.

## Workarounds for Core

This code is here only because Core does not do the work. Delete it when the pinned Core release
does. App issues #917, #920, #921 and #922 have the full lists.

| App code | Core issue |
| --- | --- |
| `PostRestartFirmwareVersion`, `PostRestartNetworkSettings`: Core does not report the state of the board after an update | daqifi-core#1111 |
| `SdCardPartialListing`: Core refuses a list that the board finished but called incomplete, and gives no files | daqifi-core#1435 |
| `FirmwareUpdateCoordinator.CanFlashWifiModule`: the tool for the WiFi module is only for Windows | daqifi-core#271 |

Core has a function for these, but it does not do all that the app needs. Do not delete one before the
missing part is there:

| App code | Core has | What is missing |
| --- | --- | --- |
| `UsbReplugReconnector` | `ReconnectOptions.ReplugTimeout` (daqifi-core#1110) | It waits only while the port name is out of the list, and on Windows the name can stay there (daqifi-core#1227). It connects the same Core device again, but the app disposes that device after a loss |
| `SerialPortHolderCheck` | Busy ports in discovery (daqifi-core#1098) | No check before a connect |
| `BootloaderHoldService` | `Pic32BootloaderHold` (daqifi-core#1112) | No signal when the device goes away. It does not work on Linux |
| `SdCardLogChannelStore` | The channels at the start of a log (daqifi-core#1100) | The log file does not name its channels before firmware daqifi-nyquist-firmware#1377, and it has no scale, name or colour |
| `SdCardFileDownloader` | Idle limit and loss of connection (daqifi-core#1102) | A USB read that hangs ends only after 30 minutes. A DISCONNECT waits for the download |

## I want to change X: start here

| X | Start here |
| --- | --- |
| The live graph | `PlotLogger`, `LiveGraphPane.axaml` (desktop), `LivePlot`, `ChannelSeries` (phone) |
| Another recording under the open one, and what changed | `ComparedRecording` (the samples and the statistics), `StatsChange`, `RecordingComparison` (both UIs; `LoggedSessionsMobileViewModel.Compare.cs` and `DatabaseLogger.Compare.cs` connect it); `RecordingAlignment` finds the shift |
| The markers of a recording | `SessionMark.cs`, `SessionMarksViewModel`, `DatabaseLogger.Marks.cs`; live: `DaqifiViewModel.Marks.cs` |
| When a recording starts and stops by itself | `RecordingPlan`, `DaqifiViewModel.RecordingPlan.cs`; the phone: `MobileShellViewModel` |
| A tool of the signal lab | `LabToolViewModel` and its two subclasses, `LabTask`, `LabPlot`; design in `docs/signal-lab.md` |
| The measurement cursors on any plot | `CursorsViewModel`, `CursorOverlay`, `CursorStrip`; the lines come from `PlotLogger.CursorSources` and `DatabaseLogger.CursorSources` |
| The alarms and their notice | `AlarmDetector`, `AlarmTask`, `AlarmsViewModel`, `AlarmNotices` |
| The spectrum and the histogram of a recording | `RecordedLabViewModel`, `RecordedSpectrum`, `IRecording`, `RecordedLabPanel`, `RecordedLabPhoneView` |
| A test with limits, and its PDF report | `RecordedTest` (the rules), `TestViewModel`, `LimitSetStore`, `TestReport` |
| A math channel | `MathTask`, `MathChannelsViewModel`, `ScaleExpressionReader` |
| The graph of a recorded session | `RecordedTraces` (names, colours, dashes and units, for both), `DatabaseLogger` (desktop), `LoggedSessionsMobileViewModel` (phone) |
| The list of recorded sessions: search, show, export, delete | `LoggedDataViewModel`, `LoggingSessionListViewModel` (desktop), `LoggedSessionsMobileViewModel` (phone) |
| Start, stop and record; the logging mode | `LoggingRun`, `LoggingDevices`, `LoggingManager`, `MobileShellViewModel`; what the phone says about a recording: `RecordingResultNotice`; its sample count: `StreamSampleCounter` |
| The sample rate and the limits of the board | `StreamRate`; `DaqifiSettings` keeps the last rate of each board |
| Channel settings and scaling | `ChannelsPaneViewModel`, `AbstractChannel`, `ScaleExpressionReader` |
| The setups for applications, such as the freezer monitor | `SetupLibrary`, `ApplicationSetup` (the file), `SetupsViewModel`, `SetupPlan` (what it changes), `SetupsView`. Read [the rules](application-setups.md) |
| The sensor setup, which writes the scale expression and the unit | `SensorKind` (the formulas), `SensorSetupViewModel`, `SensorSetupView` |
| Digital outputs and PWM | `DigitalOutputs`, `DigitalChannel` |
| Analog outputs (Nyquist 3) | `AnalogOutputViewModel`, `AnalogOutputsView`, `AbstractStreamingDevice.SetAnalogOutput` |
| Profiles | `ProfilesPaneViewModel`, `ProfileLibrary`, `ProfileXmlStore` |
| The search for a board | `ConnectionDialogViewModel`, `DiscoveryScan` (desktop), `DiscoverySweep` (phone) |
| What happens on a lost connection | `ConnectionManager`, `UsbReplugReconnector`, `StreamStallWatch` |
| WiFi settings of the board, and whether it joined the network | `NetworkSettingsEditor`, `WifiSettingsRule`, `WifiStatusMonitor` |
| SD card import and texts | `SdCardSessionImporter`, `SdCardLogPart`, `SdCardSampleWriter`, `ImportedSessionStore`, `SdCardLogFileImport`, `SdCardImportReport.cs`, `SdCardFailureClassifier` |
| CSV export | `ExportDialogViewModel`, `OptimizedLoggingSessionExporter`, `CsvColumnHeaders` |
| The Excel workbook, and the button that opens a session in a spreadsheet | `WorkbookExporter` (what is in it), `WorkbookFile` (the file format), `ExportDialogViewModel.Workbook.cs`, `LoggedSessionsMobileViewModel` (phone) |
| A data file for analysis programs (HDF5, MATLAB, Parquet, TDMS) | `ExportFileType` (the list of types), `ResearchExporter` (the rows), `ResearchRecording` (what the file says about the recording), `Hdf5RecordingFile`, `MatRecordingFile`, `ParquetRecordingFile` and `TdmsRecordingFile` (where a program finds what), `Hdf5File`, `MatFile`, `ParquetFile` and `TdmsFile` (the file formats) |
| Messages in the bell | `NotificationCenter`, `MobileNotificationsViewModel` |
| Firmware update, app update | `FirmwareUpdateViewModel` (what the user sees), `FirmwareUpdateCoordinator`, `AppUpdateViewModel`, `VelopackAppUpdateService` |
| Colours, fonts and sizes | `DesignTokens.axaml`, `FontScale` |
| What an AI assistant can do in the app | `AssistantToolList` (the names and texts), `AssistantTools` (the work), `AssistantViewModel` (the switch, the questions, STOP). An assistant starts the app with `--assistant`: `AssistantProgram` speaks MCP, `AssistantLink` and `AssistantServer` connect it to the app that runs, over a named pipe. Rules: `model/slices/connect-assistant.md` |
| A platform function on a phone | the interface in `Daqifi.Avalonia/Services`, and its class in the head |
