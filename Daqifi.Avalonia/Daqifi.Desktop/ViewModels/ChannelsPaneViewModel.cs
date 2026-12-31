using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Channel;
using Daqifi.Sensors;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Brush = Avalonia.Media.IBrush;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// Backs the unified Channels pane. Aggregates channels across every
/// connected device into AI/DI/DO sections, drives the 10 Hz live-value
/// refresh, and owns the inline settings drawer state.
/// </summary>
public partial class ChannelsPaneViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer _valueRefreshTimer;
    private bool _disposed;

    /// <summary>
    /// Channel → owning device, captured while <see cref="Rebuild"/> walks each connected device's
    /// channels. Owner lookups read this map instead of re-scanning DataChannels (mutated off the UI
    /// thread by AbstractStreamingDevice.SyncChannelsFromCore). Keyed by reference identity so it
    /// stays correct even when a channel mutates fields that participate in its value hash.
    /// </summary>
    private readonly Dictionary<IChannel, Daqifi.Desktop.Device.IStreamingDevice> _channelOwners =
        new(ReferenceComparer<IChannel>.Instance);

    /// <summary>
    /// The connected devices <see cref="Rebuild"/> subscribed to, so a new
    /// <see cref="Daqifi.Desktop.Device.IStreamingDevice.ShortLabel"/> (a rename in the device
    /// drawer) reaches the header, the chips and the tiles without a reconnect (issue #816).
    /// </summary>
    private readonly List<INotifyPropertyChanged> _labelSources = [];

    /// <summary>How the pane reaches the UI thread, which owns its tiles.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    /// <summary>
    /// The channel changes taken while the shell starts a live preview (#1168, #1255): for each channel, the
    /// active state the user asked for. The tiles show it at once, and
    /// <see cref="ApplyQueuedChanges"/> applies it in one restart when the start ends. Keyed by
    /// reference, as <see cref="_channelOwners"/> is, so a rebuild during the start keeps it.
    /// </summary>
    private readonly Dictionary<IChannel, bool> _queuedActive = new(ReferenceComparer<IChannel>.Instance);

    /// <summary>
    /// Fires at the refresh cadence so tiles can re-read their live value
    /// without each tile owning its own timer.
    /// </summary>
    public event EventHandler? ValueRefresh;

    /// <summary>Analog input tiles aggregated across every connected device.</summary>
    public ObservableCollection<ChannelTileViewModel> AnalogInputs { get; } = [];

    /// <summary>Digital input tiles aggregated across every connected device.</summary>
    public ObservableCollection<ChannelTileViewModel> DigitalInputs { get; } = [];

    /// <summary>Digital output tiles aggregated across every connected device.</summary>
    public ObservableCollection<ChannelTileViewModel> DigitalOutputs { get; } = [];

    /// <summary>The analog outputs of every connected device. Most boards have none.</summary>
    // Downstream-only: no upstream counterpart.
    public ObservableCollection<AnalogOutputViewModel> AnalogOutputs { get; } = [];

    /// <summary>
    /// Display names of every connected device, shown as chips in the header
    /// when more than one device is connected. Populated in the order
    /// returned by <see cref="ConnectionManager.ConnectedDevices"/>.
    /// </summary>
    public ObservableCollection<string> ConnectedDeviceNames { get; } = [];

    [ObservableProperty] private bool _hasConnectedDevice;
    [ObservableProperty] private bool _hasMultipleDevices;
    [ObservableProperty] private string _deviceName = "";
    [ObservableProperty] private int _activeAnalogCount;
    [ObservableProperty] private int _totalAnalogCount;
    [ObservableProperty] private int _activeDigitalInCount;
    [ObservableProperty] private int _totalDigitalInCount;
    [ObservableProperty] private int _activeDigitalOutCount;
    [ObservableProperty] private int _totalDigitalOutCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveChannelSummary))]
    private int _totalActive;

    public string ActiveChannelSummary => TotalActive == 1 ? "1 CHANNEL ACTIVE" : $"{TotalActive} CHANNELS ACTIVE";

    [ObservableProperty] private IChannel? _selectedChannel;

    /// <summary>
    /// The device that owns <see cref="SelectedChannel"/>, while the settings drawer is
    /// open. Exposes device-level settings the drawer edits alongside the channel — the
    /// device-wide PWM frequency (issue #664).
    /// </summary>
    [ObservableProperty] private Daqifi.Desktop.Device.IStreamingDevice? _selectedDevice;

    [ObservableProperty] private bool _isSettingsOpen;

    /// <summary>
    /// True while a run is on that the pane cannot change channels in: a recording, or any run
    /// when no <see cref="IChannelSelectionHost"/> can restart a preview. While true, channel
    /// activation, select-all, and clear-all are disabled — the device refuses a channel change
    /// while it streams, and a session keeps one channel set.
    /// </summary>
    /// <remarks>
    /// In a live preview with a host the selection stays open: a change restarts the preview
    /// with the new channel set (#859).
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStopRecording))]
    [NotifyPropertyChangedFor(nameof(SelectionLockedText))]
    [NotifyPropertyChangedFor(nameof(ShowSelectionLockNotice))]
    private bool _isSelectionLocked;

    /// <summary>
    /// True while the phone shell starts a device off the UI thread (#887). The selection is
    /// locked then too: the shell has already chosen the channels it plots and counts.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionLockedText))]
    [NotifyPropertyChangedFor(nameof(InputModeHint))]
    [NotifyPropertyChangedFor(nameof(ShowSelectionLockNotice))]
    private bool _isStreamStarting;

    /// <summary>
    /// The pane shows the lock (the banner, and the dimmed tiles on the desktop): the tiles take no
    /// tap now and do not keep it for later. During the start of a live preview the tiles still take
    /// taps (#1168, #1255), so the lock would say something false, and on the phone the banner would
    /// push the list down for the half second of the start. During the start of a recording the
    /// desktop shows it too: there the tiles refuse a click, and before #1255 they looked enabled.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public bool ShowSelectionLockNotice => !CanTakeChange;

    /// <summary>Why the selection is locked, for the lock banner.</summary>
    // Downstream-only: no upstream counterpart.
    public string SelectionLockedText => IsStreamStarting || _host?.IsStartingRun == true
        ? "STARTING \u00B7 SELECTION LOCKED"
        : "RECORDING \u00B7 SELECTION LOCKED";

    /// <summary>
    /// The live preview stopped because the last input went off, and the next input starts it again
    /// (#1340). The notice says so. Read again on each value refresh, because START, STOP and a
    /// disconnect end the wait outside this pane.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    [ObservableProperty] private bool _isWaitingForInput;

    // Downstream-only: no upstream counterpart.
    public string WaitingForInputText => "No input channel is on, so the stream stopped. Turn one on to continue.";

    private void RefreshWaitingForInput() =>
        IsWaitingForInput = _host?.IsPreviewWaitingForInput == true && ActiveAnalogCount + ActiveDigitalInCount == 0;

    /// <summary>
    /// The shell's run controls, or null when the pane has no shell (the phone, and tests that do
    /// not need one). Without it a preview locks the selection as a recording does.
    /// </summary>
    private readonly IChannelSelectionHost? _host;

    /// <summary>The footer shows STOP RECORDING: the selection is locked and a shell can stop it.</summary>
    public bool CanStopRecording => IsSelectionLocked && _host != null;

    /// <summary>
    /// The palette shown in the settings drawer. It is the same palette new channels are
    /// coloured from, so the drawer's "current colour" ring always finds the channel's colour
    /// (issue #430). Exposed as an instance property so the binding resolves it via the
    /// DataContext.
    /// </summary>
    public Brush[] Palette => ChannelColorManager.Instance.Brushes;

    /// <summary>Toggles the clicked channel between active and inactive.</summary>
    public IRelayCommand<ChannelTileViewModel> ToggleChannelCommand { get; }

    /// <summary>Activates every channel in a section ("AI", "DI", or "DO").</summary>
    public IRelayCommand<string> SelectAllCommand { get; }

    /// <summary>Deactivates every channel across all sections.</summary>
    public IRelayCommand ClearAllCommand { get; }

    /// <summary>Opens the inline settings drawer for a channel.</summary>
    public IRelayCommand<ChannelTileViewModel> OpenSettingsCommand { get; }

    /// <summary>Closes the inline settings drawer.</summary>
    public IRelayCommand CloseSettingsCommand { get; }

    /// <summary>Sets the selected channel's plot color.</summary>
    public IRelayCommand<Brush> SetColorCommand { get; }

    /// <summary>The footer's STOP RECORDING, shown while a recording locks the selection (#859).</summary>
    // Downstream-only: no upstream counterpart.
    public IRelayCommand StopRecordingCommand { get; }

    /// <summary>Creates the view-model with no shell: every run locks the selection.</summary>
    public ChannelsPaneViewModel() : this(null)
    {
    }

    /// <summary>Creates the view-model and begins watching for connected devices.</summary>
    /// <param name="host">The shell that can restart a live preview, or null.</param>
    public ChannelsPaneViewModel(IChannelSelectionHost? host)
    {
        _host = host;
        ToggleChannelCommand = new RelayCommand<ChannelTileViewModel>(
            tile => ChangeSelection(tile == null ? [] : [tile]), _ => CanTakeChange);
        SelectAllCommand = new RelayCommand<string>(SelectAll, _ => CanTakeChange);
        ClearAllCommand = new RelayCommand(ClearAll, () => CanTakeChange);
        StopRecordingCommand = new RelayCommand(() => _host?.StopRecording(), () => CanStopRecording);
        OpenSettingsCommand = new RelayCommand<ChannelTileViewModel>(OpenSettings);
        CloseSettingsCommand = new RelayCommand(CloseSettings);
        SetColorCommand = new RelayCommand<Brush>(SetColor);

        _valueRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _valueRefreshTimer.Tick += OnValueRefreshTick;
        _valueRefreshTimer.Start();

        ConnectionManager.Instance.PropertyChanged += OnConnectionManagerPropertyChanged;
        LoggingManager.Instance.PropertyChanged += OnLoggingManagerPropertyChanged;
        StreamStartInProgress.Changed += OnStreamStartChanged;
        IsStreamStarting = StreamStartInProgress.IsActive;
        if (_host is INotifyPropertyChanged observableHost)
        {
            observableHost.PropertyChanged += OnHostPropertyChanged;
        }
        IsSelectionLocked = ReadSelectionLocked();
        Rebuild();
    }

    partial void OnIsSelectionLockedChanged(bool value)
    {
        NotifySelectionCommandsChanged();
        StopRecordingCommand.NotifyCanExecuteChanged();
    }

    private void NotifySelectionCommandsChanged()
    {
        OnPropertyChanged(nameof(IsInputModeLocked));
        OnPropertyChanged(nameof(InputModeHint));
        ToggleChannelCommand.NotifyCanExecuteChanged();
        SelectAllCommand.NotifyCanExecuteChanged();
        ClearAllCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// The tiles, SELECT ALL and CLEAR ALL take a change: the selection is not locked, and the
    /// shell is not still starting a run (#871), which it could not restart for the change.
    /// </summary>
    private bool CanChangeSelection => !IsSelectionLocked && _host?.IsStartingRun != true;

    /// <summary>
    /// The shell starts a live preview: a change cannot go to the device now, but it can wait for
    /// the start to end. Without this the tiles refused every tap during the start, and a second
    /// quick tap was lost: on the phone (#1168), and on the desktop, where a click restarts the
    /// preview and 25 of 30 fast clicks were lost (#1255). A recording or a device log start keeps
    /// the lock. The phone marks its start with <see cref="StreamStartInProgress"/> and the desktop
    /// with <see cref="IChannelSelectionHost.IsStartingRun"/>; the end of either applies the queue.
    /// </summary>
    private bool CanQueueChange =>
        _host?.IsStartingPreview == true && (IsStreamStarting || _host.IsStartingRun);

    /// <summary>The tiles, SELECT ALL and CLEAR ALL take a tap: now, or when the start ends.</summary>
    private bool CanTakeChange => CanChangeSelection || CanQueueChange;

    partial void OnIsStreamStartingChanged(bool value) => NotifySelectionCommandsChanged();

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IChannelSelectionHost.IsStartingRun))
        {
            UiThread.RunOrPost(() =>
            {
                NotifySelectionCommandsChanged();
                OnPropertyChanged(nameof(ShowSelectionLockNotice));
                OnPropertyChanged(nameof(SelectionLockedText));
                if (_host?.IsStartingRun != true && _queuedActive.Count > 0)
                {
                    // Posted, as on the phone: the desktop shell completes the start (FinishStart)
                    // after IsStartingRun ends, and the change must see the preview running (#1255).
                    UiThread.Post(ApplyQueuedChanges);
                }
            });
        }
    }

    // Changing a selected input to output or PWM removes a source from the recording just
    // like deselecting its tile (#1082). An already open drawer must follow the same lock,
    // including the interval when the shell is still starting. Existing outputs stay usable.
    public bool IsInputModeLocked => !CanChangeSelection
        && SelectedChannel is { IsDigital: true, IsOutput: false, IsPwmEnabled: false } channel
        && (channel.IsActive || LoggingManager.Instance.SubscribedChannels.Contains(channel));

    public string InputModeHint => IsStreamStarting || _host?.IsStartingRun == true
        ? "Wait for startup to finish before changing this input."
        : "Stop recording to change this input’s mode.";

    // Recheck when the binding writes, too. An input event can already be on its way when
    // the run starts. Reflect the state the device actually accepted back to both drawers.
    public bool SelectedPinIsOutput
    {
        get => SelectedChannel?.IsOutput == true;
        set
        {
            if (!IsInputModeLocked && SelectedChannel is { IsDigital: true } channel)
            {
                channel.IsOutput = value;
            }
            OnPropertyChanged();
        }
    }

    public bool SelectedPinUsesPwm
    {
        get => SelectedChannel?.IsPwmEnabled == true;
        set
        {
            if (!IsInputModeLocked && SelectedChannel is { IsPwmCapable: true } channel)
            {
                channel.IsPwmEnabled = value;
            }
            OnPropertyChanged();
        }
    }

    partial void OnSelectedChannelChanged(IChannel? value)
    {
        SensorSetup = null;
        RefreshPinMode();
    }

    /// <summary>The sensor setup of <see cref="SelectedChannel"/> while it is open, or null.</summary>
    [ObservableProperty] private SensorSetupViewModel? _sensorSetup;

    [RelayCommand]
    private void OpenSensorSetup()
    {
        if (SelectedChannel is not { IsAnalog: true } channel) { return; }
        var setup = new SensorSetupViewModel(channel);
        setup.Closed += (_, _) => SensorSetup = null;
        SensorSetup = setup;
    }

    private void RefreshPinMode()
    {
        OnPropertyChanged(nameof(IsInputModeLocked));
        OnPropertyChanged(nameof(SelectedPinIsOutput));
        OnPropertyChanged(nameof(SelectedPinUsesPwm));
    }

    /// <summary>A run locks the selection unless it is a preview that the host can restart.</summary>
    private bool ReadSelectionLocked() =>
        StreamStartInProgress.IsActive
        || (LoggingManager.Instance.Active && !(LoggingManager.Instance.IsPreview && _host != null));

    /// <summary>A device start began or ended off the UI thread (#887).</summary>
    // Downstream-only: no upstream counterpart.
    private void OnStreamStartChanged() =>
        UiThread.RunOrPost(() =>
        {
            IsStreamStarting = StreamStartInProgress.IsActive;
            IsSelectionLocked = ReadSelectionLocked();
            if (!IsStreamStarting && _queuedActive.Count > 0)
            {
                // Posted: the shell completes the start (IsStreaming) after the start ends, and the
                // change must see the preview running to restart it.
                UiThread.Post(ApplyQueuedChanges);
            }
        });

    private void OnLoggingManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LoggingManager.Active) or nameof(LoggingManager.IsPreview))
        {
            // Marshal to the UI thread — Active can be toggled from background
            // threads (e.g., disk-space monitor stopping a session).
            UiThread.RunOrPost(() => IsSelectionLocked = ReadSelectionLocked());
        }
    }

    private void OnValueRefreshTick(object? sender, EventArgs e)
    {
        ValueRefresh?.Invoke(this, EventArgs.Empty);
        foreach (var output in AnalogOutputs) { output.Refresh(); }
        RefreshWaitingForInput();
    }

    private void OnConnectionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionManager.ConnectedDevices))
        {
            // Marshal to the UI thread — ConnectedDevices can change from a background
            // thread (the mobile USB connector registers off-thread), and Rebuild
            // mutates Avalonia-bound collections which must be touched on the UI
            // thread. Matches OnLoggingManagerPropertyChanged and the Devices/DeviceLogs
            // handlers; on desktop (already UI-thread) CheckAccess short-circuits so
            // there's no behavior change (adversarial audit hardening).
            UiThread.RunOrPost(Rebuild);
        }
    }

    /// <summary>
    /// Rebuilds when a connected device's short label changes, because the header, the chips and
    /// every tile show it (issue #816). The change can arrive on Core's receive thread (a status
    /// frame carries the friendly name), so the rebuild is marshalled like the one above.
    /// </summary>
    private void OnDeviceLabelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Daqifi.Desktop.Device.IStreamingDevice.ShortLabel))
        {
            UiThread.RunOrPost(Rebuild);
        }
    }

    /// <summary>Detaches every <see cref="OnDeviceLabelChanged"/> subscription.</summary>
    private void UnwatchLabels()
    {
        foreach (var source in _labelSources)
        {
            source.PropertyChanged -= OnDeviceLabelChanged;
        }
        _labelSources.Clear();
    }

    /// <summary>
    /// Called by a tile when its channel's direction/output flips, so the
    /// tile can be re-shelved into the right section and its stripe/label
    /// updated. Deferred to the dispatcher to avoid mutating collections
    /// during the channel's own PropertyChanged notification.
    /// </summary>
    /// <remarks>
    /// Coalesced, and it builds the tiles again only if one is on the wrong shelf. A status message
    /// raises the direction and the PWM state of every digital channel, mostly with no change, and
    /// one rebuild for each stopped the window after a reconnect of several boards.
    /// </remarks>
    internal void RequestSectionReshuffle()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _reshufflePending, 1) == 1) return;

        UiThread.Post(() =>
        {
            Volatile.Write(ref _reshufflePending, 0);
            if (_disposed) return;
            if (IsEveryTileOnItsShelf())
            {
                // The open drawer shows the PWM state too, which can change with no move.
                RecomputeCounts();
                return;
            }
            Rebuild();
        }, DispatcherPriority.Background);
    }

    /// <summary>1 while a check posted by <see cref="RequestSectionReshuffle"/> has not run yet.</summary>
    private int _reshufflePending;

    private bool IsEveryTileOnItsShelf() =>
        new[] { AnalogInputs, DigitalInputs, DigitalOutputs }.All(shelf => shelf.All(t => ShelfOf(t.Channel) == shelf));

    /// <summary>The section that shows <paramref name="channel"/>, or null for an analog output.</summary>
    private ObservableCollection<ChannelTileViewModel>? ShelfOf(IChannel channel)
    {
        if (channel.IsAnalog)
        {
            return channel.Direction == ChannelDirection.Input ? AnalogInputs : null;
        }

        if (!channel.IsDigital) return null;

        // A PWM-active channel drives its pin regardless of the stored
        // direction, so it shelves with the outputs (issue #664).
        return channel.Direction == ChannelDirection.Output || channel.IsPwmEnabled ? DigitalOutputs : DigitalInputs;
    }

    /// <summary>
    /// Called by a tile when its channel's active state changes, which Core 2.0 can record after
    /// the toggle that asked for it has returned. Recomputes the section counts on the UI thread.
    /// </summary>
    /// <remarks>
    /// Posted, never run inline: the change can arrive on Core's receive thread (a status reply
    /// re-syncs the channels), where reading the tile collections races a rebuild on the UI thread
    /// (review of PR #706). Coalesced, so a status reply that touches every tile costs one recount.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    internal void RequestCountsRefresh()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _countsRefreshPending, 1) == 1) return;

        UiThread.Post(() =>
        {
            Volatile.Write(ref _countsRefreshPending, 0);
            if (!_disposed) RecomputeCounts();
        }, DispatcherPriority.Background);
    }

    /// <summary>1 while a recount posted by <see cref="RequestCountsRefresh"/> has not run yet.</summary>
    private int _countsRefreshPending;

    private void Rebuild()
    {
        if (_disposed) return;

        DisposeTiles(AnalogInputs);
        DisposeTiles(DigitalInputs);
        DisposeTiles(DigitalOutputs);
        AnalogOutputs.Clear();
        ConnectedDeviceNames.Clear();
        _channelOwners.Clear();
        UnwatchLabels();

        // The short label: the name the Devices tile, the legend and the Device Logs picker show
        // (issue #816). Upstream shows Name: the part number over USB, the host name over WiFi.
        var devices = ConnectionManager.Instance.ConnectedDevices.ToList();
        HasConnectedDevice = devices.Count > 0;
        HasMultipleDevices = devices.Count > 1;
        DeviceName = devices.FirstOrDefault()?.ShortLabel ?? "";

        foreach (var device in devices)
        {
            ConnectedDeviceNames.Add(device.ShortLabel);
            if (device is INotifyPropertyChanged labelSource)
            {
                labelSource.PropertyChanged += OnDeviceLabelChanged;
                _labelSources.Add(labelSource);
            }

            // By hardware place, not by name: a renamed AI0 stays first (#1038).
            foreach (var channel in ChannelOrder.ByHardwarePlace(device.DataChannels.ToList()))
            {
                _channelOwners[channel] = device;
                ShelfOf(channel)?.Add(new ChannelTileViewModel(channel, this, DeviceLabels.InPieces(device), HasMultipleDevices));
            }

            foreach (var output in device.AnalogOutputs)
            {
                AnalogOutputs.Add(new AnalogOutputViewModel(
                    device, output.ChannelNumber, DeviceLabels.InPieces(device), HasMultipleDevices));
            }
        }
        RecomputeCounts();
        SyncSettingsDrawer();
    }

    /// <summary>
    /// Preserves the settings drawer across a rebuild while the channel it shows is still owned by a
    /// connected device, and closes it otherwise so it cannot sit over an empty pane pointing at gone
    /// hardware (issue #765). Ownership is resolved by object identity (not DeviceSerialNo — a blank
    /// serial is a real state here, so a string match can resolve to the wrong device or none): a
    /// metadata re-sync keeps the existing channel instance, and disconnecting empties DataChannels
    /// outright, so a channel absent from _channelOwners after a rebuild is one no connected device owns.
    /// </summary>
    private void SyncSettingsDrawer()
    {
        if (!IsSettingsOpen) return;

        var owner = SelectedChannel == null ? null : FindOwningDevice(SelectedChannel);
        if (owner == null)
        {
            CloseSettings();
            return;
        }

        // The drawer edits device-scoped state too (the device-wide PWM frequency), so point it at
        // the device that provably owns the channel.
        SelectedDevice = owner;
    }

    private static void DisposeTiles(ObservableCollection<ChannelTileViewModel> tiles)
    {
        foreach (var tile in tiles) tile.Dispose();
        tiles.Clear();
    }

    private void RecomputeCounts()
    {
        ActiveAnalogCount = AnalogInputs.Count(t => t.IsActive);
        TotalAnalogCount = AnalogInputs.Count;
        ActiveDigitalInCount = DigitalInputs.Count(t => t.IsActive);
        TotalDigitalInCount = DigitalInputs.Count;
        ActiveDigitalOutCount = DigitalOutputs.Count(t => t.IsActive);
        TotalDigitalOutCount = DigitalOutputs.Count;
        TotalActive = ActiveAnalogCount + ActiveDigitalInCount + ActiveDigitalOutCount;
        RefreshWaitingForInput();
        // Tiles request this recount after an activation or direction change, including
        // changes that Core reported after the command returned.
        if (SelectedChannel != null) RefreshPinMode();
    }

    private void ToggleChannel(ChannelTileViewModel? tile)
    {
        if (tile == null) return;
        var channel = tile.Channel;
        var device = FindOwningDevice(channel);
        if (device == null) return;
        // The device refuses a channel change while it streams (#898). Leave the logger's
        // subscriptions as they are too, so they keep matching what the device streams.
        if (device is AbstractStreamingDevice { IsStreaming: true }) return;

        if (channel.IsActive)
        {
            LoggingManager.Instance.Unsubscribe(channel);
            device.RemoveChannel(channel);
        }
        else
        {
            device.AddChannel(channel);
            LoggingManager.Instance.Subscribe(channel);
        }
        RecomputeCounts();
    }

    private void SelectAll(string? section)
    {
        IEnumerable<ChannelTileViewModel> tiles = section switch
        {
            "AI" => AnalogInputs,
            "DI" => DigitalInputs,
            "DO" => DigitalOutputs,
            _ => [],
        };
        ChangeSelection(tiles.Where(t => !t.IsActive).ToList());
    }

    private void ClearAll()
    {
        ChangeSelection(AllTiles.Where(t => t.IsActive).ToList());
    }

    private IEnumerable<ChannelTileViewModel> AllTiles => AnalogInputs.Concat(DigitalInputs).Concat(DigitalOutputs);

    /// <summary>The active state the user asked for during a preview start, or null (#1168).</summary>
    internal bool? QueuedActive(IChannel channel) =>
        _queuedActive.TryGetValue(channel, out var active) ? active : null;

    /// <summary>
    /// Toggles <paramref name="tiles"/>: now, or, while the shell starts a live preview, when the
    /// start ends (#1168, #1255). A queued tap shows on its tile at once, and a second tap on the same tile
    /// takes the first one back. A tap that comes after the start ended but before the posted
    /// <see cref="ApplyQueuedChanges"/> runs joins the queue too: it toggles what the tile shows, and
    /// the device does not have that state yet (review of PR #1169).
    /// </summary>
    private void ChangeSelection(IReadOnlyList<ChannelTileViewModel> tiles)
    {
        if (!CanQueueChange && _queuedActive.Count == 0)
        {
            ApplyChannelChange(tiles);
            return;
        }

        foreach (var tile in tiles)
        {
            _queuedActive[tile.Channel] = !tile.IsActive;
            tile.NotifyActiveChanged();
        }
        RecomputeCounts();
    }

    /// <summary>
    /// Applies the taps taken during a preview start, in one restart (#1168, #1255). Waits for a later start
    /// if one began. Drops them if the run that started locks the selection.
    /// </summary>
    private void ApplyQueuedChanges()
    {
        if (_disposed || _queuedActive.Count == 0 || CanQueueChange) return;

        var queued = AllTiles.Where(t => _queuedActive.ContainsKey(t.Channel)).ToList();
        var changed = queued.Where(t => _queuedActive[t.Channel] != t.Channel.IsActive).ToList();
        _queuedActive.Clear();
        foreach (var tile in queued) tile.NotifyActiveChanged();

        if (CanChangeSelection)
        {
            ApplyChannelChange(changed);
        }
        RecomputeCounts();
    }

    /// <summary>
    /// Toggles <paramref name="tiles"/>. In a live preview the shell stops the stream around the
    /// whole change and starts it again: once for the user's action, not once for each channel,
    /// because the device refuses a channel change while it streams (#859).
    /// </summary>
    private void ApplyChannelChange(IReadOnlyList<ChannelTileViewModel> tiles)
    {
        if (tiles.Count == 0) return;

        void Apply()
        {
            foreach (var tile in tiles) ToggleChannel(tile);
        }

        if (_host is { IsPreviewRunning: true } or { IsPreviewWaitingForInput: true })
        {
            _host.RestartPreview(Apply);
            RefreshWaitingForInput();
        }
        else
        {
            Apply();
        }
    }

    private void OpenSettings(ChannelTileViewModel? tile)
    {
        if (tile == null) return;
        SelectedChannel = tile.Channel;
        SelectedDevice = FindOwningDevice(tile.Channel);
        IsSettingsOpen = true;
    }

    /// <summary>
    /// Resolves the connected device that owns <paramref name="channel"/>, from the map
    /// <see cref="Rebuild"/> captured. Returns null once the owning device has left
    /// <see cref="ConnectionManager.ConnectedDevices"/>. Keyed by identity rather than
    /// <see cref="IChannel.DeviceSerialNo"/> (see <see cref="SyncSettingsDrawer"/> for why).
    /// </summary>
    private Daqifi.Desktop.Device.IStreamingDevice? FindOwningDevice(IChannel channel)
    {
        var owner = _channelOwners.GetValueOrDefault(channel);
        if (owner == null)
        {
            return null;
        }

        // The map is only refreshed on Rebuild, so between a disconnect and the next Rebuild it can
        // still hold a device that has left ConnectedDevices. Confirm the owner is still connected so
        // a caller racing a disconnect (ToggleChannel/OpenSettings on a not-yet-removed tile) never
        // acts on gone hardware — this restores the null the old live serial scan returned. ToList()
        // scans a point-in-time copy rather than the live list, which (per the original lookup's own
        // note) mutates during connect/disconnect flows. Membership is by reference identity, not
        // IStreamingDevice's value Equals: if this owner disconnected and a value-equal instance
        // reconnected in the same window, a value match would resolve the gone owner as still present,
        // defeating the freshness check (and the ownership map is identity-keyed).
        return ConnectionManager.Instance.ConnectedDevices.ToList().Any(d => ReferenceEquals(d, owner))
            ? owner
            : null;
    }

    private void CloseSettings()
    {
        IsSettingsOpen = false;
        SelectedChannel = null;
        SelectedDevice = null;
    }

    private void SetColor(Brush? brush)
    {
        if (SelectedChannel == null || brush == null) return;
        SelectedChannel.ChannelColorBrush = brush;
    }

    /// <summary>
    /// Stops the refresh timer, detaches the singleton subscription, and
    /// disposes every tile. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queuedActive.Clear();

        _valueRefreshTimer.Stop();
        _valueRefreshTimer.Tick -= OnValueRefreshTick;
        ConnectionManager.Instance.PropertyChanged -= OnConnectionManagerPropertyChanged;
        LoggingManager.Instance.PropertyChanged -= OnLoggingManagerPropertyChanged;
        StreamStartInProgress.Changed -= OnStreamStartChanged;
        if (_host is INotifyPropertyChanged observableHost)
        {
            observableHost.PropertyChanged -= OnHostPropertyChanged;
        }
        UnwatchLabels();

        DisposeTiles(AnalogInputs);
        DisposeTiles(DigitalInputs);
        DisposeTiles(DigitalOutputs);

        GC.SuppressFinalize(this);
    }
}
