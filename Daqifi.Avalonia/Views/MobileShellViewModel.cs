using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Demo;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using static Daqifi.Desktop.Channel.StreamedInputs;
using ChannelType = Daqifi.Core.Channel.ChannelType;
// Disambiguates our logger's level enum from the Sentry.BreadcrumbLevel that the
// Sentry package brings into scope globally.
using BreadcrumbLevel = Daqifi.Desktop.Common.Loggers.BreadcrumbLevel;
// Aliased rather than importing Daqifi.Core.Device wholesale: that namespace also declares a
// DaqifiStreamingDevice, which would be ambiguous with the ported one this file connects with.
using CoreDeviceFactory = Daqifi.Core.Device.DaqifiDeviceFactory;
// Aliased for the same reason: Daqifi.Core.Device.Discovery declares a ConnectionType that would
// be ambiguous with Daqifi.Desktop.Device's.
using IDeviceInfo = Daqifi.Core.Device.Discovery.IDeviceInfo;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Mobile shell view-model: WiFi discovery + connect over the SAME ported
/// stack the desktop uses (Core WifiDeviceFinder → DaqifiStreamingDevice).
/// Mobile is WiFi/TCP only by recorded divergence (DIV-UI-003) — no serial
/// finder here on purpose.
/// </summary>
public partial class MobileShellViewModel : ObservableObject, IChannelSelectionHost, IDisposable
{
    private bool _scanOwnsStatus;
    private bool _connecting;
    // Base type, not the concrete WiFi device: the Stream tab drives whichever
    // transport connected — a WiFi DaqifiStreamingDevice OR a USB UsbStreamingDevice
    // (both extend AbstractStreamingDevice, which carries the whole streaming API).
    // The selected one of the connected devices (Boards).
    private AbstractStreamingDevice? _connected;

    // Decides when a running stream has gone silent for too long — see StreamSilenceWatchdog.
    private StreamSilenceWatchdog _watchdog = new(TimeProvider.System);

    // What a lost connection tells the user to tap: the route the device was connected by (#981).
    // A scan finds only a device that answers discovery: one connected by IP may not (a bridge, or
    // another subnet), and one connected over USB never does.
    private string _reconnectHint = ScanToReconnect;
    private const string ScanToReconnect = "Tap Scan to reconnect.";
    // The status of the last lost connection. While the status line shows it, the plot card gives
    // the same instruction (#1283).
    private string? _lostConnectionStatus;
    private string _lostConnectionHint = ScanToReconnect;
    // A connect ends the stream of the other program, so this does not ask for one.
    private const string WaitForTheOtherProgram =
        "Wait until it has finished, then connect again.";
    private const string WaitForTheRecording =
        "Wait until that has ended, then connect again.";
    private const string AnotherProgramCanUseIt =
        "Another program can be using it. If you restart it now, that program gets no more data.";
    private const string WhenNoOtherProgramUsesIt =
        "If no other program uses the device, tap Scan to reconnect. If it does not connect, " +
        "switch the device off and then on, wait 30 s, and scan again.";
    // The serial of the device that dropped while it logged to its SD card, until the next connect:
    // the app then says where the log is (#1439).
    private string? _lostWhileLogging;

    /// <summary>
    /// The clock the silent-stream watchdog measures silence with. A seam only so the tests can
    /// drive time; nothing in the app assigns it. Assign it before streaming starts.
    /// </summary>
    internal TimeProvider WatchdogClock
    {
        get => _watchdog.Clock;
        set
        {
            _watchdog.Dispose();
            _watchdog = new StreamSilenceWatchdog(value);
        }
    }

    public ObservableCollection<MobileDeviceItem> Devices => Discovery.Devices;

    /// <summary>The WiFi scan. Internal so that the tests can script its finders and times.</summary>
    internal DiscoverySweep Discovery { get; }

    /// <summary>
    /// Marshals a discovery result onto the UI thread. A seam only because the test project runs no
    /// Avalonia dispatcher, so a posted job never runs there; nothing in the app assigns it.
    /// </summary>
    internal Action<Action> PostToUiThread = static action => Dispatcher.UIThread.Post(action);

    /// <summary>
    /// Set at the start of <see cref="Dispose"/>. Volatile because a connect's continuation reads it,
    /// and in the tests that continuation runs on a pool thread.
    /// </summary>
    private volatile bool _disposed;

    private readonly ConnectDefault _connectDefault;

