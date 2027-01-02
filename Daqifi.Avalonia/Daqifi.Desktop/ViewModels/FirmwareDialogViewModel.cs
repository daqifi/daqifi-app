using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.ObjectModel;
using System.IO;
using File = System.IO.File;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Daqifi.Desktop.ViewModels;

public partial class FirmwareDialogViewModel : ObservableObject
{
    /// <summary>
    /// The error line's text for a failure that Core did not describe: no firmware to flash, a failed
    /// download, or an exception that is not a <see cref="FirmwareUpdateException"/>. A Core failure
    /// shows Core's recovery guidance instead (issue #672).
    /// </summary>
    internal const string GenericFailureMessage = "Sorry, something went wrong uploading the firmware.  :(";

    private readonly IFirmwareUpdateService _firmwareUpdateService;
    private readonly IFirmwareDownloadService _firmwareDownloadService;
    private readonly IAppLogger _appLogger;
    private readonly Daqifi.Core.Device.IStreamingDevice _coreDevice;

    /// <summary>
    /// The app-global watcher holding the sitting bootloaders. When the flash starts, the dialog asks it
    /// to release THIS device's hold (so the flasher can open it by path) while every other held
    /// bootloader stays wedge-proof; disposing the flash lease re-grabs/drops it and resumes discovery.
    /// Null only in unit tests that construct the view model without the DI container.
    /// </summary>
    private readonly IBootloaderWatcher? _watcher;

    /// <summary>
    /// OS HID device path of the bootloader to flash. Passed to the path-targeted
    /// <see cref="IFirmwareUpdateService.UpdateFirmwareAsync(Daqifi.Core.Device.IStreamingDevice,string,IProgress{FirmwareUpdateProgress}?,string?,CancellationToken)"/>
    /// overload so the right device is flashed when several identical bootloaders are present. Null in
    /// tests / standalone use (falls back to first-match flashing).
    /// </summary>
    private readonly string? _targetDevicePath;
    private CancellationTokenSource? _updateCts;

