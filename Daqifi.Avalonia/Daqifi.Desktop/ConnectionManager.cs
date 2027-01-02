using Daqifi.Demo;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using System.Net;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Daqifi.Desktop.Helpers;
using CoreDeviceErrorEventArgs = Daqifi.Core.Device.DeviceErrorEventArgs;
using CoreSendFailedEventArgs = Daqifi.Core.Communication.Producers.MessageSendFailedEventArgs<string>;
using DeviceErrorSource = Daqifi.Core.Device.DeviceErrorSource;
using DeviceIdentity = Daqifi.Core.Device.DeviceIdentity;

namespace Daqifi.Desktop;

public partial class ConnectionManager : ObservableObject
{
    #region Constants
    /// <summary>
    /// Longest SCPI verb written to the log when a send fails. Real verbs are far shorter; the cap
    /// only exists so a malformed payload cannot turn one failure into a wall of log.
    /// </summary>
    private const int MAX_LOGGED_COMMAND_LENGTH = 64;
    #endregion

    #region Private Variables
    /// <summary>
    /// The logger's own view of what it is holding, and how one entry is released. Null in the
    /// singleton, which resolves <see cref="LoggingManager"/> lazily through
    /// <see cref="SubscribedChannels"/> and <see cref="UnsubscribeChannel"/>; set by the test
    /// constructor.
    /// </summary>
    /// <remarks>
    /// The indirection exists because <see cref="LoggingManager"/> is itself a singleton whose
    /// constructor resolves an EF Core context factory out of <c>App.ServiceProvider</c> — i.e. it
    /// cannot be constructed at all without a running Avalonia application. Teardown is the one
    /// behaviour on this class worth pinning with a test, so it gets the seams that make that
    /// possible, and production keeps the direct singleton calls it always had.
    /// </remarks>
    private readonly Func<IReadOnlyList<IChannel>>? _subscribedChannels;

    /// <inheritdoc cref="_subscribedChannels" />
    private readonly Action<IChannel>? _unsubscribeChannel;

    /// <summary>How the teardown of a device reaches the UI thread, which owns the device list.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    /// <summary>
    /// Where <see cref="Connect"/> reads the rate the user last chose (#770) and the name, scaling
    /// and colour of each input (#999). The singleton reads <see cref="DaqifiSettings.Instance"/>,
    /// resolved on the first connect because its constructor reads a file; the test constructor
    /// reads the settings it is given, or none.
    /// </summary>
    private readonly Func<DaqifiSettings?> _settings = static () => DaqifiSettings.Instance;

    /// <summary>
    /// How <see cref="Connect"/> gives a restored channel back to the logger. Null in the
    /// singleton, which calls <see cref="LoggingManager"/> (see <see cref="_subscribedChannels"/>
    /// for why that is indirect); set by the test constructor.
    /// </summary>
    private readonly Action<IChannel>? _subscribeChannel;

    /// <summary>
    /// The inputs the app had selected on each board when it was last used, by serial number
    /// (#878), also in an earlier run of the app. <see cref="Connect"/> turns them on again when the same board connects again, after
    /// the #165 clear, and an active profile is applied again after that (#829), so the profile
    /// wins. The phone shell keeps its set here too (#1200).
    /// </summary>
    internal ChannelSetMemory ChannelSets { get; }

    /// <summary>
    /// The device objects whose set <see cref="RememberChannelSet"/> has recorded since they last
    /// connected, by reference. Weak, so a device that is gone is not kept alive.
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IStreamingDevice, object> _channelSetRecorded = new();
    #endregion

    #region Properties
    /// <summary>
    /// The status of the most recent <see cref="Connect"/> call to reach a terminal state, as a
    /// bindable process-wide signal (it drives <see cref="ConnectionStatusString"/>, and mirrors
    /// the upstream WPF property this port corresponds to).
    /// </summary>
    /// <remarks>
    /// <b>Not a per-device result.</b> One field cannot answer "did <em>this</em> device connect?"
    /// once two connects can overlap — and they can, because the connection dialog leaves all of
    /// its Connect buttons live while one attempt is in flight. Callers must use the
    /// <see cref="ConnectionAttemptResult"/> that <see cref="Connect"/> returns, which is bound to
    /// the device that call was given. Reading this field after an await was issue #212.
    /// </remarks>
    [ObservableProperty]
    private DAQiFiConnectionStatus _connectionStatus = DAQiFiConnectionStatus.Disconnected;

    [ObservableProperty]
    private List<IStreamingDevice> _connectedDevices;

    [ObservableProperty]
    private bool _notifyConnection;

    public string ConnectionStatusString { get; set; } = "Disconnected";

    /// <summary>
    /// Why the most recent unexpected teardown happened, phrased for the user and naming the
    /// device — e.g. <c>"Nq1-0123 disconnected (connection lost)."</c>. Set immediately before
    /// <see cref="NotifyConnection"/> is raised, and cleared by the handler that shows it.
    /// </summary>
    /// <remarks>
    /// Empty means "no specific reason", and the notification falls back to its generic wording.
    /// Written and read on the UI thread only: every producer marshals through
    /// <see cref="UiThread"/> first, and the single consumer is
    /// <c>DaqifiViewModel</c>'s <c>NotifyConnection</c> handler.
    /// </remarks>
    public string LastDisconnectReason { get; set; } = string.Empty;

    /// <summary>
    /// The device the most recent unexpected teardown removed, so the notification can say what to
    /// do next and a USB device can be connected again when its cable comes back (issue #888). Set
    /// and cleared together with <see cref="LastDisconnectReason"/>, on the UI thread.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public IStreamingDevice? LastDroppedDevice { get; set; }

    /// <summary>
    /// Callback for handling duplicate device situations.
    /// Should return the user's choice on how to handle the duplicate.
    /// Null until the connection dialog installs one, which <see cref="Connect"/> handles by
    /// rejecting the duplicate outright.
    /// </summary>
    // Dialect divergence: Avalonia dialogs are async-only (no WPF ShowDialog nested message
    // pump), so the handler is Task-returning and Connect awaits it — same async-dialogs
    // dialect as IMessageBoxService.ShowAsync.
    public Func<DuplicateDeviceCheckResult, Task<DuplicateDeviceAction>>? DuplicateDeviceHandler { get; set; }

    /// <summary>
    /// Tracks the device currently undergoing firmware update. Non-null for the whole update (PIC32 +
    /// WiFi + the post-flash serial reconnect), so it doubles as the app-global "firmware update in
    /// progress" gate: while it is set, the connection dialog suspends its serial/WiFi discovery and
    /// <see cref="Connect"/> refuses USB connects, so nothing races Core's post-flash reconnect for the
    /// COM port (issue #738). Changing it raises <see cref="FirmwareUpdateInProgressChanged"/> so an
    /// already-open connection dialog can react immediately.
    /// </summary>
    public IStreamingDevice? DeviceBeingUpdated
    {
        get => _deviceBeingUpdated;
        set
        {
            if (ReferenceEquals(_deviceBeingUpdated, value)) { return; }

            var previous = _deviceBeingUpdated;
            var wasInProgress = _deviceBeingUpdated != null;
            _deviceBeingUpdated = value;

            // Only raise when the in-progress state actually flips (set from null / cleared to null),
            // not on a device-to-device change (which never happens today, but keeps the signal clean).
            if (wasInProgress != (value != null))
            {
                FirmwareUpdateInProgressChanged?.Invoke(this, EventArgs.Empty);
            }

            // When the update ends, reconcile the device whose teardown we suppressed during the flash.
            // On a successful flash Core reconnected it (IsConnected == true) and it only needs its
            // selected channels again; but on a failed reconnect (e.g. a JumpingToApplication timeout) it is still in ConnectedDevices with
            // a dead transport, so without this it would show as connected forever and block a clean
            // reconnect. Tear it down now, matching the normal disconnect path (issue #738 follow-up).
            if (previous != null && value == null)
            {
                ReconcileDeviceAfterUpdate(previous);
            }
        }
    }

    private IStreamingDevice? _deviceBeingUpdated;

    /// <summary>
    /// After a firmware update ends, tears down the just-updated device iff Core's post-flash reconnect
    /// left it disconnected. A successful update reconnects the device, which then only gets its
    /// selected channels back (<see cref="TurnOnSelectedChannelsAgain"/>); a failed one leaves
    /// a stale entry the desktop's teardown paths deliberately skipped during the flash, so reconcile it
    /// exactly as a normal disconnect would (unsubscribe channels, Disconnect). Teardown ONLY — see the
    /// note below on why the port does not raise the generic disconnect alarm here.
    /// </summary>
    private void ReconcileDeviceAfterUpdate(IStreamingDevice device)
    {
        // WPF divergence: upstream also shows a disconnect message here. The port does not: the
        // firmware coordinator has already shown the result of the update, and a second dialog could
        // contradict it.
        //
        // Always posted, also from the UI thread, and not RunOrPost as in OnDeviceConnectionLost. The
        // caller clears DeviceBeingUpdated in the finally block of the update. A disconnect in there
        // would run before the update has cleaned up, and an exception from it would stop the cleanup.
        UiThread.Post(() =>
        {
            // Post is deferred, so a NEW firmware update for this device may have started between the
            // clear that queued this and now (rapid consecutive updates). If so, defer to that update
            // rather than tearing down a device that is being flashed again — the same #738 invariant
            // the ConnectionLost teardown (OnDeviceConnectionLost) guards. Also nothing to do if it
            // was already removed by another path.
            if (IsDeviceBeingUpdated(device) || !ConnectedDevices.Contains(device))
            {
                return;
            }

            if (device.IsConnected)
            {
                foreach (var pin in device.DataChannels.OfType<DigitalChannel>())
                {
                    pin.ShowPinStateAfterRestart();
                }

                TurnOnSelectedChannelsAgain(device);
                return;
            }

            // Before the release below, which empties the logger's set for this device (#878).
            RememberChannelSet(device);

            foreach (var channel in device.DataChannels)
            {
                UnsubscribeChannel(channel);
            }

            Disconnect(device);
        });
    }