    public MobileShellViewModel()
    {
        // Late-bound, because the tests replace the clock and the post after the construction.
        _connectDefault = new ConnectDefault(
            () => WatchdogClock,
            action => PostToUiThread(action),
            RunQueuedStart);
        Discovery = new DiscoverySweep(
            action => PostToUiThread(action),
            (reply, key) => new MobileDeviceItem(this, reply, key),
            ex => ReportFailure("Mobile: the WiFi scan failed", ex));
        Discovery.DeviceListed += () => ReportScanStatus($"{CountOf(Devices.Count, "device")} found — tap one to connect.");
        Discovery.Ended += OnSweepEnded;
        // Static, so this subscription outlives the view-model unless Dispose runs — which it
        // does when MobileShellView is detached (ViewAttachmentLifetime, #763).
        MobileUsbConnector.AvailabilityChanged += OnUsbAvailabilityChanged;
        SignalLab.Alarms.Raised += StartRecordingAtAlarm;
        SignalLab.Alarms.Outputs.Pins = () => Boards.SelectMany(board => board.Device.DataChannels.ToList());
        AppSuspension.Suspending += SignalLab.Alarms.Outputs.Suspend;
        AppSuspension.Resumed += SignalLab.Alarms.Outputs.Resume;
        // Static as well; Dispose unsubscribes (#1018).
        BackgroundActivityStatus.StopRequested += StopRunFromNotification;
        PrefillManualEndpointFromRecentDevice();
        Devices.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsFirstUse));
            OnPropertyChanged(nameof(ShowFirstUseGuide));
            OnPropertyChanged(nameof(PlotPlaceholderDetail));
        };
    }

    /// <summary>
    /// Fills "Or connect by IP" with the last IP address and port of the WiFi device that connected
    /// last, from <see cref="StreamingFrequencyMemory"/> (#837). The box used to start empty after
    /// every restart, so the user typed the address again on every launch. Leaves the box alone when
    /// no WiFi device connected before, or when it already holds an address.
    /// </summary>
    internal void PrefillManualEndpointFromRecentDevice()
    {
        if (!string.IsNullOrWhiteSpace(ManualIp)) { return; }
        if (StreamingFrequencyMemory.RecentWifiDevices is not [var last, ..]) { return; }

        ManualIp = last.IpAddress;
        ManualPort = last.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChannelSelectionHint))]
    [NotifyPropertyChangedFor(nameof(StatusIsStallWarning))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderDetail))]
    [NotifyPropertyChangedFor(nameof(ShowStatusUnderStart))]
    private string _status = "Tap Scan to find DAQiFi devices on this WiFi network.";

    /// <summary>
    /// The status line while a sweep runs. It was "Scanning (UDP 30303)…", which is network jargon
    /// to a new user (#783); the port stays in the breadcrumb.
    /// </summary>
    internal const string ScanningStatus = "Looking for DAQiFi devices on this WiFi network…";

    /// <summary>
    /// The result of a sweep that found nothing. A new device is on its own WiFi network, so a scan
    /// of any other network cannot find it (#1270). iOS shows this text too.
    /// </summary>
    public const string NoDeviceFoundStatus =
        "No DAQiFi device found on this WiFi network. New device? Join its own WiFi network " +
        "(the name starts with DAQiFi), then scan again. Or connect by IP.";

    // Manual entry: many consumer APs isolate wireless clients and drop the
    // UDP broadcast discovery uses — the desktop app has the same escape
    // hatch. The port Core connects on by default, not a local literal (#429).
    [ObservableProperty]
    private string _manualIp = "";

    [ObservableProperty]
    private string _manualPort = CoreDeviceFactory.DefaultTcpDataPort.ToString();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    [NotifyPropertyChangedFor(nameof(ShowFirstUseGuide))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderIcon))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderTitle))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderDetail))]
    private bool _isScanning;

    /// <summary>True from a sweep that found nothing until the next scan or connection.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderTitle))]
    private bool _scanFoundNothing;

    /// <summary>
    /// True while no WiFi device has ever connected, and none is listed (#1270). The user then needs
    /// to know that a new device makes its own WiFi network. Not after a lost connection, also over
    /// USB: that user had a device a moment ago, and the steps pushed the Connect via USB button off
    /// the screen (review of PR #1466).
    /// </summary>
    public bool IsFirstUse =>
        !IsConnected && _lostConnectionStatus is null && Devices.Count == 0 && StreamingFrequencyMemory.RecentWifiDevices.Count == 0;

    /// <summary>The numbered steps for a new device, in the plot card. A scan shows its progress there.</summary>
    public bool ShowFirstUseGuide => IsFirstUse && !IsScanning;

    /// <summary>False on iOS, where an app cannot open the WiFi settings.</summary>
    public bool CanOpenWifiSettings => WifiSettings.Open is not null;

    [RelayCommand]
    private void OpenWifiSettings()
    {
        AppLogger.Instance.AddBreadcrumb("ui", "Tapped Open WiFi settings");
        try
        {
            WifiSettings.Open?.Invoke();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Mobile: the WiFi settings did not open");
            Status = "The WiFi settings did not open. Open them from your home screen.";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsDevice))]
    [NotifyPropertyChangedFor(nameof(ShowAddDevice))]
    [NotifyPropertyChangedFor(nameof(ShowBoardSelector))]
    [NotifyPropertyChangedFor(nameof(ShowChannelSelector))]
    [NotifyPropertyChangedFor(nameof(ShowDeviceList))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenDeviceSheetCommand))]
    [NotifyPropertyChangedFor(nameof(IsFirstUse))]
    [NotifyPropertyChangedFor(nameof(ShowFirstUseGuide))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderTitle))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderDetail))]
    [NotifyPropertyChangedFor(nameof(ShowChannelSelectionHint))]
    [NotifyPropertyChangedFor(nameof(ShowStatusUnderStart))]
    private bool _isConnected;

    /// <summary>
    /// The connected device's name, for the device bar that replaces <b>Scan for devices</b> while
    /// a device is connected (#598). Empty when nothing is connected.
    /// </summary>
    [ObservableProperty]
    private string _connectedDeviceName = "";

    /// <summary>
    /// One short line under <see cref="ConnectedDeviceName"/>: how the device is reached and its
    /// firmware. The long connect sentence stays in <see cref="Status"/>.
    /// </summary>
    [ObservableProperty]
    private string _connectedDeviceDetail = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChannelSelector))]
    [NotifyPropertyChangedFor(nameof(ShowDeviceList))]
    [NotifyPropertyChangedFor(nameof(StreamButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowRecordStyle))]
    [NotifyPropertyChangedFor(nameof(IsDeviceSetupLockedByRun))]
    [NotifyPropertyChangedFor(nameof(ShowAddDevice))]
    [NotifyPropertyChangedFor(nameof(ShowBoardSelector))]
    [NotifyPropertyChangedFor(nameof(ShowRecordingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowRecordToggle))]
    [NotifyPropertyChangedFor(nameof(ShowStatusUnderStart))]
    private bool _isStreaming;

    /// <summary>
    /// True while the device reads its capability document and starts, off the UI thread (#887).
    /// The stream button says "Starting…" and is disabled, and the channel picker is disabled.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamButtonText))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderTitle))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderDetail))]
    [NotifyPropertyChangedFor(nameof(IsDeviceSetupLockedByRun))]
    [NotifyPropertyChangedFor(nameof(ShowAddDevice))]
    [NotifyPropertyChangedFor(nameof(ShowBoardSelector))]
    [NotifyCanExecuteChangedFor(nameof(StreamToggleCommand))]
    private bool _isStartingStream;

    /// <summary>
    /// True while a stream restart waits for a channel change that Core parked (#898, review of
    /// PR #913). The restart starts the stream when the change goes out, so Start waits too: a
    /// start before then would stream the old set.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamButtonText))]
    [NotifyPropertyChangedFor(nameof(IsDeviceSetupLockedByRun))]
    [NotifyPropertyChangedFor(nameof(ShowAddDevice))]
    [NotifyPropertyChangedFor(nameof(ShowBoardSelector))]
    [NotifyCanExecuteChangedFor(nameof(StreamToggleCommand))]
    private bool _isWaitingForChannelChange;

    /// <summary>
    /// True while the connected device logs to its SD card, from a start on the phone (#628). The
    /// samples go to the card, not to the phone, so nothing is plotted or counted.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowChannelSelector))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderTitle))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderDetail))]
    [NotifyPropertyChangedFor(nameof(ShowRecordStyle))]
    [NotifyPropertyChangedFor(nameof(IsDeviceSetupLockedByRun))]
    [NotifyPropertyChangedFor(nameof(ShowAddDevice))]
    [NotifyPropertyChangedFor(nameof(ShowBoardSelector))]
    private bool _isLoggingToDevice;

    /// <summary>
    /// True when the connected device is in Log to Device mode (#628): Start makes the device log
    /// to its SD card instead of streaming to the phone. The device holds the mode, so a new
    /// connection starts in Stream to App.
    /// </summary>
    public bool IsLogToDeviceMode => _connected?.Mode == DeviceMode.LogToDevice;

    /// <summary>
    /// True while a run is on or starting: a stream, a log to the SD card, or a start that waits
    /// for the device. The Device sheet then refuses a logging-mode change, APPLY NETWORK SETTINGS
    /// and REBOOT, because each stops the device's stream or log, as the desktop drawer does
    /// (#536, #699).
    /// </summary>
    public bool IsDeviceSetupLockedByRun =>
        IsStreaming || IsStartingStream || IsWaitingForChannelChange || IsLoggingToDevice;

    /// <summary>
    /// The Device sheet (#628): device information, the logging mode, the network settings and
    /// REBOOT. Not null while the sheet is open.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDeviceSheetOpen))]
    private MobileDeviceSheetViewModel? _deviceSheet;

    /// <summary>True while the Device sheet covers the Live Graph tab.</summary>
    public bool IsDeviceSheetOpen => DeviceSheet != null;

    /// <summary>
    /// The user's choice to record the next stream into APP LOGS (#597). Read when the stream
    /// starts; the switch is in the pre-stream picker, so it cannot change during a stream. During
    /// a stream, REC on the plot starts and stops a recording (<see cref="ToggleRecordingCommand"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowRecordStyle))]
    private bool _recordStream;

    /// <summary>
    /// True while the running stream is being recorded into an app logging session.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowRecordStyle))]
    [NotifyPropertyChangedFor(nameof(ShowStopToChangeRateHint))]
    [NotifyPropertyChangedFor(nameof(ShowRecordingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowRecordToggle))]
    [NotifyPropertyChangedFor(nameof(RecordToggleName))]
    private bool _isRecording;

    // The recorder must be armed before starting the device, even if the device never delivers
    // a sample (#1059). Keep Stop available, but do not light REC until a usable sample arrives.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRecordingIndicator))]
    [NotifyPropertyChangedFor(nameof(ShowRecordToggle))]
    private bool _isWaitingForFirstSample;

    public bool ShowRecordingIndicator => IsStreaming && IsRecording && !IsWaitingForFirstSample;

    /// <summary>
    /// REC on the plot (#1144): during a stream, a tap starts a recording from that moment, and a
    /// tap during the recording ends it and keeps the stream. Hidden while a recording waits for
    /// its first sample, as the REC badge was (#1069): it must not say REC before a sample arrives.
    /// </summary>
    public bool ShowRecordToggle => IsStreaming && !(IsRecording && IsWaitingForFirstSample);

    /// <summary>The screen-reader name of REC, which says what a tap does.</summary>
    public string RecordToggleName => IsRecording ? "Stop recording, keep streaming" : "Start recording";

    /// <summary>
    /// True when REC started the recording during a stream (#1144). The stream did not start for
    /// the recording, so the stream button then says "Stop streaming": it stops the stream, and
    /// the recording with it. A recording that started with the stream keeps "Stop recording".
    /// </summary>
    private bool _recordingStartedDuringStream;

    /// <summary>
    /// How long the recording has run, as HH:mm:ss beside REC (#1144). It counts from the first
    /// sample of a recording that started with the stream, and from the tap of REC during a stream.
    /// Empty while REC is not lit.
    /// </summary>
    [ObservableProperty]
    private string _recordingElapsed = "";

    /// <summary>When <see cref="RecordingElapsed"/> started to count, on <see cref="RecordingClock"/>.</summary>
    private long? _recordingLitAt;

    /// <summary>
    /// The clock of <see cref="RecordingElapsed"/>. Monotonic. A seam only so that the tests can
    /// move time; nothing in the app assigns it.
    /// </summary>
    internal TimeProvider RecordingClock { get; set; } = TimeProvider.System;

    private Func<bool>? _hasPublishedSample;

    private const string StartsWhenChannelsAreOn = "Turning on the channels. Streaming starts when they are on.";
    private const string NoChannelSelected = "Select at least one input below or on the Channels tab.";
    public bool ShowChannelSelectionHint => ShowsDevice && Status == NoChannelSelected;

    /// <summary>
    /// Whether the status is under the Start button, as the answer to a tap on it, and not at the end
    /// of the page, one screen lower (#1387). During a stream only for the hint, because a landscape
    /// stream hides the end of the page.
    /// </summary>
    public bool ShowStatusUnderStart => ShowsDevice && (!IsStreaming || ShowChannelSelectionHint);

    // Digital inputs can also be enabled from Channels, without a change to an analog checkbox.
    internal void RefreshChannelSelectionHint()
    {
        if (!ShowChannelSelectionHint) { return; }
        var active = Boards.Any(board =>
            board.Device.DataChannels.Exists(channel => IsStreamedInput(channel) && channel.IsActive));
        if (active) { Status = ""; }
    }

    /// <summary>
    /// One line beside the rate picker while streaming, when the start lowered the rate the user
    /// set (#980): the device lowers its rate to what its enabled channels can sustain. Empty
    /// otherwise. Beside the picker, not in <see cref="Status"/>, because a landscape stream hides
    /// the status, and the picker still shows the rate that was asked for. It takes the place of
    /// the "Stop recording" hint, so the rate row does not grow: on a short landscape screen one
    /// more line took all the height of the traces (review of PR #1010).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStopToChangeRateHint))]
    private string _rateNotice = "";

    /// <summary>
    /// The "Stop recording to change the rate" hint beside the rate picker: while recording, unless
    /// <see cref="RateNotice"/> takes its place.
    /// </summary>
    public bool ShowStopToChangeRateHint => IsRecording && string.IsNullOrEmpty(RateNotice);

    /// <summary>
    /// What the last recording produced: the saved session, or why nothing was saved. Shown as a
    /// banner until the next stream starts, so the user knows where the data went.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecordingOutcome))]
    [NotifyPropertyChangedFor(nameof(RecordingOutcomeDetails))]
    [NotifyPropertyChangedFor(nameof(CanTapRecordingOutcome))]
    [NotifyPropertyChangedFor(nameof(RecordingOutcomeTapHelp))]
    private string _recordingOutcome = "";

    /// <summary>
    /// True when the last recording's samples are confirmed in SQLite, so APP LOGS lists it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRecordingSuccess))]
    [NotifyPropertyChangedFor(nameof(ShowRecordingWarning))]
    [NotifyPropertyChangedFor(nameof(CanTapRecordingOutcome))]
    [NotifyPropertyChangedFor(nameof(RecordingOutcomeTapHelp))]
    private bool _recordingSaved;

    /// <summary>
    /// True when the user did not stop the last recording, for example when the connection was lost
    /// (#1283). Its samples can be saved, but its banner must not look like a success.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRecordingSuccess))]
    [NotifyPropertyChangedFor(nameof(ShowRecordingWarning))]
    private bool _recordingEndedEarly;

    /// <summary>
    /// True from the stop of a recording until its samples are confirmed in SQLite (or the wait
    /// for them gives up).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRecordingWarning))]
    private bool _isSavingRecording;

    public bool HasRecordingOutcome => RecordingOutcome.Length > 0;

    /// <summary>
    /// The banner's close button (#984). The banner otherwise stays until the next stream starts,
    /// above an empty plot card after a disconnect.
    /// </summary>
    /// <remarks>
    /// Not while the save is confirmed: the result replaces "Saving the recording…" a moment later,
    /// and would bring a closed banner back. The banner hides its X then; the landscape pill, which
    /// is the whole button, is a tap that does nothing.
    /// </remarks>
    [RelayCommand]
    private void DismissRecordingOutcome()
    {
        if (!IsSavingRecording) { RecordingOutcome = ""; }
    }

    /// <summary>The banner's green state: the user stopped the recording, and it is saved.</summary>
    public bool ShowRecordingSuccess => RecordingSaved && !RecordingEndedEarly;

    /// <summary>The banner's amber state: nothing is confirmed saved, or the recording ended early.</summary>
    public bool ShowRecordingWarning => !ShowRecordingSuccess && !IsSavingRecording;

    /// <summary>
    /// The stream button's label, which says whether the tap records: the user must never think
    /// a stream is being kept when it is not (#597).
    /// </summary>
    public string StreamButtonText => IsStartingStream || IsWaitingForChannelChange ? "Starting…"
        : IsLoggingToDevice ? "Stop logging to device"
        : IsStreaming ? (IsRecording && !_recordingStartedDuringStream ? "Stop recording" : "Stop streaming")
        : IsLogToDeviceMode ? "Start logging to device"
        : (RecordStream ? "Start recording" : "Start streaming");

    /// <summary>The stream button waits while the device starts (#887).</summary>
    /// <remarks>It waits for another device that connects too: that device would not be in the stream.</remarks>
    private bool CanToggleStream() => !IsStartingStream && !IsWaitingForChannelChange && !IsAddingDevice
        && !(_connecting && IsConnected);

    /// <summary>
    /// The plot card's CAPS title when no stream is drawn: no device, idle, or waiting for the
    /// device. With no device it says so, as the desktop Live Graph does (#1217), or it gives the
    /// state of the scan (#1270).
    /// </summary>
    public string PlotPlaceholderTitle => IsStartingStream
        ? (IsLogToDeviceMode ? "STARTING THE LOG" : "STARTING THE STREAM")
        : IsLoggingToDevice ? "LOGGING TO THE DEVICE"
        : ShowsDevice ? "NO CHANNELS STREAMING"
        : IsScanning ? "LOOKING FOR DEVICES"
        : ScanFoundNothing ? "NO DEVICE FOUND"
        : IsFirstUse ? "CONNECT A NEW NYQUIST"
        : IsAddingDevice ? "ADD A DEVICE"
        : "NO DEVICE CONNECTED";

    /// <summary>The plot card's icon.</summary>
    public string PlotPlaceholderIcon => IsScanning ? "mdi-wifi" : "mdi-chart-line-variant";

    /// <summary>The plot card's second line, under <see cref="PlotPlaceholderTitle"/>.</summary>
    public string PlotPlaceholderDetail => IsStartingStream
        ? (IsLogToDeviceMode
            ? "Waiting for the device to start the log."
            : "Waiting for the device. Live data shows here when it starts.")
        : IsLoggingToDevice ? LoggingToDeviceDetail
        : IsLogToDeviceMode ? "Log to device is on: the samples go to the device's SD card, not to this screen."
        : !IsConnected && Status == _lostConnectionStatus ? _lostConnectionHint
        : ShowsDevice ? "Select your inputs and start streaming to see live data."
        : Devices.Count > 0 ? "Tap your device in the list to connect."
        : IsScanning ? $"This takes up to {Discovery.WifiSweepLimit.TotalSeconds:0} seconds."
        : NoDevicePlotDetail;

    /// <summary>The plot card's body with no device: it names the button above the card (#1217).</summary>
    internal const string NoDevicePlotDetail = "Tap Scan for devices to connect a DAQiFi device and see live data.";

    /// <summary>What the plot card says while the device logs to its SD card (#628).</summary>
    internal const string LoggingToDeviceDetail =
        "The device writes every sample to its SD card. Stop the log, then download it from Logged Data, DAQiFi SD CARD.";

    /// <summary>
    /// The stream button turns record-red when the tap starts a recording, and while one runs.
    /// </summary>
    public bool ShowRecordStyle => IsLoggingToDevice || IsLogToDeviceMode || (IsStreaming ? IsRecording : RecordStream);

    /// <summary>
    /// Opens and closes the app logging session a recorded stream writes to. A seam only because
    /// the test project has no app host for <c>LoggingManager.Instance</c>; nothing in the app
    /// assigns it.
    /// </summary>
    internal IMobileStreamRecorder Recorder = new LoggingManagerStreamRecorder();

    // Middle-pane visibility (mutually exclusive by state): scan-result device
    // list before connecting, channel + rate selector once connected, live plot
    // while streaming.
    public bool ShowDeviceList => !ShowsDevice && !IsStreaming;
    public bool ShowChannelSelector => ShowsDevice && !IsStreaming && !IsLoggingToDevice;

    // Rolling per-channel buffers the LivePlot renders. Each one is drawn in its
    // channel's OWN colour — see SeriesColorArgb.
    public ObservableCollection<ChannelSeries> Series { get; } = [];

    /// <summary>The spectrum, which can show in place of the live trace (docs/signal-lab.md).</summary>
    public SignalLabViewModel SignalLab { get; } =
        new(new SignalLabEngine(), store: SignalLabSettingsStore.CreateDefault()) { IsOpen = false };

    /// <summary>
    /// The time between two samples of the stream, in seconds: the sample period of the plot's
    /// gap rule (#799). It comes from the rate the device streams at, not from the picker. The
    /// start can lower the rate to what the enabled channels can sustain (#980), and the picker
    /// keeps the rate that was asked for. With 22000 Hz asked and 3518 Hz streamed, the gap rule
    /// found a gap between every two samples, and the plot drew no trace (#1024).
    /// </summary>
    /// <remarks>
    /// With several devices it is the period of the slowest one, so that its trace has no false gaps.
    /// </remarks>
    public double PlotPointPeriod => 1.0 / Math.Max(1, RunningBoards
        .Select(board => board.Device.RunningStreamingFrequency)
        .DefaultIfEmpty(_connected?.RunningStreamingFrequency ?? SampleRate)
        .Min());

    /// <summary>
    /// The seconds of data the live plot holds (#799). Every sample is plotted now, so the series
    /// capacity follows the rate: 3,000 points at 100 Hz, the same 30 s window the 20 Hz poll gave
    /// with 600 points.
    /// </summary>
    private const int PlotWindowSeconds = 30;

    /// <summary>
    /// The most points one series holds, so 16 channels at 1 kHz do not hold 480,000 points. At
    /// 1 kHz the window is then 15 s. The plot draws at most two points per 2 px column
    /// (LivePlot.Decimate), so this limits the copy, not the stroke.
    /// </summary>
    private const int MaximumPlotPoints = 15_000;

    // Channels whose samples are being counted. REFERENCE identity, not AbstractChannel.Equals
    // — that compares the input, so a replacement instance for the same channel would look like
    // one already subscribed and its samples would never be counted. Guarded by its own lock:
    // the teardown paths can be reached from a device property-change raised off the UI thread,
    // while the render poll re-arms from the UI thread.
    private readonly Dictionary<IChannel, BoardRun> _countedChannels = new(ReferenceEqualityComparer.Instance);
    // The value is the part of its device in the run, which has the handlers.
    // One generation per stream, and one handler delegate per device closed over it. Unsubscribing cannot
    // stop a SampleReceived invocation that has already read the channel's delegate field, so
    // a callback from the previous stream can still be in flight while the next stream resets the
    // total to zero — and would then credit its sample to the new stream. Checking the generation
    // is how such a callback recognises that it is stale. Both fields are guarded by
    // _countedChannels; the generation is also read unlocked from the receive thread.
    private int _countingGeneration;
    private long _totalSamples;

    /// <summary>
    /// Samples acquired since streaming started, summed over every streamed channel.
    /// </summary>
    /// <remarks>
    /// Counted at the source — <see cref="IChannel.SampleReceived"/>, which fires once per
    /// channel per parsed streaming frame on the Core receive thread — so this is the number of
    /// samples the device actually delivered.
    /// <para>
    /// That includes the samples a scale expression drops, which the logging path's
    /// <see cref="IChannel.OnChannelUpdated"/> never sees. This count is also the watchdog's proof
    /// that the connection is alive, and an expression with no valid result (<c>x / 0</c>) must
    /// not make a device that is still sending data look dead (#540).
    /// </para>
    /// <para>
    /// It used to be incremented inside <see cref="PollActiveSamples"/>, which can only ever
    /// observe the LATEST value per channel per render tick. That capped it at 20 samples per
    /// channel per second whatever the device was streaming at: at 16 channels / 100 Hz it
    /// reported about a fifth of the samples acquired, on a screen that calls them samples
    /// (#120). The plot is still fed from the poll — that decimation is a rendering concern,
    /// tracked with the rest of the render-path work in #122 — but the count no longer inherits
    /// the render rate.
    /// </para>
    /// </remarks>
    public long TotalSamples => Interlocked.Read(ref _totalSamples);

    /// <summary>
    /// The colour <paramref name="channel"/> is already drawn in everywhere else, as the 0xAARRGGBB
    /// <see cref="ChannelSeries.ColorArgb"/> the live plot takes.
    /// </summary>
    /// <remarks>
    /// A channel is given its colour once, at construction
    /// (<c>ChannelColorManager.ColorFor</c>), and every other surface shows that one: the mobile
    /// Channels tab and the desktop panes bind <c>ChannelColorBrush</c>, and the session viewer
    /// replays what <c>DataSample</c> persisted from the same brush. The live plot used to index a
    /// private palette by the channel's position in the SELECTION instead, so a channel was one
    /// colour while streaming and another everywhere else, changed colour when an earlier channel
    /// was deselected, and repeated a colour past the 8th channel — on a plot where the colour is
    /// the only thing identifying the trace (#433).
    /// <para>
    /// Grey for a brush with no single colour — the same fallback the stored-colour path uses
    /// (<c>ChannelSeriesColor.FALLBACK_CHANNEL_COLOR</c>), so an unreadable colour looks the same
    /// live as it does on replay.
    /// </para>
    /// </remarks>
    internal static uint SeriesColorArgb(IChannel channel) =>
        channel.ChannelColorBrush is ISolidColorBrush solid
            ? solid.Color.ToUInt32()
            : Colors.Gray.ToUInt32();

    // The connected device's analog inputs, for the "Channels to stream" picker. Each one shows and
    // changes the channel's IsActive, the set the Channels tab shows and Start streams (#838).
    public ObservableCollection<ChannelToggle> Channels { get; } = [];

    // Shared sample rate (Hz) for every enabled channel; DAQiFi streams all
    // enabled channels at one rate. Starts at the desktop default (#770), which
    // must stay one of AvailableRates or the picker shows no selection.
    private static readonly int[] StandardRates = [10, 50, 100, 200, 500, 1000];

    /// <summary>
    /// The rates the picker offers: <see cref="StandardRates"/>, plus the requested rate when a
    /// profile set one that is not standard (for example 250 Hz), so the picker shows the exact rate
    /// the next start uses (#770).
    /// </summary>
    public ObservableCollection<int> AvailableRates { get; } = new(StandardRates);

    [ObservableProperty]
    private int _sampleRate = AbstractStreamingDevice.DefaultStreamingFrequency;

    /// <summary>
    /// Set while the shell itself puts a rate on the picker (the remembered rate on connect, or a
    /// rate a profile put on the device), which is not a choice.
    /// </summary>
    private bool _applyingRememberedRate;

    /// <summary>
    /// The rate every start of this connection asks for. Set by the connect (the remembered rate,
    /// or else the picker rate), by a pick, and by a profile activation, whichever came last: the
    /// order is the default, then the remembered rate, then a profile, and a pick after a profile
    /// is the newer choice (#770). The picker cannot always show it, because it offers only a few
    /// rates.
    /// </summary>
    /// <remarks>
    /// While no stream runs, the shell keeps the device rate equal to this value. A profile
    /// activation writes the device rate directly, and a change is how the shell sees it; with the
    /// two kept equal, a profile at the rate the device already holds raises no change and needs
    /// none, because this value is already that rate.
    /// </remarks>
    private int _requestedRate
    {
        get => BoardOf(_connected)?.RequestedRate ?? _lastRequestedRate;
        set
        {
            _lastRequestedRate = value;
            if (BoardOf(_connected) is { } board) { board.RequestedRate = value; }
        }
    }

    private int _lastRequestedRate = AbstractStreamingDevice.DefaultStreamingFrequency;

    /// <summary>
    /// Set while the shell itself writes the device rate: the connect, a pick, the start (during
    /// which the device can also hold the rate under its advertised ceiling) and the restore after
    /// a stream. None of these is a profile. The cap of the enabled channel set does not write it:
    /// the device runs a lowered copy, <see cref="AbstractStreamingDevice.RunningStreamingFrequency"/> (#1254).
    /// </summary>
    private bool _shellWritesDeviceRate;

    private DaqifiSettings? _streamingFrequencyMemory;

    /// <summary>
    /// Where the rate the user picks is remembered for the next connect (#770), as on the desktop,
    /// and the WiFi devices that connected last (#837). <see cref="DaqifiSettings.Instance"/>, resolved on first use because its constructor reads a
    /// file; a test sets its own.
    /// </summary>
    internal DaqifiSettings StreamingFrequencyMemory
    {
        get => _streamingFrequencyMemory ??= DaqifiSettings.Instance;
        set => _streamingFrequencyMemory = value;
    }

    private ChannelSetMemory? _channelSets;

    /// <summary>
    /// Where the channel set of each board is kept when it leaves, for its next connect in this run
    /// (#1200): the desktop's memory (#878), so a new shell after Back finds it too. A test sets its
    /// own.
    /// </summary>
    internal ChannelSetMemory ChannelSets
    {
        get => _channelSets ??= ConnectionManager.Instance.ChannelSets;
        set => _channelSets = value;
    }

    // A rate the user picks is the rate the next start asks for, and it is remembered for the
    // connected device and as the rate for a device with none remembered (#770). During a stream
    // that does not record, the pick restarts the stream at the new rate, because the device takes
    // the rate only when a stream starts (#876). A recording keeps one rate: the picker is disabled.
    partial void OnSampleRateChanged(int value)
    {
        if (_applyingRememberedRate) { return; }
        if (IsStartingStream)
        {
            // The start already chose its rate, and both pickers are disabled or hidden then (#887).
            // A rate that arrives anyway is not applied: the picker goes back to the starting rate.
            var startingRate = _requestedRate;
            PostToUiThread(() => ShowRateOnPicker(startingRate));
            return;
        }
        var restart = IsStreaming && !IsRecording && _connected != null;
        if (restart)
        {
            AppLogger.Instance.AddBreadcrumb("ui", $"Picked {value} Hz while streaming — restarting the stream");
            if (!TryStopStreamForChange("The rate did not change")) { return; }
        }

        _requestedRate = value;
        StreamingFrequencyMemory.RememberStreamingFrequency(_connected?.DeviceSerialNo, value);
        if (_connected is not { } device) { return; }
        if (!IsStreaming)
        {
            WriteDeviceRate(device, value);
        }
        if (restart)
        {
            RestartStreamAsPreview();
        }
    }

    /// <summary>
    /// Stops the stream so that a new rate (#876), or a channel or profile change (#898), can start
    /// it again. True when the device stopped. <paramref name="notChanged"/> starts the status line
    /// when it did not.
    /// </summary>
    /// <remarks>
    /// <see cref="StopStream"/> ends the stream in the app even when the device refuses, because a
    /// user Stop must always end it. A change must not: a device that still streams ignores the
    /// next start and refuses a channel change, and the app would then report a rate or channels
    /// the device does not have (review of #883). So a refused stop keeps the stream, the sample
    /// count and the old rate, puts the old rate back on the picker, and says why.
    /// </remarks>
    private bool TryStopStreamForChange(string notChanged)
    {
        string? failure = null;
        var running = RunningBoards.ToList();
        foreach (var device in running.Select(board => board.Device))
        {
            string? refusal = null;
            try { device.StopStreaming(); }
            catch (Exception ex) { refusal = ReportFailure($"{notChanged}: the stream stop failed", ex); }
            if (refusal == null && device.IsStreaming) { refusal = "The device is still streaming. Try again."; }
            failure ??= refusal;
        }

        if (failure == null)
        {
            StopStream();
            return true;
        }

        // A device that did stop leaves the run. The stream goes on with those that still send, so that the
        // app shows and watches them, and Stop can end them. The next start takes all of them again.
        var stopped = running.Where(board => !board.Device.IsStreaming).ToList();
        if (stopped.Count == running.Count) { StopStream(); }
        else { stopped.ForEach(LeaveRun); }
        var ended = stopped.Count > 0 ? $" {string.Join(" and ", stopped.Select(board => board.Name))} stopped." : "";

        AppLogger.Instance.AddBreadcrumb(
            "streaming", $"{notChanged}: the stream did not stop", BreadcrumbLevel.Warning);
        var stream = running.Count > 1
            ? $"the stream of {string.Join(" and ", running.Except(stopped).Select(board => board.Name))}"
            : "the stream";
        Status = stopped.Count == running.Count
            ? $"{notChanged}. {failure} The stream stopped."
            : $"{notChanged}, because {stream} did not stop. {failure}{ended}";
        var runningRate = _requestedRate;
        PostToUiThread(() => ShowRateOnPicker(runningRate));
        return false;
    }

    /// <summary>
    /// A stream with no recording is the phone's live preview: the Channels and Profiles tabs change
    /// it through <see cref="RestartPreview"/> (#898). A recording keeps one channel set, so the
    /// tabs stay locked then (<see cref="Daqifi.Desktop.Logger.LoggingManager.Active"/>).
    /// </summary>
    bool IChannelSelectionHost.IsPreviewRunning => IsStreaming && !IsRecording && !IsStartingStream && _connected != null;

    /// <summary>
    /// A stream with no recording is starting (#1168). A channel tap restarts the preview, so the
    /// Channels tab keeps the taps it gets now and restarts once more when the start ends. A start
    /// in Log to Device mode starts an SD log, which keeps one channel set, as a recording does.
    /// </summary>
    bool IChannelSelectionHost.IsStartingPreview => IsStartingStream && !IsRecording && !IsLogToDeviceMode && _connected != null;

    /// <summary>
    /// A channel tap or a profile during a stream with no recording (#898). The device refuses a
    /// channel change while it streams, and takes a rate only when a stream starts, so the change
    /// stops the stream, is applied, and starts the stream again, as a rate pick does (#876) and as
    /// the desktop does in a live preview (#859). The start streams the inputs that are active then,
    /// at the requested rate, which a profile sets through <see cref="OnDeviceRateChangedElsewhere"/>.
    /// </summary>
    /// <remarks>
    /// A refused stop does not apply the change and says why. A change that leaves no input active
    /// leaves the stream stopped, and the start says to select a channel. The next change that turns
    /// an input on starts the stream again (#1340).
    /// <para>
    /// Core can park the change behind another operation (a DEVICE LOGS listing that the stop
    /// starts, #780) and record it only when it goes out. The start then waits for it, so it streams
    /// the new set and not the old one (review of PR #913).
    /// </para>
    /// </remarks>
    public void RestartPreview(Action applyChange)
    {
        IChannelSelectionHost host = this;
        if (!host.IsPreviewRunning && !host.IsPreviewWaitingForInput) { return; }

        // A stream that waits for an input is already stopped.
        if (host.IsPreviewRunning)
        {
            AppLogger.Instance.AddBreadcrumb("ui", "Changed the channels while streaming — restarting the stream");
            if (!TryStopStreamForChange("The channels did not change")) { return; }
        }

        applyChange();
        if (WhenChannelChangesSentAsync().IsCompleted)
        {
            RestartStreamAsPreview();
            return;
        }

        var generation = ++_channelChangeWaitGeneration;
        IsWaitingForChannelChange = true;
        Status = "Waiting for the device to take the channel change. Streaming starts when it does.";
        _ = StartWhenChannelChangesSentAsync(generation);
    }

    /// <summary>
    /// A channel change stopped the stream because it left no input (#1340). Start, Stop, a pick on
    /// Live Graph, a disconnect and another device clear it.
    /// </summary>
    private bool _previewWaitsForInput;

    /// <summary>Not in Log to Device mode: a start would then log to the SD card.</summary>
    bool IChannelSelectionHost.IsPreviewWaitingForInput =>
        _previewWaitsForInput && _connected != null && !IsLogToDeviceMode;

    /// <summary>
    /// Which restart owns <see cref="IsWaitingForChannelChange"/>. A disconnect or another device
    /// ends the wait, and a newer restart takes it over, so an older wait that ends late changes
    /// nothing (third review of PR #913).
    /// </summary>
    private int _channelChangeWaitGeneration;

    /// <summary>
    /// Ends the wait for a parked channel change, and for an input: the device it was for is gone or
    /// replaced.
    /// </summary>
    private void CancelChannelChangeWait()
    {
        _previewWaitsForInput = false;
        _channelChangeWaitGeneration++;
        IsWaitingForChannelChange = false;
    }

    /// <summary>A profile and the Channels tab can change the channels of each connected device.</summary>
    private Task WhenChannelChangesSentAsync()
    {
        var waits = Boards.Select(board => board.Device.WhenChannelChangesSentAsync()).ToList();
        return waits is [var only] ? only : Task.WhenAll(waits);
    }

    /// <summary>
    /// Starts the stream once every channel change Core parked has gone out. A change made while
    /// it waits is waited for too. Start is disabled until then (<see cref="IsWaitingForChannelChange"/>).
    /// Nothing starts when the device went away or a stream runs.
    /// </summary>
    private async Task StartWhenChannelChangesSentAsync(int generation)
    {
        Task sent;
        while (!(sent = WhenChannelChangesSentAsync()).IsCompleted)
        {
            await sent.ConfigureAwait(false);
        }

        PostToUiThread(() =>
        {
            if (generation != _channelChangeWaitGeneration) { return; }
            IsWaitingForChannelChange = false;
            if (!IsStreaming && !IsStartingStream) { RestartStreamAsPreview(); }
        });
    }

    /// <summary>
    /// The Channels tab's stop ends the recording and keeps the stream, as REC does (#1144): the
    /// tab then takes a change as a preview restart. It also ends a phone-started SD log, which
    /// locks the tab too (#628).
    /// </summary>
    void IChannelSelectionHost.StopRecording()
    {
        if (IsLoggingToDevice && _connected is { } device) { StopDeviceLog(device); return; }
        if (IsRecording) { StopRecordingKeepStreaming(); }
    }

    /// <summary>
    /// Follows a rate that something other than the shell put on the connected device while no
    /// stream runs: a profile activated in the Profiles pane. Every start asks for that rate, and
    /// the picker shows it. It is not remembered as the user's choice.
    /// </summary>
    /// <remarks>
    /// The request is taken at once, on the thread of the change, so a start that follows cannot
    /// miss it. The picker is updated on the UI thread: the device rate can also change on Core's
    /// thread (a lower ceiling at hydration), and <see cref="AvailableRates"/> is bound.
    /// </remarks>
    private void OnDeviceRateChangedElsewhere(MobileConnectedBoard board)
    {
        if (_shellWritesDeviceRate || IsStreaming || IsLoggingToDevice) { return; }

        var hz = board.Device.StreamingFrequency;
        if (!ReferenceEquals(board.Device, _connected))
        {
            board.RequestedRate = hz;
            return;
        }

        _requestedRate = hz;
        PostToUiThread(() =>
        {
            if (_requestedRate == hz) { ShowRateOnPicker(hz); }
        });
    }

    /// <summary>
    /// Selects <paramref name="hz"/> on the picker as the shell, not as a pick. A rate that is not
    /// standard is added to <see cref="AvailableRates"/>, and an earlier one is removed, so the
    /// user can still choose any standard rate over it. Call on the UI thread.
    /// </summary>
    private void ShowRateOnPicker(int hz)
    {
        if (!AvailableRates.Contains(hz))
        {
            var index = 0;
            while (index < AvailableRates.Count && AvailableRates[index] < hz) { index++; }
            AvailableRates.Insert(index, hz);
        }

        // Selected before an old extra is removed, so the picker never loses its selection.
        _applyingRememberedRate = true;
        try
        {
            SampleRate = hz;
        }
        finally
        {
            _applyingRememberedRate = false;
        }

        foreach (var extra in AvailableRates.Where(rate => rate != hz && !StandardRates.Contains(rate)).ToList())
        {
            AvailableRates.Remove(extra);
        }
    }

    /// <summary>Writes the device rate as the shell, so the change is not taken for a profile.</summary>
    private void WriteDeviceRate(AbstractStreamingDevice device, int hz)
    {
        _shellWritesDeviceRate = true;
        try
        {
            device.StreamingFrequency = hz;
        }
        finally
        {
            _shellWritesDeviceRate = false;
        }
    }

    /// <summary>
    /// Puts the rate the user last chose for <paramref name="device"/> (or else for any device) on
    /// the device before it is listed (#770). The order on every transport, and on the desktop, is
    /// the remembered rate, then the listing, then a profile that applies when the device is
    /// listed. The Android USB connector lists the device itself, so it puts the remembered rate on
    /// first, through the same <see cref="ConnectionManager.ApplyRememberedStreamingFrequency"/>,
    /// and a device that arrives here already listed is left as it is.
    /// </summary>
    private void ApplyRememberedRateBeforeListing(AbstractStreamingDevice device)
    {
        if (ConnectionManager.Instance.ConnectedDevices.Contains(device)) { return; }

        _shellWritesDeviceRate = true;
        try
        {
            ConnectionManager.ApplyRememberedStreamingFrequency(device, StreamingFrequencyMemory);
        }
        finally
        {
            _shellWritesDeviceRate = false;
        }
    }

    /// <summary>
    /// After the listing, the device holds the rate this connection starts at: the remembered rate
    /// (held to the device maximum), or a profile that applied when the device was listed, or else
    /// the default. It becomes the requested rate, and the picker shows it exactly.
    /// </summary>
    private void TakeRequestedRateFromDevice(AbstractStreamingDevice device)
    {
        _requestedRate = device.StreamingFrequency;
        ShowRateOnPicker(_requestedRate);
    }

    [RelayCommand]
    private void SelectAllChannels()
    {
        // One enable command for all of them, as the Profiles pane sends, not one per channel.
        OnChannelPickedByHand();
        var inactive = Channels.Where(c => !c.IsSelected).Select(c => c.Channel).ToList();
        if (_connected is { } device && inactive.Count > 0) { device.AddChannels(inactive); }
        AppLogger.Instance.AddBreadcrumb("ui", $"Tapped Select all — {Channels.Count} channel(s)");
    }

    [RelayCommand]
    private void SelectNoChannels()
    {
        OnChannelPickedByHand();
        foreach (var c in Channels.Where(c => c.IsSelected).ToList()) { c.IsSelected = false; }
        AppLogger.Instance.AddBreadcrumb("ui", "Tapped Select none");
    }

    /// <summary>Empties the picker and detaches each entry from its channel.</summary>
    private void ClearChannelToggles()
    {
        foreach (var toggle in Channels)
        {
            toggle.PropertyChanged -= OnChannelToggleChanged;
            toggle.Dispose();
        }
        Channels.Clear();
    }

    [RelayCommand]
    private void Scan()
    {
        if (IsScanning)
        {
            AppLogger.Instance.AddBreadcrumb("ui", "Tapped Scan again — stopping discovery");
            StopScan();
            return;
        }
        ScanFoundNothing = false;
        _scanOwnsStatus = !_connecting;
        ReportScanStatus(ScanningStatus);
        IsScanning = true;
        AppLogger.Instance.AddBreadcrumb("ui", "Tapped Scan — discovery started (UDP 30303)");
        Discovery.Start(StreamingFrequencyMemory.RecentWifiDevices);
    }

    /// <summary>The sweep ended by itself: at its time limit, or on a fault with this reason.</summary>
    private void OnSweepEnded(string? failure)
    {
        IsScanning = false;
        if (failure != null)
        {
            ReportScanStatus($"Scan failed. {failure}");
            return;
        }
        ScanFoundNothing = Devices.Count == 0;
        ReportScanStatus(ScanFoundNothing
            ? NoDeviceFoundStatus
            : $"Scan finished — {CountOf(Devices.Count, "device")} found — tap one to connect.");
        AppLogger.Instance.AddBreadcrumb(
            "discovery", $"Discovery reached its time limit — {Devices.Count} device(s) found");
    }

    /// <summary>Ends the sweep. The caller says why in <see cref="Status"/>.</summary>
    private void EndScanSweep()
    {
        IsScanning = false;
        Discovery.End();
    }

    /// <summary>
    /// The app went to the background (#591): end a running sweep, which releases the multicast
    /// lock on Android. Nobody can see its result there, and Android gives no later signal before
    /// it stops a background app. The status says why when the user comes back.
    /// </summary>
    internal void StopScanForBackground()
    {
        if (!IsScanning) { return; }
        EndScanSweep();
        ReportScanStatus(Devices.Count == 0
            ? "Scan stopped — the app went to the background. Tap Scan to search again."
            : $"Scan stopped — the app went to the background. {CountOf(Devices.Count, "device")} found — tap one to connect.");
        AppLogger.Instance.AddBreadcrumb(
            "discovery", $"Discovery stopped — app in background, {Devices.Count} device(s) found");
    }

    private void StopScan()
    {
        EndScanSweep();
        ReportScanStatus(Devices.Count == 0
            ? "Scan stopped — no devices found."
            : $"Scan stopped — {CountOf(Devices.Count, "device")}.");
        AppLogger.Instance.AddBreadcrumb("discovery", $"Discovery stopped — {Devices.Count} device(s) found");
    }

    /// <summary>"1 device", "2 devices" — status text without "(s)" (#867).</summary>
    internal static string CountOf(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    // Discovery keeps updating the list after a failed connect (#359). Only a fresh scan
    // can take the status line back from the connection attempt or its result (#1087).
    private void ReportScanStatus(string message)
    {
        if (_scanOwnsStatus) { Status = message; }
    }

    internal bool CanConnect => !_disposed && !_connecting && !ShowsDevice;

    partial void OnIsConnectedChanged(bool value)
    {
        ScanFoundNothing = false;
        NotifyConnectCommands();
    }

    private void NotifyConnectCommands()
    {
        ManualConnectCommand.NotifyCanExecuteChanged();
        ConnectUsbCommand.NotifyCanExecuteChanged();
        TryDemoCommand.NotifyCanExecuteChanged();
        StreamToggleCommand.NotifyCanExecuteChanged();
        foreach (var item in Devices) { item.ConnectCommand.NotifyCanExecuteChanged(); }
    }

    // The UI thread enters here before the first await, including the wait for a previous
    // close. AsyncRelayCommand only gates its own button and ExecuteAsync can bypass
    // CanExecute. Starting two opens lets a slow result replace a recording device (#1088).
    private async Task RunConnectAsync(Func<Task> connect)
    {
        if (!CanConnect) { return; }
        _connecting = true;
        _scanOwnsStatus = false;
        try
        {
            NotifyConnectCommands();
            await connect();
        }
        catch (OperationCanceledException)
        {
            Status = "Connection cancelled.";
        }
        finally
        {
            _connecting = false;
            NotifyConnectCommands();
        }
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task ManualConnect() => RunConnectAsync(ConnectByIpAsync);

    private Task ConnectByIpAsync()
    {
        // TryParse also accepts shorthand and octal IPv4 (#1051). Require the dotted
        // decimal form for IPv4, while allowing equivalent spellings of IPv6.
        var address = ManualIp.Trim();
        if (!IPAddress.TryParse(address, out var ip) ||
            (ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() != address))
        {
            Status = "Enter an IP address such as 192.168.1.234, without leading zeros.";
            return Task.CompletedTask;
        }
        if (!int.TryParse(ManualPort.Trim(), out var port) || port < 1 || port > 65535)
        {
            Status = $"'{ManualPort}' is not a valid TCP port.";
            return Task.CompletedTask;
        }
        return ConnectCoreAsync(
            $"{ip}:{port}",
            ip.ToString(),
            () => new DaqifiStreamingDevice(ip, port, $"DAQiFi @ {ip}"),
            "Tap Connect to reconnect.");
    }

    /// <summary>
    /// Connects the <see cref="DemoBoard"/>, for a person with no board, and starts the stream, as on the desktop.
    /// It records nothing until the user taps REC.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task TryDemo() => RunConnectAsync(async () =>
    {
        await ConnectCoreAsync(DemoBoard.Name, DemoBoard.Name, DemoBoard.CreateDevice, "Tap Try the demo to start it again.");
        // Beside a real device it is one more device, and the user starts the stream.
        if (_connected is DemoDevice && !HasSeveralBoards && !IsStreaming && !IsLogToDeviceMode) { RestartStreamAsPreview(); }
    });

    // USB (OTG) connect. The button shows only on a platform that registered a USB-host
    // connector (Android). See docs/usb-on-android.md.
    //
    // A get-only read of a mutable static is a one-shot value to a one-way binding: Avalonia
    // reads it when the DataContext is assigned and never again unless PropertyChanged names
    // it. That is how #460 hid this button for three months — the Android head registered its
    // connector from MainActivity.OnCreate, 171 ms after Avalonia 12 had already built the view
    // tree from Application.OnCreate, so IsVisible latched false and attaching to the visual
    // tree did not re-read it. OnUsbAvailabilityChanged below is the half of the fix that makes
    // the registration's timing stop mattering.
    public bool IsUsbAvailable => MobileUsbConnector.IsAvailable;

    private void OnUsbAvailabilityChanged(object? sender, EventArgs e) =>
        OnPropertyChanged(nameof(IsUsbAvailable));

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task ConnectUsb() => RunConnectAsync(ConnectUsbAsync);

    private async Task ConnectUsbAsync()
    {
        if (BoardAt(UsbEndpoint) is { } connected)
        {
            Status = AlreadyConnected(connected);
            return;
        }

        Status = "Connecting via USB…";
        AppLogger.Instance.AddBreadcrumb("ui", "Tapped Connect via USB");
        await WaitForPendingReleaseAsync(UsbEndpoint);
        // The view went away during the wait (#763): open nothing for a shell nobody can see.
        if (_disposed) { return; }
        var result = await MobileUsbConnector.ConnectAsync(AskToTakeOverAsync);
        if (result.Device != null)
        {
            // The connector already connected + registered the USB device; adopt it
            // as the shell's active device so the Stream tab drives it (pick channels,
            // stream, plot) exactly like a WiFi device.
            _reconnectHint = "Tap Connect via USB to reconnect.";
            AdoptConnectedDevice(result.Device);
        }
        else
        {
            Status = result.Message;
        }
    }

    /// <summary>
    /// The question before a connect takes over a board that is in use. The main view shows it over
    /// each tab, because the user can change the tab while a connect runs.
    /// </summary>
    public ConfirmOverlayViewModel TakeOverQuestionOverlay { get; } = new();

    private Task<bool> AskToTakeOverAsync(TakeOverQuestion question, CancellationToken linkLost) =>
        TakeOverQuestion.AskOnUiThreadAsync(action => PostToUiThread(action), async () =>
        {
            if (_disposed || linkLost.IsCancellationRequested) { return false; }

            await using var close = linkLost.Register(() => PostToUiThread(TakeOverQuestionOverlay.Cancel));
            return await TakeOverQuestionOverlay.ShowAsync(
                TakeOverQuestion.Title, question.Text, "TAKE OVER", isDestructive: true);
        });

    internal Task ConnectAsync(MobileDeviceItem item) =>
        RunConnectAsync(() => ConnectCoreAsync(
            $"{item.Name} ({item.Ip})",
            item.Ip,
            () => new DaqifiStreamingDevice(item.Device),
            ScanToReconnect));

    internal void RejectStaleTarget(string endpoint, int port, WifiIdentityException mismatch)
    {
        Discovery.Reject(endpoint, port, mismatch.Expected);
        Status = $"{mismatch.Message} Scan again and select your device.";
    }

    /// <summary>For the device of each WiFi connect. See <see cref="Daqifi.Desktop.Device.AbstractStreamingDevice.ChannelPopulationTimeout"/>.</summary>
    internal TimeSpan? ChannelPopulationTimeout { get; set; }

    private async Task ConnectCoreAsync(
        string label, string endpoint, Func<DaqifiStreamingDevice> factory, string reconnectHint)
    {
        if (BoardAt(endpoint) is { } connected)
        {
            Status = AlreadyConnected(connected);
            return;
        }

        Status = $"Connecting to {label}…";
        AppLogger.Instance.AddBreadcrumb("ui", $"Tapped Connect — {label}");
        await WaitForPendingReleaseAsync(endpoint);
        // The view went away during the wait (#763): open nothing for a shell nobody can see.
        if (_disposed) { return; }
        try
        {
            // Do NOT tear down the current connection before the new one succeeds:
            // a failed attempt (e.g. a wrong manual IP) would otherwise leave the
            // previous device disconnected-but-still-adopted and IsConnected lying
            // true (adversarial audit). AdoptConnectedDevice replaces + unregisters
            // the previous device only on success; on failure the current connection
            // is left intact.
            var device = factory();
            device.ChannelPopulationTimeout = ChannelPopulationTimeout;
            device.AskToTakeOver = AskToTakeOverAsync;
            var ok = await Task.Run(device.Connect);
            if (ok)
            {
                _reconnectHint = reconnectHint;
                AdoptConnectedDevice(device);
            }
            else if (device.WasTakeOverDeclined)
            {
                Status = "Connection cancelled.";
            }
            else if (device.LastConnectError is BoardNotTakenException notTaken)
            {
                Status = $"Could not connect to {label}. {notTaken.Message}";
            }
            else if (device.LastConnectError is WifiIdentityException mismatch)
            {
                RejectStaleTarget(endpoint, device.Port, mismatch);
            }
            else if (WifiNoAnswer.IsConnectFailure(device))
            {
                // The board took the connection, so the network is good: only switching it off
                // and on helps (#1262).
                AppLogger.Instance.AddBreadcrumb(
                    "device", $"Connect to {label}: accepted, no answer", BreadcrumbLevel.Warning);
                Status = $"Could not connect to {label}. {WifiNoAnswer.Problem} {WifiNoAnswer.Recovery}";
            }
            else if (WifiNoAnswer.ClosedAtOnce(device))
            {
                // Another app holds the board's one connection, or its console stopped answering
                // (#1262). The network is good either way.
                AppLogger.Instance.AddBreadcrumb(
                    "device", $"Connect to {label}: accepted, closed at once", BreadcrumbLevel.Warning);
                Status = $"Could not connect to {label}. {WifiNoAnswer.ClosedRecovery}";
            }
            else if (WifiNoAnswer.AnsweredProblem(device.LastConnectError) is { } problem)
            {
                // The board replied over this network, so the network is good.
                AppLogger.Instance.AddBreadcrumb(
                    "device", $"Connect to {label}: answered, setup failed ({device.LastConnectError?.GetType().Name})",
                    BreadcrumbLevel.Warning);
                Status = $"Could not connect to {label}. {problem} {WifiNoAnswer.AnsweredRecovery}";
            }
            else
            {
                // The reason, not "see device log": the phone has no log screen, and DEVICE LOGS
                // lists the SD card (#593).
                var reason = MobileFailureText.DescribeConnectFailure(device.LastConnectError);
                var detail = device.LastConnectError is SocketException socket
                    ? $"SocketException {socket.SocketErrorCode}"
                    : device.LastConnectError?.GetType().Name ?? "no exception";
                AppLogger.Instance.AddBreadcrumb(
                    "device", $"Connect refused by {label}: {reason} ({detail})", BreadcrumbLevel.Warning);
                Status = $"Could not connect to {label} — {reason}. " +
                         "Make sure that both devices are on the same WiFi network.";
            }
        }
        catch (Exception ex)
        {
            ReportFailure($"Mobile: the connect to {label} threw", ex);
            Status = $"Could not connect to {label} — {MobileFailureText.DescribeConnectFailure(ex)}. " +
                     "Make sure that both devices are on the same WiFi network.";
        }
    }

    /// <summary>
    /// Logs <paramref name="ex"/> with its stack trace and returns <see cref="FailureText.Describe"/> for
    /// it (#1177). A known device or network condition is a warning; an exception that
    /// <see cref="FailureText.Describe"/> does not know is an error, which Sentry reports.
    /// </summary>
    private static string ReportFailure(string context, Exception ex)
    {
        var reason = FailureText.Describe(ex);
        if (reason == FailureText.Unexpected) { AppLogger.Instance.Error(ex, context); }
        else { AppLogger.Instance.Warning(ex, context); }
        return reason;
    }

    /// <summary>
    /// Adopt an ALREADY-CONNECTED device (WiFi or USB) as the shell's active device:
    /// replace any prior connection, publish it to ConnectionManager so the projected
    /// panes observe it, populate the per-channel picker, and flip to the connected
    /// state. Transport-agnostic — the caller ensures the device is connected.
    /// </summary>
    private void AdoptConnectedDevice(AbstractStreamingDevice device)
    {
        // A connect that completed after Dispose (review of PR #764). Back destroys the activity
        // while a WiFi or USB connect is still open; the shell that started it is gone, and a newer
        // shell has no handle on the device. Adopting it would leave the device registered and its
        // transport open, holding the board's one client slot with nothing on screen to free it.
        // Every connect route lands here, so this one check covers them all.
        if (_disposed)
        {
            AppLogger.Instance.AddBreadcrumb(
                "device", $"Connect completed after the shell closed; releasing {device.Name}");
            ReleaseDevice(device);
            return;
        }

        var adds = IsAddingDevice || _connecting;
        if (adds && SameBoard(device) is { } same)
        {
            // Over the other link, for example USB beside WiFi. Two streams of one board would fight.
            ReleaseDevice(device);
            Status = AlreadyConnected(same);
            return;
        }

        // A connect that got this far succeeded, and there is nothing left to discover: the
        // user has chosen a device. The sweep used to keep running for the rest of the session
        // (#359), and on Android it holds a WifiManager MulticastLock for as long as it does —
        // the lock that keeps WiFi power-save broadcast filtering OFF, on a battery-powered
        // phone, next to the FULL_HIGH_PERF WifiLock the streaming service takes. It also kept
        // broadcasting for a device the user had already picked, and left a button offering to
        // stop something nothing on screen said was running.
        //
        // Every connect route lands here — tapping a discovered device, Connect by IP, and USB
        // (OTG) — so this one place covers all three. A FAILED connect never reaches here, which
        // is deliberate: a user whose connect was refused still has a running sweep and a device
        // list to pick from again. Re-scanning stays one tap away either way.
        if (IsScanning)
        {
            AppLogger.Instance.AddBreadcrumb(
                "discovery", "Discovery stopped — a device is connected");
            EndScanSweep();
        }

        // Kept when the user adds a device (#761). Each connect in the app comes from there or from the
        // disconnected screen; anything else replaces what was connected.
        if (!adds)
        {
            foreach (var previous in Boards.Where(b => !ReferenceEquals(b.Device, device)).ToList())
            {
                RememberChannelSet(previous.Device);
                Boards.Remove(previous);
                ReleaseDevice(previous.Device);
            }
        }
        CancelChannelChangeWait();
        var board = BoardOf(device);
        if (board is null)
        {
            Boards.Add(board = new MobileConnectedBoard(this, device, _reconnectHint));
        }
        _connected = device;
        // Follow the device's own state instead of trusting the snapshot taken when streaming
        // started. Without this the shell keeps reporting a live stream after the socket dies,
        // because IsStreaming/Status below are set once and never revisited (#99).
        device.PropertyChanged -= OnConnectedDevicePropertyChanged;
        device.PropertyChanged += OnConnectedDevicePropertyChanged;
        // The remembered rate goes on before the device is listed, as on the desktop: listing it
        // is what lets a profile apply to it, and a profile comes after the remembered rate
        // (#770).
        ApplyRememberedRateBeforeListing(device);
        // Publish into the shared registry so the projected panes (Storage / Channels)
        // observe this device. Best-effort + idempotent (a USB device the connector
        // already registered is a no-op here).
        try { ConnectionManager.Instance.RegisterConnectedDevice(device); }
        catch (Exception ex) { AppLogger.Instance.Warning(ex, $"Mobile: could not list {device.Name} as connected"); }
        // A WiFi device is remembered so the next Scan also asks its address by unicast (#837).
        ConnectionManager.RememberWifiDevice(device, StreamingFrequencyMemory);
        TakeRequestedRateFromDevice(device);

        // List the analog inputs for the picker before flipping IsConnected, so the selector shows
        // with data, then turn them all on: the phone's one-tap start (#838).
        var analog = AnalogInputsOf(device);
        ListChannelToggles(device);
        _connectDefault.Apply(device, analog, ChannelSets);
        IsStreaming = false;
        IsLoggingToDevice = false;
        foreach (var other in Boards) { other.IsSelected = ReferenceEquals(other, board); }
        ShowDeviceIdentity(device);
        IsAddingDevice = false;
        IsConnected = true;
        OnBoardsChanged();
        RaiseLoggingModeChanged();
        // Short: it is right under the device bar, which shows the firmware and the address, and at
        // two lines the channel boxes do not move when Start changes it. The Device sheet has the serial.
        Status = $"Connected: {device.ShortLabel}  •  Tap Start, or pick channels and a rate first.";
        if (_lostWhileLogging is { } logged && DeviceSerials.SameDevice(logged, device.DeviceSerialNo))
        {
            Status = $"Connected: {device.ShortLabel}. {DeviceLostNotice.SdCardLogEndedText}";
        }
        _lostWhileLogging = null;

        // The link can drop after the connect ended and before the subscription above. Nothing
        // reports that loss again, so read the state here, as ConnectionManager.Connect does.
        if (!device.IsConnected) { LoseBoard(board); }
    }

    private static List<IChannel> AnalogInputsOf(AbstractStreamingDevice device) =>
        device.DataChannels.ToList()
            .Where(c => c.Type == ChannelType.Analog && !c.IsOutput)
            .OrderBy(c => c.Index)
            .ToList();

    private void ListChannelToggles(AbstractStreamingDevice device)
    {
        ClearChannelToggles();
        foreach (var ch in AnalogInputsOf(device))
        {
            var toggle = new ChannelToggle(device, ch, OnChannelPickedByHand);
            toggle.PropertyChanged += OnChannelToggleChanged;
            Channels.Add(toggle);
        }
    }

    /// <summary>
    /// A box the user changed replaces the connect default, so Start no longer waits for it. A
    /// stopped stream no longer waits for an input either (#1340): the picker goes away while a
    /// stream runs, so a start at the first box would stop the user from picking a second one.
    /// Start is on the same screen.
    /// </summary>
    private void OnChannelPickedByHand()
    {
        _connectDefault.Cancel();
        if (Status == StartsWhenChannelsAreOn) { Status = "The channels changed. Tap Start to stream."; }
        _previewWaitsForInput = false;
    }

    private void OnChannelToggleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ChannelToggle.IsSelected)) { return; }
        RefreshChannelSelectionHint();
    }

    [RelayCommand(CanExecute = nameof(CanToggleStream))]
    private void StreamToggle()
    {
        _previewWaitsForInput = false;
        ToggleStream(RecordStream);
    }

    /// <summary>
    /// Starts the stream again after a rate, channel or profile change stopped it (#876, #898).
    /// Only a stream with no recording restarts, so the restart records nothing, also when the
    /// Record switch is on: the user ended the recording with REC or the Channels tab, and a change
    /// must not start a new one (review of PR #1156). With no input active, nothing starts, and the
    /// stream waits for one (#1340).
    /// </summary>
    internal void RestartStreamAsPreview()
    {
        _previewWaitsForInput = _connected is not null && ActiveStreamedInputs().Count == 0;
        ToggleStream(record: false, preview: true);
    }

    /// <summary>
    /// Runs a start that waited for the connect default. A preview stays one: it must not record, on the phone or on
    /// the SD card. A tap on Start uses the switches as they are now.
    /// </summary>
    private void RunQueuedStart(IStreamingDevice device, bool preview)
    {
        if (BoardOf(device) is null || IsStreaming || IsAddingDevice) { return; }
        if (!preview) { StreamToggle(); }
        else if (!IsLogToDeviceMode) { RestartStreamAsPreview(); }
    }

    /// <summary>
    /// The stream button: stops the run, or starts a stream that records when <paramref name="record"/>
    /// is true. A <paramref name="preview"/> was not asked for with the button, so it stays without a recording when it has to wait.
    /// </summary>
    private void ToggleStream(bool record, bool preview = false)
    {
        var device = _connected;
        // The device is still starting (#887). The button is disabled then; this also stops a
        // start that the connect default posts during that time.
        // A restart waits for a parked channel change and starts the stream itself (review of PR #913).
        if (device == null || IsStartingStream || IsWaitingForChannelChange || IsAddingDevice) { return; }
        if (IsLoggingToDevice)
        {
            StopDeviceLog(device);
            return;
        }
        if (IsStreaming)
        {
            AppLogger.Instance.AddBreadcrumb("ui", "Tapped Stop streaming");
            StopStream();
            return;
        }

        EndDeviceLogStopConfirmation();
        // A tap right after the connect must not stream a set the connect default has not
        // finished turning on. Start once it lands instead.
        if (_connectDefault.TryQueueStart(preview))
        {
            AppLogger.Instance.AddBreadcrumb("ui", "Tapped Start streaming — waiting for the connect default");
            Status = StartsWhenChannelsAreOn;
            return;
        }

        if (IsLogToDeviceMode)
        {
            StartDeviceLog(device);
            return;
        }

        // Stream the inputs that are active on the device: the set the picker and the Channels tab
        // both show (#838). The start does not change that set; it used to enable the picker's own
        // selection, which overwrote what the Channels tab had chosen. Digital inputs the Channels
        // tab turned on stream, count, record and plot too (#1313). Read from
        // the CURRENT DataChannels (immune to instance churn), and snapshotted, because Core
        // re-syncs that list from its own thread.
        // A device with no active input is not started, and keeps its connection.
        var starts = Boards
            .Select(board => (Board: board, Inputs: ActiveStreamedInputs(board.Device)))
            .Where(start => start.Inputs.Count > 0)
            .ToList();
        var inputs = starts.SelectMany(start => start.Inputs).ToList();
        if (inputs.Count == 0)
        {
            Status = NoChannelSelected;
            return;
        }

        foreach (var (board, boardInputs) in starts)
        {
            AppLogger.Instance.AddBreadcrumb(
                "ui", $"Tapped Start streaming — {boardInputs.Count} channel(s) at {board.RequestedRate} Hz");
        }

        // One series per selected input, keyed by its type and INDEX, not by instance: enabling
        // channels makes the device re-sync DataChannels with fresh instances, and the render tick
        // re-subscribes the CURRENT ones (see CountSamplesFrom). Not by name either: the user can
        // rename a channel in the Channels pane at any time, and give two channels one name (#668,
        // #670). The map is built before counting is armed, so the receive thread only ever reads a
        // finished map; each series is shown (added to Series) below.
        Series.Clear();
        StopCountingSamples();
        Interlocked.Exchange(ref _totalSamples, 0);
        // The device name is in the legend only when it says something.
        var severalRun = starts.Count > 1;
        string SuffixOf(MobileConnectedBoard board) => severalRun ? $" {LegendName(board.Device)}" : string.Empty;
        var colors = new HashSet<uint>();
        BeginCountingSamples(starts.ConvertAll(start =>
        {
            // The connect, the last pick or the last profile, whichever came last. Not the picker:
            // after a profile the picker changes later.
            var capacity = Math.Clamp(start.Board.RequestedRate * PlotWindowSeconds, 600, MaximumPlotPoints);
            return (start.Board, SeriesByInput: start.Inputs.ToDictionary(
                channel => (channel.Type, channel.Index),
                channel => new ChannelSeries(
                    channel.Name + SuffixOf(start.Board),
                    UnusedColor(SeriesColorArgb(channel), colors), capacity, isDigital: channel.Type == ChannelType.Digital)
                { ChannelColorArgb = SeriesColorArgb(channel) }),
                LegendSuffix: SuffixOf(start.Board));
        }));
        // Before the lab: a stream without a recording must not have two channels with one name either.
        Daqifi.Desktop.Logger.LoggingManager.FixRecordedNames(inputs);
        SignalLab.SetChannels(inputs);
        SignalLab.StartRun();

        // Everything that arms the device is inside one try, so a failure anywhere in it lands on
        // the same cleanup: StopStream disarms counting and detaches every subscription.
        _shellWritesDeviceRate = true;
        try
        {
            foreach (var series in starts.SelectMany(start => start.Board.Run!.Series)) { Series.Add(series); }

            // Count every channel the device will actually stream. Whatever the device streams is
            // what "samples acquired" has to count. Subscribed BEFORE InitializeStreaming so no
            // sample can arrive uncounted. A re-sync landing between the snapshot and here leaves a
            // subscription on a replaced instance; the render tick's re-arm repairs that within
            // 50 ms, before any sample can be lost, because the device is not streaming yet.
            foreach (var (board, boardInputs) in starts)
            {
                foreach (var channel in boardInputs) { CountSamplesFrom(channel, board.Run!); }
                board.Device.StreamingFrequency = board.RequestedRate;
            }

            // Open the recording session AFTER the rate is set (the session stores it as device
            // metadata) and BEFORE the device streams, so the first sample is recorded too. This is
            // the order the desktop LOGGING toggle uses: LoggingManager.Active, then the start.
            ClearRecordingOutcome();
            if (record)
            {
                var failure = StartRecorder(inputs, out var notice, out var isStorageLow);
                if (failure != null)
                {
                    AppLogger.Instance.AddBreadcrumb(
                        "logging", "Mobile recording could not start", BreadcrumbLevel.Error);
                    StopCountingSamples();
                    Status = $"{failure} Nothing was streamed.";
                    EndStartRateWrite();
                    return;
                }
                IsRecording = true;
                RecordingOutcome = notice;
                AppLogger.Instance.AddBreadcrumb("logging", "Mobile recording started");
                WatchStorage(alreadyWarned: isStorageLow);
            }

        }
        catch (Exception ex)
        {
            FailStart(ex);
            return;
        }

        _ = StartDevicesAsync(starts.ConvertAll(start => start.Board), inputs.Count);
    }

    /// <summary>
    /// The inputs a start streams, and REC records: the inputs that are active on the device,
    /// analog first. Read from the CURRENT DataChannels, as a snapshot, because Core re-syncs that
    /// list from its own thread.
    /// </summary>
    private static List<IChannel> ActiveStreamedInputs(AbstractStreamingDevice device) =>
        device.DataChannels.ToList()
            .Where(c => IsStreamedInput(c) && c.IsActive)
            .OrderBy(c => c.Type == ChannelType.Analog ? 0 : 1)
            .ThenBy(c => c.Index)
            .ToList();

    /// <summary>The same of all connected devices, in the order in which they connected.</summary>
    private List<IChannel> ActiveStreamedInputs() =>
        Boards.SelectMany(board => ActiveStreamedInputs(board.Device)).ToList();

    /// <summary>
    /// Removes the last recording's banner for a new run or recording. A save still being confirmed
    /// from the last recording must not overwrite the new one's banner.
    /// </summary>
    private void ClearRecordingOutcome()
    {
        _recordingGeneration++;
        BackgroundActivityStatus.BeginRun();
        IsSavingRecording = false;
        RecordingSaved = false;
        RecordingEndedEarly = false;
        RecordingOutcome = "";
    }

    /// <summary>
    /// REC on the plot during a stream (#1144). Off, it starts a recording of the running stream
    /// from this moment; on, it ends the recording and keeps the stream. The stream does not stop
    /// or restart, so the plot and the sample count go on.
    /// </summary>
    /// <remarks>
    /// The session opens through the same recorder as a recording that starts with the stream, so
    /// it is the desktop's path too: <see cref="Daqifi.Desktop.Logger.LoggingManager.Active"/> opens
    /// the session row now, and the manager saves only samples of frames that start after the row
    /// exists (#1037). The row stores the rate the device streams at now, which is the rate after
    /// the start lowered it (#980).
    /// </remarks>
    [RelayCommand]
    private void ToggleRecording()
    {
        if (!IsStreaming || IsStartingStream || _connected is null) { return; }
        if (IsRecording)
        {
            AppLogger.Instance.AddBreadcrumb("ui", "Tapped REC off — the stream continues");
            // The next alarm would switch it on again at once.
            RecordingPlan.StartsOnAlarm = false;
            SignalLab.Alarms.HoldRecording();
            StopRecordingKeepStreaming();
            return;
        }

        var inputs = RunningBoards.SelectMany(board => ActiveStreamedInputs(board.Device)).ToList();
        if (inputs.Count == 0)
        {
            Status = NoChannelSelected;
            return;
        }

        AppLogger.Instance.AddBreadcrumb("ui", $"Tapped REC during the stream — {inputs.Count} channel(s)");
        var failure = StartRecorder(inputs, out var notice, out var isStorageLow);
        if (failure != null)
        {
            AppLogger.Instance.AddBreadcrumb(
                "logging", "Mobile recording could not start during the stream", BreadcrumbLevel.Error);
            // In the outcome banner, not only in the status line, which a landscape stream hides.
            // It replaces an earlier result, and a late save of that result cannot cover it.
            ClearRecordingOutcome();
            RecordingOutcome = $"{failure} The stream continues.";
            Status = RecordingOutcome;
            return;
        }

        ClearRecordingOutcome();
        _recordingStartedDuringStream = true;
        // The recording gave a channel that was renamed during the stream its new name.
        SignalLab.RefreshAlways();
        // A stream that has delivered nothing yet makes the recording wait for its first sample,
        // as a recording that starts with the stream does (#1069).
        IsWaitingForFirstSample = _hasPublishedSample?.Invoke() != true;
        IsRecording = true;
        RecordingOutcome = notice;
        AppLogger.Instance.AddBreadcrumb("logging", "Mobile recording started during the stream");
        Status = IsWaitingForFirstSample ? "Waiting for the first sample…" : RunStatus();
        WatchStorage(alreadyWarned: isStorageLow);
    }

    /// <summary>Ends the recording and keeps the stream running (#1144).</summary>
    /// <param name="earlyEnd">Why the recording ended before the user stopped it, or null.</param>
    private void StopRecordingKeepStreaming(string? earlyEnd = null)
    {
        EndRecording(earlyEnd);
        IsWaitingForFirstSample = false;
        if (IsStreaming) { Status = RunStatus(); }
    }

    /// <summary>
    /// Runs the device half of a start: <see cref="AbstractStreamingDevice.InitializeStreaming"/>.
    /// Internal so the tests can run it on the thread pool; nothing in the app assigns it.
    /// </summary>
    /// <remarks>
    /// The device reads its capability document before it starts and blocks on that read
    /// (<c>StreamRate.PrepareStart</c>, up to the 5 s limit of
    /// #547). On the UI thread, that froze the app on every start (#887; the desktop measured
    /// 1.5 s on the first start after a connect and 0.4 s on every later start, #871). So the
    /// default sends the work to the thread pool when it runs on Avalonia's own synchronization
    /// context, which brings the rest of the start back to the UI thread. Anywhere else (the unit
    /// tests, which have no Avalonia dispatcher) the work runs inline, so the tests of the stream
    /// commands still see a synchronous start. The same seam as <c>DaqifiViewModel.RunDeviceStart</c>
    /// in PR #882, kept local to this file until that PR merges.
    /// </remarks>
    internal Func<Func<Exception?>, Task<Exception?>> RunDeviceStart { get; set; } =
        static work => SynchronizationContext.Current is AvaloniaSynchronizationContext
            ? Task.Run(work)
            : Task.FromResult(work());

    /// <summary>
    /// The device half of the last start. <see cref="ReleaseDevice"/> waits for it before it
    /// disconnects. Never faults: the work returns its exception.
    /// </summary>
    private Task _deviceStart = Task.CompletedTask;

    /// <summary>
    /// Starts the devices off the UI thread, then completes the start on the UI thread (#887). When one of them
    /// does not start, none streams: a test with several devices without one of them is not what the user asked for.
    /// </summary>
    private async Task StartDevicesAsync(List<MobileConnectedBoard> boards, int channelCount)
    {
        IsStartingStream = true;
        RateNotice = "";
        // One message while the device starts, in place of the idle "tap Start" (review of PR #891).
        Status = IsRecording ? "Starting the recording…" : "Starting the stream…";
        Exception? failure;
        IReadOnlyList<DeviceCommandRefusal> refusals = [];
        // The Channels pane locks its selection until the start ends (review of PR #891).
        var startInProgress = StreamStartInProgress.Begin();
        var recording = IsRecording;
        try
        {
            var start = RunDeviceStart(() =>
            {
                var fleet = LoggingFleet.Start(boards.ConvertAll(board => board.Device), DeviceMode.StreamToApp, AppLogger.Instance);
                refusals = fleet.Refusals;
                if (fleet.AnyRefused || !recording) { return fleet.Refusals.FirstOrDefault()?.Exception; }

                // The start can lower the rate the session row holds (#980).
                try { foreach (var board in boards) { Recorder.RecordStreamingRate(board.Device); } }
                catch (Exception ex) { return ex; }
                return null;
            });
            _deviceStart = start;
            failure = await start;
        }
        finally
        {
            IsStartingStream = false;
            startInProgress.Dispose();
        }

        if (boards.Exists(board => !Boards.Contains(board)))
        {
            // Disconnect, a lost connection or Dispose came during the start. Each has already put
            // the shell in the disconnected state, and ReleaseDevice waits for the start before it
            // disconnects, so a device that did start is stopped. What is left is the shell's own:
            // the sample count and a recording, which IsStreaming never opened or closed. The other
            // devices of the start do not stream without the one that went away.
            StopDevices();
            StopCountingSamples();
            EndStartRateWrite();
            EndRecording();
            return;
        }

        if (failure != null)
        {
            // With one device, it is clear which one did not start.
            FailStart(failure, boards.Count > 1 && refusals.Count > 0 ? WhyNotStarted(refusals) : null);
            return;
        }

        EndStartRateWrite();
        _runChannelCount = channelCount;
        var silent = boards.Find(board => !board.Device.IsStreaming);
        if (silent is not null)
        {
            // Armed above, but the device never entered streaming — don't leave subscriptions
            // on channels for a stream that is not running.
            StopDevices();
            StopCountingSamples();
            EndRecording();
        }
        IsStreaming = silent is null;
        if (IsStreaming)
        {
            // Refresh the Sentry device context: the tags were set at connect time, when no
            // channel was enabled yet, so daqifi.active_channels reported 0 on events raised
            // mid-stream (observed on DAQIFI-DESKTOP-21).
            // Count through ConnectionManager's helper, not inputs.Count. The two agree while no
            // output is active, but the tag is set from three paths and must mean one thing
            // regardless of which fired last.
            foreach (var device in boards.Select(board => board.Device))
            {
                AppLogger.Instance.SetDeviceContext(
                    device.DevicePartNumber, device.DeviceSerialNo, device.DeviceVersion,
                    device.ConnectionType == ConnectionType.Usb ? "usb" : "wifi",
                    ConnectionManager.ActiveChannelCount(device));
            }
        }
        Status = silent is not null ? (boards.Count > 1 ? $"{silent.Name} did not enter streaming." : "Device did not enter streaming.")
            : IsWaitingForFirstSample ? "Waiting for the first sample…"
            : RunStatus();
        var lowered = boards.Find(board => board.Device.RunningStreamingFrequency < board.RequestedRate);
        RateNotice = !IsStreaming || lowered is null ? ""
            : boards.Count > 1 ? $"{lowered.Name} is limited to {lowered.Device.RunningStreamingFrequency} Hz."
            : $"Limited to {lowered.Device.RunningStreamingFrequency} Hz by these channels.";
    }

    /// <summary>
    /// Start in Log to Device mode (#628): the device logs the active inputs to its SD card at the
    /// requested rate. The same device call as the desktop's LOGGING toggle in that mode
    /// (<see cref="AbstractStreamingDevice.StartSdCardLogging"/>), off the UI thread like a stream
    /// start (#887), because it reads the capability document before it starts.
    /// </summary>
    private void StartDeviceLog(AbstractStreamingDevice device)
    {
        var inputs = device.DataChannels.ToList().Count(c => IsStreamedInput(c) && c.IsActive);
        if (inputs == 0)
        {
            Status = "Select at least one channel to log.";
            return;
        }

        var rate = _requestedRate;
        AppLogger.Instance.AddBreadcrumb("ui", $"Tapped Start logging to device — {inputs} channel(s) at {rate} Hz");
        _ = StartDeviceLogAsync(device, rate, inputs);
    }

    /// <summary>How often a start of a log is asked whether it is the second one.</summary>
    private static readonly TimeSpan CardLogRetryPoll = TimeSpan.FromMilliseconds(500);

    private async Task StartDeviceLogAsync(AbstractStreamingDevice device, int rate, int channelCount)
    {
        IsStartingStream = true;
        Status = "Starting the log on the device…";
        Exception? failure;
        var startInProgress = StreamStartInProgress.Begin();
        // The start can hold the rate under the advertised ceiling; that is not a profile.
        _shellWritesDeviceRate = true;
        try
        {
            device.StreamingFrequency = rate;
            var start = RunDeviceStart(() =>
            {
                try
                {
                    device.StartSdCardLogging();
                    return null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            });
            _deviceStart = start;
            // A second start after standby can take 10 s more, so the user must see why (#1641).
            while (await Task.WhenAny(start, Task.Delay(CardLogRetryPoll)) != start)
            {
                if (device.IsRetryingSdCardLog && ReferenceEquals(_connected, device))
                {
                    Status = AbstractStreamingDevice.SdCardLogRetryText(device);
                }
            }

            failure = await start;
        }
        finally
        {
            _shellWritesDeviceRate = false;
            IsStartingStream = false;
            startInProgress.Dispose();
        }

        // Disconnect, a lost connection or Dispose came during the start, and each has put the
        // shell in the disconnected state already.
        if (!ReferenceEquals(_connected, device)) { return; }

        if (failure != null)
        {
            var reason = ReportFailure("Mobile: the start of the log to the device failed", failure);
            WriteDeviceRate(device, rate);
            Status = $"Logging to the device did not start. {reason}";
            return;
        }

        _runChannelCount = channelCount;
        IsLoggingToDevice = device.IsLoggingToSdCard;
        Status = IsLoggingToDevice
            ? WithLoweredRate(
                $"Logging {CountOf(channelCount, "channel")} @ {device.RunningStreamingFrequency} Hz to the device's SD card.",
                device, rate)
            : "The device did not start the log.";
    }

    /// <summary>
    /// <paramref name="status"/>, and when the device started at a lower rate than
    /// <paramref name="requestedRate"/>, a sentence that says so (#980). The device lowers its rate
    /// during the start to what its enabled channels can sustain.
    /// </summary>
    private static string WithLoweredRate(string status, AbstractStreamingDevice device, int requestedRate) =>
        device.RunningStreamingFrequency < requestedRate
            ? $"{status.TrimEnd('.')}. {StreamRate.DescribeLowered(requestedRate, device.RunningStreamingFrequency)}"
            : status;

    /// <summary>
    /// Stop while the device logs to its SD card (#628). A refused stop keeps the log on screen,
    /// because the device can still be logging, and says why; the user can tap Stop again.
    /// </summary>
    private void StopDeviceLog(AbstractStreamingDevice device)
    {
        AppLogger.Instance.AddBreadcrumb("ui", "Tapped Stop logging to device");
        string? failure = null;
        try { device.StopSdCardLogging(); }
        catch (Exception ex) { failure = ReportFailure("Mobile: the stop of the log to the device failed", ex); }

        IsLoggingToDevice = failure != null && device.IsLoggingToSdCard;
        if (IsLoggingToDevice)
        {
            Status = $"The log did not stop. {failure}";
            return;
        }

        // Put the requested rate back, as the end of a stream does, in case something wrote the
        // device rate during the log.
        WriteDeviceRate(device, _requestedRate);
        if (failure == null)
        {
            Status = DaqifiViewModel.StoppingSdCardLogNotice;
            EndDeviceLogStopConfirmation();
            var confirmation = _deviceLogStopConfirmation = new CancellationTokenSource();
            DeviceLogStopConfirmation = ReportDeviceLogStopAsync(device, confirmation.Token);
        }
        else
        {
            Status = "Logging stopped, but the device reported an error. To get the log, open Logged Data, DAQiFi SD CARD.";
        }
        // DEVICE LOGS lists the card again, so the new log shows (#780).
        StreamingStopped?.Invoke();
    }

    /// <summary>Ends the question to the device when its answer has no status line to go to.</summary>
    private CancellationTokenSource? _deviceLogStopConfirmation;

    /// <summary>The question about the last stop of a log to the device. Tests wait for its end.</summary>
    internal Task DeviceLogStopConfirmation { get; private set; } = Task.CompletedTask;

    private void EndDeviceLogStopConfirmation()
    {
        _deviceLogStopConfirmation?.Cancel();
        _deviceLogStopConfirmation = null;
    }

    /// <summary>
    /// Says how a stop of the log to the device ended. Core only queues the stop, so a stop that did
    /// not throw proves nothing: with the cable out, a board with its own supply logs on. The status
    /// says "stopped" only after the device confirms it, as on the desktop (#1318).
    /// </summary>
    private async Task ReportDeviceLogStopAsync(AbstractStreamingDevice device, CancellationToken cancellationToken)
    {
        // Never throws: a device that is gone does not confirm.
        var confirmed = await device.ConfirmSdCardLoggingStoppedAsync(cancellationToken).ConfigureAwait(false);
        var shortLog = confirmed ? await device.FindShortSdLogAsync(cancellationToken).ConfigureAwait(false) : null;
        PostToUiThread(() =>
        {
            if (cancellationToken.IsCancellationRequested || !ReferenceEquals(_connected, device)) { return; }
            Status = !confirmed ? DaqifiViewModel.SdCardNotConfirmedNotice
                : shortLog is { } log ? DaqifiViewModel.ShortSdCardLogNotice(log)
                : "Logging stopped. To get the log, open Logged Data, DAQiFi SD CARD.";
        });
    }

    /// <summary>
    /// Every route that starts or ends a phone-started SD log (start, stop, the device ending it, a
    /// disconnect, another device) goes through <see cref="IsLoggingToDevice"/>, so the app-wide run
    /// state follows it here.
    /// </summary>
    partial void OnIsLoggingToDeviceChanged(bool value) => MarkDeviceLogRun(value);

    /// <summary>
    /// Puts a phone-started SD log in the app-wide run state, as the desktop's <c>OpenRun</c> does
    /// for an SD-card run: <see cref="Daqifi.Desktop.Logger.LoggingManager.Active"/> in
    /// <see cref="LoggingMode.SdCard"/>, not a preview. The Channels and Profiles tabs read that
    /// state and lock, because the device logs one channel set and the shell cannot restart an SD
    /// log for a change (#628). The end clears it only for an SD-card run, so it never ends a
    /// recorded stream.
    /// </summary>
    /// <remarks>
    /// With no app services there is no logging manager to mark (the unit tests that build no app
    /// host), and reading <c>LoggingManager.Instance</c> then would fail. A failure for another
    /// reason is logged and does not stop the log: the device logs either way.
    /// </remarks>
    private static void MarkDeviceLogRun(bool running)
    {
        if (Daqifi.Desktop.App.ServiceProvider is null) { return; }
        try
        {
            var manager = Daqifi.Desktop.Logger.LoggingManager.Instance;
            if (running)
            {
                manager.CurrentMode = LoggingMode.SdCard;
                // Before Active, as OpenRun does: a preview would leave the tabs unlocked.
                manager.IsPreview = false;
                manager.Active = true;
            }
            else if (manager.Active && manager.CurrentMode == LoggingMode.SdCard)
            {
                manager.Active = false;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Mobile: could not mark the SD log in the app's run state.");
        }
    }

    /// <summary>Tells the controls that read the logging mode to read it again.</summary>
    private void RaiseLoggingModeChanged()
    {
        OnPropertyChanged(nameof(IsLogToDeviceMode));
        OnPropertyChanged(nameof(StreamButtonText));
        OnPropertyChanged(nameof(ShowRecordStyle));
        OnPropertyChanged(nameof(PlotPlaceholderTitle));
        OnPropertyChanged(nameof(PlotPlaceholderDetail));
    }

    /// <summary>Why the Device sheet refuses a logging-mode change during a run (#536).</summary>
    internal const string LoggingModeLockedByRunMessage = "Stop streaming before you change the logging mode.";

    /// <summary>Why the Device sheet refuses Log to device beside other devices (#761).</summary>
    internal const string LogToDeviceNeedsOneDevice =
        "Log to device works with one connected device. Disconnect the other devices first.";

    /// <summary>
    /// Puts the connected device in Log to Device or Stream to App mode (#628), through the
    /// desktop's <see cref="LoggingFleet.SwitchMode"/>. Returns null when the device is in the
    /// mode, or the sentence that says why it is not.
    /// </summary>
    /// <remarks>
    /// The device refuses Log to Device on anything but USB
    /// (<see cref="AbstractStreamingDevice.SwitchMode"/>), so on the phone the mode applies to the
    /// Android USB-OTG connection. A change during a run is refused, because the switch stops the
    /// device's stream or log (#536).
    /// </remarks>
    internal string? SetLoggingMode(bool logToDevice)
    {
        if (_connected is not { } device || logToDevice == IsLogToDeviceMode) { return null; }
        if (IsDeviceSetupLockedByRun) { return LoggingModeLockedByRunMessage; }
        if (logToDevice && (HasSeveralBoards || IsAddingDevice || _connecting)) { return LogToDeviceNeedsOneDevice; }

        var mode = logToDevice ? DeviceMode.LogToDevice : DeviceMode.StreamToApp;
        AppLogger.Instance.AddBreadcrumb("ui", $"Picked logging mode {mode}");
        var switched = LoggingFleet.SwitchMode([device], mode, AppLogger.Instance);
        // SwitchMode announces Mode, but a refusal that rolled back changed nothing to announce.
        RaiseLoggingModeChanged();
        if (!switched.AnyRefused) { return null; }

        var report = "The logging mode did not change. " + switched.RefusalSummary;
        if (switched.Stranded.Count > 0)
        {
            report += " The device could not be put back in its previous mode. Disconnect it and connect again before you log.";
        }
        return report;
    }

    /// <summary>Why the Device sheet refuses REBOOT during a run.</summary>
    internal const string RebootLockedByRunMessage = "Stop streaming before you reboot the device.";

    /// <summary>
    /// REBOOT in the Device sheet, after the user confirmed it (#628). The device restarts and
    /// drops the connection, and then the shell lets go of it the way Disconnect does.
    /// Returns null, or why the reboot was refused. That is
    /// <see cref="AbstractStreamingDevice.RebootWithoutAnswerQuestion"/> when the board gave no clear
    /// answer: the caller asks it, and calls again with <paramref name="withoutAnswer"/>.
    /// </summary>
    /// <param name="withoutAnswer">True when the user said yes to that question.</param>
    internal async Task<string?> RebootConnectedDeviceAsync(bool withoutAnswer = false)
    {
        if (_connected is not { } device) { return null; }
        if (IsDeviceSetupLockedByRun) { return RebootLockedByRunMessage; }
        if (!withoutAnswer)
        {
            switch (await device.AskOtherProgramUseAsync())
            {
                case OtherProgramUse.Known: return device.WhyInUse("The device did not reboot.");
                case OtherProgramUse.Possible: return AbstractStreamingDevice.RebootWithoutAnswerQuestion;
                case OtherProgramUse.OwnStream: return RebootLockedByRunMessage;
            }
        }

        // During the question the device can have gone, and a run can have started.
        if (!ReferenceEquals(_connected, device)) { return null; }
        if (IsDeviceSetupLockedByRun) { return RebootLockedByRunMessage; }

        var name = device.ShortLabel;
        AppLogger.Instance.AddBreadcrumb("ui", $"Confirmed Reboot — {name}");
        try
        {
            // Off the UI thread, because a wedged transport must not stall the UI. A start still in
            // progress ends first (#887), as in ReleaseDevice.
            var start = _deviceStart;
            await Task.Run(async () =>
            {
                await start.ConfigureAwait(false);
                await device.RebootAsync().ConfigureAwait(false);
            });
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Mobile: {device.Name} did not reboot");
            return AbstractStreamingDevice.RebootRefused;
        }

        // The user can have disconnected during the reboot.
        if (!ReferenceEquals(_connected, device)) { return null; }
        LetGoOf(device);
        Status = $"Rebooting {name}. Connect to it again when it has restarted.";
        return null;
    }

    /// <summary>Opens the Device sheet from the connected device bar (#628).</summary>
    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void OpenDeviceSheet()
    {
        if (_connected is not { } device) { return; }
        DeviceSheet?.Dispose();
        DeviceSheet = new MobileDeviceSheetViewModel(this, device);
    }

    /// <summary>Closes the Device sheet. Returns true when it was open (the Android Back gesture).</summary>
    internal bool CloseDeviceSheet()
    {
        if (DeviceSheet is not { } sheet) { return false; }
        DeviceSheet = null;
        sheet.Dispose();
        return true;
    }

    /// <summary>A start that threw, on the device or before it: say so and undo what it armed.</summary>
    /// <summary>Which devices did not start, and why. Devices with the same reason share one text.</summary>
    private static string WhyNotStarted(IEnumerable<DeviceCommandRefusal> refusals) =>
        string.Join(" ", refusals
            .GroupBy(refusal => FailureText.Describe(refusal.Exception), refusal => refusal.DeviceName)
            .Select(same => $"{string.Join(", ", same)}: {same.Key}"));

    /// <param name="ex">The failure, for the log.</param>
    /// <param name="why">What the user reads, or null for the text of <paramref name="ex"/>.</param>
    private void FailStart(Exception ex, string? why = null)
    {
        var reason = ReportFailure("Mobile: the stream start failed", ex);
        StopStream();
        // StopStream ends a recording only through the IsStreaming change, and IsStreaming
        // never became true here.
        EndRecording();
        EndStartRateWrite();
        // After StopStream, which writes "Streaming stopped." and so hid why the start failed.
        Status = $"Could not start the stream. {why ?? reason}";
    }

    /// <summary>
    /// The end of the shell's own rate write for a start. A start that left the device idle (it
    /// threw, the recording did not open, or the device did not enter streaming) may still have
    /// held the rate under the advertised ceiling. Put the requested rate back, as the end of a
    /// stream does, so a profile at that rate is still a change.
    /// </summary>
    private void EndStartRateWrite()
    {
        foreach (var board in Boards.Where(board => !board.Device.IsStreaming))
        {
            board.Device.StreamingFrequency = board.RequestedRate;
        }
        _shellWritesDeviceRate = false;
    }

    /// <summary>
    /// A recording ends with its stream, or before it through REC (#1144). Every path that ends a
    /// stream sets <see cref="IsStreaming"/> false — Stop, the watchdog, a lost stream, a lost
    /// connection and <see cref="Dispose"/> — so the session is closed here, once, rather than on
    /// each path.
    /// </summary>
    /// <remarks>
    /// A user Stop stops the device before it clears the flag, so the samples still in flight at
    /// the stop are recorded. On a lost link nothing more can arrive, so the order does not matter.
    /// </remarks>
    partial void OnIsStreamingChanged(bool value)
    {
        IsWaitingForFirstSample = value && IsRecording && _hasPublishedSample?.Invoke() != true;
        if (!value)
        {
            SignalLab.EndRun();
            // Put the requested rate back, in case something wrote the device rate during the
            // stream, so the device and the request agree again until the next start.
            foreach (var board in Boards) { WriteDeviceRate(board.Device, board.RequestedRate); }

            EndRecording();
            StreamingStopped?.Invoke();
        }
    }

    /// <summary>
    /// Raised when a stream ends, on any path. The Storage pane forwards it to DEVICE LOGS, so a
    /// list the device refused while it streamed is listed again on its own (#780). Static for the
    /// reason given on <see cref="RecordingCommitted"/>; subscribers must unsubscribe.
    /// </summary>
    internal static event Action? StreamingStopped;

    /// <summary>
    /// Closes the recording session, if one is open, and says what it produced. Idempotent.
    /// </summary>
    /// <remarks>
    /// The banner says "saving" until the recorder confirms the samples are in SQLite (PR #609
    /// review): APP LOGS lists only a session with a committed sample, so "saved" before the commit
    /// could send the user to an empty list, and a write that keeps failing would never show.
    /// </remarks>
    /// <param name="earlyEnd">
    /// Why the recording ended when the user did not stop it, as a sentence for the user (#1283).
    /// Give it before <see cref="IsStreaming"/> goes false, which ends the recording with no reason.
    /// The alert outside the app goes out at once: with no device, the foreground service stops, and
    /// Android can freeze the app before a slow save has its result.
    /// </param>
    private void EndRecording(string? earlyEnd = null)
    {
        if (!IsRecording) { return; }
        StopStorageMonitor();
        _recordingStartedDuringStream = false;
        IsRecording = false;
        RecordingSaved = false;
        RecordingEndedEarly = earlyEnd is not null;
        IsSavingRecording = true;
        RecordingOutcome = earlyEnd is null ? "Saving the recording…" : $"{earlyEnd} Saving the recording…";
        var run = BackgroundActivityStatus.LatestRun;
        if (earlyEnd is not null)
        {
            BackgroundActivityStatus.ReportRecordingEndedEarly(new(RecordingOutcome, Saving: true, run));
        }
        var stop = Recorder.StopAsync();
        var generation = ++_recordingGeneration;
        RecordingSaveTask = FinishRecordingAsync(stop, generation, earlyEnd, run);
    }

    private int _recordingGeneration;

    /// <summary>
    /// Raised on the UI thread when the recorder confirms that a stopped recording's samples are
    /// committed to SQLite (review of PR #609).
    /// </summary>
    /// <remarks>
    /// The user can open Logged Data while the banner still says "Saving the recording…", and that
    /// visit reads its APP LOGS snapshot before the commit. The banner is on Live Graph, so nothing
    /// told the open list to re-read: it showed no new recording until a manual Refresh or another
    /// visit. <see cref="Mobile.StorageMobileView"/> listens while it is attached and re-reads the
    /// list in place, without closing a session viewer the user opened meanwhile. Static because the
    /// shell and the Storage pane are siblings that do not know each other; a committed session is an
    /// app-wide fact. Subscribers must unsubscribe, as with <c>AbstractChannel.ScaleResultsRejected</c>.
    /// </remarks>
    internal static event Action? RecordingCommitted;

    /// <summary>
    /// Completes when the last stopped recording's outcome is on screen. Internal for tests.
    /// </summary>
    internal Task RecordingSaveTask { get; private set; } = Task.CompletedTask;

    private async Task FinishRecordingAsync(
        Task<RecordingResult> stop, int generation, string? earlyEnd, long run)
    {
        RecordingResult result;
        try { result = await stop.ConfigureAwait(false); }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Mobile: the recording stop failed");
            result = new RecordingResult(null, 0, "an unexpected error occurred");
        }

        var done = new TaskCompletionSource();
        PostToUiThread(() =>
        {
            try
            {
                // Before the generation check: a newer stream owns the banner, but this session is
                // in SQLite all the same, and an APP LOGS list read before the commit must show it.
                if (result.IsSaved) { RecordingCommitted?.Invoke(); }
                // Also before it: the Notifications page keeps the result of each recording. The
                // alert outside the app checks the run itself.
                if (earlyEnd is not null)
                {
                    BackgroundActivityStatus.ReportRecordingEndedEarly(
                        new(DescribeEarlyEnd(result, earlyEnd), Saving: false, run));
                }
                // A newer stream has started (or ended) since: its banner wins.
                if (generation != _recordingGeneration) { return; }
                ShowRecordingResult(result, earlyEnd);
            }
            finally { done.TrySetResult(); }
        });
        await done.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// The recording banner when a save is not confirmed and the stream still runs (review of PR
    /// #1191). It holds in the banner's two lines at 1.3x text, with the next step.
    /// </summary>
    public const string UnconfirmedSaveWhileStreaming = "Save not confirmed. See Logged Data.";

    /// <summary>
    /// The banner of a recording that ended because the storage is almost full, while the stream goes on. The long
    /// text was cut after its reason. It is in the notification and on the Notifications page.
    /// </summary>
    public const string StoppedForStorageWhileStreaming = "Storage full. See Logged Data.";

    /// <summary>The same, when the save is not confirmed. A tap shows the long text.</summary>
    public const string StorageStopNotConfirmedWhileStreaming = "Storage full. Save not confirmed.";

    /// <summary>The same, when no sample came before the stop. A tap shows the long text.</summary>
    public const string StorageStopWithoutSamplesWhileStreaming = "Storage full. No samples saved.";

    /// <summary>
    /// The banner, the notification and the Notifications page of a recording that the user did not
    /// stop (#1283): first why it stopped, then what is saved.
    /// </summary>
    private static string DescribeEarlyEnd(RecordingResult result, string earlyEnd) =>
        $"{earlyEnd} " + (result.IsSaved
            ? $"The {result.CommittedSamples:N0} samples up to then are saved in Logged Data as {result.SessionName}."
            : DescribeUnsaved(result));

    private static string DescribeUnsaved(RecordingResult result) => result.Problem is { } problem
        // With the next step, as every failure on the phone (#1177).
        ? $"The recording could not be confirmed as saved: {problem}. To check it, open Logged Data, IN THIS APP."
        : "No samples arrived, so no session was saved.";

    private void ShowRecordingResult(RecordingResult result, string? earlyEnd)
    {
        IsSavingRecording = false;
        RecordingSaved = result.IsSaved;
        var storageStop = earlyEnd == StorageAlmostFull && IsStreaming
            ? result switch
            {
                { IsSaved: true } => StoppedForStorageWhileStreaming,
                { Problem: not null } => StorageStopNotConfirmedWhileStreaming,
                _ => StorageStopWithoutSamplesWhileStreaming,
            }
            : null;
        if (storageStop is not null && !result.IsSaved)
        {
            // No tap to Logged Data, because no recording is certain to be there. So a tap shows the whole text.
            _recordingNotice = (storageStop, DescribeEarlyEnd(result, StorageAlmostFull));
        }

        RecordingOutcome = result switch
        {
            _ when storageStop is not null => storageStop,
            _ when earlyEnd is not null => DescribeEarlyEnd(result, earlyEnd),
            // REC ended the recording and the stream continues (#1144): the portrait banner then
            // has two lines, and landscape a one-line pill. The long text below was cut there, and
            // the cut removed where the session is (#1194). This text is whole in two lines on a
            // 320 dp phone at 1.3x text; with the sample count it was not. A tap opens Logged Data.
            { IsSaved: true } when IsStreaming =>
                $"{result.SessionName} saved. Open Logged Data.",
            { IsSaved: true } =>
                $"{result.SessionName} saved: {result.CommittedSamples:N0} samples. To see it, open Logged Data, IN THIS APP.",
            // Short while the stream runs: the banner has two lines then, and the next step was cut
            // (review of PR #1191). The log has the problem.
            { Problem: not null } when IsStreaming => UnconfirmedSaveWhileStreaming,
            _ => DescribeUnsaved(result),
        };
        AppLogger.Instance.AddBreadcrumb(
            "logging",
            result.IsSaved
                ? $"Mobile recording saved as {result.SessionName}, {result.CommittedSamples} samples"
                : $"Mobile recording not confirmed: {result.Problem ?? "no samples"}",
            result.Problem is null ? BreadcrumbLevel.Info : BreadcrumbLevel.Warning);
    }

    /// <summary>
    /// Re-arms the sample subscriptions on each active analog channel and judges the stream for
    /// silence. Called on the UI thread by the render timer; reads the CURRENT DataChannels (immune
    /// to the enable-time instance re-sync).
    /// </summary>
    /// <remarks>
    /// It no longer feeds the plot (#799). It used to append the LATEST sample of each channel per
    /// 50 ms tick, timed by the tick. WiFi delivers frames in bursts, so a pause of more than five
    /// ticks between bursts left no new point and the plot drew a false gap, and a UI stall drew a
    /// diagonal. Each sample now goes into its series as it arrives, at its device time (see
    /// <see cref="BeginCountingSamples"/>).
    /// </remarks>
    public void PollActiveSamples()
    {
        if (_connected == null || !IsStreaming) { return; }
        if (IsWaitingForFirstSample && _hasPublishedSample?.Invoke() == true)
        {
            IsWaitingForFirstSample = false;
            Status = RunStatus();
        }
        UpdateRecordingElapsed();
        StopRecordingAtItsLength();
        if (!IsStreaming) { return; }
        var warning = "";
        foreach (var board in RunningBoards.ToList())
        {
            if (board.Run is not { } run) { continue; }
            PollBoard(board, run, ref warning);
            if (!IsStreaming) { return; }
        }
        ShowStallWarning(warning);
    }

    private void PollBoard(MobileConnectedBoard board, BoardRun run, ref string warning)
    {
        var monitored = 0;
        foreach (var channel in board.Device.DataChannels)
        {
            if (!IsStreamedInput(channel) || !channel.IsActive) { continue; }
            monitored++;
            // Re-arm the sample count and the plot feed against the CURRENT instance. Same
            // reasoning as reading DataChannels fresh each tick: if the device re-synced its
            // channel list, the subscriptions taken at stream start are on an object nothing
            // writes to any more, and the count and the trace would silently stop. Idempotent, so
            // this is a set lookup per channel per tick in the steady state. Every active channel
            // is counted, whether or not it is plotted.
            CountSamplesFrom(channel, run);
            FollowChannel(channel, run);
        }

        // Judge silence on EVERY poll, including ones that found no active channel (#358). This
        // used to reset the counter instead whenever `monitored` was 0, reasoning that with nothing
        // active nothing can produce a sample. True — but the shell is still showing "Streaming N
        // channel(s)", and the reset ran every tick, so once the channels went inactive the watchdog
        // was disarmed for the rest of the session and the screen lied indefinitely. Channels do go
        // inactive under a running stream: a status frame carrying the device's enabled mask resyncs
        // every analog channel's IsEnabled in place (Core 1.8.0), and the Channels and Profiles panes
        // can deactivate them too. What the original gate protected against — tearing down a
        // healthy connection — is handled at the trip instead: see CheckForSilentStream. The one
        // piece of the old gate that is kept, a fresh window when a channel comes back, is the
        // watchdog's: see StreamSilenceWatchdog.
        if (CheckForSilentStream(board, run, monitored) is { Length: > 0 } silent && warning.Length == 0) { warning = silent; }
    }

    /// <summary>
    /// Arms sample counting for a stream that is about to start, on a fresh generation.
    /// </summary>
    /// <remarks>
    /// The handler is built here, once per stream, rather than being a method group, so that it
    /// carries the generation it belongs to. Detaching a handler cannot cancel an invocation that
    /// has already read the channel's delegate field, so a callback from the previous stream can
    /// still run after <see cref="StopCountingSamples"/> — and, if the user restarts quickly
    /// enough, after the total has been reset for the next one. Comparing generations is what
    /// lets that callback tell it is stale and drop its sample instead of crediting it to a
    /// stream it did not belong to.
    /// </remarks>
    /// <param name="boards">The devices of the stream, each with a series for each of its inputs.</param>
    private void BeginCountingSamples(
        List<(MobileConnectedBoard Board, Dictionary<(ChannelType, int), ChannelSeries> SeriesByInput, string LegendSuffix)> boards)
    {
        lock (_countedChannels)
        {
            var generation = Interlocked.Increment(ref _countingGeneration);
            _stallWarningShown = false;
            StallWarning = "";
            // Every published sample goes into its channel's series, at its DEVICE time since the
            // first sample of this stream (#799). Device time, not arrival time: WiFi delivers in
            // bursts, and a UI stall delays nothing here, so the plot's gap rule sees the real
            // spacing of the samples. Published samples only (OnChannelUpdated): a sample the scale
            // expression drops is not drawn, as it is not logged (#540). The map and the origin
            // belong to this stream, so a stale callback cannot draw into the next one.
            var origin = long.MinValue;
            // This flag belongs to this run. A late callback cannot confirm a later recording.
            // Count digital inputs too, but exclude raw samples rejected by scaling (#540).
            var published = false;
            _hasPublishedSample = () => Volatile.Read(ref published);
            // The first device has the watchdog that lives as long as the shell.
            var watchdog = _watchdog;
            foreach (var (board, seriesByInput, legendSuffix) in boards)
            {
                var watch = watchdog;
                board.Run = new BoardRun(
                    watch, (_, _) => CountSample(watch), PlotInto(seriesByInput), seriesByInput, legendSuffix);
                // The watchdog's backstop lives exactly as long as the count it judges: every path
                // that ends a stream already stops the count.
                watch.Start(() => PostToUiThread(OnWatchdogBackstop));
                watchdog = new StreamSilenceWatchdog(_watchdog.Clock);
            }

            OnChannelUpdatedHandler PlotInto(Dictionary<(ChannelType, int), ChannelSeries> seriesByInput) => (sender, sample) =>
            {
                if (Volatile.Read(ref _countingGeneration) != generation) { return; }
                if (!Volatile.Read(ref published)) { Volatile.Write(ref published, true); }
                if (sender is not IChannel { IsOutput: false } channel
                    || !seriesByInput.TryGetValue((channel.Type, channel.Index), out var series)) { return; }
                if (sample.IsScaled)
                {
                    series.ScaledDecimals = sample.ScaledDecimals;
                    if (!ReferenceEquals(series.ScaledUnit, sample.ScaledUnit)) { series.ScaledUnit = sample.ScaledUnit; }
                }
                var ticks = sample.TimestampTicks;
                var start = Interlocked.CompareExchange(ref origin, ticks, long.MinValue);
                if (start == long.MinValue) { start = ticks; }
                series.Append(sample.Value, TimeSpan.FromTicks(ticks - start).TotalSeconds, sample.IsScaled);
                SignalLab.Engine.Log(sample);
            };

            void CountSample(StreamSilenceWatchdog watch)
            {
                // Raised on the Core receive thread, once per channel per streaming frame —
                // 1,600 times a second at 16 channels / 100 Hz — so this must stay a compare, a
                // timestamp and two interlocked writes. Anything touching bound state belongs on
                // the render tick.
                if (Volatile.Read(ref _countingGeneration) != generation) { return; }
                watch.SampleArrived();
                Interlocked.Increment(ref _totalSamples);
            }
        }
    }

    /// <summary>
    /// Runs the watchdog's poll when the render timer has not run it for
    /// <see cref="StreamSilenceWatchdog.BackstopInterval"/> (#601).
    /// </summary>
    /// <remarks>
    /// The render timer is the view's, and the watchdog used to run only when it ticked. If it
    /// stops — starved, throttled, or the view no longer driving it — the stream was never judged,
    /// and the screen claimed a live stream that delivered nothing. This timer is the view-model's
    /// own. It does nothing while the render timer polls normally, and it posts to the UI thread
    /// like the rest of the shell's state changes, so the poll it runs is the same poll on the same
    /// thread.
    /// </remarks>
    private void OnWatchdogBackstop()
    {
        if (!IsStreaming || !RunningBoards.Any(board => board.Run!.Watchdog.IsPollOverdue)) { return; }
        PollActiveSamples();
    }

    /// <summary>
    /// Starts counting <paramref name="channel"/>'s samples toward <see cref="TotalSamples"/>.
    /// Idempotent per channel INSTANCE, so it is safe to call every render tick.
    /// </summary>
    /// <remarks>
    /// The null-handler gate is what makes the render tick's re-arm safe against a teardown
    /// running at the same time. <see cref="HandleStreamLost"/> and
    /// <see cref="HandleConnectionLost"/> can be reached from a device property-change raised on
    /// the Core thread; without the gate, a poll already inside its channel loop could re-attach
    /// a subscription immediately after <see cref="StopCountingSamples"/> had detached it, and
    /// that one would keep counting — and keep this view-model reachable from the channel — for
    /// a stream that is over.
    /// </remarks>
    private void CountSamplesFrom(IChannel channel, BoardRun run)
    {
        lock (_countedChannels)
        {
            if (!RunningBoards.Any(board => ReferenceEquals(board.Run, run))) { return; }
            if (_countedChannels.TryAdd(channel, run))
            {
                channel.SampleReceived += run.SampleHandler;
                channel.OnChannelUpdated += run.PlotHandler;
            }
        }
    }

    private static void Uncount(IChannel channel, BoardRun run)
    {
        channel.SampleReceived -= run.SampleHandler;
        channel.OnChannelUpdated -= run.PlotHandler;
    }

    /// <summary>
    /// Disarms counting, detaches every sample subscription and stops the watchdog's backstop.
    /// Called on every path that ends a stream, so a stopped or lost stream cannot keep advancing
    /// the count.
    /// </summary>
    private void StopCountingSamples()
    {
        lock (_countedChannels)
        {
            // Advance first: this is what makes any callback still in flight a no-op, including
            // the ones the detach below cannot reach.
            Interlocked.Increment(ref _countingGeneration);
            _watchdog.Stop();
            StallWarning = "";
            _hasPublishedSample = null;
            foreach (var board in Boards)
            {
                board.Run?.Watchdog.Stop();
                board.Run = null;
            }
            foreach (var (channel, run) in _countedChannels) { Uncount(channel, run); }
            _countedChannels.Clear();
        }
    }

    /// <summary>
    /// Asks the watchdog whether the stream has gone silent for too long, and acts on a trip.
    /// </summary>
    /// <remarks>
    /// Defence in depth behind the device-level signal, for the case Core cannot see. A TCP socket
    /// whose peer vanished without a FIN or RST stays "connected" locally until a write fails or
    /// keepalive expires, so no transport error is ever raised and
    /// <c>DeviceState.Lost</c> never arrives — the app would sit reporting a live stream over a
    /// frozen plot indefinitely (#99). When the watchdog trips, and why its timing is what it is,
    /// is <see cref="StreamSilenceWatchdog"/>'s business; this method decides what a trip does.
    /// <para>
    /// On Android the render timer <b>does</b> keep firing while the app is backgrounded —
    /// measured, ticks 1.000 s apart with no gap across a 45 s background window (#113). So this
    /// watchdog is armed during background too, and that is the behaviour we want:
    /// </para>
    /// <list type="bullet">
    /// <item>the foreground service keeps the socket alive, samples keep arriving, and the
    /// watchdog stays quiet — verified at 347 poll observations/s through 180 s with the device
    /// asleep (that measurement predates #120, so it is a poll rate, not an acquisition rate);</item>
    /// <item>if the stream dies anyway (an OEM kills the service, the AP drops), samples stop and
    /// the watchdog tears the dead connection down. The user returns to "Lost connection" rather
    /// than a frozen plot, which is the whole point.</item>
    /// </list>
    /// <para>
    /// iOS has no foreground service: it suspends the app soon after it goes to the background
    /// (#981). Nothing runs while it is suspended, and the watchdog does not count that time as
    /// silence. On return the stream continues if samples arrive again within the window; if none
    /// arrive, the status says that the data stopped after the app came back from the background.
    /// </para>
    /// <para>
    /// What a trip does depends on whether any analog channel was still active on the poll that
    /// tripped it (<paramref name="monitoredChannels"/>). With channels active, silence means the
    /// transport is dead, and the connection is dropped. With none active, silence is explained —
    /// nothing is enabled to produce a sample — and says nothing about the transport, so only the
    /// stream is stopped and the user is told why (#358). Either way the screen stops claiming a
    /// live stream that is delivering nothing.
    /// </para>
    /// </remarks>
    /// <param name="monitoredChannels">Active analog input channels seen by this poll.</param>
    /// <returns>The no-data warning of this device, or an empty text.</returns>
    private string CheckForSilentStream(MobileConnectedBoard board, BoardRun run, int monitoredChannels)
    {
        var device = board.Device;
        if (!run.Watchdog.Poll(monitoredChannels > 0, device.RunningStreamingFrequency, out var silentSinceLastSample))
        {
            var silentFor = monitoredChannels > 0 ? run.Watchdog.SilenceInWindow : TimeSpan.Zero;
            return silentFor < StreamStallWatch.WarnAfter(device.RunningStreamingFrequency) ? ""
                : HasSeveralBoards ? StreamStallWatch.Describe(board.Name, device.ConnectionType, silentFor)
                : StreamStallWatch.DescribeOnlyDevice(device.ConnectionType, silentFor);
        }

        var silentSeconds = (int)silentSinceLastSample.TotalSeconds;
        if (monitoredChannels == 0)
        {
            AppLogger.Instance.Warning(
                $"No samples arrived for {silentSeconds} s while streaming, and no input channel " +
                "is enabled any more; stopping the stream.");
            if (RunningBoards.Count() > 1)
            {
                try { device.StopStreaming(); }
                catch (Exception ex) { AppLogger.Instance.Warning(ex, "Mobile: the stream stop failed"); }
                LoseStreamOf(board, "has no enabled channels");
                return "";
            }
            EndRecording("No channels are enabled on the device, so the recording stopped.");
            StopStream();
            Status = "Streaming stopped — no channels are enabled on the device. " +
                     "Pick channels and start again.";
            return "";
        }

        var afterPause = run.Watchdog.IsSilentSincePause;
        AppLogger.Instance.Warning(
            $"No samples arrived for {silentSeconds} s while streaming" +
            (afterPause ? " after the app came back from the background" : "") +
            "; treating the connection as dead.");

        // Drop the connection, not just the stream. A device that delivers nothing for the
        // watchdog's window (eight seconds at 4 Hz or more) is not usefully connected, and the
        // transport underneath cannot be restarted (#99) — offering "Start streaming" on it would
        // just fail silently and re-arm this watchdog. Returning to the device list gives the user
        // the one action that does work: reconnect, which builds a fresh transport.
        LoseBoard(board, afterPause ? "sent no data after the app came back from the background" : null);
        return "";
    }

    /// <summary>
    /// The no-data warning while the stream is silent (#1152), for example "No data for 6 s. Check
    /// the WiFi connection."; empty otherwise. Without the device name, which the device bar shows,
    /// so that it holds in two lines (review of PR #1191). The plot's bottom strip shows it in place
    /// of the sample count (reviews of PR #1162 and #1191), and in portrait the status line shows it
    /// too, in amber (#1183); in landscape the status line is hidden while streaming. While a recording waits
    /// for its first sample, the waiting panel over the plot shows it (review of PR #1191).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusIsStallWarning))]
    private string _stallWarning = "";

    /// <summary>
    /// The status line says the no-data warning now, so it shows in amber, as the warning does in
    /// landscape and on the desktop (#1183). False when a later message took the status line.
    /// </summary>
    public bool StatusIsStallWarning => StallWarning.Length > 0 && Status == StallWarning;

    // Whether the status line shows the no-data warning now (#1152).
    private bool _stallWarningShown;

    /// <summary>
    /// Says that no data arrives, before the watchdog drops the connection, and puts the run
    /// status back when data comes again (#1152). The rule is the desktop's
    /// (<see cref="StreamStallWatch"/>), so both apps warn at the same time.
    /// </summary>
    /// <remarks>
    /// Also while a recording waits for its first sample: at 1 or 2 Hz the watchdog waits 13 or
    /// 23 s (#1183), and "Waiting for the first sample…" alone gave no next step for all that time
    /// (review of PR #1191). The status line is hidden then, so only <see cref="StallWarning"/> is
    /// set, which the waiting panel shows.
    /// </remarks>
    /// <param name="warning">The warning of the first silent device, or an empty text when data arrives.</param>
    private void ShowStallWarning(string warning)
    {
        StallWarning = warning;
        if (IsWaitingForFirstSample) { return; }

        if (StallWarning.Length > 0)
        {
            Status = StallWarning;
            _stallWarningShown = true;
        }
        else if (_stallWarningShown)
        {
            _stallWarningShown = false;
            Status = RunStatus();
        }
    }

    // The channels of the run on now, for the notification (#1018). Set when a stream or an SD log
    // starts, as the status line is.
    private int _runChannelCount;

    private string RunStatus()
    {
        var devices = RunningBoards.Count();
        var rate = RunRate;
        return $"{(IsRecording ? "Recording" : "Streaming")} {CountOf(_runChannelCount, "channel")}" +
            (devices > 1 ? $" from {devices} devices" : "") +
            (rate > 0 ? $" @ {rate} Hz" : "");
    }

    /// <summary>The rate of the run, or 0 when its devices have different rates.</summary>
    private int RunRate
    {
        get
        {
            var rates = RunningBoards.Select(board => board.Device.RunningStreamingFrequency).Distinct().ToList();
            return rates.Count > 1 ? 0 : rates.Count == 1 ? rates[0] : _connected?.RunningStreamingFrequency ?? 0;
        }
    }

    private string ActivityDeviceName => HasSeveralBoards ? $"{Boards.Count} devices" : ConnectedDeviceName;

    private BackgroundActivityKind _activityKind;
    private DateTimeOffset _activitySince;
    private long _activityRunId;

    /// <summary>
    /// What the phone does now, for the notification outside the app (#1018). The same flags the
    /// stream button reads, so the notification cannot say more than the screen does.
    /// </summary>
    internal BackgroundActivity BackgroundActivity => _activityKind switch
    {
        BackgroundActivityKind.None => BackgroundActivity.None,
        BackgroundActivityKind.Connected => new(_activityKind, ActivityDeviceName, 0, 0, _activitySince, _activityRunId),
        _ => new(_activityKind, ActivityDeviceName, _runChannelCount, RunRate, _activitySince, _activityRunId)
        {
            WaitingForFirstSample = IsWaitingForFirstSample,
            RecordingStartedDuringStream = _recordingStartedDuringStream,
        },
    };

    private BackgroundActivityKind ActivityKindNow =>
        _disposed || !IsConnected || _connected is null ? BackgroundActivityKind.None
        : IsLoggingToDevice ? BackgroundActivityKind.LoggingToDevice
        : !IsStreaming ? BackgroundActivityKind.Connected
        : IsRecording ? BackgroundActivityKind.Recording
        : BackgroundActivityKind.Streaming;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(IsConnected):
            case nameof(IsStreaming):
            case nameof(IsWaitingForFirstSample):
            case nameof(IsRecording):
            case nameof(IsLoggingToDevice):
            case nameof(ConnectedDeviceName):
            case nameof(HasSeveralBoards):
                var kind = ActivityKindNow;
                if (kind != _activityKind)
                {
                    _activityKind = kind;
                    _activitySince = DateTimeOffset.Now;
                    _activityRunId = BackgroundActivity.NextRunId();
                }
                BackgroundActivityStatus.Publish(BackgroundActivity);
                break;
            case nameof(ShowRecordingIndicator):
                UpdateRecordingElapsed();
                break;
        }
    }

    /// <summary>
    /// Starts <see cref="RecordingElapsed"/> when REC lights, clears it when REC goes out, and
    /// moves it on at each poll in between. Its text changes once a second.
    /// </summary>
    private void UpdateRecordingElapsed()
    {
        if (!ShowRecordingIndicator)
        {
            _recordingLitAt = null;
            RecordingElapsed = "";
            return;
        }

        _recordingLitAt ??= RecordingClock.GetTimestamp();
        var elapsed = RecordingClock.GetElapsedTime(_recordingLitAt.Value);
        RecordingElapsed = $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
    }

    /// <summary>What the clock button beside "Record in this app" sets.</summary>
    public RecordingPlan RecordingPlan { get; } = new();

    /// <summary>
    /// Ends a recording that is as long as the user asked for. The stream goes on when it was there before the
    /// recording, as on the desktop.
    /// </summary>
    internal void StopRecordingAtItsLength()
    {
        if (IsStartingStream || _recordingLitAt is not { } litAt || !RecordingPlan.IsOver(RecordingClock.GetElapsedTime(litAt))) { return; }
        AppLogger.Instance.AddBreadcrumb("logging", "The recording stops after its planned length");
        if (_recordingStartedDuringStream) { StopRecordingKeepStreaming(); }
        else { StreamToggle(); }
    }

    /// <summary>An alarm during a stream starts the recording, if the user asked for that in the plan or in the alarm.</summary>
    internal void StartRecordingAtAlarm(AlarmViewModel alarm)
    {
        if (!(RecordingPlan.StartsOnAlarm || alarm.CanStartRecording) || !IsStreaming || IsStartingStream || IsRecording) { return; }
        ToggleRecording();
        // Refused, and the user was told. A signal with noise raises its alarm many times in a second.
        if (IsRecording) { return; }
        RecordingPlan.StartsOnAlarm = false;
        alarm.IsRecordingHeld = true;
    }

    /// <summary>
    /// Stop in the notification (#1018): the same path as the Stop button, so a recording is saved.
    /// Only the run the notification showed is stopped (<paramref name="runId"/>). A late tap after
    /// that run ended must not start a new run, which a plain toggle would do, and must not end a
    /// later run either (review of PR #1025). Checked in the posted callback, so a callback still
    /// queued while the user stops and starts again is checked against the new run.
    /// </summary>
    internal void StopRunFromNotification(long runId) => PostToUiThread(() =>
    {
        if (_disposed || IsStartingStream) { return; }
        var shown = BackgroundActivity;
        if (!shown.IsRunning || shown.RunId != runId) { return; }
        AppLogger.Instance.AddBreadcrumb("ui", "Tapped Stop in the notification");
        StreamToggle();
    });

    private void StopDevices()
    {
        // The only device also when it is not in a run: the stop is the way to clear a start that failed.
        foreach (var board in Boards.Where(board => board.Run is not null || !HasSeveralBoards).ToList())
        {
            try { board.Device.StopStreaming(); }
            catch (Exception ex) { AppLogger.Instance.Warning(ex, "Mobile: the stream stop failed"); }
        }
    }

    private void StopStream()
    {
        StopDevices();
        StopCountingSamples();
        IsStreaming = false;
        if (IsConnected) { Status = "Streaming stopped."; }
    }

    /// <summary>
    /// Mirrors the connected device's own state into the shell.
    /// </summary>
    /// <remarks>
    /// The shell used to snapshot <see cref="IsStreaming"/> once when streaming started and never
    /// look again, so a socket that died underneath it left the UI reporting a live stream over a
    /// frozen plot (#99). The device is the authority on both flags; this keeps the shell in step.
    /// Raised on the UI thread by <c>AbstractStreamingDevice</c>, which marshals on our behalf.
    /// </remarks>
    private void OnConnectedDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (BoardOf(sender) is not { } board) { return; }

        var device = board.Device;
        var isSelected = ReferenceEquals(device, _connected);
        switch (e.PropertyName)
        {
            case nameof(AbstractStreamingDevice.IsStreaming):
                if (IsStreaming && board.Run is not null && !device.IsStreaming)
                {
                    // On a drop, the device reports the end of the stream before the end of the
                    // connection. The lost connection is the reason to show (#1283).
                    if (device.IsConnected) { LoseStreamOf(board); }
                    else { LoseBoard(board); }
                }
                break;

            case nameof(AbstractStreamingDevice.IsConnected):
                if (IsConnected && !device.IsConnected)
                {
                    LoseBoard(board);
                }
                break;

            // Not gated on IsConnected: a profile can apply while the device is being listed,
            // before the connect flips IsConnected.
            case nameof(AbstractStreamingDevice.StreamingFrequency):
                OnDeviceRateChangedElsewhere(board);
                break;

            case nameof(AbstractStreamingDevice.Mode):
                RaiseLoggingModeChanged();
                break;

            // The device ended the log itself, or a refused stop left it logging (#628).
            case nameof(AbstractStreamingDevice.IsLoggingToSdCard):
                if (IsLoggingToDevice && isSelected && !device.IsLoggingToSdCard)
                {
                    IsLoggingToDevice = false;
                }
                break;

            // The friendly name arrives with the first status frame, which can come after the
            // connect; the device bar follows it.
            case nameof(AbstractStreamingDevice.ShortLabel):
            case nameof(AbstractStreamingDevice.DeviceVersion):
                board.Name = device.ShortLabel;
                if (IsConnected && isSelected)
                {
                    ShowDeviceIdentity(device);
                }
                break;
        }
    }

    /// <summary>
    /// Fills the device bar from the device: its short label (friendly name, else "Nyquist 1" and the
    /// last four characters of the serial), and the address and firmware under it.
    /// </summary>
    /// <remarks>
    /// Issue #796: the bar showed <see cref="AbstractStreamingDevice.Name"/>, which a connect by IP
    /// sets to the placeholder "DAQiFi @ &lt;IP&gt;", so the IP showed twice and the device's real
    /// name never showed. The label is the one the desktop legend uses (#776).
    /// </remarks>
    private void ShowDeviceIdentity(AbstractStreamingDevice device)
    {
        ConnectedDeviceName = device.ShortLabel;
        ConnectedDeviceDetail = DescribeConnection(device);
    }

    /// <summary>
    /// The stream stopped without the user asking. Stop plotting and say so.
    /// </summary>
    private void HandleStreamLost()
    {
        EndRecording("The device stopped sending data, so the recording stopped.");
        StopCountingSamples();
        IsStreaming = false;
        AppLogger.Instance.AddBreadcrumb(
            "streaming", "Stream lost — device stopped sending data", BreadcrumbLevel.Warning);
        Status = "Streaming stopped — the device stopped sending data. Reconnect to start again.";
    }

    /// <summary>
    /// The device dropped. Return the shell to the device-list state so the user has an obvious
    /// route back, rather than leaving a connected-looking screen wired to nothing.
    /// </summary>
    /// <remarks>
    /// The device is unregistered and torn down because a lost transport cannot be reused —
    /// restarting the stream on it produces no data (#99). A fresh scan-and-connect builds a new
    /// transport, which does work.
    /// </remarks>
    /// <param name="reason">
    /// Why, when it is known better than "lost connection"; the status names the device before it.
    /// </param>
    private void HandleConnectionLost(string? reason = null)
    {
        var lost = _connected;
        var name = lost?.ShortLabel ?? "device";
        var hint = BoardOf(lost)?.ReconnectHint ?? _reconnectHint;
        // The plot card has room for the steps. The status must stay short (see LostConnectionText).
        (reason, var advice, _lostConnectionHint) = lost?.LostToOtherProgram switch
        {
            OtherProgramUse.Known => ("is in use by another program", WaitForTheOtherProgram, WaitForTheOtherProgram),
            OtherProgramUse.SdCard => ("is recording to its SD card", WaitForTheRecording, WaitForTheRecording),
            OtherProgramUse.Possible => ("gave no clear answer", AnotherProgramCanUseIt, WhenNoOtherProgramUsesIt),
            _ => (reason, hint, hint)
        };
        var what = reason is null ? $"Lost connection to {name}" : $"{name} {reason}";
        // Read before ForgetConnectedDevice. The device writes this log itself, so it can go on.
        var logged = IsLoggingToDevice;
        _lostWhileLogging = logged ? lost?.DeviceSerialNo : null;
        // Before ForgetConnectedDevice: IsFirstUse reads it when IsConnected changes.
        _lostConnectionStatus = LostConnectionText(what, advice, logged);

        EndRecording($"{what}, so the recording stopped.");
        StopCountingSamples();
        IsStreaming = false;
        ForgetConnectedDevice();

        if (lost != null) { ReleaseDevice(lost); }

        AppLogger.Instance.AddBreadcrumb(
            "device", $"Connection lost: {name}", BreadcrumbLevel.Error);
        Status = _lostConnectionStatus;
    }

    /// <summary>
    /// The status of a lost connection: what happened, and what to do. Short, because the button that
    /// it names is under it and must stay on the screen (review of PR #1466). The next connect says
    /// where the log is.
    /// </summary>
    public static string LostConnectionText(string what, string reconnectHint, bool loggedToSdCard) =>
        loggedToSdCard
            ? $"{what} while it logged to its SD card. {reconnectHint.TrimEnd('.')} and get the log."
            : $"{what}. {reconnectHint}";

    /// <summary>
    /// True when this view model was disposed while it recorded (#1015). The stop of the stream in
    /// <see cref="Dispose"/> closes the recording, but this view model is no longer on screen, so
    /// its outcome banner is not seen. See <see cref="ShowWhyTheRecordingStoppedAsync"/>.
    /// </summary>
    internal bool RecordingStoppedByDispose { get; private set; }

    /// <summary>The text in front of the outcome of a recording that stopped because the app closed.</summary>
    internal const string AppClosedRecordingPrefix = "The app was closed, so the recording stopped.";

    /// <summary>
    /// Shows, on the shell that replaces <paramref name="previous"/>, why its recording stopped and
    /// what it saved (#1015).
    /// </summary>
    /// <remarks>
    /// Android destroys the activity when the user swipes the app away in Recents. The stream view
    /// then disposes its view model, which stops the stream, ends the recording and disconnects
    /// (#763). The process stays alive, and the next open attaches the same view with a new view
    /// model. Before this, that new view model showed the disconnected start screen and nothing
    /// told the user that the recording had stopped or where it was saved. The banner says
    /// "saving" until <paramref name="previous"/> has its result, then shows that result. A stream
    /// that the user starts before then owns the banner, as with any recording result.
    /// </remarks>
    internal async Task ShowWhyTheRecordingStoppedAsync(MobileShellViewModel previous)
    {
        if (!previous.RecordingStoppedByDispose) { return; }
        var generation = _recordingGeneration;
        RecordingSaved = false;
        RecordingEndedEarly = true;
        IsSavingRecording = true;
        RecordingOutcome = $"{AppClosedRecordingPrefix} Saving the recording…";

        await previous.RecordingSaveTask;

        // Each stream start advances the generation and clears the banner: that stream owns it now.
        if (generation != _recordingGeneration) { return; }
        IsSavingRecording = false;
        RecordingSaved = previous.RecordingSaved;
        RecordingOutcome = $"{AppClosedRecordingPrefix} {previous.RecordingOutcome}";
    }

    /// <summary>
    /// Shows that a recording stopped because the process ended (#1181), which left no view model to
    /// say so. A stream that the user started since then owns the banner.
    /// </summary>
    internal void ShowCutRecording(string notice)
    {
        if (_recordingGeneration != 0 || IsSavingRecording) { return; }
        RecordingEndedEarly = true;
        RecordingSaved = true;
        RecordingOutcome = notice;
    }

    public void Dispose()
    {
        // First, so a connect that completes during or after this teardown is released, not adopted
        // (see AdoptConnectedDevice).
        _disposed = true;
        TakeOverQuestionOverlay.Cancel();
        if (IsRecording) { RecordingStoppedByDispose = true; }
        MobileUsbConnector.AvailabilityChanged -= OnUsbAvailabilityChanged;
        BackgroundActivityStatus.StopRequested -= StopRunFromNotification;
        if (IsScanning) { StopScan(); }
        if (IsStreaming) { StopStream(); }
        // A recording opens before the device streams, so a dispose during the start finds it open
        // with IsStreaming still false, and StopStream did not end it. End it here, so that
        // RecordingSaveTask is this recording's save when the next shell reads it (#1015 review).
        // The start's own EndRecording then does nothing: EndRecording is idempotent.
        EndRecording();
        // Unconditional backstop: StopStream only runs when the shell still believes it is
        // streaming, and a subscription that outlives this view-model would keep a channel —
        // and through it the device — reachable.
        StopCountingSamples();
        SignalLab.Dispose();
        AppSuspension.Suspending -= SignalLab.Alarms.Outputs.Suspend;
        AppSuspension.Resumed -= SignalLab.Alarms.Outputs.Resume;
        SignalLab.Engine.Dispose();
        ClearChannelToggles();
        var devices = Boards.Select(board => board.Device).ToList();
        ForgetConnectedDevice();
        foreach (var device in devices) { ReleaseDevice(device); }
    }

    /// <summary>
    /// Ends the connection to the current device at the user's request, so the board's single TCP
    /// client slot is free for the desktop app or another phone (#598).
    /// </summary>
    /// <remarks>
    /// A running stream is stopped first, the graceful way. A client that goes away while the
    /// board streams leaves the board streaming into a dead socket (daqifi-nyquist-firmware#1072),
    /// so the disconnect must never skip the stop.
    /// <para>
    /// The screen goes back to the disconnected state at once. The socket closes on a pool thread
    /// (<see cref="ReleaseDevice"/>), and the next connect to that board waits for it, so a tap on the same board
    /// straight after Disconnect does not race the old connection for the one slot.
    /// </para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void Disconnect()
    {
        var device = _connected;
        if (device == null) { return; }
        var name = device.ShortLabel;
        AppLogger.Instance.AddBreadcrumb("ui", $"Tapped Disconnect — {name}");

        if (HasSeveralBoards && BoardOf(device) is { } board)
        {
            DisconnectOneOfSeveral(board);
            return;
        }

        if (IsStreaming) { StopStream(); }
        // Backstop, as in Dispose: StopStream runs only while the shell believes it is streaming.
        StopCountingSamples();
        ForgetConnectedDevice();
        ReleaseDevice(device);

        Status = Devices.Count > 0
            ? $"Disconnected from {name}. Tap a device to connect again."
            : $"Disconnected from {name}. Tap Scan to find devices.";
    }

    /// <summary>The other devices stay connected, and a stream goes on with them.</summary>
    private void DisconnectOneOfSeveral(MobileConnectedBoard board)
    {
        // First, while the board still takes a command: nobody looks after an output that an alarm switched.
        SignalLab.Alarms.Outputs.Release(board.Device.DeviceSerialNo);
        if (board.Run is not null && !RunningBoards.Any(other => !ReferenceEquals(other, board))) { StopStream(); }
        else if (board.Run is not null)
        {
            // Out of the run first, so that the end of its stream is not taken for a loss.
            LeaveRun(board);
            try { board.Device.StopStreaming(); }
            catch (Exception ex) { AppLogger.Instance.Warning(ex, "Mobile: the stream stop failed"); }
        }

        DropBoard(board);
        Status = $"Disconnected from {board.Name}." + (IsStreaming ? $" {RunStatus()}" : "");
    }

    /// <summary>Lets go of <paramref name="device"/> when no run is on.</summary>
    private void LetGoOf(AbstractStreamingDevice device)
    {
        if (HasSeveralBoards && BoardOf(device) is { } board)
        {
            DropBoard(board);
            return;
        }

        ForgetConnectedDevice();
        ReleaseDevice(device);
    }

    /// <summary>
    /// Puts the shell in the disconnected state: no adopted device, and nothing left on screen
    /// that names it.
    /// </summary>
    private void ForgetConnectedDevice()
    {
        // First: the cancel below forgets the inputs the connect default is still turning on.
        foreach (var board in Boards) { RememberChannelSet(board.Device); }
        _connectDefault.Cancel();
        CancelChannelChangeWait();
        EndDeviceLogStopConfirmation();
        _connected = null;
        Boards.Clear();
        IsAddingDevice = false;
        IsStreaming = false;
        IsLoggingToDevice = false;
        IsConnected = false;
        // The scan and its messages need the place. The lab then lets go of the channels of this device.
        SignalLab.IsOpen = false;
        SignalLab.SetChannels([]);
        ConnectedDeviceName = "";
        ConnectedDeviceDetail = "";
        CloseDeviceSheet();
        RaiseLoggingModeChanged();
        OnBoardsChanged();
    }

    /// <summary>
    /// Records the set of <paramref name="device"/> as it leaves, so its next connect in this run
    /// turns the same inputs on (#1200). The set is the channels' own active state, which the picker
    /// and the Channels tab both change, plus the inputs the connect default asked for that Core has
    /// not turned on yet: a board that drops while Core holds them keeps them.
    /// </summary>
    /// <remarks>
    /// A channel list that is empty at that moment (a disconnect empties it) is not
    /// a selection, so nothing is recorded and the board keeps the set it had before. A board with
    /// no serial number records nothing (<see cref="ChannelSetMemory.Remember"/>). Best effort.
    /// </remarks>
    private void RememberChannelSet(AbstractStreamingDevice device)
    {
        try
        {
            var channels = device.DataChannels.ToList();
            if (channels.Count == 0) { return; }
            ChannelSets.Remember(
                device.DeviceSerialNo,
                channels.Where(c => c.IsActive).Select(c => (c.Type, c.Index))
                    .Concat(_connectDefault.PendingOf(device)));
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not record the active channels of {device.Name}.");
        }
    }

    /// <summary>
    /// The one teardown every path that lets go of a device uses: a user Disconnect, a lost
    /// connection, a connect that replaces the device, and <see cref="Dispose"/>.
    /// </summary>
    /// <remarks>
    /// Detaches the shell from the device's events, unregisters it from
    /// <see cref="ConnectionManager"/> so the projected panes stop showing it, then disconnects it
    /// off the UI thread, because a wedged transport must not stall the UI.
    /// <para>
    /// Each close starts at once and on its own. A slow close of board A must not hold up the close
    /// of board B: B's single TCP slot would stay taken while the screen says B is disconnected.
    /// The close is kept per endpoint (<see cref="EndpointKey"/>), so a reconnect waits only for the
    /// socket to the SAME board. It is kept for the process, so a reconnect from a newer shell waits
    /// too (<see cref="PendingDeviceReleases"/>).
    /// </para>
    /// </remarks>
    private void ReleaseDevice(AbstractStreamingDevice device)
    {
        device.PropertyChanged -= OnConnectedDevicePropertyChanged;
        // Before the close below waits for a start in progress.
        device.MayRetrySdCardLog = false;
        // As the desktop does: a channel of a closed connection never turns off, so the logger would
        // list it in each later recording of this board. By reference: a connect that ended after its
        // shell closed was never listed, and must not take the channels of the same board from a newer
        // shell.
        var manager = ConnectionManager.Instance;
        if (manager.ConnectedDevices.Any(listed => ReferenceEquals(listed, device))) { manager.ReleaseChannels(device); }
        try { manager.UnregisterConnectedDevice(device); }
        catch (Exception ex) { AppLogger.Instance.Warning(ex, $"Mobile: could not remove {device.Name} from the connected devices"); }

        var key = EndpointKey(device);
        var start = _deviceStart;
        var close = Task.Run(async () =>
        {
            // A start still in progress ends first (#887). A disconnect sent during it could reach
            // the device before the start does, and leave the board streaming into a closed socket
            // (daqifi-nyquist-firmware#1072). Disconnect stops a device that did start.
            await start.ConfigureAwait(false);
            try
            {
                device.Disconnect();
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Warning(ex, $"Mobile: the close of {device.Name} failed");
            }
        });
        PendingDeviceReleases.Process.Add(key, close);
    }

    /// <summary>
    /// The close of the connection to <paramref name="endpoint"/>, or a completed task when there
    /// is none. Internal so a test can wait for one board's teardown.
    /// </summary>
    /// <remarks>
    /// Process-wide, not this shell's own: a shell that replaces this one after Back must wait for
    /// the closes this one started (review of PR #764). See <see cref="PendingDeviceReleases"/>.
    /// </remarks>
    internal Task PendingRelease(string endpoint) => PendingDeviceReleases.Process.For(endpoint);

    /// <summary>
    /// Which board a connection holds a slot on: the IP address for WiFi, and one shared key for
    /// the USB (OTG) port. A device with no address gets a key of its own, so it never makes a
    /// connect to another board wait.
    /// </summary>
    internal static string EndpointKey(AbstractStreamingDevice device) =>
        device.ConnectionType == ConnectionType.Usb ? UsbEndpoint
        : !string.IsNullOrWhiteSpace(device.IpAddress) ? device.IpAddress.Trim()
        : $"device:{RuntimeHelpers.GetHashCode(device)}";

    internal const string UsbEndpoint = "usb";

    /// <summary>
    /// The longest a connect waits for the previous socket to the same board to close. A board that
    /// never answers the close must not block the reconnect for ever.
    /// </summary>
    internal TimeSpan ReleaseWaitLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Waits, for <see cref="ReleaseWaitLimit"/> at most, until the last connection to
    /// <paramref name="endpoint"/> has closed. The Nyquist accepts one TCP client, so a reconnect
    /// that starts while the old socket is still open is refused. A close to a different board is
    /// not waited for.
    /// </summary>
    internal async Task WaitForPendingReleaseAsync(string endpoint)
    {
        var pending = PendingRelease(endpoint);
        if (pending.IsCompleted) { return; }
        try { await pending.WaitAsync(ReleaseWaitLimit); }
        catch (TimeoutException)
        {
            AppLogger.Instance.AddBreadcrumb(
                "device", "Previous connection to this device still closing; connecting anyway", BreadcrumbLevel.Warning);
        }
        catch { /* the release logs its own failures */ }
    }

    /// <summary>
    /// The second line of the connected device bar: the firmware version and the address (IP for
    /// WiFi, "USB" for OTG), as far as the device has reported them. The firmware is first, so that
    /// a line too long for a phone cuts the address, not the firmware (#1020). The address is left
    /// out when the bar's first line already is the address (a device that has not reported a name
    /// or a serial), so it shows once (#796).
    /// </summary>
    internal static string DescribeConnection(AbstractStreamingDevice device)
    {
        var parts = new List<string>(2);
        var firmware = device.Metadata.FirmwareVersion;
        if (!string.IsNullOrWhiteSpace(firmware)) { parts.Add($"FW {firmware}"); }
        var address = device.ConnectionType == ConnectionType.Usb ? "USB" : device.DisplayIdentifier;
        if (!string.IsNullOrWhiteSpace(address) && address != device.ShortLabel) { parts.Add(address); }
        return parts.Count == 0 ? "Connected" : string.Join("  •  ", parts);
    }
}

