using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.View;
using Daqifi.Desktop.View.Dialogs;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using System.Collections;
using System.Collections.ObjectModel;
using Daqifi.Core.Communication.Transport;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Daqifi.Core.Device.Discovery;
using CoreDeviceInfo = Daqifi.Core.Device.Discovery.IDeviceInfo;

namespace Daqifi.Desktop.ViewModels;

public partial class ConnectionDialogViewModel : ObservableObject
{
    #region Private Variables
    private readonly DiscoveryScan _wifiScan;
    private readonly DiscoveryScan _serialScan;

    // What the tests read of the two scans.
    internal ContinuousDeviceFinder? WiFiFinder => _wifiScan.Finder;
    internal ContinuousDeviceFinder? SerialFinder => _serialScan.Finder;
    internal int SerialConsecutiveFaults => _serialScan.ConsecutiveFaults;

    private readonly IDialogService _dialogService;

    /// <summary>
    /// App-global watcher that discovers and holds every sitting HID bootloader (keep-alive read pending)
    /// so Windows USB selective-suspend can't wedge one before the user flashes (daqifi-nyquist-firmware#568).
    /// The dialog binds its firmware list to <see cref="IBootloaderWatcher.Bootloaders"/> and opens the
    /// firmware dialog for the chosen device. Null only in unit tests that construct the view model
    /// without the DI container.
    /// </summary>
    private readonly IBootloaderWatcher? _watcher;

    /// <summary>
    /// True from the moment <see cref="ConnectHid"/> starts quiescing discovery until the HID firmware
    /// dialog it opened has closed. The watcher's own <see cref="IBootloaderWatcher.IsFlashInProgress"/>
    /// only covers the write itself (<c>PrepareFlashAsync</c> → lease disposal), so this covers the rest
    /// of the window <see cref="ConnectHid"/> deliberately quiesced — most importantly the time the user
    /// spends picking a .hex before the write starts, during which an auto-update ending would otherwise
    /// restart discovery and leave it running when they hit Upload (issue #777).
    /// <para>
    /// Volatile: the quiesce window spans awaits, so the write that clears it can land on a thread-pool
    /// thread when no dispatcher is present (unit tests), while a restart continuation reads it.
    /// </para>
    /// </summary>
    private volatile bool _hidFirmwareDialogOpen;

    /// <summary>
    /// How this view model reaches the UI thread. Core's discovery and connect callbacks come from its
    /// own threads.
    /// </summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    /// <summary>
    /// How this view model creates the serial finder. Nothing in the app ever reassigns it — it is a
    /// field rather than a direct <c>new</c> only so a test can replace it by reflection (not
    /// <c>readonly</c>, because reflection may refuse an init-only field).
    /// </summary>
    /// <remarks>
    /// A real <c>SerialDeviceFinder</c> opens every DAQiFi VID/PID COM port on the machine the moment
    /// discovery starts. A test that wants to observe what starting discovery does to
    /// <see cref="AvailableSerialDevices"/> must not be the thing that probes a developer's attached
    /// board — or, on the CI/loop machines, a board another process is mid-connect on.
    /// </remarks>
    private Func<Daqifi.Core.Device.Discovery.SerialDeviceFinder> _createSerialFinder =
        static () => new Daqifi.Core.Device.Discovery.SerialDeviceFinder();

    /// <summary>
    /// The ports that a serial pass did not probe because a program had them open, with those
    /// programs (#885, #902). Core reads them (<see cref="DiscoveryPassReport.BusyPorts"/>,
    /// daqifi-core#1098). The same test-only seam as <see cref="_createSerialFinder"/>: a scripted
    /// finder cannot put busy ports in Core's report.
    /// </summary>
    private Func<DiscoveryPassReport, IReadOnlyList<BusySerialPort>> _busyPortsOf = static report => report.BusyPorts;

    /// <summary>
    /// The ports that the last completed serial pass could not open, with the reason. A failed USB
    /// connect reads it: only discovery knows if this user may not open the port (#1240).
    /// </summary>
    private volatile IReadOnlyList<BusySerialPort> _lastBusySerialPorts = [];

    /// <summary>
    /// A manual connect that was denied before a scan had seen its port, with the text it shows. The
    /// next scan that reports the port gives the reason (see <see cref="ExplainManualDenial"/>). UI
    /// thread only.
    /// </summary>
    private (string PortName, string ShownError)? _unexplainedManualDenial;

    /// <summary>
    /// The ports of the USB devices that this app has connected. On Windows Core reports such a port
    /// busy with no holders, so the busy-port hint must leave it out by name (#1145). Read on the UI
    /// thread. The same test-only seam as <see cref="_busyPortsOf"/>.
    /// </summary>
    private Func<IReadOnlyCollection<string>> _connectedSerialPorts;

    /// <summary>
    /// Whether another DAQiFi window is open, for the busy-port hint of a port with unknown holders
    /// (#1145). Lists the processes of the machine, so it runs on the scan thread. The same test-only
    /// seam as <see cref="_busyPortsOf"/>: the test host can share its process name with others.
    /// </summary>
    private Func<bool> _isAnotherWindowOpen = SerialPortHolderCheck.IsAnotherWindowOpen;

    /// <summary>
    /// The WiFi counterpart of <see cref="_createSerialFinder"/>, and the same test-only seam. A real
    /// <c>WifiDeviceFinder</c> binds a UDP socket on every NIC, so the discovery-failure tests used to
    /// reach past this by installing a finder into the field and invoking the loop by hand; with the
    /// loop now owned by Core there is no loop to invoke, so the seam is the only way in.
    /// </summary>
    private Func<WifiDeviceFinder> _createWifiFinder =
        static () => new WifiDeviceFinder();

    /// <summary>
    /// The mDNS finder every WiFi pass runs beside the broadcast pass (issue #333), or <c>null</c> for
    /// none. The same test-only seam as <see cref="_createWifiFinder"/>: a test must not browse a
    /// developer's network.
    /// </summary>
    private Func<IDeviceFinder?> _createMdnsFinder =
        static () => new MdnsDeviceFinder();

    /// <summary>
    /// The WiFi devices that connected before, which every WiFi pass also asks by unicast (issue
    /// #837). Core's finder sends the query. The same test-only seam as <see cref="_createWifiFinder"/>:
    /// a test must not send a datagram to an address on a developer's network.
    /// </summary>
    private Func<IReadOnlyList<RecentWifiDevice>> _recentWifiDevices =
        static () => DaqifiSettings.Instance.RecentWifiDevices;

    /// <summary>
    /// Pause between serial scan passes, and the ceiling on one pass. Core bounds the pass itself
    /// (<see cref="ContinuousDiscoveryOptions.PassTimeout"/>), so the ceiling here replaces the
    /// hand-rolled per-sweep watchdog; it is generous because a pass probes every DAQiFi VID/PID port
    /// on the machine, and Core's own per-port ceiling is 3 s.
    /// <para>
    /// Fields rather than constants for the same test-only reason as <see cref="_createSerialFinder"/>:
    /// pinning the give-up path at the shipped cadence would cost seconds of wall clock per assertion.
    /// Nothing in the app ever assigns them.
    /// </para>
    /// </summary>
    private TimeSpan _serialScanInterval = TimeSpan.FromSeconds(2);
    private TimeSpan _serialPassTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The WiFi counterparts. <c>WifiDeviceFinder.DiscoverAsync(CancellationToken)</c> listens until
    /// its token is cancelled, so for WiFi the pass timeout IS the response-collection window rather
    /// than a failure ceiling — 3 s, matching the window the old loop's inter-sweep delay produced.
    /// </summary>
    private TimeSpan _wifiScanInterval = TimeSpan.FromSeconds(1);
    private TimeSpan _wifiPassTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How this view model connects a device, and how the Manual USB tab checks that a port exists.
    /// Nothing in the app ever reassigns them — they are fields only so a test can replace them by
    /// reflection, the same seam as <see cref="_createSerialFinder"/>: a test cannot otherwise reach
    /// the manual tabs' success path without a real device on a real port.
    /// </summary>
    private Func<IStreamingDevice, Task<ConnectionAttemptResult>> _connectDevice;

    /// <summary>Asks the user before a take-over. A field for the same reason: a test has no window to ask in.</summary>
    private Func<TakeOverQuestion, CancellationToken, Task<bool>> _askToTakeOver;

    private Func<string, bool> _isPortAvailable = IsPortAvailable;

    /// <summary>Where the last manual IP address and COM port that connected are kept.</summary>
    private readonly ManualConnectionMemory _manualConnectionMemory;

    private readonly ConnectionManager _connectionManager;

    private bool _closed;

    /// <summary>
    /// The rows that a restart of discovery kept and that the new scan has not found yet, with how many
    /// passes in a row missed them. That scan cannot report them lost, because it has never seen them,
    /// so <see cref="AgeKeptRows{T}"/> does. UI thread only.
    /// </summary>
    private readonly Dictionary<DaqifiStreamingDevice, int> _keptWiFiRows = new(ReferenceEqualityComparer.Instance);

    /// <inheritdoc cref="_keptWiFiRows"/>
    private readonly Dictionary<SerialStreamingDevice, int> _keptSerialRows = new(ReferenceEqualityComparer.Instance);

    /// <summary>How many passes a kept row can miss: as many as Core gives a device that it tracks.</summary>
    private static readonly int KeptRowMissThreshold = new ContinuousDiscoveryOptions().MissThreshold;
    #endregion

    #region Events
    /// <summary>
    /// Raised when a connect command has completed successfully and the dialog should close.
    /// The view subscribes and closes itself. Not raised on empty input or failed connect.
    /// </summary>
    public event EventHandler? CloseRequested;
    #endregion

