using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Core.Device.Network;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// Backs the unified Devices pane. Aggregates connected devices into a tile
/// grid and owns the inline settings drawer state. Delegates side-effecting
/// commands (connect, disconnect, reboot, firmware, network) to the shell
/// view-model so the existing service wiring is reused unchanged.
/// </summary>
public partial class DevicesPaneViewModel : ObservableObject, IDisposable
{
    private readonly DaqifiViewModel? _shell;
    private readonly Dispatcher _dispatcher;
    private bool _disposed;

    /// <summary>Device tiles in the order ConnectionManager returns them.</summary>
    public ObservableCollection<DeviceTileViewModel> Devices { get; } = [];

    /// <summary>
    /// The shell view-model, exposed so the drawer can bind directly to shell-owned
    /// state (firmware path/progress, logging mode, SD format) and commands
    /// (firmware upload, network apply) without a second DataContext hop.
    /// </summary>
    public DaqifiViewModel? Shell => _shell;

    [ObservableProperty] private bool _hasConnectedDevice;

    /// <summary>The status bar's count: "1 DEVICE CONNECTED", "2 DEVICES CONNECTED" (issue #772).</summary>
    public string ConnectedDevicesText =>
        Devices.Count == 1 ? "1 DEVICE CONNECTED" : $"{Devices.Count} DEVICES CONNECTED";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDevice))]
    [NotifyPropertyChangedFor(nameof(SelectedDeviceSupportsFirmwareUpdate))]
    [NotifyPropertyChangedFor(nameof(FirmwareUpdateUnavailableText))]
    [NotifyPropertyChangedFor(nameof(FirmwareReleaseNotesUri))]
    // The ceilings are announced before the rate on purpose — the generator raises these in
    // declaration order, and the slider bound to both would otherwise briefly see the incoming
    // position against the outgoing maximum. See MaxFrequencyHz.
    [NotifyPropertyChangedFor(nameof(MaxFrequencyHz))]
    [NotifyPropertyChangedFor(nameof(FrequencySliderMaximum))]
    [NotifyPropertyChangedFor(nameof(FrequencyHz))]
    [NotifyPropertyChangedFor(nameof(FrequencySliderPosition))]
    [NotifyPropertyChangedFor(nameof(SelectedDeviceHasFirmwareUpdate))]
    [NotifyPropertyChangedFor(nameof(SelectedDeviceFirmwareIsCurrent))]
    [NotifyPropertyChangedFor(nameof(FirmwareStatusText))]
    [NotifyPropertyChangedFor(nameof(UpdateFirmwareButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowsFirmwareUpdateButton))]
    [NotifyPropertyChangedFor(nameof(ShowsFirmwareReinstallButton))]
    [NotifyPropertyChangedFor(nameof(FirmwareFilePlaceholder))]
    [NotifyPropertyChangedFor(nameof(FirmwareFileCaption))]
    [NotifyPropertyChangedFor(nameof(ReinstallFirmwareButtonText))]
    private DeviceTileViewModel? _selectedTile;

    private DeviceDrawerSection? _sectionScrollPending;

    [ObservableProperty] private bool _isSettingsOpen;

    /// <summary>The underlying device of the tile shown in the settings drawer.</summary>
    public IStreamingDevice? SelectedDevice => SelectedTile?.Device;

    /// <summary>The line under NETWORK in the drawer: what the device's WiFi does now (issue #775).</summary>
    // Downstream-only: no upstream counterpart.
    public WifiStatusMonitor WifiStatus { get; }

    /// <summary>
    /// True when the app can update the firmware of the selected device: a Nyquist (issue #1634) or a custom
    /// board of DAQiFi, on USB.
    /// </summary>
    public bool SelectedDeviceSupportsFirmwareUpdate =>
        SelectedDevice is { ConnectionType: ConnectionType.Usb } && !IsOtherBoard;

    /// <summary>Why the drawer has no update controls, for a device without <see cref="SelectedDeviceSupportsFirmwareUpdate"/>.</summary>
    // Downstream-only: no upstream counterpart.
    public string FirmwareUpdateUnavailableText => IsOtherBoard
        ? FirmwareUpdateCoordinator.NotANyquistMessage
        : "Firmware updates require a USB connection.";

    /// <summary>True when the selected device is no board of DAQiFi, so no firmware is for it.</summary>
    private bool IsOtherBoard => SelectedDevice is { } device && !FirmwareUpdateCoordinator.TakesFiles(device);

    /// <summary>True when the newest release can go on the selected device, so the drawer may offer it.</summary>
    private bool HasReleases => SelectedDevice is null || FirmwareUpdateCoordinator.HasReleases(SelectedDevice);

    /// <summary>
    /// Sampling frequency shown in the drawer's FREQUENCY box and, at its nearest stop, on the
    /// slider. Reads straight off the device so the control reflects the real value, but writes go
    /// through the shell's guarded <c>SelectedStreamingFrequency</c> setter.
    /// </summary>
    /// <remarks>
    /// Reading the device live is only half of it: a read with nothing announcing it is a value
    /// the screen never re-reads. <see cref="SelectedTile"/> announces this, but a drawer left open
    /// on one device never changes tile — and the rate moves underneath it, because
    /// <c>StreamRate.PrepareStart</c> lowers it at the start of
    /// every session to what the enabled channel set can sustain (issue #282). So the selected
    /// device's own <c>StreamingFrequency</c> notification is followed too, in
    /// <see cref="OnSelectedDeviceStateChanged"/>.
    /// </remarks>
    public int FrequencyHz
    {
        get => SelectedDevice?.StreamingFrequency ?? 0;
        set
        {
            if (_shell == null || SelectedDevice == null) return;
            // The control is disabled during a firmware update (issue #643) and during logging
            // (issue #773); this covers a write that reaches the setter anyway, such as a pending
            // delayed binding update. The announcement moves the control back to the rate the
            // device holds.
            if (!CanChangeFrequency)
            {
                RaiseFrequencyChanged();
                return;
            }
            // A Slider writes its Value back when a falling Maximum coerces it, so this setter can
            // be reached carrying the rate the device already holds. That is not a change the user
            // asked for. Nor is a rate past the limit when the device is at the limit, or a rate below
            // 1 Hz, which the shell refuses: they must not restart a preview.
            if (value < 1 || Math.Min(value, MaxFrequencyHz) == SelectedDevice.StreamingFrequency) return;
            // The device takes the rate when its stream starts, so in a live preview the shell
            // stops the stream, writes the rate and starts the preview again (#876).
            if (_shell.IsPreviewing)
            {
                _shell.RestartPreview(() => _shell.SelectedStreamingFrequency = value);
            }
            else
            {
                _shell.SelectedStreamingFrequency = value;
            }
            RaiseFrequencyChanged();
        }
    }

    /// <summary>
    /// Whether the FREQUENCY slider and box accept a change: a device can take commands (no
    /// firmware update runs), no recording is active, and no start is waiting for the devices. A
    /// live preview does not lock the rate: a change restarts the preview (#876).
    /// </summary>
    /// <remarks>
    /// The rate cannot change while logging, and the shell refused it only after the slider had
    /// moved, with a modal error (issue #773). Disabled, the control cannot move at all, and
    /// <see cref="IsFrequencyLockedByLogging"/> shows the reason under it.
    /// <para>
    /// While a start waits for the devices (STARTING, #871), the shell cannot restart the preview:
    /// <see cref="DaqifiViewModel.RestartPreview"/> returns at once. So the control is disabled
    /// until the devices have answered, as the Channels tiles are.
    /// </para>
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public bool CanChangeFrequency =>
        CanUseDeviceActions() && !IsFrequencyLockedByLogging && _shell?.IsStartingRun != true;

    /// <summary>
    /// True while a recording (or a device logging to its SD card) holds the rate; shows "Stop
    /// recording to change the rate." A session keeps one rate. A live preview is not locked (#876).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public bool IsFrequencyLockedByLogging => _shell is { IsLogging: true, IsPreviewing: false };

    /// <summary>
    /// The drawer slider's position: the index of a <see cref="FrequencySliderStops"/> stop, from 0
    /// (1 Hz) to <see cref="FrequencySliderMaximum"/> (the device maximum).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public int FrequencySliderPosition
    {
        get => FrequencySliderStops.PositionOf(FrequencyHz, FrequencySliderStops.For(MaxFrequencyHz));
        set
        {
            // The slider also writes back a position the source gave it: a falling Maximum coerces
            // it, and a rate between two stops (typed 150 Hz) shows at the nearest stop. Neither is
            // a choice by the user, and a stop written for it would replace the typed rate.
            if (value == FrequencySliderPosition) return;
            FrequencyHz = FrequencySliderStops.RateAt(value, FrequencySliderStops.For(MaxFrequencyHz));
        }
    }

    /// <summary>The last slider position: the stop that is the device maximum.</summary>
    // Downstream-only: no upstream counterpart.
    public int FrequencySliderMaximum => FrequencySliderStops.For(MaxFrequencyHz).Length - 1;

    /// <summary>Tells the FREQUENCY box and slider to read the device's rate again.</summary>
    private void RaiseFrequencyChanged()
    {
        OnPropertyChanged(nameof(FrequencyHz));
        OnPropertyChanged(nameof(FrequencySliderPosition));
    }

    /// <summary>Tells the FREQUENCY control to read whether it is enabled again.</summary>
    private void RaiseFrequencyAvailabilityChanged()
    {
        OnPropertyChanged(nameof(IsFrequencyLockedByLogging));
        OnPropertyChanged(nameof(CanChangeFrequency));
    }

    /// <summary>
    /// Upper bound of the drawer's FREQUENCY slider: the rate the selected device advertises as
    /// its maximum, so the control offers exactly what the hardware will accept.
    /// </summary>
    /// <remarks>
    /// Read from the device rather than written down here. Core seeds
    /// <c>MaximumSampleRateHz</c> from its board table and the capability document read during connect
    /// replaces it with the device's own figure — 22000 Hz on the bench Nq1 (fw 3.7.2), against a
    /// board-table 1000. Both the wrapper's rate guard and Core's own validator bound against the
    /// same property, so a rate this slider can reach is one the device will take.
    /// <para>
    /// <see cref="SelectedTile"/> is a sufficient trigger: <c>ConnectionManager</c> only publishes a
    /// device once <c>Connect()</c> has returned, and that call hydrates the capability document
    /// before it returns — so no tile ever exists while the ceiling is still the bootstrap value,
    /// and a reconnect rebuilds the tile and re-selects it.
    /// </para>
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public int MaxFrequencyHz => SelectedDevice?.MaxStreamingFrequency ?? 1;

    #region Copy device info
    /// <summary>
    /// The text the drawer's "Copy device info" button puts on the clipboard, read when the button
    /// is clicked; null with no drawer open.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string? SelectedDeviceInfoText => SelectedDevice is { } device
        ? DeviceInfoText.Build(
            device.DevicePartNumber,
            device.FriendlyName,
            device.DeviceSerialNo,
            device.DeviceVersion,
            (device as AbstractStreamingDevice)?.Metadata.HardwareRevision,
            device.ConnectionType,
            device.DisplayIdentifier,
            Common.AppVersion.Semantic,
            Common.AppVersion.ShortBuildMetadata)
        : null;

    /// <summary>True for a few seconds after the device info was copied, to show "Copied".</summary>
    [ObservableProperty] private bool _deviceInfoCopied;

    // Counts confirmations, so the timer of an earlier copy does not hide the confirmation of a
    // later one, and a drawer switched to another device drops the old one.
    private int _deviceInfoCopiedCount;

    /// <summary>Times the "Copied" text. A test gives a clock that it moves.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Shows "Copied" beside the button for three seconds, like "Name saved" — but only while the
    /// drawer still shows <paramref name="copied"/>, the device whose info was copied. The
    /// clipboard write is asynchronous, and the drawer can move to another device before it ends.
    /// </summary>
    public async Task ShowDeviceInfoCopiedAsync(IStreamingDevice? copied)
    {
        if (copied is null || !ReferenceEquals(copied, SelectedDevice)) return;
        var count = ++_deviceInfoCopiedCount;
        DeviceInfoCopied = true;
        await Task.Delay(TimeSpan.FromSeconds(3), Clock);
        if (count == _deviceInfoCopiedCount) DeviceInfoCopied = false;
    }

    private void ClearDeviceInfoCopied()
    {
        _deviceInfoCopiedCount++;
        DeviceInfoCopied = false;
    }
    #endregion

    #region Firmware update availability (issue #569)
    /// <summary>
    /// The newest published firmware version, or an empty string until the version check has
    /// succeeded. Read from the shell, which announces it after every check.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string LatestFirmwareVersion => _shell?.Firmware.LatestFirmwareVersion ?? string.Empty;

    /// <summary>
    /// True when the selected device's own comparison with the newest version completed and found
    /// it older. The result is the one the version check also uses for the outdated-firmware
    /// notification.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public bool SelectedDeviceHasFirmwareUpdate => _shell?.Firmware.FirmwareComparisonFor(SelectedDevice) == true;

    /// <summary>
    /// True when the selected device's own comparison completed and found it not older. False
    /// before that comparison and when it failed: the drawer says "up to date" only after it checked.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public bool SelectedDeviceFirmwareIsCurrent => _shell?.Firmware.FirmwareComparisonFor(SelectedDevice) == false;

    /// <summary>
    /// One line at the top of the FIRMWARE section: the installed version, and either the newer
    /// version or "Firmware is up to date". Only the installed version while the newest is not known.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string FirmwareStatusText
    {
        get
        {
            if (SelectedDevice == null) return string.Empty;
            var reported = SelectedDevice.DeviceVersion;
            // A version the app cannot read is unknown, whether the device reported nothing or
            // reported text that is not a version (issue #583). The raw text stays as detail.
            // The firmware check compares neither, so neither gets "up to date" or "available".
            var installed = string.IsNullOrWhiteSpace(reported)
                ? "Installed version unknown."
                : !FirmwareVersion.TryParse(reported, out _)
                    ? $"Installed version unknown (the device reports \"{reported}\")."
                    : $"Installed {reported}.";
            if (SelectedDeviceHasFirmwareUpdate) return $"{installed} Version {LatestFirmwareVersion} is available.";
            if (SelectedDeviceFirmwareIsCurrent) return $"{installed} Firmware is up to date.";
            if (SelectedDeviceSupportsFirmwareUpdate && !HasReleases)
            {
                return $"{installed} {FirmwareUpdateCoordinator.NoReleaseMessage}";
            }

            return installed;
        }
    }

    /// <summary>
    /// The label of the drawer's update button, which says what the button will write: the chosen
    /// file, or the newest release by its version.
    /// </summary>
    /// <remarks>
    /// <c>FirmwareUpdateCoordinator.UploadFirmwareAsync</c> flashes the file when
    /// <c>FirmwareFilePath</c> is set and downloads the newest release when it is empty, so the
    /// label follows the same test.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public string UpdateFirmwareButtonText
    {
        get
        {
            if (HasFirmwareFile) return "UPDATE FROM FILE";
            if (SelectedDeviceHasFirmwareUpdate) return $"UPDATE TO {LatestFirmwareVersion}";
            return "UPDATE";
        }
    }

    /// <summary>
    /// Whether the drawer shows the primary update button (issue #774). Not for a device that
    /// already has the newest version: a write takes about a minute and can erase the WiFi
    /// settings, so the brightest control on the screen must not offer it. A chosen file is a
    /// deliberate choice, so the button is back for it. A Nyquist 2 or 3 has no release, so only a file
    /// brings the button.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public bool ShowsFirmwareUpdateButton => HasFirmwareFile || (!SelectedDeviceFirmwareIsCurrent && HasReleases);

    /// <summary>Whether the drawer shows the small button that installs the newest release again.</summary>
    // Downstream-only: no upstream counterpart.
    public bool ShowsFirmwareReinstallButton => !HasFirmwareFile && SelectedDeviceFirmwareIsCurrent && HasReleases;

    /// <summary>What an empty firmware file box means.</summary>
    // Downstream-only: no upstream counterpart.
    public string FirmwareFilePlaceholder => HasReleases ? "Newest release if empty" : "A file made for this board";

    /// <summary>The caption of the firmware file box.</summary>
    // Downstream-only: no upstream counterpart.
    public string FirmwareFileCaption => HasReleases ? "OR USE A FIRMWARE FILE (OPTIONAL)" : "FIRMWARE FILE";

    /// <summary>
    /// The label of the small secondary button that takes the place of the update button when the
    /// device already has the newest version (issue #774). It runs the same command, so the write
    /// still waits for the confirmation prompt. "REINSTALL" only when the installed version is the
    /// newest one: a device on a newer build would get an older version.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string ReinstallFirmwareButtonText =>
        FirmwareVersion.TryParse(SelectedDevice?.DeviceVersion, out var installed)
        && FirmwareVersion.TryParse(LatestFirmwareVersion, out var latest)
        && installed.CompareTo(latest) == 0
            ? $"REINSTALL {LatestFirmwareVersion}"
            : $"INSTALL {LatestFirmwareVersion}";

    private bool HasFirmwareFile => !string.IsNullOrWhiteSpace(_shell?.Firmware.FirmwareFilePath);

    /// <summary>
    /// The release-notes page of the newest version, or <c>null</c> when it is not known or not for the
    /// selected device.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public Uri? FirmwareReleaseNotesUri => HasReleases ? _shell?.Firmware.LatestFirmwareReleaseNotesUri : null;

    /// <summary>The text of the release-notes link.</summary>
    // Downstream-only: no upstream counterpart.
    public string FirmwareReleaseNotesText => $"Release notes for {LatestFirmwareVersion}";

    /// <summary>
    /// Raised after this pane opened a drawer for a <c>DaqifiViewModel.ShowFirmwareSection</c> or
    /// <c>ShowNetworkSection</c> request, so the view scrolls the drawer to that section. A request
    /// taken while the pane is being built happens before the view can subscribe; the view collects
    /// that one with <see cref="TakeSectionScrollRequest"/>.
    /// </summary>
    internal event EventHandler? DeviceSectionShown;

    /// <summary>
    /// Returns the section of a request the view has not yet scrolled to, once, or <c>null</c> when
    /// none is pending.
    /// </summary>
    internal DeviceDrawerSection? TakeSectionScrollRequest()
    {
        var pending = _sectionScrollPending;
        _sectionScrollPending = null;
        return pending;
    }

    private void OnShellDeviceSectionRequested(object? sender, EventArgs e) => OpenRequestedDeviceSection();

    /// <summary>
    /// Opens the drawer of the device the shell asked for, if it is connected. A device that left
    /// before the button was clicked has no tile, and the user stays on the Devices pane.
    /// </summary>
    private void OpenRequestedDeviceSection()
    {
        var request = _shell?.TakeDeviceSectionRequest();
        if (request == null) return;

        var tile = Devices.FirstOrDefault(d => DeviceSerials.SameDevice(d.Device.DeviceSerialNo, request.Serial));
        if (tile == null) return;

        OpenSettings(tile);
        _sectionScrollPending = request.Section;
        DeviceSectionShown?.Invoke(this, EventArgs.Empty);
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(FirmwareUpdateViewModel.LatestFirmwareVersion):
                OnPropertyChanged(nameof(LatestFirmwareVersion));
                OnPropertyChanged(nameof(FirmwareReleaseNotesText));
                RaiseFirmwareAvailabilityChanged();
                break;
            case nameof(FirmwareUpdateViewModel.LatestFirmwareReleaseNotesUri):
                OnPropertyChanged(nameof(FirmwareReleaseNotesUri));
                break;
            case nameof(FirmwareUpdateViewModel.FirmwareFilePath):
                OnPropertyChanged(nameof(UpdateFirmwareButtonText));
                OnPropertyChanged(nameof(ShowsFirmwareUpdateButton));
                OnPropertyChanged(nameof(ShowsFirmwareReinstallButton));
                break;
            case nameof(DaqifiViewModel.IsLogging):
            case nameof(DaqifiViewModel.IsPreviewing):
            case nameof(DaqifiViewModel.IsStartingRun):
                RaiseFrequencyAvailabilityChanged();
                break;
        }
    }

    private void RaiseFirmwareAvailabilityChanged()
    {
        OnPropertyChanged(nameof(SelectedDeviceHasFirmwareUpdate));
        OnPropertyChanged(nameof(SelectedDeviceFirmwareIsCurrent));
        OnPropertyChanged(nameof(FirmwareStatusText));
        OnPropertyChanged(nameof(UpdateFirmwareButtonText));
        OnPropertyChanged(nameof(ShowsFirmwareUpdateButton));
        OnPropertyChanged(nameof(ShowsFirmwareReinstallButton));
        OnPropertyChanged(nameof(ReinstallFirmwareButtonText));
        OnPropertyChanged(nameof(FirmwareFilePlaceholder));
        OnPropertyChanged(nameof(FirmwareFileCaption));
    }
    #endregion

    /// <summary>Opens the inline settings drawer for a device tile.</summary>
    public IRelayCommand<DeviceTileViewModel> OpenSettingsCommand { get; }

    /// <summary>Closes the inline settings drawer.</summary>
    public IRelayCommand CloseSettingsCommand { get; }

    /// <summary>Shows the Add-Device dialog via the shell view-model.</summary>
    public IRelayCommand AddDeviceCommand { get; }

    /// <summary>Disconnects the currently selected device and closes the drawer.</summary>
    public IRelayCommand DisconnectSelectedCommand { get; }

    /// <summary>Reboots the currently selected device.</summary>
    public IRelayCommand RebootSelectedCommand { get; }

    /// <summary>
    /// Writes the chosen logging-mode label ("Stream to App" or "Log to
    /// Device") to the shell. Parameterized so the XAML can wire both
    /// segmented-toggle RadioButtons to the same command.
    /// </summary>
    public IRelayCommand<string> SetLoggingModeCommand { get; }

    /// <summary>Creates the view-model bound to the shell view-model.</summary>
    public DevicesPaneViewModel(DaqifiViewModel? shell)
    {
        _shell = shell;
        // WPF Dispatcher.CurrentDispatcher → the ONE Avalonia UI dispatcher (VMs are
        // constructed on the UI thread, same assumption as upstream).
        _dispatcher = Dispatcher.UIThread;
        WifiStatus = new WifiStatusMonitor(shell?.NetworkSettings);

        // Not after Dispose: its own Clear must not announce to a view that is leaving.
        Devices.CollectionChanged += (_, _) =>
        {
            if (!_disposed) { OnPropertyChanged(nameof(ConnectedDevicesText)); }
        };

        OpenSettingsCommand = new RelayCommand<DeviceTileViewModel>(OpenSettings);
        CloseSettingsCommand = new RelayCommand(CloseSettings);
        AddDeviceCommand = new RelayCommand(AddDevice);
        DisconnectSelectedCommand = new AsyncRelayCommand(DisconnectSelectedAsync, CanUseDeviceActions);
        RebootSelectedCommand = new RelayCommand(RebootSelected, CanUseDeviceActions);
        SetLoggingModeCommand = new RelayCommand<string>(SetLoggingMode, _ => CanUseDeviceActions());

        if (_shell != null)
        {
            _shell.PropertyChanged += OnShellPropertyChanged;
            _shell.Firmware.PropertyChanged += OnShellPropertyChanged;
            _shell.DeviceSectionRequested += OnShellDeviceSectionRequested;
        }

        ConnectionManager.Instance.PropertyChanged += OnConnectionManagerPropertyChanged;
        ConnectionManager.Instance.FirmwareUpdateInProgressChanged += OnFirmwareUpdateInProgressChanged;
        Rebuild();
    }

    /// <summary>
    /// Shows the UPDATING state on the tile of the device being updated (issue #570).
    /// </summary>
    /// <remarks>
    /// The event comes from the <c>DeviceBeingUpdated</c> setter, which the firmware run can reach
    /// from a continuation thread, so this hops to the UI thread before it touches a tile — the
    /// same hop <see cref="OnConnectionManagerPropertyChanged"/> makes.
    /// </remarks>
    private void OnFirmwareUpdateInProgressChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess())
        {
            ApplyFirmwareUpdateState();
        }
        else
        {
            _dispatcher.Post(ApplyFirmwareUpdateState);
        }
    }

    /// <summary>
    /// Marks the tile whose device is <c>ConnectionManager.DeviceBeingUpdated</c> as updating, and
    /// every other tile as not. Read fresh each time, so a posted call that runs late applies the
    /// current state rather than the one that queued it.
    /// </summary>
    internal void ApplyFirmwareUpdateState()
    {
        if (_disposed) return;

        var updating = ConnectionManager.Instance.DeviceBeingUpdated;
        foreach (var tile in Devices)
        {
            tile.IsUpdatingFirmware = updating != null && ReferenceEquals(tile.Device, updating);
        }

        // Issue #538: DISCONNECT and REBOOT follow the same state. Issue #643: so does every other
        // drawer control that talks to the device.
        RaiseDeviceActionsChanged();
        OnPropertyChanged(nameof(DeviceActionsToolTip));

        // The shell owns APPLY NETWORK SETTINGS, SAVE NAME and BROWSE, and the drawer's status lines.
        _shell?.ApplyFirmwareUpdateState();
    }

    /// <summary>
    /// Condition of the drawer controls that talk to the device: a device is selected, and no
    /// firmware update is in progress (issues #538, #643). DISCONNECT and REBOOT dispose the
    /// connection that the update uses until it ends; the other controls send commands to a device
    /// that is in its bootloader. CANCEL UPDATE is the control that stops an update, and does not use
    /// this condition.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private bool CanUseDeviceActions() => DeviceCommandAvailability.IsAvailable(SelectedDevice);

    /// <summary>
    /// <see cref="CanUseDeviceActions"/> for the drawer controls that have no command: the LOGGING
    /// MODE buttons and the firmware-file box (issue #643). The FREQUENCY slider and box use
    /// <see cref="CanChangeFrequency"/>, which adds the logging condition (issue #773).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public bool CanUseDeviceCommands => CanUseDeviceActions();

    /// <summary>
    /// The tooltip of the drawer controls that <see cref="CanUseDeviceActions"/> disables: why they are
    /// disabled during a firmware update, and <c>null</c> (no tooltip) at other times.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string? DeviceActionsToolTip => DeviceCommandAvailability.ToolTip;

    /// <summary>Tells every control that uses <see cref="CanUseDeviceActions"/> to read it again.</summary>
    private void RaiseDeviceActionsChanged()
    {
        DisconnectSelectedCommand.NotifyCanExecuteChanged();
        RebootSelectedCommand.NotifyCanExecuteChanged();
        SetLoggingModeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanUseDeviceCommands));
        OnPropertyChanged(nameof(CanChangeFrequency));
    }

    partial void OnSelectedTileChanged(DeviceTileViewModel? oldValue, DeviceTileViewModel? newValue)
    {
        // Derived-property change notifications are declared via
        // [NotifyPropertyChangedFor] attributes above; the partial is only
        // for imperative work the source generator can't do.
        //
        // Follow the drawer's device from tile to tile. Rebuild() replaces every tile with a fresh
        // one over the same device and re-selects it, so this runs on a rebuild too and stays
        // balanced: one unsubscribe for each subscribe, against the same device instance.
        Unfollow(oldValue?.Device);
        Follow(newValue?.Device);

        // "Copied" was about the old device. A rebuild re-selects a fresh tile over the same device,
        // which keeps it.
        if (!ReferenceEquals(oldValue?.Device, newValue?.Device))
        {
            ClearDeviceInfoCopied();
            WifiStatus.Device = newValue?.Device;
        }

        RaiseDeviceActionsChanged();
    }

    private void Follow(IStreamingDevice? device)
    {
        if (device is INotifyPropertyChanged notifier)
        {
            notifier.PropertyChanged += OnSelectedDeviceStateChanged;
        }
    }

    private void Unfollow(IStreamingDevice? device)
    {
        if (device is INotifyPropertyChanged notifier)
        {
            notifier.PropertyChanged -= OnSelectedDeviceStateChanged;
        }
    }

    /// <summary>
    /// Keeps the open drawer's FREQUENCY readout on the rate its device is actually holding.
    /// </summary>
    /// <remarks>
    /// Raised on Core's callback thread when <c>HydrateDeviceMetadata</c> re-clamps the rate, and
    /// deliberately not marshalled: the only consumer is a binding, and Avalonia's
    /// <c>InpcPropertyAccessorPlugin</c> subscribes through <c>WeakEvents.ThreadSafePropertyChanged</c>,
    /// which performs the <c>CheckAccess()</c>-or-<c>Post</c> before the target is set (issue #264).
    /// The <see cref="_dispatcher"/> hop in <see cref="OnConnectionManagerPropertyChanged"/> stays:
    /// that one rebuilds the <see cref="Devices"/> collection, and <c>WeakEvents.CollectionChanged</c>
    /// does no such hop.
    /// </remarks>
    private void OnSelectedDeviceStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IStreamingDevice.StreamingFrequency))
        {
            RaiseFrequencyChanged();
        }
        else if (e.PropertyName == nameof(IStreamingDevice.DeviceVersion))
        {
            RaiseFirmwareAvailabilityChanged();
        }
        else if (e.PropertyName is nameof(IStreamingDevice.DeviceType) or nameof(IStreamingDevice.ProductName))
        {
            OnPropertyChanged(nameof(SelectedDeviceSupportsFirmwareUpdate));
            OnPropertyChanged(nameof(FirmwareUpdateUnavailableText));
            OnPropertyChanged(nameof(FirmwareReleaseNotesUri));
            RaiseFirmwareAvailabilityChanged();
        }
    }

    private void OnConnectionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConnectionManager.ConnectedDevices)) return;

        if (_dispatcher.CheckAccess())
        {
            Rebuild();
        }
        else
        {
            _dispatcher.Post(Rebuild);
        }
    }

    private void Rebuild()
    {
        if (_disposed) return;

        var openSerial = SelectedDevice?.DeviceSerialNo;

        foreach (var tile in Devices) tile.Dispose();
        Devices.Clear();

        foreach (var device in ConnectionManager.Instance.ConnectedDevices)
        {
            Devices.Add(new DeviceTileViewModel(device));
        }

        HasConnectedDevice = Devices.Count > 0;

        // The device list changes during an update (the device reconnects after the flash), and a
        // fresh tile must not lose the UPDATING state.
        ApplyFirmwareUpdateState();

        // Preserve drawer state across a rebuild if the device is still there;
        // otherwise close the drawer so it doesn't point at a removed device.
        if (IsSettingsOpen && openSerial != null)
        {
            var match = Devices.FirstOrDefault(d => DeviceSerials.SameDevice(d.Device.DeviceSerialNo, openSerial));
            if (match != null)
            {
                SelectedTile = match;
            }
            else
            {
                CloseSettings();
            }
        }

        // A notification's Update button can switch to the Devices tab, which builds this pane
        // (and so runs this) after the request was made. A request is taken at most once, so the
        // other rebuilds find none.
        OpenRequestedDeviceSection();
    }

    private void OpenSettings(DeviceTileViewModel? tile)
    {
        if (tile == null) return;
        SelectedTile = tile;
        // Keep the shell's SelectedDevice in sync so existing commands
        // (UploadFirmware, SetFriendlyName) operate on the
        // device the drawer is showing.
        if (_shell != null)
        {
            _shell.SelectedDevice = tile.Device;
            _shell.Firmware.SelectedDeviceSupportsFirmwareUpdate = SelectedDeviceSupportsFirmwareUpdate;
            // Seed the drawer's NAME edit buffer from the device's current friendly name and clear
            // any stale validation error from a previous drawer session.
            _shell.SeedPendingFriendlyName(tile.Device.FriendlyName);
            _shell.FriendlyNameError = null;
            _shell.NetworkSettings.StartOver();
        }
        IsSettingsOpen = true;
    }

    private void CloseSettings()
    {
        IsSettingsOpen = false;
        SelectedTile = null;
        // The drawer holds the UPDATE button, so a firmware update prepared from it ends with it
        // (#564). Rebuild also lands here when the drawer's device goes away.
        _shell?.Firmware.CancelFirmwareUpdatePreparation();
    }

    private void AddDevice()
    {
        if (_shell?.ShowConnectionDialogCommand.CanExecute(null) == true)
        {
            _shell.ShowConnectionDialogCommand.Execute(null);
        }
    }

    private async Task DisconnectSelectedAsync()
    {
        var device = SelectedDevice;
        if (device == null || _shell == null) return;
        if (_shell.DisconnectDeviceCommand.CanExecute(device))
        {
            await _shell.DisconnectDeviceCommand.ExecuteAsync(device);
            // The user cancelled the question about a recording on the SD card.
            if (device.IsLoggingToSdCard && ReferenceEquals(SelectedDevice, device) && _shell.ConnectedDevices.Contains(device)) { return; }
        }
        CloseSettings();
    }

    private void SetLoggingMode(string? mode)
    {
        // The shell setter takes the label, drives device SwitchMode, and
        // refuses a change while a session is ON (#536) — we just forward the click.
        if (string.IsNullOrEmpty(mode) || _shell == null) return;
        _shell.SelectedLoggingMode = mode;
    }

    private void RebootSelected()
    {
        var device = SelectedDevice;
        if (device == null || _shell == null) return;
        if (_shell.RebootDeviceCommand.CanExecute(device))
        {
            _shell.RebootDeviceCommand.Execute(device);
        }
    }

    /// <summary>Detaches the singleton subscription and disposes tiles.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // The pane is leaving the visual tree, and its prompt with it (#564).
        _shell?.Firmware.CancelFirmwareUpdatePreparation();
        ConnectionManager.Instance.PropertyChanged -= OnConnectionManagerPropertyChanged;
        ConnectionManager.Instance.FirmwareUpdateInProgressChanged -= OnFirmwareUpdateInProgressChanged;
        Unfollow(SelectedDevice);
        WifiStatus.Dispose();
        if (_shell != null)
        {
            _shell.PropertyChanged -= OnShellPropertyChanged;
            _shell.Firmware.PropertyChanged -= OnShellPropertyChanged;
            _shell.DeviceSectionRequested -= OnShellDeviceSectionRequested;
        }

        foreach (var tile in Devices) tile.Dispose();
        Devices.Clear();

        GC.SuppressFinalize(this);
    }
}