public partial class MobileDeviceItem : ObservableObject
{
    private readonly MobileShellViewModel _owner;

    public MobileDeviceItem(MobileShellViewModel owner, IDeviceInfo device, string key)
    {
        _owner = owner;
        Device = device;
        Key = key;
    }

    /// <summary>
    /// What the device said about itself in its discovery reply: host name, serial number,
    /// firmware revision and the data port it ADVERTISES, which the connect uses.
    /// </summary>
    public IDeviceInfo Device { get; }
    public string Key { get; }
    /// <summary>
    /// The row title: the label the device keeps after it connects. That is the friendly name the
    /// reply gives (daqifi-core#1092), or "Nyquist 1 E898" when the reply gives a known type and a
    /// serial, else the host name it reported (issue #816). The same
    /// rule as the desktop connect dialog (<see cref="DeviceLabels.ForDiscovery(string?, Daqifi.Core.Device.DeviceType, string?, string)"/>).
    /// </summary>
    public string Name => DeviceLabels.ForDiscovery(Device.FriendlyName, Device.Type, Device.SerialNumber, HostName);

    public string Ip => Device.IpAddress?.ToString() ?? "";

    /// <summary>
    /// The grey line: the host name when the title no longer shows it, then the address. The port
    /// shows only when it is not the default 9760. The card shows "Connect" apart from this
    /// line, so a narrow phone cuts the address, not the call to action (#867).
    /// </summary>
    public string Detail =>
        $"{(Name == HostName ? "" : HostName + " · ")}{Ip}" +
        (Device.Port == CoreDeviceFactory.DefaultTcpDataPort ? "" : $":{Device.Port}");