    #region Properties
    public ObservableCollection<DaqifiStreamingDevice> AvailableWiFiDevices { get; } = [];
    public ObservableCollection<SerialStreamingDevice> AvailableSerialDevices { get; } = [];

    /// <summary>
    /// The rows picked in the WiFi tab's list, bound two-way to the list's <c>SelectedItems</c> and
    /// handed to <see cref="ConnectCommand"/>, which is disabled while this is empty. When the list
    /// holds exactly one device it is picked here without a click (issue #772).
    /// </summary>
    public ObservableCollection<DaqifiStreamingDevice> SelectedWiFiDevices { get; } = [];

    /// <summary>The USB tab's counterpart of <see cref="SelectedWiFiDevices"/>, for <see cref="ConnectSerialCommand"/>.</summary>
    public ObservableCollection<SerialStreamingDevice> SelectedSerialDevices { get; } = [];

    /// <summary>The Firmware tab's counterpart of <see cref="SelectedWiFiDevices"/>, for <see cref="ConnectHidCommand"/> (issue #802).</summary>
    public ObservableCollection<HeldBootloader> SelectedHidDevices { get; } = [];

    /// <summary>Position of the WiFi tab in <c>ConnectionDialog.axaml</c>, the tab the dialog opens on.</summary>
    public const int WiFiTabIndex = 0;

    /// <summary>Position of the Manual WiFi tab in <c>ConnectionDialog.axaml</c>.</summary>
    public const int ManualWiFiTabIndex = 1;

    /// <summary>Position of the USB tab in <c>ConnectionDialog.axaml</c>.</summary>
    public const int UsbTabIndex = 2;

    /// <summary>Position of the Manual USB tab in <c>ConnectionDialog.axaml</c>.</summary>
    public const int ManualUsbTabIndex = 3;

    /// <summary>
    /// The tab that shows, bound two-way to the dialog's <c>TabControl</c>. The dialog opens on WiFi
    /// and moves itself to USB when a USB device is found and no WiFi device is, until the user (or
    /// that move) has left the WiFi tab once (issue #772).
    /// </summary>
    [ObservableProperty]
    private int _selectedTabIndex = WiFiTabIndex;

    /// <summary>True once the WiFi tab stopped showing; after that the dialog never picks a tab itself.</summary>
    private bool _leftWiFiTab;

    partial void OnSelectedTabIndexChanged(int value)
    {
        // Only a real tab counts: a TabControl can report -1 while its items are being built.
        if (value > WiFiTabIndex) { _leftWiFiTab = true; }
    }

    /// <summary>
    /// The sitting HID bootloaders the app-global watcher is holding, bound to the Firmware tab. The user
    /// picks one to flash. Falls back to an empty collection when no watcher is present (unit tests).
    /// </summary>
    public ReadOnlyObservableCollection<HeldBootloader> AvailableHidDevices => _watcher?.Bootloaders ?? _emptyHidDevices;

    private readonly ReadOnlyObservableCollection<HeldBootloader> _emptyHidDevices =
        new(new ObservableCollection<HeldBootloader>());

    /// <summary>Gates the Firmware tab's "Scanning…" overlay.</summary>
    public bool HasNoHidDevices => AvailableHidDevices.Count == 0;

    /// <summary>
    /// User-facing failure message for the USB tab's discovered-device list. Non-null when a
    /// connect attempt on a device picked out of that list did not reach a connected state.
    /// Cleared at the start of every attempt.
    /// </summary>
    [ObservableProperty]
    private string? _serialConnectError;

    /// <summary>
    /// "Connecting to …" with the device, address or port that a connect command is working on, or
    /// null while none runs. Every tab's action bar shows it beside its Connect button, so the 2-12 s
    /// that a connect can take do not look like a frozen dialog (#1134). With two connects running
    /// (two tabs), it names the one that started last until that one ends.
    /// </summary>
    // Downstream-only: upstream shows only the disabled button.
    [ObservableProperty]
    private string? _connectingText;

    /// <summary>The connects that run now, oldest first. <see cref="ConnectingText"/> shows the last.</summary>
    private readonly List<ConnectingNotice> _connectingNotices = [];

    /// <summary>
    /// The WiFi list's counterpart of <see cref="SerialConnectError"/>: why the last Connect on a
    /// device picked out of the WiFi list did not connect, or null. Cleared at the start of every
    /// attempt (#1131).
    /// </summary>
    // Downstream-only: upstream closes the dialog on a failed WiFi connect.
    [ObservableProperty]
    private string? _wiFiConnectError;

    /// <summary>
    /// Why serial discovery is no longer running, or null while it is. Set on the one path that now
    /// ends the scan for good — <see cref="DiscoveryScan.MaxConsecutiveFaults"/> passes faulting with no
    /// clean pass between them — and cleared whenever discovery is started again. Shown in place of
    /// the USB tab's "Scanning for USB devices…" overlay, which otherwise keeps animating over a
    /// discovery that has stopped (issue #290).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSerialDiscoveryScanning))]
    [NotifyPropertyChangedFor(nameof(WiFiTabUsbPortHint))]
    private string? _serialDiscoveryError;

    /// <summary>
    /// Which program has a USB modem port open while the USB search finds no device, or null (#885).
    /// On macOS and Linux the search shares such a port with that program and finds the device only
    /// some of the time, so the tab says why under its "Scanning…" text. Set from a completed pass
    /// with no device, cleared by a pass that has one and when discovery starts again.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WiFiTabUsbPortHint))]
    private string? _serialPortBusyHint;

    /// <summary>
    /// <see cref="SerialPortBusyHint"/> for the WiFi tab, or null. The dialog opens on that tab, and
    /// a USB device that the search cannot open does not move it to the USB tab, so without this the
    /// user sees an empty WiFi list and no reason (#885). Null while a WiFi device is listed, and
    /// while the USB tab does not show the hint either. It is a hint and not a move to the USB tab,
    /// because the busy port can belong to a device that is not a DAQiFi device.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string? WiFiTabUsbPortHint =>
        AvailableWiFiDevices.Count == 0 && IsSerialDiscoveryScanning ? SerialPortBusyHint : null;

    /// <summary>
    /// True after one full USB scan pass found no device and no other program has a port open. The
    /// USB tab then tells the user what to check under its "Scanning…" text, which otherwise runs on
    /// with no hint (issue #1118). <see cref="SerialPortBusyHint"/> names a more specific cause, so
    /// the two never show together. Cleared by a pass that finds a device and when discovery starts
    /// again. The USB counterpart of <see cref="WiFiScanFoundNothing"/>.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    [ObservableProperty]
    private bool _serialScanFoundNothing;

    /// <summary>
    /// The WiFi counterpart of <see cref="SerialDiscoveryError"/>: why WiFi discovery is no longer
    /// running, or null while it is.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWiFiDiscoveryScanning))]
    private string? _wiFiDiscoveryError;

    /// <summary>
    /// Whether the USB tab may claim to be scanning: nothing found yet AND discovery has not given
    /// up. The animated "Scanning for USB devices…" overlay binds to this, so it stops making that
    /// claim the moment <see cref="SerialDiscoveryError"/> says why it stopped (issue #290).
    /// Re-raised by the list's own <c>CollectionChanged</c>, wired in the constructor.
    /// </summary>
    public bool IsSerialDiscoveryScanning => AvailableSerialDevices.Count == 0 && SerialDiscoveryError is null;

    /// <summary>The WiFi counterpart of <see cref="IsSerialDiscoveryScanning"/>.</summary>
    public bool IsWiFiDiscoveryScanning => AvailableWiFiDevices.Count == 0 && WiFiDiscoveryError is null;

    /// <summary>
    /// True after one full WiFi scan pass found no device. The WiFi tab then tells the user what to
    /// check under its "Scanning…" text, which otherwise runs on with no hint (issue #775). Cleared
    /// when discovery starts again.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    [ObservableProperty]
    private bool _wiFiScanFoundNothing;

    [ObservableProperty]
    private string? _manualPortName;

    /// <summary>
    /// User-facing validation message for the Manual USB tab. Non-null when the entered
    /// COM port failed pre-flight validation (e.g. port not present on the system).
    /// Cleared automatically when the user edits <see cref="ManualPortName"/>.
    /// </summary>
    [ObservableProperty]
    private string? _manualPortError;

