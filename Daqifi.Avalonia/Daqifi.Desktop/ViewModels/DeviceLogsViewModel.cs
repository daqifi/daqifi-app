using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform; // Avalonia 12: IClipboard.SetTextAsync is an extension method
using Avalonia.Platform.Storage;
using Daqifi.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile; // StorageExportWriter: a picked file can have no path (#587)
using Daqifi.Demo;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Core.Device.SdCard;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// Represents the current state of the SD card in the connected device.
/// </summary>
public enum SdCardState
{
    /// <summary>SD card state has not yet been determined.</summary>
    Unknown,
    /// <summary>SD card is present and accessible.</summary>
    Ok,
    /// <summary>No SD card is installed in the device.</summary>
    NotPresent,
    /// <summary>SD card is present but an error occurred accessing it.</summary>
    Error,
    /// <summary>
    /// The card is fine, but the device is busy doing something that rules out file access —
    /// streaming, or logging to the card. Distinct from <see cref="Error"/> on purpose: painting the
    /// red "SD CARD ERROR" panel over an ordinary, self-clearing condition is the same mistake as
    /// filing a Sentry issue for it, one layer up (issue #146).
    /// </summary>
    Busy
}

public partial class DeviceLogsViewModel : ObservableObject, IDisposable
{
    private readonly IAppLogger _logger;
    private readonly ISdCardSessionImporter? _importerOverride;