    /// <summary>The host name from the discovery reply, or a placeholder when it sent none.</summary>
    private string HostName => string.IsNullOrWhiteSpace(Device.Name) ? "DAQiFi Device" : Device.Name;

    private bool CanConnect => _owner.CanConnect;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task Connect() => _owner.ConnectAsync(this);
}

/// <summary>
/// One analog input in the Live Graph's "Channels to stream" picker (#838). It shows and changes
/// the channel's own <see cref="IChannel.IsActive"/>, the same state the Channels tab shows, so the
/// two screens cannot disagree and Start streams exactly what both of them show.
/// </summary>
/// <remarks>
/// A check goes to the device as the Channels tab's tap does (<see cref="IStreamingDevice.AddChannel"/>
/// or <see cref="IStreamingDevice.RemoveChannel"/>), and the box then shows the device's state. Core
/// may hold the command behind another operation and record the change later; the device announces
/// it then, and the box follows.
/// </remarks>
public sealed class ChannelToggle : ObservableObject, IDisposable
{
    private readonly IStreamingDevice _device;
    private readonly Action? _pickedByHand;

    public ChannelToggle(IStreamingDevice device, IChannel channel, Action? pickedByHand = null)
    {
        _device = device;
        _pickedByHand = pickedByHand;
        Channel = channel;
        if (channel is INotifyPropertyChanged source) { source.PropertyChanged += OnChannelPropertyChanged; }
    }

    public IChannel Channel { get; }

    /// <summary>The channel's current name, so a rename on the Channels tab shows here too.</summary>
    public string Name => Channel.Name;

    public int Index => Channel.Index;

    /// <summary>Whether the channel is active on the device: the set Start streams.</summary>
    public bool IsSelected
    {
        get => Channel.IsActive;
        set
        {
            if (value != Channel.IsActive)
            {
                _pickedByHand?.Invoke();
                if (value) { _device.AddChannel(Channel); }
                else { _device.RemoveChannel(Channel); }
            }
            // The device's state, not the tap: a refused or held change leaves the box as it was.
            OnPropertyChanged();
        }
    }

    private void OnChannelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IChannel.IsActive)) { OnPropertyChanged(nameof(IsSelected)); }
        else if (e.PropertyName == nameof(IChannel.Name)) { OnPropertyChanged(nameof(Name)); }
    }

    public void Dispose()
    {
        if (Channel is INotifyPropertyChanged source) { source.PropertyChanged -= OnChannelPropertyChanged; }
    }
}