    /// <summary>
    /// Turns on again, on the board, the channels the logger holds for <paramref name="device"/>. The
    /// firmware starts with every channel off, and an update restarts the board behind the same device
    /// object, so no connect restores the selection. Without this a digital channel still showed as
    /// on but gave no data, and START with only the old selection was refused by the board.
    /// </summary>
    /// <remarks>
    /// Harmless for a board that did not restart: it gets the set it already has. Best effort: a
    /// failure is logged, and the user can still pick channels by hand. The guard on the app services
    /// is the one in <see cref="RestoreChannelSet"/>.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    private void TurnOnSelectedChannelsAgain(IStreamingDevice device)
    {
        if (_subscribedChannels == null && App.ServiceProvider is null) { return; }

        try
        {
            var subscribed = SubscribedChannels();
            var channels = device.DataChannels.Where(subscribed.Contains).ToList();
            if (channels.Count == 0) { return; }

            device.AddChannels(channels);
            AppLogger.Instance.Information(
                $"Turned on {channels.Count} selected channel(s) of {device.LogName()} again after the firmware update.");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not turn on the selected channels of {device.LogName()} after the firmware update.");
        }
    }

    /// <summary>
    /// True while a firmware update is in progress (<see cref="DeviceBeingUpdated"/> is set). The
    /// connection dialog gates its discovery on this, and <see cref="Connect"/> refuses USB connects
    /// while it is true, so a user-initiated connect or a discovery probe cannot steal the COM port
    /// during Core's post-flash serial reconnect window (issue #738).
    /// </summary>
    public bool IsFirmwareUpdateInProgress => _deviceBeingUpdated != null;

    /// <summary>
    /// Raised when <see cref="IsFirmwareUpdateInProgress"/> flips. The connection dialog subscribes so a
    /// dialog that is already open when a flash starts stops its serial/WiFi discovery immediately (and
    /// resumes it when the flash ends) — the push half of the coordination; the pull half is the guards
    /// in the dialog's <c>Start*Discovery</c> and in <see cref="Connect"/>.
    /// </summary>
    public event EventHandler? FirmwareUpdateInProgressChanged;

    #endregion

    partial void OnConnectionStatusChanged(DAQiFiConnectionStatus value)
    {
        UpdateStatusString();
    }

    #region Singleton Constructor / Initalization
    private static readonly ConnectionManager instance = new();

    private ConnectionManager()
    {
        ConnectedDevices = new List<IStreamingDevice>();
        ChannelSets = new ChannelSetMemory(_settings);

        // Upstream constructed a WMI device watcher here to notice a USB unplug, and this port
        // later chose a watcher per platform (#90). Both are gone (#441): Core's serial transport
        // polls for its own port and reports a removal as DeviceState.Lost, which reaches
        // OnDeviceConnectionLost for every transport.
    }

    /// <summary>
    /// Test-only constructor: an isolated manager with its own <see cref="ConnectedDevices"/> list,
    /// and channel release routed somewhere a test can observe.
    /// </summary>
    /// <remarks>
    /// The singleton's teardown path calls <c>LoggingManager.Instance</c>, whose constructor needs a
    /// running Avalonia application. See <see cref="_unsubscribeChannel"/>. Nothing else differs: the
    /// teardown, the firmware-update carve-out, the subscription bookkeeping and the notification are
    /// all the production code.
    /// </remarks>
    internal ConnectionManager(
        Func<IReadOnlyList<IChannel>> subscribedChannels,
        Action<IChannel> unsubscribeChannel,
        DaqifiSettings? settings = null,
        Action<IChannel>? subscribeChannel = null)
    {
        ArgumentNullException.ThrowIfNull(subscribedChannels);
        ArgumentNullException.ThrowIfNull(unsubscribeChannel);

        ConnectedDevices = [];
        _subscribedChannels = subscribedChannels;
        _unsubscribeChannel = unsubscribeChannel;
        _settings = () => settings;
        ChannelSets = new ChannelSetMemory(_settings);
        _subscribeChannel = subscribeChannel ?? (_ => { });
    }

    public static ConnectionManager Instance => instance;

    /// <summary>
    /// Releases one channel of a device being torn down, so it stops counting as active and stops
    /// feeding the logger. Resolves <see cref="LoggingManager"/> lazily — see
    /// <see cref="_unsubscribeChannel"/> for why that indirection exists.
    /// </summary>
    private void UnsubscribeChannel(IChannel channel)
    {
        if (_unsubscribeChannel != null)
        {
            _unsubscribeChannel(channel);
            return;
        }

        LoggingManager.Instance.Unsubscribe(channel);
    }

    /// <summary>Gives a channel back to the logger. See <see cref="_subscribeChannel"/>.</summary>
    private void SubscribeChannel(IChannel channel)
    {
        if (_subscribeChannel != null)
        {
            _subscribeChannel(channel);
            return;
        }

        LoggingManager.Instance.Subscribe(channel);
    }

    /// <summary>
    /// Everything the logger is currently holding, as the immutable copy-on-write snapshot
    /// <see cref="LoggingManager.SubscribedChannels"/> publishes. See
    /// <see cref="_subscribedChannels"/> for why this is indirect.
    /// </summary>
    private IReadOnlyList<IChannel> SubscribedChannels() =>
        _subscribedChannels != null
            ? _subscribedChannels()
            : LoggingManager.Instance.SubscribedChannels;

    #endregion

    #region Names of the connected devices (issue #816)

    /// <summary>The devices whose names <see cref="NameDevicesApart"/> follows.</summary>
    private List<AbstractStreamingDevice> _namedDevices = [];