    /// <summary>
    /// The device whose <c>IsConnected</c> notifications are currently subscribed. Held separately
    /// from <see cref="SelectedDevice"/> so the old device can be detached after the property has
    /// already moved on — see <see cref="WatchSelectedDeviceConnectivity"/>.
    /// </summary>
    private IStreamingDevice? _connectivityWatchedDevice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWifiRefreshPrompt))]
    [NotifyPropertyChangedFor(nameof(IsBusyBarMoving))]
    [NotifyCanExecuteChangedFor(nameof(RefreshFilesCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportAllFilesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportFileToCsvCommand))]
    private bool _isBusy;

    /// <summary>
    /// An import or an export starts only on an idle pane (#1404). <see cref="IsBusy"/> covers the
    /// pane, and a second operation behind the cover would share its text and its Cancel.
    /// </summary>
    private bool IsIdle => !IsBusy;

    /// <summary>
    /// Refuses a start, and says why: while the pane is busy, and during a firmware update, which
    /// restarts the device. The update does the same check of <see cref="IsBusy"/>, and both run on
    /// the UI thread, so they never run together.
    /// </summary>
    private async Task<bool> RefuseWhileBusy()
    {
        if (!IsBusy && !IsFirmwareUpdateRunning) return false;

        await ReportImportOutcome(new SdCardOutcome(
            "SD Card In Use",
            IsBusy
                ? "The app is busy with the SD card. Wait until it finishes, or cancel it, and then try again."
                : LockedByFirmwareUpdateMessage,
            IsFailure: false));
        return true;
    }

    /// <summary>Why the SD card cannot be used during a firmware update.</summary>
    internal const string LockedByFirmwareUpdateMessage =
        "A firmware update is running, and it restarts the device. Wait until it finishes, and then try again.";

    /// <summary>True from the "yes" to an UPDATE or FLASH WIFI until that run ends, also when it fails.</summary>
    private static bool IsFirmwareUpdateRunning => ConnectionManager.Instance.IsFirmwareUpdateInProgress;

    /// <summary>A listing that waited for the update runs now.</summary>
    private void OnFirmwareUpdateInProgressChanged(object? sender, EventArgs e) => UiThread.RunOrPost(RefreshIfStale);

    /// <summary>How much of a log has arrived from the card (#1252); null when that is not known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusyBarMoving))]
    private int? _busyPercent;

    /// <summary>The busy bar moves from side to side: there is no percentage to show.</summary>
    public bool IsBusyBarMoving => IsBusy && BusyPercent is null;

    /// <summary>The clock of the download's progress; a test puts its own here.</summary>
    internal TimeProvider BusyClock = TimeProvider.System;

    /// <summary>
    /// Shows the progress of <paramref name="file"/> on the busy overlay until it is disposed. It
    /// writes only while Cancel is offered: "Cancelling..." and "Saving ..." must stay.
    /// </summary>
    /// <param name="file">The log, the first one of a recording.</param>
    /// <param name="verb">What the app does with it.</param>
    /// <param name="place">Which log of how many.</param>
    /// <param name="laterParts">The later logs that the app downloads with it.</param>
    private SdCardLogProgress ShowProgress(
        SdCardFile file, string verb, string? place = null, IReadOnlyList<SdCardFile>? laterParts = null) =>
        new(laterParts is not { Count: > 0 } ? file : new SdCardFile
            {
                FileName = $"{file.DisplayName} and {laterParts.Count} more",
                SizeInBytes = laterParts.Sum(part => part.SizeInBytes) is { } bytes && laterParts.All(part => part.SizeInBytes != null)
                    ? file.SizeInBytes + bytes : null,
            },
            verb, place,
            (message, percent) =>
            {
                if (!CanCancelBusyOperation) { return; }
                BusyPercent = percent;
                BusyMessage = message;
            },
            update => UiThread.Post(update), BusyClock);

    // A refresh, an import and an import-all can overlap (on different devices, say), so busy is a
    // count, not a flag: one finishing must not report the pane idle while another still runs. An
    // app update waits on IsBusy (#503).
    private int _busyOperations;

    /// <summary>Keeps the computer or the phone awake during an operation with the SD card. Settable for the tests.</summary>
    internal IKeepAwake KeepAwake { get; set; } = KeepAwakeOwner.ForThisProcess;

    internal void BeginBusy()
    {
        _busyOperations++;
        KeepAwake.Acquire();
        IsBusy = true;
    }

    // Cancels the downloads that the overlay's Cancel can stop (#1252). One source for all of them:
    // the overlay covers the pane, so one Cancel stops what it covers. It is replaced only when
    // the pane is idle, so an operation never starts with a token that was cancelled before it.
    private CancellationTokenSource _busyCancellation = new();

    /// <summary>
    /// Starts a busy operation that the overlay's Cancel can stop (#1252), and gives the token to
    /// pass to it. End it with <see cref="EndBusy"/>, as for <see cref="BeginBusy"/>.
    /// </summary>
    internal CancellationToken BeginCancellableBusy()
    {
        BeginBusy();
        CanCancelBusyOperation = !_busyCancellation.IsCancellationRequested;
        return _busyCancellation.Token;
    }

    /// <summary>True while the busy overlay shows an operation that its Cancel can stop.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelBusyOperationCommand))]
    private bool _canCancelBusyOperation;

    /// <summary>
    /// Stops the SD card downloads that are running (#1252). Core ends a cancelled download at
    /// once, also when it waits on a card that sends nothing, so the pane comes back in less than
    /// a second instead of after the 90 s stall timeout.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCancelBusyOperation))]
    private void CancelBusyOperation()
    {
        // A tap that was queued before the Cancel went away (see CloseCancelBefore) does nothing.
        if (!CanCancelBusyOperation) return;

        CanCancelBusyOperation = false;
        BusyPercent = null;
        BusyMessage = "Cancelling...";
        _logger.Information("The user cancelled an SD card operation.");

        // CancelAsync: the token's callbacks (Core's unwind among them) run on the pool, not on
        // the UI thread.
        _ = _busyCancellation.CancelAsync();
    }

    /// <summary>
    /// Removes Cancel before a step that does not stop on a cancel, and shows
    /// <paramref name="message"/>. Runs on the UI thread, where Cancel runs, so the two cannot
    /// cross: returns false when the user cancelled first, and then nothing is changed.
    /// </summary>
    private bool CloseCancelBefore(string message, CancellationToken ct)
    {
        var open = false;
        void Close()
        {
            if (ct.IsCancellationRequested) return;
            open = true;
            CanCancelBusyOperation = false;
            BusyPercent = null;
            BusyMessage = message;
        }

        UiThread.Invoke(Close);
        return open;
    }

    internal void EndBusy()
    {
        if (_busyOperations > 0)
        {
            _busyOperations--;
            KeepAwake.Release();
        }

        if (_busyOperations > 0) { return; }

        IsBusy = false;
        BusyPercent = null;
        BusyMessage = string.Empty;
        CanCancelBusyOperation = false;
        if (_busyCancellation.IsCancellationRequested)
        {
            _busyCancellation = new CancellationTokenSource();
        }

        // A session that ended during an import left the list stale; list it now (#780).
        RefreshIfStale();
    }

    [ObservableProperty]
    private string _busyMessage;

    [ObservableProperty]
    private ObservableCollection<IStreamingDevice> _connectedDevices;

    [ObservableProperty]
    private IStreamingDevice _selectedDevice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoFiles))]
    [NotifyPropertyChangedFor(nameof(HasFiles))]
    [NotifyPropertyChangedFor(nameof(HasPartialListing))]
    [NotifyPropertyChangedFor(nameof(HasSdCardNotPresent))]
    [NotifyPropertyChangedFor(nameof(HasSdCardError))]
    [NotifyPropertyChangedFor(nameof(HasSdCardBusy))]
    [NotifyPropertyChangedFor(nameof(SdCardStatusLine))]
    [NotifyPropertyChangedFor(nameof(SdCardStatusCaption))]
    [NotifyPropertyChangedFor(nameof(HasWifiRefreshPrompt))]
    private SdCardState _sdCardState = SdCardState.Unknown;

    [ObservableProperty]
    private string _sdCardErrorMessage = string.Empty;

    /// <summary>
    /// Actionable guidance for the current SD card error, set by <see cref="SdCardFailureClassifier"/>
    /// and shown in the error panel. Defaults to the generic card guidance.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BusyStopLabel))]
    private string _sdCardErrorGuidance = SdCardFailureClassifier.OPERATION_FAILED_GUIDANCE;

    /// <summary>
    /// What the last finished import had to say, as bindable state, or empty when there is nothing
    /// to report. Set by <see cref="ReportImportOutcome"/> from the same <see cref="SdCardOutcome"/>
    /// the dialog is built from, so the two surfaces cannot word the same event differently.
    /// </summary>
    /// <remarks>
    /// This exists because an import outcome had exactly one surface — a modal dialog — and the
    /// mobile head has nowhere to put one. <see cref="AvaloniaMessageBoxService"/> shows a
    /// <c>MessageDialog</c>, which is a <c>Window</c> owned by
    /// <c>IClassicDesktopStyleApplicationLifetime.MainWindow</c>; under the single-view lifetime
    /// Android and iOS run there is no window to own it, so <c>ShowAsync</c> returns
    /// <c>MessageBoxResult.None</c> and the message is silently dropped. The result on the phone
    /// was an import that failed, succeeded or did nothing and looked identical in all three cases
    /// (issue #521).
    /// <para>So the outcome is held as state here, which each head renders in its own idiom: the
    /// desktop head keeps its dialog, and the mobile view binds an inline notice — the same
    /// affordance it already uses for the SD card error panel and the shell uses for a failed
    /// connect. It is deliberately NOT a second message-building path: both surfaces read the one
    /// <see cref="SdCardOutcome"/> that <see cref="SdCardImportReport.DescribeImport"/> or
    /// <see cref="SdCardImportReport.DescribeImportFailure"/> produced.</para>
    /// <para>Not a fix for <c>AvaloniaMessageBoxService</c> itself, which is still mute on mobile
    /// for every one of its other callers and leaves no trace when it drops a message. That is a
    /// wider gap than this view — it is reported in this change's pull request rather than widened
    /// into here, because giving the single-view lifetime a dialog host is a decision of its own and
    /// a modal is not the mobile idiom.</para>
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImportOutcome))]
    private string _importOutcomeMessage = string.Empty;

    /// <summary>
    /// The title of the outcome, the heading of the mobile notice. It is the caption of the desktop
    /// dialog, so a stopped or cancelled import reads the same on both heads (#1346).
    /// </summary>
    [ObservableProperty]
    private string _importOutcomeTitle = string.Empty;

    /// <summary>
    /// Whether the mobile notice is amber: an Import All that stopped (#1346) or left something on the card, or an
    /// import or a CSV export that is not complete or that the user cancelled. None is a failure, and none is complete.
    /// </summary>
    [ObservableProperty]
    private bool _importOutcomeIsWarning;

    /// <summary>
    /// Whether <see cref="ImportOutcomeMessage"/> reports a failure rather than a completed import.
    /// Drives the notice's styling; the text itself says what happened either way.
    /// </summary>
    [ObservableProperty]
    private bool _importOutcomeIsFailure;

    /// <summary>True when there is an import outcome to show.</summary>
    public bool HasImportOutcome => !string.IsNullOrEmpty(ImportOutcomeMessage);

    /// <summary>
    /// The session that the last single-file import made, which the outcome's Open session action
    /// opens (#1214). After a failure, the part of the log that is saved (#1478). Null when there is
    /// none, after an Import All summary or an export, and when the notice is dismissed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenImportedSession))]
    private LoggingSession? _importedSession;

    /// <summary>True when the import outcome can open the session that the import made.</summary>
    public bool CanOpenImportedSession => ImportedSession is not null;

    /// <summary>The label of the action that opens an imported session, on the dialog and the notice.</summary>
    internal const string OpenSessionLabel = "Open session";

    /// <summary>The label of the action that shows an exported CSV in its folder, as on the Export window.</summary>
    internal const string OpenFolderLabel = "Open folder";

    /// <summary>Shows a file in the file manager; a test replaces it.</summary>
    internal Action<string> ShowInFileManager { get; set; } = Helpers.ExternalLaunch.ShowInFileManager;

    /// <summary>
    /// Raised when the user asks to see the session that an import made (#1214). The host shows its
    /// list of the sessions on this computer and opens the session there: the desktop Logged Data
    /// pane switches to ON THIS COMPUTER, the phone to IN THIS APP.
    /// </summary>
    public event Action<LoggingSession>? OpenSessionRequested;

    private ObservableCollection<SdCardFile> _deviceFiles;

    public ObservableCollection<SdCardFile> DeviceFiles
    {
        get => _deviceFiles;
        set
        {
            if (Equals(_deviceFiles, value)) return;

            if (_deviceFiles != null)
            {
                _deviceFiles.CollectionChanged -= OnDeviceFilesCollectionChanged;
            }

            if (SetProperty(ref _deviceFiles, value))
            {
                if (_deviceFiles != null)
                {
                    _deviceFiles.CollectionChanged += OnDeviceFilesCollectionChanged;
                }
                OnPropertyChanged(nameof(HasNoFiles));
                OnPropertyChanged(nameof(HasFiles));
                OnPropertyChanged(nameof(HasPartialListing));
            }
        }
    }

    // SD file access (LIST / download) is transport-agnostic (issue #1): the firmware routes SD
    // replies to the requesting link (USB or WiFi/TCP — daqifi-nyquist-firmware #598/#599) and
    // Core's SD path drives its consumer swap against the transport stream regardless of type.
    // Gate on "device supports SD + connected" (issue #1's own prescription), NOT connection type
    // alone: IsConnected must be checked because a device can drop mid-session (silently over
    // WiFi) while still selected — a non-null-but-disconnected Core would otherwise pass the
    // GetConnectedCoreDevice null-guard and run SD ops against a dead transport.
    // Over WiFi only where Core allows SD file operations over WiFi: firmware newer than 3.10.0.
    // Older firmware can cut a WiFi listing short (#857, IStreamingDevice.SupportsSdOverWifi).
    // SelectedDevice is read exactly once and passed on — the observable property is nullable and
    // could flip to null between two reads under selection/disconnect reentrancy (Qodo
    // "SelectedDevice double-read race").
    public bool CanAccessSdCard => CanAccessSdCardOf(SelectedDevice);

    private static bool CanAccessSdCardOf(IStreamingDevice? device) =>
        device is { IsConnected: true } &&
        (device.ConnectionType == ConnectionType.Usb ||
         device.ConnectionType == ConnectionType.Wifi && device.SupportsSdOverWifi);

    /// <summary>
    /// True when the selected device is connected over WiFi and Core does not allow SD file
    /// operations over WiFi on it (<see cref="IStreamingDevice.SupportsSdOverWifi"/>: a firmware
    /// with the WiFi SD defect, or an unknown one), so the pane tells the user to connect by USB
    /// (#857).
    /// </summary>
    public bool NeedsUsbForSdCard =>
        SelectedDevice is { IsConnected: true, ConnectionType: ConnectionType.Wifi, SupportsSdOverWifi: false };

    /// <summary>
    /// False when this app cannot connect a device by USB: the iOS head, which has no USB host
    /// (#983). The desktop (serial) and Android (USB OTG) can. The mobile pane sets it from
    /// <c>MobileUsbConnector.IsAvailable</c>. When false, the texts below and the SD failure
    /// guidance send the user to the desktop app instead of to a USB cable on this phone.
    /// </summary>
    public bool CanUseUsb { get; init; } = true;

    /// <summary>True in the mobile pane: a text about the storage then names the phone, not a computer.</summary>
    public bool IsOnPhone { get; init; }

    /// <summary>The mobile pane's no-device text: how the user can connect a device here.</summary>
    public string NoDeviceHint => CanUseUsb ? NoDeviceUsbHint : NoDeviceWifiOnlyHint;

    /// <summary>The text on the <see cref="NeedsUsbForSdCard"/> card in the mobile pane.</summary>
    public string NeedsUsbForSdCardHint =>
        SelectedDevice is DemoDevice ? DemoHasNoCardHint : CanUseUsb ? NeedsUsbHint : NeedsDesktopAppHint;

    /// <summary>The title over <see cref="NeedsUsbForSdCardHint"/> in the desktop pane.</summary>
    public string NeedsUsbForSdCardTitle => SelectedDevice is DemoDevice ? "NO SD CARD" : "CONNECT BY USB";

    internal const string DemoHasNoCardHint =
        "The demo board has no SD card. A Nyquist can log to its card with no computer connected.";

    internal const string NoDeviceUsbHint =
        "Connect a DAQiFi over WiFi or a USB-C cable to see the log files on its SD card.";
    internal const string NoDeviceWifiOnlyHint =
        "Connect a DAQiFi over WiFi to see the log files on its SD card.";
    internal const string NeedsUsbHint =
        "Reading the SD card over WiFi is not supported on this firmware. Connect the device by USB to read its SD card.";
    internal const string NeedsDesktopAppHint =
        "Reading the SD card over WiFi is not supported on this firmware. To read the SD card, connect the device to the DAQiFi desktop app over USB.";

    /// <summary>
    /// True when the app lists the card without a user action: on selection, and when the list goes
    /// stale. Only over USB (#815). Each listing sends <c>SD:ENAble</c>, and <c>SD:ENAble</c> while a
    /// WiFi reply is stalled is a known trigger for the board's WiFi going mute (daqifi-core#977,
    /// daqifi-nyquist-firmware#881). Over WiFi the card is listed only when the user asks.
    /// </summary>
    private bool ListsAutomatically => CanAccessSdCard && SelectedDevice is { ConnectionType: ConnectionType.Usb };

    /// <summary>
    /// True when a WiFi device is connected and its card was not listed yet, so the pane asks the
    /// user to refresh (#815). Not while an operation runs: the busy overlay says what is happening.
    /// </summary>
    public bool HasWifiRefreshPrompt =>
        CanAccessSdCard && SelectedDevice is { ConnectionType: ConnectionType.Wifi } &&
        SdCardState == SdCardState.Unknown && !IsBusy;

    /// <summary>True when the device has an OK SD card but no log files on it.</summary>
    public bool HasNoFiles => (DeviceFiles?.Any() != true) && CanAccessSdCard && SdCardState == SdCardState.Ok;

    /// <summary>True when the device has an OK SD card with at least one log file.</summary>
    public bool HasFiles => CanAccessSdCard && (DeviceFiles?.Any() == true) && SdCardState == SdCardState.Ok;

    /// <summary>
    /// True when the rows on screen are not all of the card, because the device had to skip a part of it.
    /// </summary>
    public bool HasPartialListing => IsListingPartial && HasFiles;

    /// <summary>What the pane says above such a list.</summary>
    public string PartialListingNotice => SdCardFailureClassifier.PARTIAL_LIST_NOTICE;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPartialListing))]
    [NotifyPropertyChangedFor(nameof(SdCardStatusLine))]
    [NotifyPropertyChangedFor(nameof(SdCardStatusCaption))]
    private bool _isListingPartial;

    /// <summary>True when the device reports that no SD card is installed.</summary>
    public bool HasSdCardNotPresent => CanAccessSdCard && SdCardState == SdCardState.NotPresent;

    /// <summary>True when the device reports an SD card error.</summary>
    public bool HasSdCardError => CanAccessSdCard && SdCardState == SdCardState.Error;

    /// <summary>
    /// True when the card could not be read because the device is busy streaming or logging.
    /// Drives a neutral "device busy" panel rather than the red error one — the card is healthy and
    /// the user only has to stop what the device is doing (issue #146).
    /// </summary>
    public bool HasSdCardBusy => CanAccessSdCard && SdCardState == SdCardState.Busy;

    /// <summary>
    /// The DEVICE BUSY panel's button: STOP LOGGING when the device refused because it logs to its
    /// card, else STOP STREAMING. It follows the guidance above it, which names the same reason (#1119).
    /// </summary>
    public string BusyStopLabel =>
        SdCardErrorGuidance == SdCardFailureClassifier.STOP_SD_LOGGING_GUIDANCE ? "STOP LOGGING" : "STOP STREAMING";

    // Only the connection. The SD card's state is SdCardStatusLine's, beside it: the
    // " - SD Card Access Available" this carried said "the card is usable" a second time beside
    // "SD card OK" (#1119), and contradicted the line beside an error (#815). A selected but
    // disconnected device reports the drop (Qodo "Report disconnected devices accurately"). The
    // switch reads SelectedDevice exactly once (no double-read race).
    public string ConnectionTypeMessage => SelectedDevice switch
    {
        null => string.Empty,
        { IsConnected: false } => "Device disconnected. Reconnect to access the SD card.",
        DemoDevice => DemoBoard.Signals, // it has no connection of any kind (#1737)
        { ConnectionType: ConnectionType.Usb } => "USB connected",
        _ => "WiFi connected",
    };

    /// <summary>
    /// Short status string appended to the connection status bar. Empty when the SD card state is
    /// unknown, and also when SD is not accessible at all (no device selected, the selected device
    /// has disconnected, or its transport does not carry SD) — otherwise a disconnected device
    /// would keep advertising a stale "SD card OK · N files" beside its disconnect message.
    /// </summary>
    public string SdCardStatusLine => SdCardStatus.Length == 0 ? string.Empty : $" · {SdCardStatus}";

    /// <summary>
    /// The SD card status for a view that puts it on its own line (the phone, #850): no leading
    /// " · ", and empty while a state card shows (error, no card, busy), because that card already
    /// says it (#853). It changes only when <see cref="SdCardStatusLine"/> does, so it is raised
    /// beside it.
    /// </summary>
    public string SdCardStatusCaption =>
        HasSdCardError || HasSdCardNotPresent || HasSdCardBusy ? string.Empty : SdCardStatus;

    private string SdCardStatus => !CanAccessSdCard ? string.Empty : SdCardState switch
    {
        SdCardState.Ok =>
            $"{(IsListingPartial ? "SD card list incomplete" : "SD card OK")} · {DeviceFiles?.Count ?? 0} {(DeviceFiles?.Count == 1 ? "file" : "files")}",
        SdCardState.NotPresent => "No SD card installed",
        // No detail here: the SD CARD ERROR panel below shows it, once (#1119).
        SdCardState.Error => "SD card error",
        // No "error" wording here: the card is fine and the guidance panel carries the detail.
        SdCardState.Busy => "SD card unavailable while the device is busy",
        _ => string.Empty
    };

    /// <summary>Refreshes the SD card file list from the selected device.</summary>
    public IAsyncRelayCommand RefreshFilesCommand { get; }

    /// <summary>
    /// The first visible refresh for the selection. Exposed so a test can await the
    /// initial load; production code fires it and forgets it.
    /// </summary>
    internal Task? InitialRefreshTask { get; private set; }

    /// <summary>How the pane reaches the UI thread, which owns its lists.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    public DeviceLogsViewModel() : this(null, null) { }

    /// <summary>
    /// The app's constructor: the pane's imports claim the app's one <see cref="SessionStoreGate"/>
    /// (#682), the shell's on the desktop and <see cref="SessionStoreGate.Phone"/> on the phone.
    /// </summary>
    public DeviceLogsViewModel(SessionStoreGate sessionStore) : this(null, null, sessionStore: sessionStore) { }

    /// <summary>
    /// Test seam: injects the logger, SD card importer, message box and CSV exporter. Production
    /// uses the parameterless ctor, which passes null so the defaults (<see cref="AppLogger.Instance"/>,
    /// a real <see cref="SdCardSessionImporter"/> and an
    /// <see cref="AvaloniaMessageBoxService"/>) are used. The message box is how a test reads the
    /// Import All summary — the only place the batch's skip/abort accounting becomes observable.
    /// </summary>
    internal DeviceLogsViewModel(
        IAppLogger? logger,
        ISdCardSessionImporter? importer,
        IMessageBoxService? messageBoxService = null,
        SessionStoreGate? sessionStore = null,
        SdCardCsvExporter? csvExporter = null)
    {
        _logger = logger ?? AppLogger.Instance;
        _csvExporter = csvExporter ?? new SdCardCsvExporter();
        PickCsvFile = PickCsvFileAsync;
        // A pane with no gate (a test) gets one of its own.
        _sessionStore = sessionStore ?? new SessionStoreGate();
        _importerOverride = importer;
        _messageBoxService = messageBoxService ?? new AvaloniaMessageBoxService();

        ConnectedDevices = new ObservableCollection<IStreamingDevice>();
        DeviceFiles = new ObservableCollection<SdCardFile>();
        DeviceFiles.CollectionChanged += OnDeviceFilesCollectionChanged;

        RefreshFilesCommand = new AsyncRelayCommand(
            async () =>
            {
                if (!await RefuseWhileBusy()) { await RefreshFilesAsync(); }
            },
            () => CanAccessSdCard && !IsBusy && SelectedDevice is not { IsLoggingToSdCard: true });

        ConnectionManager.Instance.PropertyChanged += OnConnectionManagerPropertyChanged;
        ConnectionManager.Instance.FirmwareUpdateInProgressChanged += OnFirmwareUpdateInProgressChanged;
        try
        {
            UpdateConnectedDevices();
        }
        catch
        {
            // The mobile pane retries a failed build with a new instance; this one must not stay
            // subscribed (#833).
            Dispose();
            throw;
        }
    }

    private bool _disposed;

    private void OnConnectionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_disposed && e.PropertyName == "ConnectedDevices")
        {
            UpdateConnectedDevices();
        }
    }

    /// <summary>
    /// Detaches this pane from <c>ConnectionManager</c> and from the selected device. Both outlive
    /// the pane, so without this a pane that is gone still selects new devices and lists their SD
    /// cards (#833).
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ConnectionManager.Instance.PropertyChanged -= OnConnectionManagerPropertyChanged;
        ConnectionManager.Instance.FirmwareUpdateInProgressChanged -= OnFirmwareUpdateInProgressChanged;
        WatchSelectedDeviceConnectivity(null);
    }

    private void OnDeviceFilesCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasNoFiles));
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(HasPartialListing));
        OnPropertyChanged(nameof(SdCardStatusLine));
        OnPropertyChanged(nameof(SdCardStatusCaption));

        // The question asks about a row. When the row goes (a disconnect, another device),
        // the question goes too, so a late DELETE cannot reach another card (#1286).
        if (_deleteAsked is { } asked && !DeviceFiles.Contains(asked))
        {
            ConfirmOverlay.Cancel();
        }
    }

    private void UpdateConnectedDevices()
    {
        void Update()
        {
            // Queued before Dispose, run after it: the pane is gone (review of #834).
            if (_disposed) return;

            // Reconcile in place rather than Clear() + re-add (issue #410). The DEVICE combo binds
            // SelectedItem two-way, so a Clear() empties its items and it writes null back into
            // SelectedDevice — after which the fallback below replaced the user's choice with the
            // first device and re-listed that device's SD card, on every connect or drop of ANY
            // device. Removing only the devices that left and appending only the ones that arrived
            // keeps a still-connected selection inside the combo's items, so nothing is written.
            var current = ConnectionManager.Instance.ConnectedDevices.ToList();
            for (var i = ConnectedDevices.Count - 1; i >= 0; i--)
            {
                if (!current.Contains(ConnectedDevices[i]))
                {
                    ConnectedDevices.RemoveAt(i);
                }
            }

            foreach (var device in current)
            {
                if (!ConnectedDevices.Contains(device))
                {
                    ConnectedDevices.Add(device);
                }
            }

            // Fall back only when the selection actually left: to the first remaining device, or to
            // none when nothing is connected. Checked against the list rather than for null alone,
            // so a departed device cannot stay selected when no combo is attached to null it.
            if (SelectedDevice == null || !ConnectedDevices.Contains(SelectedDevice))
            {
                SelectedDevice = ConnectedDevices.FirstOrDefault()!;
            }

            // Recompute the SD gate on every connected-set change. CanAccessSdCard now depends on
            // the selected device's IsConnected (issue #1), and an explicit Disconnect() or a USB
            // removal fires ConnectionManager's "ConnectedDevices" even when the SelectedDevice
            // *reference* is unchanged — so the gate must recompute here, not only on selection
            // change (Qodo "SD access state stale").
            RaiseSdGateChanged();
        }

        // Does not wait: a connect or a drop on another thread needs no answer from this pane, and
        // Update reads the devices when it runs.
        UiThread.RunOrPost(Update);
    }

    partial void OnSelectedDeviceChanged(IStreamingDevice value)
    {
        // Follow the selection with the IsConnected subscription so a drop on the *currently
        // selected* device reaches the gate. Unsubscribe the previous device first — selection
        // changes freely, and re-subscribing without this would leak handlers and multiply
        // RaiseSdGateChanged calls per event.
        WatchSelectedDeviceConnectivity(value);

        SdCardState = SdCardState.Unknown;
        SdCardErrorMessage = string.Empty;

        // Both shells can keep this pane alive behind the Live Graph. A USB listing takes
        // Core's reader out of protobuf mode for several text exchanges. Starting a recording
        // during those exchanges loses samples (#1077). Treat the first listing like every
        // later automatic refresh: wait until the user is looking at this card.
        DeviceFiles.Clear();
        InitialRefreshTask = null;
        _filesStale = ListsAutomatically;
        RefreshIfStale();

        RaiseSdGateChanged();
    }

    /// <summary>
    /// Points the <c>IsConnected</c> subscription at <paramref name="device"/>, detaching it from
    /// the previously selected device.
    /// </summary>
    /// <remarks>
    /// Tracks the subscribed instance in its own field rather than re-deriving it from
    /// <c>SelectedDevice</c>: by the time this runs the property has already been updated, so
    /// unsubscribing via <c>SelectedDevice</c> would detach from the *new* device and leak the old
    /// one's handler. Devices outlive this view-model (they live in <c>ConnectionManager</c>), so a
    /// leaked handler would keep the view-model alive and multiply gate updates.
    /// </remarks>
    /// <param name="device">The newly selected device, or null when the selection is cleared.</param>
    private void WatchSelectedDeviceConnectivity(IStreamingDevice? device)
    {
        if (ReferenceEquals(_connectivityWatchedDevice, device))
        {
            return;
        }

        if (_connectivityWatchedDevice is INotifyPropertyChanged previous)
        {
            previous.PropertyChanged -= OnSelectedDeviceConnectivityChanged;
        }

        _connectivityWatchedDevice = device;

        if (device is INotifyPropertyChanged current)
        {
            current.PropertyChanged += OnSelectedDeviceConnectivityChanged;
        }
    }

    /// <summary>
    /// Recomputes the SD gate when the selected device reports a connectivity change.
    /// </summary>
    /// <remarks>
    /// The device raises this from Core's transport thread on a silent drop, so marshal before
    /// touching view-model state. An empty/null property name is the
    /// <see cref="INotifyPropertyChanged"/> "everything changed" convention and must be treated as
    /// a possible <c>IsConnected</c> change.
    /// </remarks>
    private void OnSelectedDeviceConnectivityChanged(object? sender, PropertyChangedEventArgs e)
    {
        var everything = string.IsNullOrEmpty(e.PropertyName);
        // The firmware version moves the gate too: over WiFi Core decides SD access by it (#857).
        var connectivity = everything ||
                           e.PropertyName is nameof(IStreamingDevice.IsConnected) or nameof(IStreamingDevice.DeviceVersion);
        // An SD session starting or stopping, or the mode leaving Log to Device, changes what is on
        // the card, so the list on screen is no longer the card's (#780).
        var sdActivity = everything ||
                         e.PropertyName is nameof(IStreamingDevice.IsLoggingToSdCard) or nameof(IStreamingDevice.Mode);
        // The device raises this one when a live stream starts or stops, which moves the delete
        // button's gate (#1286).
        var streamActivity = e.PropertyName is nameof(IStreamingDevice.RunningStreamingFrequency);
        if (!connectivity && !sdActivity && !streamActivity)
        {
            return;
        }

        // Ignore a late event from a device that is no longer the subscribed one.
        if (!ReferenceEquals(sender, _connectivityWatchedDevice))
        {
            return;
        }

        void Apply()
        {
            // Check again when the queued work runs: the selection can move, or the pane can be
            // disposed (which clears the watched device), between the event and this (review of #834).
            if (!ReferenceEquals(sender, _connectivityWatchedDevice)) return;

            if (connectivity) { RaiseSdGateChanged(); }
            if (sdActivity) { MarkFilesStale(); }
            DeleteFileCommand.NotifyCanExecuteChanged();
        }

        UiThread.RunOrPost(Apply);
    }

    /// <summary>Whether a view showing this list is on screen. Set by <c>ViewVisibility</c>.</summary>
    private bool _isViewVisible;

    /// <summary>
    /// Set when the card may hold files the list does not show: an SD session started or stopped,
    /// or the mode changed. Cleared by the next listing (#780).
    /// </summary>
    private bool _filesStale;

    /// <summary>
    /// The last refresh started because the list was stale. Exposed so a test can await it;
    /// production code fires it and forgets it.
    /// </summary>
    internal Task? StaleRefreshTask { get; private set; }

    /// <summary>
    /// Tells this view model whether a view showing the list is on screen. A stale list is
    /// refreshed when it becomes visible, so the user never opens DEVICE LOGS to a list that is
    /// missing the file the last session wrote (#780).
    /// </summary>
    /// <param name="visible">True when the list is on screen.</param>
    internal void SetViewVisible(bool visible)
    {
        if (_isViewVisible == visible) { return; }

        _isViewVisible = visible;
        // A question that the user cannot see must not stay open (#1286).
        if (!visible) { EndDeleteQuestion(); }
        RefreshIfStale();
        // The user can have deleted a session since the last visit. An operation reads the marks at its end.
        if (visible && HasFiles && !IsBusy) { MarkImportedTask = MarkImportedAsync(SelectedDevice); }
    }

    /// <summary>
    /// Tells this view model that the app stopped streaming. A list the device refused while it
    /// streamed (the "device busy" panel) is marked stale, and a stale list that waited for the
    /// stream to end is listed now, so neither needs a REFRESH click.
    /// </summary>
    /// <remarks>
    /// Called by the head that owns the stream: <c>DaqifiViewModel</c> on desktop and
    /// <c>StorageMobileView</c> on mobile. The device announces no change when stream-to-app starts
    /// or stops, so this cannot come from <see cref="OnSelectedDeviceConnectivityChanged"/>, and
    /// without it a list that went stale before the stream started would wait for the next visit.
    /// </remarks>
    internal void NotifyStreamingStopped()
    {
        if (SdCardState == SdCardState.Busy)
        {
            _filesStale = true;
        }

        RefreshIfStale();
    }

    /// <summary>Lists the card again: now when the list is on screen and the device is idle, else at the next visit.</summary>
    internal void MarkFilesStale()
    {
        _filesStale = true;
        RefreshFilesCommand.NotifyCanExecuteChanged();
        RefreshIfStale();
    }

    /// <summary>
    /// Refreshes the list if it is stale, on screen, and the device can list its card now. Over
    /// WiFi it drops the stale list and shows the refresh prompt instead (#815).
    /// </summary>
    /// <remarks>
    /// Never while the device logs or streams: the SD card and the stream share the device's SPI
    /// bus, and the device refuses a listing then anyway (<c>EnsureSdOperationsQuiesced</c>). The
    /// stop that ends the session marks the list stale again, so the refresh comes then. Not while
    /// another operation runs either — an import is a transfer on the same card; <see cref="EndBusy"/>
    /// tries again when it ends. The end of a firmware update does the same.
    /// </remarks>
    private void RefreshIfStale()
    {
        if (_disposed || !_filesStale || !_isViewVisible || IsBusy || IsFirmwareUpdateRunning || _isSaveDialogOpen || !CanAccessSdCard)
        {
            return;
        }

        if (IsSelectedDeviceRunning)
        {
            // A first visit mid-stream still needs the same guidance as a refused refresh.
            // Keep the pending listing for the stop notification, without touching the device.
            // A recording to the card replaces a list too: no row can be imported until the stop,
            // which lists the card again (#1307).
            if (SelectedDevice.IsLoggingToSdCard || (ListsAutomatically && SdCardState == SdCardState.Unknown))
            {
                var reason = SelectedDevice.IsLoggingToSdCard
                    ? SdOperationBlockedReason.SdCardLogging
                    : SdOperationBlockedReason.Streaming;
                ApplyFailureState(SdCardFailureClassifier.Classify(new SdOperationBlockedException(reason), CanUseUsb, IsOnPhone));
            }

            return;
        }

        if (!ListsAutomatically)
        {
            // Over WiFi the card is not listed on its own (#815). A list that is out of date is
            // dropped instead, so the pane asks for a refresh rather than show the old files.
            _filesStale = false;
            SdCardState = SdCardState.Unknown;
            SdCardErrorMessage = string.Empty;
            DeviceFiles.Clear();
            return;
        }

        if (SdCardState == SdCardState.Unknown)
        {
            InitialRefreshTask = RefreshFilesAsync();
        }
        else
        {
            StaleRefreshTask = RefreshFilesAsync();
        }
    }

    /// <summary>True while the selected device streams or logs to its card.</summary>
    // IsStreaming is not on IStreamingDevice; an SD session sets it as well as IsLoggingToSdCard.
    private bool IsSelectedDeviceRunning =>
        SelectedDevice is { IsLoggingToSdCard: true } or AbstractStreamingDevice { IsStreaming: true };

    /// <summary>
    /// Re-raises the SD-access gate (<see cref="CanAccessSdCard"/>) and all that depends on it.
    /// Called when the selection, its connection or the set of connected devices changes.
    /// </summary>
    /// <remarks>
    /// A WiFi link that dies in silence reaches the gate late. Core finds it: TCP keep-alive fails
    /// the read after about 20 s, or the board does not answer two console keep-alives
    /// (daqifi-core#1105). Until then <c>IsConnected</c> stays true. That is only a stale display:
    /// each SD operation checks the connection again.
    /// </remarks>
    private void RaiseSdGateChanged()
    {
        OnPropertyChanged(nameof(CanAccessSdCard));
        OnPropertyChanged(nameof(HasNoFiles));
        OnPropertyChanged(nameof(HasSdCardNotPresent));
        OnPropertyChanged(nameof(HasSdCardError));
        OnPropertyChanged(nameof(HasSdCardBusy));
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(HasPartialListing));
        OnPropertyChanged(nameof(HasWifiRefreshPrompt));
        OnPropertyChanged(nameof(NeedsUsbForSdCard));
        OnPropertyChanged(nameof(NeedsUsbForSdCardHint));
        OnPropertyChanged(nameof(NeedsUsbForSdCardTitle));
        OnPropertyChanged(nameof(ConnectionTypeMessage));
        // SdCardStatusLine is now gated on CanAccessSdCard too, so re-raise it when the gate
        // flips (on close via the state reset below it also re-raises through SdCardState;
        // this covers the gate OPENING on reconnect, where no state change occurs).
        OnPropertyChanged(nameof(SdCardStatusLine));
        OnPropertyChanged(nameof(SdCardStatusCaption));
        RefreshFilesCommand.NotifyCanExecuteChanged();
        DeleteFileCommand.NotifyCanExecuteChanged();

        // When SD is no longer accessible (e.g. the selected device disconnected), drop the now-stale
        // SD state + file list so SdCardStatusLine doesn't keep showing a phantom "SD card OK · N
        // files" next to a "Device disconnected" message (Qodo "Stale SD status line"). Setting
        // SdCardState and clearing DeviceFiles each re-raise SdCardStatusLine / Has* on their own.
        if (!CanAccessSdCard)
        {
            SdCardState = SdCardState.Unknown;
            SdCardErrorMessage = string.Empty;
            DeviceFiles.Clear();
        }
    }

    internal async Task RefreshFilesAsync()
    {
        // An automatic listing runs outside the button command. Also guard direct
        // ExecuteAsync calls: two lists clearing first and then both appending duplicate rows.
        var device = SelectedDevice;
        if (_disposed || IsBusy || !CanAccessSdCardOf(device))
        {
            return;
        }

        BeginBusy();
        try
        {
            await ListFilesAsync(device);
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>
    /// Lists the card of <paramref name="device"/> again, inside a busy operation that the caller
    /// started. A failure is shown in the pane, not thrown.
    /// </summary>
    /// <returns>True when the new listing is on screen.</returns>
    private async Task<bool> ListFilesAsync(IStreamingDevice device)
    {
        // This listing is the card as it is now, whatever made the list stale (#780).
        _filesStale = false;

        try
        {
            BusyMessage = "Refreshing files...";
            // Rows on the screen stay until the new listing is here, so that the user keeps the place
            // in a long list (#1347).
            if (!HasFiles)
            {
                SdCardState = SdCardState.Unknown;
                SdCardErrorMessage = string.Empty;
                DeviceFiles.Clear();
            }

            await Task.Run(() => device.RefreshSdCardFiles());

            // Re-validate after the await: the selection can change AND the device can disconnect
            // while RefreshSdCardFiles ran. Bail without repopulating in either case so a completing
            // refresh can't overwrite a disconnect reset (RaiseSdGateChanged) with a stale
            // "SD card OK · N files" that contradicts the disconnect UX (Qodo "Refresh overwrites
            // disconnect reset"). Both this continuation and the reset run on the UI thread, so the
            // check-then-set below is atomic w.r.t. the reset — no lock needed.
            if (SelectedDevice != device || !device.IsConnected)
            {
                return false;
            }

            ShowListing(device);
            await MarkImportedAsync(device);
            return true;
        }
        catch (Exception ex)
        {
            // Route every failure through the classifier: typed Core SD conditions (no card, wedged
            // subsystem, filesystem error) become expected device conditions (Warning, no Sentry) with
            // actionable guidance; anything else keeps the Error path.
            var failure = Classify(ex, device);
            // Only paint the SD surface if this refresh's device is still the selected one AND is
            // still connected. The selection half mirrors the success path's post-await check and
            // HandleImportFailure, so a stale failure can't overwrite the current device's panel.
            // The IsConnected half matters now that SD runs over WiFi (issue #1): a silent drop
            // closes the gate via RaiseSdGateChanged, which resets the SD state — and the failing
            // refresh's own exception would otherwise land right after and repaint an error over
            // that reset, contradicting the "Device disconnected" UX.
            if (ReferenceEquals(SelectedDevice, device) && device.IsConnected)
            {
                DeviceFiles.Clear();
                ApplyFailureState(failure);
            }

            // Log unconditionally and let the classifier set the severity. A disconnect that kills an
            // in-flight refresh throws a typed transport error, which the classifier already treats
            // as an expected device condition (Warning, no Sentry) — so the false-positive case is
            // handled by TYPE. Downgrading here based on "is the device still current" instead would
            // also silence a genuine defect that merely coincided with a device switch.
            LogFailure(ex, failure, $"Failed to refresh SD card files on device {device.DeviceSerialNo}");
            return false;
        }
    }

    /// <summary>
    /// Shows the files that the last listing of <paramref name="device"/> gave. When the listing only
    /// lacks some of the rows, as after a delete, just those rows go: a list that is cleared scrolls to
    /// its start, and the user loses the place (#1286).
    /// </summary>
    private void ShowListing(IStreamingDevice device)
    {
        // The question asks about the listing before this one, also when its row stays (#1286).
        EndDeleteQuestion();

        var listed = SortNewestFirst(device.SdCardFiles).ToList();
        var gone = new List<SdCardFile>();
        var kept = 0;
        foreach (var row in DeviceFiles)
        {
            if (kept < listed.Count && IsSameLog(row, listed[kept]))
            {
                kept++;
            }
            else
            {
                gone.Add(row);
            }
        }

        if (kept == listed.Count)
        {
            gone.ForEach(row => DeviceFiles.Remove(row));
        }
        else
        {
            DeviceFiles.Clear();
            listed.ForEach(DeviceFiles.Add);
        }

        IsListingPartial = device.IsSdCardListPartial;
        SdCardState = SdCardState.Ok;
    }

    /// <summary>The database that has the imported sessions; a test replaces it. Null outside the app.</summary>
    internal IDbContextFactory<LoggingContext>? Database { get; init; } =
        App.ServiceProvider?.GetService<IDbContextFactory<LoggingContext>>();

    /// <summary>The last read of the marks that a visit started. Exposed so a test can await it.</summary>
    internal Task? MarkImportedTask { get; private set; }

    /// <summary>
    /// Marks the rows that the app has a complete imported session of (#1286). The database decides, so
    /// the mark goes away with the session. When it cannot be read, no row has a mark: a user deletes a log with
    /// a mark from the card, and IMPORT ALL leaves it out, so it must not be an old one.
    /// </summary>
    private async Task MarkImportedAsync(IStreamingDevice device)
    {
        if (Database is not { } database) return;

        // The rows of this device. After the read, the list can hold the rows of another one.
        var rows = DeviceFiles.ToList();
        try
        {
            var (imported, partly) = await Task.Run(() =>
            {
                var store = new ImportedSessionStore(database, _logger);
                return (store.CompleteImportsFrom(device.DeviceSerialNo), store.PartialImportsFrom(device.DeviceSerialNo));
            });
            // Not without a size: the log can have changed since the import.
            rows.ForEach(row => row.IsImported =
                row.SizeInBytes is { } bytes && imported.Contains((row.RelativePath, row.CreatedDate, bytes)));
            rows.ForEach(row => row.IsImportedWithDataLeftOut =
                row.SizeInBytes is { } bytes && partly.Contains((row.RelativePath, row.CreatedDate, bytes)));
        }
        catch (Exception ex)
        {
            rows.ForEach(row => row.IsImported = row.IsImportedWithDataLeftOut = false);
            _logger.Warning(ex, "Could not read which SD card logs are already imported");
        }
    }

    private static bool IsSameLog(SdCardFile a, SdCardFile b) =>
        a.RelativePath == b.RelativePath && a.CreatedDate == b.CreatedDate && a.SizeInBytes == b.SizeInBytes;

    /// <summary>
    /// Orders a listing newest first, so the file the last session wrote is the first row rather
    /// than the last of however many the card holds (#780). The device lists in its own order.
    /// </summary>
    /// <remarks>
    /// A file with no date reads <see cref="DateTime.MinValue"/> (<c>MapSdCardFiles</c>), so it
    /// sorts last. The sort is stable: files with the same date keep the device's order.
    /// </remarks>
    internal static IEnumerable<SdCardFile> SortNewestFirst(IEnumerable<SdCardFile> files) =>
        files.OrderByDescending(file => file.CreatedDate);

    [RelayCommand]
    private async Task CopyDiagnosticInfoAsync()
    {
        var copied = false;
        try
        {
            copied = await CopyText(DiagnosticInfo());
            if (!copied)
            {
                _logger.Warning("Failed to copy diagnostic info: the app has no clipboard to copy to");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning($"Failed to copy diagnostic info to clipboard: {ex.Message}");
        }

        if (copied) { _ = ShowDiagnosticsCopiedAsync(); }

        // The phone's notice says both. The desktop says "Copied" on the button, and a dialog is only
        // for the failure.
        await ReportImportOutcome(
            copied
                ? new SdCardOutcome("Copied", "Paste the diagnostics into your message to support.", IsFailure: false)
                : new SdCardOutcome("Copy Failed", "The diagnostics were not copied. Try again, or send a screenshot of this page to support.", IsFailure: true),
            showDialog: !copied);
    }

    /// <summary>True for three seconds after a copy: the desktop button then says "Copied", as Copy
    /// device info does.</summary>
    [ObservableProperty]
    private bool _diagnosticsCopied;

    // The timer of an earlier copy must not hide the "Copied" of a later one.
    private int _diagnosticsCopiedCount;

    private async Task ShowDiagnosticsCopiedAsync()
    {
        var count = ++_diagnosticsCopiedCount;
        DiagnosticsCopied = true;
        await Task.Delay(TimeSpan.FromSeconds(3), BusyClock);
        if (count == _diagnosticsCopiedCount) { DiagnosticsCopied = false; }
    }

    /// <summary>
    /// Puts a text on the clipboard; a test replaces it. False when the app has no clipboard.
    /// </summary>
    internal Func<string, Task<bool>> CopyText { get; set; } = static async text =>
    {
        // WPF Clipboard.SetText → async clipboard of the TopLevel that shows the app.
        if (TopLevel.GetTopLevel(WebLink.MainControl(Application.Current?.ApplicationLifetime))?.Clipboard is not { } clipboard)
        {
            return false;
        }

        await clipboard.SetTextAsync(text);
        return true;
    };

    /// <summary>
    /// The text Copy diagnostics puts on the clipboard. The connection type is written as the UI
    /// writes it ("WiFi", "USB"), from the enum's description (#853): this text goes into support
    /// emails beside screenshots of the app.
    /// </summary>
    internal string DiagnosticInfo()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Device Serial: {(SelectedDevice is null ? "N/A" : DeviceSerials.ToDisplay(SelectedDevice.DeviceSerialNo))}");
        sb.AppendLine($"Firmware Version: {SelectedDevice?.DeviceVersion ?? "N/A"}");
        sb.AppendLine($"Connection Type: {(SelectedDevice is null ? string.Empty : EnumDescriptionConverter.GetEnumDescription(SelectedDevice.ConnectionType))}");
        sb.AppendLine($"SD Card State: {SdCardState}");
        if (!string.IsNullOrEmpty(SdCardErrorMessage))
        {
            sb.AppendLine($"Error: {SdCardErrorMessage}");
        }
        return sb.ToString();
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ImportFile(SdCardFile? file)
    {
        // Snapshot the device up front so a selection change during the async import can't retarget
        // it or misattribute a failure to a different device's drawer.
        var device = SelectedDevice;
        if (file == null || device == null || !CanAccessSdCard) return;
        if (await RefuseWhileBusy()) return;

        // A notice from the previous import is cleared before this one starts: the mobile head shows
        // it inline rather than in a modal the user has to dismiss, so leaving it up would have the
        // last file's outcome sitting beside a running import of a different one.
        ClearImportOutcome();

        // Claimed for the whole import, so it never overlaps DELETE ALL's purge (#682).
        using var claim = _sessionStore.TryBeginImport();
        if (claim is null)
        {
            await ReportImportOutcome(new SdCardOutcome("Cannot Import", SessionStoreGate.WaitForDeleteAll, IsFailure: false));
            return;
        }

        // Reported after EndBusy, so that "Downloading ..." does not stay behind the dialog (#1307).
        SdCardOutcome? outcome = null;
        LoggingSession? importedSession = null;
        var showDialog = true;
        var otherParts = SdCardLogPart.OthersOf(file, DeviceFiles);
        var laterParts = SdCardLogPart.FollowingPartsOf(file, DeviceFiles);

        try
        {
            var ct = BeginCancellableBusy();
            using var progress = ShowProgress(file, "Importing", laterParts: laterParts);

            var importer = ResolveImporter();

            var result = await Task.Run(() =>
                importer.ImportFromDeviceAsync(device, file.RelativePath, progress, ct, PathsOf(laterParts)));

            if (result.SessionPersisted)
            {
                AddImportedSession(result);
                importedSession = result.Session;
                await MarkImportedAsync(device);
            }

            var failure = result.LaterPartFailure is { } ex ? HandleImportFailure(ex, NextOf(laterParts, result).RelativePath, device) : null;
            outcome = SdCardImportReport.WithPartsToImport(
                SdCardImportReport.DescribeImport(file.DisplayName, result), SdCardLogPart.FirstOf(file, DeviceFiles), NotIn(result, otherParts), failure);
        }
        catch (OperationCanceledException ex)
        {
            // The user cancelled (#1252): the importer kept no session and no file, Core puts the
            // board back, and the user needs no message about what they did. Unless the database did not remove the session.
            outcome = SdCardImportReport.DescribeCancelledImport(file.DisplayName, ex, UiThread, _logger);
            importedSession = outcome?.ImportedSession;
        }
        catch (Exception ex)
        {
            var failure = HandleImportFailure(ex, file.RelativePath, device);

            // An import that failed because its device went away was announced already (#890): a
            // drop by the connection-lost notice, a DISCONNECT by the user's own action. A second
            // modal for the same event looks broken, so only the inline notice gets the import's
            // sentence. Any other failure (a full disk, a bad file) keeps its dialog: the device
            // going away does not explain it.
            showDialog = device.IsConnected || !IsConnectionLoss(ex);
            var kept = KeptImport.AddToList(ex, UiThread, _logger);
            importedSession = kept?.Session;
            outcome = SdCardImportReport.DescribeImportFailure(file.DisplayName, failure, kept);
        }
        finally
        {
            EndBusy();
        }

        if (outcome != null)
        {
            await ReportImportOutcome(outcome, showDialog, importedSession);
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ImportAllFiles()
    {
        // Snapshot the device up front (see ImportFile).
        var device = SelectedDevice;
        // HasFiles, not only CanAccessSdCard: after a card-wide failure the old rows can still be in
        // DeviceFiles under the error panel, and a second batch would only fail the same way (#815).
        if (device == null || !HasFiles) return;
        if (await RefuseWhileBusy()) return;

        var listed = DeviceFiles.ToList();
        SdCardOutcome report;

        ClearImportOutcome();

        // Claimed for the whole import, so it never overlaps DELETE ALL's purge (#682).
        using var claim = _sessionStore.TryBeginImport();
        if (claim is null)
        {
            await ReportImportOutcome(new SdCardOutcome("Cannot Import", SessionStoreGate.WaitForDeleteAll, IsFailure: false));
            return;
        }

        try
        {
            var ct = BeginCancellableBusy();

            // Read again, so that a log whose session the user deleted is not left out (#1286).
            await MarkImportedAsync(device);
            var filesToImport = listed.Where(file => !file.IsImported && !file.IsImportedWithDataLeftOut).ToList();
            // Only parts of a recording whose first log is new: the app would have the first one two times.
            var laterPartsOf = filesToImport.ToDictionary(file => file, file => (IReadOnlyList<SdCardFile>)
                [.. SdCardLogPart.FollowingPartsOf(file, listed).TakeWhile(filesToImport.Contains)]);
            var done = new HashSet<SdCardFile>();
            var outcome = new ImportAllOutcome
            {
                TotalCount = filesToImport.Count, AlreadyImportedCount = listed.Count(file => file.IsImported),
                AlreadyPartlyImported = [.. listed.Where(file => file is { IsImported: false, IsImportedWithDataLeftOut: true }).Select(file => file.DisplayName)],
            };

            var importer = ResolveImporter();

            for (var i = 0; i < filesToImport.Count; i++)
            {
                var file = filesToImport[i];
                if (done.Contains(file) || IsLaterPartOfAnother(file)) { continue; }
                if (!await ImportWithLaterParts(file)) { break; }
            }

            await MarkImportedAsync(device);
            report = SdCardImportReport.DescribeImportAll(outcome);

            // The list is newest first, and the parts of a recording have one time, so a part can come before the first log.
            bool IsLaterPartOfAnother(SdCardFile file) =>
                laterPartsOf.Any(recording => !done.Contains(recording.Key) && recording.Value.Contains(file));

            async Task<bool> ImportWithLaterParts(SdCardFile file)
            {
                var laterParts = laterPartsOf[file];
                done.Add(file);
                var (goesOn, inApp) = await ImportFileOfBatch(
                    importer, device, file, laterParts, $"file {done.Count} of {filesToImport.Count}", outcome, ct);
                done.UnionWith(laterParts.Take(inApp));
                if (!goesOn) { return false; }

                // A log that could not be downloaded, and the ones after it, are imported on their own.
                foreach (var part in laterParts.Skip(inApp))
                {
                    done.Add(part);
                    if (!(await ImportFileOfBatch(importer, device, part, [], $"file {done.Count} of {filesToImport.Count}", outcome, ct)).GoesOn)
                    {
                        return false;
                    }
                }

                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Error importing all files");
            report = new SdCardOutcome(
                "Import Failed",
                "Import failed. Please check the device connection and try again.",
                IsFailure: true);
        }
        finally
        {
            EndBusy();
        }

        // After EndBusy, as in ImportFile.
        await ReportImportOutcome(report);
    }

    /// <summary>
    /// Imports one file of <see cref="ImportAllFiles"/> and records in <paramref name="outcome"/> how it ended.
    /// </summary>
    /// <returns>False when the batch must stop at this file, and how many of <paramref name="laterParts"/> are in its session.</returns>
    private async Task<(bool GoesOn, int LaterParts)> ImportFileOfBatch(
        ISdCardSessionImporter importer, IStreamingDevice device, SdCardFile file, IReadOnlyList<SdCardFile> laterParts,
        string place, ImportAllOutcome outcome, CancellationToken ct)
    {
        // The user cancelled (#1252). The files imported before this one stay imported.
        if (ct.IsCancellationRequested)
        {
            outcome.Cancelled = true;
            return (false, 0);
        }

        // Re-check connectivity for every file, not just once before the loop: the device
        // can go away mid-batch, and CoreDevice stays non-null, so the downstream null-guard
        // still passes and each remaining file would be issued against a dead transport.
        //
        // This sees each loss that Core has reported. A WiFi link that dies in silence is
        // reported late (see RaiseSdGateChanged). If the next download starts before that,
        // it ends with the loss or at the stall limit, and the batch stops below: one wait
        // for the batch, not one for each file.
        if (!device.IsConnected)
        {
            outcome.DisconnectedMidBatch = true;
            return (false, 0);
        }

        try
        {
            using var progress = ShowProgress(file, "Importing", place, laterParts);

            var result = await Task.Run(() =>
                importer.ImportFromDeviceAsync(device, file.RelativePath, progress, ct, PathsOf(laterParts)));

            outcome.RecordIncompleteData(file.DisplayName, result);
            if (result.SessionPersisted)
            {
                AddImportedSession(result);
            }

            outcome.RecordImport(file.DisplayName, result);

            // A card or a computer that fails would fail for each log after it too. Any other log is tried on its own.
            if (result.LaterPartFailure is { } laterPartFailure
                && Classify(laterPartFailure, device) is { IsCardUnavailable: true } or { IsStorageUnavailable: true })
            {
                var part = NextOf(laterParts, result);
                outcome.AbortingFailure = HandleImportFailure(laterPartFailure, part.RelativePath, device);
                outcome.AbortedOnFile = part.DisplayName;
                return (false, result.LaterParts.Count);
            }

            return (true, result.LaterParts.Count);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // Not a skip: the file was not tried to the end. The importer kept nothing of it, if the database removed it.
            outcome.Cancelled = true;
            if (KeptImport.AddToList(ex, UiThread, _logger) is { } kept)
            {
                outcome.KeptParts.Add((file.DisplayName, kept.Amount));
            }

            return (false, 0);
        }
        catch (Exception ex)
        {
            var failure = HandleImportFailure(ex, file.RelativePath, device);
            if (KeptImport.AddToList(ex, UiThread, _logger) is { } kept)
            {
                outcome.KeptParts.Add((file.DisplayName, kept.Amount));
            }

            // The SD subsystem is unusable, not just this one file — every remaining file
            // would fail the same multi-second way, so stop rather than grinding through them.
            // The same when this computer cannot store a file.
            if (failure.IsCardUnavailable || failure.IsStorageUnavailable)
            {
                outcome.AbortingFailure = failure;
                outcome.AbortedOnFile = file.DisplayName;
                return (false, 0);
            }

            // Anything else may be specific to this file — an empty log, one corrupt
            // directory entry, a rejected command. Skip it and keep going, and name it in
            // the summary so the user can retry it on its own.
            outcome.RecordSkip(file.DisplayName, failure.Guidance);
            return (true, 0);
        }
    }

    /// <summary>The names of the later logs for the importer, or null for a log of its own.</summary>
    private static IReadOnlyList<string>? PathsOf(IReadOnlyList<SdCardFile> laterParts) =>
        laterParts.Count == 0 ? null : [.. laterParts.Select(part => part.RelativePath)];

    /// <summary>The later log that the import could not download.</summary>
    private static SdCardFile NextOf(IReadOnlyList<SdCardFile> laterParts, SdCardImportResult result) =>
        laterParts[result.LaterParts.Count];

    /// <summary>The logs of <paramref name="parts"/> that are not in the session of <paramref name="result"/>.</summary>
    private static List<SdCardFile> NotIn(SdCardImportResult? result, IEnumerable<SdCardFile> parts) =>
        [.. parts.Where(part => result?.LaterParts.Contains(part.RelativePath) != true)];

    /// <summary>
    /// The save dialog of a CSV export is open. An automatic listing waits for its end, or the export
    /// that the user just gave a file would be refused (review of PR #1416).
    /// </summary>
    private bool _isSaveDialogOpen;

    /// <summary>
    /// Writes one SD card log straight to a CSV file the user picks, with no session in the app
    /// (#334). The columns are named, scaled and labelled as an import and an export of the log
    /// would name them (see <see cref="SdCardCsvExporter"/>).
    /// </summary>
    /// <remarks>
    /// The same gate as an import: a connected device, and over WiFi only on a firmware without the
    /// WiFi SD defect (<see cref="CanAccessSdCard"/>). No <see cref="SessionStoreGate"/> claim: the
    /// app's session store is not touched. A failure is classified and reported as an import's is.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ExportFileToCsv(SdCardFile? file)
    {
        // Snapshot the device up front (see ImportFile).
        var device = SelectedDevice;
        if (file == null || device == null || !CanAccessSdCard) return;
        if (await RefuseWhileBusy()) return;

        ClearImportOutcome();

        IStorageFile? destination;
        _isSaveDialogOpen = true;
        try
        {
            destination = await PickCsvFile(SuggestedCsvName(file));
            _isSaveDialogOpen = false;
        }
        catch (Exception ex)
        {
            _isSaveDialogOpen = false;
            RefreshIfStale();
            _logger.Error(ex, "Problem showing the SD card CSV export file picker.");
            await ReportImportOutcome(new SdCardOutcome(
                "Export Failed", "Could not open the save dialog. Please try again.", IsFailure: true));
            return;
        }

        if (destination == null) // the user backed out of the picker
        {
            RefreshIfStale();
            return;
        }

        // Reported after EndBusy, as in ImportFile.
        SdCardOutcome? report = null;
        string? savedPath = null;
        var showDialog = true;
        using (destination)
        {
            // The user can start something behind a save dialog that does not hold the app's window.
            if (await RefuseWhileBusy()) return;

            try
            {
                var ct = BeginCancellableBusy();
                var otherParts = SdCardLogPart.OthersOf(file, DeviceFiles);
                var laterParts = SdCardLogPart.FollowingPartsOf(file, DeviceFiles);
                using var progress = ShowProgress(file, "Exporting", laterParts: laterParts);

                var (result, written, earlierContentLost) = await WriteCsv(device, file, laterParts, destination, progress, ct);

                // The full path where there is one (the desktop), so the user can find the file (#1318).
                savedPath = written ? LocalPathOf(destination) : null;
                report = result?.LaterPartFailure is { } ex
                    ? SdCardImportReport.DescribeCsvExportWithoutALaterPart(
                        file.DisplayName, NextOf(laterParts, result).DisplayName, HandleImportFailure(ex, NextOf(laterParts, result).RelativePath, device))
                    : SdCardImportReport.WithPartsToExport(
                        SdCardImportReport.DescribeCsvExport(file.DisplayName, savedPath ?? destination.Name, written, result, earlierContentLost, IsOnPhone),
                        NotIn(result, otherParts));
            }
            catch (OperationCanceledException)
            {
                // The user cancelled (#1252), which needs no message. No CSV was written: the exporter
                // puts it in the picked file only when it is complete, and a file that the picker made
                // is removed.
            }
            catch (Exception ex)
            {
                var classified = HandleImportFailure(ex, file.RelativePath, device);
                // As ImportFile: a device that went away was announced already (#890).
                showDialog = device.IsConnected || !IsConnectionLoss(ex);
                // The guidance of a storage fault speaks of an import and of the session it leaves.
                var reason = SdCardFailureClassifier.ClassifyLocalStorageFault(ex, IsOnPhone) is { } storageFault
                    ? $"{storageFault.StatusMessage} Make sure that the {(IsOnPhone ? "phone" : "disk")} has free space, and export the file again."
                    : classified.Guidance;
                report = new SdCardOutcome(
                    "Export Failed", $"Could not export {file.DisplayName}.\n\n{reason}", IsFailure: true);
            }
            finally
            {
                EndBusy();
            }
        }

        if (report != null)
        {
            await ReportImportOutcome(report, showDialog, savedPath: savedPath);
        }
    }

    /// <summary>Writes the CSV of <paramref name="file"/> into the file that the user picked.</summary>
    /// <returns>
    /// What the export found in the log, whether the picked file holds the CSV now, and whether a failed
    /// write took the earlier content of the picked file.
    /// </returns>
    private async Task<(SdCardImportResult? Result, bool Written, bool EarlierContentLost)> WriteCsv(
        IStreamingDevice device, SdCardFile file, IReadOnlyList<SdCardFile> laterParts, IStorageFile destination,
        SdCardLogProgress progress, CancellationToken ct)
    {
        if (LocalPathOf(destination) is { } localPath)
        {
            // A local file (the desktop): the exporter writes the CSV beside it and renames
            // it over the file only when it is complete (#236), so a failure keeps a file
            // the user picked to replace (review of PR #939). The picked file's stream
            // would truncate it before the first byte.
            var exported = await Task.Run(() => _csvExporter.ExportAsync(
                device, file.RelativePath, localPath, progress, ct, PathsOf(laterParts)));
            return (exported, IsWhole(exported), EarlierContentLost: false);
        }

        // A file with no usable path (Android, iOS). The writer stages the CSV and copies
        // it into the picked file only when it is complete, and removes a file the
        // picker created if nothing was written. It logs and swallows a failure of the
        // callback, so the callback keeps the exception for the classifier below.
        SdCardImportResult? result = null;
        Exception? failure = null;
        var outcome = await new StorageExportWriter(_logger).WriteAsync(destination, staging =>
        {
            try
            {
                result = _csvExporter.ExportAsync(device, file.RelativePath, staging, progress, ct, PathsOf(laterParts))
                    .GetAwaiter().GetResult();

                // The copy into the picked file does not stop on a cancel, so Cancel goes
                // away before it (review of PR #1259). A cancel that came first still wins.
                if (!CloseCancelBefore($"Saving {destination.Name}...", ct))
                {
                    throw new OperationCanceledException(ct);
                }

                return IsWhole(result);
            }
            catch (Exception ex)
            {
                failure = ex;
                return false;
            }
        });

        if (failure != null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        return (result, outcome == StorageExportWriter.ReplaceOutcome.Written,
            outcome == StorageExportWriter.ReplaceOutcome.EarlierContentLost);

        // Otherwise the exporter wrote no file.
        static bool IsWhole(SdCardImportResult result) => result is { SessionPersisted: true, LaterPartFailure: null };
    }

    /// <summary>
    /// The question that <see cref="DeleteFile"/> asks. The desktop shell gives its own, which the
    /// Logged Data pane draws over both of its halves. The phone view draws this one.
    /// </summary>
    public ConfirmOverlayViewModel ConfirmOverlay { get; init; } = new();

    /// <summary>The log that the open question asks about, or null.</summary>
    private SdCardFile? _deleteAsked;

    /// <summary>The log that the next question asks about, while its mark is read again, or null.</summary>
    private SdCardFile? _deletePending;

    /// <summary>Takes the question back, also one that is not on the screen yet.</summary>
    private void EndDeleteQuestion()
    {
        _deletePending = null;
        if (_deleteAsked is not null) { ConfirmOverlay.Cancel(); }
    }

    /// <summary>
    /// The SD card can be used and nothing else uses the device: no stream, no recording and no
    /// other operation of this pane.
    /// </summary>
    private bool CanDeleteFile => CanAccessSdCard && !IsBusy && !IsSelectedDeviceRunning;

    /// <summary>
    /// Deletes one log from the SD card, after a question (#1286). The row stays until the device
    /// confirms the delete, and then the card is listed again.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDeleteFile))]
    private async Task DeleteFile(SdCardFile? file)
    {
        // Snapshot the device up front (see ImportFile).
        var device = SelectedDevice;
        if (file == null || device == null || !CanDeleteFile || ConfirmOverlay.IsOpen) return;
        if (await RefuseWhileBusy()) return;

        ClearImportOutcome();

        // The question says that the app has the log, so a mark of a session that the user deleted must not count (INV-IMP-9).
        if (file.IsImported || file.IsImportedWithDataLeftOut)
        {
            _deletePending = file;
            await MarkImportedAsync(device);
            var isPending = ReferenceEquals(_deletePending, file);
            _deletePending = null;
            if (!isPending || !ReferenceEquals(SelectedDevice, device) || !DeviceFiles.Contains(file) || !CanDeleteFile || ConfirmOverlay.IsOpen) return;
        }

        bool confirmed;
        _deleteAsked = file;
        try
        {
            confirmed = await ConfirmOverlay.ShowAsync(
                "Delete log from the SD card?", DeleteQuestion(file), affirmativeLabel: "DELETE", isDestructive: true);
        }
        finally
        {
            _deleteAsked = null;
        }

        // The answer arrives one turn of the UI thread after the click, so check the row once more.
        // Another device means other rows, so this covers a device change too.
        if (!confirmed || !DeviceFiles.Contains(file) || await RefuseWhileBusy()) return;

        SdCardOutcome? outcome;

        // No Cancel on the overlay (#1252): after a cancel the user could not know if the log is
        // gone. Core limits the wait for each reply, so a device that does not answer ends this.
        BeginBusy();
        try
        {
            BusyMessage = $"Deleting {file.DisplayName}...";
            outcome = await DeleteAndListAsync(device, file);
        }
        finally
        {
            EndBusy();
        }

        if (outcome != null)
        {
            // On the desktop, the row that goes away is enough for a good delete: no dialog.
            await ReportImportOutcome(outcome, showDialog: outcome.IsFailure);
        }
    }

    /// <summary>What the user must know before a delete: which log, its size, and that it is final.</summary>
    internal static string DeleteQuestion(SdCardFile file) =>
        $"{file.DisplayName}\nSize: {(file.SizeInBytes is null ? "unknown" : file.SizeDisplay)}\n\n" +
        "You cannot undo this. " + file switch
        {
            { IsImported: true } => "The app has all of this log, in Logged Data.",
            { IsImportedWithDataLeftOut: true } => "The app has only a part of this log. The rest is only on the card.",
            { IsEmpty: true } => "The log has no data.",
            // Not "the app does not have it": it cannot recognize the log of a device that lists no size or serial number.
            _ => "The app does not show this log as imported. If you need the data, import the log first.",
        };

    /// <summary>
    /// Sends the delete and lists the card again. Returns what to tell the user, or null when the
    /// pane itself shows why the result is not known.
    /// </summary>
    private async Task<SdCardOutcome?> DeleteAndListAsync(IStreamingDevice device, SdCardFile file)
    {
        try
        {
            // The path, never the bare name: two folders can hold the same name (#1085).
            await Task.Run(() => device.DeleteSdCardFileAsync(file.RelativePath));
        }
        catch (Exception ex)
        {
            var failure = Classify(ex, device);
            LogFailure(ex, failure, $"Error deleting {file.RelativePath} from device {device.DeviceSerialNo}");

            // The app did not send the delete.
            if (ex is SdOperationBlockedException)
            {
                return DeleteFailed($"{file.DisplayName} was not deleted.\n\n{failure.Guidance}");
            }

            // Core sends the delete and the listing together, so the user can have pulled the card
            // between them. There is no card to look at, so the result is not known.
            if (ex is SdCardNotPresentException)
            {
                if (ReferenceEquals(SelectedDevice, device))
                {
                    ApplyFailureState(failure);
                }

                return DeleteFailed(
                    $"The app could not confirm that {file.DisplayName} was deleted. The device reports no SD card.\n\n" +
                    "To see if the log is still on the SD card, put the same card back and refresh the file list.");
            }

            // For an error that the classifier has only general advice for, show the error. The format
            // advice must not show here: a format erases every other log on the card.
            var reason = failure.Guidance is SdCardFailureClassifier.CARD_FAULT_GUIDANCE or SdCardFailureClassifier.OPERATION_FAILED_GUIDANCE
                ? failure.StatusMessage
                : failure.Guidance;

            return await IsStillOnCardAsync(device, file) switch
            {
                true => DeleteFailed($"Could not delete {file.DisplayName}. It is still on the SD card.\n\n{reason}"),
                // The card has the last word: a reply can be lost after the device did the delete.
                false => Deleted(file),
                null => DeleteFailed(
                    $"The app could not confirm that {file.DisplayName} was deleted.\n\n{reason}\n\n" +
                    "To see if the log is still on the SD card, refresh the file list."),
            };
        }

        // Not when another device was selected since, or this one is gone: these are not its rows.
        // Core reports no error when the device gave none, also if the log is still on the card.
        if (!ReferenceEquals(SelectedDevice, device) || !CanAccessSdCard || !await ListFilesAsync(device)) return null;

        return IsOnCard(device, file) switch
        {
            true => DeleteFailed($"Could not delete {file.DisplayName}. It is still on the SD card. The device reported no error."),
            false => Deleted(file),
            null => DeleteFailed(
                $"The app could not confirm that {file.DisplayName} was deleted. The device could not read a part of the SD card."),
        };
    }

    private static SdCardOutcome Deleted(SdCardFile file) =>
        new("Log Deleted", $"{file.DisplayName} was deleted from the SD card.", IsFailure: false);

    private static SdCardOutcome DeleteFailed(string message) =>
        new("Delete Failed", message, IsFailure: true);

    /// <summary>
    /// After a delete that failed: reads the card to see if <paramref name="file"/> is still on it,
    /// and shows that listing. Null when the card could not be read, or not all of it.
    /// </summary>
    private async Task<bool?> IsStillOnCardAsync(IStreamingDevice device, SdCardFile file)
    {
        if (!device.IsConnected) return null;

        try
        {
            await Task.Run(() => device.RefreshSdCardFiles());
        }
        catch (Exception ex)
        {
            LogFailure(ex, Classify(ex, device),
                $"Failed to list the SD card after a delete that failed on device {device.DeviceSerialNo}");
            return null;
        }

        // As after a delete that succeeded.
        if (ReferenceEquals(SelectedDevice, device) && CanAccessSdCard)
        {
            ShowListing(device);
            await MarkImportedAsync(device);
        }

        return IsOnCard(device, file);
    }

    /// <summary>
    /// What the last listing of <paramref name="device"/> says about <paramref name="file"/>. Null when
    /// the file is missing from a list of only a part of the card: it can still be on the card.
    /// </summary>
    private static bool? IsOnCard(IStreamingDevice device, SdCardFile file) =>
        IsListed(device, file) ? true : device.IsSdCardListPartial ? null : false;

    /// <summary>
    /// Whether the last listing of <paramref name="device"/> holds the path of <paramref name="file"/>.
    /// Compared as Core does: the card's file system ignores case.
    /// </summary>
    private static bool IsListed(IStreamingDevice device, SdCardFile file) => device.SdCardFiles.Any(
        listed => string.Equals(listed.RelativePath, file.RelativePath, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The name the CSV save picker suggests for <paramref name="file"/>: the log's own name without
    /// its extension, made safe for a local file system on its own terms. It is built from the
    /// display name, never sent to the device, and the device path is never built from it (#1085).
    /// </summary>
    internal static string SuggestedCsvName(SdCardFile file) =>
        ExportFileNamer.ReplaceInvalidChars(Path.GetFileNameWithoutExtension(file.FileName));

    /// <summary>
    /// Opens the save picker for a CSV export; a test replaces it. Returns <c>null</c> when the user
    /// cancels. The picked file can have no usable local path (Android, iOS), so it is then written
    /// through its own stream (<see cref="StorageExportWriter"/>); see <see cref="LocalPathOf"/>.
    /// </summary>
    internal Func<string, Task<IStorageFile?>> PickCsvFile { get; set; }

    private static async Task<IStorageFile?> PickCsvFileAsync(string suggestedName)
    {
        if (TopLevel.GetTopLevel(WebLink.MainControl(Application.Current?.ApplicationLifetime)) is not { } top)
        {
            return null;
        }

        return await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export SD card log to CSV",
            // No extension in the name: the picker appends DefaultExtension.
            SuggestedFileName = suggestedName,
            // Documents, as the export of a session (#1318). A phone's picker keeps its own start.
            SuggestedStartLocation = OperatingSystem.IsIOS() || OperatingSystem.IsAndroid()
                ? null
                : await top.StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Documents),
            DefaultExtension = ExportFileNamer.CsvExtension,
            FileTypeChoices =
            [
                // MimeTypes is what the Android picker filters by; Patterns the desktop and iOS ones.
                new FilePickerFileType("CSV")
                {
                    Patterns = ["*." + ExportFileNamer.CsvExtension],
                    MimeTypes = ["text/csv"],
                }.IgnoringCase(),
            ],
        });
    }

    /// <summary>
    /// The path the CSV can be written to directly, or <c>null</c> to write through the picked
    /// file's stream; a test replaces it. A path only on the desktop: on iOS a picked file outside
    /// the sandbox has a path that the app may not open outside the file's security scope (#587),
    /// and on Android a pick has none.
    /// </summary>
    internal Func<IStorageFile, string?> LocalPathOf { get; set; } = file =>
        OperatingSystem.IsIOS() || OperatingSystem.IsAndroid() ? null : file.TryGetLocalPath();

    private readonly SdCardCsvExporter _csvExporter;

    private ISdCardSessionImporter ResolveImporter()
    {
        if (_importerOverride != null)
        {
            return _importerOverride;
        }

        var loggingContext = App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();
        return new SdCardSessionImporter(loggingContext);
    }

    private void AddImportedSession(SdCardImportResult result) =>
        // Waits: the report that follows offers the user this session, so the list must have it.
        UiThread.Invoke(() => LoggingManager.Instance.AddImportedSession(result.Session, result.ReplacedSessions));

    private SdCardFailure Classify(Exception ex, IStreamingDevice device) =>
        SdCardFailureClassifier.Classify(ex, CanUseUsb, IsOnPhone, onUsb: device.ConnectionType == ConnectionType.Usb);

    private SdCardFailure HandleImportFailure(Exception ex, string fileName, IStreamingDevice device)
    {
        var failure = Classify(ex, device);
        // Only paint the card-wide SD panel for a DEVICE-WIDE failure (IsCardUnavailable) that is still
        // the selected device. A per-file failure (empty file, one corrupt file, a momentary stall) is
        // surfaced by the import summary dialog instead — painting the card-wide Error panel for it
        // would hide the whole file list (HasFiles requires SdCardState==Ok) even though the batch keeps
        // going and later files import fine, leaving a sticky panel that contradicts the actual outcome.
        if (failure.IsExpectedDeviceCondition && failure.IsCardUnavailable && ReferenceEquals(SelectedDevice, device))
        {
            ApplyFailureState(failure);
        }
        LogFailure(ex, failure, $"Error importing {fileName} from device {device.DeviceSerialNo}");
        return failure;
    }

    /// <summary>
    /// Whether an import failed because its device went away: the importer's transport-closed
    /// stall or its report of a DISCONNECT (#890), or the refusal of a device that is not connected.
    /// </summary>
    private static bool IsConnectionLoss(Exception ex) =>
        ex is SdCardTransferStalledException { Reason: SdCardTransferStallReason.TransportClosed }
            or SdCardImportDisconnectedException
            or Daqifi.Core.Device.DeviceNotConnectedException;

    private void ApplyFailureState(SdCardFailure failure)
    {
        SdCardState = failure.State;
        SdCardErrorMessage = failure.StatusMessage;
        SdCardErrorGuidance = failure.Guidance;
    }

    private void LogFailure(Exception ex, SdCardFailure failure, string context)
    {
        // Expected device conditions (no card, wedged subsystem, filesystem error) log at Warning so
        // they do not raise Sentry issues; a genuine defect keeps the Error path.
        if (failure.IsExpectedDeviceCondition)
        {
            _logger.Warning(ex, $"{context}: {failure.Guidance}");
        }
        else
        {
            _logger.Error(ex, context);
        }
    }

    /// <summary>
    /// Puts one outcome on every surface this view model has: the inline notice both heads can
    /// bind, and the modal dialog only the desktop head can show.
    /// </summary>
    /// <remarks>
    /// The notice is set BEFORE the dialog is awaited, because the dialog does not return until the
    /// user dismisses it — setting it afterwards would leave the mobile head's only surface blank
    /// for as long as a desktop dialog is open, and blank forever on a head where
    /// <see cref="AvaloniaMessageBoxService"/> never shows one.
    /// </remarks>
    /// <param name="outcome">What to report.</param>
    /// <param name="showDialog">False when another dialog already reports the same event (#890).</param>
    /// <param name="importedSession">The session the import made, which both surfaces then offer to
    /// open (#1214); null when there is none to open.</param>
    /// <param name="savedPath">The full path of the CSV that an export wrote, which the desktop dialog
    /// then offers to show in its folder (#1318); null when there is none.</param>
    internal async Task ReportImportOutcome(
        SdCardOutcome outcome, bool showDialog = true, LoggingSession? importedSession = null, string? savedPath = null)
    {
        // The flag before the message: HasImportOutcome — what the notice's visibility binds to —
        // changes with the message, so setting the message last means the notice is never shown for
        // an instant carrying the previous outcome's colour and heading.
        ImportOutcomeTitle = outcome.Title;
        ImportOutcomeIsWarning = outcome.IsWarning || outcome.IsCancelled || outcome.IsIncomplete;
        ImportOutcomeIsFailure = outcome.IsFailure;
        ImportedSession = importedSession;
        ImportOutcomeMessage = outcome.Message;

        if (!showDialog)
        {
            return;
        }

        if (savedPath is not null)
        {
            if (await _messageBoxService.ShowWithActionAsync(
                    outcome.Message, outcome.Title, OpenFolderLabel, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                ShowInFileManager(savedPath);
            }

            return;
        }

        if (importedSession is null)
        {
            await ShowMessage(outcome.Title, outcome.Message, MessageBoxButton.OK,
                outcome.IsWarning ? MessageBoxImage.Warning : MessageBoxImage.Information);
            return;
        }

        var choice = await _messageBoxService.ShowWithActionAsync(
            outcome.Message, outcome.Title, OpenSessionLabel, MessageBoxImage.Information);
        if (choice == MessageBoxResult.Yes)
        {
            OpenImportedSession();
        }
    }

    /// <summary>
    /// Opens the session that the last import made (#1214): the dialog's Open session button on the
    /// desktop, the notice's on the phone. The notice is dismissed, because its session is now open.
    /// </summary>
    [RelayCommand]
    private void OpenImportedSession()
    {
        if (ImportedSession is not { } session)
        {
            return;
        }

        ClearImportOutcome();
        OpenSessionRequested?.Invoke(session);
    }

    /// <summary>Dismisses the inline import notice. The desktop dialog has its own OK button.</summary>
    [RelayCommand]
    private void ClearImportOutcome()
    {
        ImportOutcomeMessage = string.Empty;
        ImportOutcomeTitle = string.Empty;
        ImportOutcomeIsWarning = false;
        ImportOutcomeIsFailure = false;
        ImportedSession = null;
    }

    // MahApps ShowMessageAsync on the MetroWindow → IMessageBoxService (dialog_service
    // mechanism); MessageDialogStyle.Affirmative maps to MessageBoxButton.OK.
    private async Task ShowMessage(
        string title, string message, MessageBoxButton button, MessageBoxImage icon = MessageBoxImage.Information)
    {
        await _messageBoxService.ShowAsync(message, title, button, icon);
    }

    private readonly IMessageBoxService _messageBoxService;

    /// <summary>Claimed by each import before it writes, so it never overlaps DELETE ALL (#682).</summary>
    private readonly SessionStoreGate _sessionStore;
}
