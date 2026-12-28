using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.View;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Desktop.ViewModels;

/// <summary>What <see cref="FirmwareUpdateViewModel"/> needs from the shell. The shell also owns its dialogs.</summary>
internal interface IFirmwareUpdateShell
{
    /// <summary>The device whose drawer is open.</summary>
    IStreamingDevice? SelectedDevice { get; }

    /// <summary>The app reads the version of a WiFi module on connect only in debug mode.</summary>
    bool IsDebugModeEnabled { get; }

    /// <summary>A run is on, or starts now.</summary>
    bool IsDeviceSetupLockedByRun { get; }

    /// <summary>During a run, says so to the user and returns true.</summary>
    bool RefusedDuringRun(string title, string message);

    /// <summary>While the SD card pane lists or reads files, says so to the user and returns true.</summary>
    bool RefusedDuringSdCardTransfer(string title, string message);

    /// <summary>Closes the drawers of the main window.</summary>
    void CloseFlyouts();

    /// <summary>Opens the FIRMWARE section of the drawer of a device.</summary>
    void ShowFirmwareSection(IStreamingDevice device);

    /// <summary>Opens the NETWORK section of the drawer of a device.</summary>
    void ShowNetworkSection(IStreamingDevice device);
}

/// <summary>
/// The firmware of the selected device, as the Devices drawer binds it: the newest release, the
/// question before a write, the progress and the result of an update, and the flash of only the WiFi
/// module. What an update does is in <see cref="FirmwareUpdateCoordinator"/>.
/// </summary>
// Moved from DaqifiViewModel.
public sealed partial class FirmwareUpdateViewModel : ObservableObject, IFirmwareUpdateHost
{
    private readonly IFirmwareUpdateShell _shell;
    private readonly NotificationCenter _notifications;
    private readonly IDialogService _dialogService;
    private readonly IAppLogger _appLogger;
    private readonly FirmwareUpdateCoordinator _firmwareCoordinator;

    internal FirmwareUpdateViewModel(
        IFirmwareUpdateShell shell,
        NotificationCenter notifications,
        IDialogService dialogService,
        IAppLogger appLogger,
        IFirmwareUpdateService? firmwareUpdateService,
        IFirmwareDownloadService? firmwareDownloadService,
        ILogger<FirmwareUpdateService>? firmwareLogger,
        bool? canFlashWifiModule)
    {
        _shell = shell;
        _notifications = notifications;
        _dialogService = dialogService;
        _appLogger = appLogger;

        // Firmware update orchestration and version-checking live in the coordinator (issue #592).
        // The view model is the composition root: it builds the production service defaults here when
        // DI supplied none, so the coordinator itself never news up service clients or reaches into
        // singletons. The view model keeps only the bound properties + thin command bindings and
        // feeds the coordinator through the IFirmwareUpdateHost seam (which it implements below).
        var firmwareDownload = firmwareDownloadService ?? CreateDefaultFirmwareDownloadService();
        var resolvedFirmwareLogger = firmwareLogger ?? NullLogger<FirmwareUpdateService>.Instance;
        var firmwareUpdate = firmwareUpdateService
            ?? CreateDefaultFirmwareUpdateService(firmwareDownload, resolvedFirmwareLogger);
        _firmwareCoordinator = new FirmwareUpdateCoordinator(
            this,
            firmwareUpdate,
            firmwareDownload,
            resolvedFirmwareLogger,
            _appLogger,
            Common.AppDataPaths.DataDirectory,
            // Suspend the app-global bootloader watcher's discovery during the PIC32 flash so it doesn't
            // grab the connected device when it reboots into the bootloader mid-update.
            watcher: App.ServiceProvider?.GetService<IBootloaderWatcher>(),
            canFlashWifiModule: canFlashWifiModule);

        WifiFirmwareProbe = new WifiFirmwareProbe(
            ConnectionManager.Instance,
            _notifications.Notices,
            isDebugModeEnabled: () => _shell.IsDebugModeEnabled,
            isFirmwareUploading: () => IsFirmwareUploading,
            probeResultApplied: () => UpdateWifiFirmwareOnlyCommand.NotifyCanExecuteChanged(),
            appLogger: _appLogger,
            firmwareLogger: resolvedFirmwareLogger);
    }