    /// <summary>Before the event, so that a view that now reads the devices gets the names they have together.</summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectedDevices)) { NameDevicesApart(); }
        base.OnPropertyChanged(e);
    }

    /// <summary>
    /// Gives each connected device the part of its serial that its label needs next to the others
    /// (<see cref="DeviceLabels.Together"/>): two devices can have one friendly name.
    /// </summary>
    private void NameDevicesApart()
    {
        var devices = ConnectedDevices.OfType<AbstractStreamingDevice>().ToList();
        foreach (var gone in _namedDevices.Except(devices)) { gone.PropertyChanged -= OnNamePartChanged; }
        foreach (var added in devices.Except(_namedDevices)) { added.PropertyChanged += OnNamePartChanged; }
        _namedDevices = devices;

        var alone = devices.Select(d => (Label: DeviceLabels.Alone(d), Serial: (string?)d.DeviceSerialNo)).ToList();
        foreach (var (device, label) in devices.Zip(DeviceLabels.TogetherInPieces(alone)))
        {
            device.LabelSuffix = label.Serial;
        }
    }

    private void OnNamePartChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IStreamingDevice.FriendlyName) or nameof(IStreamingDevice.DeviceSerialNo)
            or nameof(IStreamingDevice.DeviceType) or nameof(IStreamingDevice.DevicePartNumber))
        {
            UiThread.RunOrPost(NameDevicesApart);
        }
    }

    #endregion

    /// <summary>
    /// Connects <paramref name="device"/> and reports what happened to <em>that</em> device.
    /// </summary>
    /// <returns>
    /// A result naming the device this call was given and the terminal status it reached. Callers
    /// must branch on this rather than on <see cref="ConnectionStatus"/>, which any concurrent
    /// attempt overwrites (issue #212).
    /// </returns>
    // Signature divergence: upstream returns void/Task and leaves callers to read ConnectionStatus.
    // This port returns the attempt's own result, because its callers can overlap (issue #212).
    public async Task<ConnectionAttemptResult> Connect(IStreamingDevice device)
    {
        var status = await RunConnectAttempt(device);

        // Publishing the shared field is the LAST thing the attempt does, so the value a caller
        // gets back cannot be a different device's. The field itself is still a race between
        // overlapping attempts — it is one field — which is exactly why it is no longer the answer.
        ConnectionStatus = status;
        return new ConnectionAttemptResult(device, status);
    }

    /// <summary>
    /// The connect itself, returning its own terminal status instead of publishing it. Every exit
    /// is a <c>return</c>, so no path can leave the result to be inferred from shared state.
    /// </summary>
    private async Task<DAQiFiConnectionStatus> RunConnectAttempt(IStreamingDevice device)
    {
        IDisposable? startsHeld = null;
        try
        {
            // Never let a user-initiated USB connect (or a discovery-driven one) open the COM port
            // while a firmware update is running: the device being flashed re-enumerates its USB-CDC
            // port mid-update, and Core's own JumpingToApplication step reconnects it directly (not through
            // this method). A competing open here would steal the port out from under that reconnect
            // and strand the update in a JumpingToApplication timeout even though the flash succeeded — the
            // exact failure in issue #738. WiFi connects are unaffected (different device path).
            // Core's reconnect calls the Core device's Connect() directly, so this gate can't block it.
            if (IsFirmwareUpdateInProgress && device.ConnectionType == ConnectionType.Usb)
            {
                AppLogger.Instance.Warning(
                    $"Refusing to connect USB device {device.LogName()} while a firmware update is in progress " +
                    "(the device reconnects itself after the flash).");
                return DAQiFiConnectionStatus.Error;
            }

            // Progress, not a result: this is the one write that is meant to be seen mid-flight.
            ConnectionStatus = DAQiFiConnectionStatus.Connecting;

            // Check for duplicate device before connecting
            IStreamingDevice? replaced = null;
            var duplicate = CheckForDuplicateDevice(device);
            if (duplicate != null)
            {
                // No handler set (the state this class is in until the connection dialog installs
                // one): the duplicate is rejected without opening a second connection, and the user
                // still has the device they asked for.
                if (DuplicateDeviceHandler == null)
                {
                    return DAQiFiConnectionStatus.AlreadyConnected;
                }

                switch (await DuplicateDeviceHandler(duplicate))
                {
                    case DuplicateDeviceAction.KeepExisting:
                        return DAQiFiConnectionStatus.AlreadyConnected;
                    case DuplicateDeviceAction.Cancel:
                        return DAQiFiConnectionStatus.Disconnected;
                    case DuplicateDeviceAction.SwitchToNew:
                        // Disconnect refuses the device of a firmware update (issue #538). Keep it
                        // then, or the new connection would open beside the one the update uses.
                        if (IsDeviceBeingUpdated(duplicate.ExistingDevice))
                        {
                            AppLogger.Instance.Warning(
                                $"Keeping {duplicate.ExistingDevice.LogName()}: a firmware update is in progress on it.");
                            return DAQiFiConnectionStatus.AlreadyConnected;
                        }

                        // A switch would end the stream or the recording. The question does not offer it then, but a
                        // stream can start while the question is open. From here on none can start: the new connection
                        // stops any stream of the board while it initializes.
                        if (duplicate.ExistingDevice is AbstractStreamingDevice existing)
                        {
                            startsHeld = existing.TryHoldStarts();
                            if (startsHeld is null) { return DAQiFiConnectionStatus.AlreadyConnected; }
                        }

                        // A board takes USB and WiFi at the same time, so the old connection goes only when the new
                        // one is there (INV-CON-4). A link of the same kind takes one connection.
                        if (duplicate.ExistingDevice.ConnectionType != device.ConnectionType)
                        {
                            replaced = duplicate.ExistingDevice;
                        }
                        else
                        {
                            Disconnect(duplicate.ExistingDevice);
                        }

                        break;
                }
            }

            var isConnected = await Task.Run(() => device.Connect());
            if (!isConnected)
            {
                // A CANCEL in the question before a take-over is the user's choice, not an error.
                return device is AbstractStreamingDevice { WasTakeOverDeclined: true }
                    ? DAQiFiConnectionStatus.Disconnected
                    : DAQiFiConnectionStatus.Error;
            }

            // The old connection goes only when the new one holds and reports its loss (INV-CON-4). Another board
            // replaces nothing.
            if (replaced is not null && ConnectedTwinOf(device) == replaced)
            {
                SubscribeDeviceEvents(device);
                if (!device.IsConnected)
                {
                    AppLogger.Instance.Warning(
                        $"The new connection to {device.LogName()} was lost at once; keeping the one it was to replace.");
                    UnsubscribeDeviceEvents(device);
                    device.Disconnect();
                    return DAQiFiConnectionStatus.Error;
                }

                // A firmware update that began meanwhile keeps the old one, as a run does, and the check below then
                // ends the new one.
                if (!IsInUse(replaced)) { Disconnect(replaced); }
            }

            // Check again after connection (in case serial number wasn't available before connect)
            if (CheckForDuplicateDevice(device) != null)
            {
                // Disconnect the device we just connected since it's a duplicate
                UnsubscribeDeviceEvents(device);
                device.Disconnect();
                return DAQiFiConnectionStatus.AlreadyConnected;
            }

            // A transport that dies between device.Connect() returning and the loss handler going
            // live below is UNOBSERVABLE: there is no subscriber yet, and even with one the handler
            // would find the device not yet in ConnectedDevices and return. Subscribing earlier
            // therefore does not close this window — re-reading the device's own state does. Without
            // it, accepting a wrapper whose transport is already gone puts exactly the stale entry
            // into ConnectedDevices that this class now exists to remove, and reports it as a
            // successful connect. Release the transport Connect() opened rather than leaking its
            // handle for the process lifetime.
            if (!device.IsConnected)
            {
                AppLogger.Instance.Warning(
                    $"Device {device.LogName()} connected but its transport was already gone " +
                    "before it could be accepted; reporting the connect as failed.");
                device.Disconnect();
                return DAQiFiConnectionStatus.Error;
            }

            // Before the device is listed, so nothing shows the default rate first.
            ApplyRememberedStreamingFrequency(device, _settings());

            // Before the device is listed too, so an active profile that the listing applies
            // again (#829) comes after this and wins. The same device object can connect again,
            // so its next departure records again.
            _channelSetRecorded.Remove(device);
            RestoreChannelSet(device);
            RestoreChannelSettings(device, _settings());

            ConnectedDevices.Add(device);

            // Only now: these events bridge to the Core device, which does not exist until
            // device.Connect() above has created it, and the teardown handler must not fire for a
            // device that has not been accepted into ConnectedDevices yet.
            SubscribeDeviceEvents(device);

            // WPF divergence: upstream awaits Task.Delay(1000) here.
            // No fixed settle here (#617). Upstream waited 1 s at this point (daqifi-desktop
            // 550fd16e) so that the device's first status message could fill in the firmware
            // version and serial number before "ConnectedDevices" was raised. device.Connect() now
            // waits for that condition itself: Core's InitializeAsync waits for the first status
            // message that reports channels and identifies the device (or throws
            // ChannelPopulationTimeoutException after its timeout) and reads the capability
            // document, and Connect() hydrates the metadata again before it returns. So the
            // version, serial number and channels are already known here, and a fixed wait only
            // delayed the user.
            //
            // Core can still report Lost between the !IsConnected check above and here, once the
            // loss handler is attached. The handler only POSTS its teardown to the UI thread, and
            // this continuation normally runs on that thread, so the teardown cannot have run yet:
            // the device is still in ConnectedDevices while its transport is gone. So read the
            // device's own state again, and if the transport is gone, run the same teardown now.
            // The queued teardown then finds the device gone and does nothing, so the device is
            // torn down once. A device that a firmware update is flashing is left to that update,
            // as the loss handler does.
            if (ConnectedDevices.Contains(device) && !device.IsConnected && !IsDeviceBeingUpdated(device))
            {
                TearDownDroppedDevice(device, $"{DeviceLabels.For(device)} disconnected while it was connecting.");
            }

            // The loss handler can also have run already, when it runs on another thread than this
            // continuation (a caller that is not on the UI thread). Either way, the connect did not
            // leave a usable connection — publishing "Connected" here would put the shell back
            // into a connected state for a device that is gone, and ReportConnected below would
            // tag every later Sentry event with dead hardware. Treat it as an aborted connect. A
            // drop after this point is the loss handler's to report, like any other drop of a
            // connected device.
            //
            // Error rather than Disconnected because that is the status every other failure in this
            // method reports, and it is what keeps the connection dialog open
            // (ConnectionDialogViewModel:534) — reconnecting is exactly what the user does next. The
            // accurate, device-naming message still comes from the teardown's own notification.
            if (!ConnectedDevices.Contains(device))
            {
                AppLogger.Instance.Warning(
                    $"Device {device.LogName()} dropped before its connect completed; " +
                    "reporting the connect as failed rather than connected.");
                return DAQiFiConnectionStatus.Error;
            }

            OnPropertyChanged("ConnectedDevices");

            ReportConnected(device);

            RememberWifiDevice(device, _settings());

            return DAQiFiConnectionStatus.Connected;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Failed to Connect in Connection");
            return DAQiFiConnectionStatus.Error;
        }
        finally
        {
            startsHeld?.Dispose();
        }
    }

    /// <summary>
    /// Starts a device that has just connected at the rate the user last chose for it, or else at
    /// the last rate the user chose for any device (#770). A device the user never chose a rate for
    /// keeps <see cref="AbstractStreamingDevice.DefaultStreamingFrequency"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order is default, then this, then a profile. A profile is activated only on a device
    /// that is already connected, and its activation assigns the profile's rate over this one.
    /// </para>
    /// <para>
    /// The rate is held to the device's own maximum here. The cap of the enabled channel set is
    /// not known yet: at connect nothing is enabled, and the device reports no cap. The start
    /// applies that cap (<c>StreamRate.PrepareStart</c>). That cap changes the device's
    /// rate only, not the remembered choice, so the next connect asks for the user's rate again.
    /// </para>
    /// <para>
    /// Best effort: a failure here is logged and the connect goes on at the default rate.
    /// </para>
    /// </remarks>
    /// <param name="device">The device that has just connected.</param>
    /// <param name="settings">Where the user's choices are remembered; <c>null</c> for none.</param>
    // Downstream-only: no upstream counterpart.
    public static void ApplyRememberedStreamingFrequency(IStreamingDevice device, DaqifiSettings? settings)
    {
        try
        {
            // A new connect starts at the user's rate. A profile that applies after this notes its own again.
            settings?.NoteProfileRate(device.DeviceSerialNo, null);
            if (settings?.RememberedStreamingFrequency(device.DeviceSerialNo) is not { } remembered)
            {
                return;
            }

            var rate = Math.Clamp(remembered, 1, device.MaxStreamingFrequency);
            device.StreamingFrequency = rate;
            AppLogger.Instance.Information(
                $"Device {device.LogName()} starts at {rate} Hz, the rate last chosen (remembered {remembered} Hz).");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not apply the remembered rate to {device.LogName()}.");
        }
    }

    /// <summary>
    /// Remembers a WiFi device that has just connected, so the next WiFi scan also asks its address
    /// by unicast and finds it on a network that drops broadcast (issue #837). A USB device, the demo
    /// board, or a WiFi device without a serial number or an IP address, is not remembered.
    /// </summary>
    /// <remarks>
    /// Best effort: a failure here is logged and the connect goes on.
    /// </remarks>
    /// <param name="device">The device that has just connected.</param>
    /// <param name="settings">Where the recent devices are remembered; <c>null</c> for nowhere.</param>
    public static void RememberWifiDevice(IStreamingDevice device, DaqifiSettings? settings)
    {
        try
        {
            if (settings is null
                || device is not DaqifiStreamingDevice wifi
                || device is DemoDevice
                || string.IsNullOrWhiteSpace(wifi.DeviceSerialNo)
                || !IPAddress.TryParse(wifi.IpAddress, out _))
            {
                return;
            }

            settings.RememberRecentWifiDevice(new RecentWifiDevice(
                wifi.DeviceSerialNo, wifi.ShortLabel, wifi.IpAddress, wifi.Port, DateTime.UtcNow));
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not remember {device.LogName()} as a recent WiFi device.");
        }
    }

    public void Disconnect(IStreamingDevice device)
    {
        // Issue #538: the firmware update uses this device's connection until it ends. A disconnect
        // during the update disposes the Core device under the write, the same failure the drop
        // paths avoid with this check (issue #738). The drawer already disables DISCONNECT; this
        // is the barrier for every other caller. ReconcileDeviceAfterUpdate disconnects after the update clears the
        // state, so it is not stopped here.
        if (RefuseDuringFirmwareUpdate(device, "disconnect"))
        {
            return;
        }

        var connectionType = LinkName(device);
        try
        {
            // For a caller that did not record the set before it released the channels.
            RememberChannelSet(device);

            // Before the device's own teardown, which clears its channels.
            StopRecordingChannelSettings(device);

            // Before the device's own teardown, while the Core device these events bridge to is
            // still alive to detach from.
            UnsubscribeDeviceEvents(device);
            device.Disconnect();
            ConnectedDevices.Remove(device);
            OnPropertyChanged("ConnectedDevices");

            AppLogger.Instance.AddBreadcrumb("device", $"Device disconnected: {device.LogName()} (S/N: {device.DeviceSerialNo}) via {connectionType}");

            TagEventsWithRemainingDevice();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.AddBreadcrumb("device", $"Device disconnect failed: {device.LogName()} (S/N: {device.DeviceSerialNo}) via {connectionType}", Common.Loggers.BreadcrumbLevel.Error);
            AppLogger.Instance.Error(ex, "Failed in Disconnect");
        }
    }

    /// <summary>
    /// Records which inputs of <paramref name="device"/> the app has selected as it leaves, so a
    /// later connect of the same board can turn them on again (#878). An empty set is
    /// recorded too: a board the user cleared comes back cleared in this run. Once per departure: the first
    /// call after a connect records, and later calls for the same device object do nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The selection is the logger's set (the channels a tile click or a restore subscribed), not
    /// the channels' active state. Core records a channel as active only when its command goes out,
    /// and right after a connect it can park that command behind another operation. A board that
    /// left while its restore was parked would otherwise record an empty set and lose the selection
    /// on the next reconnect (review of PR #884). A clear by the user releases the channels from the
    /// logger at once, so it is recorded even while its disable is parked.
    /// </para>
    /// <para>
    /// So it must run before the channels are released: the drawer's DISCONNECT and REBOOT call it
    /// first, and so do the drop teardown and the cleanup after a firmware update whose device did
    /// not come back. <see cref="Disconnect(IStreamingDevice)"/> and
    /// <see cref="RebootAsync"/> call it too, for every other caller; after an earlier call that does
    /// nothing, so a set with its channels already released does not replace the real one.
    /// </para>
    /// <para>
    /// A board with no serial number cannot be told from another one, so nothing is recorded for
    /// it. With no app services there is no logger to read, and reading
    /// <c>LoggingManager.Instance</c> then would make its lazy singleton keep the failure, so
    /// nothing is recorded. Best effort: a failure is logged and the disconnect goes on.
    /// </para>
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    internal void RememberChannelSet(IStreamingDevice device)
    {
        if (_subscribedChannels == null && App.ServiceProvider is null) { return; }

        try
        {
            var serial = device.DeviceSerialNo;
            if (string.IsNullOrWhiteSpace(serial) || _channelSetRecorded.TryGetValue(device, out _)) { return; }

            // The same channels that the teardown releases.
            ChannelSets.Remember(serial, ChannelsToRelease(device).Select(c => (c.Type, c.Index)));
            _channelSetRecorded.AddOrUpdate(device, new object());
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not record the active channels of {device.LogName()}.");
        }
    }

    /// <summary>
    /// Records the inputs of a device whose recording has just started, so that they are kept also
    /// when the app ends without a disconnect. Its departure still records the last set
    /// (<see cref="RememberChannelSet"/>). Best effort: a failure is logged.
    /// </summary>
    internal void RememberRunningChannelSet(IStreamingDevice device)
    {
        if (_subscribedChannels == null && App.ServiceProvider is null) { return; }

        try
        {
            var running = ChannelsToRelease(device);
            if (running.Count > 0) { ChannelSets.Remember(device.DeviceSerialNo, running.Select(c => (c.Type, c.Index))); }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not record the active channels of {device.LogName()}.");
        }
    }

    /// <summary>
    /// Turns on again the inputs that were active when this board was last used (#878), the
    /// way the Channels pane turns one on: on the device and in the logger. A board the app has
    /// not seen keeps the empty set the connect left it with (#165).
    /// </summary>
    /// <remarks>
    /// An input the board no longer has is skipped. Best effort: a failure is logged and the connect
    /// goes on with no channel on, which the user can fix by hand.
    /// <para>
    /// With no app services there is no logger to give the channels to. That is checked first,
    /// because reading <c>LoggingManager.Instance</c> then would fail and its lazy singleton would
    /// keep the failure for the rest of the process (the same guard as the phone's connect default,
    /// review of PR #841).
    /// </para>
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    private void RestoreChannelSet(IStreamingDevice device)
    {
        if (_subscribeChannel == null && App.ServiceProvider is null) { return; }

        try
        {
            if (ChannelSets.Recall(device.DeviceSerialNo) is not { Count: > 0 } remembered) { return; }

            var channels = device.DataChannels.ToList()
                .Where(c => remembered.Contains((c.Type, c.Index)))
                .ToList();
            if (channels.Count == 0) { return; }

            ChannelSets.BringBack(device, channels);
            device.AddChannels(channels);
            foreach (var channel in channels)
            {
                SubscribeChannel(channel);
            }

            AppLogger.Instance.Information(
                $"Turned on {channels.Count} channel(s) of {device.LogName()} again, the set that was " +
                "active when it was last used (issue #878).");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not turn on the remembered channels of {device.LogName()}.");
        }
    }

    /// <summary>
    /// Gives each input of a device that has just connected the name, scaling and colour the user
    /// last gave it on this device (issue #999), and records each later change, so the next connect
    /// gives them back, also after a restart. An input the user did not change keeps its defaults.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Recorded at each change, not when the device leaves: the app can quit or stop with the
    /// device still connected, and nothing leaves then.
    /// </para>
    /// <para>
    /// Keyed by the device's serial number, so a device without one records nothing. Only the
    /// inputs the device has at the connect are followed. An active profile applied again after this
    /// leaves the settings of a device with a serial number as they are.
    /// Best effort: a failure is logged and the connect goes on with the defaults.
    /// </para>
    /// </remarks>
    /// <param name="device">The device that has just connected.</param>
    /// <param name="settings">Where the settings are remembered; <c>null</c> for nowhere.</param>
    // Downstream-only: no upstream counterpart.
    private void RestoreChannelSettings(IStreamingDevice device, DaqifiSettings? settings)
    {
        try
        {
            var serial = device.DeviceSerialNo;
            if (settings is null || string.IsNullOrWhiteSpace(serial))
            {
                foreach (var channel in device.DataChannels.ToList()) { ApplyBoardSettings(channel); }
                return;
            }

            var restored = 0;
            foreach (var channel in device.DataChannels.ToList())
            {
                ApplyBoardSettings(channel);
                if (settings.RememberedChannelSettings(serial, channel.Type, channel.Index) is { } remembered)
                {
                    ApplyChannelSettings(channel, remembered);
                    restored++;
                }

                // After the apply, which must not record itself. Removed first, because the same
                // device object, and so the same channel, can connect again.
                if (channel is INotifyPropertyChanged observable)
                {
                    observable.PropertyChanged -= OnChannelSettingChanged;
                    observable.PropertyChanged += OnChannelSettingChanged;
                }
            }

            if (restored > 0)
            {
                AppLogger.Instance.Information(
                    $"Gave {restored} channel(s) of {device.LogName()} the name, scaling and colour " +
                    "last set on this device (issue #999).");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not restore the channel settings of {device.LogName()}.");
        }
    }

    /// <summary>Gives an input the name and the built-in sensor that its board states. Most boards state none.</summary>
    // Downstream-only: no upstream counterpart.
    private static void ApplyBoardSettings(IChannel channel)
    {
        var settings = channel.DefaultSettings;
        if (settings.Name != channel.PhysicalName || settings.ScaleExpression is not null)
        {
            ApplyChannelSettings(channel, settings);
        }
    }

    /// <summary>Stops recording the channel settings of a device that is leaving (issue #999).</summary>
    // Downstream-only: no upstream counterpart.
    private void StopRecordingChannelSettings(IStreamingDevice device)
    {
        foreach (var channel in device.DataChannels.ToList())
        {
            if (channel is INotifyPropertyChanged observable)
            {
                observable.PropertyChanged -= OnChannelSettingChanged;
            }
        }
    }

    /// <summary>
    /// Gives <paramref name="channel"/> the settings, in place of all those it has. The expression
    /// goes first, so scaling is turned on with its expression in place. A colour that is not a
    /// colour gives the default colour of the input, and an expression that the app refuses gives
    /// raw values (<see cref="IChannel.ShowsScaleExpressionError"/>).
    /// </summary>
    internal static void ApplyChannelSettings(IChannel channel, ChannelUserSettings settings)
    {
        channel.Name = settings.Name;
        channel.ScaleExpression = settings.ScaleExpression ?? string.Empty;
        channel.ScaledUnit = settings.ScaledUnit ?? string.Empty;
        channel.IsScalingActive = settings.IsScalingActive;
        channel.ChannelColorBrush = settings.Color is not null && Color.TryParse(settings.Color, out var color)
            ? new ImmutableSolidColorBrush(color)
            : ChannelColorManager.Instance.ColorFor(channel.Type, channel.Index);
    }

    /// <summary>A profile gave <paramref name="device"/> the rate <paramref name="hz"/>; see <see cref="DaqifiSettings.NoteProfileRate"/>.</summary>
    internal void NoteProfileRate(IStreamingDevice device, int hz) => _settings()?.NoteProfileRate(device.DeviceSerialNo, hz);

    /// <summary>
    /// Gives channels of connected devices the settings that a profile holds for them (issue #999).
    /// A channel with none keeps those it has. They are recorded as a change by the user is, with
    /// one write of the settings file for all of them.
    /// </summary>
    internal void GiveChannelSettings(IEnumerable<(IChannel Channel, ChannelUserSettings? Settings)> given)
    {
        void Give()
        {
            foreach (var (channel, settings) in given)
            {
                if (settings is not null) { ApplyChannelSettings(channel, settings); }
            }
        }

        if (_settings() is { } store) { store.SaveChannelSettingsOnce(Give); }
        else { Give(); }
    }

    /// <summary>
    /// The settings of <paramref name="channel"/> as <see cref="DaqifiSettings"/> remembers them, or
    /// <c>null</c> when they are all the defaults (<see cref="IChannel.DefaultSettings"/>).
    /// </summary>
    internal static ChannelUserSettings? ChannelSettingsOf(IChannel channel)
    {
        var settings = AllChannelSettingsOf(channel);
        return settings == channel.DefaultSettings ? null : settings;
    }

    /// <summary>
    /// The settings of <paramref name="channel"/>, also when they are the defaults, as a profile
    /// holds them. A colour equal to the default is stored as no colour, so it follows the default
    /// palette when that changes.
    /// </summary>
    internal static ChannelUserSettings AllChannelSettingsOf(IChannel channel)
    {
        var color = DataSample.FormatColor(channel.ChannelColorBrush);
        if (color == DataSample.FormatColor(ChannelColorManager.Instance.ColorFor(channel.Type, channel.Index)))
        {
            color = null;
        }

        var expression = string.IsNullOrEmpty(channel.ScaleExpression) ? null : channel.ScaleExpression;
        return new ChannelUserSettings(channel.Name, expression, channel.IsScalingActive, color,
            string.IsNullOrEmpty(channel.ScaledUnit) ? null : channel.ScaledUnit);
    }

    /// <summary>
    /// Records the settings of a channel when the user changes its name, scaling or colour (issue
    /// #999). Best effort: a failure is logged and the change stays on the channel.
    /// </summary>
    private void OnChannelSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not IChannel channel
            || e.PropertyName is not (nameof(IChannel.Name) or nameof(IChannel.ScaleExpression)
                or nameof(IChannel.IsScalingActive) or nameof(IChannel.ScaledUnit) or nameof(IChannel.ChannelColorBrush)))
        {
            return;
        }

        try
        {
            _settings()?.RememberChannelSettings(channel.DeviceSerialNo, channel.Type, channel.Index, ChannelSettingsOf(channel));
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not record the settings of channel {PrivateDetails.InMessage(channel.Name)}.");
        }
    }

    // Downstream-only (mobile support): the mobile shell connects a device
    // directly over WiFi/TCP (DaqifiStreamingDevice.Connect) rather than through
    // Connect() above — which also drives serial duplicate-detection and a 1 s
    // settle that the mobile flow doesn't want. These let the mobile shell publish
    // the already-connected device into the shared ConnectedDevices list so the
    // projected pane VMs that observe it (DeviceLogsViewModel and future mobile
    // panes) see it and are notified. No upstream counterpart — the WPF app always
    // routes through Connect().
    public void RegisterConnectedDevice(IStreamingDevice device)
    {
        if (device is null || ConnectedDevices.Contains(device)) { return; }

        // Before the device is listed, as Connect() does, so no pane shows the defaults first.
        RestoreChannelSettings(device, _settings());
        ConnectedDevices.Add(device);
        OnPropertyChanged(nameof(ConnectedDevices));

        // Diagnostics only — the mobile shell owns its own drop teardown. See
        // SubscribeDeviceDiagnostics for why ConnectionLost is deliberately not wired here.
        SubscribeDeviceDiagnostics(device);

        // Same enrichment Connect() applies. This is the path MOBILE connects through, and
        // without it every Sentry event from Android arrived with no device model, serial or
        // firmware attached — the desktop's crash reports carry all three, so mobile reports
        // were strictly harder to act on for no reason other than which method was called.
        EnrichTelemetry(() => ReportConnected(device));
    }

    /// <summary>
    /// Runs Sentry enrichment so nothing it throws can escape into the device flow. Telemetry is
    /// not load-bearing: an exception here unwinds into UsbDeviceConnector's catch, which tears
    /// the device down and reports a SUCCESSFUL connect as a failure (audit #ec1ca58).
    /// <para>
    /// The catch is silent on purpose. The likeliest failure is AppLogger.Instance itself failing
    /// to construct (issue #127) — reporting that through AppLogger would throw again, which is
    /// exactly the trap this guard exists to avoid.
    /// </para>
    /// </summary>
    private static void EnrichTelemetry(Action enrich)
    {
        try { enrich(); }
        catch { /* telemetry must never break a connect or a teardown */ }
    }

    /// <summary>
    /// Tags every later Sentry event with <paramref name="device"/>. The one place that sets these
    /// tags, for connect, disconnect and stream start, so a tag means the same whichever ran last.
    /// The channel count is every active channel on the device, not just the analog ones a given
    /// screen happens to be streaming.
    /// </summary>
    internal static void TagEventsWith(IStreamingDevice device) =>
        AppLogger.Instance.SetDeviceContext(
            device.DevicePartNumber,
            device.DeviceSerialNo,
            device.DeviceVersion,
            LinkName(device),
            device.DataChannels.Count(channel => channel.IsActive));

    /// <summary>
    /// Tags later events with a device that is still connected, or with none. The tags are global,
    /// so without this a crash after a drop names the device that is gone. Wrong context is worse
    /// than none.
    /// </summary>
    private void TagEventsWithRemainingDevice()
    {
        if (ConnectedDevices.Count == 0) { AppLogger.Instance.ClearDeviceContext(); }
        else { TagEventsWith(ConnectedDevices[^1]); }
    }

    private static void ReportConnected(IStreamingDevice device)
    {
        TagEventsWith(device);
        AppLogger.Instance.AddBreadcrumb(
            "device", $"Device connected: {device.LogName()} (S/N: {device.DeviceSerialNo}) via {LinkName(device)}");
    }

    private static string LinkName(IStreamingDevice device) =>
        device.ConnectionType == ConnectionType.Usb ? "usb" : "wifi";

    public void UnregisterConnectedDevice(IStreamingDevice device)
    {
        if (device is null || !ConnectedDevices.Remove(device)) { return; }
        OnPropertyChanged(nameof(ConnectedDevices));

        // Mirror of RegisterConnectedDevice. Runs before the caller's own device.Disconnect(),
        // while the Core device these events bridge to is still alive to detach from.
        UnsubscribeDeviceDiagnostics(device);
        StopRecordingChannelSettings(device);

        EnrichTelemetry(() =>
        {
            AppLogger.Instance.AddBreadcrumb("device", $"Device unregistered: {device.LogName()}");

            TagEventsWithRemainingDevice();
        });
    }

    /// <summary>
    /// Restarts <paramref name="device"/> and lets go of it: its channels leave the logger, and it
    /// leaves the list.
    /// </summary>
    /// <returns>False when the device did not restart. It then stays connected, with its channels.</returns>
    public async Task<bool> RebootAsync(IStreamingDevice device)
    {
        // Issue #538: a reboot command in the middle of a firmware write. See Disconnect.
        if (RefuseDuringFirmwareUpdate(device, "reboot"))
        {
            return false;
        }

        var wasListed = ConnectedDevices.Contains(device);
        try
        {
            await device.RebootAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Device {device.LogName()} did not reboot.");
            return false;
        }

        // The user disconnected during the reboot. The board can be connected again already.
        if (wasListed && !ConnectedDevices.Contains(device)) { return true; }

        // The board comes back as a new connect, so its set is kept as for a disconnect.
        RememberChannelSet(device);
        // Every channel the logger holds for the board, a parked one too (#899).
        ReleaseChannels(device);
        Disconnect(device);
        return true;
    }

    /// <summary>
    /// True, with a warning in the log, when <paramref name="device"/> is the device of the firmware
    /// update in progress, so a user command must not touch its connection (issue #538).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private bool RefuseDuringFirmwareUpdate(IStreamingDevice device, string action)
    {
        if (!IsDeviceBeingUpdated(device))
        {
            return false;
        }

        AppLogger.Instance.Warning(
            $"Refusing to {action} device {device.LogName()} while a firmware update is in progress on it.");
        return true;
    }

    public void UpdateStatusString()
    {
        ConnectionStatusString = ConnectionStatus switch
        {
            DAQiFiConnectionStatus.Disconnected => "Disconnected",
            DAQiFiConnectionStatus.Connecting => "Connecting",
            DAQiFiConnectionStatus.Connected => "Connected",
            DAQiFiConnectionStatus.Error => "Error",
            DAQiFiConnectionStatus.AlreadyConnected => "AlreadyConnected",
            _ => "Error"
        };
    }

    #region Device Event Wiring
    /// <summary>
    /// Attaches every per-device event this class listens to. Kept as a single method with an exact
    /// mirror in <see cref="UnsubscribeDeviceEvents"/> so a newly wired event cannot be attached at
    /// connect and forgotten at teardown. Runs once the device has connected and been accepted into
    /// <see cref="ConnectedDevices"/>, which is also when the Core device behind these events exists.
    /// </summary>
    /// <remarks>
    /// Detach-then-attach rather than plain attach: <see cref="Connect"/> can be called twice on one
    /// device instance (a reconnect of a device the app never explicitly disconnected), and a second
    /// <c>+=</c> on the same handler would double every teardown and every log line. The detach is a
    /// no-op when nothing is attached.
    /// </remarks>
    // Internal rather than private so the teardown tests can put a device into the same wired
    // state Connect() leaves it in without a full connect per case; one test still goes through
    // Connect() itself to pin that this is what it calls.
    internal void SubscribeDeviceEvents(IStreamingDevice device)
    {
        UnsubscribeDeviceEvents(device);

        device.ConnectionLost += OnDeviceConnectionLost;
        device.ErrorOccurred += OnDeviceErrorOccurred;
        device.SendFailed += OnDeviceSendFailed;
    }

    /// <summary>
    /// Detaches everything <see cref="SubscribeDeviceEvents"/> attached. Called from both teardown
    /// paths (<see cref="Disconnect(IStreamingDevice)"/> and <see cref="RebootAsync"/>) before the
    /// device's own teardown runs, while the underlying Core device is still alive to detach from.
    /// </summary>
    internal void UnsubscribeDeviceEvents(IStreamingDevice device)
    {
        device.ConnectionLost -= OnDeviceConnectionLost;
        device.ErrorOccurred -= OnDeviceErrorOccurred;
        device.SendFailed -= OnDeviceSendFailed;
    }

    /// <summary>
    /// The diagnostics half of <see cref="SubscribeDeviceEvents"/>, for a device that reached
    /// <see cref="ConnectedDevices"/> through <see cref="RegisterConnectedDevice"/> — i.e. the
    /// mobile shell, which connects the device itself and owns its own teardown.
    /// </summary>
    /// <remarks>
    /// Deliberately excludes <see cref="IStreamingDevice.ConnectionLost"/>. Mobile already tears a dropped
    /// device down from its own <c>IsConnected</c> watcher
    /// (<c>MobileShellViewModel.HandleConnectionLost</c>), which does more than this class can — it
    /// also returns the shell to its device-list state. Subscribing the teardown handler here as
    /// well would mean two teardowns racing for one drop, for no gain. Gap B (the background
    /// failures being invisible) is not shell-specific, so those two events are wired on every
    /// platform.
    /// </remarks>
    private void SubscribeDeviceDiagnostics(IStreamingDevice device)
    {
        device.ErrorOccurred -= OnDeviceErrorOccurred;
        device.SendFailed -= OnDeviceSendFailed;

        device.ErrorOccurred += OnDeviceErrorOccurred;
        device.SendFailed += OnDeviceSendFailed;
    }

    /// <summary>Detaches what <see cref="SubscribeDeviceDiagnostics"/> attached.</summary>
    private void UnsubscribeDeviceDiagnostics(IStreamingDevice device)
    {
        device.ErrorOccurred -= OnDeviceErrorOccurred;
        device.SendFailed -= OnDeviceSendFailed;
    }

    /// <summary>
    /// Handles a device's <see cref="IStreamingDevice.ConnectionLost"/> event — Core detected a spontaneous
    /// transport drop (reboot, unplug, WiFi/TCP timeout) that this class would otherwise never
    /// learn about. Unsubscribes the device's channels, tears the connection down via
    /// <see cref="Disconnect(IStreamingDevice)"/>, and surfaces a notification naming the device
    /// and the reason.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the one unplug detector for every transport (#441). For a USB device, Core's
    /// <c>SerialStreamTransport</c> polls for its port every second and reports two consecutive
    /// misses, or five consecutive I/O faults under traffic, as <c>DeviceState.Lost</c>;
    /// <c>AbstractStreamingDevice</c> turns that into <see cref="IStreamingDevice.ConnectionLost"/>. The app
    /// used to run its own port watcher beside it (WMI on Windows, a port-list poll on macOS and
    /// Linux), and the two raced to this same teardown.
    /// </para>
    /// </remarks>
    private void OnDeviceConnectionLost(object? sender, ConnectionLostEventArgs e)
    {
        if (sender is not IStreamingDevice device)
        {
            return;
        }

        // Core raises this from its transport/reader thread. ConnectedDevices is mutated on the UI
        // thread by Connect/Disconnect, and NotifyConnection's change notification runs
        // DaqifiViewModel.UpdateUi synchronously, and done off-thread it can throw back into Core's
        // thread — so everything below has to be marshalled.
        UiThread.RunOrPost(() =>
        {
            // The device being flashed drops its transport when it reboots mid-update — an expected
            // part of the flash that Core reconnects itself. Tearing it down here would dispose the
            // Core device out from under Core's JumpingToApplication reconnect and time the update out
            // (issue #738). ReconcileDeviceAfterUpdate handles a genuinely-failed reconnect.
            if (IsDeviceBeingUpdated(device))
            {
                return;
            }

            // Already torn down via another path — an explicit user disconnect racing this event.
            if (!ConnectedDevices.Contains(device))
            {
                return;
            }

            // The label the rest of the app shows (issue #816), not the 16-digit serial (#888).
            TearDownDroppedDevice(device, $"{DeviceLabels.For(device)} disconnected ({e.Reason}).");
        });
    }

    /// <summary>
    /// Treats a device that sent no stream data for a long time as lost, though its connection
    /// stays open (#1152): the same teardown and notice as a drop that Core reports.
    /// </summary>
    /// <remarks>
    /// The board's WiFi can go mute with the TCP connection open, and Core then reports nothing.
    /// The Live Graph shows a warning first (<c>DaqifiViewModel</c>); this is the step after it.
    /// The teardown closes the recording when no device is left, so the samples received are kept,
    /// and the notice says what happened to the run. Call it on the UI thread.
    /// </remarks>
    /// <param name="device">The silent device.</param>
    /// <param name="reason">User-facing sentence naming the device and what happened.</param>
    // Downstream-only: no upstream counterpart.
    internal void DeclareSilentDeviceLost(IStreamingDevice device, string reason)
    {
        if (IsDeviceBeingUpdated(device) || !ConnectedDevices.Contains(device))
        {
            return;
        }

        AppLogger.Instance.Warning(PrivateDetails.InText(reason));
        TearDownDroppedDevice(device, reason);
    }

    /// <summary>
    /// The spontaneous-drop teardown: release the device's channels, disconnect and remove it,
    /// then raise the user-visible notification with a reason that names it.
    /// </summary>
    /// <remarks>
    /// Releasing the channels is not optional bookkeeping: left subscribed they stay in
    /// <c>LoggingManager</c> marked active for the process lifetime, still counting toward
    /// <c>CanToggleLogging</c> and still listed as live inputs for a device that is gone.
    /// <para>
    /// Ordered before <see cref="Disconnect(IStreamingDevice)"/> because
    /// <c>AbstractStreamingDevice.Disconnect</c> clears <c>DataChannels</c>, which
    /// <see cref="ChannelsToRelease"/> falls back to for a device that has no serial number —
    /// after the disconnect there would be nothing left for that fallback to enumerate.
    /// </para>
    /// </remarks>
    /// <param name="device">The device whose connection went away.</param>
    /// <param name="reason">User-facing sentence naming the device and what happened.</param>
    private void TearDownDroppedDevice(IStreamingDevice device, string reason)
    {
        // Before the release below, which empties the logger's set for this device.
        RememberChannelSet(device);
        ReleaseChannels(device);

        Disconnect(device);

        LastDisconnectReason = reason;
        LastDroppedDevice = device;
        NotifyConnection = true;
    }

    /// <summary>
    /// Releases from the logger every channel it holds for <paramref name="device"/>: the drop
    /// teardown and the drawer's DISCONNECT and REBOOT all release by this one rule (issue #899).
    /// </summary>
    /// <remarks>
    /// Not filtered on <c>IsActive</c>. Core 2.0 records a channel as enabled only when its command
    /// goes out, so a channel whose enable is still parked behind another operation is subscribed
    /// but not active, and an <c>IsActive</c> filter left it subscribed. Call
    /// <see cref="RememberChannelSet"/> first: it reads the same entries this releases.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    internal void ReleaseChannels(IStreamingDevice device)
    {
        foreach (var channel in ChannelsToRelease(device))
        {
            UnsubscribeChannel(channel);
        }
    }

    /// <summary>
    /// The channels teardown has to release: the entries the logger is actually still holding for
    /// <paramref name="device"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asks the logger what it holds, and not the device what it has: a channel that Core no longer
    /// reports is gone from the device's list, but the logger can still hold it. A channel that stays
    /// there counts toward <c>CanToggleLogging</c> until the app closes.
    /// </para>
    /// <para>
    /// Matching is by serial number, ordinally — serials are opaque identifiers, and it is the same
    /// discriminator <c>LoggingManager.Unsubscribe</c> resolves by. A device with no serial number
    /// cannot be matched that way (a blank serial would sweep up every other unidentified device's
    /// channels), so that case alone falls back to the device's own list.
    /// </para>
    /// <para>
    /// Guarded, because the first use of <c>LoggingManager.Instance</c> builds it, and that can throw.
    /// This runs inside an action posted to the dispatcher: an exception would end the teardown and
    /// leave the device connected, with nothing to catch it.
    /// </para>
    /// </remarks>
    private List<IChannel> ChannelsToRelease(IStreamingDevice device)
    {
        try
        {
            var serialNumber = device.DeviceSerialNo;
            if (!string.IsNullOrWhiteSpace(serialNumber))
            {
                return SubscribedChannels()
                    .Where(c => string.Equals(c.DeviceSerialNo, serialNumber, StringComparison.Ordinal))
                    .ToList();
            }

            return device.DataChannels.ToList();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(
                ex,
                $"Could not determine which channels belong to {device.LogName()} while " +
                "tearing it down; disconnecting it anyway.");
            return [];
        }
    }

    /// <summary>
    /// Reports a failure Core caught on one of a device's background threads. Without it a read
    /// loop that could not read and a decoder that could not decode both present to the user as a
    /// device that has simply stopped sending.
    /// </summary>
    /// <remarks>
    /// Observability only: Core does not tear the connection down for these, and neither does this
    /// handler. A genuinely dead link arrives separately as <see cref="IStreamingDevice.ConnectionLost"/>,
    /// which is where teardown and the user-facing notification live. No dispatcher hop either —
    /// nothing here touches bound state, and Core raises from a background thread.
    /// </remarks>
    private void OnDeviceErrorOccurred(object? sender, CoreDeviceErrorEventArgs e)
    {
        // Core already collapses repeats per (source, exception type) and reports how many it
        // swallowed, so this reports the count instead of adding a second throttle on top.
        var suppressed = e.SuppressedCount > 0
            ? $"; {e.SuppressedCount} further like failure(s) suppressed by Core's throttle"
            : string.Empty;
        var message =
            $"Device {DescribeDevice(sender)} reported a background failure from {e.Source} " +
            $"({e.Error.GetType().Name}: {e.Error.Message}){suppressed}.";

        if (IsAppBug(e.Source))
        {
            AppLogger.Instance.Error(e.Error, message);
            return;
        }

        AppLogger.Instance.Warning(e.Error, message);
    }

    /// <summary>
    /// Decides whether a background device failure is an app bug (log at Error, which captures to
    /// Sentry) or an environmental condition (log at Warning, which does not).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Routing environmental conditions to Error has burned the upstream app three times: the noise
    /// buries real bugs and the volume tracks how often users unplug things. So the sources that
    /// describe the link are all Warnings:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>MessageConsumer</c> — a failed transport read, parse, or subscriber dispatch. The
    /// dominant cause by far is a link that is dying or gone, which Core independently escalates to
    /// <c>DeviceState.Lost</c>; every unplug would otherwise file a Sentry event. Core does not
    /// separate the subscriber-dispatch subcase (which would be an app bug), so that one is
    /// knowingly under-reported here rather than paying for it with a flood — it is still written to
    /// the app log with its stack trace.
    /// </description></item>
    /// <item><description>
    /// <c>StreamDecode</c> — one malformed streaming frame. Core drops the frame and the stream
    /// survives, so this is firmware or link noise, not an app fault.
    /// </description></item>
    /// <item><description>
    /// <c>Reconnect</c> — Core exhausted its reconnect attempts. Terminal, but the cause is a device
    /// that is unplugged, powered off, or off the network, and the user already gets the
    /// <see cref="IStreamingDevice.ConnectionLost"/> teardown and its notification.
    /// </description></item>
    /// </list>
    /// <para>
    /// <c>StatusNotification</c> is an app bug and is the one place this table diverges from
    /// upstream's. Upstream enumerates the Core 1.4.0 set, where that member did not exist, and its
    /// default arm silently routes it to Warning. Core 1.7.0 raises it for exactly one thing: a
    /// <c>StatusChanged</c> subscriber that threw while being notified of a connection transition.
    /// Every subscriber to that event is this app's own code, and the usual way one throws is a
    /// cross-thread mutation of bound state from Core's transport thread — a real defect in this
    /// repo's code, on the drop path, which is precisely where it is hardest to notice and most
    /// expensive to miss.
    /// </para>
    /// <para>
    /// <c>Unknown</c> is an app bug for the mirror-image reason: no Core path raises it, so seeing
    /// one means Core hit a failure it could not classify — expected volume zero, and worth a look.
    /// A source value this build does not recognise is a different thing (the app is behind Core,
    /// not the device misbehaving) and stays a Warning.
    /// </para>
    /// </remarks>
    internal static bool IsAppBug(DeviceErrorSource source) => source switch
    {
        DeviceErrorSource.Unknown => true,
        DeviceErrorSource.StateNotification => true,
        DeviceErrorSource.MessageConsumer => false,
        DeviceErrorSource.StreamDecode => false,
        DeviceErrorSource.Reconnect => false,
        _ => false
    };

    /// <summary>
    /// Reports a command that never reached the device. Sending is fire-and-forget, so without this
    /// a failed write is indistinguishable from a delivered one and the app's idea of device state
    /// can silently diverge from the device's.
    /// </summary>
    /// <remarks>
    /// Always a Warning: a write fails because the port closed, the device went away, or the device
    /// stopped draining its receive buffer (<c>IsTimeout</c>) — all conditions of the link, not app
    /// bugs. The distinction is still logged because "busy device" and "gone device" are diagnosed
    /// differently.
    /// </remarks>
    private void OnDeviceSendFailed(object? sender, CoreSendFailedEventArgs e)
    {
        var outcome = e.IsTimeout
            ? "timed out on the way to"
            : "failed to reach";
        AppLogger.Instance.Warning(
            e.Error,
            $"Command '{DescribeCommand(e.Message?.Data)}' {outcome} device {DescribeDevice(sender)} " +
            $"and was not delivered ({e.Error.GetType().Name}: {e.Error.Message}).");
    }

    /// <summary>
    /// Names the device a background failure came from, the way the user sees it in the UI.
    /// </summary>
    private static string DescribeDevice(object? sender) =>
        sender is IStreamingDevice device ? device.LogName() : "(unknown)";

    /// <summary>
    /// Reduces a SCPI command to its verb — everything before the first space — for logging.
    /// </summary>
    /// <remarks>
    /// Arguments are dropped deliberately: <c>SYSTem:COMMunicate:LAN:PASs "..."</c> carries the
    /// user's WiFi password in plaintext, and the app log must never contain it. The verb alone
    /// answers the question a send failure raises — which command was lost.
    /// </remarks>
    internal static string DescribeCommand(string? data)
    {
        if (string.IsNullOrWhiteSpace(data))
        {
            return "(empty)";
        }

        var trimmed = data.Trim();
        var firstSpace = trimmed.IndexOf(' ');
        var verb = firstSpace < 0 ? trimmed : trimmed[..firstSpace];

        // A malformed or oversized payload must not turn one failure into a wall of log.
        return verb.Length <= MAX_LOGGED_COMMAND_LENGTH ? verb : verb[..MAX_LOGGED_COMMAND_LENGTH] + "...";
    }
    #endregion

    /// <summary>
    /// True when <paramref name="device"/> is the device currently undergoing a firmware update. During
    /// an update the device's serial transport drops and re-enumerates as an expected part of the flash,
    /// and Core owns the reconnect — so the desktop's disconnect-detection paths must leave that device's
    /// connection untouched rather than disposing the Core device Core is reconnecting (issue #738).
    /// </summary>
    /// <remarks>
    /// The firmware flow always drives the exact connected instance, so reference equality is the primary
    /// (and normally sufficient) match. The fallback compares the serial number — a stable hardware
    /// identity — never the display <c>Name</c>, which is a mutable, non-unique user label and could make
    /// an unrelated same-named device's disconnect be wrongly skipped, leaving a zombie connection.
    /// </remarks>
    public bool IsDeviceBeingUpdated(IStreamingDevice device)
    {
        return DeviceBeingUpdated is { } updating && IsSameBoard(updating, device);
    }

    /// <summary>
    /// Whether two connected-device objects are the same board: the same object, or the same serial
    /// number when there is one. A board that was unplugged and plugged in again has a new object.
    /// </summary>
    internal static bool IsSameBoard(IStreamingDevice left, IStreamingDevice right) =>
        ReferenceEquals(left, right)
        || (!string.IsNullOrWhiteSpace(left.DeviceSerialNo)
            && DeviceSerials.SameDevice(left.DeviceSerialNo, right.DeviceSerialNo));

    /// <summary>
    /// Checks if a device is already connected by comparing serial numbers.
    /// </summary>
    /// <param name="newDevice">The device to check for duplicates</param>
    /// <returns>
    /// The match, or <c>null</c> when <paramref name="newDevice"/> is not a duplicate. Absence is
    /// the answer rather than a flag on a result object, so "this is a duplicate" and "this is the
    /// device it duplicates" cannot disagree.
    /// </returns>
    private DuplicateDeviceCheckResult? CheckForDuplicateDevice(IStreamingDevice newDevice)
    {
        // Match on Core's transport-independent DeviceIdentity (issue #752): it compares the serial
        // number first and falls back to the MAC address when the serial is blank — the WiFi path knows
        // a device's MAC before its serial arrives with the first status message, a case the previous
        // serial-only comparison could not detect at all. A serial mismatch is decisive, so the weaker
        // MAC discriminator can never merge two genuinely different units.
        var candidateIdentity = DeviceIdentity.Create(newDevice.DeviceSerialNo, newDevice.MacAddress);

        // With no discriminator at all there is nothing to compare against, so duplicates are undetectable.
        if (candidateIdentity.IsEmpty)
        {
            AppLogger.Instance.Information(
                $"Device {newDevice.LogName()} has no serial number or MAC address - cannot check for duplicates");
            return null;
        }

        var existingDevice = ConnectedTwinOf(newDevice);

        if (existingDevice == null)
        {
            return null;
        }

        var newDeviceInterface = newDevice.ConnectionType == ConnectionType.Usb ? "USB" : "WiFi";
        var existingDeviceInterface = existingDevice.ConnectionType == ConnectionType.Usb ? "USB" : "WiFi";

        AppLogger.Instance.Information(
            $"Duplicate device detected ({candidateIdentity}): Device already connected via " +
            $"{existingDeviceInterface}, attempted to add via {newDeviceInterface}");

        return new DuplicateDeviceCheckResult(
            existingDevice, existingDeviceInterface, newDevice, newDeviceInterface);
    }

    /// <summary>The connected device that is the same board as <paramref name="device"/>, over this or another link.</summary>
    internal IStreamingDevice? ConnectedTwinOf(IStreamingDevice device)
    {
        var identity = DeviceIdentity.Create(device.DeviceSerialNo, device.MacAddress);
        return identity.IsEmpty
            ? null
            : ConnectedDevices.FirstOrDefault(d => DeviceIdentity.Create(d.DeviceSerialNo, d.MacAddress).Matches(identity));
    }

    /// <summary>Whether the board streams to this app, or records to its SD card for it.</summary>
    internal static bool IsInUse(IStreamingDevice device) =>
        device is AbstractStreamingDevice { IsStreaming: true } or AbstractStreamingDevice { IsLoggingToSdCard: true };
}

