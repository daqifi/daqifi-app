using System.IO;
using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Network;
using Daqifi.Core.Firmware;
using Daqifi.Demo;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Models;
using Microsoft.Extensions.Logging;

namespace Daqifi.Desktop.Device.Firmware;

/// <summary>
/// Owns the full PIC32 + WiFi firmware update flow (download, bootloader/HID session, progress,
/// cancellation, WiFi-module update) and the firmware version-check / outdated-device notifications.
/// <para>
/// Extracted from <c>DaqifiViewModel</c> (issue #592). Every collaborator is constructor-injected
/// (firmware services, loggers, the firmware data directory), all bound progress/status state is
/// reached through the <see cref="IFirmwareUpdateHost"/> seam, and dialog presentation is delegated
/// to the host — so the coordinator has no dependency on WPF or on desktop singletons
/// (<c>AppLogger.Instance</c>, <c>App.ServiceProvider</c>, <c>AppDataPaths.DataDirectory</c>) and is
/// unit-testable in isolation.
/// </para>
/// </summary>
public class FirmwareUpdateCoordinator
{
    #region Private Fields
    private readonly IFirmwareUpdateHost _host;
    private readonly IFirmwareUpdateService _firmwareUpdateService;
    private readonly IFirmwareDownloadService _firmwareDownloadService;
    private readonly ILogger<FirmwareUpdateService> _firmwareLogger;
    private readonly IAppLogger _appLogger;
    private readonly string _firmwareDataDirectory;

    /// <summary>
    /// App-global bootloader watcher. During an auto-update the connected device reboots into the HID
    /// bootloader; the watcher would otherwise discover and exclusively grab it, starving the
    /// coordinator's own flasher. The coordinator suspends the watcher's discovery for the PIC32 flash so
    /// its flasher keeps exclusive access. Null is tolerated (tests / no watcher).
    /// </summary>
    private readonly IBootloaderWatcher? _watcher;

    /// <summary>
    /// The in-flight firmware run's cancellation source, or null when nothing is running. The single
    /// owner for every entry point — both <see cref="UploadFirmwareAsync"/> and
    /// <see cref="UpdateWifiModuleOnlyAsync"/> take theirs from <see cref="BeginUpload"/> — so
    /// <see cref="CancelUpload"/> can never be pointed at a different source than the flash received
    /// (issue #234). Written on the UI thread (command handlers and their continuations) and never
    /// disposed; see <see cref="EndUpload"/> for why.
    /// </summary>
    private CancellationTokenSource? _firmwareUploadCts;
    private string _latestFirmwareVersion = string.Empty;
    private string _latestFirmwareTag = string.Empty;

    /// <summary>
    /// How far the last WiFi step got: <see cref="FirmwareUpdateState.Programming"/> when the flash tool
    /// started, <see cref="FirmwareUpdateState.ReconnectingAfterFlash"/> when the module was written and
    /// verified, <c>null</c> before both. A canceled flash says nothing about the module in its
    /// exception, and Core's flash condition is about the main firmware only.
    /// </summary>
    private FirmwareUpdateState? _wifiFlashReached;

    /// <summary>
    /// The retry budget the app spends asking a WiFi module what firmware it carries. Shared with
    /// the connect-time probe in <see cref="WifiFirmwareProbe"/> — the two surfaces must never disagree
    /// about how hard to try, for the same reason they share
    /// <see cref="WifiFirmwareNeedsFlash"/>: a module that answers one of them and not the other
    /// would be reported as two different versions.
    /// <para>
    /// The loop itself is Core's (<see cref="WifiChipInfoProviderExtensions.GetWifiChipInfoWithRetryAsync"/>),
    /// which exists because every consumer had hand-rolled it. Only the budget is ours, and it is
    /// the one this app has always spent: three attempts, two seconds apart.
    /// </para>
    /// <para>
    /// <see cref="WifiChipInfoRetryOptions.TotalTimeout"/> is Core's default. Since Core 2.1.0 it
    /// covers all three attempts (daqifi-core#1113): about 4.25 s for each attempt plus two 2 s
    /// pauses is about 16.75 s, and the default is 20 s. Before that the app set no ceiling,
    /// because Core's old 8 s default cut the third attempt short.
    /// </para>
    /// <para>
    /// <see cref="WifiChipInfoRetryOptions.KickWifiApplyOnNotInitialized"/> is off because it puts a
    /// state-changing <c>LAN:APPLY</c> on the wire — which this probe has never done, and which
    /// runs during a firmware flash. Enabling it is a separate, bench-verified change.
    /// </para>
    /// <para>
    /// <see cref="WifiChipInfoRetryOptions.PowerOnWifiModuleFirst"/> stays off, and both callers
    /// call <see cref="SerialStreamingDevice.PowerOnWifiModule"/> before the probe. Core sends that
    /// power-on only when the provider is also a Core <c>IStreamingDevice</c>, and the provider the
    /// app gives it is the app's own <see cref="SerialStreamingDevice"/>, which is not.
    /// </para>
    /// <para>
    /// It carries no <see cref="WifiChipInfoRetryOptions.Progress"/> sink. The flash path adds its
    /// own in <see cref="UpdateWifiModuleAsync"/>, because its status line is on screen. The
    /// connect-time probe must not write that line (issue #241), so it gets this policy as is.
    /// </para>
    /// </summary>
    internal static readonly WifiChipInfoRetryOptions WifiChipInfoRetryOptions = new()
    {
        MaximumAttempts = 3,
        RetryDelay = TimeSpan.FromSeconds(2),
        KickWifiApplyOnNotInitialized = false,
    };

    /// <summary>The policy this instance uses. Tests take the pause out.</summary>
    internal WifiChipInfoRetryOptions ChipInfoRetry { get; init; } = WifiChipInfoRetryOptions;

    /// <summary>The pause while a WiFi module restarts. Tests take it out.</summary>
    internal TimeSpan ModuleRestartPause { get; init; } = WifiModuleVersionCheck.DefaultPause;

    /// <summary>
    /// Whether the device streams or logs for another program. A test whose device answers nothing
    /// replaces it, so that it does not wait for the answer.
    /// </summary>
    internal Func<SerialStreamingDevice, CancellationToken, Task<OtherProgramUse>> AskOtherProgramUse { get; init; } =
        (device, cancellationToken) => device.AskOtherProgramUseAsync(cancellationToken);

    /// <summary>
    /// Where the calibration of a board is read and restored; <c>null</c> when there is no way to. A test
    /// whose device answers nothing replaces it.
    /// </summary>
    internal Func<IStreamingDevice, IAdcCalibrationBackup?> CalibrationOf { get; init; } =
        device => (device as AbstractStreamingDevice)?.CalibrationBackup;

    private readonly CalibrationKeeper _calibration;

    // A test override of Core's PostWifiBridgeEntryDelay, the pace of the WiFi bridge
    // confirmation. Null in production: Core's default applies. Since Core 2.1.0 the update reads
    // the device back to confirm the USB-to-WINC bridge (daqifi-core#879) instead of waiting a
    // fixed time, so the app no longer gives the bridge its own 5 s. Tests pass TimeSpan.Zero so
    // the confirmation does not pause.
    private readonly TimeSpan? _wifiBridgeEntryPace;

    // Runs Microchip's WINC flash tool. Production: Core's ProcessExternalProcessRunner, which
    // starts winc_flash_tool.cmd. Injectable so a test can stand in for the tool and see what
    // reached the device's serial transport before the tool started.
    private readonly IExternalProcessRunner _wifiFlashToolRunner;

    /// <summary>
    /// Whether the WINC WiFi module can be flashed on the machine the app is running on. The single
    /// answer both the firmware flow and the FLASH WIFI button ask, so they can never disagree
    /// about whether the step is possible (issue #330).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Microchip ships the WINC programmer only as the Windows batch file <c>winc_flash_tool.cmd</c>,
    /// which <see cref="CreateWifiFirmwareUpdateService"/> launches through an external process
    /// runner. Everywhere else that launch fails, and — on the auto path — it fails <em>after</em> the
    /// PIC32 image has been written and CRC-verified, so a firmware update that actually worked was
    /// reported as "Firmware update failed. Please try again."
    /// </para>
    /// <para>
    /// An OS test rather than Core's <c>WifiFlashToolLocator.IsAvailable</c>. Since Core 2.1.0 that
    /// probe also answers "no" off Windows (daqifi-core#1113), but it asks about the tool file
    /// under a firmware path, so it needs a downloaded package. This answer is needed before that:
    /// the FLASH WIFI button binds to it, and the firmware flow decides here before it downloads
    /// anything. daqifi-core#271 tracks a WiFi flash that runs on every platform.
    /// </para>
    /// </remarks>
    public static bool CanFlashWifiModule => OperatingSystem.IsWindows();

    /// <summary>
    /// What the user is told wherever the WiFi module cannot be flashed. Stated as a limitation of
    /// the machine rather than as a failure, because "try again" is advice that can never work here.
    /// </summary>
    public const string WifiFlashUnavailableMessage =
        "WiFi module flashing requires Windows — Microchip ships the WINC flash tool as a Windows program.";

    /// <summary>
    /// This coordinator's answer to <see cref="CanFlashWifiModule"/>. Seeded from the static in
    /// production; overridable so unit tests can exercise both platform branches on one machine,
    /// the same way <see cref="_wifiBridgeEntryPace"/> is overridable.
    /// </summary>
    private readonly bool _canFlashWifiModule;

    /// <summary>
    /// Reads the firmware version from a status reply that the device sends after the write;
    /// <c>null</c> when it is not known (issues #566 and #570). Production:
    /// <see cref="PostRestartFirmwareVersion.ReadAsync"/>. Overridable so unit tests can give the reply
    /// without a device. See <see cref="PostRestartFirmwareVersion"/> for why this is not
    /// <c>Metadata.FirmwareVersion</c>.
    /// </summary>
    private readonly Func<DaqifiDevice, CancellationToken, Task<string?>> _readPostRestartVersion;

    /// <summary>
    /// Reads the WiFi settings from a status reply that the device sends once it has completed its
    /// start after the write; <c>null</c> when they are not known (issue #642). Production:
    /// <see cref="PostRestartNetworkSettings.ReadAsync"/>, which waits out the firmware's first
    /// seconds before it asks. Overridable so unit tests can give the reply without a device or a wait.
    /// </summary>
    private readonly Func<DaqifiDevice, CancellationToken, Task<ReportedNetworkSettings?>> _readPostRestartNetworkSettings;
    #endregion

    #region Constructor
    /// <summary>
    /// Creates the coordinator. All firmware collaborators are required and injected; the
    /// composition root (the view model / DI container) is responsible for building the production
    /// defaults so this class never news up service clients or reaches into singletons.
    /// </summary>
    /// <param name="host">The host view-model surface the coordinator reads input from and pushes state to.</param>
    /// <param name="firmwareUpdateService">PIC32 firmware update service.</param>
    /// <param name="firmwareDownloadService">Firmware package download service.</param>
    /// <param name="firmwareLogger">Logger passed to the WiFi update service built by <see cref="CreateWifiFirmwareUpdateService"/>.</param>
    /// <param name="appLogger">Application logger used for diagnostics and Sentry breadcrumbs.</param>
    /// <param name="firmwareDataDirectory">Base directory under which firmware packages are downloaded.</param>
    /// <param name="wifiUpdateModeSettleDelay">
    /// Overrides the pace of Core's WiFi bridge confirmation
    /// (<see cref="FirmwareUpdateServiceOptions.PostWifiBridgeEntryDelay"/>). Null uses Core's
    /// default; tests pass <see cref="TimeSpan.Zero"/> so the confirmation does not pause.
    /// </param>
    /// <param name="watcher">
    /// App-global bootloader watcher whose discovery is suspended around the PIC32 flash so it doesn't
    /// grab the rebooting device. Null is tolerated (tests / no watcher).
    /// </param>
    /// <param name="canFlashWifiModule">
    /// Overrides whether this machine can flash the WINC module. Null uses
    /// <see cref="CanFlashWifiModule"/>; tests pass both values so the platform decision is covered
    /// on either side without needing two operating systems.
    /// </param>
    /// <param name="readPostRestartVersion">
    /// Overrides how the version is read from the restarted device. Null uses
    /// <see cref="PostRestartFirmwareVersion.ReadAsync"/>; tests pass a fake so the reading is set
    /// without a device. The result is null when the version is not known (issues #566 and #570).
    /// </param>
    /// <param name="wifiFlashToolRunner">
    /// Overrides how the WINC flash tool is started. Null uses Core's
    /// <see cref="ProcessExternalProcessRunner"/>; tests pass a fake so no process starts.
    /// </param>
    /// <param name="readPostRestartNetworkSettings">
    /// Overrides how the WiFi settings are read from the restarted device. Null uses
    /// <see cref="PostRestartNetworkSettings.ReadAsync"/>; tests pass a fake so the reply is set
    /// without a device and without its settle delay. The result is null when the settings are not
    /// known (issue #642).
    /// </param>
    public FirmwareUpdateCoordinator(
        IFirmwareUpdateHost host,
        IFirmwareUpdateService firmwareUpdateService,
        IFirmwareDownloadService firmwareDownloadService,
        ILogger<FirmwareUpdateService> firmwareLogger,
        IAppLogger appLogger,
        string firmwareDataDirectory,
        TimeSpan? wifiUpdateModeSettleDelay = null,
        IBootloaderWatcher? watcher = null,
        bool? canFlashWifiModule = null,
        Func<DaqifiDevice, CancellationToken, Task<string?>>? readPostRestartVersion = null,
        IExternalProcessRunner? wifiFlashToolRunner = null,
        Func<DaqifiDevice, CancellationToken, Task<ReportedNetworkSettings?>>? readPostRestartNetworkSettings = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _firmwareUpdateService = firmwareUpdateService ?? throw new ArgumentNullException(nameof(firmwareUpdateService));
        _firmwareDownloadService = firmwareDownloadService ?? throw new ArgumentNullException(nameof(firmwareDownloadService));
        _firmwareLogger = firmwareLogger ?? throw new ArgumentNullException(nameof(firmwareLogger));
        _appLogger = appLogger ?? throw new ArgumentNullException(nameof(appLogger));
        _firmwareDataDirectory = firmwareDataDirectory ?? throw new ArgumentNullException(nameof(firmwareDataDirectory));
        _calibration = new CalibrationKeeper(firmwareDataDirectory, appLogger);
        _wifiBridgeEntryPace = wifiUpdateModeSettleDelay;
        _watcher = watcher;
        _canFlashWifiModule = canFlashWifiModule ?? CanFlashWifiModule;
        _readPostRestartVersion = readPostRestartVersion
            ?? ((device, token) => PostRestartFirmwareVersion.ReadAsync(device, cancellationToken: token));
        _wifiFlashToolRunner = wifiFlashToolRunner ?? new ProcessExternalProcessRunner();
        _readPostRestartNetworkSettings = readPostRestartNetworkSettings
            ?? ((device, token) => PostRestartNetworkSettings.ReadAsync(device, cancellationToken: token));
    }
    #endregion