    /// <summary>
    /// Builds the production firmware download service used when DI supplies none. Lives here at the
    /// composition root so <see cref="FirmwareUpdateCoordinator"/> receives a ready-made instance
    /// rather than constructing its own service clients.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.CreateDefaultFirmwareDownloadService
    private static IFirmwareDownloadService CreateDefaultFirmwareDownloadService()
    {
        return new GitHubFirmwareDownloadService(new HttpClient());
    }

    /// <summary>
    /// Builds the production PIC32 firmware update service used when DI supplies none.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.CreateDefaultFirmwareUpdateService
    private static IFirmwareUpdateService CreateDefaultFirmwareUpdateService(
        IFirmwareDownloadService firmwareDownloadService,
        ILogger<FirmwareUpdateService> logger)
    {
        return new FirmwareUpdateService(
            Daqifi.Core.Communication.Transport.HidTransport.ForPic32Bootloader(),
            firmwareDownloadService,
            new ProcessExternalProcessRunner(),
            logger);
    }

    /// <summary>The UI thread. A test can replace it.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    private IStreamingDevice? SelectedDevice => _shell.SelectedDevice;

    IStreamingDevice? IFirmwareUpdateHost.SelectedDevice => SelectedDevice;

    void IFirmwareUpdateHost.ShowFirmwareSection(IStreamingDevice device) => _shell.ShowFirmwareSection(device);

    void IFirmwareUpdateHost.ShowNetworkSection(IStreamingDevice device) => _shell.ShowNetworkSection(device);

    /// <summary>The commands and the failure line of the drawer follow the selected device.</summary>
    internal void OnSelectedDeviceChanged()
    {
        UpdateWifiFirmwareOnlyCommand.NotifyCanExecuteChanged();
        BrowseForFirmwareCommand.NotifyCanExecuteChanged();
        // A failed update belongs to the device it ran on (#1180).
        OnPropertyChanged(nameof(SelectedDeviceFirmwareUpdateFailed));
    }

    private bool CanBrowseForFirmware() => DeviceCommandAvailability.IsAvailable(SelectedDevice);

    private bool _isCheckingReleases;
    private bool _checksReleasesAgain;

    /// <summary>
    /// Compares each device again with the newest release. Call it on the UI thread. The shell asks at
    /// each change of a device or a channel, and Core keeps no answer when the lookup fails. So the
    /// questions that come during a check share one more check after it. With no internet (the board's
    /// own access point has none), each of them made a request of its own and a line in the log.
    /// </summary>
    internal async Task RefreshFirmwareUpdatesAsync()
    {
        _checksReleasesAgain = true;
        if (_isCheckingReleases) { return; }

        _isCheckingReleases = true;
        try
        {
            while (_checksReleasesAgain)
            {
                _checksReleasesAgain = false;
                await _firmwareCoordinator.RefreshFirmwareUpdatesAsync();
            }
        }
        finally
        {
            _isCheckingReleases = false;
        }
    }

    /// <summary>Takes back the update notice of a device that the user disconnects.</summary>
    internal void RemoveFirmwareNotification(IStreamingDevice device) => _firmwareCoordinator.RemoveFirmwareNotification(device);

    /// <summary>Sets the flag of a device that connected, from the newest release that is known.</summary>
    internal void MarkIfOutdated(IStreamingDevice device)
    {
        var latestFirmwareVersion = _firmwareCoordinator.LatestFirmwareVersion;
        // The coordinator's rule (issue #569). FirmwareVersion.Compare sorts a version that does
        // not parse before every release, which would mark an unknown version outdated; Core
        // 1.10.0 offers no update for it, and neither does the app (issue #583).
        if (FirmwareVersion.TryParse(latestFirmwareVersion, out var latestRelease))
        {
            device.IsFirmwareOutdated =
                FirmwareUpdateCoordinator.IsNyquist(device)
                && FirmwareUpdateCoordinator.CompareWithRelease(device.DeviceVersion, latestRelease) == true;
        }
    }