/// <summary>
/// A device that is already connected under the same identity, and how each side is attached.
/// </summary>
/// <remarks>
/// Only ever constructed when there IS a duplicate — <see cref="ConnectionManager"/>'s check returns
/// <c>null</c> otherwise — so it carries no "is this a duplicate" flag that could disagree with the
/// device it names, and every member is set by the one constructor rather than left to an object
/// initializer that may or may not fill it in.
/// </remarks>
/// <param name="ExistingDevice">The connected device the new one matches.</param>
/// <param name="ExistingDeviceInterface">How the already-connected device is attached ("USB"/"WiFi").</param>
/// <param name="NewDevice">The device being added.</param>
/// <param name="NewDeviceInterface">How the device being added is attached ("USB"/"WiFi").</param>
public sealed record DuplicateDeviceCheckResult(
    IStreamingDevice ExistingDevice,
    string ExistingDeviceInterface,
    IStreamingDevice NewDevice,
    string NewDeviceInterface);

/// <summary>
/// Actions that can be taken when a duplicate device is detected
/// </summary>
public enum DuplicateDeviceAction
{
    KeepExisting,
    SwitchToNew,
    Cancel
}

/// <summary>
/// What one <see cref="ConnectionManager.Connect"/> call did, and which device it did it to.
/// </summary>
/// <remarks>
/// Immutable and returned by value, so it cannot be overwritten by a connect that finishes later —
/// which is the whole point of it existing. No app-level type without this shape can answer "did
/// the device I just pressed Connect on actually connect?" while another attempt is in flight.
/// </remarks>
/// <param name="Device">The device this call was given.</param>
/// <param name="Status">The terminal status that attempt reached.</param>
public sealed record ConnectionAttemptResult(IStreamingDevice Device, DAQiFiConnectionStatus Status)
{
    /// <summary>
    /// True when the user ended up with a connected device.
    /// </summary>
    /// <remarks>
    /// <see cref="DAQiFiConnectionStatus.AlreadyConnected"/> counts as success and always has: the
    /// user asked for a connected device and has one, so the dialog closes rather than showing an
    /// error over a device sitting in the device list.
    /// </remarks>
    public bool IsConnected =>
        Status is DAQiFiConnectionStatus.Connected or DAQiFiConnectionStatus.AlreadyConnected;

    /// <summary>
    /// True when the attempt ended because the user called it off, not because anything failed:
    /// the only way <see cref="ConnectionManager.Connect"/> reports
    /// <see cref="DAQiFiConnectionStatus.Disconnected"/> is <see cref="DuplicateDeviceAction.Cancel"/>
    /// from the duplicate-device prompt (dismissing it counts).
    /// </summary>
    /// <remarks>
    /// Worth a name of its own because it is neither outcome the caller would otherwise guess at.
    /// Telling the user "could not connect" after they pressed Cancel blames the hardware for their
    /// own decision, and closing the dialog on it acts on a connect they declined.
    /// </remarks>
    public bool WasCancelledByUser => Status is DAQiFiConnectionStatus.Disconnected;
}

public enum DAQiFiConnectionStatus
{
    Disconnected,
    Connecting,
    Connected,
    Error,
    AlreadyConnected
}