    #region Public Properties
    /// <summary>
    /// The latest firmware version discovered by <see cref="RefreshFirmwareUpdatesAsync"/>, or an
    /// empty string if no check has succeeded yet. Read by the host to flag outdated devices.
    /// </summary>
    public string LatestFirmwareVersion => _latestFirmwareVersion;

    /// <summary>
    /// The release tag of <see cref="LatestFirmwareVersion"/> (for example <c>v3.9.0</c>), or an
    /// empty string if no check has succeeded yet. The drawer makes the release-notes link from it
    /// (issue #569).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string LatestFirmwareTag => _latestFirmwareTag;
    #endregion

    #region Upload firmware and update processes
    /// <summary>
    /// Runs a firmware update for the host's selected device. A user-selected <c>.hex</c> file
    /// triggers a manual (PIC32-only) upload; otherwise the latest package is downloaded and both the
    /// PIC32 and WiFi modules are flashed.
    /// </summary>
    public async Task UploadFirmwareAsync()
    {
        if (_host.IsFirmwareUploading)
        {
            return;
        }

        if (_host.SelectedDevice?.ConnectionType != ConnectionType.Usb)
        {
            return;
        }

        if (_host.SelectedDevice is not SerialStreamingDevice serialStreamingDevice)
        {
            return;
        }

        // The drawer has no update control for such a board. This covers every other way here, and a
        // chosen file too: the write itself is for the processor of the Nyquist.
        if (!IsNyquist(serialStreamingDevice))
        {
            RefuseNotANyquist(serialStreamingDevice);
            return;
        }

        // Issue #564: one click on UPDATE used to start the write. Ask first, and touch nothing —
        // not the flag, not the status line, not the WiFi probe — until the user says yes. The
        // preparation pins the exact firmware the prompt names; see PrepareUploadAsync.
        var prepared = await PrepareUploadAsync(serialStreamingDevice);
        if (prepared is not { } firmware)
        {
            return;
        }

        var run = new UpdateRun(serialStreamingDevice, firmware);

        _host.SelectedDeviceSupportsFirmwareUpdate = true;
        _host.HasErrorOccured = false;
        _host.IsUploadComplete = false;
        _host.UploadFirmwareProgress = 0;
        _host.UploadWiFiProgress = 0;

        // Open the run BEFORE the first status write. The status line is rendered only while
        // IsFirmwareUploading is true (issue #241), so a message written ahead of this call can
        // never reach the user — which is what made "Preparing firmware update..." invisible.
        //
        // Nothing may sit between this call and the try: BeginUpload raises the uploading flag, and
        // a throw before the try would leave it raised with no finally to lower it — the pane stuck
        // "uploading" behind a Cancel button with nothing left to cancel. Every statement the
        // preamble used to run before opening the run therefore moved inside.
        var cancellationToken = BeginUpload();
        try
        {
            await RunUpdateAsync(run, cancellationToken);
        }
        // A timeout of the download is an OperationCanceledException too, but no user canceled.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _host.FirmwareUpdateStatusText = "Firmware update canceled.";
            _appLogger.Warning("Firmware update canceled by user.");
            _appLogger.AddBreadcrumb("firmware", "Firmware update cancelled", Common.Loggers.BreadcrumbLevel.Warning);

            // The status line above goes away with the run. After Core has touched the device, the user
            // must know what is on it. A cancel is not a failure, so HasErrorOccured stays down.
            if (run.EndedFlashCondition is { } condition)
            {
                _host.ShowFirmwareError(FirmwareUpdateMessages.UpdateCanceled(condition));
            }
        }
        catch (FirmwareUpdateException ex)
        {
            HandleFirmwareUpdateException(ex);
        }
        // Not after the write: by then the firmware on the device has changed.
        catch (InvalidDataException ex) when (!run.MainFirmwareWritten)
        {
            // Core refuses the file before it sends anything to the board.
            run.EndedFlashCondition = Pic32FlashCondition.NotChanged;
            _host.HasErrorOccured = true;
            _host.ShowFirmwareError(FirmwareFailureClassifier.ReportRefusedFile(ex, _appLogger));
        }
        catch (Exception ex)
        {
            _host.HasErrorOccured = true;
            _appLogger.Error(ex, "Problem Uploading Firmware");
            _appLogger.AddBreadcrumb("firmware", "Firmware update failed", Common.Loggers.BreadcrumbLevel.Error);
            _host.ShowFirmwareError("Firmware update failed. Please try again.");
        }
        finally
        {
            _firmwareUpdateService.StateChanged -= run.OnFlashStateChanged;

            // The board was not written, so it still has what the file has.
            if (run.Calibration == CalibrationBeforeUpdate.Saved
                && (!run.FlashStarted || run.EndedFlashCondition == Pic32FlashCondition.NotChanged))
            {
                _calibration.Discard(serialStreamingDevice.DeviceSerialNo);
            }

            EndUpload();
            _host.DeviceBeingUpdated = null;
            if (serialStreamingDevice.IsConnected)
            {
                OfferCalibrationRestore(serialStreamingDevice);
            }

            // Consume any manual .hex selection so the auto/manual decision is a per-run input,
            // not sticky session state. A manual upload is intentionally PIC32-only (no WiFi),
            // and a run is manual when FirmwareFilePath is not empty. Without this
            // reset a prior manual selection would trap every later run in manual mode and
            // silently skip the WiFi-module flash until the app is restarted — the symmetric
            // case of issue #599. The next run defaults to a full auto-update unless the user
            // explicitly re-selects a file. (The auto path never writes this property.)
            _host.FirmwareFilePath = string.Empty;

            // Refresh the release list only now that the run has closed, and do not await it: the
            // lookup takes no token, so it must never hold IsFirmwareUploading up or delay the
            // success dialog (issue #566). It catches its own failures. RecheckFirmwareAfterWrite
            // has already settled the notification against the recorded release; this pass picks
            // up a release published since that one was recorded.
            if (run.MainFirmwareRechecked)
            {
                _ = RefreshFirmwareUpdatesAsync();
            }
        }
    }

    /// <summary>What one run has done to the board so far, for the code that ends the run.</summary>
    private sealed class UpdateRun(SerialStreamingDevice device, PreparedFirmware firmware)
    {
        public SerialStreamingDevice Device { get; } = device;

        public PreparedFirmware Firmware { get; } = firmware;

        /// <summary>The user chose a file: only the main firmware is written, not the WiFi module.</summary>
        public bool IsManual => Firmware.Release is null;

        public CalibrationBeforeUpdate Calibration { get; set; } = CalibrationBeforeUpdate.Unknown;

        /// <summary>Core was asked to write the main firmware.</summary>
        public bool FlashStarted { get; set; }

        /// <summary>The write of the main firmware has completed.</summary>
        public bool MainFirmwareWritten { get; set; }

        /// <summary>The run got as far as its result, so the release list is worth a refresh after it.</summary>
        public bool MainFirmwareRechecked { get; set; }

        /// <summary>
        /// What a canceled flash left on the device. Core reports it only in the last state event of the
        /// run: the OperationCanceledException says nothing about it.
        /// </summary>
        public Pic32FlashCondition? EndedFlashCondition { get; set; }

        public void OnFlashStateChanged(object? sender, FirmwareUpdateStateChangedEventArgs e) =>
            EndedFlashCondition = e.FlashCondition;
    }

    /// <summary>What the board was before the write, to compare with what it is after it.</summary>
    private readonly record struct BoardBeforeUpdate(
        string Version, ReportedNetworkSettings? Network, string? Name, bool UsesCalibration);

    /// <summary>How the WiFi step ended. The main firmware is installed in each case.</summary>
    private enum WifiStepResult { Completed, Failed, Canceled }

    /// <summary>
    /// The update itself. It returns early when the user or the state of the board stops it, and throws when it
    /// fails or is canceled: <see cref="UploadFirmwareAsync"/> reports that and ends the run.
    /// </summary>
    private async Task RunUpdateAsync(UpdateRun run, CancellationToken cancellationToken)
    {
        var device = run.Device;
        _host.FirmwareUpdateStatusText = "Preparing firmware update...";
        _host.DeviceBeingUpdated = _host.SelectedDevice;

        // Read before the flash for the success dialog (issue #570): the device still reports
        // the version it had.
        var previousVersion = device.DeviceVersion;

        // Read before the flash for the WiFi text (issue #644): the WiFi settings the device
        // reported before the update, to compare with what it reports after it. From the
        // device's metadata, not from the drawer, which can hold values the user typed and
        // did not apply.
        var networkBeforeUpdate = ReportedNetworkSettingsOf(device.Metadata);

        _appLogger.AddBreadcrumb("firmware", $"Firmware update started for {device.Name}");

        // Quiesce only now that the run is open, so a fault here still runs the finally (which clears
        // IsFirmwareUploading and DeviceBeingUpdated); otherwise the UI could stay stuck "uploading".
        // Pass the upload token so a CancelUpload() interrupts the wait rather than blocking on it.
        await _host.QuiesceWifiFirmwareProbeAsync(cancellationToken);

        var coreDevice = device.ConnectedCoreStreamingDevice;

        if (!coreDevice.IsConnected)
        {
            // A user asking to update a device they've since disconnected is an expected
            // user/environmental condition, not an app bug — log a Warning (no Sentry capture)
            // and surface the guidance notification below (port of #714).
            _appLogger.Warning($"Device {device.Name} is not connected. Cannot update firmware on a disconnected device.");
            _host.Notifications.Add(new Notifications
            {
                Message = $"Please connect device {DeviceLabels.For(device)} before attempting firmware update.",
                DeviceSerialNo = device.DeviceSerialNo
            });

            return;
        }

        // Core puts the values of the first status after the restart in the same channels.
        var before = new BoardBeforeUpdate(
            previousVersion, networkBeforeUpdate, device.FriendlyName, UsesCalibration(coreDevice));

        var firmwarePath = await GetFirmwareFileAsync(run, cancellationToken);

        // The last step before the write, because a download can take long.
        if (!await MayTakeBoardAsync(device, cancellationToken))
        {
            return;
        }

        if (await SaveCalibrationAsync(device, coreDevice, cancellationToken) is not { } saved)
        {
            return;
        }

        run.Calibration = saved;

        // The SD card pane can have started before this run took the device. It starts nothing after
        // that, so this is the last word.
        if (_host.RefusedDuringSdCardTransfer())
        {
            return;
        }

        if (await WriteMainFirmwareAsync(run, coreDevice, firmwarePath, cancellationToken))
        {
            await CompleteUpdateAsync(run, coreDevice, before, cancellationToken);
        }
    }

    /// <summary>
    /// The path of the firmware file that the prompt named (issue #564): the release resolved before the
    /// prompt, downloaded by its tag, or the path read before the prompt.
    /// </summary>
    /// <remarks>
    /// The path of a download never goes into the bound FirmwareFilePath property. The NEXT in-session update
    /// would then look like a manual upload, which is one with a path in that property, and silently skip the
    /// WiFi-module step until the app is restarted. See issue #599.
    /// </remarks>
    private async Task<string> GetFirmwareFileAsync(UpdateRun run, CancellationToken cancellationToken)
    {
        var path = run.Firmware.ManualFirmwarePath;
        if (run.Firmware.Release is { } release)
        {
            _host.FirmwareUpdateStatusText = "Downloading latest firmware package...";
            path = await _firmwareDownloadService.DownloadFirmwareByTagAsync(
                release.TagName,
                GetFirmwareDownloadDirectory(),
                cancellationToken: cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("Firmware file path is invalid or does not exist.", path);
        }

        return path;
    }

    /// <summary>
    /// Whether the update can take the board: no other program uses it, or the user says to go on. Tells the
    /// user when another program has it.
    /// </summary>
    private async Task<bool> MayTakeBoardAsync(SerialStreamingDevice device, CancellationToken cancellationToken)
    {
        var otherProgram = await AskOtherProgramUse(device, cancellationToken);
        var question = otherProgram switch
        {
            OtherProgramUse.OwnStream => AbstractStreamingDevice.UpdateEndsOwnStreamQuestion,
            OtherProgramUse.Possible => AbstractStreamingDevice.UpdateWithoutAnswerQuestion,
            _ => null
        };
        if (question is not null
            && !await _host.ConfirmFirmwareUpdateAsync(FirmwareUpdateConfirmTitle, question, cancellationToken))
        {
            return false;
        }

        if (otherProgram == OtherProgramUse.Known
            || (otherProgram == OtherProgramUse.OwnStream
                && await device.IsTakenByAnotherProgramAsync(cancellationToken)))
        {
            _appLogger.Warning($"No firmware update of {device.Name}: it streams or logs for another program.");
            _host.HasErrorOccured = true;
            _host.ShowFirmwareError(device.WhyInUse("The firmware update did not start."));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Writes the main firmware (PIC32). False when the board turned out to be one that this firmware is not for.
    /// </summary>
    private async Task<bool> WriteMainFirmwareAsync(
        UpdateRun run, DaqifiStreamingDevice coreDevice, string firmwarePath, CancellationToken cancellationToken)
    {
        // The status line is made from the report's State, in user words (issue #570). Core's
        // CurrentOperation is its own engineering text ("Programming record 4587 of 54957") and
        // goes to no screen; the progress bar shows the amount.
        var pic32Progress = new Progress<FirmwareUpdateProgress>(report =>
        {
            _host.UploadFirmwareProgress = Math.Clamp((int)Math.Round(report.PercentComplete), 0, 100);
            _host.FirmwareUpdateStatusText = FirmwareUpdateMessages.DescribeState(report.State);
        });

        // Suspend the watcher's HID discovery for just the PIC32 flash: the connected device reboots
        // into the bootloader here, and the watcher must not grab it out from under this flasher.
        // Existing holds on OTHER sitting bootloaders stay alive.
        var watcherLease = _watcher != null ? await _watcher.SuspendDiscoveryAsync() : null;
        await using (watcherLease)
        {
            // Again, and after the last wait: a status of the device can change its type while the
            // question is open or the file downloads.
            if (!IsNyquist(run.Device))
            {
                _host.HasErrorOccured = true;
                RefuseNotANyquist(run.Device);
                return false;
            }

            // Resolve the connected device's location BEFORE it reboots into the bootloader — its
            // future HID device path doesn't exist yet, but its physical USB location is stable
            // across the mode transition (issue #655). Passing it lets Core's post-reboot bootloader
            // search target the exact physical device even if another bootloader is sitting held.
            _firmwareUpdateService.StateChanged += run.OnFlashStateChanged;
            run.FlashStarted = true;
            await _firmwareUpdateService.UpdateFirmwareAsync(
                coreDevice,
                firmwarePath,
                new FirmwareUpdateTarget { LocationKey = run.Device.LocationKey },
                pic32Progress,
                cancellationToken);
        }

        run.MainFirmwareWritten = true;
        return true;
    }

    /// <summary>
    /// The steps after the write of the main firmware: reads the version, restores the calibration, updates the
    /// WiFi module, reads the WiFi settings, and tells the user the result.
    /// </summary>
    private async Task CompleteUpdateAsync(
        UpdateRun run, DaqifiStreamingDevice coreDevice, BoardBeforeUpdate before, CancellationToken cancellationToken)
    {
        var device = run.Device;

        // The success dialog names the version the device reports AFTER its restart (issue #570):
        // from one status reply that the restarted device sends, not from Core's shared metadata,
        // which keeps an earlier value when a reply has no version. Null means "not known". The
        // run's token ends the wait at once on Cancel. Shared with #566 by design (same block).

        // The write has completed. A Cancel during this read must not report the run as
        // canceled: the device is already written. The version is then unknown (issues #566, #570).
        var reportedVersion = await ReadUnlessCanceledAsync(() => _readPostRestartVersion(coreDevice, cancellationToken));

        // Before the WiFi step, which can fail and end the run. The user's Cancel does not stop this: the
        // firmware is written, and without its calibration the board measures wrong values.
        var (calibrationText, calibrationFailed) = run.Calibration is CalibrationBeforeUpdate.Saved or CalibrationBeforeUpdate.SavedEarlier
            ? await RestoreCalibrationAfterUpdateAsync(device)
            : (null, false);

        var wifiStep = run.IsManual ? WifiStepResult.Completed : await RunWifiStepAsync(device, cancellationToken);

        // Issue #642: the drawer kept WiFi settings that the update had erased. Read them again
        // now that the device has completed its start, and put what the device reports in the
        // drawer. Like the version read, a Cancel here does not cancel a run whose writes are
        // complete: the settings are then unknown and the drawer keeps what it has. A Cancel in the
        // WiFi step leaves them unknown too: the user does not want to wait for another read.
        ReportedNetworkSettings? networkAfterUpdate = null;
        if (wifiStep != WifiStepResult.Canceled)
        {
            _host.FirmwareUpdateStatusText = ReadingWifiSettingsStatus;
            networkAfterUpdate = await ReadUnlessCanceledAsync(
                () => _readPostRestartNetworkSettings(coreDevice, cancellationToken));
        }

        if (networkAfterUpdate != null)
        {
            device.ApplyReportedNetworkSettings(networkAfterUpdate);
        }

        RecheckFirmwareAfterWrite(device, reportedVersion);
        run.MainFirmwareRechecked = true;

        _host.IsUploadComplete = wifiStep == WifiStepResult.Completed;

        // A full bar after the run reads as "something is still at 100 %" and invites a second
        // write of the same version (issue #570). The finished run is the dialog's to report.
        _host.UploadFirmwareProgress = 0;
        _host.UploadWiFiProgress = 0;

        // One name for the device in the dialog and in the notification (issues #644, #816).
        var deviceName = DeviceLabels.For(device);
        var wifiText = SettingsAfterUpdate(run, coreDevice, before, networkAfterUpdate, deviceName);
        if (wifiText != null)
        {
            // The button is for a change of the WiFi settings, or when it is not known.
            var offersWifiSettings = FirmwareUpdateMessages.WifiSettingsAfterUpdate(
                deviceName, before.Network, networkAfterUpdate) != null;
            NotifySettingsAfterUpdate(device, wifiText, offersWifiSettings);
        }

        // The device and both versions (issue #570), then what the user must do next (issues
        // #564 and #644) — nothing when the WiFi settings did not change.
        var wifiStepText = wifiStep switch
        {
            WifiStepResult.Failed => FirmwareUpdateMessages.WifiModuleStepFailed,
            WifiStepResult.Canceled => FirmwareUpdateMessages.WifiModuleStepCanceled(_wifiFlashReached),
            _ => null
        };
        string?[] resultTexts =
        [
            FirmwareUpdateMessages.UpdateSucceeded(deviceName, before.Version, reportedVersion),
            wifiStepText, calibrationText, wifiText
        ];
        var resultText = string.Join("\n\n", resultTexts.Where(text => text != null));

        if (wifiStep == WifiStepResult.Failed)
        {
            _host.HasErrorOccured = true;
            _host.ShowFirmwareError(resultText);
        }
        else if (wifiStep == WifiStepResult.Canceled || calibrationFailed)
        {
            // As for a canceled write in UploadFirmwareAsync: a cancel is not a failure, so HasErrorOccured stays down. Nor
            // did the update fail when only the restore of the calibration did.
            _host.ShowFirmwareError(resultText);
        }
        else
        {
            _appLogger.AddBreadcrumb("firmware", "Firmware update completed");
            _host.ShowFirmwareUpdateSucceeded(resultText);
        }
    }

    /// <summary>What the user must know about the settings that the update changed, or null for nothing.</summary>
    private static string? SettingsAfterUpdate(
        UpdateRun run, DaqifiStreamingDevice coreDevice, BoardBeforeUpdate before, ReportedNetworkSettings? networkAfterUpdate,
        string deviceName)
    {
        // Without a status after the restart, Core still has the calibration and the name from before.
        var statusRead = networkAfterUpdate != null;
        return FirmwareUpdateMessages.WifiSettingsAfterUpdate(
            deviceName, before.Network, networkAfterUpdate,
            // What the app read or restored itself needs no guess, and has its own text.
            calibrationErased: run.Calibration != CalibrationBeforeUpdate.Unknown ? false
                : statusRead && before.UsesCalibration ? !UsesCalibration(coreDevice) : null,
            erasedName: statusRead && string.IsNullOrWhiteSpace(coreDevice.Metadata.FriendlyName) ? before.Name : null);
    }

    /// <summary>
    /// What <paramref name="read"/> gives, or null for "not known" when the user cancels it: the board is written
    /// by then, so a Cancel of a read does not cancel the run.
    /// </summary>
    private static async Task<T?> ReadUnlessCanceledAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Updates the WiFi module, and says how that ended.</summary>
    /// <remarks>
    /// The main firmware is installed by now, so a WiFi step that fails must not report the whole update as
    /// failed: the user then flashed the main firmware a second time. The run goes on and says at its end what is
    /// true of both. A failure that Core reports from the WiFi flash itself keeps its own text, with Core's
    /// recovery guidance, so it is thrown. A timeout of the download is an OperationCanceledException too, so only
    /// the run's token says that the user canceled.
    /// </remarks>
    private async Task<WifiStepResult> RunWifiStepAsync(SerialStreamingDevice device, CancellationToken cancellationToken)
    {
        try
        {
            await UpdateWifiModuleAsync(device, cancellationToken);
            return WifiStepResult.Completed;
        }
        catch (Exception ex) when (ex is not FirmwareUpdateException
            && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            _appLogger.Error(ex, "The WiFi module was not updated after the main firmware was installed");
            _appLogger.AddBreadcrumb("firmware", "WiFi firmware update failed", Common.Loggers.BreadcrumbLevel.Error);
            return WifiStepResult.Failed;
        }
        // The user's Cancel stops this step only. The run goes on as after a failed step, without
        // the error: the main firmware is installed, and the user must know that.
        catch (OperationCanceledException)
        {
            _host.FirmwareUpdateStatusText = "Firmware update canceled.";
            _appLogger.Warning("The WiFi module update was canceled by user after the main firmware was installed.");
            _appLogger.AddBreadcrumb("firmware", "WiFi firmware update cancelled", Common.Loggers.BreadcrumbLevel.Warning);
            return WifiStepResult.Canceled;
        }
    }

    /// <summary>
    /// Saves the calibration of the board, because the write can erase it. When that does not work, the user
    /// decides. Null when the user does not want to go on.
    /// </summary>
    private async Task<CalibrationBeforeUpdate?> SaveCalibrationAsync(
        SerialStreamingDevice device, Daqifi.Core.Device.IStreamingDevice coreDevice, CancellationToken cancellationToken)
    {
        if (CalibrationOf(device) is not { } board)
        {
            return CalibrationBeforeUpdate.Unknown;
        }

        _host.FirmwareUpdateStatusText = SavingCalibrationStatus;
        try
        {
            // The board refuses to show its calibration while it streams, and the user gave up the stream.
            if (coreDevice.IsStreaming)
            {
                await coreDevice.StopStreamingAsync(cancellationToken);
            }

            return await _calibration.SaveAsync(board, cancellationToken);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            _appLogger.Warning(ex, $"The calibration of {device.Name} could not be saved before the firmware update.");
        }

        return await _host.ConfirmFirmwareUpdateAsync(
            FirmwareUpdateConfirmTitle, FirmwareUpdateMessages.CalibrationNotSaved(DeviceLabels.For(device)), cancellationToken)
            ? CalibrationBeforeUpdate.Unknown
            : null;
    }

    /// <summary>
    /// Restores what the write erased. After a failure a notification offers to try again.
    /// </summary>
    /// <returns>What the user must know, with no text when the board kept its calibration.</returns>
    private async Task<(string? Text, bool Failed)> RestoreCalibrationAfterUpdateAsync(SerialStreamingDevice device)
    {
        _host.FirmwareUpdateStatusText = RestoringCalibrationStatus;
        var name = DeviceLabels.For(device);
        try
        {
            var board = CalibrationOf(device) ?? throw new InvalidOperationException("The device is not connected.");
            var restore = await _calibration.RestoreAsync(board, device.DeviceSerialNo, CancellationToken.None);
            RemoveCalibrationNotification(device);
            return (restore == CalibrationRestore.StillThere ? null : FirmwareUpdateMessages.CalibrationResult(name, restore), false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _appLogger.Error(ex, "The calibration could not be restored after the firmware update");
            AddCalibrationNotification(device);
            return (FirmwareUpdateMessages.CalibrationNotRestored(name), true);
        }
    }

    /// <summary>
    /// Offers to restore the calibration of a connected board, when an update saved it and did not bring it
    /// back: the update failed after the erase, or the app ended. Call it on the UI thread.
    /// </summary>
    public void OfferCalibrationRestore(IStreamingDevice device)
    {
        // During an update the file is there too, and the update restores it.
        if (!_host.IsFirmwareUploading && _calibration.HasSaved(device.DeviceSerialNo))
        {
            AddCalibrationNotification(device);
        }
    }

    private bool _isRestoringCalibration;

    /// <summary>Restores the saved calibration of a connected board, from the button of the notification.</summary>
    internal async Task RestoreSavedCalibrationAsync(IStreamingDevice device)
    {
        if (_isRestoringCalibration || _host.IsFirmwareUploading || _host.RefusedCalibrationRestore())
        {
            return;
        }

        _isRestoringCalibration = true;
        var name = DeviceLabels.For(device);
        try
        {
            var board = CalibrationOf(device) ?? throw new InvalidOperationException("The device is not connected.");
            var restore = await _calibration.RestoreAsync(board, device.DeviceSerialNo, CancellationToken.None);
            RemoveCalibrationNotification(device);
            _host.ShowFirmwareUpdateSucceeded(FirmwareUpdateMessages.CalibrationResult(name, restore));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _appLogger.Error(ex, "The saved calibration could not be restored");
            _host.ShowFirmwareError(FirmwareUpdateMessages.CalibrationNotRestored(name));
        }
        finally
        {
            _isRestoringCalibration = false;
        }
    }

    private void AddCalibrationNotification(IStreamingDevice device)
    {
        if (_host.Notifications.Any(notice => IsCalibrationNotificationOf(notice, device)))
        {
            return;
        }

        _host.Notifications.Add(new Notifications
        {
            Message = FirmwareUpdateMessages.CalibrationWaits(DeviceLabels.For(device)),
            DeviceSerialNo = device.DeviceSerialNo,
            IsCalibrationToRestore = true,
            ActionText = FirmwareUpdateMessages.RestoreCalibrationActionText,
            Action = new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(() => RestoreSavedCalibrationAsync(
                // The board can have connected again since, as another object.
                _host.ConnectedDevices.FirstOrDefault(other => DeviceSerials.SameDevice(other.DeviceSerialNo, device.DeviceSerialNo)) ?? device)),
        });
    }

    private void RemoveCalibrationNotification(IStreamingDevice device)
    {
        foreach (var notice in _host.Notifications.Where(notice => IsCalibrationNotificationOf(notice, device)).ToList())
        {
            _host.Notifications.Remove(notice);
        }
    }

    private static bool IsCalibrationNotificationOf(Notifications notice, IStreamingDevice device) =>
        notice.IsCalibrationToRestore && DeviceSerials.SameDevice(notice.DeviceSerialNo, device.DeviceSerialNo);

    /// <summary>
    /// Settles the outdated-firmware notification and
    /// <see cref="Daqifi.Desktop.Device.IStreamingDevice.IsFirmwareOutdated"/> for the device a write
    /// has just succeeded on, before the success dialog tells the user the update is done
    /// (issue #566). Makes no network request.
    /// <para>
    /// <see cref="RefreshFirmwareUpdatesAsync"/> is otherwise reached only from the end of the
    /// shell's <c>UpdateUi</c>, which runs on a connection-manager or logging-manager property
    /// change. The device stays in the connected list for the whole update by design, so nothing
    /// raises one when the update completes: a successful update left "has Outdated Firmware"
    /// standing beside a tile that already showed the new version.
    /// </para>
    /// <para>
    /// The comparison is against the release already recorded in <see cref="_latestFirmwareVersion"/>,
    /// the one the standing notification was raised for, and not a fresh release lookup. That lookup
    /// takes no token: run inside the write it would hold the upload open (Cancel enabled over a
    /// finished write) for as long as GitHub takes to answer once the release cache has expired, and
    /// on a failure it would leave the old notification standing. The release list is refreshed
    /// separately, after the run has closed (see the end of <see cref="UploadFirmwareAsync"/>).
    /// The decision is <see cref="CompareWithRelease"/>, the one the full check uses (issue #569),
    /// so the same installed version and release give the same answer here and there — including a
    /// reported version that does not parse, which both treat as unknown (issue #583), and
    /// pre-release ordering.
    /// </para>
    /// <para>
    /// The device's version is <paramref name="reportedVersion"/>: the version in a fresh status
    /// reply of the restarted device, read by <see cref="_readPostRestartVersion"/> once the write
    /// has returned. It is NOT <c>Metadata.FirmwareVersion</c>. Core keeps that field when a reply
    /// omits the version, and Core can complete the write even when its initialization after the
    /// reconnect fails — so the field can still hold the version from before the write, and
    /// comparing it would keep the obsolete notification with nothing to show it was stale.
    /// </para>
    /// <para>
    /// Both directions are settled, not only removal: a manual <c>.hex</c> can install an OLDER
    /// image, and the notification must then stay, or come back.
    /// </para>
    /// <para>
    /// When the version is not known (<paramref name="reportedVersion"/> is <c>null</c>), nothing
    /// changes: not <c>DeviceVersion</c>, not <c>IsFirmwareOutdated</c>, not the notification, and no
    /// comparison is recorded for the drawer. When no release has been recorded, there is nothing to
    /// compare with, so the version is copied to the device and nothing else changes. The refresh
    /// after the run reads the wrapper's <c>DeviceVersion</c> — still the old value when the version is
    /// unknown — so it keeps the notification too: "unknown" is never turned into a guess.
    /// </para>
    /// </summary>
    private void RecheckFirmwareAfterWrite(
        SerialStreamingDevice serialStreamingDevice,
        string? reportedVersion)
    {
        if (string.IsNullOrWhiteSpace(reportedVersion))
        {
            return;
        }

        var restartedVersion = reportedVersion;

        serialStreamingDevice.DeviceVersion = restartedVersion;

        var recordedRelease = _latestFirmwareVersion;
        if (!FirmwareVersion.TryParse(recordedRelease, out var latest))
        {
            return;
        }

        // The full check's own decision, on the release this coordinator recorded (issue #569).
        // Recording it as the device's result matters: without it the drawer keeps the result from
        // before the write — "3.8.0, outdated" for a device that now reports 3.9.0 — and shows no
        // result at all until the refresh after the run answers, which it may never do while
        // GitHub is unavailable.
        ApplyFirmwareComparison(
            serialStreamingDevice,
            restartedVersion,
            recordedRelease,
            new FirmwareReleaseInfo { Version = latest, TagName = _latestFirmwareTag, IsPreRelease = latest.IsPreRelease },
            _host.ConnectedDevices);

        // Announce, as every check does at its end, so an open drawer reads the result again. The
        // release is the one already recorded: no lookup, so nothing here waits on the network.
        _host.SetLatestFirmwareRelease(recordedRelease, _latestFirmwareTag);
    }

    /// <summary>
    /// The firmware a confirmed preparation pinned: the manual file the prompt named, or the release
    /// it named. Exactly one is set.
    /// </summary>
    private readonly record struct PreparedFirmware(string? ManualFirmwarePath, FirmwareReleaseInfo? Release);

    /// <summary>
    /// The pending preparation — the release lookup and the prompt in front of a write — or null when
    /// none is pending (issue #564). Written on the UI thread only, like <see cref="_firmwareUploadCts"/>,
    /// and for the same reason never disposed: a <see cref="CancelPreparation"/> that has already read
    /// it can then only signal a live or finished source.
    /// </summary>
    private CancellationTokenSource? _preparationCts;

    /// <summary>
    /// Stops the pending preparation, if any: the release lookup stops waiting, and the host closes
    /// the prompt, because the host ties the prompt to the same token. Called by the host whenever the
    /// surface the user clicked UPDATE on goes away — another tab, a closed drawer, another device —
    /// so a lookup that finishes later can never open a prompt nobody asked to see. A no-op when
    /// nothing is pending, and it never touches a run that has already started.
    /// </summary>
    public void CancelPreparation()
    {
        var preparation = _preparationCts;
        _preparationCts = null;
        preparation?.Cancel();
    }

    /// <summary>
    /// Pins the firmware for a write and asks the user to confirm it. Returns null, and leaves the
    /// device untouched and the uploading flag down, unless the user confirmed and the request is
    /// still current.
    /// <para>
    /// Pin BEFORE the prompt, write only that after it: the manual path is read once, and an
    /// auto-update resolves its release here and downloads that release by tag later. Reading the
    /// bound path again, or downloading "whatever is latest now", after the user answers would let a
    /// newly published release or an edited path put firmware on the device that the prompt never
    /// named.
    /// </para>
    /// <para>
    /// <b>One preparation at a time.</b> A second call while one is pending is ignored: it returns
    /// null at once and the pending one goes on. The UPDATE command is busy for the whole preparation
    /// anyway, so a second click cannot normally reach here; the rule makes the coordinator safe on its
    /// own rather than only behind a disabled button.
    /// </para>
    /// <para>
    /// <b>A stale request ends silently.</b> The lookup awaits the network, and the user can leave
    /// while it runs. <see cref="CancelPreparation"/> stops the wait, and after it — whether or not the
    /// download service honoured the token — the request must still be the current one, not
    /// cancelled, and for the same selected device. Otherwise there is no prompt, no error dialog and
    /// no write: the user went somewhere else, which is not an error.
    /// </para>
    /// </summary>
    private async Task<PreparedFirmware?> PrepareUploadAsync(SerialStreamingDevice device)
    {
        if (_preparationCts != null)
        {
            return null;
        }

        var preparation = new CancellationTokenSource();
        _preparationCts = preparation;
        try
        {
            var manualFirmwarePath = _host.FirmwareFilePath;
            FirmwareReleaseInfo? release = null;
            if (!string.IsNullOrWhiteSpace(manualFirmwarePath))
            {
                if (!File.Exists(manualFirmwarePath))
                {
                    _host.ShowFirmwareError(
                        $"The firmware file {Path.GetFileName(manualFirmwarePath)} does not exist. Select the file again.");
                    return null;
                }
            }
            else
            {
                release = await ResolveReleaseToInstallAsync(preparation.Token);
                if (!IsStillCurrent(preparation, device))
                {
                    return null;
                }

                if (release == null)
                {
                    // A prompt that cannot name the version must not start a write.
                    _host.ShowFirmwareError(ReleaseNotFoundMessage);
                    return null;
                }
            }

            var confirmed = await _host.ConfirmFirmwareUpdateAsync(
                ConfirmTitleFor(device, release),
                DescribeFirmwareUpdate(device, release?.Version.ToString(), manualFirmwarePath),
                preparation.Token);

            // The prompt is awaited too, so the same checks apply after it: the user's "yes" must
            // still describe what would run, and another run must not have started meanwhile.
            if (!confirmed || !IsStillCurrent(preparation, device) || _host.IsFirmwareUploading)
            {
                return null;
            }

            return release is null
                ? new PreparedFirmware(manualFirmwarePath, null)
                : new PreparedFirmware(null, release);
        }
        finally
        {
            if (ReferenceEquals(_preparationCts, preparation))
            {
                _preparationCts = null;
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="preparation"/> is still the request the user is looking at: not
    /// cancelled, not replaced, and for the device the drawer still shows.
    /// </summary>
    private bool IsStillCurrent(CancellationTokenSource preparation, SerialStreamingDevice device) =>
        !preparation.IsCancellationRequested
        && ReferenceEquals(_preparationCts, preparation)
        && ReferenceEquals(_host.SelectedDevice, device);

    /// <summary>
    /// Whether the releases of <c>daqifi-nyquist-firmware</c>, the only ones the app looks up, are for
    /// <paramref name="device"/>. Other boards use the same protocol with another processor. A type that
    /// is not known counts as "no": a write to the wrong board can leave it unable to start (issue #1634).
    /// </summary>
    internal static bool IsNyquist(IStreamingDevice device) =>
        device is not DemoDevice
        && device.DeviceType is DeviceType.Nyquist1 or DeviceType.Nyquist2 or DeviceType.Nyquist3;

    private void RefuseNotANyquist(SerialStreamingDevice device)
    {
        _appLogger.Warning($"No firmware update of {device.Name}: it is not a Nyquist.");
        _host.ShowFirmwareError(NotANyquistMessage);
    }

    /// <summary>Why the app offers no firmware for a board, in the drawer and when a write is refused (issue #1634).</summary>
    internal const string NotANyquistMessage =
        "The app can update the firmware of Nyquist 1, 2 and 3 boards only. This board does not report one of these types.";

    /// <summary>The title of the prompt <see cref="UploadFirmwareAsync"/> shows before a write.</summary>
    internal const string FirmwareUpdateConfirmTitle = "Update firmware?";

    /// <summary>
    /// The title of the same prompt when the release is the version the device already has
    /// (issue #774): the drawer's REINSTALL button leads here.
    /// </summary>
    internal const string FirmwareReinstallConfirmTitle = "Reinstall firmware?";

    /// <summary>
    /// <see cref="FirmwareReinstallConfirmTitle"/> when <paramref name="release"/> is the installed
    /// version, otherwise <see cref="FirmwareUpdateConfirmTitle"/>. A file is never a reinstall:
    /// the app cannot read its version.
    /// </summary>
    internal static string ConfirmTitleFor(IStreamingDevice device, FirmwareReleaseInfo? release) =>
        release != null
        && FirmwareVersion.TryParse(device.DeviceVersion, out var installed)
        && installed.CompareTo(release.Version) == 0
            ? FirmwareReinstallConfirmTitle
            : FirmwareUpdateConfirmTitle;

    /// <summary>
    /// The body of the prompt <see cref="UploadFirmwareAsync"/> shows before a write (issue #564):
    /// which device, from which version to which, how long it takes, what not to do during it, and
    /// what it can erase.
    /// <para>
    /// The erase is the firmware's and the bootloader's, not this app's: the
    /// <see href="https://github.com/daqifi/daqifi-nyquist-firmware/releases/tag/v3.9.0">v3.9.0
    /// release notes</see> say that each in-app update before 3.9.0 erased the WiFi credentials and
    /// the calibration, and that the correction reaches newly manufactured units only. The app cannot
    /// yet tell which bootloader a unit carries, so the warning is given for every unit.
    /// </para>
    /// </summary>
    /// <param name="device">The device the update would write.</param>
    /// <param name="releaseVersion">
    /// The version of the release the run will download, resolved before the prompt. Ignored for a
    /// manual upload.
    /// </param>
    /// <param name="manualFirmwarePath">The user-selected <c>.hex</c> file, or empty for an auto-update.</param>
    internal static string DescribeFirmwareUpdate(
        IStreamingDevice device,
        string? releaseVersion,
        string manualFirmwarePath)
    {
        var installed = string.IsNullOrWhiteSpace(device.DeviceVersion) ? "unknown" : device.DeviceVersion;
        var target = !string.IsNullOrWhiteSpace(manualFirmwarePath)
            ? $"the file {Path.GetFileName(manualFirmwarePath)}"
            : releaseVersion;

        // The name the other firmware messages use, and the serial as a second line: the name can be
        // shared by two boards, and here the user confirms a write to one exact board (issue #644).
        var serialLine = string.IsNullOrWhiteSpace(device.DeviceSerialNo)
            ? string.Empty
            : $"Serial number: {DeviceSerials.ToDisplay(device.DeviceSerialNo)}\n";

        return $"Device: {DeviceLabels.For(device)}\n" +
               serialLine +
               $"Installed version: {installed}\n" +
               $"New version: {target}\n\n" +
               "The update takes approximately 1 minute. The device restarts during the update. " +
               "Do not disconnect the USB cable during the update.\n\n" +
               "The update can erase the WiFi settings of the device. After the update, set them again. " +
               "The app saves the calibration before the update and restores it if the update erases it.";
    }

    /// <summary>The status line while the app reads the calibration, some seconds before the write.</summary>
    internal const string SavingCalibrationStatus = "Saving the calibration of the device...";

    /// <summary>The status line while the app looks at the calibration after the restart, and restores it.</summary>
    internal const string RestoringCalibrationStatus = "Checking the calibration of the device...";

    /// <summary>
    /// The status line while the coordinator reads the WiFi settings of the restarted device
    /// (issue #642). The read waits a few seconds first, so the line says why the run has not ended.
    /// </summary>
    internal const string ReadingWifiSettingsStatus = "Reading the WiFi settings of the device...";

    /// <summary>
    /// What the user is told when no release can be resolved for the prompt. The run stops there: a
    /// prompt that cannot name the version it would write must not start a write.
    /// </summary>
    internal const string ReleaseNotFoundMessage =
        "The app could not find the firmware release to install. " +
        "Make sure that the computer is connected to the internet, then try again.";

    /// <summary>
    /// Resolves the release an auto-update will write, before the prompt names it (issue #564).
    /// Returns null, and logs why, when the lookup fails or finds nothing, and returns null silently
    /// when <paramref name="cancellationToken"/> is cancelled. Asynchronous, so the UI stays live while
    /// it runs, and it runs before the uploading flag goes up, so a failure leaves nothing to lower.
    /// </summary>
    private async Task<FirmwareReleaseInfo?> ResolveReleaseToInstallAsync(CancellationToken cancellationToken)
    {
        try
        {
            // WaitAsync as well as the token: if the service does not honour the token, the wait
            // still ends at once, so a cancelled preparation never keeps the UPDATE command busy.
            var release = await _firmwareDownloadService
                .GetLatestReleaseAsync(includePreRelease: false, cancellationToken)
                .WaitAsync(cancellationToken);
            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
            {
                _appLogger.Warning("Firmware update not started: no firmware release was found.");
                return null;
            }

            return release;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _appLogger.Warning($"Firmware update not started: the firmware release lookup failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Tells the user, after a successful write, what happened to the settings of the device
    /// (issues #564 and #644). The success dialog says it too, but that dialog closes and the status
    /// line is hidden once the run ends, so a notification is the one place this outlives the run. A
    /// device that was set to join a site network comes back as its own access point and WiFi
    /// discovery no longer finds it.
    /// <para>
    /// The button opens the NETWORK section of the device's drawer, as the outdated-firmware
    /// notification's button opens FIRMWARE (issue #569). The text names the device with the same
    /// rule as the success dialog and the rest of the app (<see cref="DeviceLabels.For"/>, issue #816).
    /// </para>
    /// <para>
    /// Owned by the device's serial. A second update replaces this notification of the same device
    /// instead of adding a second one beside it, so the list never shows two texts about the
    /// settings of one device that disagree.
    /// </para>
    /// </summary>
    private void NotifySettingsAfterUpdate(SerialStreamingDevice serialStreamingDevice, string message, bool offersWifiSettings)
    {
        var serial = serialStreamingDevice.DeviceSerialNo;

        foreach (var earlier in _host.Notifications
                     .Where(notification => notification.IsSettingsAfterUpdate
                                            && DeviceSerials.SameDevice(notification.DeviceSerialNo, serial))
                     .ToList())
        {
            _host.Notifications.Remove(earlier);
        }

        _host.Notifications.Add(new Notifications
        {
            Message = message,
            DeviceSerialNo = serial,
            IsSettingsAfterUpdate = true,
            ActionText = offersWifiSettings ? FirmwareUpdateMessages.OpenWifiSettingsActionText : null,
            Action = offersWifiSettings
                ? new CommunityToolkit.Mvvm.Input.RelayCommand(() => _host.ShowNetworkSection(serialStreamingDevice))
                : null,
        });
    }

    /// <summary>
    /// Whether an analog input has a slope or an offset. A device with no calibration, or with an
    /// erased one, reports slope 1 and offset 0 for each input.
    /// </summary>
    private static bool UsesCalibration(DaqifiDevice device) =>
        device.Channels.OfType<IAnalogChannel>().Any(input => input.CalibrationSlope != 1 || input.CalibrationOffset != 0);

    /// <summary>
    /// The WiFi mode and SSID in <paramref name="metadata"/>, or <c>null</c> when it holds neither.
    /// The security type is left out: only the mode and the SSID are compared (issue #644).
    /// </summary>
    internal static ReportedNetworkSettings? ReportedNetworkSettingsOf(DeviceMetadata metadata)
    {
        // Core 2.0 types the mode, null when the device did not report one. A value outside the two
        // modes the app knows is treated the same way, as it was when the field was a number.
        WifiMode? mode = metadata.WifiInfrastructureMode is WifiMode.ExistingNetwork or WifiMode.SelfHosted
            ? metadata.WifiInfrastructureMode
            : null;
        var ssid = string.IsNullOrWhiteSpace(metadata.Ssid) ? null : metadata.Ssid;
        return mode is null && ssid is null ? null : new ReportedNetworkSettings(mode, ssid, null);
    }

    /// <summary>
    /// Runs a user-initiated WiFi-module-only flash, force-flashing whatever version the module
    /// reports. Like <see cref="UploadFirmwareAsync"/>, the run's cancellation source is created and
    /// owned here, so <see cref="CancelUpload"/> signals the token this flash is actually running on.
    /// <para>
    /// The caller previously created its own source and passed only the token, which
    /// <see cref="CancelUpload"/> had no way to reach: Cancel wrote "Canceling firmware update..."
    /// into the status line and the flash ran to completion (issue #234).
    /// </para>
    /// Failures propagate to the caller, which owns this path's notifications and dialogs.
    /// </summary>
    internal async Task UpdateWifiModuleOnlyAsync(SerialStreamingDevice serialStreamingDevice)
    {
        var cancellationToken = BeginUpload();
        try
        {
            // Written here rather than by the caller for the same reason as UploadFirmwareAsync's
            // "Preparing firmware update...": only text written while IsFirmwareUploading is true is
            // rendered (issue #241), and the caller sets neither the flag nor the token. Inside the
            // try, so a throw from the bound setter still reaches the finally that lowers the flag.
            _host.FirmwareUpdateStatusText = "Preparing WiFi firmware update...";

            await UpdateWifiModuleAsync(serialStreamingDevice, cancellationToken, force: true);
        }
        finally
        {
            EndUpload();
        }
    }

    /// <summary>
    /// Requests cancellation of an in-flight firmware upload. No-op when nothing is uploading.
    /// </summary>
    public void CancelUpload()
    {
        // Gate on the source itself rather than on the host's IsFirmwareUploading flag: the flag only
        // says a run is in flight, while a non-null source is what says this object can actually stop
        // it. Announcing a cancellation that cannot be delivered is the defect in issue #234.
        var cts = _firmwareUploadCts;
        if (cts == null)
        {
            return;
        }

        // Announce only while the status line is on screen, which is what IsFirmwareUploading gates
        // (issue #241). The two conditions coincide on the UI thread, where this field is documented
        // to be written — but they part in the one window that is not atomic: a Cancel that has
        // already read a live source, arriving after the run's completion has lowered the flag, would
        // otherwise write "Canceling..." to a hidden control, where the NEXT run would reveal it.
        //
        // The cancel itself is deliberately NOT gated on the flag. A run whose flag has come down
        // must still be stopped; suppressing the announcement costs a message nobody could read,
        // while suppressing the Cancel would be issue #234 all over again.
        if (_host.IsFirmwareUploading)
        {
            _host.FirmwareUpdateStatusText = "Canceling firmware update...";
        }

        cts.Cancel();
    }

    /// <summary>
    /// True while Core works on the PIC32 flash, which includes the erase after a cancel. It does not
    /// need the UI thread to become false, so a forced shutdown can wait for it there.
    /// </summary>
    internal bool IsFlashRunning => _firmwareUpdateService.CurrentState is not
        (FirmwareUpdateState.Idle or FirmwareUpdateState.Complete or FirmwareUpdateState.Failed or FirmwareUpdateState.Recovered);

    /// <summary>
    /// Opens a cancellable firmware run: adopts a fresh cancellation source and marks the host as
    /// uploading, in that order, so the Cancel button is never enabled over a source that does not
    /// exist yet. Returns the run's token — callers use the returned value rather than re-reading the
    /// field, which the run's own completion clears.
    /// </summary>
    private CancellationToken BeginUpload()
    {
        _firmwareUploadCts = new CancellationTokenSource();
        _host.IsFirmwareUploading = true;
        return _firmwareUploadCts.Token;
    }

    /// <summary>
    /// Closes a firmware run by dropping its cancellation source, so a later <see cref="CancelUpload"/>
    /// reads null and no-ops.
    /// <para>
    /// The retired source is deliberately NOT disposed — the same call PR #26 made for the session
    /// viewer's source, for the same reason. Nothing here reads its <c>WaitHandle</c> or gives it a
    /// timer, so there is no unmanaged resource to release, and not disposing removes the
    /// <c>Cancel()</c>-versus-<c>Dispose()</c> race outright: a <see cref="CancelUpload"/> that has
    /// already read the field can then only ever signal a live-or-finished source, which is a harmless
    /// no-op, never a disposed one. Clearing the field first would not achieve that on its own — it
    /// protects only readers that have not read yet. GC reclaims the retired source.
    /// </para>
    /// </summary>
    private void EndUpload()
    {
        _firmwareUploadCts = null;
        _host.IsFirmwareUploading = false;
    }

    internal async Task UpdateWifiModuleAsync(
        SerialStreamingDevice serialStreamingDevice,
        CancellationToken cancellationToken,
        bool force = false)
    {
        _wifiFlashReached = null;

        // Only the Nyquist family carries a separately-flashable WINC1500 module. ESP32 / unknown
        // devices integrate WiFi into the SoC and answer GETChipInfo? with non-version data, which must
        // never be read as "needs flash" — don't attempt an unsupported WiFi flash on them.
        if (!serialStreamingDevice.HasWincWifiModule)
        {
            _appLogger.Information(
                $"{serialStreamingDevice.Name} has no separately-flashable WiFi module; skipping WiFi update.");
            return;
        }

        // What the version check found, carried to the platform gate below so that a notice about a
        // module this computer cannot flash says what the module has: whether the module was asked
        // at all (a forced flash skips the check), and the version it reported — null when it did
        // not answer.
        var moduleWasAsked = false;
        string? reportedModuleVersion = null;

        // Core's WiFi updater also performs its own version probe when the passed device
        // implements IWifiChipInfoProvider. Keep the explicit desktop-side check here so
        // desktop can skip unnecessary downloads and surface the current/update version in UI.
        // When force is true the caller is an explicit user-initiated WiFi flash, so skip the
        // up-to-date short-circuit and always flash; the auto path after a PIC32 update leaves
        // force false so an already-current module is still skipped.
        //
        // The check runs BEFORE the platform gate (issue #567). It used to run after it, so on
        // macOS and Linux the version was never read and every automatic update told the user
        // "the WiFi module firmware was not updated" — also for a module already at
        // Core's minimum WiFi version, which needed no update. The check is safe ahead of the gate:
        // it sends SYSTem:POWer:STATe 1 and GETChipInfo? only — the same two commands the
        // connect-time probe sends on every platform — and it never puts the device into WiFi update
        // mode, which is the step issue #330 keeps off a computer that cannot flash.
        if (!force && serialStreamingDevice is IWifiChipInfoProvider lanChipProvider)
        {
            moduleWasAsked = true;
            _host.FirmwareUpdateStatusText = "Checking WiFi firmware version...";
            _appLogger.Information("Checking WiFi firmware version before deciding whether to flash the WiFi module.");

            // Power the WINC on before querying it. After a PIC32 reflash the device reboots and the
            // WiFi module comes back powered OFF, so GETChipInfo? hits a dead module and every retry
            // fails — which made the code fall through to "flash anyway" and needlessly re-flash an
            // already-current module (then NACK). The connection-time probe (WifiFirmwareProbe.CheckAsync)
            // already powers on before its query; mirror that here so the version check can succeed.
            serialStreamingDevice.PowerOnWifiModule();

            // Tell the user the app is retrying, not stalled (issue #308). The probe can take ~10 s,
            // and a module that is still starting legitimately misses the first attempts. Core
            // reports each attempt that read nothing (daqifi-core#745, shipped in 1.10.0), so the
            // loop stays Core's and only the sentence is ours. A report with no retry after it
            // writes nothing: the outcome line below comes next. A cancelled run writes nothing:
            // the cancellation is already on its way out of the probe, and a retry message would
            // contradict it.
            //
            // Progress<T>, like the other progress sinks in this class, posts to the context it was
            // made on (the UI thread). Each report is posted before the probe completes, so it runs
            // before the continuation that writes the outcome, never after it.
            var retryProgress = new Progress<WifiChipInfoProbeProgress>(report =>
            {
                if (report.Attempt < report.MaximumAttempts && !cancellationToken.IsCancellationRequested)
                {
                    _host.FirmwareUpdateStatusText =
                        $"Waiting for device to finish starting up before checking WiFi firmware version (attempt {report.Attempt + 1} of {report.MaximumAttempts})...";
                }
            });

            // Keep the whole probe result, not just .ChipInfo: when nothing was read, the result
            // is the only record of WHY, and this outcome line is the only one that survives the
            // app's Information+ log floor (see DescribeUnreadableModule).
            var probe = await WifiModuleVersionCheck.ReadAsync(
                serialStreamingDevice,
                lanChipProvider,
                ChipInfoRetry with { Progress = retryProgress },
                _firmwareLogger,
                ModuleRestartPause,
                () =>
                {
                    _appLogger.Information("The WiFi module is restarting; waiting for it before its version is checked.");
                    _host.FirmwareUpdateStatusText =
                        "The WiFi module is restarting. Waiting for it, for up to 3 minutes...";
                },
                cancellationToken);
            var chipInfo = probe.ChipInfo;

            if (chipInfo == null)
            {
                // Only promise to continue where something will continue; off Windows the gate
                // below ends the step and writes its own status and log line.
                if (_canFlashWifiModule)
                {
                    _appLogger.Warning(
                        $"WiFi chip info unavailable after startup retries{DescribeUnreadableModule(probe)}; continuing with WiFi update.");
                    _host.FirmwareUpdateStatusText = "WiFi firmware version unavailable; continuing with update.";
                }
                else
                {
                    _appLogger.Warning(
                        $"WiFi chip info unavailable after startup retries{DescribeUnreadableModule(probe)}.");
                }
            }
            else
            {
                _appLogger.Information(
                    $"WiFi chip info query succeeded. Device WiFi firmware version: {chipInfo.FirmwareVersion}.");

                // Use the same target version + decision helper as the connect-time probe
                // (WifiFirmwareNeedsFlash against Core's minimum) so the two surfaces
                // never disagree about whether a module is out of date.
                if (!WifiFirmwareNeedsFlash(chipInfo, out var reportedWifiVersion))
                {
                    // Up to date: nothing to flash and nothing to tell, on every platform — and a
                    // notice an earlier run left for this device is no longer true.
                    _host.FirmwareUpdateStatusText = $"WiFi firmware already up to date ({reportedWifiVersion}).";
                    _appLogger.Information(
                        $"WiFi firmware is already up to date (device: {reportedWifiVersion}, target: {FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion}); skipping WiFi flash.");
                    _host.UploadWiFiProgress = 100;
                    WithdrawWifiModuleNotUpdatedNotice(serialStreamingDevice);
                    return;
                }

                // Only a version the app can parse is quoted in the notice. Core accepts any nonempty
                // string in the chip reply, and WifiFirmwareNeedsFlash maps a blank or unparseable one
                // to "flash" — which stays the decision on Windows — but a string that is not a
                // version must not be presented to the user as the module's firmware. The notice
                // words it as "could not read", the same as a module that did not answer.
                if (FirmwareVersion.TryParse(chipInfo.FirmwareVersion, out _))
                {
                    reportedModuleVersion = reportedWifiVersion;
                }
                else
                {
                    _appLogger.Warning(
                        $"WiFi module reported a version the app cannot parse ('{chipInfo.FirmwareVersion}'); treating it as unreadable.");
                }

                if (_canFlashWifiModule)
                {
                    _host.FirmwareUpdateStatusText = $"WiFi update available ({reportedWifiVersion} → {FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion}). Downloading...";
                    _appLogger.Information(
                        $"WiFi firmware update required (device: {reportedWifiVersion}, target: {FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion}); proceeding with WiFi flash.");
                }
            }
        }

        // Pre-flight the one thing that cannot be recovered from mid-flash: whether this machine can
        // run Microchip's WINC programmer at all (issue #330). Discovering it later is what turned a
        // working update into a reported failure — by the time the external tool refuses to launch,
        // the PIC32 image has been written and CRC-verified, the device has been put into LAN update
        // mode and its managed connection dropped, and the launch exception reaches
        // UploadFirmwareAsync's generic handler as "Firmware update failed. Please try again."
        // Skipping here leaves the PIC32 half reported as what it is: a success. Reached only for a
        // module that is outdated, unreadable, or was not asked (force); a current one returned above.
        if (!_canFlashWifiModule)
        {
            _host.FirmwareUpdateStatusText = WifiFlashUnavailableMessage;
            _appLogger.Information(
                $"Skipping the WiFi-module update for {serialStreamingDevice.Name}: {WifiFlashUnavailableMessage}");
            NotifyWifiModuleWasNotUpdated(serialStreamingDevice, moduleWasAsked, reportedModuleVersion);
            return;
        }

        _host.FirmwareUpdateStatusText = "Downloading WiFi firmware package...";
        var wifiDownloadProgress = new Progress<int>(percent =>
        {
            // Map download progress into the initial segment of the WiFi bar.
            _host.UploadWiFiProgress = Math.Clamp((int)Math.Round(percent * 0.2), 0, 20);
        });

        var wifiPackage = await _firmwareDownloadService.DownloadWifiFirmwareAsync(
            GetWifiDownloadDirectory(),
            wifiDownloadProgress,
            cancellationToken);

        if (wifiPackage == null)
        {
            throw new InvalidOperationException("No WiFi firmware package was found for update.");
        }

        var wifiVersion = NormalizeWifiFirmwareVersion(wifiPackage.Version);
        _host.FirmwareUpdateStatusText = $"Updating WiFi module ({wifiVersion})...";
        var wifiUpdateProgress = new Progress<FirmwareUpdateProgress>(report =>
        {
            _host.UploadWiFiProgress = Math.Clamp((int)Math.Round(report.PercentComplete), 0, 100);
            // CurrentOperation is a line of the WINC flash tool. The user reads the state, as in the
            // PIC32 update (#570, #1439).
            _host.FirmwareUpdateStatusText = FirmwareUpdateMessages.DescribeState(report.State);
        });

        await FlashWifiPackageAsync(
            serialStreamingDevice, wifiVersion, wifiPackage.ExtractedPath, wifiUpdateProgress, cancellationToken);
    }

    /// <summary>
    /// Flashes an already-available WINC firmware package (downloaded or local) to the WiFi
    /// module. Core runs the whole sequence on the connected Core device: LAN update mode and
    /// bridge entry, the port handover, the flash tool, the reconnect and the LAN restore.
    /// <paramref name="extractedBasePath"/> is the base directory the flash tool runs against;
    /// the tool selects the version sub-folder via the <c>/v {version}</c> argument, which Core
    /// fills from <paramref name="wifiVersion"/>.
    /// </summary>
    private async Task FlashWifiPackageAsync(
        SerialStreamingDevice serialStreamingDevice,
        string wifiVersion,
        string extractedBasePath,
        IProgress<FirmwareUpdateProgress> progress,
        CancellationToken cancellationToken)
    {
        // No wait for the connect-time WiFi probe here. Core 2.1.0 holds the device's exclusive
        // operation from the power-on to the disconnect of its prep step (daqifi-core#1114): a
        // chip-info query from the probe waits until the disconnect and then fails as not
        // connected, so it cannot write into the bridge. WifiBridgeEntryTransportTests pins that.

        // The flash tool can only reach the WINC through a device that is connected now.
        if (!serialStreamingDevice.IsConnected)
        {
            _host.FirmwareUpdateStatusText = "Failed to enter WiFi update mode. Reconnect the device and try again.";
            _appLogger.Warning($"{serialStreamingDevice.PortName} is not connected; aborting WiFi flash.");
            throw new InvalidOperationException(
                $"Could not put {serialStreamingDevice.PortName} into WiFi update mode (device not connected?).");
        }

        // Core enters the USB-to-WINC bridge itself (daqifi-core#877). Its prep step sends
        // POWer:STATe 1, LAN:FWUpdate and LAN:APPLY through the device it is given, confirms the
        // bridge by reading the device back (daqifi-core#879), and disconnects that device so the
        // tool can open the port. After the tool it reconnects the device, leaves transparent mode
        // and restores the LAN settings; after a failure it runs its state-aware recovery
        // (daqifi-core#853) through the same device, and sends the bridge exit on the raw port when
        // the device does not reconnect (daqifi-core#1114). Every one of those steps needs the
        // real, connected Core device, so it gets the same one the PIC32 flash gets.
        //
        // An earlier revision gave Core a bootloader-session stand-in, whose Send does
        // nothing, after the app had sent POWer:STATe 1 and LAN:FWUpdate itself. Core's LAN:APPLY
        // then never reached the board: it stayed in "update requested", and the tool found no
        // bridge (review of PR #582). WifiBridgeEntryTransportTests pins the order on the wire.
        var coreDevice = serialStreamingDevice.ConnectedCoreStreamingDevice;
        var portName = serialStreamingDevice.PortName;

        IFirmwareUpdateService wifiUpdateService = CreateWifiFirmwareUpdateService(portName);
        wifiUpdateService.StateChanged += (_, e) =>
        {
            if (e.CurrentState is FirmwareUpdateState.Programming or FirmwareUpdateState.ReconnectingAfterFlash)
            {
                _wifiFlashReached = e.CurrentState;
            }
        };
        try
        {
            // Core verifies the flash from the WINC tool's own output (it throws if the success
            // marker never appears — e.g. the port wasn't released and the tool couldn't run).
            //
            // SkipVersionCheck: the app has already decided to flash — from its own check against
            // Core's minimum WiFi version, or because the user asked for it (force). Core's check
            // compares the module with the latest WiFi release instead, and on a match it would
            // skip a flash that the user asked for. The adapter used before did not implement
            // IWifiChipInfoProvider, so Core never ran that check; the real device does.
            //
            // FirmwareVersion fills the /v {version} argument of Core's default tool arguments:
            // winc_flash_tool.cmd flashes that release folder (daqifi-core#1113).
            await wifiUpdateService.UpdateWifiModuleAsync(
                coreDevice,
                extractedBasePath,
                new WifiUpdateOptions { SkipVersionCheck = true, FirmwareVersion = wifiVersion },
                progress,
                cancellationToken);
        }
        finally
        {
            (wifiUpdateService as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Determines whether the WiFi module firmware needs to be flashed. A null chip-info
    /// result (GETChipInfo? failed) or a version below Core's
    /// <see cref="FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion"/> both
    /// require a flash.
    /// </summary>
    public static bool WifiFirmwareNeedsFlash(WifiChipInfo? chipInfo, out string reportedVersion)
    {
        if (chipInfo == null || string.IsNullOrWhiteSpace(chipInfo.FirmwareVersion))
        {
            reportedVersion = "Unknown";
            return true;
        }

        reportedVersion = chipInfo.FirmwareVersion;

        if (!FirmwareVersion.TryParse(chipInfo.FirmwareVersion, out var current))
        {
            // A version we can't trust — treat as needing a flash.
            return true;
        }

        return current < FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion;
    }

    /// <summary>
    /// Why a chip-info probe read nothing, as a clause to append to the outcome line the caller
    /// already writes. Empty when the module answered, so a call site can interpolate it
    /// unconditionally.
    /// </summary>
    /// <remarks>
    /// Both surfaces that probe a WiFi module log only the outcome — "unreadable" — and an
    /// unreadable module is exactly the condition <see cref="WifiFirmwareNeedsFlash"/> maps to
    /// <c>Unknown</c> → flash, so it is what sends a user into a multi-minute reflash of
    /// already-current firmware. Whether that was a WINC still booting (SCPI <c>-200</c>, which
    /// clears itself, so the retry budget was simply too small) or a module that never answered at
    /// all (serial timeout, unparseable response — possibly genuinely dead) is the distinction a
    /// support engineer needs from a field log, and Core hands it to us in
    /// <see cref="WifiChipInfoProbeResult.WasWifiNotInitialized"/>.
    /// <para>
    /// That flag classifies the <em>terminal</em> attempt only — Core resets it after any other
    /// kind of failure — so both clauses are worded to claim nothing about earlier attempts or
    /// about which specific error ended the probe. A field log that invented either would be worse
    /// than one that said nothing.
    /// </para>
    /// <para>
    /// Core also logs this per attempt, but at <c>LogDebug</c>, which the app drops twice over —
    /// <c>AppLoggerLoggerProvider</c>'s bridge forwards Information and above, and <c>App.cs</c>
    /// filters the provider to Information and above again. Lowering either floor would flood
    /// <c>DAQifiAppLog.log</c>; carrying the one bit that matters on a line already written does
    /// not. Shared between the two call sites for the same reason
    /// <see cref="WifiFirmwareNeedsFlash"/> is: they must never describe one module two ways.
    /// </para>
    /// </remarks>
    internal static string DescribeUnreadableModule(WifiChipInfoProbeResult probe)
    {
        // WasWifiNotInitialized is documented as meaningless when ChipInfo is non-null, so a
        // readable module contributes nothing rather than a misleading "not not-initialized".
        if (probe.ChipInfo != null)
        {
            return string.Empty;
        }

        // Both clauses speak only of the FINAL attempt, because that is the whole of what the flag
        // establishes. Core resets it after any non-not-initialized failure, so a false value does
        // NOT mean the module never reported -200 — an earlier attempt may well have — and it does
        // not name the terminal cause either, which can be a timeout, an unparseable response or
        // any other provider exception. Claiming either would put invented history in a field log.
        return probe.WasWifiNotInitialized
            ? " — the final attempt reported an uninitialized WINC state machine (SCPI -200), which normally clears on its own"
            : " — the final attempt failed some other way, not with an uninitialized-state report";
    }

    private FirmwareUpdateService CreateWifiFirmwareUpdateService(string portName) =>
        new(
            Daqifi.Core.Communication.Transport.HidTransport.ForPic32Bootloader(),
            _firmwareDownloadService,
            _wifiFlashToolRunner,
            _firmwareLogger,
            options: CreateWifiOptions(portName, _wifiBridgeEntryPace));

    /// <summary>
    /// The options the WiFi-module flash runs with. Separate from
    /// <see cref="CreateWifiFirmwareUpdateService"/> so a test can read them: Core does not expose
    /// the options a <see cref="FirmwareUpdateService"/> holds.
    /// </summary>
    /// <param name="portName">The serial port the tool opens.</param>
    /// <param name="bridgeEntryPace">
    /// Overrides Core's <see cref="FirmwareUpdateServiceOptions.PostWifiBridgeEntryDelay"/>, the
    /// pace of the bridge confirmation. Null keeps Core's default.
    /// </param>
    internal static FirmwareUpdateServiceOptions CreateWifiOptions(
        string portName, TimeSpan? bridgeEntryPace = null)
    {
        // Core's defaults, with the WiFi-specific settings below. The tool arguments are Core's
        // default template; its {version} comes from WifiUpdateOptions.FirmwareVersion
        // (daqifi-core#1113). The bridge timing is Core's too: Core confirms the bridge by reading
        // the device back (daqifi-core#879), so the app sets neither the pause between
        // LAN:FWUpdate and LAN:APPLY nor a fixed wait after the apply.
        var wifiOptions = new FirmwareUpdateServiceOptions
        {
            WifiPortOverride = portName,
        };
        if (bridgeEntryPace is { } pace)
        {
            wifiOptions.PostWifiBridgeEntryDelay = pace;
        }

        // Give Windows a little more time to re-enumerate the UART before reconnect attempts.
        wifiOptions.PostWifiReconnectDelay = TimeSpan.FromSeconds(3);

        // Core owns the WiFi-flash lifecycle: LAN update-mode prep AND bridge entry, port-release
        // wait, WINC prompt handling, retry, output-based success verification, the reconnect and
        // LAN restore, and recovery after a failure, including the raw bridge exit when the device
        // does not reconnect (daqifi-core#1114). It does all of it through the device the app
        // gives it, which is why FlashWifiPackageAsync gives it the real Core device.
        //
        // WifiBridgeActivationCallback is deliberately NOT set. Until Core 1.10.0 the prep step
        // sent LAN:FWUpdate alone, and this app opened the port at the "Power cycle WINC" prompt
        // to send LAN:FWUpdate and LAN:APPLY itself. Core sends both in prep and confirms the
        // bridge (daqifi-core#877, #879), so the bridge is up before the flash tool starts. Once
        // the bridge is up the firmware is in USB transparent mode: UsbCdc_FinalizeRead bypasses
        // the SCPI parser and forwards every byte to the WINC, except the
        // "SYSTem:USB:TRANSparent:MODE 0" escape and its legacy alias (firmware v3.9.0, UsbCdc.c and
        // wifi_serial_bridge_interface.c). The old callback's two SCPI lines therefore went onto
        // the flash tool's programming link as ASCII, not to the SCPI parser (review of PR #582).
        // Core's own documentation for the callback also says to leave it unset (issue #442).
        //
        // WifiBootPromptResponseDelay (2 s) and PostWifiDisconnectPortReleaseDelay (1.5 s) are left
        // at Core's defaults; the app used to set both to the same values (issue #923).

        return wifiOptions;
    }

    private static string NormalizeWifiFirmwareVersion(string rawVersion)
    {
        var normalized = (rawVersion ?? string.Empty).Trim();
        if (normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[1..];
        }

        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException("WiFi firmware version metadata is missing.");
        }

        // Keep command argument safe even if an unexpected tag format appears.
        var invalidChars = new[] { ' ', '\t', '\r', '\n', '"', '\'', ';' };
        if (normalized.IndexOfAny(invalidChars) >= 0)
        {
            throw new InvalidOperationException($"Invalid WiFi firmware version tag '{rawVersion}'.");
        }

        return normalized;
    }

    private void HandleFirmwareUpdateException(FirmwareUpdateException exception)
    {
        // A post-flash reconnect timeout is categorically different from a mid-flash failure: the image
        // was fully written and verified and only the device's return to normal serial operation timed
        // out. On the PIC32 that is the JumpingToApplication step (reached only after erase + program +
        // CRC-verify all succeeded, upstream issue #738); on the WiFi module it is Core's dedicated
        // ReconnectingAfterFlash step, entered only after the WINC flash tool reported its success
        // marker (upstream issue #776, daqifi-core#398 gap 4). Treat both as an expected
        // device/environmental condition (a power-cycle finishes the job), not an app bug: log at
        // Warning (no Sentry capture) and tell the user their firmware installed rather than claiming it
        // failed. Mirrors the serial/WiFi connect classification (upstream issues #589 / #740) and stops
        // this from filing Sentry issues for a device that simply needs a power-cycle.
        //
        // FirmwareFailureClassifier.Report holds that decision, the log levels and the text. The
        // bootloader dialog (FirmwareDialogViewModel) calls the same method, so the two windows cannot
        // drift apart (issue #672).
        //
        // Core says "re-run the firmware update". After the erase, the device and its UPDATE button are
        // no longer in this window, so say where. The bootloader dialog is that place already.
        var nextStep = exception.FlashCondition is Pic32FlashCondition.CleanBootloader or Pic32FlashCondition.PossiblyHalfFlashed
            ? FirmwareUpdateMessages.InstallAgainFromFirmwareTab
            : null;
        var report = FirmwareFailureClassifier.Report(exception, _appLogger, nextStep);

        // Set only on the genuine-failure path. The flag is the host's "something went wrong"
        // state (UploadFirmwareAsync clears it at the start of every run), and raising it for an
        // outcome whose own dialog says the firmware installed successfully would contradict that
        // dialog the moment anything binds it.
        if (!report.FirmwareInstalled)
        {
            _host.HasErrorOccured = true;
        }

        _host.ShowFirmwareError(report.Message);
    }

    private string GetFirmwareDownloadDirectory()
    {
        var firmwareDirectory = Path.Combine(_firmwareDataDirectory, "Firmware", "PIC32");
        Directory.CreateDirectory(firmwareDirectory);
        return firmwareDirectory;
    }

    private string GetWifiDownloadDirectory()
    {
        var wifiDirectory = Path.Combine(_firmwareDataDirectory, "Firmware", "WiFi");
        Directory.CreateDirectory(wifiDirectory);
        return wifiDirectory;
    }
    #endregion

    #region Firmware version checking
    /// <summary>
    /// Checks the latest published firmware against every connected device, flags outdated devices,
    /// and adds/removes the corresponding "outdated firmware" notifications. Failures are logged and
    /// swallowed so a transient network error never disrupts the UI update path.
    /// </summary>
    public async Task RefreshFirmwareUpdatesAsync()
    {
        var connectedDevices = _host.ConnectedDevices;
        if (connectedDevices.Count == 0)
        {
            return;
        }

        // One release for the whole check (review of PR #576): the result, the notice and the
        // announcement all use what THIS check's lookup found. The shared fields can be rewritten by
        // another check while this one awaits a comparison. Until the lookup answers, the
        // announcement repeats the last known release.
        var latestVersion = _latestFirmwareVersion;
        var latestTag = _latestFirmwareTag;
        try
        {
            var latestRelease = await _firmwareDownloadService.GetLatestReleaseAsync(includePreRelease: false);
            latestVersion = latestRelease?.Version.ToString() ?? string.Empty;
            latestTag = latestRelease?.TagName ?? string.Empty;
            _latestFirmwareVersion = latestVersion;
            _latestFirmwareTag = latestTag;

            if (latestRelease == null)
            {
                return;
            }

            foreach (var device in connectedDevices)
            {
                // The installed version this comparison is about, read once, and compared with the
                // release this check found — nothing is awaited between this read and the record
                // below, so the result cannot be attached to a version it did not compare.
                var installedVersion = device.DeviceVersion ?? string.Empty;
                ApplyFirmwareComparison(device, installedVersion, latestVersion, latestRelease, connectedDevices);
            }
        }
        catch (Exception ex)
        {
            _appLogger.Warning($"Failed to check firmware updates: {ex.Message}");
        }
        finally
        {
            // Every check ends by announcing what it found, whoever started it: the shell on a
            // connection change, or a firmware run after its write (PR #574). The per-device results
            // are recorded above, so the announcement is what tells an open drawer to read them —
            // also when the version did not change, when the lookup found no release (empty
            // version: the drawer shows the installed version only), and when the check failed
            // (the last known release, which every result still matches or does not).
            _host.SetLatestFirmwareRelease(latestVersion, latestTag);
        }
    }

    /// <summary>
    /// Whether <paramref name="installedVersion"/> is older than <paramref name="latestRelease"/>:
    /// <c>true</c> or <c>false</c>, or <c>null</c> when the installed version does not parse and so
    /// cannot be compared. The rule of Core 1.10.0's <c>FirmwareUpdateCheckResult.Status</c>, applied
    /// to the release this check already holds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Core's <c>CheckForUpdateAsync</c> takes only the installed version and looks the newest
    /// release up again (from a cache with a 60-minute lifetime that <c>InvalidateCache</c> clears),
    /// so it can compare with a different release than the one this check records and shows (review
    /// of PR #576). The rule is the same as Core's: <c>UpdateAvailable</c> only when the release is
    /// newer than a version that parsed, and pre-releases are ordered by
    /// <see cref="FirmwareVersion"/>'s own comparison, which is what Core's <c>&gt;</c> uses.
    /// </para>
    /// <para>
    /// A version that does not parse is <c>null</c>, Core's <c>DeviceVersionUnknown</c> (issue #583,
    /// daqifi-core#910). Until Core 1.10.0 it counted as older, and the app offered a one-click
    /// update for it. A flash is the one operation that can leave a board unbootable, and the
    /// release offered can be older than a developer or pre-release build the parser cannot read.
    /// A user can still flash such a device from the drawer, as a deliberate choice.
    /// </para>
    /// </remarks>
    internal static bool? CompareWithRelease(string? installedVersion, FirmwareVersion latestRelease) =>
        FirmwareVersion.TryParse(installedVersion, out var installed) ? latestRelease > installed : null;

    /// <inheritdoc cref="CompareWithRelease(string?, FirmwareVersion)"/>
    internal static bool? CompareWithRelease(string? installedVersion, FirmwareReleaseInfo latestRelease) =>
        CompareWithRelease(installedVersion, latestRelease.Version);

    /// <summary>
    /// Applies one comparison result to <paramref name="device"/>: its outdated flag, the result the
    /// drawer reads, and the outdated-firmware notification. Shared by the full check and the
    /// recheck after a write, so the two can never apply a result two ways (issue #569).
    /// </summary>
    /// <remarks>
    /// An installed version that cannot be compared records NO result, so the drawer shows the
    /// installed version only, with neither "up to date" nor "available" (its "not compared"
    /// state). The flag is cleared and the notification is removed, because no update is offered
    /// for a version that is unknown (issue #583). A board that is not a Nyquist gets the same: its
    /// version number says nothing about these releases (issue #1634).
    /// </remarks>
    private void ApplyFirmwareComparison(
        IStreamingDevice device, string installedVersion, string latestVersion,
        FirmwareReleaseInfo latestRelease, IReadOnlyList<IStreamingDevice> connectedDevices)
    {
        var comparison = IsNyquist(device) ? CompareWithRelease(installedVersion, latestRelease) : null;
        device.IsFirmwareOutdated = comparison == true;
        if (comparison is { } isOutdated)
        {
            _host.RecordFirmwareComparison(device, installedVersion, latestVersion, isOutdated);
        }
        else
        {
            _appLogger.Information(
                $"Firmware version '{installedVersion}' of {device.DevicePartNumber} cannot be compared with " +
                $"release {latestVersion}; no update is offered.");
        }

        if (string.IsNullOrWhiteSpace(device.DeviceSerialNo))
        {
            return;
        }

        if (comparison == true)
        {
            AddNotification(device, installedVersion, latestVersion, connectedDevices);
        }
        else
        {
            RemoveFirmwareNotification(device);
        }
    }

    private void AddNotification(
        IStreamingDevice device, string installedVersion, string latestFirmware,
        IReadOnlyList<IStreamingDevice> connectedDevices)
    {
        var message = OutdatedFirmwareMessage(device, installedVersion, latestFirmware, connectedDevices);

        var existingNotification = _host.Notifications.FirstOrDefault(n => n.DeviceSerialNo != null
                                                                        && n.IsFirmwareUpdate
                                                                        && DeviceSerials.SameDevice(n.DeviceSerialNo, device.DeviceSerialNo));

        if (existingNotification == null)
        {
            _host.Notifications.Add(OutdatedFirmwareNotice(device, message));
        }
        else if (existingNotification.Message != message)
        {
            // The text names the device by its serial only while another connected device has the
            // same name, and it states the newest version, so it goes stale when a device with the
            // same name connects or leaves, or a newer release appears (review of PR #576). The
            // model's text is init-only: put a new notice in the same place.
            var index = _host.Notifications.IndexOf(existingNotification);
            _host.Notifications[index] = OutdatedFirmwareNotice(device, message);
        }
    }

    private Notifications OutdatedFirmwareNotice(IStreamingDevice device, string message) => new()
    {
        DeviceSerialNo = device.DeviceSerialNo,
        Message = message,
        IsFirmwareUpdate = true,
        // Issue #569: the notification was text only, and the user had to find the update
        // control without help. The button takes them to it.
        ActionText = "Update",
        Action = new CommunityToolkit.Mvvm.Input.RelayCommand(() => _host.ShowFirmwareSection(device)),
    };

    /// <summary>
    /// The text of the outdated-firmware notification: the name the user knows the device by, the
    /// installed version and the newest version (issue #569).
    /// </summary>
    /// <remarks>
    /// The name is the device's short label (<see cref="DeviceLabels.For"/>, issue #816): the friendly
    /// name when the user set one, otherwise the type and the serial's last four characters — the name
    /// the device tile shows. A part of the serial is added only when another connected device has the
    /// same name, because only then does the name not identify the device.
    /// </remarks>
    internal static string OutdatedFirmwareMessage(
        IStreamingDevice device, string installedVersion, string latestFirmware,
        IReadOnlyList<IStreamingDevice> connectedDevices)
    {
        var name = DeviceLabels.For(device, connectedDevices);
        return string.IsNullOrWhiteSpace(installedVersion)
            ? $"{name} has old firmware. Version {latestFirmware} is available."
            : $"{name} has firmware {installedVersion}. Version {latestFirmware} is available.";
    }

    /// <summary>
    /// Leaves a record, outliving the run, that the WiFi half did not happen.
    /// <para>
    /// The status line is the only other place this is said, and it is rendered only while
    /// <c>IsFirmwareUploading</c> is true (issue #241) — so by the time the user reads
    /// "Firmware update completed successfully" the explanation is already off the screen, and the
    /// flyout that carried it has been closed by the success dialog. The connect-time WiFi probe is
    /// not a fallback either: it is debug-gated (<c>WifiFirmwareProbe.CheckAsync</c>), so an ordinary
    /// macOS or Linux user has no outdated-WiFi notification standing and would be left with a bare
    /// success and no indication the module was skipped.
    /// </para>
    /// <para>
    /// Message names the device and the field carries the serial, matching the "please connect
    /// device" notification <see cref="UploadFirmwareAsync"/> already raises. Deduplicated so
    /// repeated updates do not stack copies of what is a standing limitation of the machine, not an
    /// event — but <b>per device</b>, on the serial the way <see cref="RemoveFirmwareNotification"/>
    /// scopes its own match, and not on the rendered message alone. <c>Name</c> is the model name
    /// Core's discovery reports, so two Nyquists on the same host carry the same one; deduplicating
    /// on the message would have given the pair a single notice and left the second owner with a
    /// bare "Firmware update completed successfully" (Qodo round 2 on PR #337). The message's fixed
    /// phrase is kept in the match as well, so this never swallows the other notifications a device
    /// can have.
    /// </para>
    /// <para>
    /// The message names the module's version and the necessary version where they are known
    /// (issue #567), so the full text now differs between runs — "could not read" on one, "has
    /// firmware 19.5.4" on the next. The match is therefore on the fixed
    /// <see cref="WifiModuleNotUpdatedPhrase"/> and the serial, still never on the message alone,
    /// and a notice with older text is replaced rather than joined: one notice per device, and it
    /// says what the latest run found.
    /// </para>
    /// </summary>
    /// <param name="serialStreamingDevice">The device whose WiFi module was not flashed.</param>
    /// <param name="moduleWasAsked">
    /// Whether the version check ran. False on a forced flash, which skips it; the notice then
    /// says nothing about versions rather than claiming the module could not be read.
    /// </param>
    /// <param name="reportedModuleVersion">The version the module reported, or null if none was read.</param>
    private void NotifyWifiModuleWasNotUpdated(
        SerialStreamingDevice serialStreamingDevice,
        bool moduleWasAsked,
        string? reportedModuleVersion)
    {
        var versionText = !moduleWasAsked
            ? string.Empty
            : reportedModuleVersion is null
                ? $"The app could not read the firmware version of the module. Version {FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion} is necessary. "
                : $"The module has firmware {reportedModuleVersion}. Version {FirmwareUpdateServiceOptions.DefaultMinimumSupportedWifiFirmwareVersion} is necessary. ";
        var message =
            $"{DeviceLabels.For(serialStreamingDevice)}: {WifiModuleNotUpdatedPhrase}. {versionText}{WifiFlashUnavailableMessage}";
        var serial = serialStreamingDevice.DeviceSerialNo;

        var existing = FindWifiModuleNotUpdatedNotice(serial);

        if (existing?.Message == message)
        {
            return;
        }

        if (existing != null)
        {
            _host.Notifications.Remove(existing);
        }

        _host.Notifications.Add(new Notifications
        {
            Message = message,
            DeviceSerialNo = serial
        });
    }

    /// <summary>
    /// The fixed part of <see cref="NotifyWifiModuleWasNotUpdated"/>'s message, and the key its
    /// per-device deduplication matches on.
    /// </summary>
    private const string WifiModuleNotUpdatedPhrase = "the WiFi module firmware was not updated";

    /// <summary>
    /// The "WiFi module was not updated" notice standing for a device, if any. Matched on the fixed
    /// phrase and the serial, so it finds the notice whatever version text an earlier run wrote,
    /// and never matches the other notifications a device can have.
    /// </summary>
    private Notifications? FindWifiModuleNotUpdatedNotice(string? serial) =>
        _host.Notifications.FirstOrDefault(notification =>
            (notification.Message ?? string.Empty).Contains(WifiModuleNotUpdatedPhrase, StringComparison.Ordinal)
            && DeviceSerials.SameDevice(notification.DeviceSerialNo, serial));

    /// <summary>
    /// Withdraws a standing "WiFi module was not updated" notice once a later run reads the module
    /// as up to date. Without this, a module that did not answer on one run (notice: "could not
    /// read") and answered 19.7.7 on the next would keep a notice that is no longer true.
    /// </summary>
    private void WithdrawWifiModuleNotUpdatedNotice(SerialStreamingDevice serialStreamingDevice)
    {
        var existing = FindWifiModuleNotUpdatedNotice(serialStreamingDevice.DeviceSerialNo);
        if (existing == null)
        {
            return;
        }

        _host.Notifications.Remove(existing);
    }

    /// <summary>
    /// Removes the outdated-firmware notification for a specific device, if present. Called when the
    /// device's firmware is up to date or when it disconnects.
    /// </summary>
    public void RemoveFirmwareNotification(IStreamingDevice deviceToRemove)
    {
        if (deviceToRemove?.DeviceSerialNo == null)
        {
            return;
        }

        var notificationsToRemove = _host.Notifications
            .FirstOrDefault(x => x.DeviceSerialNo != null
                                 && DeviceSerials.SameDevice(x.DeviceSerialNo, deviceToRemove.DeviceSerialNo)
                                 && x.IsFirmwareUpdate);

        if (notificationsToRemove != null)
        {
            _host.Notifications.Remove(notificationsToRemove);
        }
    }
    #endregion
}