    /// <summary>
    /// Backs the prompt the Devices pane shows before a firmware write (issue #564). A separate
    /// instance from <see cref="DaqifiViewModel.ConfirmOverlay"/>, which the Logged Data pane binds: one shared
    /// instance would open both panes' overlays at once, and the hidden pane's focus handler would
    /// then act on a prompt it does not show.
    /// </summary>
    public ConfirmOverlayViewModel FirmwareUpdateConfirm { get; } = new();

    [ObservableProperty]
    private string _firmwareFilePath = string.Empty;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelFirmwareUploadCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateWifiFirmwareOnlyCommand))]
    private bool _isFirmwareUploading;
    [ObservableProperty]
    private bool _isUploadComplete;
    [ObservableProperty]
    private bool _hasErrorOccured;
    [ObservableProperty]
    private int _uploadFirmwareProgress;
    [ObservableProperty]
    private int _uploadWiFiProgress;
    [ObservableProperty]
    private string _firmwareUpdateStatusText = string.Empty;
    [ObservableProperty]
    private bool _selectedDeviceSupportsFirmwareUpdate;

    /// <summary>
    /// The connect-time WiFi module probe: its once-per-connection cache, cancellation and notices.
    /// Internal so tests can drive it through the shell that wires it.
    /// </summary>
    internal WifiFirmwareProbe WifiFirmwareProbe { get; }

    /// <summary>
    /// The newest published firmware version, or an empty string until a check has succeeded.
    /// The Devices drawer shows it beside the installed version.
    /// </summary>
    /// <remarks>
    /// Announced after every check, also when the value did not change: the check records each
    /// device's comparison (<see cref="RecordFirmwareComparison"/>) before this is written, and
    /// nothing else announces those results, so this is what tells the drawer to read them again.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public string LatestFirmwareVersion { get; private set; } = string.Empty;

    /// <summary>The release-notes page of <see cref="LatestFirmwareVersion"/>, or <c>null</c> when it is not known.</summary>
    // Downstream-only: no upstream counterpart.
    public Uri? LatestFirmwareReleaseNotesUri { get; private set; }

    /// <summary>
    /// Records the newest release and announces it. <paramref name="tag"/> is the GitHub release tag
    /// (for example <c>v3.9.0</c>); the release-notes link is made from it. The coordinator calls
    /// this at the end of every version check, through <see cref="IFirmwareUpdateHost"/>.
    /// </summary>
    /// <remarks>
    /// The check can resume off the UI thread, so this can run there. It is deliberately not
    /// marshalled: it writes two reference fields and raises <c>PropertyChanged</c>, and the only
    /// listener is <c>DevicesPaneViewModel</c>, which only raises <c>PropertyChanged</c> in turn for
    /// bindings. Avalonia's <c>InpcPropertyAccessorPlugin</c> subscribes through
    /// <c>WeakEvents.ThreadSafePropertyChanged</c>, which moves the update to the UI thread before it
    /// sets a target (issue #264) — the same reasoning as <c>DevicesPaneViewModel.OnSelectedDeviceStateChanged</c>.
    /// The comparison results the drawer then reads are behind a lock.
    /// </remarks>
    public void SetLatestFirmwareRelease(string version, string tag)
    {
        LatestFirmwareVersion = version ?? string.Empty;
        LatestFirmwareReleaseNotesUri = string.IsNullOrWhiteSpace(LatestFirmwareVersion) || string.IsNullOrWhiteSpace(tag)
            ? null
            : new Uri($"https://github.com/daqifi/daqifi-nyquist-firmware/releases/tag/{Uri.EscapeDataString(tag)}");
        OnPropertyChanged(nameof(LatestFirmwareReleaseNotesUri));
        OnPropertyChanged(nameof(LatestFirmwareVersion));
    }

    // Keyed by serial with the same rule as DeviceSerials.SameDevice (ordinal, case-insensitive).
    // Written by the coordinator's version check, which can run off the UI thread; read by the
    // drawer on the UI thread.
    private readonly Dictionary<string, FirmwareComparison> _firmwareComparisons =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record FirmwareComparison(string DeviceVersion, string LatestVersion, bool IsOutdated);

    /// <summary>
    /// Records what the version check found for <paramref name="device"/>. The result keeps the
    /// installed version and the newest version it was made with — the values the comparison used,
    /// which the coordinator passes in, not the device's version read again after the await — so it stops counting when either
    /// one changes: after a firmware write, or when a newer release appears.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public void RecordFirmwareComparison(
        IStreamingDevice device, string installedVersion, string latestVersion, bool isOutdated)
    {
        if (string.IsNullOrWhiteSpace(device.DeviceSerialNo)) return;
        lock (_firmwareComparisons)
        {
            _firmwareComparisons[device.DeviceSerialNo] =
                new FirmwareComparison(installedVersion ?? string.Empty, latestVersion ?? string.Empty, isOutdated);
        }
    }

    /// <summary>
    /// Whether <paramref name="device"/> is older than <see cref="LatestFirmwareVersion"/>: <c>true</c>
    /// or <c>false</c> from its own completed comparison, or <c>null</c> when no comparison of its
    /// installed version with the current newest version has completed — not run yet, or failed.
    /// </summary>
    /// <remarks>
    /// Not the device's <c>IsFirmwareOutdated</c> flag: that flag starts <c>false</c>, so it cannot
    /// tell "current" from "not compared", and a drawer reading it said "up to date" for a device
    /// that had just connected while another device had already supplied the newest version
    /// (review of PR #576).
    /// </remarks>
    internal bool? FirmwareComparisonFor(IStreamingDevice? device)
    {
        if (device == null || string.IsNullOrWhiteSpace(device.DeviceSerialNo) || LatestFirmwareVersion.Length == 0)
        {
            return null;
        }

        FirmwareComparison? result;
        lock (_firmwareComparisons)
        {
            _firmwareComparisons.TryGetValue(device.DeviceSerialNo, out result);
        }

        return result != null
               && result.DeviceVersion == (device.DeviceVersion ?? string.Empty)
               && result.LatestVersion == LatestFirmwareVersion
            ? result.IsOutdated
            : null;
    }

    [RelayCommand(CanExecute = nameof(CanUploadFirmware))]
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.UploadFirmware
    private Task UploadFirmware()
    {
        // The button is disabled during a run (#699); this is the backstop for any other route.
        if (_shell.RefusedDuringRun("Cannot Update Firmware", FirmwareLockedByRunMessage)
            || IsRefusedDuringSdCardTransfer())
        {
            return Task.CompletedTask;
        }

        return _firmwareCoordinator.UploadFirmwareAsync();
    }

    // Downstream-only: no upstream counterpart.
    private bool CanUploadFirmware() => !_shell.IsDeviceSetupLockedByRun;

    [RelayCommand(CanExecute = nameof(IsFirmwareUploading))]
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.CancelFirmwareUpload
    private void CancelFirmwareUpload() => _firmwareCoordinator.CancelUpload();

    /// <inheritdoc cref="FirmwareUpdateCoordinator.IsFlashRunning"/>
    internal bool IsFlashRunning => _firmwareCoordinator.IsFlashRunning;

    [RelayCommand(CanExecute = nameof(CanBrowseForFirmware))]
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.BrowseForFirmware
    public async Task BrowseForFirmwareAsync()
    {
        // WinForms OpenFileDialog → StorageProvider picker owned by the app main window
        // (hal: file_pickers).
        if (DaqifiViewModel.GetMainWindow() is not { } main)
        {
            return;
        }

        var files = await main.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("Firmware Files (*.hex)") { Patterns = new[] { "*.hex" } }.IgnoringCase() }
        });

        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (path != null)
        {
            FirmwareFilePath = path;
        }
    }

    /// <summary>
    /// Starts the WiFi version probe for the connected USB devices and tracks the running task so a
    /// subsequent flash can await it draining (see <see cref="QuiesceWifiFirmwareProbeAsync"/>) — that
    /// tracking is load-bearing for the "no probe SCPI during a PIC32 flash" guarantee.
    /// Triggered on connect and when debug mode is enabled (the probe itself is debug-gated and a no-op
    /// otherwise). All probe-start paths must go through here, never a bare <c>WifiFirmwareProbe.CheckAsync()</c>.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.TriggerWifiFirmwareProbe
    internal void TriggerWifiFirmwareProbe()
    {
        // The FLASH WIFI button's CanExecute reads SelectedDevice.HasWincWifiModule, which comes from
        // Core's device capabilities — populated asynchronously on connect — so refresh it here (the
        // probe result also re-notifies once it lands).
        UpdateWifiFirmwareOnlyCommand.NotifyCanExecuteChanged();

        WifiFirmwareProbe.Start();
    }

    /// <summary>Why the firmware UPDATE and FLASH WIFI are refused during a run (#699).</summary>
    internal const string FirmwareLockedByRunMessage = "Stop streaming before you update the firmware.";

    /// <summary>
    /// Why the firmware UPDATE and FLASH WIFI are refused while files come from the SD card: the
    /// update restarts the device, and that ends an import part way.
    /// </summary>
    internal const string FirmwareLockedBySdCardTransferMessage =
        "The app is busy with the SD card. Wait until it finishes, or cancel it, before you update the firmware.";

    /// <summary>
    /// The serial number of the device whose last firmware update failed, or null (#1180).
    /// </summary>
    private string? _failedFirmwareUpdateSerial;

    /// <summary>
    /// True when the last firmware update (UPDATE or FLASH WIFI) of the selected device failed. The
    /// drawer then shows a line that says so under the UPDATE button (#1180). Before, only the
    /// failure dialog said it, and the drawer looked as it did before the update.
    /// </summary>
    /// <remarks>
    /// <see cref="HasErrorOccured"/> is set only on a genuine failure and is cleared when the next
    /// update starts, so the line goes away with the next attempt. A cancel and a post-flash
    /// reconnect timeout do not set it. The flag is for the whole app, so the device it belongs to
    /// is kept too: another device's drawer must not say that its update failed.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public bool SelectedDeviceFirmwareUpdateFailed =>
        HasErrorOccured
        && _failedFirmwareUpdateSerial is not null
        && DeviceSerials.SameDevice(SelectedDevice?.DeviceSerialNo, _failedFirmwareUpdateSerial);

    partial void OnHasErrorOccuredChanged(bool value)
    {
        // Both update paths set the flag while DeviceBeingUpdated still holds the device. The
        // selected device is the fallback, for a failure before that is set.
        _failedFirmwareUpdateSerial = value
            ? (ConnectionManager.Instance.DeviceBeingUpdated ?? SelectedDevice)?.DeviceSerialNo
            : null;
        OnPropertyChanged(nameof(SelectedDeviceFirmwareUpdateFailed));
    }

    #region IFirmwareUpdateHost implementation

    // The firmware coordinator reaches the view model's bound progress/status properties
    // (SelectedDevice, FirmwareFilePath, IsFirmwareUploading, UploadFirmwareProgress, etc.)
    // through their existing public [ObservableProperty] members, which already satisfy the
    // IFirmwareUpdateHost setters implicitly. Only the members below need an explicit bridge
    // because they map onto differently-named state or onto desktop singletons the coordinator
    // intentionally never touches directly.

    /// <summary>
    /// Devices the firmware version check iterates. Sourced from <see cref="ConnectionManager"/>
    /// (not the UI-facing <see cref="DaqifiViewModel.ConnectedDevices"/> collection) to exactly preserve the
    /// pre-refactor behavior.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.IFirmwareUpdateHost.ConnectedDevices
    IReadOnlyList<IStreamingDevice> IFirmwareUpdateHost.ConnectedDevices =>
        ConnectionManager.Instance.ConnectedDevices;

    /// <summary>The shared, bound notification collection the coordinator mutates.</summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.IFirmwareUpdateHost.Notifications
    ObservableCollection<Notifications> IFirmwareUpdateHost.Notifications => _notifications.Notices;

    bool IFirmwareUpdateHost.RefusedDuringSdCardTransfer() => IsRefusedDuringSdCardTransfer();

    private bool IsRefusedDuringSdCardTransfer() =>
        _shell.RefusedDuringSdCardTransfer("Cannot Update Firmware", FirmwareLockedBySdCardTransferMessage);

    /// <summary>Routes the in-progress-update flag to the connection manager.</summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.IFirmwareUpdateHost.DeviceBeingUpdated
    IStreamingDevice? IFirmwareUpdateHost.DeviceBeingUpdated
    {
        set => ConnectionManager.Instance.DeviceBeingUpdated = value;
    }

    /// <summary>
    /// Presents a firmware error dialog on the UI thread. Dialog presentation is a view concern,
    /// so the coordinator delegates it here and stays free of WPF dependencies.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.IFirmwareUpdateHost.ShowFirmwareError
    void IFirmwareUpdateHost.ShowFirmwareError(string message)
        => ShowError(message);

    /// <summary>
    /// Presents the firmware-update success dialog on the UI thread and closes the firmware flyout.
    /// The coordinator writes the text, which names the device and both versions (issue #570).
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.IFirmwareUpdateHost.ShowFirmwareUpdateSucceeded
    void IFirmwareUpdateHost.ShowFirmwareUpdateSucceeded(string message) => ShowSuccess(message);

    /// <summary>
    /// Shows the firmware-update prompt in the Devices pane (issue #564). The affirmative button is
    /// the danger style because the write can erase the device's WiFi settings and calibration; the
    /// pane moves focus to CANCEL, so Enter does not start a write.
    /// </summary>
    async Task<bool> IFirmwareUpdateHost.ConfirmFirmwareUpdateAsync(
        string title,
        string message,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var answer = FirmwareUpdateConfirm.ShowAsync(title, message, "UPDATE", isDestructive: true);

        // The preparation's token closes the prompt, so CancelFirmwareUpdatePreparation is the one
        // place that ends both a pending lookup and an open prompt. Cancel() runs the callback on
        // the thread that cancels, which is the UI thread for every caller.
        await using (cancellationToken.Register(FirmwareUpdateConfirm.Cancel))
        {
            return await answer;
        }
    }

    /// <summary>
    /// Ends a firmware update that is being prepared (issue #564): stops a pending release lookup
    /// and closes an open "Update firmware?" prompt. Called whenever the place the user clicked
    /// UPDATE goes away — another tab, a closed drawer, another device, the Devices pane detaching —
    /// so a lookup that finishes later opens nothing. Never stops a write that has already started;
    /// the drawer's CANCEL UPDATE button does that.
    /// </summary>
    public void CancelFirmwareUpdatePreparation() => _firmwareCoordinator.CancelPreparation();

    /// <summary>
    /// Cancels any in-flight connect-time WiFi firmware probe AND waits for it to fully unwind before
    /// a PIC32 flash proceeds. Cancelling the token alone does not abort an SCPI exchange already on
    /// the wire. See <see cref="IFirmwareUpdateHost.QuiesceWifiFirmwareProbeAsync"/>.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.QuiesceWifiFirmwareProbeAsync
    public Task QuiesceWifiFirmwareProbeAsync(CancellationToken cancellationToken = default) =>
        WifiFirmwareProbe.QuiesceAsync(cancellationToken);

    #endregion

    #region WiFi-only flash (the probe itself is WifiFirmwareProbe)

    [RelayCommand(CanExecute = nameof(CanUpdateWifiFirmwareOnly))]
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.UpdateWifiFirmwareOnly
    private async Task UpdateWifiFirmwareOnly()
    {
        if (IsFirmwareUploading)
        {
            return;
        }

        // Disabled during a run (#699); this is the backstop for any other route.
        if (_shell.RefusedDuringRun("Cannot Update WiFi Firmware", FirmwareLockedByRunMessage)
            || _shell.RefusedDuringSdCardTransfer("Cannot Update WiFi Firmware", FirmwareLockedBySdCardTransferMessage))
        {
            return;
        }

        if (SelectedDevice?.ConnectionType != Device.ConnectionType.Usb ||
            SelectedDevice is not SerialStreamingDevice serialStreamingDevice)
        {
            return;
        }

        SelectedDeviceSupportsFirmwareUpdate = true;
        HasErrorOccured = false;
        IsUploadComplete = false;
        UploadWiFiProgress = 0;

        ConnectionManager.Instance.DeviceBeingUpdated = SelectedDevice;

        WifiFirmwareProbe.Cancel();
        _appLogger.AddBreadcrumb("firmware", $"WiFi-only firmware update started for {serialStreamingDevice.Name}");

        try
        {
            if (!serialStreamingDevice.ConnectedCoreStreamingDevice.IsConnected)
            {
                _appLogger.Error($"Device {serialStreamingDevice.Name} is not connected. Cannot update WiFi firmware on a disconnected device.");
                _notifications.Add(new Notifications
                {
                    Message = $"Please connect device {DeviceLabels.For(serialStreamingDevice)} before attempting a WiFi firmware update.",
                    DeviceSerialNo = serialStreamingDevice.DeviceSerialNo
                });

                return;
            }

            // The coordinator owns the run's cancellation source, so the Cancel button — which routes
            // to FirmwareUpdateCoordinator.CancelUpload — signals the token this flash is running on
            // rather than a second, unrelated source held here (issue #234).
            await _firmwareCoordinator.UpdateWifiModuleOnlyAsync(serialStreamingDevice);

            IsUploadComplete = true;
            _appLogger.AddBreadcrumb("firmware", "WiFi firmware update completed");

            // Clear the outdated state and allow a fresh probe on reconnect. Not of SelectedDevice: the user
            // can open the drawer of another board during the flash.
            serialStreamingDevice.IsWifiFirmwareOutdated = false;
            WifiFirmwareProbe.Forget(serialStreamingDevice);
            UpdateWifiFirmwareOnlyCommand.NotifyCanExecuteChanged();

            ShowSuccess("WiFi firmware update completed successfully.");
        }
        catch (OperationCanceledException)
        {
            // No FirmwareUpdateStatusText here: the coordinator's finally has already cleared
            // IsFirmwareUploading by the time this catch runs, and the status line is rendered only
            // while that flag is true (issue #241). The user's feedback for a cancel is the pane
            // returning to its idle state; "Canceling firmware update..." — written by
            // FirmwareUpdateCoordinator.CancelUpload while the run is still unwinding — is the
            // message they actually see.
            _appLogger.Warning("WiFi firmware update canceled by user.");
            _appLogger.AddBreadcrumb("firmware", "WiFi firmware update cancelled", Common.Loggers.BreadcrumbLevel.Warning);
        }
        catch (FirmwareUpdateException ex)
        {
            // Same carve-out as the combined auto-update path (FirmwareUpdateCoordinator): a
            // post-flash reconnect timeout means the WINC image was written and its success marker
            // confirmed, and only the device's serial re-enumeration ran out of time. That is a
            // device/environmental condition a power-cycle finishes — Warning (no Sentry) and an
            // "installed, power-cycle" message, not a scary flash-failure dialog telling the user to
            // re-flash firmware that is already on the board (upstream issue #776).
            if (FirmwareFailureClassifier.IsPostFlashReconnectTimeout(ex))
            {
                _appLogger.AddBreadcrumb(
                    "firmware",
                    $"WiFi firmware installed but device did not reconnect: {ex.FailedState}",
                    Common.Loggers.BreadcrumbLevel.Warning);
                _appLogger.Warning(
                    ex,
                    "WiFi firmware was installed and verified, but the device did not automatically " +
                    "return to normal mode after the flash. This is a device/environmental condition " +
                    "(power-cycle recovers it), not an app failure.");

                ShowWifiFirmwareInstalledPowerCycleDialog(ex.FailedState);
                return;
            }

            // Set only on the genuine-failure path — see the coordinator's matching comment.
            HasErrorOccured = true;

            _appLogger.Error(ex, $"WiFi firmware flash failed during '{ex.Operation}' ({ex.FailedState}).");
            _appLogger.AddBreadcrumb("firmware", $"WiFi firmware update failed: {ex.FailedState}", Common.Loggers.BreadcrumbLevel.Error);
            ShowWifiFlashFailedDialog();
        }
        catch (Exception ex)
        {
            HasErrorOccured = true;
            _appLogger.Error(ex, "Problem Uploading WiFi Firmware");
            _appLogger.AddBreadcrumb("firmware", "WiFi firmware update failed", Common.Loggers.BreadcrumbLevel.Error);
            ShowWifiFlashFailedDialog();
        }
        finally
        {
            ConnectionManager.Instance.DeviceBeingUpdated = null;
        }
    }

    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.CanUpdateWifiFirmwareOnly
    private bool CanUpdateWifiFirmwareOnly()
    {
        // Allowed on demand for any USB WINC1500 device — not gated on IsWifiFirmwareOutdated — so the
        // line can re-flash a module that reports as current (e.g. a prior flash that didn't take).
        // The command force-flashes regardless of the reported version.
        //
        // CanFlashWifiModule is the platform half: off Windows the flash cannot run at all, and this
        // is the guard that keeps the command from starting one. It matters beyond greying the
        // button — the body reports success on return, so a run that silently did nothing would be
        // announced as "WiFi firmware update completed successfully" (issue #330). Same shape as the
        // HasWincWifiModule term above, which the body likewise does not re-check.
        return !IsFirmwareUploading
            && !_shell.IsDeviceSetupLockedByRun
            && SelectedDevice?.ConnectionType == Device.ConnectionType.Usb
            && SelectedDevice.HasWincWifiModule
            && FirmwareUpdateCoordinator.CanFlashWifiModule;
    }

    /// <summary>
    /// Whether this machine can flash the WINC module. Bound by the device panes so a disabled
    /// FLASH WIFI button comes with the reason next to it rather than as an unexplained grey pill.
    /// </summary>
    public bool CanFlashWifiModule => FirmwareUpdateCoordinator.CanFlashWifiModule;

    /// <summary>
    /// The reason, for the panes to show when <see cref="CanFlashWifiModule"/> is false. Surfaced
    /// from the coordinator rather than restated in each view, so the message the pane shows and the
    /// message the firmware run logs cannot drift apart.
    /// </summary>
    public string WifiFlashUnavailableMessage => FirmwareUpdateCoordinator.WifiFlashUnavailableMessage;

    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.ShowUploadSuccessMessage
    private void ShowSuccess(string message)
    {
        ShowDialogOnUiThread<SuccessDialog>(new SuccessDialogViewModel(message));
        _shell.CloseFlyouts();
    }

    /// <summary>
    /// User-facing message for a failed WiFi-module flash. A failed WINC bridge/program can leave
    /// the module in a confused state, so the reliable recovery is a full power-cycle before retrying
    /// (the cleanup path has already pulled the device out of transparent mode).
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.ShowWifiFlashFailedDialog
    private void ShowWifiFlashFailedDialog()
        => ShowError("WiFi firmware flash failed. Disconnect the device, ensure power is cycled, and try again.");

    private void ShowError(string message) => ShowDialogOnUiThread<ErrorDialog>(new ErrorDialogViewModel(message));

    /// <summary>
    /// User-facing message for a WiFi flash that completed but whose post-flash serial reconnect timed
    /// out. The image is on the module — only the device's return to normal mode is outstanding — so
    /// the user is told it installed and asked to power-cycle, not that the flash failed (upstream
    /// issue #776). Presented through the same dialog as a failure because the user still has an
    /// action to take; the wording, and the Warning-level logging behind it, are what differ.
    /// </summary>
    /// <param name="failedState">
    /// The state Core failed in, which selects the wording. This path only runs on a WiFi-module
    /// flash, so it is <c>ReconnectingAfterFlash</c> in practice.
    /// </param>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.ShowWifiFirmwareInstalledPowerCycleDialog
    private void ShowWifiFirmwareInstalledPowerCycleDialog(FirmwareUpdateState failedState)
        => ShowError(FirmwareFailureClassifier.BuildInstalledButNotReconnectedMessage(failedState));

    /// <summary>
    /// Shows a dialog from any thread and does not wait for the user to close it. Firmware runs
    /// report their result from a worker thread. That thread does not wait for the UI thread: when the
    /// app closed at the end of an update, the wait threw, and the log said that the user canceled it.
    /// </summary>
    private void ShowDialogOnUiThread<TDialog>(object dialogViewModel) where TDialog : Window
        => UiThread.RunOrPost(() => _ = _dialogService.ShowDialogAsync<TDialog>(_shell, dialogViewModel));

    #endregion
}