    [ObservableProperty]
    private string _version = "Bootloader mode";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UploadFirmwareCommand))]
    private string _firmwareFilePath = string.Empty;

    /// <summary>
    /// The latest published firmware the user can flash without browsing for a <c>.hex</c>. In
    /// bootloader/recovery mode the device model isn't known, so this is typically a single
    /// "DAQiFi — &lt;version&gt;" entry, loaded asynchronously after construction.
    /// </summary>
    public ObservableCollection<FirmwareOption> AvailableFirmwares { get; } = [];

    /// <summary>The firmware option selected in the dropdown to flash when no .hex is browsed.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UploadFirmwareCommand))]
    private FirmwareOption? _selectedFirmware;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelUploadFirmwareCommand))]
    [NotifyCanExecuteChangedFor(nameof(UploadFirmwareCommand))]
    private bool _isFirmwareUploading;

    /// <summary>
    /// True after the user tried to close the window while an upload was in progress. The window
    /// refuses that close (see <see cref="RefuseCloseDuringUpload"/>), and this shows the reason on
    /// the upload scrim. Without it, the close button seems to do nothing (issue #539).
    /// </summary>
    [ObservableProperty]
    private bool _closeRefusedDuringUpload;

    [ObservableProperty]
    private bool _isUploadComplete;

    /// <summary>
    /// The text of the error line, or null while the dialog shows no error. For a Core failure it is
    /// the text <see cref="FirmwareFailureClassifier.Report"/> gives, which ends with Core's recovery
    /// guidance: what the failed flash left on the board, and what to do next (issue #672).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorOccured))]
    private string? _errorMessage;

    /// <summary>True while the error line shows <see cref="ErrorMessage"/>.</summary>
    public bool HasErrorOccured => ErrorMessage != null;

    /// <summary>
    /// A line under "Upload Complete", or null for none. Set when the firmware is installed and
    /// verified but the device did not return to normal mode: the run is a success, and the user must
    /// power-cycle the device to finish it (issue #672, the same rule as the device drawer's update).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUploadCompleteNotice))]
    private string? _uploadCompleteNotice;

    /// <summary>True while the completed panel shows <see cref="UploadCompleteNotice"/>.</summary>
    public bool HasUploadCompleteNotice => UploadCompleteNotice != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UploadFirmwareProgressText))]
    private int _uploadFirmwareProgress;

    public string UploadFirmwareProgressText => $"{UploadFirmwareProgress}%";

    /// <summary>
    /// Creates the bootloader firmware dialog view-model for a HID bootloader session and kicks off
    /// loading the latest published firmware so the user can flash it without locating a .hex file.
    /// </summary>
    /// <param name="hidDeviceName">HID device name for the bootloader session (used by the flasher adapter).</param>
    /// <param name="targetDevicePath">OS HID device path of the bootloader to flash; null falls back to first-match.</param>
    /// <param name="firmwareDownloadService">Optional override (the capture harness passes an offline stub); otherwise resolved from DI.</param>
    /// <param name="firmwareUpdateService">Optional override (unit tests pass a flash that never completes); otherwise resolved from DI.</param>
    /// <param name="appLogger">Optional override (unit tests record the log levels); otherwise <see cref="AppLogger.Instance"/>.</param>
    public FirmwareDialogViewModel(
        string? hidDeviceName,
        string? targetDevicePath = null,
        IFirmwareDownloadService? firmwareDownloadService = null,
        IFirmwareUpdateService? firmwareUpdateService = null,
        IAppLogger? appLogger = null)
    {
        _appLogger = appLogger ?? AppLogger.Instance;

        // Resolve from DI rather than newing up services/HttpClient here. Both are registered in
        // App.ConfigureServices and the provider is always present at runtime; the throw is a
        // fail-fast for a misconfigured container.
        _firmwareUpdateService = firmwareUpdateService
            ?? App.ServiceProvider?.GetService<IFirmwareUpdateService>()
            ?? throw new InvalidOperationException("IFirmwareUpdateService is not registered.");

        _firmwareDownloadService = firmwareDownloadService
            ?? App.ServiceProvider?.GetService<IFirmwareDownloadService>()
            ?? throw new InvalidOperationException("IFirmwareDownloadService is not registered.");

        // Optional: the app-global watcher holds the bootloaders; this dialog asks it to release the
        // target's hold at flash start. Null (no watcher registered) is tolerated.
        _watcher = App.ServiceProvider?.GetService<IBootloaderWatcher>();
        _targetDevicePath = targetDevicePath;

        _coreDevice = new Daqifi.Core.Device.BootloaderSessionDevice(hidDeviceName ?? "DAQiFi Bootloader");

        _ = LoadFirmwareOptionsAsync();
    }

    /// <summary>
    /// Fetches the latest final firmware release (no prerelease, #1652) and populates the dropdown so the user can flash
    /// the latest DAQiFi firmware without browsing for a .hex file. Best-effort: a failure leaves the
    /// dropdown empty and the user can still browse for a file.
    /// </summary>
    private async Task LoadFirmwareOptionsAsync()
    {
        try
        {
            var latestRelease = await _firmwareDownloadService.GetLatestReleaseAsync(includePreRelease: false);
            if (latestRelease == null)
            {
                return;
            }

            var option = new FirmwareOption
            {
                DeviceModel = "DAQiFi",
                Version = latestRelease.Version.ToString()
            };

            // GetLatestReleaseAsync may resume this continuation off the UI thread; AvailableFirmwares
            // is bound to the dropdown, so marshal the mutation onto the dispatcher.
            void AddOption()
            {
                AvailableFirmwares.Add(option);
                SelectedFirmware ??= option;
            }

            if (!Dispatcher.UIThread.CheckAccess())
            {
                await Dispatcher.UIThread.InvokeAsync(AddOption);
            }
            else
            {
                AddOption();
            }
        }
        catch (Exception ex)
        {
            _appLogger.Warning($"Failed to load latest firmware for bootloader dialog: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task BrowseFirmwarePathAsync()
    {
        // Win32 OpenFileDialog → StorageProvider open picker (hal: file_pickers), owned by
        // this dialog's window (fallback: main window).
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        var owner = desktop.Windows.FirstOrDefault(w => w.DataContext == this) ?? desktop.MainWindow;
        if (owner == null)
        {
            return;
        }

        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("Firmware") { Patterns = new[] { "*.hex" } }.IgnoringCase() }
        });

        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (path == null)
        {
            return;
        }

        FirmwareFilePath = path;
    }

    /// <summary>
    /// Upload is allowed once there's something to flash: a browsed .hex path, or a dropdown
    /// selection (populated asynchronously). Gating the command prevents a click before
    /// <see cref="LoadFirmwareOptionsAsync"/> finishes from showing a false "something went wrong".
    /// </summary>
    private bool CanUploadFirmware() =>
        !IsFirmwareUploading
        && (!string.IsNullOrWhiteSpace(FirmwareFilePath) || SelectedFirmware != null);

    /// <summary>A computer that falls asleep during a flash leaves a board without firmware.</summary>
    internal IKeepAwake KeepAwake { get; set; } = KeepAwakeOwner.ForThisProcess;

    [RelayCommand(CanExecute = nameof(CanUploadFirmware))]
    private async Task UploadFirmware()
    {
        if (IsFirmwareUploading)
        {
            return;
        }

        // A manually-browsed .hex takes precedence; otherwise flash the latest firmware selected
        // from the dropdown (downloaded on demand).
        var isManualUpload = !string.IsNullOrWhiteSpace(FirmwareFilePath);
        if (!isManualUpload && SelectedFirmware == null)
        {
            ErrorMessage = GenericFailureMessage;
            return;
        }

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();

        // Lease the device from the watcher for the duration of the flash. Acquired just before the flash
        // (after any download) and released in the finally so discovery/holds always recover.
        IAsyncDisposable? flashLease = null;

        using var awake = KeepAwake.Hold();

        // As in the device drawer's update: Core reports what a canceled flash left on the device only
        // in the last state event of the run.
        Pic32FlashCondition? endedFlashCondition = null;
        void OnFlashStateChanged(object? sender, FirmwareUpdateStateChangedEventArgs e) =>
            endedFlashCondition = e.FlashCondition;

        try
        {
            ErrorMessage = null;
            UploadCompleteNotice = null;
            IsUploadComplete = false;
            CloseRefusedDuringUpload = false;
            UploadFirmwareProgress = 0;
            IsFirmwareUploading = true;
            _appLogger.AddBreadcrumb("firmware", "Firmware update started");

            // Kept out of FirmwareFilePath, as the drawer's update does (#599): a path in that property
            // is a manual choice, so the next try would write the same file and not download again.
            var firmwarePath = FirmwareFilePath;
            if (!isManualUpload)
            {
                firmwarePath = await _firmwareDownloadService.DownloadLatestFirmwareAsync(
                    GetFirmwareDownloadDirectory(),
                    includePreRelease: false,
                    cancellationToken: _updateCts.Token);
            }

            if (string.IsNullOrWhiteSpace(firmwarePath) || !File.Exists(firmwarePath))
            {
                ErrorMessage = GenericFailureMessage;
                return;
            }

            var progress = new Progress<FirmwareUpdateProgress>(report =>
            {
                UploadFirmwareProgress = Math.Clamp((int)Math.Round(report.PercentComplete), 0, 100);
            });

            _firmwareUpdateService.StateChanged += OnFlashStateChanged;

            // Hand this device off to the flasher right as the flash begins: the watcher pauses HID
            // discovery and releases THIS bootloader's hold (so the flasher can open it by path) while
            // every other held bootloader stays wedge-proof. The hold stayed active across the user's
            // time in this dialog (so the device couldn't selective-suspend/wedge while they decided).
            // Disposing the lease (in the finally) re-grabs the device on a failed/cancelled flash, or
            // drops it once a successful flash leaves it in application mode — and resumes discovery.
            if (_targetDevicePath != null)
            {
                if (_watcher != null)
                {
                    flashLease = await _watcher.PrepareFlashAsync(_targetDevicePath);
                }

                // Several identical bootloaders may be present — target this exact one by path.
                await _firmwareUpdateService.UpdateFirmwareAsync(
                    _coreDevice,
                    firmwarePath,
                    new FirmwareUpdateTarget { DevicePath = _targetDevicePath },
                    progress,
                    _updateCts.Token);
            }
            else
            {
                // No specific target (tests / standalone) — first-match flash.
                await _firmwareUpdateService.UpdateFirmwareAsync(
                    _coreDevice,
                    firmwarePath,
                    progress: progress,
                    cancellationToken: _updateCts.Token);
            }

            IsUploadComplete = true;
            _appLogger.AddBreadcrumb("firmware", "Firmware update completed");
        }
        // A timeout of the download is an OperationCanceledException too, but no user canceled.
        catch (OperationCanceledException) when (_updateCts.IsCancellationRequested)
        {
            _appLogger.Warning("Manual firmware upload canceled by user.");
            _appLogger.AddBreadcrumb("firmware", "Firmware update cancelled", Common.Loggers.BreadcrumbLevel.Warning);

            if (endedFlashCondition == Pic32FlashCondition.ProgrammedNotConfirmed)
            {
                UploadCompleteNotice = FirmwareUpdateMessages.UpdateCanceled(Pic32FlashCondition.ProgrammedNotConfirmed);
                IsUploadComplete = true;
            }
            // Not changed: the device is in firmware mode and in the list, as before the upload.
            else if (endedFlashCondition is { } condition && condition != Pic32FlashCondition.NotChanged)
            {
                ErrorMessage = FirmwareUpdateMessages.UpdateCanceled(condition);
            }
        }
        catch (FirmwareUpdateException ex)
        {
            // The same mapping as the device drawer's update (issue #672). Core's recovery guidance
            // says what the failed flash left on the board: not changed, a clean bootloader that is
            // safe to re-flash, or possibly half-flashed. A user is in this dialog because a board is
            // already in trouble, so after a second failure that guidance is the next step.
            var report = FirmwareFailureClassifier.Report(ex, _appLogger);
            if (report.FirmwareInstalled)
            {
                // Installed and verified; only the return to normal mode is unconfirmed. That is a
                // success that needs a power-cycle, not a failure to re-flash.
                UploadCompleteNotice = report.Message;
                IsUploadComplete = true;
            }
            else
            {
                ErrorMessage = report.Message;
            }
        }
        catch (InvalidDataException ex)
        {
            ErrorMessage = FirmwareFailureClassifier.ReportRefusedFile(ex, _appLogger);
        }
        catch (Exception ex)
        {
            ErrorMessage = GenericFailureMessage;
            _appLogger.Error(ex, "Problem Uploading Firmware");
            _appLogger.AddBreadcrumb("firmware", "Firmware update failed", Common.Loggers.BreadcrumbLevel.Error);
        }
        finally
        {
            _firmwareUpdateService.StateChanged -= OnFlashStateChanged;

            // Release the device back to the watcher (re-grab on failure / drop on success) and resume
            // discovery, regardless of how the flash ended. Best-effort: a failure resuming the watcher
            // must not crash the command or mask the flash's own outcome (already recorded above).
            if (flashLease != null)
            {
                try
                {
                    await flashLease.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _appLogger.Warning(ex, "Error releasing the bootloader flash lease back to the watcher.");
                }
            }

            IsFirmwareUploading = false;
            _updateCts?.Dispose();
            _updateCts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelUploadFirmware))]
    private void CancelUploadFirmware()
    {
        _updateCts?.Cancel();
    }

    private bool CanCancelUploadFirmware()
    {
        return IsFirmwareUploading;
    }

    /// <summary>
    /// Asked by the window before it closes. Returns true, and shows the reason, while an upload is in
    /// progress — from the start of the download to the end of the write (issue #539).
    /// <para>
    /// A close during an upload used to remove the window and leave the upload running with no
    /// progress, no cancel and no result. It also restarted serial and WiFi discovery in the connection
    /// dialog, which pauses discovery only while this window is open, and a close during the download
    /// let the write start with discovery running. The user cancels with the scrim's Cancel Upload
    /// button instead, which keeps the window open until the upload has ended.
    /// </para>
    /// </summary>
    internal bool RefuseCloseDuringUpload()
    {
        if (!IsFirmwareUploading)
        {
            return false;
        }

        CloseRefusedDuringUpload = true;
        return true;
    }

    private static string GetFirmwareDownloadDirectory()
    {
        var firmwareDirectory = Path.Combine(Common.AppDataPaths.DataDirectory, "Firmware", "PIC32");
        Directory.CreateDirectory(firmwareDirectory);
        return firmwareDirectory;
    }
}
