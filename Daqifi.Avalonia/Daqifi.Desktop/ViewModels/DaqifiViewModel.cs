using System.Globalization;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile; // MobileAboutViewModel.SupportUri: one support page for both heads
using Daqifi.Desktop.Assistant;
using Daqifi.SignalLab;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Configuration;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.DiskSpace;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.UpdateVersion;
using Daqifi.Desktop.View;
using Daqifi.Desktop.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Core.Device.SdCard;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.ViewModels;

public partial class DaqifiViewModel : ObservableObject, IFirmwareUpdateShell, ILoggedDataHost, IDiskSpaceMonitorHost, IChannelSelectionHost, ILoggingRunHost, IDisposable
{
    private readonly AppLogger _appLogger = AppLogger.Instance;

    /// <summary>
    /// The same <see cref="Microsoft.Extensions.Logging"/> logger handed to the firmware
    /// coordinator, kept so the connect-time WiFi chip-info probe reports through the same channel
    /// the during-a-flash probe does rather than discarding Core's per-attempt diagnostics.
    /// Production routes it back into <c>DAQifiAppLog.log</c> via <see cref="AppLoggerLoggerProvider"/>.
    /// </summary>

    #region Private Variables
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyDrawerOpen))]
    private bool _isNotificationsOpen;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyDrawerOpen))]
    private bool _isLogSummaryOpen;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyDrawerOpen))]
    private bool _isLiveGraphSettingsOpen;
    /// <summary>
    /// Staged edit buffer for the NAME field in the Devices drawer, seeded from the selected
    /// device's current <see cref="IStreamingDevice.FriendlyName"/> when the drawer opens
    /// (see <c>DevicesPaneViewModel.OpenSettings</c>) and re-seeded whenever the device reports
    /// a new value (<see cref="OnSelectedDeviceChanged"/>) — unless the user has started typing
    /// (<see cref="_pendingFriendlyNameDirty"/>), so an in-progress edit is never clobbered by a
    /// FriendlyName update that arrives asynchronously after the drawer opens. Only written to
    /// the device when <see cref="SetFriendlyName"/> is invoked.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SetFriendlyNameCommand))]
    private string? _pendingFriendlyName;

    /// <summary>
    /// True once the user has edited <see cref="PendingFriendlyName"/> by hand — blocks
    /// <see cref="SeedPendingFriendlyName"/> from overwriting an in-progress edit when the
    /// device's <see cref="IStreamingDevice.FriendlyName"/> changes. Reset whenever the buffer is
    /// (re)seeded programmatically.
    /// </summary>
    private bool _pendingFriendlyNameDirty;

    /// <summary>Guards <see cref="OnPendingFriendlyNameChanged"/> during a programmatic seed.</summary>
    private bool _isSeedingPendingFriendlyName;

    [ObservableProperty]
    private bool _friendlyNameApplied;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFriendlyNameError))]
    private string? _friendlyNameError;

    /// <summary>
    /// True when <see cref="FriendlyNameError"/> has a message to display.
    /// Used to toggle visibility of the inline error row in the Devices drawer.
    /// </summary>
    public bool HasFriendlyNameError => !string.IsNullOrEmpty(FriendlyNameError);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyDrawerOpen))]
    private bool _isAppSettingsOpen;

    // In-pane confirm overlay (delete confirmations, etc.). The reusable ConfirmOverlayViewModel
    // owns the bound state, the affirmative/negative commands, and the awaitable ShowAsync
    // (issue #592); the LoggedDataPane overlay binds ConfirmOverlay.*. It replaces the MahApps
    // MessageDialog (white card / blue theme) which clashed with the dark, tile-based design system.

    /// <summary>
    /// Backs the in-pane confirm overlay. Bound by the LoggedDataPane confirm overlay via
    /// <c>ConfirmOverlay.IsOpen</c> / <c>ConfirmOverlay.Title</c> / <c>ConfirmOverlay.Message</c> /
    /// <c>ConfirmOverlay.AffirmativeLabel</c> / <c>ConfirmOverlay.AffirmativeIsDestructive</c> and
    /// the affirmative/negative button commands.
    /// </summary>
    public ConfirmOverlayViewModel ConfirmOverlay { get; } = new();

    private SettingsViewModel? _appSettings;

    /// <summary>
    /// Lazily-constructed view model backing the app settings drawer. Deferring
    /// construction avoids touching <see cref="DaqifiSettings.Instance"/> (which
    /// performs filesystem IO in its constructor) until the drawer is opened.
    /// </summary>
    public SettingsViewModel AppSettings => _appSettings ??= new SettingsViewModel();

    [ObservableProperty]
    private int _width = 800;

    [ObservableProperty]
    private int _height = 600;
    private int _selectedIndex;
    private readonly IDialogService _dialogService;

    [ObservableProperty]
    // Issue #643: the drawer commands that talk to the device need a selected device.
    [NotifyCanExecuteChangedFor(nameof(SetFriendlyNameCommand))]
    // The RATE chip reads the selected device's rate, so selecting a different device moves it.
    [NotifyPropertyChangedFor(nameof(SelectedStreamingFrequency))]
    private IStreamingDevice? _selectedDevice;

    [ObservableProperty]
    private bool _isDebugModeEnabled;

    [ObservableProperty]
    private DebugDataCollection _debugData = new();
    private bool _canToggleLogging;
    private readonly IDbContextFactory<LoggingContext>? _loggingContextFactory;

    private CancellationTokenSource? _friendlyNameAppliedCts;
    private DispatcherTimer? _loggingElapsedTimer;
    private RunClock? _runClock;

    /// <summary>
    /// Reads the Live Graph legend's values 4 times a second, and runs only while a session streams.
    /// </summary>
    private DispatcherTimer? _legendValueTimer;
    internal const int LEGEND_VALUE_INTERVAL_MS = 250;

    /// <summary>
    /// The clock <see cref="LoggingElapsed"/> is measured with during a stream. Monotonic, so a
    /// wall-clock change during a run cannot move it. A seam only so the tests can drive time;
    /// nothing in the app assigns it.
    /// </summary>
    internal TimeProvider LoggingClock = TimeProvider.System;

    /// <summary>
    /// The same for a log to the SD card. The device logs on while the computer sleeps, so this
    /// clock counts the sleep too, as the one that finds a log that ended early
    /// (<see cref="AbstractStreamingDevice.SdLogClock"/>).
    /// </summary>
    internal TimeProvider SdLogClock = ClockThroughSleep.Default;
    #endregion

    #region Properties

    private readonly ObservableCollection<Profile> _fallbackProfiles = [];

    public ObservableCollection<IStreamingDevice> ConnectedDevices { get; } = [];
    public ObservableCollection<Profile> Profiles => TryGetLoggingManager()?.SubscribedProfiles ?? _fallbackProfiles;

    public ObservableCollection<Notifications> NotificationList => _notificationCenter.Notices;

    private readonly NotificationCenter _notificationCenter = new();

    internal PreviousVersionImportOffer PreviousVersionImportOffer { get; }

    /// <summary>
    /// The number on the bell's badge. <see cref="OnNotificationListCollectionChanged"/> announces it
    /// on every change of the list.
    /// </summary>
    public int NotificationCount => NotificationList.Count;

    /// <summary>
    /// True when there is at least one notification. Drives the notifications flyout's list /
    /// empty-state swap, the same way <see cref="HasLoggingSessions"/> drives the Logged Data pane's.
    /// </summary>
    public bool HasNotifications => NotificationCount > 0;

    /// <summary>The firmware of the selected device: its update, its WiFi module, and the newest release.</summary>
    public FirmwareUpdateViewModel Firmware { get; }

    /// <summary>The sessions on this computer: the list, its search, and what the user does with a session.</summary>
    public LoggedDataViewModel LoggedData { get; }

    /// <summary>
    /// The shell's one <see cref="SessionStoreGate"/> (#682). DEVICE LOGS (which gets it at
    /// construction), IMPORT SD LOG and the import of earlier sessions claim an import from it, and
    /// DELETE ALL claims the store from it.
    /// </summary>
    private readonly SessionStoreGate _sessionStore = new();

    public ObservableCollection<IChannel> ActiveChannels { get; } = [];
    public ObservableCollection<IChannel> ActiveInputChannels { get; } = [];

    /// <summary>
    /// The Live Graph legend's rows: <see cref="ActiveInputChannels"/>, each with its live value.
    /// </summary>
    public ObservableCollection<LegendChannelViewModel> LegendChannels { get; } = [];
    private SignalLabEngine? _signalLabEngine;

    public PlotLogger Plotter { get; private set; }

    /// <summary>The spectrum panel of the Live Graph (docs/signal-lab.md). Null until the app has started.</summary>
    public SignalLabViewModel? SignalLab { get; internal set; }

    private AssistantViewModel? _assistant;

    /// <summary>The access for an AI assistant. Off until the user turns it on.</summary>
    public AssistantViewModel Assistant => _assistant ??= new AssistantViewModel(this);
    public DatabaseLogger DbLogger { get; internal set; }
    public SummaryLogger SummaryLogger { get; private set; }

    private void RaiseRunStateChanged()
    {
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(IsPreviewing));
    }

    /// <summary>
    /// The Live Graph header's START/STOP button (#845). START streams to the live plot with no
    /// session; STOP ends the run, and closes the session if one is recording.
    /// </summary>
    /// <remarks>
    /// Not in Log to Device mode: the samples stay on the device's SD card, so there is nothing to
    /// preview, and the header hides the button.
    /// </remarks>
    [RelayCommand]
    private void ToggleStream()
    {
        if (IsLogging)
        {
            IsLogging = false;
            return;
        }

        if (IsLogToDeviceMode)
        {
            return;
        }

        Run.StartPreview();
    }

    public bool CanToggleLogging
    {
        get => _canToggleLogging;
        private set
        {
            _canToggleLogging = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanToggleRecording));
        }
    }

    // A preview whose last input changed direction must still offer STOP, but cannot start REC.
    public bool CanToggleRecording => CanToggleLogging && (!IsPreviewing || ActiveInputChannels.Count > 0);

    /// <summary>
    /// The accessible name of the top bar's bell button (#630). The button shows only an icon and
    /// the unread badge, so the name Avalonia derived from its content was the badge text: VoiceOver
    /// read the button as "0".
    /// </summary>
    public string NotificationsButtonName => NotificationsButtonNameFor(NotificationCount);

    /// <summary>"Notifications", and the unread count when there is one.</summary>
    internal static string NotificationsButtonNameFor(int unread) =>
        unread > 0 ? $"Notifications, {unread} unread" : "Notifications";

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            _selectedIndex = value;
            CloseFlyouts();
            // Cancel any pending confirm overlay so its awaiter (e.g. an in-flight
            // delete) doesn't get stranded when the user navigates away from the
            // pane that owns the overlay.
            ConfirmOverlay.Cancel();
            // The same for a firmware update that is being prepared: the Devices pane that shows its
            // prompt detaches on a tab change, and a "yes" must never arrive for a prompt the user
            // can no longer see — nor a prompt open later for a lookup that finishes now (#564).
            Firmware.CancelFirmwareUpdatePreparation();
            OnPropertyChanged();
        }
    }

    #region The section of a device drawer that a notification opens (issue #569)
    /// <summary>The <see cref="SelectedIndex"/> of the Devices tab in <c>MainWindow.axaml</c>.</summary>
    internal const int DevicesTabIndex = 3;

    private DeviceSectionRequest? _pendingDeviceSection;

    /// <summary>A request to open the drawer of the device with <paramref name="Serial"/> at <paramref name="Section"/>.</summary>
    internal sealed record DeviceSectionRequest(string Serial, DeviceDrawerSection Section);

    /// <summary>
    /// Raised when <see cref="ShowFirmwareSection"/> or <see cref="ShowNetworkSection"/> asks for a
    /// section of a device's drawer. A Devices pane that is on screen takes the request with
    /// <see cref="TakeDeviceSectionRequest"/>; a pane built after the request takes it when it is built.
    /// </summary>
    internal event EventHandler? DeviceSectionRequested;

    /// <summary>
    /// Opens the Devices tab and asks the Devices pane to open <paramref name="device"/>'s drawer at
    /// its FIRMWARE section. The tab change also closes the notifications flyout.
    /// </summary>
    /// <remarks>
    /// The request carries the serial, not the device object: a device that reconnected since the
    /// notification was made is a new wrapper with the same serial.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public void ShowFirmwareSection(IStreamingDevice device) => ShowDeviceSection(device, DeviceDrawerSection.Firmware);

    /// <summary>
    /// Opens the Devices tab and asks the Devices pane to open <paramref name="device"/>'s drawer at
    /// its NETWORK section (issue #644), the same way as <see cref="ShowFirmwareSection"/>.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public void ShowNetworkSection(IStreamingDevice device) => ShowDeviceSection(device, DeviceDrawerSection.Network);

    private void ShowDeviceSection(IStreamingDevice device, DeviceDrawerSection section)
    {
        _pendingDeviceSection = string.IsNullOrWhiteSpace(device.DeviceSerialNo)
            ? null
            : new DeviceSectionRequest(device.DeviceSerialNo, section);
        SelectedIndex = DevicesTabIndex;
        DeviceSectionRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Returns the pending drawer-section request and clears it, or <c>null</c> when none is pending.</summary>
    internal DeviceSectionRequest? TakeDeviceSectionRequest()
    {
        var request = _pendingDeviceSection;
        _pendingDeviceSection = null;
        return request;
    }
    #endregion

    /// <summary>
    /// The device the header RATE chip describes and the Devices drawer's FREQUENCY slider writes
    /// to: the one the drawer was last opened on, or — before any drawer has been opened — the
    /// first connected device.
    /// </summary>
    /// <remarks>
    /// One chip, possibly several devices, so it has to name one of them. The selected device is
    /// the only honest answer available: <see cref="SelectedDevice"/> is set by
    /// <c>DevicesPaneViewModel.OpenSettings</c> and is already the device this property's setter
    /// writes to, so the chip now states the rate of the device whose rate the user can change
    /// from here. The fallback is what a fleet of one needs — the chip has to read something
    /// before the user has opened any drawer, and with one device connected there is no ambiguity
    /// about which. Selecting a different device moves the chip to that device's rate; the chip is
    /// a readout of one device, not of the fleet.
    /// <para>
    /// The selection is only honoured while the device is still connected, and that check is not
    /// belt-and-braces. Only <see cref="DisconnectDeviceCommand"/> clears
    /// <see cref="SelectedDevice"/>; every automatic removal — physical unplug, WiFi timeout, a
    /// device the watcher drops — rebuilds <see cref="ConnectedDevices"/> without touching it, and
    /// <c>DevicesPaneViewModel.Rebuild</c> closes the drawer by clearing its own tile only. Without
    /// the membership test the chip would go on reading, and this property's setter go on writing,
    /// a wrapper that is no longer attached to anything, while the device that is still connected
    /// went unreported. Reference identity, not <c>Contains</c>: a device's value equality moves as
    /// its own fields do, so equality is not an identity test here (see
    /// <see cref="ForgetSdState"/>).
    /// </para>
    /// <para>
    /// Deliberately not an aggregate. Nothing in this app runs one session per device at different
    /// rates and then needs a summary of them: the rate is per device, the chip has room for one
    /// number, and a "fleet rate" abstraction with one caller would be more machinery than the
    /// screen has meaning for.
    /// </para>
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    private IStreamingDevice? RateChipDevice =>
        ConnectedDevices.Any(connected => ReferenceEquals(connected, SelectedDevice))
            ? SelectedDevice
            : ConnectedDevices.FirstOrDefault();

    /// <summary>
    /// Gets or sets the streaming rate shown on the Live Graph header's RATE chip, read straight
    /// off <see cref="RateChipDevice"/>: the rate the device runs at while it streams, and the rate
    /// set for the next start while it does not. The setter sets the rate for the next start.
    /// </summary>
    /// <remarks>
    /// A read-through, not a cached copy. The rate is the device's to change and it does change it:
    /// <c>StreamRate.PrepareStart</c> lowers the rate of each
    /// start to what the enabled channel set can sustain (7746 Hz for one analog input on the
    /// bench Nq1, against a 22000 Hz advertised ceiling), and
    /// <c>StreamRate.HoldToCeiling</c> lowers it when a re-described device moves that ceiling.
    /// A copy written only by this setter therefore stated the rate the user last asked for while
    /// the session recorded at another one (issue #282). The lowered rate is
    /// <c>RunningStreamingFrequency</c>, and after the stop the chip shows the rate set again
    /// (#1254). <see cref="OnDeviceStateChanged"/> announces this property when any connected
    /// device moves either rate.
    /// <para>
    /// The device holds what it is given to its own 1..<c>MaxStreamingFrequency</c> range, so the
    /// value read back is not always the one written; the setter announces unconditionally. That does
    /// not move a two-way control back to a rate that it already had: a number box does it with
    /// <see cref="Daqifi.Avalonia.Views.KeptNumber"/>.
    /// </para>
    /// </remarks>
    public int SelectedStreamingFrequency
    {
        get => RateChipDevice?.RunningStreamingFrequency ?? 0;
        set
        {
            if (value < 1) { return; }

            // Use IsLogging (not LoggingManager.Active) so the guard also blocks
            // changes when a connected device is reporting SD-card logging without
            // the local toggle ever having been flipped — e.g. on reconnect to a
            // device that's still logging from a previous desktop session.
            // No dialog (issue #773): the drawer disables its FREQUENCY control and says why while
            // logging, so this guard is a safety net, not the user's answer. A refused write is
            // announced too.
            if (IsLogging)
            {
                OnPropertyChanged();
                return;
            }

            if (RateChipDevice is not { } device) { return; }

            device.StreamingFrequency = value;

            // The user's choice, as the device holds it, is the rate the next connect starts at
            // (#770). Only this setter records it: a profile and the ceiling clamp write the device
            // directly, so neither replaces the choice.
            StreamingFrequencyMemory.RememberStreamingFrequency(device.DeviceSerialNo, device.StreamingFrequency);
            OnPropertyChanged();
        }
    }

    private DaqifiSettings? _streamingFrequencyMemory;

    /// <summary>
    /// Where <see cref="SelectedStreamingFrequency"/> records the rate the user chose (#770).
    /// <see cref="DaqifiSettings.Instance"/>, resolved on the first choice because its
    /// constructor reads a file; a test sets its own.
    /// </summary>
    internal DaqifiSettings StreamingFrequencyMemory
    {
        get => _streamingFrequencyMemory ??= DaqifiSettings.Instance;
        set => _streamingFrequencyMemory = value;
    }

    internal static Window? GetMainWindow()
        => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } main }
            ? main
            : null;

    /// <summary>
    /// The mode, the SD card format and the SD state of the connected devices. The shell passes on
    /// the values that the views and the tools bind, and announces their changes.
    /// </summary>
    private readonly LoggingDevices _loggingDevices;

    public string SelectedLoggingMode
    {
        get => _loggingDevices.SelectedLoggingMode;
        set => _loggingDevices.SelectedLoggingMode = value;
    }

    public bool IsLogToDeviceMode => _loggingDevices.IsLogToDeviceMode;

    public SdCardLogFormat SelectedSdCardLogFormat
    {
        get => _loggingDevices.SelectedSdCardLogFormat;
        set => _loggingDevices.SelectedSdCardLogFormat = value;
    }

    /// <summary>
    /// True when a connected device logs to its SD card. The Live Graph then shows its "Logging to
    /// Device" panel in place of the plot, which gets no samples in that mode.
    /// </summary>
    public bool IsSdCardLoggingActive => _loggingDevices.IsSdCardLoggingActive;

    public DeviceLogsViewModel DeviceLogsViewModel { get; private set; }

    // Re-add properties for manually instantiated commands
    public ICommand ToggleChannelVisibilityCommand { get; private set; }
    public ICommand ToggleLoggedSeriesVisibilityCommand { get; private set; }
    #endregion

    #region Constructor
    /// <summary>
    /// Initializes a new instance of the view model using services from the desktop application container.
    /// </summary>
    public DaqifiViewModel() : this(
        App.ServiceProvider.GetRequiredService<IDialogService>(),
        App.ServiceProvider?.GetService<IFirmwareUpdateService>(),
        App.ServiceProvider?.GetService<IFirmwareDownloadService>(),
        App.ServiceProvider?.GetService<ILogger<FirmwareUpdateService>>(),
        loggingContextFactory: App.ServiceProvider?.GetService<IDbContextFactory<LoggingContext>>())
    {
    }

    /// <summary>
    /// Initializes a new instance of the main desktop view model.
    /// </summary>
    /// <param name="dialogService">Dialog service used for modal and flyout dialogs.</param>
    /// <param name="firmwareUpdateService">Firmware update service for PIC32 updates.</param>
    /// <param name="firmwareDownloadService">Firmware download service for package acquisition.</param>
    /// <param name="firmwareLogger">Logger used when creating the default firmware update service.</param>
    /// <param name="canFlashWifiModule">Whether this computer can flash the WiFi module; null asks the platform. For a test.</param>
    public DaqifiViewModel(
        IDialogService dialogService,
        IFirmwareUpdateService? firmwareUpdateService = null,
        IFirmwareDownloadService? firmwareDownloadService = null,
        ILogger<FirmwareUpdateService>? firmwareLogger = null,
        IDbContextFactory<LoggingContext>? loggingContextFactory = null,
        bool? canFlashWifiModule = null)
    {
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _loggingContextFactory = loggingContextFactory;
        _loggingDevices = new LoggingDevices(ConnectedDevices, _notificationCenter, _appLogger, this);
        _loggingDevices.PropertyChanged += (_, e) => OnPropertyChanged(e);
        Run = new LoggingRun(ConnectedDevices, _loggingDevices, _sessionStore, _appLogger, this);
        Run.PropertyChanged += (_, e) => OnPropertyChanged(e);
        NetworkSettings = new NetworkSettingsEditor(() => IsDeviceSetupLockedByRun);

        Firmware = new FirmwareUpdateViewModel(
            this, _notificationCenter, dialogService, _appLogger, firmwareUpdateService, firmwareDownloadService, firmwareLogger, canFlashWifiModule);

        LoggedData = new LoggedDataViewModel(this, Run, _loggingDevices, _sessionStore, GetLoggingContextFactory, dialogService, _appLogger);
        LoggedData.PropertyChanged += OnLoggedDataPropertyChanged;

        // Track device-side logging/streaming state so the toggle and the Live Graph
        // overlay reflect what's *actually* happening, not just what the user clicked.
        // This catches cases like reconnecting to a device that's still SD-logging from
        // a previous desktop session, where Run.IsOn would otherwise stay false.
        ConnectedDevices.CollectionChanged += OnConnectedDevicesCollectionChanged;

        NotificationList.CollectionChanged += OnNotificationListCollectionChanged;
        PreviousVersionImportOffer = new PreviousVersionImportOffer(_notificationCenter.NewSlot(), _sessionStore);

        // Daqifi.Desktop.App is the startup host in the Avalonia port (not an Application
        // subclass); App.IsStarted stands in for WPF's `Application.Current as App` null test
        // (false in unit-test hosts, true in the running app).
        if (App.IsStarted)
        {
            // One-time host initialization: build the loggers (including the dark-themed Plotter),
            // register commands, and wire the long-lived singleton subscriptions. This runs on the
            // FIRST construction — the live view model is the one bound to the window (see
            // MainWindow.xaml.cs), so deferring init to a hypothetical later construction would leave
            // Plotter null and the Live Graph PlotView would paint OxyPlot's default white background in
            // the empty state. The guard flag is set only after the body completes (see end of the try),
            // so a failed init is not marked "done": doing so would strand Plotter/DbLogger null while
            // blocking any retry, and DbLogger is dereferenced unconditionally via ILoggingSessionListHost.
            if (!App.IsWindowInit)
            {
                try
                {
                    RegisterCommands();

                    // Manage connected streamingDevice list
                    ConnectionManager.Instance.PropertyChanged += UpdateUi;

                    // Manage data for plotting
                    LoggingManager.Instance.PropertyChanged += UpdateUi;
                    LoggedData.AttachCollection(LoggingManager.Instance.LoggingSessions);
                    // The grid lines, precision, time window and time labels the user chose last
                    // run; the defaults (10 s, "Time ago", minor grid lines off) on a new install (#499).
                    Plotter = new PlotLogger(LiveGraphSettingsStore.CreateDefault());
                    Plotter.PropertyChanged += OnPlotChanged;
                    LoggingManager.Instance.AddLogger(Plotter);

                    _signalLabEngine = new SignalLabEngine();
                    LoggingManager.Instance.AddLogger(_signalLabEngine);
                    SignalLab = new SignalLabViewModel(_signalLabEngine, Plotter, SignalLabSettingsStore.CreateDefault());
                    SignalLab.Alarms.Outputs.Pins = static () => ConnectionManager.Instance.ConnectedDevices.SelectMany(d => d.DataChannels.ToList());
                    SignalLab.SetChannels(ActiveInputChannels);
                    SignalLab.Alarms.Raised += StartRecordingAtAlarm;
                    AlarmsInBell.Show(SignalLab.Alarms, _notificationCenter.NewSlot, line => _appLogger.Information(line));

                    // Database logging
                    DbLogger = new DatabaseLogger(GetLoggingContextFactory());
                    DbLogger.SavingFaultChanged += fault => Dispatcher.UIThread.Post(() => ShowSavingFault(fault));
                    DbLogger.RecordingGone += LoggedData.OnPlottedRecordingGone;
                    LoggingManager.Instance.RecordingReplaced += LoggedData.OnRecordingReplaced;
                    LoggingManager.Instance.AddLogger(DbLogger);

                    // Device Logs View Model
                    // Shares the shell's gate, so its imports and DELETE ALL never overlap (#682).
                    // And its confirm overlay, which the Logged Data pane draws over this list too.
                    DeviceLogsViewModel = new DeviceLogsViewModel(_sessionStore) { ConfirmOverlay = ConfirmOverlay };
                    // Open session on its import dialog (#1214). Here and not in the pane: the user
                    // can go to another tab while the file imports, and an unloaded pane hears nothing.
                    DeviceLogsViewModel.OpenSessionRequested += session => _ = OpenImportedSessionAsync(session);

                    // The profiles file is read by LoggingManager.Instance as it is created, on
                    // every head (#544) — not here, which only the desktop ever reached.

                    // Notifications. The first update check waits AppUpdateViewModel.StartupDelay,
                    // so it does not run at the same time as device discovery (#346). An offer then
                    // has no Install button while logging, a firmware write or an SD card transfer
                    // runs, and gets it back when that ends (#348).
                    _ = AppUpdate.RunAsync();

                    // Startup moved an unreadable database aside — say so, or the Logged Data pane
                    // is simply empty with no explanation of where the sessions went.
                    ReportQuarantinedDatabase();

                    // #540: a channel's scale expression had no valid result for a sample, and the
                    // app dropped it. Said once per channel per session, here in the bell.
                    AbstractChannel.ScaleResultsRejected += OnScaleResultsRejected;

                    // #595: Core found a gap in a device's stream, so samples are missing. Said
                    // once per device per session, here in the bell.
                    AbstractStreamingDevice.StreamGapDetected += OnStreamGapDetected;

                    // #353: data no longer follows elevation into %ProgramData%. If sessions are
                    // still there, offer to bring them over (checked in the background).
                    _ = PreviousVersionImportOffer.CheckAsync();

                    // Summary Logger
                    SummaryLogger = new SummaryLogger();
                    LoggingManager.Instance.AddLogger(SummaryLogger);

                    // Disk space gating + monitoring. The view model is the composition root: it builds
                    // the production monitor here and hands it to the coordinator, which owns the
                    // pre-logging gate, the in-session monitor, and the low/critical handling and reaches
                    // back through the IDiskSpaceMonitorHost seam (implemented below) to stop logging and
                    // present dialogs.
                    Run.DiskSpace = new DiskSpaceMonitorCoordinator(
                        this,
                        new DiskSpaceMonitor(Common.AppDataPaths.DataDirectory),
                        _appLogger);

                    if (LoggingManager.Instance.LoggingSessions.Count == 0)
                    {
                        LoggingManager.Instance.ReloadPersistedLoggingSessions();
                    }

                    // #1181: a recording that a crash cut looks like any other in the list.
                    RecordingMarker.ReportCut(GetLoggingContextFactory(), AddAppNotification);

                    // After the list above, which writes on this thread: lets the purge that App started
                    // rewrite a database from before #1039, when nothing writes.
                    _ = DeletedSamplePurge.Request(GetLoggingContextFactory(), _appLogger,
                        new DeletedSamplePurge.IdleStore(_sessionStore, () => LoggingManager.IsAppWritingSession));

                    // Firewall configuration requires administrator rights. Only attempt it
                    // on an elevated, non-test launch (production). Un-elevated runs (the UI
                    // test harness or a normal non-admin Debug launch) cannot change firewall
                    // rules and would otherwise just surface a modal "configure manually"
                    // prompt, so skip it entirely.
                    if (Common.AppDataPaths.IsElevated && !Common.AppDataPaths.IsTestMode)
                    {
                        FirewallConfiguration.InitializeFirewallRules();
                    }

                    // Mark host init complete only after every step above succeeded, so a partial
                    // failure leaves the flag clear (retryable) instead of permanently stranding the
                    // loggers that XAML bindings and ILoggingSessionListHost depend on.
                    App.IsWindowInit = true;

                    // Last: an assistant can call as soon as this runs.
                    Assistant.Start();
                }
                catch (Exception ex)
                {
                    _appLogger.Error(ex, "DaqifiViewModel");
                }
            }
        }

        // The sessions already loaded; each later change refreshes the list (NotifyLoggingSessionsChanged).
        LoggedData.RefreshSessionSearch();
    }

    internal static LoggingManager? TryGetLoggingManager()
    {
        return App.ServiceProvider?.GetService<IDbContextFactory<LoggingContext>>() == null
            ? null
            : LoggingManager.Instance;
    }
    #endregion

    #region Register Command

    private void RegisterCommands()
    {
        ToggleChannelVisibilityCommand = new RelayCommand<IChannel>(ToggleChannelVisibility);
        ToggleLoggedSeriesVisibilityCommand = new RelayCommand<LoggedSeriesLegendItem>(ToggleLoggedSeriesVisibility);
    }
    #endregion

    #region Command Logic
    private void ToggleChannelVisibility(IChannel? channel)
    {
        if (channel != null)
        {
            channel.IsVisible = !channel.IsVisible;
            // The PropertyChanged event on IsVisible should trigger UI updates in PlotLogger and the legend's DataTrigger.
            // No need to manually call UpdateUi here for ActiveInputChannels if it's already correctly populated.
        }
    }

    private void ToggleLoggedSeriesVisibility(LoggedSeriesLegendItem? item)
    {
        if (item != null)
        {
            item.IsVisible = !item.IsVisible;
            // The IsVisible setter in LoggedSeriesLegendItem handles updating
            // the ActualSeries.IsVisible and invalidating the plot.
        }
    }
    #endregion

    #region Command Callback Methods

    [RelayCommand]
    private async Task ShowConnectionDialogAsync()
    {
        var dialogVm = new ConnectionDialogViewModel();
        try
        {
            dialogVm.StartConnectionFinders();
            // Awaited (WPF ShowDialog blocked here): the finally below must run only after
            // the dialog closes — it unsubscribes the watcher.
            await _dialogService.ShowDialogAsync<ConnectionDialog>(this, dialogVm);
        }
        finally
        {
            // Guarantee the dialog unsubscribes from the app-global watcher's collection even if the
            // dialog threw before its window opened (otherwise the lifetime singleton would permanently
            // root the VM). Close() is idempotent, so the normal window-Closing path that already called
            // it is unaffected; best-effort so it can't mask an exception from the show attempt.
            try
            {
                dialogVm.Close();
            }
            catch (Exception ex)
            {
                _appLogger.Error(ex, "Failed to close connection dialog view model after dialog attempt.");
            }
        }
    }

    [RelayCommand]
    private void CloseAppSettings() => IsAppSettingsOpen = false;

    // The close buttons of the three SplitView flyouts (#613). They were ToggleButtons bound
    // two-way to these flags, which is why each sat in its checked, accent-filled state while
    // its flyout was open. A plain Button needs a command, and each clears only its own flag,
    // exactly as unchecking the toggle did.
    [RelayCommand]
    private void CloseNotifications() => IsNotificationsOpen = false;

    [RelayCommand]
    private void CloseLiveGraphSettings() => IsLiveGraphSettingsOpen = false;

    [RelayCommand]
    private void CloseLogSummary() => IsLogSummaryOpen = false;

    /// <summary>
    /// True while one of the four right-side panels (#615) is open: Settings, Notifications,
    /// Plot Settings or Log Summary. They share MainWindow's one SplitView pane, and this is what
    /// opens it.
    /// </summary>
    /// <remarks>
    /// One computed value, not a MultiBinding over the four flags, because a switch from one panel
    /// to another sets the new flag and then clears the old one inside the same change. A
    /// MultiBinding hears the old flag go false before it hears the new one go true, so for a
    /// moment it reported "all closed" and the pane started to close. This getter reads all four
    /// fields when it is asked, so it is true at every step of a switch.
    /// </remarks>
    public bool IsAnyDrawerOpen =>
        IsAppSettingsOpen || IsNotificationsOpen || IsLiveGraphSettingsOpen || IsLogSummaryOpen;

    /// <summary>
    /// Escape from anywhere in the window (#615): closes the open right-side panel and reports
    /// whether there was one, so the key is only consumed when it did something.
    /// </summary>
    public bool DismissDrawer()
    {
        if (!IsAnyDrawerOpen)
        {
            return false;
        }

        CloseDrawers();
        return true;
    }

    /// <summary>
    /// Closes whichever right-side panel is open. MainWindow calls it when the pane is dismissed
    /// from the view — a click on the scrim, or Escape — so the flags, which drive the pane, agree
    /// with what is on screen. Unlike <see cref="CloseFlyouts"/> it leaves the Logged Data session
    /// drawer alone: that one is not in this pane.
    /// </summary>
    public void CloseDrawers()
    {
        IsAppSettingsOpen = false;
        IsNotificationsOpen = false;
        IsLiveGraphSettingsOpen = false;
        IsLogSummaryOpen = false;
    }

    // One right-side panel at a time (#615). The four now share one pane, where two open at once
    // would draw on top of each other; Settings opens from a two-way toggle, not a command, so it
    // closes the others here.
    partial void OnIsAppSettingsOpenChanged(bool value)
    {
        if (value)
        {
            CloseDrawersExcept(nameof(IsAppSettingsOpen));
            AppSettings.FollowErrorReports();
        }
    }

    /// <summary>The user comes back to the window, maybe from another running copy of the app.</summary>
    internal void OnWindowActivated()
    {
        if (IsAppSettingsOpen) { AppSettings.FollowErrorReports(); }
    }

    /// <summary>Clears every right-side panel flag but <paramref name="keep"/>.</summary>
    private void CloseDrawersExcept(string keep)
    {
        if (keep != nameof(IsAppSettingsOpen)) IsAppSettingsOpen = false;
        if (keep != nameof(IsNotificationsOpen)) IsNotificationsOpen = false;
        if (keep != nameof(IsLiveGraphSettingsOpen)) IsLiveGraphSettingsOpen = false;
        if (keep != nameof(IsLogSummaryOpen)) IsLogSummaryOpen = false;
    }

    #region Keyboard shortcuts
    // MainWindow.axaml binds these to its Window.KeyBindings. Avalonia asks CanExecute on every key
    // press, so each guard is read fresh and needs no change notification. A modal dialog is its own
    // window, so its keys never reach MainWindow; the in-pane confirm prompts are not, so every
    // shortcut here is off while one of them waits for an answer.
    // Downstream-only: upstream had no keyboard shortcuts.

    /// <summary>The <see cref="SelectedIndex"/> of the Live Graph tab in <c>MainWindow.axaml</c>.</summary>
    internal const int LiveGraphTabIndex = 0;

    /// <summary>The <see cref="SelectedIndex"/> of the Logged Data tab in <c>MainWindow.axaml</c>.</summary>
    internal const int LoggedDataTabIndex = 1;

    private bool CanUseShortcut() => !ConfirmOverlay.IsOpen && !Firmware.FirmwareUpdateConfirm.IsOpen;

    /// <summary>Ctrl/Cmd+1 to 5: shows the main tab at <paramref name="index"/>.</summary>
    [RelayCommand(CanExecute = nameof(CanUseShortcut))]
    private void SelectTab(int index) => SelectedIndex = index;

    /// <summary>Ctrl/Cmd+comma: opens the Settings drawer.</summary>
    [RelayCommand(CanExecute = nameof(CanUseShortcut))]
    private void OpenAppSettings() => IsAppSettingsOpen = true;

    /// <summary>A click on the REC switch.</summary>
    /// <remarks>
    /// The switch moves itself on a click and binds <see cref="IsRecording"/> one way, so each
    /// announcement of it puts the switch right. A two-way binding ignores an announcement of the
    /// value that it already had, so a refused start left the switch on with nothing recording.
    /// </remarks>
    [RelayCommand]
    private void ToggleRecording() => SwitchRecording();

    /// <summary>Ctrl/Cmd+L: what a click on the REC switch does, and only when it is enabled.</summary>
    /// <remarks>
    /// Once per press. A held key repeats its key-down, and each repeat would flip the run again: a
    /// held shortcut could end with logging off, or split one run into several sessions. So the
    /// shortcut is spent when it fires, until <see cref="ShortcutKeyReleased"/> sees a key go up.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanToggleLoggingFromShortcut))]
    private void ToggleLogging()
    {
        _toggleLoggingKeyHeld = true;
        SwitchRecording();
    }

    private bool _toggleLoggingKeyHeld;

    private bool CanToggleLoggingFromShortcut() => CanUseShortcut() && CanToggleRecording && !_toggleLoggingKeyHeld;

    /// <summary>
    /// MainWindow runs this on every key-up, tunnelling, so a focused control cannot hide it. Any
    /// key counts: macOS may not report the L key going up while Cmd is held, but it does report Cmd.
    /// </summary>
    [RelayCommand]
    private void ShortcutKeyReleased() => _toggleLoggingKeyHeld = false;

    /// <summary>Ctrl/Cmd+Shift+N: what the Devices pane's ADD DEVICE button does.</summary>
    [RelayCommand(CanExecute = nameof(CanUseShortcut))]
    private Task AddDevice() =>
        ShowConnectionDialogCommand.CanExecute(null) ? ShowConnectionDialogCommand.ExecuteAsync(null) : Task.CompletedTask;

    /// <summary>Ctrl/Cmd+0: resets the zoom of the plot on the tab that is showing.</summary>
    [RelayCommand(CanExecute = nameof(CanResetZoom))]
    private void ResetZoom()
    {
        if (SelectedIndex == LiveGraphTabIndex)
        {
            Plotter?.ResetZoomLiveGraphCommand.Execute(null);
        }
        else
        {
            DbLogger?.ResetZoomCommand.Execute(null);
        }
    }

    private bool CanResetZoom() =>
        CanUseShortcut() && SelectedIndex is LiveGraphTabIndex or LoggedDataTabIndex;
    #endregion

    #region Live Graph empty-state actions (issue #835)
    // Downstream-only: upstream's empty states are text. Each button does what the user would
    // otherwise do on another tab or with the header's START button, so a new user gets from
    // "connected" to a live trace without leaving Live Graph. Since #845 the buttons start a live
    // preview, which records nothing; the REC switch records.

    /// <summary>The <see cref="SelectedIndex"/> of the Channels tab in <c>MainWindow.axaml</c>.</summary>
    internal const int ChannelsTabIndex = 2;

    /// <summary>CHOOSE CHANNELS: opens the Channels tab.</summary>
    [RelayCommand]
    private void ChooseChannels() => SelectedIndex = ChannelsTabIndex;

    /// <summary>
    /// START LIVE PREVIEW: what the header's START button does, in Stream to App mode (#845).
    /// </summary>
    /// <remarks>
    /// The button promises live data. In Log to Device mode no sample reaches the plot, so the mode
    /// is switched first (review of #839). The empty state says it will do that.
    /// </remarks>
    [RelayCommand]
    private void StartLiveView()
    {
        if (!IsLogging && _loggingDevices.SwitchToStreamToApp())
        {
            Run.StartPreview();
        }
    }

    /// <summary>
    /// A channel change (#859) or a rate change (#876) during a live preview: the device refuses a
    /// channel change while it streams, and takes the rate only when a stream starts. So stop the
    /// stream, apply the change, and start the preview again. The plot clears, because the stream
    /// is new. A start that fails reports it as START does.
    /// </summary>
    /// <remarks>
    /// When a device refuses the stop, the setter reports it and the change is not applied: that
    /// device can still stream and ignore the change, and the pane would then show a selection the
    /// board does not have (review of #870). When the change leaves no input selected, the run
    /// stops, because a preview with no input shows nothing: the Live Graph plots inputs
    /// only, the same set as <see cref="ActiveInputChannels"/> (review of #870).
    /// A selected output stays selected. The next change that selects an input starts the preview
    /// again (#1340).
    /// </remarks>
    public void RestartPreview(Action applyChange)
    {
        // A preview that waits for an input has no stream to stop.
        if (!((IChannelSelectionHost)this).IsPreviewWaitingForInput)
        {
            // Not while the preview is still starting (#871): the stop below would wait for the start,
            // the change would reach the devices while they start, and the restart would be dropped.
            if (!IsPreviewing || IsStartingRun)
            {
                return;
            }

            IsLogging = false;
            if (Run.LastStopRefused)
            {
                return;
            }
        }

        applyChange();
        if (LoggingManager.Instance.SubscribedChannels.Any(StreamedInputs.IsStreamedInput))
        {
            Run.StartPreview();
        }
        else
        {
            Run.PreviewWaitsForInput = true;
        }
    }

    /// <summary>Not in Log to Device mode: a start would then log to the SD card.</summary>
    bool IChannelSelectionHost.IsPreviewWaitingForInput => Run.PreviewWaitsForInput && !IsLogToDeviceMode;

    /// <summary>STOP RECORDING in the Channels footer: the REC switch going off (#859).</summary>
    void IChannelSelectionHost.StopRecording() => IsRecording = false;

    /// <summary>
    /// START WITH AI0: turns on analog input 0 of the first connected device that has one, the way
    /// a click on its Channels tile does, and then starts a live preview. With no such input it opens
    /// the Channels tab instead, and changes nothing.
    /// </summary>
    /// <remarks>
    /// Never while logging: the Channels pane refuses channel changes during a session, and so does
    /// this. In Log to Device mode it switches to Stream to App first, as <see cref="StartLiveView"/>
    /// does, and changes no channel when the switch is refused.
    /// </remarks>
    [RelayCommand]
    private void StartWithFirstChannel()
    {
        if (IsLogging)
        {
            return;
        }

        var (device, ai0) = ConnectedDevices
            .Select(d => (Device: d, Channel: d.DataChannels.FirstOrDefault(
                c => c.Type == ChannelType.Analog && !c.IsOutput && c.Index == 0)))
            .FirstOrDefault(found => found.Channel != null);
        if (device == null || ai0 == null)
        {
            ChooseChannels();
            return;
        }

        if (!_loggingDevices.SwitchToStreamToApp())
        {
            return;
        }

        if (!ai0.IsActive)
        {
            device.AddChannel(ai0);
        }

        LoggingManager.Instance.Subscribe(ai0);
        Run.StartPreview();
    }
    #endregion

    /// <summary>The drawer's DISCONNECT. It asks first when the device records to its SD card.</summary>
    [RelayCommand]
    private async Task DisconnectDevice(IStreamingDevice? device)
    {
        // Before the end of a start, nobody knows if the device records. The disconnect would end that recording.
        if (device is AbstractStreamingDevice { Mode: DeviceMode.LogToDevice } starting && IsStartingRun)
        {
            starting.MayRetrySdCardLog = false;
            while (IsStartingRun) { await Task.Delay(50); }
            starting.MayRetrySdCardLog = !_isQuitting;
            if (!ConnectedDevices.Contains(device)) { return; }
        }

        string? keptStatus = null, faultOfLog = null;
        if (device is AbstractStreamingDevice logging && _loggingDevices.IsKnownToBeSdLogging(device)
            && !ConnectionManager.Instance.IsDeviceBeingUpdated(device))
        {
            var name = DeviceLabels.For(device);
            var answer = await MessageBox.ShowChoiceAsync(
                DisconnectDuringCardLogQuestion.Text(name), DisconnectDuringCardLogQuestion.Title,
                DisconnectDuringCardLogQuestion.Keep, DisconnectDuringCardLogQuestion.Stop, MessageBoxImage.Warning);
            // The cable can come out while the question is open.
            if (answer is not (MessageBoxResult.Yes or MessageBoxResult.No) || !ConnectedDevices.Contains(device)) { return; }
            logging.KeepsSdCardLogOnDisconnect = answer == MessageBoxResult.Yes;
            if (logging.KeepsSdCardLogOnDisconnect) { keptStatus = DisconnectDuringCardLogQuestion.KeptStatus(name); }
            else { faultOfLog = await EndSdCardLogBeforeDisconnectAsync(logging); }
        }

        DisconnectNow(device);
        if (keptStatus is not null)
        {
            await MessageBox.ShowAsync(keptStatus, DisconnectDuringCardLogQuestion.KeptTitle, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (faultOfLog is not null)
        {
            await MessageBox.ShowAsync(faultOfLog, DisconnectDuringCardLogQuestion.FaultTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void DisconnectNow(IStreamingDevice? deviceToDisconnect)
    {
        if (deviceToDisconnect == null)
        {
            return;
        }

        // Issue #538: leave a device in a firmware update untouched — its channels, the
        // selection the update reads after the write, and its connection.
        if (ConnectionManager.Instance.IsDeviceBeingUpdated(deviceToDisconnect))
        {
            _appLogger.Warning($"Ignoring disconnect of {deviceToDisconnect.LogName()}: a firmware update is in progress on it.");
            return;
        }

        // First, while the board still takes a command: nobody looks after an output that an alarm switched.
        SignalLab?.Alarms.Outputs.Release(deviceToDisconnect.DeviceSerialNo);
        // Before the release below: a reconnect of this board gets the selection back (#878).
        ConnectionManager.Instance.RememberChannelSet(deviceToDisconnect);
        // Every channel the logger holds for the board, a parked one too (#899).
        ConnectionManager.Instance.ReleaseChannels(deviceToDisconnect);
        ConnectionManager.Instance.Disconnect(deviceToDisconnect);
        Firmware.RemoveFirmwareNotification(deviceToDisconnect);

        if (deviceToDisconnect.Equals(SelectedDevice))
        {
            SelectedDevice = null;
        }
    }

    /// <summary>
    /// Ends the run and disconnects every device: the part of a quit that runs when the app cannot
    /// wait for a question or a save (#1218). The stop goes to each device first, and the session
    /// closes, so the board does not stream on after the app quits. It waits for the disconnects, up
    /// to <see cref="QuitStepWait"/> for all of them. The sample count is saved in the background and
    /// is not waited for here; if the process ends first, the next start counts the rows.
    /// The same limit covers the wait for samples that are not in the database yet, which are lost
    /// when the process ends, and the wait for the end of a firmware update, which is cancelled.
    /// </summary>
    // WPF divergence: upstream only disconnected each device, and nothing called it.
    public void Shutdown()
    {
        SetQuitting(true);
        var wait = System.Diagnostics.Stopwatch.StartNew();
        var isUpdatingFirmware = IsUpdatingFirmware;
        if (isUpdatingFirmware)
        {
            Firmware.CancelFirmwareUploadCommand.Execute(null);
        }

        // While the devices can still get the levels of their outputs.
        _assistant?.Dispose();
        EndRunForQuit();
        var released = DisconnectAllForQuit();
        while (QuitHasUnsavedSamples())
        {
            if (wait.Elapsed >= QuitStepWait)
            {
                ReportLostSamples(wait.Elapsed);
                break;
            }

            Thread.Sleep(20);
        }

        var left = QuitStepWait - wait.Elapsed;
        if (!released.Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero))
        {
            WarnOfSlowRelease();
        }

        // This blocks the UI thread, where the update's own end runs, so ask Core.
        while (isUpdatingFirmware && Firmware.IsFlashRunning)
        {
            if (wait.Elapsed >= QuitStepWait)
            {
                WarnOfUnfinishedUpdate(QuitStepWait);
                break;
            }

            Thread.Sleep(50);
        }
    }

    /// <summary>
    /// True from the moment a quit goes ahead until the window closes (review of #1231). No run can
    /// start then: the quit would close the window over it without a question or a save.
    /// </summary>
    private bool _isQuitting;

    private void SetQuitting(bool value)
    {
        _isQuitting = value;
        foreach (var device in ConnectedDevices.OfType<AbstractStreamingDevice>())
        {
            device.MayRetrySdCardLog = !value;
        }

        RefreshCanToggleLogging();
    }

    /// <summary>The longest wait of each step of a quit, so a device that does not answer never blocks it (#1218).</summary>
    internal TimeSpan QuitStepWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest wait of a quit for recorded samples that are not in the database yet. Longer than
    /// <see cref="QuitStepWait"/>, because those samples are lost when the process ends. Only a disk
    /// that is very slow, or full, gets there.
    /// </summary>
    internal TimeSpan QuitSampleWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The longest wait of a quit for a firmware update to end after its cancel. Core erases a
    /// part-written image first, and gives that erase 45 s.
    /// </summary>
    internal TimeSpan QuitFirmwareWait { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// True while the Devices drawer updates the firmware of a device or of its WiFi module. The
    /// bootloader dialog is not in it: that window refuses to close during its upload (#539).
    /// </summary>
    private bool IsUpdatingFirmware =>
        ConnectionManager.Instance.IsFirmwareUpdateInProgress || Firmware.IsFirmwareUploading;

    /// <summary>True while recorded samples, or markers, are not in the database yet. A test replaces it.</summary>
    internal Func<bool> QuitHasUnsavedSamples { get; set; } = static () => LoggingManager.Instance.HasUnsavedSamples || SessionMarks.IsSaving;

    /// <summary>
    /// True when the main window must do something before it closes (#1218): a run to end, a device
    /// to disconnect, a firmware update to stop, or samples to save. A run also ends when its last
    /// device leaves, and its samples can still be in memory then.
    /// </summary>
    internal bool HasWorkBeforeQuit =>
        IsLogging || IsStartingRun || ConnectedDevices.Count > 0 || ConnectionManager.Instance.ConnectedDevices.Count > 0
        || IsUpdatingFirmware || QuitEndsImport || QuitHasUnsavedSamples();

    /// <summary>
    /// True when a quit must ask first (#1218): a recording runs or starts, to the app or to a
    /// device's SD card, or a firmware update or an import runs. A preview records nothing, so it stops
    /// with no question.
    /// </summary>
    internal bool QuitNeedsConfirmation => IsUpdatingFirmware || QuitEndsRecording || QuitEndsImport;

    private bool QuitEndsRecording => IsRecording || (IsStartingRun && !Run.IsPreview);

    private bool QuitEndsImport => _sessionStore.HasUnfinishedImport;

    /// <summary>The question a quit asks while <see cref="QuitNeedsConfirmation"/> is true. It names all that the quit ends.</summary>
    internal string QuitConfirmationMessage
    {
        get
        {
            var ends = new List<(string Running, string Name)>();
            if (IsUpdatingFirmware)
            {
                ends.Add(("A firmware update is in progress. If you quit now, the app stops the update. The device can then "
                    + "have no working firmware until you install the firmware again.", "update"));
            }

            if (QuitEndsRecording)
            {
                ends.Add(IsLogToDeviceMode || IsSdCardLoggingActive
                    ? ("A device is logging to its SD card.", "logging")
                    : ("A recording is in progress.", "recording"));
            }

            if (QuitEndsImport)
            {
                ends.Add(("An import is in progress. If you quit now, it does not finish, and you must import again.", "import"));
            }

            return $"{string.Join(" ", ends.Select(end => end.Running))} Stop the {string.Join(" and the ", ends.Select(end => end.Name))} and quit?";
        }
    }

    /// <summary>
    /// Gets the app ready to quit (#1218). While a recording or a firmware update runs it asks first.
    /// Then it cancels the update and waits for its end (<see cref="QuitFirmwareWait"/>), ends the
    /// run (the stop goes to each device, and the session closes), waits for the session's sample
    /// count to be saved, and disconnects the devices. Each wait is limited to
    /// <see cref="QuitStepWait"/>, except the one for the samples themselves
    /// (<see cref="QuitSampleWait"/>). The recording is saved before a device can hold the quit.
    /// </summary>
    /// <param name="confirm">Shows the question it is given; true to stop and quit.</param>
    /// <returns>False when the user chose to keep the recording or the update. Nothing changed then.</returns>
    internal async Task<bool> PrepareToQuitAsync(Func<string, Task<bool>> confirm)
    {
        var asked = QuitNeedsConfirmation;
        if (asked && !await confirm(QuitConfirmationMessage))
        {
            return false;
        }

        SetQuitting(true);

        // A start in progress carries out a stop only when it ends (#871). Wait for it, so the stop
        // below reaches each device after its start.
        var waitForStart = System.Diagnostics.Stopwatch.StartNew();
        while (IsStartingRun && waitForStart.Elapsed < QuitStepWait)
        {
            await Task.Delay(50);
        }

        // A REC during a preview reads as a preview until its session row is saved (#897), so the
        // first check can miss it (review of #1231). Ask now if the start became a recording.
        if (!asked && QuitNeedsConfirmation && !await confirm(QuitConfirmationMessage))
        {
            SetQuitting(false);
            return false;
        }

        // While the devices can still get the levels of their outputs.
        _assistant?.Dispose();

        var updateEnded = StopFirmwareUpdateForQuitAsync();

        // Awaited, not blocked on: the save sets the count on the UI thread at its end.
        var waitForSave = System.Diagnostics.Stopwatch.StartNew();
        var save = EndRunForQuit();
        if (await Task.WhenAny(save, Task.Delay(QuitStepWait)) != save)
        {
            _appLogger.Warning($"Quit: the session's sample count was not saved within {QuitStepWait.TotalSeconds:0.#} s. The next start counts the rows.");
        }

        // The next start can count rows, but it cannot get back samples that were not written.
        while (QuitHasUnsavedSamples() && waitForSave.Elapsed < QuitSampleWait)
        {
            await Task.Delay(50);
        }

        if (QuitHasUnsavedSamples())
        {
            ReportLostSamples(waitForSave.Elapsed);
        }

        // Before the disconnect, which leaves the device of an update alone.
        await updateEnded;

        var released = DisconnectAllForQuit();
        if (await Task.WhenAny(released, Task.Delay(QuitStepWait)) != released)
        {
            WarnOfSlowRelease();
        }

        return true;
    }

    /// <summary>
    /// Cancels a firmware update and waits until it has ended. When the process ends during the write,
    /// Core cannot erase the part-written image.
    /// </summary>
    private async Task StopFirmwareUpdateForQuitAsync()
    {
        if (!IsUpdatingFirmware) { return; }

        Firmware.CancelFirmwareUploadCommand.Execute(null);
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (IsUpdatingFirmware)
        {
            if (wait.Elapsed >= QuitFirmwareWait)
            {
                WarnOfUnfinishedUpdate(QuitFirmwareWait);
                return;
            }

            await Task.Delay(50);
        }
    }

    private void WarnOfUnfinishedUpdate(TimeSpan limit) =>
        _appLogger.Warning($"Quit: the firmware update did not end within {limit.TotalSeconds:0.#} s after its cancel. The app closes now.");

    private void ReportLostSamples(TimeSpan waited) =>
        _appLogger.Error($"Quit: some samples were not saved within {waited.TotalSeconds:0.#} s. They are lost.");

    private void WarnOfSlowRelease() =>
        _appLogger.Warning($"Quit: a device was not released within {QuitStepWait.TotalSeconds:0.#} s. The app closes now.");

    /// <summary>
    /// The save of the sample count of the session that ended last. A test replaces it, because the
    /// real save sets the count through the Avalonia dispatcher, which the tests do not run.
    /// </summary>
    internal Func<Task> QuitSessionSave { get; set; } = static () => LoggingManager.Instance.LastSessionSave;

    /// <summary>Ends the run, if one runs. Returns the save of the session's sample count.</summary>
    private Task EndRunForQuit()
    {
        if (IsLogging || IsStartingRun)
        {
            IsLogging = false;
        }

        return QuitSessionSave();
    }

    /// <summary>
    /// Disconnects each device the way the drawer's DISCONNECT does, also a device that this view
    /// model's list does not hold yet. A device in a firmware update is left alone. The connections
    /// are released at the same time, on the pool.
    /// </summary>
    /// <returns>Ends when each connection is released, which can be never.</returns>
    private Task DisconnectAllForQuit()
    {
        var releases = new List<Task>();
        foreach (var device in ConnectionManager.Instance.ConnectedDevices.Union(ConnectedDevices).ToList())
        {
            try
            {
                var releasing = device as AbstractStreamingDevice;
                if (releasing != null)
                {
                    releasing.ReleaseInBackground = true;
                }

                DisconnectNow(device);

                if (releasing != null)
                {
                    releases.Add(releasing.PendingRelease);
                }
            }
            catch (Exception ex)
            {
                // One device that fails must not keep the others connected, or stop the quit.
                _appLogger.Warning(ex, $"Quit: could not disconnect {device.LogName()}.");
            }
        }

        return Task.WhenAll(releases);
    }

    /// <summary>The NETWORK settings of the selected device in the Devices drawer.</summary>
    // Downstream-only: no upstream counterpart.
    public NetworkSettingsEditor NetworkSettings { get; }

    /// <summary>
    /// Sets and persists the selected device's friendly name from <see cref="PendingFriendlyName"/>.
    /// Its guards and result line work as those of <see cref="NetworkSettingsEditor"/>.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSetFriendlyName))]
    public async Task SetFriendlyName()
    {
        FriendlyNameApplied = false;
        FriendlyNameError = null;

        if (IsDeviceSetupLockedByRun)
        {
            FriendlyNameError = "Stop streaming before you save the name.";
            return;
        }

        var device = SelectedDevice;
        if (device == null)
        {
            FriendlyNameError = "Select a device before setting a name.";
            return;
        }
        if (!device.IsConnected)
        {
            FriendlyNameError = "Cannot set the device name — the device is not connected.";
            return;
        }

        // Refuse a name the device would refuse before anything is sent, in words the app owns.
        // SAVE NAME is already disabled for such a name (CanSetFriendlyName); this covers a caller
        // that executes the command without asking, and keeps the SCPI write unreachable for it.
        var name = TrimmedPendingFriendlyName;
        var problem = FriendlyNameRule.Describe(name);
        if (problem is not null)
        {
            FriendlyNameError = problem;
            return;
        }

        // The edit this write is for. If the user types again while it runs, the box no longer
        // holds this name, so neither the re-seed nor "Name saved" may follow it (#599 review).
        var editWritten = _friendlyNameEditCount;
        try
        {
            // Off the UI thread, so a slow or stalled device write cannot freeze the UI.
            await Task.Run(() => device.SetFriendlyNameAsync(name));

            // The awaited write can be slow, and the user may have switched the drawer to a different
            // device while it ran. The write to THIS device still succeeded, but the drawer state
            // (PendingFriendlyName + the "applied" checkmark) belongs to whatever device is selected
            // NOW — seeding A's name into B's open drawer would clobber B's edit buffer and, on a
            // second Save, write A's name to B's NVM. Mirror the sibling OnSelectedDeviceFriendlyNameChanged
            // guard and only touch drawer state when this device is still the selected one.
            if (device != SelectedDevice || editWritten != _friendlyNameEditCount)
            {
                return;
            }

            // Show the committed value rather than clearing the field — a blank box after a
            // successful save reads as "it didn't take" even though the device now has the name.
            SeedPendingFriendlyName(name);
            _ = ShowFriendlyNameAppliedStatusAsync();
        }
        catch (ArgumentException ex)
        {
            // Only reachable if Core's rule and FriendlyNameRule ever disagree. Never show
            // ex.Message: it is developer text that ends in "(Parameter 'name')" (issue #596).
            _appLogger.Warning(ex, $"Rejected the new name of device {device.LogName()}");
            FriendlyNameError = FriendlyNameRule.RuleText;
        }
        catch (Exception ex)
        {
            _appLogger.Warning(ex, $"Device {device.LogName()} did not take its new name");
            // The drawer can show another device, or a newer edit, as after a save that worked.
            if (device == SelectedDevice && editWritten == _friendlyNameEditCount)
            {
                FriendlyNameError = FriendlyNameNotSaved;
            }
        }
    }

    /// <summary>What the drawer shows when the device refused the name or did not answer.</summary>
    internal const string FriendlyNameNotSaved = "The device did not save the name. Try again.";

    /// <summary>Counts user edits of the NAME box, so a finished write can tell whether the box
    /// still holds the name it wrote.</summary>
    private int _friendlyNameEditCount;

    /// <summary>The drawer's NAME box as it would be sent: trimmed, never null.</summary>
    private string TrimmedPendingFriendlyName => PendingFriendlyName?.Trim() ?? string.Empty;

    /// <summary>
    /// SAVE NAME is enabled only for a name the device will accept, so an invalid name cannot be
    /// submitted. The device checks stay in <see cref="SetFriendlyName"/>, which explains them.
    /// It is also disabled while the box holds the name the device already has (issue #1150): a
    /// save would change nothing. And it is disabled during a run: firmware 3.10.0 and later refuse a
    /// new name while the device streams, and the app does not read that answer.
    /// </summary>
    private bool CanSetFriendlyName() =>
        CanUseDeviceCommands()
        && !IsDeviceSetupLockedByRun
        && FriendlyNameRule.Describe(TrimmedPendingFriendlyName) is null
        && TrimmedPendingFriendlyName != (SelectedDevice?.FriendlyName?.Trim() ?? string.Empty);

    /// <summary>
    /// Condition of the drawer commands that talk to the device — APPLY NETWORK SETTINGS, SAVE NAME
    /// and BROWSE: a device is selected, and no firmware update is in progress (issue #643). During
    /// an update the device is in its bootloader, and APPLY reported "not connected" while the
    /// header said "1 CONNECTED".
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private bool CanUseDeviceCommands() => DeviceCommandAvailability.IsAvailable(SelectedDevice);

    /// <summary>
    /// True while a run is ON or starting (issue #699): a recording, a live preview, a device that
    /// logs to its SD card, or a start that waits for the devices. APPLY NETWORK SETTINGS, the
    /// firmware UPDATE and FLASH WIFI each stop the device's stream or SD log first, and nothing
    /// starts it again, so during a run they would end the recording while the toggle still read
    /// LOGGING ON. They are disabled, as the logging mode is (#536). The drawer shows the reason.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public bool IsDeviceSetupLockedByRun => IsLogging || IsStartingRun;

    /// <summary>
    /// Refuses a firmware command during a run (#699) and says why, as the logging mode does (#536).
    /// Returns true when it refused.
    /// </summary>
    public bool RefusedDuringRun(string title, string message)
    {
        if (!IsDeviceSetupLockedByRun) return false;
        ReportLoggingProblem(title, message);
        return true;
    }

    /// <summary>
    /// Refuses a firmware command while the SD card pane is busy, and says why. The pane is in the main
    /// window and does not cover the drawer, so UPDATE can be reached during an import.
    /// </summary>
    public bool RefusedDuringSdCardTransfer(string title, string message)
    {
        if (!IsSdCardTransferRunning) return false;
        ReportLoggingProblem(title, message);
        return true;
    }

    /// <summary>True while the SD card pane lists the files of a card, or imports one or all of them.</summary>
    private bool IsSdCardTransferRunning => DeviceLogsViewModel?.IsBusy == true;

    /// <summary>
    /// Tells the commands and the drawer that read <see cref="IsDeviceSetupLockedByRun"/> to read it
    /// again. Called for every announcement of <see cref="IsLogging"/> and of
    /// <see cref="IsStartingRun"/>, which is the only place both are seen to change.
    /// </summary>
    /// <remarks>
    /// A run that starts while UPDATE is being prepared also ends that preparation (review of #699).
    /// UPDATE checks the lock only when it is clicked, and the release lookup after the click can
    /// take seconds; a run started meanwhile (Ctrl/Cmd+L, START) would otherwise get the prompt, and
    /// a "yes" would stop its stream. Cancelling closes an open prompt and makes a late answer stale,
    /// as leaving the drawer does. Null-conditional: the constructor can announce before the
    /// coordinator exists.
    /// </remarks>
    private void RaiseDeviceSetupLockChanged()
    {
        if (IsDeviceSetupLockedByRun)
        {
            Firmware.CancelFirmwareUpdatePreparation();
        }

        OnPropertyChanged(nameof(IsDeviceSetupLockedByRun));
        NetworkSettings.ApplyCommand.NotifyCanExecuteChanged();
        SetFriendlyNameCommand.NotifyCanExecuteChanged();
        Firmware.UploadFirmwareCommand.NotifyCanExecuteChanged();
        Firmware.UpdateWifiFirmwareOnlyCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The last firmware-update state that <see cref="ApplyFirmwareUpdateState"/> saw.</summary>
    private bool _firmwareUpdateWasInProgress;

    /// <summary>
    /// Brings the drawer's shell-owned controls to the current firmware-update state (issue #643).
    /// The Devices pane calls this from its UI-thread hop for
    /// <c>ConnectionManager.FirmwareUpdateInProgressChanged</c>, and after each rebuild of its tiles.
    /// </summary>
    /// <remarks>
    /// The status lines are cleared only when the state flips — when an update starts and when it
    /// ends — so a rebuild for another reason leaves a fresh "Settings applied" in place. A message
    /// from before the update describes a device state that the update replaced, and a message from
    /// during it described a device in its bootloader.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    internal void ApplyFirmwareUpdateState()
    {
        NetworkSettings.ApplyCommand.NotifyCanExecuteChanged();
        SetFriendlyNameCommand.NotifyCanExecuteChanged();
        Firmware.BrowseForFirmwareCommand.NotifyCanExecuteChanged();

        var inProgress = ConnectionManager.Instance.IsFirmwareUpdateInProgress;
        if (inProgress == _firmwareUpdateWasInProgress) return;
        _firmwareUpdateWasInProgress = inProgress;
        ClearDrawerStatusLines();
    }

    /// <summary>Clears the drawer's result lines for APPLY NETWORK SETTINGS and SAVE NAME.</summary>
    /// <remarks>
    /// <see cref="FriendlyNameError"/> also carries the as-you-type rule for the NAME box (issue
    /// #596), which describes the text still in the box, not the device. An unsaved edit is
    /// therefore judged again rather than cleared; otherwise SAVE NAME would stay disabled after the
    /// update with nothing saying why.
    /// </remarks>
    private void ClearDrawerStatusLines()
    {
        NetworkSettings.ClearResult();
        CancelAndDisposeFriendlyNameAppliedCts();
        FriendlyNameApplied = false;
        FriendlyNameError = _pendingFriendlyNameDirty ? FriendlyNameRule.Describe(TrimmedPendingFriendlyName) : null;
    }

    /// <summary>
    /// Sets <see cref="PendingFriendlyName"/> without marking the edit buffer dirty. Used to seed
    /// the drawer's NAME field when it opens (<c>DevicesPaneViewModel.OpenSettings</c>), after a
    /// successful save, and whenever the selected device's <see cref="IStreamingDevice.FriendlyName"/>
    /// changes and the user has not started editing (<see cref="OnSelectedDeviceChanged"/>).
    /// </summary>
    internal void SeedPendingFriendlyName(string value)
    {
        _isSeedingPendingFriendlyName = true;
        try
        {
            PendingFriendlyName = value;
        }
        finally
        {
            _isSeedingPendingFriendlyName = false;
        }
        _pendingFriendlyNameDirty = false;
    }

    partial void OnPendingFriendlyNameChanged(string? value)
    {
        if (!_isSeedingPendingFriendlyName)
        {
            _pendingFriendlyNameDirty = true;
            _friendlyNameEditCount++;
            // "Name saved" belongs to the name that was written. Once the user edits the box it
            // would read as a verdict on the new text, next to that text's validation error.
            CancelAndDisposeFriendlyNameAppliedCts();
            FriendlyNameApplied = false;
            // Validate as the user types (issue #596): the drawer says what is wrong while the
            // name is still in the box, instead of after SAVE NAME. A programmatic seed is the
            // device's own name, so it is not judged here.
            FriendlyNameError = FriendlyNameRule.Describe(TrimmedPendingFriendlyName);
        }
    }

    /// <summary>
    /// Keeps the Devices drawer's NAME field in sync with the selected device's reported
    /// <see cref="IStreamingDevice.FriendlyName"/>, which can arrive asynchronously (fire-and-forget
    /// inbound-message handling) after the drawer has already opened. Re-subscribes on every
    /// selection change so only the currently selected device's updates apply — an update from a
    /// device the user has since deselected/disconnected from must not touch the buffer.
    /// </summary>
    partial void OnSelectedDeviceChanged(IStreamingDevice? oldValue, IStreamingDevice? newValue)
    {
        // A firmware update prepared for one device must not prompt, or write, for another (#564).
        if (!ReferenceEquals(oldValue, newValue))
        {
            Firmware.CancelFirmwareUpdatePreparation();
            // "Name saved" belongs to the device that was written, not to the one shown now.
            CancelAndDisposeFriendlyNameAppliedCts();
            FriendlyNameApplied = false;
        }

        if (oldValue is INotifyPropertyChanged oldNotifier)
        {
            oldNotifier.PropertyChanged -= OnSelectedDeviceFriendlyNameChanged;
        }
        if (newValue is INotifyPropertyChanged newNotifier)
        {
            newNotifier.PropertyChanged += OnSelectedDeviceFriendlyNameChanged;
        }

        NetworkSettings.Device = newValue;
        Firmware.OnSelectedDeviceChanged();
    }

    private void OnSelectedDeviceFriendlyNameChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IStreamingDevice.FriendlyName))
        {
            return;
        }
        // Ignore stale events from a device that is no longer selected (unsubscription races with
        // the async inbound-message pipeline).
        if (sender != SelectedDevice)
        {
            return;
        }
        // SAVE NAME compares the box with the stored name (#1150), so a new stored name can enable
        // or disable it, also during an edit. The event can come on a device thread.
        if (Dispatcher.UIThread.CheckAccess())
        {
            SetFriendlyNameCommand.NotifyCanExecuteChanged();
        }
        else
        {
            Dispatcher.UIThread.Post(SetFriendlyNameCommand.NotifyCanExecuteChanged);
        }
        // Don't clobber an in-progress edit.
        if (_pendingFriendlyNameDirty)
        {
            return;
        }
        if (sender is IStreamingDevice device)
        {
            SeedPendingFriendlyName(device.FriendlyName);
        }
    }

    private async Task ShowFriendlyNameAppliedStatusAsync()
    {
        CancelAndDisposeFriendlyNameAppliedCts();
        _friendlyNameAppliedCts = new CancellationTokenSource();
        var token = _friendlyNameAppliedCts.Token;

        FriendlyNameApplied = true;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), token);
            FriendlyNameApplied = false;
        }
        catch (TaskCanceledException) { }
    }

    private void CancelAndDisposeFriendlyNameAppliedCts()
    {
        var cts = _friendlyNameAppliedCts;
        if (cts == null)
        {
            return;
        }
        _friendlyNameAppliedCts = null;
        try
        {
            cts.Cancel();
        }
        finally
        {
            cts.Dispose();
        }
    }

    [RelayCommand]
    private void OpenLiveGraphSettings()
    {
        // Open first, then close the rest (#615): the pane must not see "no panel open" mid-switch.
        IsLiveGraphSettingsOpen = true;
        LoggedData.IsLoggingSessionSettingsOpen = false;
        CloseDrawersExcept(nameof(IsLiveGraphSettingsOpen));
    }

    [RelayCommand]
    private void OpenLogSummary()
    {
        // Open first, then close the rest (#615): the pane must not see "no panel open" mid-switch.
        IsLogSummaryOpen = true;
        LoggedData.IsLoggingSessionSettingsOpen = false;
        CloseDrawersExcept(nameof(IsLogSummaryOpen));
    }

    /// <summary>
    /// Set when an SD import asks to open its session (#1214). The Logged Data pane shows ON THIS
    /// COMPUTER when it sees this, and clears it. A flag and not an event, so a pane that is not
    /// loaded at that moment still gets it when it loads.
    /// </summary>
    [ObservableProperty]
    private bool _showSessionsOnThisComputer;

    /// <summary>
    /// Opens the session that an SD import made (#1214): shows Logged Data, ON THIS COMPUTER, and
    /// opens the session as a click on its row does. A load, a delete or a file import that holds
    /// the pane busy is waited for, so the request is not lost. The session is found again in the
    /// list by its ID and its recording: a session deleted meanwhile opens nothing, and a new
    /// session with its reused ID is not opened in its place.
    /// </summary>
    internal async Task OpenImportedSessionAsync(LoggingSession imported)
    {
        SelectedIndex = LoggedDataTabIndex;
        ShowSessionsOnThisComputer = true;

        while (LoggedData.IsLoggedDataBusy)
        {
            await LoggedData.WhenLoggedDataIdleAsync();
        }

        var listed = LoggedData.LoggingSessions.FirstOrDefault(s =>
            s.ID == imported.ID && imported.RecordingId is { } id && s.RecordingId == id);
        if (listed is not null)
        {
            await LoggedData.DisplayLoggingSessionCommand.ExecuteAsync(listed);
        }
    }

    private void OnLoggedDataPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // OPEN is disabled while Logged Data loads or deletes (review of PR #1244).
        if (e.PropertyName == nameof(LoggedDataViewModel.IsLoggedDataBusy))
        {
            OpenRecordingOutcomeCommand.NotifyCanExecuteChanged();
        }
    }

    Task ILoggedDataHost.ShowMessageAsync(string title, string message) => ShowMessage(title, message, MessageBoxButton.OK);

    // The same button as after an import from the SD card (#1214): the list is in the order of the
    // recording times, so an older recording is not where the user looks.
    async Task ILoggedDataHost.ShowImportOutcomeAsync(SdCardOutcome outcome)
    {
        if (outcome.ImportedSession is not { } session)
        {
            await ShowMessage(outcome.Title, outcome.Message, MessageBoxButton.OK);
            return;
        }

        var choice = await MessageBox.ShowWithActionAsync(
            outcome.Message, outcome.Title, DeviceLogsViewModel.OpenSessionLabel, MessageBoxImage.Information);
        if (choice == MessageBoxResult.Yes)
        {
            await OpenImportedSessionAsync(session);
        }
    }

    private IDbContextFactory<LoggingContext> GetLoggingContextFactory()
    {
        return _loggingContextFactory
            ?? App.ServiceProvider?.GetService<IDbContextFactory<LoggingContext>>()
            ?? throw new InvalidOperationException("Logging context factory is not available.");
    }

    [RelayCommand]
    private async Task RebootDevice(IStreamingDevice? deviceToReboot)
    {
        if (deviceToReboot == null || IsRebootRefusedByUpdate(deviceToReboot))
        {
            return;
        }

        var wasConnected = ConnectionManager.Instance.ConnectedDevices.Contains(deviceToReboot);
        if (deviceToReboot is AbstractStreamingDevice board)
        {
            var otherProgram = await board.AskOtherProgramUseAsync();
            var question = otherProgram switch
            {
                OtherProgramUse.OwnStream => AbstractStreamingDevice.RebootEndsOwnStreamQuestion(IsRecording),
                OtherProgramUse.Possible => AbstractStreamingDevice.RebootWithoutAnswerQuestion,
                _ => null
            };
            if (question is not null
                && (await ShowMessage("Reboot", question, MessageBoxButton.YesNo) != MessageBoxResult.Yes
                    || IsRebootRefusedByUpdate(deviceToReboot)))
            {
                return;
            }

            if (otherProgram == OtherProgramUse.Known
                || (otherProgram == OtherProgramUse.OwnStream && await board.IsTakenByAnotherProgramAsync()))
            {
                _appLogger.Warning($"No reboot of {deviceToReboot.LogName()}: it streams or logs for another program.");
                await ShowMessage("Reboot", board.WhyInUse("The device did not reboot."), MessageBoxButton.OK);
                return;
            }
        }

        // During the question an update can have started, and the device can have gone.
        if (IsRebootRefusedByUpdate(deviceToReboot)
            || (wasConnected && !ConnectionManager.Instance.ConnectedDevices.Contains(deviceToReboot)))
        {
            return;
        }

        if (!await ConnectionManager.Instance.RebootAsync(deviceToReboot))
        {
            await ShowMessage("Reboot", AbstractStreamingDevice.RebootRefused, MessageBoxButton.OK);
            return;
        }

        if (deviceToReboot.Equals(SelectedDevice))
        {
            SelectedDevice = null;
        }
    }

    /// <summary>
    /// Issue #538: leave a device in a firmware update untouched — its channels, the selection the
    /// update reads after the write, and its connection.
    /// </summary>
    private bool IsRebootRefusedByUpdate(IStreamingDevice device)
    {
        if (!ConnectionManager.Instance.IsDeviceBeingUpdated(device)) { return false; }

        _appLogger.Warning($"Ignoring reboot of {device.LogName()}: a firmware update is in progress on it.");
        return true;
    }

    [RelayCommand]
    private void OpenHelp() => _ = WebLink.OpenAsync(MobileAboutViewModel.SupportUri.AbsoluteUri);

    #region Firmware version checking methods

    /// <summary>
    /// Adds a standing notification that has no owning device: one sentence, no link, no action.
    /// </summary>
    /// <remarks>
    /// DeviceSerialNo is deliberately left unset (null): a null serial is what exempts the
    /// notification from <see cref="RemoveNotification"/>'s per-device pruning, so it survives the
    /// next UpdateUi pass. Link is left unset too — the flyout hides its "Click here" button when
    /// it is null.
    /// </remarks>
    internal void AddAppNotification(string message)
    {
        _notificationCenter.Add(new Notifications { Message = message });
    }

    /// <summary>
    /// Adds a standing notification when startup found <c>DAQiFiDatabase.db</c> unreadable and moved
    /// it aside. Without it the app looks fine and the Logged Data pane is just empty, which reads
    /// as "my sessions were deleted" rather than "the file was damaged and is still on disk here".
    /// Adds nothing on the normal path, where no database was quarantined.
    /// </summary>
    private void ReportQuarantinedDatabase()
    {
        if (DatabaseMigrator.DescribeQuarantineForUser() is not { } message)
        {
            return;
        }

        AddAppNotification(message);
    }

    /// <summary>
    /// Raised from the streaming thread for the first sample of a session that a channel's scale
    /// expression could not scale (#540). The list is an <c>ObservableCollection</c>, and Avalonia
    /// does not marshal <c>CollectionChanged</c>, so the add goes to the UI thread.
    /// </summary>
    private void OnScaleResultsRejected(AbstractChannel channel) =>
        Dispatcher.UIThread.Post(() => AddScaleResultsRejectedNotice(channel));

    /// <summary>
    /// Adds the "samples were not recorded" notice for <paramref name="channel"/>, unless the same
    /// notice for the same device is already in the list: a second session with the same fault
    /// does not stack a second copy of one sentence.
    /// </summary>
    internal void AddScaleResultsRejectedNotice(AbstractChannel channel) =>
        AddDeviceNoticeOnce(channel.DeviceSerialNo, channel.RejectedScaleResultsNotification);

    /// <summary>
    /// Raised from Core's consumer thread for the first gap in a device's stream (#595). Marshalled
    /// for the same reason as <see cref="OnScaleResultsRejected"/>.
    /// </summary>
    private void OnStreamGapDetected(AbstractStreamingDevice device, Notifications notice) =>
        Dispatcher.UIThread.Post(() => AddStreamGapNotice(notice));

    /// <summary>
    /// Adds the device's first-gap notice. Always: the device raises it once per device per session,
    /// so two of them with the same text are two devices or two sessions (review of PR #663).
    /// </summary>
    internal void AddStreamGapNotice(Notifications notice) => _notificationCenter.Add(notice);

    /// <summary>
    /// Adds <paramref name="message"/> as a notice owned by the device with
    /// <paramref name="deviceSerialNo"/>, unless the same notice for that device is already there.
    /// </summary>
    internal void AddDeviceNoticeOnce(string? deviceSerialNo, string message) =>
        // A device-owned notice, so the per-device pruning in RemoveNotification takes it away when
        // the device disconnects.
        _notificationCenter.AddOnce(Notifications.ForDevice(deviceSerialNo, message));

    /// <summary>
    /// Tells the user that flipping the logging toggle did not start a session, and why. Called from
    /// the <see cref="IsLogging"/> setter after <c>LoggingManager</c> reports a failed start.
    /// </summary>
    /// <remarks>
    /// Both surfaces, deliberately: the dialog because the user just clicked something and watched
    /// it snap back, and the standing notification (the shape <see cref="ReportQuarantinedDatabase"/>
    /// established) because that is what is still readable once the dialog is dismissed.
    /// </remarks>
    private void ReportLoggingCouldNotStart(string message)
        => ReportLoggingProblem("Cannot Start Logging", message, isDefect: true);

    /// <summary>
    /// Tells the user that a logging command did not do what the click asked for, and why.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both surfaces, deliberately: the dialog because the user just clicked something and watched
    /// it snap back, and the standing notification (the shape <see cref="ReportQuarantinedDatabase"/>
    /// established) because that is what is still readable once the dialog is dismissed.
    /// </para>
    /// <para>
    /// The title is a parameter because #214 gave this three more callers with three different
    /// things to say — a start that no device accepted, a start some devices sat out, a stop some
    /// devices did not confirm, and a mode switch that was rolled back. They are not all "Cannot
    /// Start Logging", and a partial start in particular is not a failure at all.
    /// </para>
    /// </remarks>
    /// <param name="title">Dialog title; also the first line of the standing notification.</param>
    /// <param name="message">What happened, in the user's terms.</param>
    /// <param name="isDefect">
    /// <c>true</c> to log at Error, which raises a Sentry issue. Only the failed session row (#183)
    /// sets it: that is the app's own storage failing. A device declining a command is a device or
    /// environmental condition the app cannot prevent — no card, no link, wrong transport — and the
    /// repo routes those to Warning so they do not file issues, the same rule
    /// <see cref="SdCardFailureClassifier"/> applies.
    /// </param>
    private void ReportLoggingProblem(string title, string message, bool isDefect = false)
    {
        if (isDefect)
        {
            _appLogger.Error(Common.Loggers.PrivateDetails.InText(message));
        }
        else
        {
            _appLogger.Warning($"{title}: {Common.Loggers.PrivateDetails.InText(message)}");
        }

        // A refusal can name several devices, so it has no single owner and is an app-level
        // notification. The message alone, not the title with it: the notification list is a flat
        // list of sentences, and every message passed here is written to stand on its own in it.
        AddAppNotification(message);

        // Fire-and-forget for the same reason the disk-space gate in this same setter does it: the
        // caller is a property setter, so there is nothing here that can await a modal.
        // The dialog's own failures are caught rather than left as an unobserved task fault.
        _ = ShowLoggingProblem(title, message);
    }

    private NotificationCenter.Slot? _savingFaultNotice;

    /// <summary>
    /// Says that the samples do not get into the database: a message box, because the user can be about to leave a long
    /// recording alone, and a notice that goes away when the database takes them again.
    /// </summary>
    internal void ShowSavingFault(SavingFault? fault)
    {
        _savingFaultNotice ??= _notificationCenter.NewSlot();
        var message = fault is null ? null : SavingFaultText.Describe(fault, onPhone: false);
        _savingFaultNotice.Show(message is null ? null : new Notifications { Message = message });
        if (message is not null) { _ = ShowLoggingProblem("Recording Is Not Being Saved", message); }
    }

    /// <summary>Shows the logging-problem dialog, and never lets its own failure escape.</summary>
    private async Task ShowLoggingProblem(string title, string message)
    {
        try
        {
            await MessageBox.ShowAsync(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed to show the logging problem dialog");
        }
    }

    /// <summary>
    /// Prunes notifications whose owning device is no longer connected. General-purpose
    /// (covers both app-version and firmware notifications); firmware-specific add/remove
    /// now lives in the firmware coordinator. Notifications with no owning device — created with a
    /// null serial — are exempt so they survive this cleanup.
    /// </summary>
    internal void RemoveNotification() =>
        _notificationCenter.RemoveForMissingDevices(serial => ConnectionManager.Instance.ConnectedDevices
            .Any(device => DeviceSerials.SameDevice(device.DeviceSerialNo, serial)));

    #endregion

    [RelayCommand]
    private void OpenNotifications()
    {
        // One right-side panel at a time (#615): they share one pane now. Open first, then close
        // the rest, so the pane never sees "no panel open" mid-switch.
        IsNotificationsOpen = true;
        CloseDrawersExcept(nameof(IsNotificationsOpen));
    }

    #endregion

    #region Methods
    public Task UpdateConnectedDeviceUI()
    {
        Firmware.UploadFirmwareProgress = 0;
        Firmware.UploadWiFiProgress = 0;

        foreach (var connectedDevice in ConnectionManager.Instance.ConnectedDevices)
        {
            Firmware.MarkIfOutdated(connectedDevice);

            ConnectedDevices.Add(connectedDevice);

            // Sync SD card log format so newly connected devices match the UI selection
            connectedDevice.SdCardLogFormat = SelectedSdCardLogFormat;

            // Apply the current debug-mode toggle to streaming devices. The DebugDataReceived
            // subscription itself is managed centrally in OnConnectedDevicesCollectionChanged (wired
            // when the device is added to ConnectedDevices above, unwired when it's removed), so it
            // stays symmetric across reconnects instead of accumulating duplicate handlers.
            if (connectedDevice is AbstractStreamingDevice streamingDevice)
            {
                streamingDevice.SetDebugMode(IsDebugModeEnabled);
            }

            // The RATE chip needs no seeding here: SelectedStreamingFrequency reads the device
            // itself, and the Add above raises the collection change that announces it. The seed
            // this replaces (issue #686) existed only because the chip was a copy that started at
            // zero — and, being a once-only "if still unset" seed, it was also the reason the chip
            // then stated the first device's connect-time rate for the rest of the session
            // (issue #282).
        }

        _loggingDevices.ApplyLoggingModeToDevices();

        return Task.CompletedTask;
    }

    // Devices we've wired per-VM event handlers onto — both the logging-state PropertyChanged handler
    // and (for streaming devices) the DebugDataReceived handler. Tracked as one set so subscribe and
    // unsubscribe stay symmetric across Reset/Replace/add/remove and so Dispose can tear them all down.
    // ReferenceComparer keeps this an identity set: DaqifiStreamingDevice now has a value-based
    // GetHashCode over mutable fields, so a default HashSet would lose a device once its Name/IP/MAC
    // changed after insertion. Subscribe/unsubscribe symmetry requires tracking the exact instances.
    private readonly HashSet<IStreamingDevice> _subscribedDevices = new(ReferenceComparer<IStreamingDevice>.Instance);

    // Every change of the list comes through here, also one that the firmware code makes, so the
    // badge and the flyout's empty state always agree with the list.
    private void OnNotificationListCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(NotificationCount));
        OnPropertyChanged(nameof(NotificationsButtonName));
        OnPropertyChanged(nameof(HasNotifications));
    }

    private void OnConnectedDevicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // ObservableCollection.Clear() raises a Reset with OldItems == null, so we
        // can't rely on the args alone — diff against our tracked-subscription set
        // to handle Reset, Replace, and per-item adds/removes uniformly.
        var current = new HashSet<IStreamingDevice>(ConnectedDevices, ReferenceComparer<IStreamingDevice>.Instance);

        // A device that left takes its unknown SD state with it (#214): the entry only exists to
        // stop a stale flag on a CONNECTED device from holding the logging toggle ON, and keeping
        // it would leak an entry per disconnect for the process's lifetime. A device that
        // reconnects re-reports its state, so the doubt does not survive the reconnect either.
        _loggingDevices.ForgetDevicesNotIn(current);

        foreach (var stale in _subscribedDevices.Except(current, ReferenceComparer<IStreamingDevice>.Instance).ToList())
        {
            UnsubscribeDeviceEvents(stale);
            _subscribedDevices.Remove(stale);
        }

        foreach (var added in current.Except(_subscribedDevices, ReferenceComparer<IStreamingDevice>.Instance).ToList())
        {
            SubscribeDeviceEvents(added);
            _subscribedDevices.Add(added);
        }

        RaiseLoggingStateChanged();

        // The RATE chip reads whichever device RateChipDevice names, and this collection is most of
        // that answer: the first device to arrive is what the chip shows until a drawer is opened,
        // and a device leaving hands the chip to the next one (or to nothing) — including when it
        // leaves without being disconnected, which is why RateChipDevice tests membership rather
        // than trusting SelectedDevice, whose only clearer is DisconnectDeviceCommand.
        OnPropertyChanged(nameof(SelectedStreamingFrequency));

        // NOTE: the WiFi version probe is not fired from this subscription handler. It is
        // centralized in TriggerWifiFirmwareProbe, fired (debug-gated, at most once per device)
        // after a device connects and when debug mode is enabled. The WINC chip-info query it
        // sends (SYSTem:COMMunicate:LAN:GETChipInfo?) can choke a device with a blank/erased WINC —
        // exactly a fresh manufacturing unit needing a flash — which is why it is gated behind
        // debug mode rather than run unconditionally for every device.
    }

    /// <summary>
    /// Wires up the per-device handlers this view model owns: the device-state change handler and,
    /// for streaming devices, the debug-data handler. Paired with <see cref="UnsubscribeDeviceEvents"/>
    /// and driven from <see cref="OnConnectedDevicesCollectionChanged"/> so the two subscriptions are
    /// added and removed together (issue #592).
    /// </summary>
    private void SubscribeDeviceEvents(IStreamingDevice device)
    {
        device.PropertyChanged += OnDeviceStateChanged;
        if (device is AbstractStreamingDevice streamingDevice)
        {
            streamingDevice.DebugDataReceived += OnDebugDataReceived;
        }
    }

    /// <summary>
    /// Removes the per-device handlers wired by <see cref="SubscribeDeviceEvents"/>. Called when a
    /// device leaves <c>ConnectedDevices</c> and on <see cref="Dispose"/>, so a removed (or
    /// reconnecting) device never leaves a dangling debug subscription that keeps this view model
    /// rooted or fires after teardown.
    /// </summary>
    private void UnsubscribeDeviceEvents(IStreamingDevice device)
    {
        device.PropertyChanged -= OnDeviceStateChanged;
        if (device is AbstractStreamingDevice streamingDevice)
        {
            streamingDevice.DebugDataReceived -= OnDebugDataReceived;
        }
    }

    /// <summary>
    /// Mirrors the per-device state this shell displays: whether the device is logging to its SD
    /// card, and the rate it is streaming at.
    /// </summary>
    /// <remarks>
    /// Renamed from upstream's <c>OnDeviceLoggingStateChanged</c>, which is what it was until the
    /// rate joined it — the device moves its own rate (see
    /// <see cref="SelectedStreamingFrequency"/>) and this is the subscription that already sees it.
    /// <para>
    /// No dispatcher hop. <c>HydrateDeviceMetadata</c> raises <c>StreamingFrequency</c> on Core's
    /// callback thread, but the only consumer of either notification is a binding, and Avalonia's
    /// <c>InpcPropertyAccessorPlugin</c> subscribes through <c>WeakEvents.ThreadSafePropertyChanged</c>,
    /// which does the <c>CheckAccess()</c>-or-<c>Post</c> itself before the target is set (measured
    /// against the framework while investigating issue #264, which was closed as not-a-defect for
    /// exactly this reason). Marshalling here would be a second copy of that hop. The repo's
    /// existing marshals guard <c>ObservableCollection</c> mutations, which
    /// <c>WeakEvents.CollectionChanged</c> does <b>not</b> hop, and are still required.
    /// </para>
    /// </remarks>
    private void OnDeviceStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IStreamingDevice.IsLoggingToSdCard):
                RaiseLoggingStateChanged();
                break;
            // Announced for any connected device rather than only the chip's: the getter reads
            // whichever device RateChipDevice names, so a re-announcement for another one is a
            // re-read of the same value and costs a binding refresh, while filtering here would
            // have to duplicate that choice.
            case nameof(IStreamingDevice.StreamingFrequency):
            case nameof(IStreamingDevice.RunningStreamingFrequency):
                OnPropertyChanged(nameof(SelectedStreamingFrequency));
                break;
        }
    }

    private void RaiseLoggingStateChanged()
    {
        OnPropertyChanged(nameof(IsLogging));
        OnPropertyChanged(nameof(IsSdCardLoggingActive));
        RefreshCanToggleLogging();
    }

    /// <summary>
    /// A running session can always be stopped from the toggle that started it, and with no
    /// session running the app needs a measurement input. Device logging keeps its own active
    /// channel rule. While a start waits for the devices, neither (#871).
    /// </summary>
    /// <remarks>
    /// Without the <see cref="IsLogging"/> term the toggle could read ON and be disabled at once: a
    /// device still logging to its SD card after a reconnect has no subscribed channel (#537). The
    /// rule reads <see cref="IsLogging"/>, so it is evaluated again everywhere that announces a
    /// change of it which <see cref="UpdateUi"/> does not see: the device's own SD state (here, via
    /// <see cref="RaiseLoggingStateChanged"/>) and a refused stop in the setter. Without that, the
    /// end of an SD-only run left the toggle enabled with no active channel.
    /// </remarks>
    private void RefreshCanToggleLogging()
        => CanToggleLogging = !IsStartingRun && !_isQuitting &&
            (IsLogging || (IsLogToDeviceMode ? ActiveChannels.Count : ActiveInputChannels.Count) > 0);

    /// <summary>
    /// How long the current logging session has run, as HH:mm:ss, in either logging mode. A stream
    /// counts from its first sample (#1108). The hours keep counting past 24, because a session can
    /// run for days. Reads 00:00:00 while no session runs and while
    /// <see cref="IsWaitingForFirstSample"/>; the header hides the chip then.
    /// </summary>
    public string LoggingElapsed
    {
        get
        {
            var elapsed = _runClock?.Elapsed ?? TimeSpan.Zero;
            return $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
        }
    }

    /// <summary>
    /// True while a stream runs and has sent no sample yet (#1108). The header then says that it
    /// waits, in place of LIVE or REC and the clock, because nothing is recorded. The name is the
    /// phone's, where only a recording waits.
    /// </summary>
    public bool IsWaitingForFirstSample => _runClock?.IsWaiting == true;

    /// <summary>How long a stream may run with no sample before the Live Graph says what to do (#860).</summary>
    internal static readonly TimeSpan FirstSampleHintDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether the stream has waited for its first sample for <see cref="FirstSampleHintDelay"/> and
    /// the plot still has none. The Live Graph's STARTING STREAM state then shows a
    /// troubleshooting line in place of "Waiting for the first sample" (#860). Announced on each tick
    /// of the elapsed clock, so it needs no timer of its own; false on the first sample and when the
    /// session stops.
    /// </summary>
    public bool IsFirstSampleOverdue =>
        _runClock?.Waited >= FirstSampleHintDelay && Plotter?.HasPlotData != true;

    /// <summary>
    /// The Live Graph's line when <see cref="IsFirstSampleOverdue"/>: what to do about a stream that
    /// sends no sample (#860).
    /// </summary>
    /// <remarks>
    /// Over WiFi the usual cause is a board whose WiFi console stopped answering at the stream
    /// start. STOP and START do not bring it back; switching the board off and on does (#1262).
    /// Read on each tick of the elapsed clock, with <see cref="IsFirstSampleOverdue"/>.
    /// </remarks>
    public string FirstSampleOverdueHint =>
        DevicesThatMustSendData().Any(device => device.ConnectionType == ConnectionType.Wifi)
            ? $"No data yet. The device may have stopped answering. Push STOP. {Daqifi.Desktop.Device.WiFiDevice.WifiNoAnswer.Recovery}"
            : FirstSampleOverdueUsbHint;

    /// <summary>The <see cref="FirstSampleOverdueHint"/> for a stream with no WiFi device.</summary>
    internal const string FirstSampleOverdueUsbHint =
        "No data yet. Check the device connection, then press STOP and START again.";

    /// <summary>
    /// What the Live Graph says while a streaming device sends no data (#1152), for example "No data
    /// from Nq1 E898 for 8 s. Check the WiFi connection." One line for each silent device; empty
    /// when every device sends data.
    /// </summary>
    /// <remarks>
    /// The board's WiFi can go mute in the middle of a stream with the TCP connection open, and
    /// before this the graph kept its last 10 s of trace and REC ran on as if the data still came.
    /// The warning does not stop the recording: the samples received stay in it, and the warning
    /// clears when data comes again. After <see cref="StreamStallWatch.LostAfter"/> the device is
    /// treated as lost (<see cref="DeclareDeviceLost"/>). Read again on each tick of the elapsed
    /// clock, so it needs no timer of its own.
    /// </remarks>
    public string StreamStallMessage
    {
        get => _streamStallMessage;
        private set
        {
            if (_streamStallMessage == value)
            {
                return;
            }

            if (value.Length > 0 && _streamStallMessage.Length == 0)
            {
                _appLogger.Warning($"Stream stalled: {Common.Loggers.PrivateDetails.InText(value.ReplaceLineEndings(" "))}");
            }
            else if (value.Length == 0 && _streamStallMessage.Length > 0)
            {
                _appLogger.Information("Stream data comes again, or the stream stopped.");
            }

            _streamStallMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsStreamStalled));
        }
    }

    private string _streamStallMessage = "";

    /// <summary>Whether <see cref="StreamStallMessage"/> has a warning. The header shows NO DATA then.</summary>
    public bool IsStreamStalled => _streamStallMessage.Length > 0;

    /// <summary>
    /// What the desktop does with a device that sent no data for
    /// <see cref="StreamStallWatch.LostAfter"/>: the drop teardown and notice. A seam so the tests
    /// can see the call without the connection manager's device list.
    /// </summary>
    internal Action<IStreamingDevice, string> DeclareDeviceLost =
        (device, reason) => ConnectionManager.Instance.DeclareSilentDeviceLost(device, reason);

    // Set while a stream to the app runs; null otherwise.
    private StreamStallWatch? _stallWatch;

    /// <summary>Whether another program has the stream of a silent device (#1645).</summary>
    internal TakenStreamCheck TakenStreams { get; init; } = new();

    /// <summary>
    /// What the Live Graph says while a board that was in standby gets the start of its SD card log a
    /// second time (#1641). Empty otherwise. Without it, the user waits about 13 s and nothing tells why.
    /// </summary>
    public string CardLogRetryMessage { get; private set; } = "";

    /// <summary>Whether <see cref="CardLogRetryMessage"/> has a text.</summary>
    public bool IsCardLogRetried => CardLogRetryMessage.Length > 0;

    /// <summary>
    /// Reads <see cref="CardLogRetryMessage"/> again. Runs on the elapsed clock's tick, because the
    /// devices start on another thread, and when the start ends.
    /// </summary>
    private void RefreshCardLogRetry()
    {
        // The card logs start one after the other, so there is never more than one.
        var device = IsStartingRun ? ConnectedDevices.FirstOrDefault(connected => connected.IsRetryingSdCardLog) : null;
        var message = device is null ? "" : AbstractStreamingDevice.SdCardLogRetryText(device);
        if (message == CardLogRetryMessage)
        {
            return;
        }

        CardLogRetryMessage = message;
        OnPropertyChanged(nameof(CardLogRetryMessage));
        OnPropertyChanged(nameof(IsCardLogRetried));
    }

    // Every device that sent data in this stream is silent. Only a new frame ends it: a pause of the
    // tick clears the warning, and no data came (review of PR #1365).
    private bool _streamIsSilent;

    /// <summary>
    /// Judges each streaming device for silence: sets <see cref="StreamStallMessage"/>, and treats a
    /// device as lost after <see cref="StreamStallWatch.LostAfter"/>. Runs on the elapsed clock's tick.
    /// </summary>
    /// <remarks>
    /// Not while the devices are still starting: one can need longer than another, and one that has not
    /// had its start command yet must not read as silent.
    /// </remarks>
    private void CheckForStalledStream()
    {
        if (_stallWatch is null || IsStartingRun)
        {
            return;
        }

        var warnings = new List<string>();
        var lost = new List<(IStreamingDevice Device, string Reason)>();
        var judged = _stallWatch.Poll(StartedDevicesThatMustSendData());
        foreach (var (device, silentFor) in judged)
        {
            var rate = device.RunningStreamingFrequency;
            if (silentFor < StreamStallWatch.WarnAfter(rate))
            {
                TakenStreams.Forget(device);
                continue;
            }

            // The warning stays for a lost device too, in case the teardown leaves it connected
            // (a firmware update holds it).
            var label = DeviceLabels.For(device);
            // Not before the connection counts as lost: the question can take samples of a stream that only paused.
            var verdict = silentFor >= StreamStallWatch.LostAfter(rate) ? TakenStreams.Judge(device) : (TakenStreamCheck.Verdict?)null;
            warnings.Add(StreamStallWatch.Describe(
                label, device.ConnectionType, silentFor, taken: verdict == TakenStreamCheck.Verdict.Taken));

            // A taken stream is no lost connection: the board answered. And the disconnect could stop the
            // stream of the other program.
            if (verdict == TakenStreamCheck.Verdict.NotTaken)
            {
                lost.Add((device, $"{label} sent no data for {(int)silentFor.TotalSeconds} s, so the app " +
                                  "treats its connection as lost."));
            }
        }

        if (_stallWatch.FrameCame)
        {
            _streamIsSilent = false;
            // For a REC that came while the stream was silent: the plot had its data already.
            if (Plotter?.HasPlotData == true) { OnSampleArrived(); }
        }
        else if (judged.Count > 0 && warnings.Count == judged.Count)
        {
            _streamIsSilent = true;
        }

        // Another device sent data, so the STARTING STREAM hint does not speak for these (#1108). Only
        // the devices of the run: one that connected later was not told to start. They get the warning
        // and are never treated as lost, as when no device sends.
        warnings.AddRange(_stallWatch.WithoutFirstFrame()
            .Where(waiting => Run.Devices.Contains(waiting.Device)
                              && waiting.SilentFor >= StreamStallWatch.WarnAfter(waiting.Device.RunningStreamingFrequency))
            .Select(waiting => StreamStallWatch.DescribeNoFirstFrame(
                DeviceLabels.For(waiting.Device), waiting.Device.ConnectionType)));

        warnings.AddRange(DevicesThatMustSendData().Where(IsBackWithoutStream)
            .Select(back => StreamStallWatch.DescribeBack(DeviceLabels.For(back))));

        StreamStallMessage = string.Join(Environment.NewLine, warnings);
        foreach (var (device, reason) in lost)
        {
            DeclareDeviceLost(device, reason);
        }
    }

    /// <summary>A board of this run that was lost and is connected again: a new object, which nobody told to start.</summary>
    private bool IsBackWithoutStream(IStreamingDevice device) =>
        !Run.Devices.Contains(device) && Run.Devices.Any(started => DeviceSerials.SameDevice(started.DeviceSerialNo, device.DeviceSerialNo));

    /// <summary>
    /// The devices that stream to the app with at least one input on the Live Graph. A device with
    /// no input on has nothing to send, so its silence says nothing about the connection.
    /// </summary>
    private IEnumerable<IStreamingDevice> DevicesThatMustSendData() =>
        ConnectedDevices.Where(device => device.Mode == DeviceMode.StreamToApp
            && ActiveInputChannels.Any(channel => channel.DeviceSerialNo == device.DeviceSerialNo));

    /// <summary>
    /// The same devices, without one that connected after the start. A REC during a preview can start
    /// such a device later, and its wait for the first frame counts from then, not from its connect.
    /// </summary>
    private IEnumerable<IStreamingDevice> StartedDevicesThatMustSendData() =>
        DevicesThatMustSendData().Where(Run.Devices.Contains);

    /// <summary>
    /// Starts the legend's value timer while a session streams, and stops it after. A stop reads the
    /// values once more, so the legend keeps the last value the session saw.
    /// </summary>
    // Downstream-only: upstream's legend shows no value.
    internal void UpdateLegendValueTimer(bool streaming)
    {
        if (streaming && _legendValueTimer == null)
        {
            _legendValueTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LEGEND_VALUE_INTERVAL_MS) };
            _legendValueTimer.Tick += OnLegendValueTimerTick;
            _legendValueTimer.Start();
        }
        else if (!streaming && _legendValueTimer != null)
        {
            StopLegendValueTimer();
            RefreshLegendValues();
        }
    }

    /// <summary>Whether the legend's value timer is running. For tests.</summary>
    internal bool IsLegendValueTimerRunning => _legendValueTimer != null;

    private void OnLegendValueTimerTick(object? sender, EventArgs e) => RefreshLegendValues();

    /// <summary>Reads each legend row's value. The legend timer's tick.</summary>
    internal void RefreshLegendValues()
    {
        foreach (var row in LegendChannels)
        {
            row.RefreshValue();
        }

        SignalLab?.RefreshAlways();
    }

    private void StopLegendValueTimer()
    {
        if (_legendValueTimer == null) return;
        _legendValueTimer.Stop();
        _legendValueTimer.Tick -= OnLegendValueTimerTick;
        _legendValueTimer = null;
    }

    /// <summary>
    /// Keeps the elapsed clock in step with <see cref="IsLogging"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="IsLogging"/> has no single place where it changes: the setter announces it on
    /// several paths, and the device SD-card state and the connected-device list change it from
    /// outside the setter. Watching the announcement catches every one of them, so the clock
    /// cannot keep running behind a header that already says the session ended.
    /// </remarks>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(IsLogging) or nameof(IsStartingRun))
        {
            RaiseDeviceSetupLockChanged();
        }

        if (e.PropertyName == nameof(IsStartingRun))
        {
            RefreshCardLogRetry();
        }

        if (e.PropertyName == nameof(IsLogging))
        {
            // Both derive from IsLogging, so every path that announces it announces them too.
            RaiseRunStateChanged();
            UpdateLoggingElapsedTimer();
        }
        else if (e.PropertyName == nameof(IsRecording))
        {
            OnPropertyChanged(nameof(CanToggleRecording));
            LoggedData.RefreshNoSessionsText();
            UpdateLoggingElapsedTimer();
        }
    }

    /// <summary>Whether the elapsed clock counts a recording (true) or a preview (false).</summary>
    private bool _elapsedCountsRecording;

    // A device already recording to SD can start the timer on reconnect, without
    // changing the retained plot. Only a stream to this app dates that trace (#1062).
    private bool _elapsedCountsStream;
    public string LastStreamStopTime { get; private set; } = "";

    private void UpdateLoggingElapsedTimer()
    {
        var active = IsLogging;
        if (active && _loggingElapsedTimer == null)
        {
            _elapsedCountsStream = Run.IsOn && LoggingManager.Instance.CurrentMode == LoggingMode.Stream;
            if (_elapsedCountsStream) { SignalLab?.StartRun(); }
            foreach (var device in ConnectedDevices) { TakenStreams.Forget(device); }
            // The plot can still hold the last run's trace here, so the wait ends on the plot's next
            // change to "has data" and not on what it holds now.
            _runClock = new RunClock(_elapsedCountsStream ? LoggingClock : SdLogClock, waitForSample: _elapsedCountsStream);
            _elapsedCountsRecording = IsRecording;
            // Here, before the start commands the devices (ShowRunOn announces IsLogging first).
            _stallWatch = _elapsedCountsStream ? new StreamStallWatch(LoggingClock, ConnectedDevices) : null;
            _loggingElapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _loggingElapsedTimer.Tick += OnLoggingElapsedTimerTick;
            _loggingElapsedTimer.Start();
            RaiseRunClockChanged();
        }
        else if (active && IsRecording != _elapsedCountsRecording)
        {
            // Record on or off during a stream (#845): ELAPSED counts the state the header shows,
            // so a recording's clock starts at zero, as its session does. A stream that still waits
            // for its first sample goes on waiting, and a recording that starts while the stream is
            // silent has no sample yet, so it waits too.
            _elapsedCountsRecording = IsRecording;
            if (_streamIsSilent && _stallWatch is not null)
            {
                // Frames since the last tick came before REC, so they must not end its wait.
                _stallWatch.Poll(StartedDevicesThatMustSendData());
                _streamIsSilent = !_stallWatch.FrameCame;
            }

            if (!IsWaitingForFirstSample)
            {
                _runClock?.Restart(waitForSample: IsRecording && _streamIsSilent);
                RestartElapsedTick();
            }

            RaiseRunClockChanged();
        }
        else if (!active && _loggingElapsedTimer != null)
        {
            if (_elapsedCountsStream)
            {
                LastStreamStopTime = LoggingClock.GetLocalNow().ToString("T", CultureInfo.CurrentCulture);
                OnPropertyChanged(nameof(LastStreamStopTime));
            }
            StopLoggingElapsedTimer();
            // A run that could not start. A run that the user stops still gives samples here: see NotifyStreamingStopped.
            if (!LoggingManager.Instance.Active) { SignalLab?.EndRun(); }
            _stallWatch = null;
            _streamIsSilent = false;
            StreamStallMessage = "";
            RaiseRunClockChanged();
        }
    }

    /// <summary>A sample of this run reached the app: the wait ends and the clock starts (#1108).</summary>
    private void OnSampleArrived()
    {
        if (_runClock?.SampleArrived() == true)
        {
            RestartElapsedTick();
            RaiseRunClockChanged();
        }
    }

    /// <summary>Puts the tick on the clock's full seconds, so the header does not show them up to 1 s late.</summary>
    private void RestartElapsedTick()
    {
        _loggingElapsedTimer?.Stop();
        _loggingElapsedTimer?.Start();
    }

    private void RaiseRunClockChanged()
    {
        OnPropertyChanged(nameof(IsWaitingForFirstSample));
        OnPropertyChanged(nameof(LoggingElapsed));
        OnPropertyChanged(nameof(IsFirstSampleOverdue));
    }

    private void StopLoggingElapsedTimer()
    {
        if (_loggingElapsedTimer == null)
        {
            return;
        }

        _loggingElapsedTimer.Stop();
        _loggingElapsedTimer.Tick -= OnLoggingElapsedTimerTick;
        _loggingElapsedTimer = null;
        _runClock = null;
    }

    private void OnLoggingElapsedTimerTick(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(LoggingElapsed));
        OnPropertyChanged(nameof(IsFirstSampleOverdue));
        OnPropertyChanged(nameof(FirstSampleOverdueHint));
        CheckForStalledStream();
        RefreshCardLogRetry();
        StopRecordingAtItsLength();
    }

    private void UnwatchChannelDirections()
    {
        foreach (var source in ActiveChannels.OfType<INotifyPropertyChanged>())
        {
            source.PropertyChanged -= OnChannelDirectionChanged;
        }
    }

    // Changing a selected pin in the drawer does not change the subscription list (#1075).
    private void OnChannelDirectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(IChannel.IsOutput) or nameof(IChannel.IsPwmEnabled)))
        {
            return;
        }

        void Refresh()
        {
            // Core can also announce a parked change from a worker. Recheck the current set
            // when it lands, and skip duplicate announcements during a device state refresh.
            if (!_disposed && sender is IChannel channel && ActiveChannels.Contains(channel)
                && ActiveInputChannels.Contains(channel) != StreamedInputs.IsStreamedInput(channel))
            {
                RefreshInputChannels();
                RefreshCanToggleLogging();
            }
        }

        if (App.IsStarted && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Refresh);
        }
        else
        {
            Refresh();
        }
    }

    private void RefreshInputChannels()
    {
        ActiveInputChannels.Clear();
        foreach (var channel in ActiveChannels.Where(StreamedInputs.IsStreamedInput))
        {
            ActiveInputChannels.Add(channel);
        }

        // A legend row that names its device follows the device's name. Stop that before dropping it.
        foreach (var row in LegendChannels)
        {
            row.Dispose();
        }
        LegendChannels.Clear();
        foreach (var row in LegendChannelViewModel.CreateRows(
            ActiveInputChannels, ConnectionManager.Instance.ConnectedDevices))
        {
            if (Plotter != null) { row.RefreshTraceStyle(Plotter); }
            LegendChannels.Add(row);
        }

        SignalLab?.SetChannels(ActiveInputChannels);
    }

    private void OnPlotChanged(object? sender, PropertyChangedEventArgs args)
    {
        // The plot gets data only on its render tick, so this is on the UI thread.
        if (args.PropertyName == nameof(PlotLogger.HasPlotData) && Plotter.HasPlotData) { OnSampleArrived(); }

        if (args.PropertyName != nameof(PlotLogger.PlotModel)) { return; }
        // The render tick runs on the UI thread, but a new acquisition can clear its
        // predecessor's plot on a worker. The bound collection belongs to the UI.
        void Refresh()
        {
            foreach (var row in LegendChannels) { row.RefreshTraceStyle(Plotter); }
        }
        if (App.IsStarted && !Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(Refresh); }
        else { Refresh(); }
    }

    public async void UpdateUi(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case "ConnectedDevices":
                // Every change of the list starts with no run closed by it; see _runClosedByDeviceLoss.
                _runClosedByDeviceLoss = null;
                Run.PreviewWaitsForInput = false;
                ConnectedDevices.Clear();
                await UpdateConnectedDeviceUI();

                // Unsubscribe channels for devices that are no longer connected.
                // Covers auto-removal paths (physical unplug, WiFi timeout, serial removed)
                // that bypass DisconnectDevice and skip its per-channel Unsubscribe loop.
                var stillConnected = ConnectionManager.Instance.ConnectedDevices
                    .Select(d => d.DeviceSerialNo)
                    .ToHashSet();
                foreach (var orphan in LoggingManager.Instance.SubscribedChannels
                    .Where(c => !stillConnected.Contains(c.DeviceSerialNo))
                    .ToList())
                {
                    LoggingManager.Instance.Unsubscribe(orphan);
                }

                // The user's own DISCONNECT and REBOOT reach here and never the NotifyConnection
                // case below, so the last device leaving that way must close the session too (#537).
                CloseSessionIfNoDeviceIsLeft();

                // Probe the WiFi module version now that the device list (and each device's
                // initialization) has settled — this runs AFTER UpdateConnectedDeviceUI, so it never
                // races the connection handshake. The WiFi version is shown inline on the device pane,
                // so it must be populated on connect. A device with a blank/erased WINC simply times
                // out → "unknown", which is the correct display. The per-connection guard
                // (in WifiFirmwareProbe) keeps this to one probe each. Go through
                // TriggerWifiFirmwareProbe so the task is tracked for the pre-flash quiesce.
                Firmware.TriggerWifiFirmwareProbe();
                break;
            case nameof(LoggingManager.SubscribedChannels):
                UnwatchChannelDirections();
                ActiveChannels.Clear();
                foreach (var channel in ChannelOrder.ByHardwarePlace(LoggingManager.Instance.SubscribedChannels))
                {
                    ActiveChannels.Add(channel);
                    if (channel is INotifyPropertyChanged source)
                    {
                        source.PropertyChanged += OnChannelDirectionChanged;
                    }
                }
                RefreshInputChannels();
                break;
            case nameof(LoggingManager.Active):
                UpdateLegendValueTimer(LoggingManager.Instance.Active);
                break;
            case nameof(LoggingManager.LoggingSessions):
                LoggedData.AttachCollection(LoggingManager.Instance.LoggingSessions);
                LoggedData.NotifyLoggingSessionsChanged();
                break;
            case "NotifyConnection":
                var deviceConnection = ConnectionManager.Instance.NotifyConnection;
                if (deviceConnection)
                {
                    var reason = ConnectionManager.Instance.LastDisconnectReason;
                    var dropped = ConnectionManager.Instance.LastDroppedDevice;
                    ConnectionManager.Instance.NotifyConnection = false;
                    // Clear so a later notification that doesn't set its own reason never shows
                    // this one's stale device/reason text.
                    ConnectionManager.Instance.LastDisconnectReason = string.Empty;
                    ConnectionManager.Instance.LastDroppedDevice = null;

                    // AFTER the flag is consumed, never before. Closing the session writes
                    // LoggingManager.Active, and this view model is subscribed to that singleton
                    // too — so the write re-enters UpdateUi. With NotifyConnection still raised,
                    // that re-entry would show a second dialog for the same drop. Before the
                    // notice is composed, so the notice can say what happened to the run (#888).
                    CloseSessionIfNoDeviceIsLeft();

                    ShowDeviceLostNotice(reason, dropped);
                }
                break;
        }
        RefreshCanToggleLogging();
        _ = Firmware.RefreshFirmwareUpdatesAsync();
        RemoveNotification();
    }

    /// <summary>
    /// Ends the logging session when the LAST device of the run has gone, whatever took it: a
    /// spontaneous drop (issue #525) or the user's own DISCONNECT or REBOOT (issue #537).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called from two cases of <see cref="UpdateUi"/>. <c>"ConnectedDevices"</c> is the one every
    /// removal raises — <c>ConnectionManager.Disconnect</c> and <c>Reboot</c> raise only that, and
    /// the drop teardown reaches it through <c>Disconnect</c> as well. <c>"NotifyConnection"</c>
    /// also calls it, after its dialog flag is consumed; by then the first call has usually closed
    /// the session already, and this one is a no-op.
    /// </para>
    /// <para>
    /// A drop, like a manual disconnect, tears the device's channels out of <c>LoggingManager</c> — deliberately, see
    /// <c>ConnectionManager.TearDownDroppedDevice</c> — and that is what drives
    /// <see cref="CanToggleLogging"/> to false at the end of this handler. Without this, the
    /// session those channels belonged to was left running: the header kept reading LOGGING ON, the toggle that
    /// would clear it was disabled, and <c>LoggingManager.Active</c> stayed true with the session
    /// row never finalised. The only ways out were to reconnect the device AND re-enable a channel,
    /// or to restart the app.
    /// </para>
    /// <para>
    /// <b>Why this lives here rather than in the teardown.</b> The session is this view model's:
    /// the <see cref="IsLogging"/> setter is its single entry point, and only it knows the local
    /// <see cref="LoggingRun.IsOn"/> flag, owns the disk-space monitor, and can fan the stop out over the
    /// fleet. <c>ConnectionManager</c> knows about transports and would have to reach back through
    /// a new seam to say any of that. Writing <see cref="IsLogging"/> is also what makes this the
    /// same stop the user's own toggle and the disk-space hard stop perform — the writer is
    /// flushed, <c>SampleCount</c> is persisted by <c>LoggingManager.OnActiveChanged</c>, and the
    /// toggle is left OFF rather than ON-and-disabled — instead of a second way to end a session
    /// that could drift from the first.
    /// </para>
    /// <para>
    /// <b>Why only the LAST device.</b> One device dropping out of a fleet that is still streaming
    /// must not take the run away from the devices that are still recording — the same decision
    /// <c>LoggingFleet</c>'s partial-refusal handling already makes on the start path. So the stop
    /// is behind "no device of the run is left connected", and a drop with a recording sibling still
    /// present is a no-op here. A sibling that connected after the start records nothing, so it does
    /// not keep the run on (<see cref="LoggingRun.Devices"/>, #1352).
    /// </para>
    /// <para>
    /// The count comes from <c>ConnectionManager.Instance.ConnectedDevices</c>, not from this view
    /// model's own <see cref="ConnectedDevices"/>. The manager's list is the authority — the
    /// teardown removes the device from it synchronously, before raising the notification that
    /// brought us here — while this view model's copy is rebuilt from it by the
    /// <c>"ConnectedDevices"</c> case above, which clears the collection before repopulating it.
    /// That clear is only safe to read past because <c>UpdateConnectedDeviceUI</c> happens to
    /// complete synchronously; reading the authority instead means a rebuild that one day really
    /// did suspend could not leave this looking at a transiently empty list and end a session that
    /// still has devices behind it.
    /// </para>
    /// </remarks>
    private void CloseSessionIfNoDeviceIsLeft()
    {
        var connected = ConnectionManager.Instance.ConnectedDevices;
        if (connected.Count > 0 && (Run.Devices.Count == 0 || connected.Any(Run.Devices.Contains)))
        {
            return;
        }

        // Was there a session to close? With nothing connected, IsSdCardLoggingActive is false
        // by construction, so this is reading Run.IsOn.
        if (!IsLogging)
        {
            return;
        }

        _appLogger.Information(
            "The last device of the run went away while logging; closing the session.");

        // Read before the stop: the stop ends the preview state and closes the session.
        var wasRecording = IsRecording;
        var session = LoggingManager.Instance.CurrentMode == LoggingMode.Stream ? LoggingManager.Instance.Session : null;

        IsLogging = false;

        // After the stop: a session with samples is listed when it closes, and its save starts.
        var listed = wasRecording && session is not null
            && LoggingManager.Instance.LoggingSessions.Any(s => s.ID == session.ID);
        _runClosedByDeviceLoss = new ClosedRun(wasRecording, session, listed ? LoggingManager.Instance.LastSessionSave : null);
    }

    /// <summary>A run that <see cref="CloseSessionIfNoDeviceIsLeft"/> closed.</summary>
    /// <param name="WasRecording">True for a recording, false for a live preview.</param>
    /// <param name="Session">The stream session of a recording; null in SD-card mode.</param>
    /// <param name="Save">
    /// The background save of that session (<see cref="LoggingManager.LastSessionSave"/>); null when
    /// the session had no samples and was deleted.
    /// </param>
    private sealed record ClosedRun(bool WasRecording, LoggingSession? Session, Task<long?>? Save);

    /// <summary>
    /// The run the last device's removal closed, for the connection-lost notice (issue #888). Reset
    /// at the start of every <c>"ConnectedDevices"</c> pass, so a run the user's own DISCONNECT
    /// closed is never reported by a later drop.
    /// </summary>
    /// <remarks>
    /// A drop removes the device (one <c>"ConnectedDevices"</c> pass, which usually closes the
    /// run) before it raises the notification, so the notice cannot ask the session itself: by
    /// then it is closed. When the pass is suspended instead, the notification's own call to
    /// <see cref="CloseSessionIfNoDeviceIsLeft"/> closes the run and sets this, so either order
    /// gives the notice the same answer.
    /// </remarks>
    private ClosedRun? _runClosedByDeviceLoss;

    /// <summary>
    /// Connects a dropped USB board again when its cable comes back (issue #888). See
    /// <see cref="UsbReplugReconnector"/>. Settable so a test can drive the ports and the connect.
    /// </summary>
    internal UsbReplugReconnector ReplugReconnector { get; set; } = new();

    /// <summary>
    /// Shows the connection-lost notice: the device by its label, what happened to the run, and
    /// what to do next. It always shows for a drop. For a recording it says "saving" until the save
    /// is confirmed, then the committed sample count. For a USB board it also starts the replug
    /// watch, and when the same board is connected again the open notice says so.
    /// </summary>
    private void ShowDeviceLostNotice(string reason, IStreamingDevice? dropped)
    {
        var closed = _runClosedByDeviceLoss;
        _runClosedByDeviceLoss = null;

        ShowDeviceLostNotice(reason, dropped, RunOutcomeOfDeviceLoss(closed, dropped), closed?.Session?.Name, closed?.Save);
    }

    /// <summary>
    /// The notice itself, from what the drop did to the run. Internal so a test can hand it a save
    /// that is still pending, or one that fails.
    /// </summary>
    /// <returns>The notice's view model, which keeps changing while the notice is open.</returns>
    internal ErrorDialogViewModel ShowDeviceLostNotice(
        string reason,
        IStreamingDevice? dropped,
        DeviceLostNotice.RunOutcome outcome,
        string? sessionName,
        Task<long?>? save)
    {
        var state = new DeviceLostNotice.State(reason, outcome, sessionName, null, ReconnectsOnReplug: false,
            IsWifi: dropped?.ConnectionType == ConnectionType.Wifi,
            OtherProgram: (dropped as AbstractStreamingDevice)?.LostToOtherProgram ?? OtherProgramUse.None);
        var notice = new ErrorDialogViewModel(string.Empty, DeviceLostNotice.Title) { IsWarning = true };
        void Show(DeviceLostNotice.State next)
        {
            state = next;
            notice.Title = DeviceLostNotice.TitleOf(state);
            notice.ErrorMessage = DeviceLostNotice.Compose(state);
            notice.IsGoodNews = state.ReconnectedLabel is not null;
            _appLogger.Information($"Connection-lost notice: {Common.Loggers.PrivateDetails.InText(notice.ErrorMessage.ReplaceLineEndings(" "))}");
        }

        // When the watch ends without the board (the 2-minute window ended), the notice stops
        // promising a reconnect and says to connect the device from the Devices tab.
        var reconnects = dropped is not null && ReplugReconnector.Watch(
            dropped,
            reconnected => Show(state with { ReconnectedLabel = DeviceLabels.For(reconnected) }),
            use => Show(state with { ReconnectsOnReplug = false, OtherProgram = use }));
        Show(state with { ReconnectsOnReplug = reconnects });
        _ = _dialogService.ShowDialogAsync<ErrorDialog>(this, notice);

        if (state.Outcome == DeviceLostNotice.RunOutcome.RecordingSaving && save is not null)
        {
            _ = FollowRecordingSaveAsync(save, count => Show(state with
            {
                Outcome = count is null
                    ? DeviceLostNotice.RunOutcome.RecordingSaveNotConfirmed
                    : DeviceLostNotice.RunOutcome.RecordingSaved,
                SampleCount = count,
            }));
        }

        return notice;
    }

    /// <summary>
    /// Waits for the background save of a recording and hands its committed count to
    /// <paramref name="onSaved"/>, or null when the save could not be confirmed. Never throws: it
    /// runs unawaited. The continuation comes back to the caller's thread (the UI thread in the app).
    /// </summary>
    private static async Task FollowRecordingSaveAsync(Task<long?> save, Action<long?> onSaved)
    {
        long? count;
        try
        {
            count = await save;
        }
        catch (Exception)
        {
            count = null;
        }

        onSaved(count);
    }

    /// <summary>What the drop did to the run, for the connection-lost notice.</summary>
    private DeviceLostNotice.RunOutcome RunOutcomeOfDeviceLoss(ClosedRun? closed, IStreamingDevice? dropped)
    {
        // The board writes this log itself, so the loss of the cable does not have to end it (#1439).
        if (dropped is { IsLoggingToSdCard: true })
        {
            // The list can still hold the dropped device here: see _runClosedByDeviceLoss.
            return ConnectedDevices.Any(d => !ReferenceEquals(d, dropped) && _loggingDevices.IsKnownToBeSdLogging(d))
                ? DeviceLostNotice.RunOutcome.SdCardLogOthersContinue
                : DeviceLostNotice.RunOutcome.SdCardLog;
        }

        if (closed is not null)
        {
            if (!closed.WasRecording)
            {
                return DeviceLostNotice.RunOutcome.PreviewStopped;
            }

            if (closed.Session is null)
            {
                return DeviceLostNotice.RunOutcome.None;
            }

            // A session with samples is listed when it closes and its save starts; one with none is deleted.
            return closed.Save is not null
                ? DeviceLostNotice.RunOutcome.RecordingSaving
                : DeviceLostNotice.RunOutcome.RecordingNotSaved;
        }

        if (!Run.IsOn || LoggingManager.Instance.CurrentMode != LoggingMode.Stream)
        {
            return DeviceLostNotice.RunOutcome.None;
        }

        return Run.IsPreview
            ? DeviceLostNotice.RunOutcome.PreviewContinues
            : DeviceLostNotice.RunOutcome.RecordingContinues;
    }

    // MahApps ShowMessageAsync on the MetroWindow → IMessageBoxService (dialog_service
    // mechanism); MessageBoxButton.OK maps to MessageBoxButton.OK.
    public async Task<MessageBoxResult> ShowMessage(string title, string message, MessageBoxButton button)
    {
        return await MessageBox.ShowAsync(message, title, button, MessageBoxImage.Information);
    }

    /// <summary>The app's message box. A test puts its own here to read what the user is told.</summary>
    internal IMessageBoxService MessageBox { get; set; } = new AvaloniaMessageBoxService();

    /// <summary>
    /// What installing an update would cut off right now, since installing restarts the app.
    /// </summary>
    internal UpdateBlocker CurrentUpdateBlocker()
    {
        // A stopped session is still being saved for a moment afterwards, in the background.
        // IsRecording, not IsLogging (#845): a restart loses nothing of a preview.
        if (IsRecording || LoggingManager.Instance.IsSavingSession)
        {
            return UpdateBlocker.Logging;
        }

        // Three firmware signals, because no one of them sees every flash: the connection manager's
        // covers the coordinator's whole update, including the reboot and reconnect around the
        // write; this view model's covers an upload from the Devices pane; the bootloader watcher's
        // is the only one a manual flash from the connection dialog raises.
        if (ConnectionManager.Instance.IsFirmwareUpdateInProgress
            || Firmware.IsFirmwareUploading
            || App.ServiceProvider?.GetService<IBootloaderWatcher>()?.IsFlashInProgress == true)
        {
            return UpdateBlocker.FirmwareUpdate;
        }

        // The SD card pane lives in the main window, so the window count below cannot see it. Its
        // busy flag covers listing the card's files and importing one or all of them.
        if (IsSdCardTransferRunning)
        {
            return UpdateBlocker.SdCardTransfer;
        }

        // The Logged Data pane: importing a log file from disk, deleting a session, or deleting all.
        // Also the import of sessions from an earlier version, which runs from its notification
        // and commits in batches, so a restart part way leaves a session to import again (#513).
        if (LoggedData.IsLoggedDataBusy || PreviousVersionImportOffer.IsImporting)
        {
            return UpdateBlocker.LoggedDataBusy;
        }

        // A profile editor is in the main window too. Closing it is what saves the edit, so the
        // restart would discard it (#503 audit).
        if (ProfilesPaneViewModel.IsAnyEditorOpen)
        {
            return UpdateBlocker.ProfileBeingEdited;
        }

        // Anything else long-running (an export, a firmware or connection dialog) runs in a window
        // of its own. Listing each operation would always miss the next one, so any window besides
        // the main one blocks the install, if the user can see it and it is not closing (#769).
        if (UpdateWindows.FindHolding() is not null)
        {
            return UpdateBlocker.OtherWindowOpen;
        }

        return UpdateBlocker.None;
    }

    /// <summary>The title of the window that holds an update's restart, or <c>null</c> (#769).</summary>
    internal string? UpdateHoldingWindowTitle() => UpdateWindows.FindHolding()?.Title;

    /// <summary>
    /// The windows of this process now, for the update's window check. A test replaces it: no
    /// Avalonia lifetime runs there.
    /// </summary>
    internal Func<IReadOnlyList<OpenWindow>> OpenWindows { get; set; } = ListOpenWindows;

    private UpdateWindowCheck? _updateWindows;

    private UpdateWindowCheck UpdateWindows => _updateWindows ??= new UpdateWindowCheck(() => OpenWindows(), _appLogger);

    private static IReadOnlyList<OpenWindow> ListOpenWindows() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.Windows.Select(window => new OpenWindow(
                window.GetType().Name,
                window.Title,
                IsMain: ReferenceEquals(window, desktop.MainWindow),
                window.IsVisible,
                // Avalonia clears PlatformImpl before it raises Closed, and removes the window
                // from the list only after Closed. A dialog's answer arrives in Closed.
                IsClosing: window.PlatformImpl is null,
                (window.Owner as Window)?.GetType().Name)).ToList()
            : [];

    private AppUpdateViewModel? _appUpdate;

    /// <summary>
    /// The UPDATES section of the settings drawer, and the checks for a newer version (#346). The
    /// section downloads an update and then restarts to install it (#343). An update it finds also
    /// goes to the bell, whose button opens this section. Replaces the old check against the WPF
    /// app's releases (#345).
    /// </summary>
    public AppUpdateViewModel AppUpdate => _appUpdate ??= new AppUpdateViewModel(
        AppUpdates.Current,
        CurrentUpdateBlocker,
        // A modal box, not ConfirmOverlay: that overlay is only drawn inside the Profiles pane, so
        // from the settings drawer it would wait on a question nobody can see.
        async (message, title) =>
        {
            IsNotificationsOpen = false;
            return await MessageBox.ShowAsync(message, title, MessageBoxButton.OKCancel, MessageBoxImage.Question)
                   == MessageBoxResult.OK;
        },
        _notificationCenter.NewSlot().Show,
        // The bell entry's button. Opening the drawer closes the bell (one panel at a time, #615).
        () => IsAppSettingsOpen = true,
        _appLogger,
        attempts: new UpdateAttemptMarker(Path.Combine(Daqifi.Desktop.Common.AppDataPaths.DataDirectory, "update-attempt")),
        // Download progress arrives on a background thread.
        post: action => Dispatcher.UIThread.Post(action),
        // The release notes of the version on offer, from its GitHub release (#347). Fetched only
        // while an update is on offer, and never awaited by the update itself.
        fetchReleasePage: GitHubReleaseNotes.FetchPageAsync,
        // Names the window that holds the restart, so the user knows what to close (#769).
        holdingWindow: UpdateHoldingWindowTitle,
        // A live preview does not hold the restart, and the updater exits with no window close.
        beforeExit: Shutdown);

    public void CloseFlyouts()
    {
        LoggedData.IsLoggingSessionSettingsOpen = false;
        IsLiveGraphSettingsOpen = false;
        IsLogSummaryOpen = false;
        IsNotificationsOpen = false;
    }

    /// <summary>
    /// Handles debug mode toggle changes
    /// </summary>
    partial void OnIsDebugModeEnabledChanged(bool value)
    {
        if (value)
        {
            _appLogger.Information("[DEBUG_MODE] Debug mode enabled - detailed diagnostics will be logged");
            DebugData.Clear();
            // WiFi firmware is debug-gated; now that it's visible, read the version for the
            // already-connected devices (the per-connection guard runs it at most once each).
            Firmware.TriggerWifiFirmwareProbe();
        }
        else
        {
            _appLogger.Information("[DEBUG_MODE] Debug mode disabled");
            // Hide all WiFi-firmware concerns from the normal view: drop any "WiFi firmware out of
            // date" prompts and forget which devices were checked so re-enabling re-probes fresh.
            Firmware.WifiFirmwareProbe.Reset(ConnectedDevices.ToList());
        }

        // Notify all connected devices about debug mode change
        foreach (var device in ConnectedDevices)
        {
            if (device is AbstractStreamingDevice streamingDevice)
            {
                streamingDevice.SetDebugMode(value);
            }
        }
    }

    /// <summary>
    /// Command to clear debug data
    /// </summary>
    [RelayCommand]
    private void ClearDebugData()
    {
        DebugData.Clear();
        _appLogger.Information("[DEBUG_MODE] Debug data cleared");
    }

    /// <summary>
    /// Command to open debug window
    /// </summary>
    [RelayCommand]
    private void OpenDebugWindow()
    {
        var debugWindow = new DebugWindow(this);
        debugWindow.Show();
    }

    /// <summary>
    /// Handles debug data received from devices
    /// </summary>
    private void OnDebugDataReceived(DebugDataModel debugData)
    {
        DebugData.AddEntry(debugData);
    }

    #endregion

    #region Disk Space Monitoring

    // IDiskSpaceMonitorHost implementation. The coordinator owns the gate/monitor/event logic and
    // reaches back here only to stop the session and present dialogs — both of which are WPF concerns
    // and must be marshalled to the UI thread because the monitor's threshold events fire on its
    // background timer thread.

    /// <summary>
    /// Stops the active logging session in response to critically-low disk space. Marshalled to the UI
    /// thread without blocking the monitor's timer thread (the previous handler used BeginInvoke).
    /// </summary>
    void IDiskSpaceMonitorHost.StopLogging()
    {
        // Avalonia's Dispatcher.UIThread always exists; in a headless host Post() lands on an
        // unpumped loop, matching the original BeginInvoke's no-op when the dispatcher was gone.
        // The recording, not the stream (#845): the monitor runs only while a run records, and a
        // preview writes nothing. A recording started from idle stops its stream with it, as before.
        if (Dispatcher.UIThread.CheckAccess())
        {
            IsRecording = false;
            return;
        }

        Dispatcher.UIThread.Post(() => IsRecording = false);
    }

    /// <summary>
    /// Presents a disk-space dialog. The pre-logging gate calls this on the UI thread; the low/critical
    /// events call it from the monitor's timer thread, so off-thread calls are marshalled (non-blocking,
    /// matching the previous BeginInvoke handlers).
    /// </summary>
    Task IDiskSpaceMonitorHost.ShowDiskSpaceMessageAsync(string title, string message)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => _ = ShowDiskSpaceMessage(title, message));
            return Task.CompletedTask;
        }

        return ShowDiskSpaceMessage(title, message);
    }

    private async Task ShowDiskSpaceMessage(string title, string message)
    {
        try
        {
            await MessageBox.ShowAsync(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed to show disk space warning dialog");
        }
    }

    #endregion

    #region IDisposable

    private bool _disposed;

    /// <summary>
    /// Tears down the resources and event subscriptions this view model owns. Invoked once when the
    /// main window closes (see <c>MainWindow</c>). Consolidates the previously ad-hoc cleanup into a
    /// single deterministic path (issue #592): the disk-space coordinator, the transient
    /// network-settings status timer, the logging elapsed-time timer, and the long-lived singleton /
    /// per-device event subscriptions wired up in the constructor (which would otherwise pin this view
    /// model for the life of the process).
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _assistant?.Dispose();

        // The update checks every few hours and the watch of an offered update (#346).
        _appUpdate?.Dispose();

        // Disk-space gating/monitoring coordinator (owns the IDiskSpaceMonitor and its subscriptions).
        Run.DiskSpace?.Dispose();
        Run.DiskSpace = null;


        // Transient device-name "applied" status timer.
        CancelAndDisposeFriendlyNameAppliedCts();

        // Friendly-name and WiFi-settings sync subscribe on the selected device
        // (OnSelectedDeviceChanged), and that device is rooted by ConnectionManager.Instance.ConnectedDevices,
        // so without this the disposed VM stays reachable via the device's PropertyChanged delegate.
        if (SelectedDevice is INotifyPropertyChanged selectedNotifier)
        {
            selectedNotifier.PropertyChanged -= OnSelectedDeviceFriendlyNameChanged;
        }
        NetworkSettings.Device = null;

        // Logging elapsed-time DispatcherTimer.
        StopLoggingElapsedTimer();

        StopLegendValueTimer();

        // Unsubscribe from the long-lived singletons + the VM's own collection so they don't keep this
        // view model alive after the window closes. (-= is a no-op for handlers that were never wired,
        // e.g. in non-window-init construction paths.)
        ConnectionManager.Instance.PropertyChanged -= UpdateUi;
        LoggingManager.Instance.PropertyChanged -= UpdateUi;
        LoggingManager.Instance.RecordingReplaced -= LoggedData.OnRecordingReplaced;
        if (Plotter != null) { Plotter.PropertyChanged -= OnPlotChanged; }
        SignalLab?.Dispose();
        _signalLabEngine?.Dispose();
        UnwatchChannelDirections();
        AbstractChannel.ScaleResultsRejected -= OnScaleResultsRejected;
        AbstractStreamingDevice.StreamGapDetected -= OnStreamGapDetected;
        ConnectedDevices.CollectionChanged -= OnConnectedDevicesCollectionChanged;
        NotificationList.CollectionChanged -= OnNotificationListCollectionChanged;

        // Per-device subscriptions (logging-state PropertyChanged + debug-data) wired up as devices
        // are added in OnConnectedDevicesCollectionChanged. Left subscribed, a device keeps this VM
        // rooted, and a late debug callback would queue work for the UI thread during shutdown.
        foreach (var device in _subscribedDevices)
        {
            UnsubscribeDeviceEvents(device);
        }
        _subscribedDevices.Clear();

        // The session-list view model observes the singleton LoggingManager.LoggingSessions collection.
        LoggedData.DetachCollection();

        // The Logged Data pane's SD list observes ConnectionManager and the selected device (#833).
        DeviceLogsViewModel?.Dispose();

        GC.SuppressFinalize(this);
    }

    #endregion
}