    /// <summary>The Manual USB tab's help text, with a port name as this OS writes one (#986).</summary>
    // Downstream-only: upstream is Windows-only and says "COM port (e.g. COM3)".
    public string ManualPortHint { get; } =
        ManualPortHintFor(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    /// <summary>
    /// The Manual USB help text for a platform. COM3 and Device Manager are Windows words: a Mac
    /// names the port <c>/dev/cu.usbmodem…</c> and Linux <c>/dev/ttyACM…</c> (#986).
    /// </summary>
    internal static string ManualPortHintFor(bool isWindows, bool isMacOS) =>
        $"Enter the port name of the DAQiFi device (e.g. {PortNameExampleFor(isWindows, isMacOS)}).";

    /// <summary>What the Manual USB tab says when the user connects with an empty box (#1317).</summary>
    internal static string EmptyPortMessageFor(bool isWindows, bool isMacOS) =>
        $"Enter the port name, for example {PortNameExampleFor(isWindows, isMacOS)}.";

    private static string PortNameExampleFor(bool isWindows, bool isMacOS) =>
        isWindows ? "COM3" : isMacOS ? "/dev/cu.usbmodem1101" : "/dev/ttyACM0";

    /// <summary>The "port is not available" message for a platform. Only Windows has Device Manager (#986).</summary>
    internal static string PortNotAvailableMessageFor(string portName, bool isWindows) =>
        $"Port '{portName}' is not available. " +
        (isWindows
            ? "Plug in the device or check Device Manager for the correct port name."
            : "Plug in the device, then use the USB tab to find it.");

    public SerialStreamingDevice ManualSerialDevice { get; set; }

    [ObservableProperty]
    private string? _manualIpAddress;

    /// <summary>
    /// User-facing validation message for the Manual WiFi tab. Non-null when the entered
    /// endpoint failed to resolve or the device did not respond (issue #517).
    /// Cleared automatically when the user edits <see cref="ManualIpAddress"/>.
    /// </summary>
    [ObservableProperty]
    private string? _manualWifiError;
    #endregion

    partial void OnManualPortNameChanged(string? value)
    {
        // Clear stale validation error as soon as the user starts editing the port name.
        if (!string.IsNullOrEmpty(ManualPortError))
        {
            ManualPortError = null;
        }
    }

    partial void OnManualIpAddressChanged(string? value)
    {
        // Clear stale validation error as soon as the user starts editing the address.
        if (!string.IsNullOrEmpty(ManualWifiError))
        {
            ManualWifiError = null;
        }
    }

    #region Constructor
    /// <summary>Creates the connection dialog view model using services resolved from the app container.</summary>
    public ConnectionDialogViewModel()
        : this(App.ServiceProvider.GetRequiredService<IDialogService>(), App.ServiceProvider?.GetService<IBootloaderWatcher>()) { }

    /// <summary>Creates the connection dialog view model.</summary>
    /// <param name="dialogService">Dialog service used to display modal dialogs.</param>
    /// <param name="watcher">Optional app-global bootloader watcher (null in unit tests without the DI container).</param>
    /// <param name="manualConnectionMemory">
    /// Where the manual tabs' last successful entries are kept; <see cref="ManualConnectionMemory.Default"/> when null.
    /// </param>
    /// <param name="connectionManager">
    /// Connects the devices, and says when a firmware update runs; <see cref="ConnectionManager.Instance"/> when null.
    /// </param>
    public ConnectionDialogViewModel(
        IDialogService dialogService,
        IBootloaderWatcher? watcher = null,
        ManualConnectionMemory? manualConnectionMemory = null,
        ConnectionManager? connectionManager = null)
    {
        _dialogService = dialogService;
        _watcher = watcher;
        _connectionManager = connectionManager ?? ConnectionManager.Instance;
        _askToTakeOver = AskToTakeOverAsync;
        _connectDevice = device =>
        {
            if (device is AbstractStreamingDevice board) { board.AskToTakeOver = _askToTakeOver; }
            return _connectionManager.Connect(device);
        };
        _connectedSerialPorts = () =>
            _connectionManager.ConnectedDevices
                .OfType<SerialStreamingDevice>()
                .Select(device => device.PortName)
                .ToList();

        // Pre-fill the manual tabs with what last connected, so a user who always types the same
        // address or port does not have to type it again.
        _manualConnectionMemory = manualConnectionMemory ?? ManualConnectionMemory.Default;
        ManualIpAddress = _manualConnectionMemory.IpAddress;
        ManualPortName = _manualConnectionMemory.PortName;

        // A list's Connect is disabled until a row is picked: it used to be enabled and do nothing
        // at all, with no message, until the user found out a row had to be clicked first (#772).
        ConnectCommand = new AsyncRelayCommand<object>(ConnectAsync, HasAnyDevice);
        ConnectSerialCommand = new AsyncRelayCommand<object>(ConnectSerialAsync, HasAnyDevice);
        ConnectManualSerialCommand = new AsyncRelayCommand(ConnectManualSerialAsync);
        ConnectManualWifiCommand = new AsyncRelayCommand(ConnectManualWifiAsync);
        SelectedWiFiDevices.CollectionChanged += (_, _) => ConnectCommand.NotifyCanExecuteChanged();
        SelectedSerialDevices.CollectionChanged += (_, _) => ConnectSerialCommand.NotifyCanExecuteChanged();
        SelectedHidDevices.CollectionChanged += (_, _) => ConnectHidCommand.NotifyCanExecuteChanged();

        // Each tab's "Scanning…" overlay is computed from its list, so the list changing is what re-raises it.
        // The WiFi tab's USB hint depends on both lists.
        AvailableWiFiDevices.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsWiFiDiscoveryScanning));
            OnPropertyChanged(nameof(WiFiTabUsbPortHint));
        };
        AvailableSerialDevices.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsSerialDiscoveryScanning));
            OnPropertyChanged(nameof(WiFiTabUsbPortHint));
        };

        _wifiScan = new DiscoveryScan
        {
            Name = "WiFi",
            // The key HandleWifiDeviceFound dedups the list by, so the two agree. Not Core's default,
            // which prefers the MAC address: an mDNS record has none, so a board heard by broadcast on
            // one pass and by mDNS only on the next would change identity, and show twice until the
            // first copy was lost.
            IdentitySelector = static device => WifiDeviceKey(device) ?? string.Empty,
            DeviceDiscovered = HandleCoreWifiDeviceDiscovered,
            DeviceLost = HandleCoreWifiDeviceLost,
            PassCompleted = report =>
            {
                AgeKeptRows(_wifiScan!, _keptWiFiRows, AvailableWiFiDevices, SelectedWiFiDevices, static _ => false);
                if (report.LiveDeviceCount == 0) { InvokeOnUiThread(() => WiFiScanFoundNothing = true); }
            },
            // The give-up has to reach the dialog, not just the log: the animated "Scanning…" text
            // looks the same over a scan that has stopped for good (issue #290). Not over a scan that
            // a firmware update restarted while this waited for the UI thread.
            GaveUp = () => InvokeOnUiThread(() =>
            {
                if (_wifiScan!.IsRunning) { return; }
                WiFiDiscoveryError =
                    "WiFi discovery stopped after repeated errors. Close and reopen this window to search again.";
            }),
        };
        _serialScan = new DiscoveryScan
        {
            Name = "Serial",
            // The port name, which FindSerialDeviceByPortName keys the list by. Core's default prefers
            // the serial number, so that a device survives a new port name. But Core raises no event
            // for a metadata-only change, so the row would keep the old port after a replug. With the
            // port as the key, a replug is a loss and a new find, which is what the row has to show.
            // The serial number is for a finder that reports no port name.
            IdentitySelector = static device =>
                !string.IsNullOrWhiteSpace(device.PortName)
                    ? "port:" + device.PortName.Trim().ToLowerInvariant()
                    : "sn:" + device.SerialNumber,
            DeviceDiscovered = HandleCoreSerialDeviceDiscovered,
            DeviceLost = HandleCoreSerialDeviceLost,
            PassCompleted = UpdateSerialPortBusyHint,
            GaveUp = () => InvokeOnUiThread(() =>
            {
                if (_serialScan!.IsRunning) { return; }
                SerialDiscoveryError =
                    "USB discovery stopped after repeated errors. Close and reopen this window to search again.";
            }),
        };

        // The watcher holds bootloaders app-wide, so its list may already be populated before the dialog
        // opens. (Bootloaders is a ReadOnlyObservableCollection — its CollectionChanged is an explicit
        // interface member, so reach it via INotifyCollectionChanged.)
        if (_watcher != null)
        {
            ((System.Collections.Specialized.INotifyCollectionChanged)_watcher.Bootloaders).CollectionChanged
                += OnHidDevicesChanged;

            // A HID bootloader write can outlive the modal firmware dialog (closing it mid-flash only
            // cancels; the watcher's flash lease is released asynchronously afterwards). Subscribe so the
            // end of the write is a restart trigger of its own — without it, a resume refused while the
            // write was still running would never be retried (issue #777).
            _watcher.FlashInProgressChanged += OnBootloaderFlashInProgressChanged;

            // The bound list does not exist yet, so a bootloader already held can be picked now.
            KeepSelectionInList(AvailableHidDevices, SelectedHidDevices);
        }

        // Set up the duplicate device handler
        _connectionManager.DuplicateDeviceHandler = HandleDuplicateDevice;

        // React to a firmware update starting/ending while this dialog is open: pause serial + WiFi
        // discovery for the duration so a per-cycle port probe can't steal the COM port during Core's
        // post-flash reconnect window (issue #738). The Start*Discovery guards below cover a dialog
        // opened mid-flash; this event covers a dialog already open when the flash starts.
        _connectionManager.FirmwareUpdateInProgressChanged += OnFirmwareUpdateInProgressChanged;
    }

    private void OnFirmwareUpdateInProgressChanged(object? sender, EventArgs e)
    {
        // Marshal onto the UI thread: the event is raised from the firmware coordinator's async flow,
        // and the discovery start/stop paths mutate bound collections.
        InvokeOnUiThread(() =>
        {
            if (_closed) { return; }

            if (_connectionManager.IsFirmwareUpdateInProgress)
            {
                _ = StopWiFiDiscoveryAsync();
                _ = StopSerialDiscoveryAsync();
            }
            else
            {
                // Auto-update finished — bring discovery back so the dialog keeps listing devices. The
                // restart carries the IsDiscoveryPausedForFirmware guard, so it is correctly refused when
                // a concurrent HID bootloader flash still needs the bus quiet (issue #777); that flash's
                // own release path calls the restart again.
                RestartDiscoveryAfterFirmwarePause();
            }
        });
    }

    /// <summary>
    /// Reacts to a HID bootloader write starting or finishing on the app-global watcher. Only the falling
    /// edge needs work: <see cref="ConnectHid"/> already drained both transports before the write could
    /// start, and <see cref="IsDiscoveryPausedForFirmware"/> keeps them from restarting while it runs.
    /// When it ends, retry the restart — the firmware dialog may already have closed (and had its own
    /// restart refused) while the write was still unwinding (issue #777).
    /// </summary>
    private void OnBootloaderFlashInProgressChanged(object? sender, EventArgs e)
    {
        InvokeOnUiThread(() =>
        {
            if (_closed || _watcher == null || _watcher.IsFlashInProgress) { return; }

            RestartDiscoveryAfterFirmwarePause();
        });
    }

    /// <summary>
    /// Brings serial + WiFi discovery back after one of the firmware pause reasons cleared. Both starts
    /// re-check <see cref="IsDiscoveryPausedForFirmware"/>, so calling this while another reason is still
    /// active is a harmless no-op — and because every reason calls this when it clears, whichever one
    /// clears last performs the actual restart. That is what stops a guard from leaving discovery paused
    /// for the rest of the dialog's life.
    /// </summary>
    private void RestartDiscoveryAfterFirmwarePause()
    {
        // No wait for a stop that still drains: DiscoveryScan accepts a start during it. The probe of
        // the old finder cannot collide with the probe of the new one, because Core claims serial-port
        // probes process-wide, so the new pass waits for the old claim to clear.
        StartWiFiDiscovery();
        StartSerialDiscovery();
    }

    /// <summary>
    /// True while some firmware operation needs this dialog's serial + WiFi discovery quiesced: a
    /// coordinator auto-update (<see cref="ConnectionManager.IsFirmwareUpdateInProgress"/>), an open HID
    /// firmware dialog, or a HID bootloader write still in flight on the app-global watcher. The last two
    /// are invisible to the connection manager — a manual flash never sets <c>DeviceBeingUpdated</c> — so
    /// gating on the connection manager alone let one device's auto-update ending re-open COM ports and
    /// resume WiFi broadcasts in the middle of another device's HID flash (issue #777).
    /// </summary>
    private bool IsDiscoveryPausedForFirmware =>
        _connectionManager.IsFirmwareUpdateInProgress
        || _hidFirmwareDialogOpen
        || _watcher?.IsFlashInProgress == true;

    private void OnHidDevicesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasNoHidDevices));
        // Queued, never inline: this change reaches us before the bound ListBox has seen it, so the
        // selection must wait for the list (issue #802).
        UiThread.Post(() => KeepSelectionInList(AvailableHidDevices, SelectedHidDevices));
    }

    public void StartConnectionFinders()
    {
        Common.Loggers.AppLogger.Instance.AddBreadcrumb("discovery", "Device discovery started");

        StartWiFiDiscovery();
        StartSerialDiscovery();
        // HID bootloader discovery + holding is the app-global watcher's job (started at app startup),
        // not the dialog's — the dialog only binds to AvailableHidDevices.
    }

    internal void StartWiFiDiscovery() => StartWiFiFinder(clearDiscoveredDevices: true);

    /// <summary>
    /// The WiFi counterpart of <see cref="ResumeSerialDiscoveryKeepingDiscoveredDevices"/>, for the
    /// WiFi list's failed connect (#1131): the device that failed stays listed and picked, so the
    /// user can press Connect again at once. It leaves the list as described there.
    /// </summary>
    internal void ResumeWiFiDiscoveryKeepingDiscoveredDevices() =>
        StartWiFiFinder(clearDiscoveredDevices: false);

    private void StartWiFiFinder(bool clearDiscoveredDevices)
    {
        if (!CanStart(_wifiScan)) { return; }

        // Drop the devices of the previous scan when discovery starts again after a stop: the list
        // outlives the scan that filled it, and keeps devices that no longer answer (issue #621).
        InvokeOnUiThread(() =>
        {
            if (clearDiscoveredDevices)
            {
                AvailableWiFiDevices.Clear();
                AfterDeviceListsChanged();
            }

            KeepRows(_keptWiFiRows, AvailableWiFiDevices);

            // Discovery is live again, so retire whatever the previous run gave up with (issue #290).
            WiFiDiscoveryError = null;
            WiFiScanFoundNothing = false;
        });

        // The broadcast pass, plus a unicast query to each WiFi device that connected before and an
        // mDNS browse, so a board on a network that drops broadcast is still listed (issues #837, #333).
        _wifiScan.Start(
            new RecentWifiDeviceFinder(_createWifiFinder(), _recentWifiDevices(), _createMdnsFinder()),
            _wifiScanInterval,
            _wifiPassTimeout);
    }

    /// <summary>
    /// Whether a scan can start: it is stopped, the dialog is open, and no firmware operation needs
    /// the bus.
    /// </summary>
    /// <remarks>
    /// A probe during a firmware operation can take the COM port that Core opens again after the flash,
    /// which strands the update in a timeout (issue #738), and can starve the I/O of a HID bootloader
    /// (issue #777). This check is for a dialog that opens during a flash. The release path of the
    /// pause reason that clears last starts discovery again.
    /// </remarks>
    private bool CanStart(DiscoveryScan scan) => !_closed && !scan.IsRunning && !IsDiscoveryPausedForFirmware;

    /// <summary>
    /// Starts serial discovery on a fresh finder, dropping the devices the previous finder found —
    /// the teardown-and-restart paths (dialog open, resume after a firmware pause).
    /// </summary>
    /// <remarks>
    /// Matches <see cref="StartWiFiDiscovery"/>. Use
    /// <see cref="ResumeSerialDiscoveryKeepingDiscoveredDevices"/> instead on the retry-after-a-failed-connect
    /// paths, where the list is what the user is about to press Connect on again.
    /// </remarks>
    internal void StartSerialDiscovery() => StartSerialFinder(clearDiscoveredDevices: true);

    /// <summary>
    /// Recreates the serial finder but keeps <see cref="AvailableSerialDevices"/> as it is.
    /// </summary>
    /// <remarks>
    /// For the paths that restart discovery immediately after a connect attempt did not take. The
    /// device that just failed is the one the user is most likely to retry, and a sweep runs every
    /// two seconds — blanking the list back to "Scanning for USB devices…" would take the retry
    /// target away from them for no gain. Upstream <c>daqifi-desktop</c> does not clear here either.
    /// A row that the new scan then does not find leaves the list, see <see cref="AgeKeptRows{T}"/>.
    /// </remarks>
    internal void ResumeSerialDiscoveryKeepingDiscoveredDevices() =>
        StartSerialFinder(clearDiscoveredDevices: false);

    private void StartSerialFinder(bool clearDiscoveredDevices)
    {
        if (!CanStart(_serialScan)) { return; }

        // As in StartWiFiFinder. The case that bites here is the resume after a firmware flash: the
        // board can come back under a different port name, and the old row would stay next to the new
        // one, with a port that no longer exists and the old firmware version (issue #621).
        InvokeOnUiThread(() =>
        {
            SerialDiscoveryError = null;
            SerialPortBusyHint = null;
            SerialScanFoundNothing = false;
            if (clearDiscoveredDevices)
            {
                AvailableSerialDevices.Clear();
                AfterDeviceListsChanged();
            }

            KeepRows(_keptSerialRows, AvailableSerialDevices);
        });

        _serialScan.Start(_createSerialFinder(), _serialScanInterval, _serialPassTimeout);
    }

    /// <summary>Starts to count the missed passes of the rows that are listed when a scan starts.</summary>
    private static void KeepRows<T>(Dictionary<T, int> kept, IEnumerable<T> listed)
        where T : class
    {
        kept.Clear();
        foreach (var row in listed) { kept[row] = 0; }
    }

    /// <summary>
    /// After a completed pass: takes a kept row out of the list when <see cref="KeptRowMissThreshold"/>
    /// passes in a row did not find its board. Without this, a board that was unplugged before a failed
    /// connect stayed listed and picked until the dialog closed.
    /// </summary>
    /// <param name="isPresent">Whether the board is known to be there although the pass did not find it.</param>
    private void AgeKeptRows<T>(
        DiscoveryScan scan,
        Dictionary<T, int> kept,
        ObservableCollection<T> listed,
        ObservableCollection<T> selected,
        Func<T, bool> isPresent)
        where T : class
    {
        var finder = scan.Finder;
        InvokeOnUiThread(() =>
        {
            if (!scan.IsCurrent(finder)) { return; }

            foreach (var row in kept.Keys.ToList())
            {
                kept[row] = isPresent(row) ? 0 : kept[row] + 1;
                if (kept[row] < KeptRowMissThreshold) { continue; }

                kept.Remove(row);
                listed.Remove(row);
                // Not AfterDeviceListsChanged: a move to the USB tab would hide why the connect failed.
                KeepSelectionInList(listed, selected);
            }
        });
    }

    /// <summary>
    /// Replaces the guess under Manual USB with the permission text when a scan after the failed
    /// connect reports that this user may not open the port. The port can appear between two scans, so
    /// at the connect no scan has its reason yet (#1240). A newer message stays.
    /// </summary>
    private void ExplainManualDenial(IReadOnlyList<BusySerialPort> busyPorts)
    {
        var denied = busyPorts.Where(port => port.Reason == BusySerialPortReason.AccessDenied).ToList();
        if (denied.Count == 0) { return; }

        InvokeOnUiThread(() =>
        {
            if (_unexplainedManualDenial is not { } denial || denied.All(port => port.PortName != denial.PortName)) { return; }

            _unexplainedManualDenial = null;
            if (ManualPortError == denial.ShownError)
            {
                ManualPortError = CouldNotConnectTo(denial.PortName) + SerialPortPermission.Describe(denial.PortName);
            }
        });
    }

    private static string CouldNotConnectTo(string portName) => $"Could not connect to '{portName}'. ";

    /// <summary>
    /// After a completed serial pass: with no device listed, names the program that has a port open
    /// that the pass did not probe, if one does (#885). On Windows the holders are not known, so it
    /// names the port and, when one is open, another DAQiFi window (#1145). With no busy-port hint,
    /// it shows the general help instead (#1118). With a device listed, clears both, and names on
    /// each listed row the program that opened its port after the search found it (#902). The
    /// holders come from the pass report: Core looks them up before it would open a port. On Linux a
    /// busy port that this user may not open gets a permission hint instead (#1240).
    /// </summary>
    private void UpdateSerialPortBusyHint(DiscoveryPassReport report)
    {
        var busyPorts = _busyPortsOf(report);
        _lastBusySerialPorts = busyPorts;
        ExplainManualDenial(busyPorts);
        // A pass does not find a board whose port is open, in this app or in another program. As in
        // Core, that is no miss.
        AgeKeptRows(_serialScan, _keptSerialRows, AvailableSerialDevices, SelectedSerialDevices, row =>
            busyPorts.Any(port => string.Equals(port.PortName, row.PortName, StringComparison.OrdinalIgnoreCase)));
        var ownProcessId = Environment.ProcessId;
        var ownProcessName = SerialPortHolderCheck.OwnProcessName;

        if (report.LiveDeviceCount == 0)
        {
            // Here on the scan thread, not in the marshal below: it lists the processes of the machine.
            var anotherWindowIsOpen = busyPorts.Any(port => port.Holders.Count == 0) && _isAnotherWindowOpen();
            InvokeOnUiThread(() =>
            {
                var hint = SerialPortHolderCheck.DescribeBusyPorts(
                    busyPorts, ownProcessId, _connectedSerialPorts(), ownProcessName, anotherWindowIsOpen);
                SerialPortBusyHint = hint;
                SerialScanFoundNothing = hint is null;
            });
            return;
        }

        InvokeOnUiThread(() =>
        {
            SerialPortBusyHint = null;
            SerialScanFoundNothing = false;
            foreach (var row in AvailableSerialDevices)
            {
                row.PortBusyHint = SerialPortHolderCheck.DescribeListedPortHolders(
                    row.PortName, busyPorts, ownProcessId, ownProcessName);
            }
        });
    }

    #endregion

    #region Commands

    public IAsyncRelayCommand ConnectCommand { get; }
    public IAsyncRelayCommand ConnectSerialCommand { get; }
    public IAsyncRelayCommand ConnectManualSerialCommand { get; }
    public IAsyncRelayCommand ConnectManualWifiCommand { get; }

    /// <summary>
    /// True while any of the dialog's commands is running: one of the four connects, or Open Firmware
    /// from the moment it starts draining discovery until the firmware dialog it opens has closed.
    /// The dialog does not close on Escape then. A connect's result has to land somewhere the user
    /// can see it, and Open Firmware still has to show its dialog over this window once the drain is
    /// done — with this window gone, there is no owner to show it on (PR #721 review).
    /// </summary>
    public bool IsCommandRunning =>
        ConnectCommand.IsRunning
        || ConnectSerialCommand.IsRunning
        || ConnectManualSerialCommand.IsRunning
        || ConnectManualWifiCommand.IsRunning
        || ConnectHidCommand.IsRunning;

    private async Task ConnectAsync(object? selectedItems)
    {
        var selectedDevices = ToStreamingDevices(selectedItems);
        if (selectedDevices.Count == 0) { return; }

        WiFiConnectError = null;
        // Shown from here, not from the connect: the drain below can take a whole 3 s WiFi pass.
        using var connecting = BeginConnecting(DeviceLabels.ForDiscovery(selectedDevices[0]));

        // Awaited, unlike the fire-and-forget stop this replaced: the WiFi scan holds a UDP socket the
        // connect is about to use, and Core's ordered stop is what makes "stopped" mean "released".
        await StopWiFiDiscoveryAsync();

        // Each device's own result, as ConnectSerialAsync reads it. Without this the dialog closed on
        // every failure and the device simply never appeared, with nothing on screen to say why (#1131).
        var declined = false;
        foreach (var device in selectedDevices)
        {
            connecting.Show(DeviceLabels.ForDiscovery(device));
            var result = await _connectDevice(device);
            if (result.IsConnected)
            {
                // Out of the selection, so a retry after a later device fails does not connect this
                // one again and meet the duplicate-device prompt (PR #1139 review).
                if (device is DaqifiStreamingDevice wifiDevice) { SelectedWiFiDevices.Remove(wifiDevice); }
                continue;
            }

            if (result.WasCancelledByUser)
            {
                // The user left this device out. The others were selected too.
                declined = true;
                continue;
            }

            WiFiConnectError = WiFiConnectErrorFor(result.Device);

            // Restart the discovery drained above, and keep the list: the device that failed is the
            // one the user is most likely to try again.
            ResumeWiFiDiscoveryKeepingDiscoveredDevices();
            return;
        }

        // Nothing failed, so say nothing. But stay open: the user does not have each device that was selected.
        if (declined) { ResumeWiFiDiscoveryKeepingDiscoveredDevices(); }
        else { RaiseCloseRequested(); }
    }

    /// <summary>
    /// The WiFi list's failed-connect message (#1131). A board takes one TCP client at a time, so a
    /// phone or another computer that holds it is the likely cause when it is listed but refuses.
    /// A board that accepted the connection and then did not answer gets the off-and-on step
    /// instead (#1262): no other app and no network check brings it back. A board that accepted and
    /// closed at once has another app on it, or stopped answering: both steps, in that order.
    /// A board that did not confirm the serial number of the row can be a different one (#1190).
    /// The name is the row's title, as for <see cref="SerialConnectError"/>.
    /// </summary>
    internal static string WiFiConnectErrorFor(IStreamingDevice device) =>
        $"Could not connect to '{DeviceLabels.ForDiscovery(device)}'. " + (WiFiAcceptedErrorFor(device) ??
            "The device accepts one connection at a time, so close any other app (on a phone or " +
            "another computer) that is connected to it. Also make sure that the device is on and " +
            "on the same network as this computer. Then click Connect again.");

    /// <summary>
    /// The steps for a WiFi connect that the board accepted and then failed (#1262), or null when
    /// the board did not accept it.
    /// </summary>
    private static string? WiFiAcceptedErrorFor(IStreamingDevice device) =>
        device is AbstractStreamingDevice { LastConnectError: BoardNotTakenException notTaken } ? notTaken.Message
        : device is DaqifiStreamingDevice { LastConnectError: WifiIdentityException identity }
            ? $"{identity.Message} Wait until the search finds your device again, and then click Connect."
        : WifiNoAnswer.IsConnectFailure(device) ? $"{WifiNoAnswer.Problem} {WifiNoAnswer.Recovery}"
        : WifiNoAnswer.ClosedAtOnce(device) ? $"The device accepts one connection at a time. {WifiNoAnswer.ClosedRecovery}"
        : device is DaqifiStreamingDevice wifi && WifiNoAnswer.AnsweredProblem(wifi.LastConnectError) is { } problem
            ? $"{problem} {WifiNoAnswer.AnsweredRecovery}"
        : null;

    /// <summary>Shows "Connecting to <paramref name="target"/>…" until the returned notice is disposed (#1134).</summary>
    private ConnectingNotice BeginConnecting(string target)
    {
        var notice = new ConnectingNotice(this);
        _connectingNotices.Add(notice);
        notice.Show(target);
        return notice;
    }

    private void ShowLatestConnectingNotice() =>
        ConnectingText = _connectingNotices.Count == 0 ? null : _connectingNotices[^1].Text;

    /// <summary>
    /// One running connect's entry in <see cref="ConnectingText"/>. A notice per connect, not one
    /// shared flag, so the end of one connect does not clear the text while another still runs.
    /// </summary>
    private sealed class ConnectingNotice(ConnectionDialogViewModel owner) : IDisposable
    {
        public string? Text { get; private set; }

        /// <summary>Names the device the connect moved on to (a multi-select list connects in turn).</summary>
        public void Show(string target)
        {
            Text = $"Connecting to {target}…";
            owner.ShowLatestConnectingNotice();
        }

        public void Dispose()
        {
            owner._connectingNotices.Remove(this);
            owner.ShowLatestConnectingNotice();
        }
    }

    private async Task ConnectSerialAsync(object? selectedItems)
    {
        var selectedDevices = ToStreamingDevices(selectedItems);
        if (selectedDevices.Count == 0) { return; }

        SerialConnectError = null;
        using var connecting = BeginConnecting(DeviceLabels.ForDiscovery(selectedDevices[0]));

        await StopSerialDiscoveryAsync();

        // Act on each device's OWN result, per device. A discovered device can fail here (e.g. one
        // left streaming over WiFi returns a SCPI error when told to switch to USB), and without
        // this check the dialog closes silently with no feedback at all — the device simply never
        // appears in the device list.
        var declined = false;
        foreach (var device in selectedDevices)
        {
            connecting.Show(DeviceLabels.ForDiscovery(device));
            var result = await _connectDevice(device);
            if (result.IsConnected)
            {
                // Out of the selection, for the same reason as in ConnectAsync.
                if (device is SerialStreamingDevice serialDevice) { SelectedSerialDevices.Remove(serialDevice); }
                continue;
            }

            if (result.WasCancelledByUser)
            {
                // The user left this device out, as in ConnectAsync.
                declined = true;
                continue;
            }

            // Named off the result, not off the loop variable: the message and the outcome it
            // describes then cannot come from two different devices, whatever else is in flight.
            // The name is the row's title (DeviceLabels.ForDiscovery, issue #816), so the error names
            // the device the way the list the user just clicked does.
            SerialConnectError =
                $"Could not connect to '{DeviceLabels.ForDiscovery(result.Device)}'. " +
                DescribeSerialConnectFailure(
                    result.Device, "The device may be in use by another application or not responding.");
            // Resume the discovery this method drained above, so the dialog is not left with a
            // frozen list after a failed attempt, and deliberately WITHOUT clearing the list: the
            // device that just failed is the one the user is most likely to retry, and blanking the
            // list back to "Scanning…" would make them wait for it to be rediscovered first.
            // Upstream does not clear here either.
            ResumeSerialDiscoveryKeepingDiscoveredDevices();
            return;
        }

        if (declined) { ResumeSerialDiscoveryKeepingDiscoveredDevices(); }
        else { RaiseCloseRequested(); }
    }

    private async Task ConnectManualSerialAsync()
    {
        ManualPortError = null;

        if (string.IsNullOrWhiteSpace(ManualPortName))
        {
            ManualPortError = EmptyPortMessageFor(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());
            return;
        }

        var portName = ManualPortName.Trim();
        using var connecting = BeginConnecting(portName);

        // Port enumeration reads the registry; keep it off the UI thread per the
        // app's async/UI-responsiveness standards (this runs before the first await).
        var foundName = await Task.Run(() => FindPortName(portName, _isPortAvailable, OperatingSystem.IsWindows()));
        if (foundName is null)
        {
            // Avoid the FileNotFoundException round-trip from SerialPort.Open by
            // pre-checking against the system's enumerated ports. Surface a friendly
            // message in the dialog instead of silently closing.
            ManualPortError = PortNotAvailableMessageFor(portName, OperatingSystem.IsWindows());
            Common.Loggers.AppLogger.Instance.Warning(
                $"Manual serial connect rejected: port '{portName}' is not present on the system.");
            return;
        }

        // The box stays editable during the search, so a newer entry stays.
        if (foundName != portName && ManualPortName?.Trim() == portName) { ManualPortName = foundName; }
        portName = foundName;

        // Drain serial discovery before opening the port — same exclusive-access guarantee the
        // discovered-device path (ConnectSerialAsync) already takes. The continuous SerialDeviceFinder
        // loop opens/probes every DAQiFi-VID/PID COM port each cycle (and a probe on a port that never
        // answers the identify sits there holding the handle), so without this the app races ITSELF for
        // the port and the open fails "in use by another process". This is the common path for a device
        // stranded in transparent mode: it isn't auto-discovered, so the user connects to it by port
        // here while discovery is still hammering it.
        ManualSerialDevice = new SerialStreamingDevice(portName);
        await StopSerialDiscoveryAsync();

        var result = await _connectDevice(ManualSerialDevice);

        // Post-connect check covers failures the pre-flight enumeration cannot catch — most notably
        // "port exists but is held by another process", which SerialStreamingDevice.Connect
        // classifies as a Warning (no Sentry capture). Without this, the dialog would close silently
        // and the user would have no idea the connection failed.
        if (!result.IsConnected)
        {
            if (!result.WasCancelledByUser)
            {
                ManualPortError =
                    CouldNotConnectTo(portName) +
                    DescribeSerialConnectFailure(
                        result.Device,
                        "The port may be in use by another application or the device is not responding.");

                // Set before the scan starts again below, so that its first pass can explain it.
                _unexplainedManualDenial =
                    (result.Device as AbstractStreamingDevice)?.LastConnectError
                        is SerialPortConnectException { Reason: SerialPortConnectFailure.AccessDenied }
                        ? (portName, ManualPortError)
                        : null;
            }

            // Restart discovery so the dialog keeps finding devices after a failed manual attempt.
            // Keeps the discovered list, for the same retry reason as the USB tab's failure path.
            ResumeSerialDiscoveryKeepingDiscoveredDevices();
            return;
        }

        // Only a port that connected is worth offering next time.
        _manualConnectionMemory.RememberPortName(portName);
        RaiseCloseRequested();
    }

    /// <summary>
    /// The reason a USB connect failed, for the dialog: the names of the programs that have the port
    /// open when the connect found them (#885), otherwise <paramref name="guess"/>.
    /// </summary>
    // WPF divergence: upstream shows only the guess.
    private string DescribeSerialConnectFailure(IStreamingDevice device, string guess) =>
        DescribeSerialConnectFailure((device as AbstractStreamingDevice)?.LastConnectError, guess, _lastBusySerialPorts);

    /// <summary>
    /// The decision behind <see cref="DescribeSerialConnectFailure(IStreamingDevice, string)"/>. On
    /// Linux, Core reports <see cref="SerialPortConnectFailure.AccessDenied"/> both for a port that
    /// this user may not open and for a port that another program holds for exclusive use. Core's
    /// discovery tells the two apart (<see cref="BusySerialPort.Reason"/>), so the permission text
    /// shows only when <paramref name="busyPorts"/> confirms the cause (#1240).
    /// </summary>
    internal static string DescribeSerialConnectFailure(
        Exception? error, string guess, IReadOnlyList<BusySerialPort> busyPorts) => error switch
    {
        SerialPortInUseException inUse => inUse.Message,
        BoardNotTakenException notTaken => notTaken.Message,
        SerialPortConnectException { Reason: SerialPortConnectFailure.AccessDenied } denied
            when busyPorts.Any(port => port.PortName == denied.PortName && port.Reason == BusySerialPortReason.AccessDenied)
            => SerialPortPermission.Describe(denied.PortName),
        _ => guess,
    };

    /// <summary>
    /// The full name of the port that the user typed, or null when there is no such port. Linux and
    /// macOS name a port <c>/dev/ttyACM0</c>, but <c>dmesg</c> and most guides say <c>ttyACM0</c> (#1317).
    /// </summary>
    internal static string? FindPortName(string typedName, Func<string, bool> isPortAvailable, bool isWindows)
    {
        if (isPortAvailable(typedName)) { return typedName; }

        var fullName = "/dev/" + typedName;
        return !isWindows && !typedName.Contains('/') && isPortAvailable(fullName) ? fullName : null;
    }

    private static bool IsPortAvailable(string portName)
    {
        try
        {
            return SerialStreamTransport.GetAvailablePortNames()
                .Any(p => string.Equals(p, portName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            // If port enumeration itself fails, fall back to the connect attempt rather
            // than blocking the user — Connect() will surface its own error path.
            Common.Loggers.AppLogger.Instance.Warning(ex,
                "Failed to enumerate serial ports during manual-connect validation.");
            return true;
        }
    }

    private async Task ConnectManualWifiAsync()
    {
        ManualWifiError = null;

        if (string.IsNullOrWhiteSpace(ManualIpAddress))
        {
            ManualWifiError = "Enter the IP address of the device.";
            return;
        }

        var endpointInput = ManualIpAddress.Trim();
        // From here, not from the connect: a host name can take seconds to resolve.
        using var connecting = BeginConnecting(endpointInput);

        // Name resolution and the TCP data port belong to the device wrapper, not to a dialog: it
        // asks for a device for whatever the user typed and gets one or does not. The wrapper also
        // drives the connection through Core's DaqifiDeviceFactory, so nothing here has to
        // fabricate a discovery-shaped IDeviceInfo (issue #620).
        DaqifiStreamingDevice? device;
        try
        {
            device = await DaqifiStreamingDevice.CreateForManualEndpointAsync(
                endpointInput, "Manual IP Device");
        }
        catch (ArgumentException ex)
        {
            ManualWifiError = "Enter a valid host name or IP address. For IPv4, use four numbers " +
                "from 0 to 255 with no leading zeros.";
            Common.Loggers.AppLogger.Instance.Warning(ex,
                $"Manual WiFi connection requires a valid IP address or host name. " +
                $"Received '{ManualIpAddress}'");
            return;
        }
        catch (Exception ex)
        {
            Common.Loggers.AppLogger.Instance.Error(
                ex,
                $"Unexpected error while resolving manual WiFi endpoint '{ManualIpAddress}'.");
            throw;
        }

        if (device == null)
        {
            // CreateForManualEndpointAsync has already logged why, with the socket detail where
            // there was one; logging again here would double every failed lookup in the timeline.
            ManualWifiError = $"Could not resolve '{endpointInput}'. Check the address and try again.";
            return;
        }

        var result = await _connectDevice(device);

        // Post-connect check mirrors the manual-serial path: an unreachable device (connect
        // timeout — issue #517) must keep the dialog open with an inline message instead of
        // closing silently.
        if (!result.IsConnected)
        {
            if (!result.WasCancelledByUser)
            {
                ManualWifiError = $"Could not connect to '{endpointInput}'. " +
                    (WiFiAcceptedErrorFor(result.Device) ??
                     "Verify the device is powered on and reachable on this network.");
            }

            return;
        }

        // Only an address that connected is worth offering next time.
        _manualConnectionMemory.RememberIpAddress(endpointInput);
        RaiseCloseRequested();
    }

    private static List<IStreamingDevice> ToStreamingDevices(object? selectedItems)
    {
        if (selectedItems is not IEnumerable enumerable) { return []; }
        return enumerable.Cast<IStreamingDevice>().ToList();
    }

    /// <summary>The <c>CanExecute</c> of the list Connect commands and Open Firmware: a device was handed over.</summary>
    private static bool HasAnyDevice(object? selectedItems) =>
        selectedItems is IEnumerable enumerable && enumerable.Cast<object>().Any();

    /// <summary>
    /// Runs after the dialog itself adds, removes or clears discovered devices (issue #772): a device
    /// that left a list leaves its selection, a list of exactly one device has that device picked so
    /// one click on Connect connects it, and a USB find with nothing on WiFi moves the dialog to the
    /// USB tab if it is still on the WiFi tab it opened on.
    /// </summary>
    /// <remarks>
    /// Called after the change rather than from the lists' <c>CollectionChanged</c>. The bound
    /// <c>ListBox</c> subscribes to the same event after this view model does, so picking a row from
    /// inside it would select an item its selection model has not been told about yet.
    /// </remarks>
    private void AfterDeviceListsChanged()
    {
        KeepSelectionInList(AvailableWiFiDevices, SelectedWiFiDevices);
        KeepSelectionInList(AvailableSerialDevices, SelectedSerialDevices);

        if (!_leftWiFiTab
            && SelectedTabIndex == WiFiTabIndex
            && AvailableSerialDevices.Count > 0
            && AvailableWiFiDevices.Count == 0)
        {
            SelectedTabIndex = UsbTabIndex;
        }
    }

    private static void KeepSelectionInList<T>(IReadOnlyList<T> available, ObservableCollection<T> selected)
        where T : class
    {
        for (var i = selected.Count - 1; i >= 0; i--)
        {
            var item = selected[i];
            if (!available.Any(device => ReferenceEquals(device, item))) { selected.RemoveAt(i); }
        }

        if (available.Count == 1 && selected.Count == 0) { selected.Add(available[0]); }
    }

    private void RaiseCloseRequested()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    // Disabled until a bootloader is picked, like the list Connect commands (issue #802).
    [RelayCommand(CanExecute = nameof(HasAnyDevice))]
    private async Task ConnectHid(object? selectedItems)
    {
        if (selectedItems is not IEnumerable enumerable) { return; }

        var bootloader = enumerable.Cast<HeldBootloader>().FirstOrDefault();
        if (bootloader == null) { return; }

        await RunWithHidFlashQuiescedAsync(() =>
        {
            var firmwareDialogViewModel = new FirmwareDialogViewModel(bootloader.DisplayName, bootloader.DevicePath);
            return _dialogService.ShowDialogAsync<FirmwareDialog>(this, firmwareDialogViewModel);
        });
    }

    /// <summary>
    /// Runs the (modal) HID firmware dialog with WiFi + serial discovery quiesced for the whole window,
    /// then restores discovery.
    /// </summary>
    /// <param name="showFirmwareDialogAsync">
    /// Shows the modal firmware dialog; the returned task completes once it has closed. Upstream takes a
    /// plain <c>Action</c> because WPF's <c>ShowDialog</c> blocks — Avalonia's dialogs are async-only, so
    /// the same "run this while quiesced" contract needs a <see cref="Func{Task}"/> here.
    /// </param>
    private async Task RunWithHidFlashQuiescedAsync(Func<Task> showFirmwareDialogAsync)
    {
        // Pause WiFi + serial discovery while the firmware dialog is open: their per-cycle bus probing
        // (serial opens/probes every COM port; WiFi UDP-broadcasts) can starve the bootloader's HID I/O
        // mid-flash. HID discovery and the per-device holds belong to the app-global watcher — it pauses
        // HID discovery and releases the target's hold itself when the flash starts
        // (FirmwareDialogViewModel → BootloaderWatcher.PrepareFlashAsync), while every OTHER held
        // bootloader stays wedge-proof. Awaiting the drains matters: cancel/dispose does NOT abort an
        // in-flight DiscoverAsync cycle, so a still-running probe could otherwise hold a handle when the
        // flasher fires.
        //
        // The flag goes up BEFORE the drains: a coordinator auto-update of a different device can finish
        // while we are awaiting them, and its FirmwareUpdateInProgressChanged handler would otherwise
        // restart the very discovery we are tearing down (issue #777).
        _hidFirmwareDialogOpen = true;
        try
        {
            await StopWiFiDiscoveryAsync();
            await StopSerialDiscoveryAsync();

            await showFirmwareDialogAsync();
        }
        finally
        {
            // Resume discovery once the flash dialog closes so the device list stays live. The watcher
            // keeps holding the bootloader (or drops it if the flash succeeded) on its own. If an
            // auto-update or a still-unwinding bootloader write is holding the bus, this restart is
            // refused and that operation's own release path retries it.
            _hidFirmwareDialogOpen = false;
            RestartDiscoveryAfterFirmwarePause();
        }
    }
    #endregion

    #region Core Device Discovery Event Handlers

    internal void HandleCoreWifiDeviceDiscovered(object? sender, DeviceDiscoveredEventArgs e)
    {
        try
        {
            Common.Loggers.AppLogger.Instance.AddBreadcrumb("discovery", $"WiFi device found: {e.DeviceInfo.Name}");
            var wifiDevice = new DaqifiStreamingDevice(e.DeviceInfo);
            HandleWifiDeviceFound(sender, wifiDevice);
        }
        catch (Exception ex)
        {
            Common.Loggers.AppLogger.Instance.Error(ex, "Error handling WiFi device discovery");
        }
    }

    private void HandleCoreSerialDeviceDiscovered(object? sender, DeviceDiscoveredEventArgs e)
    {
        try
        {
            Common.Loggers.AppLogger.Instance.AddBreadcrumb("discovery", $"Serial device found: {e.DeviceInfo.Name}");
            // sender is the finder that raised this (Core raises with `this`), and it is carried
            // through so the mutation can check it is still the current one — see below.
            AddSerialDeviceFromDiscovery(sender, e.DeviceInfo);
        }
        catch (Exception ex)
        {
            Common.Loggers.AppLogger.Instance.Error(ex, "Error handling Serial device discovery");
        }
    }

    /// <summary>
    /// A serial device has been absent for <see cref="ContinuousDiscoveryOptions.MissThreshold"/>
    /// consecutive passes, so drop its tile.
    /// </summary>
    /// <remarks>
    /// New behaviour, and the reason the live set is keyed by port name: the hand-rolled loop never
    /// removed anything, so a board unplugged with the dialog open kept its tile until the dialog was
    /// closed and reopened, and pressing Connect on it failed on a port that was no longer there.
    /// Core's busy-port rescue (issue #532) keeps a device the app itself holds from being reported
    /// lost, so this does not fire for the board the user just connected to.
    /// </remarks>
    private void HandleCoreSerialDeviceLost(object? sender, DeviceLostEventArgs e)
    {
        try
        {
            var portName = e.DeviceInfo.PortName?.Trim();
            if (string.IsNullOrWhiteSpace(portName)) { return; }

            InvokeOnUiThread(() =>
            {
                if (!_serialScan.IsCurrent(sender)) { return; }

                var listed = FindSerialDeviceByPortName(portName);
                if (listed == null) { return; }

                AvailableSerialDevices.Remove(listed);
                AfterDeviceListsChanged();
                Common.Loggers.AppLogger.Instance.Information(
                    $"Removed DAQiFi device on {portName}: no longer answering discovery.");
            });
        }
        catch (Exception ex)
        {
            Common.Loggers.AppLogger.Instance.Error(ex, "Error handling Serial device loss");
        }
    }

    /// <summary>The WiFi counterpart of <see cref="HandleCoreSerialDeviceLost"/>, keyed by <see cref="WifiDeviceKey"/>.</summary>
    private void HandleCoreWifiDeviceLost(object? sender, DeviceLostEventArgs e)
    {
        try
        {
            var key = WifiDeviceKey(e.DeviceInfo);
            if (key is null) { return; }

            InvokeOnUiThread(() =>
            {
                if (!_wifiScan.IsCurrent(sender)) { return; }

                var listed = AvailableWiFiDevices.FirstOrDefault(d => WifiDeviceKey(d) == key);
                if (listed == null) { return; }

                AvailableWiFiDevices.Remove(listed);
                AfterDeviceListsChanged();
            });
        }
        catch (Exception ex)
        {
            Common.Loggers.AppLogger.Instance.Error(ex, "Error handling WiFi device loss");
        }
    }

    /// <param name="finder">
    /// The finder that raised the discovery. Used to reject a retired finder's late callback — see
    /// the guard inside the marshalled action.
    /// </param>
    /// <param name="deviceInfo">What the finder found.</param>
    private void AddSerialDeviceFromDiscovery(object? finder, CoreDeviceInfo deviceInfo)
    {
        var portName = deviceInfo.PortName?.Trim();
        if (string.IsNullOrWhiteSpace(portName))
        {
            return;
        }

        InvokeOnUiThread(() =>
        {
            // Only the current finder may touch the list, and only here can that be checked: this
            // action can land behind the start that replaced the finder. A late find would then put a
            // pre-flash port back into the list that the start had just cleared. A rejected find costs
            // at most one pass, because the current finder reports a device that is really there.
            if (!_serialScan.IsCurrent(finder)) { return; }

            var existing = FindSerialDeviceByPortName(portName);
            if (existing == null)
            {
                var serialDevice = new SerialStreamingDevice(
                    portName,
                    deviceInfo.Name,
                    deviceInfo.SerialNumber,
                    deviceInfo.FirmwareVersion)
                {
                    LocationKey = deviceInfo.LocationKey,
                    // For the label the row shows (issue #816, daqifi-core#1092); the connect sets
                    // them again from Core.
                    DeviceType = deviceInfo.Type,
                    FriendlyName = deviceInfo.FriendlyName ?? string.Empty,
                };
                AvailableSerialDevices.Add(serialDevice);
                AfterDeviceListsChanged();
                Common.Loggers.AppLogger.Instance.Information(
                    $"Added DAQiFi device on {portName}: {serialDevice.Name} (S/N: {serialDevice.DeviceSerialNo})");
                return;
            }

            // Found by this scan, so from now on Core reports it when it goes.
            _keptSerialRows.Remove(existing);
            UpdateSerialDeviceMetadata(existing, portName, deviceInfo);
        });
    }

    private SerialStreamingDevice? FindSerialDeviceByPortName(string portName)
    {
        return AvailableSerialDevices.FirstOrDefault(d =>
            d.PortName.Equals(portName, StringComparison.OrdinalIgnoreCase));
    }

    private static void UpdateSerialDeviceMetadata(
        SerialStreamingDevice serialDevice,
        string portName,
        CoreDeviceInfo deviceInfo)
    {
        serialDevice.Name = !string.IsNullOrWhiteSpace(deviceInfo.Name)
            ? deviceInfo.Name
            : portName;
        serialDevice.DeviceSerialNo = deviceInfo.SerialNumber;
        serialDevice.DeviceVersion = deviceInfo.FirmwareVersion;
        serialDevice.DeviceType = deviceInfo.Type;
        // A report with no name means the owner cleared it, so the row drops it too.
        serialDevice.FriendlyName = deviceInfo.FriendlyName ?? string.Empty;

        // Only overwrite with a resolved value: a refresh pass that couldn't resolve a location
        // (deviceInfo.LocationKey null) must not erase a previously-captured one, or an auto-update
        // triggered afterward would lose its firmware-targeting key.
        if (!string.IsNullOrWhiteSpace(deviceInfo.LocationKey))
        {
            serialDevice.LocationKey = deviceInfo.LocationKey;
        }
    }

    private void InvokeOnUiThread(Action action) => UiThread.Invoke(action);

    #endregion

    #region Desktop Device Event Handlers

    // `object?`, not the upstream `object`: this is not an event handler and has no target
    // delegate — its one caller is HandleCoreWifiDeviceDiscovered, whose own `sender` comes from
    // Core's event and is declared nullable there. Promising more than that caller can supply was
    // CS8604 at the call site. The parameter is never read here, so widening it cannot change
    // behaviour, and NRT annotations are erased at runtime — the emitted signature is unchanged.
    private void HandleWifiDeviceFound(object? sender, IDevice device)
    {
        if (device is not DaqifiStreamingDevice wifiDevice)
        {
            return;
        }

        InvokeOnUiThread(() =>
        {
            // As in AddSerialDeviceFromDiscovery.
            if (!_wifiScan.IsCurrent(sender)) { return; }

            // Dedup by WifiDeviceKey. Core's ContinuousDeviceFinder keys its live set by it too, so it
            // raises this once per device rather than once per pass; the guard stays because the bound
            // list outlives a single scan — StartWiFiDiscovery's clear fires on scan recreate, not per
            // pass, so a device listed by the previous scan is still here when the next one finds it
            // again. (issue #621)
            var key = WifiDeviceKey(wifiDevice);
            var listed = AvailableWiFiDevices.FirstOrDefault(d => WifiDeviceKey(d) == key);
            if (listed == null)
            {
                AvailableWiFiDevices.Add(wifiDevice);
                AfterDeviceListsChanged();
                return;
            }

            // As in AddSerialDeviceFromDiscovery.
            _keptWiFiRows.Remove(listed);

            // The same board at another address or port, found by a scan that kept the list (the
            // retry after a failed connect, #1131). The row must take the new endpoint, or the
            // retry connects to the old one (PR #1139 review). The selection moves with it.
            if (listed.IpAddress == wifiDevice.IpAddress && listed.Port == wifiDevice.Port) return;
            var wasSelected = SelectedWiFiDevices.Remove(listed);
            AvailableWiFiDevices[AvailableWiFiDevices.IndexOf(listed)] = wifiDevice;
            if (wasSelected) { SelectedWiFiDevices.Add(wifiDevice); }
            AfterDeviceListsChanged();
        });
    }

    /// <summary>
    /// The key the WiFi tab lists a board by: its serial number, which a broadcast reply and an mDNS
    /// record both carry (issue #333). The MAC address for a reply with no serial number, then the
    /// address and port (an mDNS record whose TXT has no serial number has no MAC address either),
    /// and <c>null</c> when there is none of them.
    /// </summary>
    private static string? WifiDeviceKey(string? serialNumber, string? macAddress, string? endpoint) =>
        !string.IsNullOrWhiteSpace(serialNumber) ? "sn:" + serialNumber.Trim().ToUpperInvariant()
        : !string.IsNullOrWhiteSpace(macAddress) ? "mac:" + macAddress.Trim().ToLowerInvariant()
        : !string.IsNullOrWhiteSpace(endpoint) ? "ep:" + endpoint
        : null;

    private static string? WifiDeviceKey(CoreDeviceInfo device) =>
        WifiDeviceKey(device.SerialNumber, device.MacAddress, device.IpAddress is null ? null : $"{device.IpAddress}:{device.Port}");

    private static string? WifiDeviceKey(DaqifiStreamingDevice device) =>
        WifiDeviceKey(device.DeviceSerialNo, device.MacAddress, string.IsNullOrWhiteSpace(device.IpAddress) ? null : $"{device.IpAddress}:{device.Port}");

    public void Close()
    {
        // Guards against concurrent/double dispose when the window closes while
        // a connect command is still in flight (either path may call this).
        if (_closed) { return; }
        _closed = true;

        // Fire-and-forget: stop both scans and release their ports without blocking the window close.
        _ = StopWiFiDiscoveryAsync();
        _ = StopSerialDiscoveryAsync();

        _connectionManager.FirmwareUpdateInProgressChanged -= OnFirmwareUpdateInProgressChanged;

        // HID bootloader holds are owned by the app-global watcher and intentionally persist after the
        // dialog closes (so a sitting bootloader stays wedge-proof). Only unsubscribe this dialog from
        // the watcher's list.
        if (_watcher != null)
        {
            ((System.Collections.Specialized.INotifyCollectionChanged)_watcher.Bootloaders).CollectionChanged
                -= OnHidDevicesChanged;
            _watcher.FlashInProgressChanged -= OnBootloaderFlashInProgressChanged;
        }
    }

    internal Task StopSerialDiscoveryAsync() => _serialScan.StopAsync();

    internal Task StopWiFiDiscoveryAsync() => _wifiScan.StopAsync();

    /// <summary>
    /// The window for a dialog of this view model: the one that shows it, or else the main window.
    /// Null without a desktop.
    /// </summary>
    private Window? FindOwnerWindow() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.Windows.FirstOrDefault(w => w.DataContext == this) ?? desktop.MainWindow
            : null;

    /// <summary>Asks before a connect takes over a board that is in use. Cancel is the default answer.</summary>
    /// <remarks>
    /// The question is modal to the connect dialog, so no second connect can start behind it.
    /// </remarks>
    private Task<bool> AskToTakeOverAsync(TakeOverQuestion question, CancellationToken linkLost) =>
        TakeOverQuestion.AskOnUiThreadAsync(action => UiThread.Post(action), async () =>
        {
            if (linkLost.IsCancellationRequested || FindOwnerWindow() is not { } owner) { return false; }

            var dialog = new MessageDialog(
                question.Text, TakeOverQuestion.Title,
                MessageBoxButton.OKCancel, MessageBoxImage.Question, okLabel: "Take Over");
            await using var close = linkLost.Register(() => UiThread.Post(() =>
            {
                if (dialog.IsVisible) { dialog.Close(MessageBoxResult.Cancel); }
            }));
            return await dialog.ShowDialog<MessageBoxResult>(owner) == MessageBoxResult.OK;
        });

    /// <summary>
    /// Handles duplicate device detection by showing a dialog to the user
    /// </summary>
    // Async divergence: Avalonia ShowDialog is async-only; ConnectionManager awaits the
    // Task-returning handler (see DuplicateDeviceHandler dialect note there).
    private async Task<DuplicateDeviceAction> HandleDuplicateDevice(DuplicateDeviceCheckResult duplicateResult)
    {
        try
        {
            // Create dialog manually since we need access to the Result property
            var duplicateDialogViewModel = new DuplicateDeviceDialogViewModel(
                duplicateResult.ExistingDevice,
                duplicateResult.ExistingDeviceInterface,
                duplicateResult.NewDeviceInterface);

            var dialog = new DuplicateDeviceDialog();
            dialog.DataContext = duplicateDialogViewModel;
            
            if (FindOwnerWindow() is not { } ownerWindow)
            {
                return DuplicateDeviceAction.Cancel;
            }

            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var dialogResult = await dialog.ShowDialog<bool?>(ownerWindow);
            
            if (dialogResult == true)
            {
                return dialog.Result switch
                {
                    DuplicateDeviceDialog.DuplicateDeviceDialogResult.KeepExisting => DuplicateDeviceAction.KeepExisting,
                    DuplicateDeviceDialog.DuplicateDeviceDialogResult.SwitchToNew => DuplicateDeviceAction.SwitchToNew,
                    _ => DuplicateDeviceAction.Cancel
                };
            }

            return DuplicateDeviceAction.Cancel;
        }
        catch (Exception ex)
        {
            // Log error and default to cancel - this should rarely happen
            Daqifi.Desktop.Common.Loggers.AppLogger.Instance.Error(ex, "Failed to show duplicate device dialog");
            return DuplicateDeviceAction.Cancel;
        }
    }
    #endregion
}
