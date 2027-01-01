using System.Collections.ObjectModel;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Device.Firmware;

/// <summary>
/// Narrow seam the <see cref="FirmwareUpdateCoordinator"/> uses to read user input and push
/// progress/status/result state back to the host view model.
/// <para>
/// Implemented by <c>FirmwareUpdateViewModel</c> so its existing bound <c>[ObservableProperty]</c> fields
/// remain the binding source (firmware XAML is unchanged), while the firmware orchestration and
/// version-check logic live in the coordinator and are unit-testable against a lightweight fake.
/// Only firmware-relevant members are exposed here — the coordinator never reaches into desktop
/// singletons (<c>ConnectionManager.Instance</c> etc.) directly.
/// </para>
/// </summary>
public interface IFirmwareUpdateHost
{
    #region Inputs
    /// <summary>The device the firmware flyout is currently acting on.</summary>
    IStreamingDevice? SelectedDevice { get; }

    /// <summary>
    /// Devices currently connected. Sourced from the host so the coordinator never reaches into
    /// <c>ConnectionManager.Instance</c>; used by the firmware-update version check.
    /// </summary>
    IReadOnlyList<IStreamingDevice> ConnectedDevices { get; }

    /// <summary>
    /// Path to a user-selected <c>.hex</c> file. A non-empty value selects a manual (PIC32-only)
    /// upload; the coordinator clears it after each run so the next run defaults to a full
    /// auto-update (issue #599).
    /// </summary>
    string FirmwareFilePath { get; set; }
    #endregion

    #region Bound progress / status state
    /// <summary>Whether the selected device supports the firmware-update path (USB-connected).</summary>
    bool SelectedDeviceSupportsFirmwareUpdate { set; }

    /// <summary>True while an upload is in progress. Read for the re-entrancy and cancel guards.</summary>
    bool IsFirmwareUploading { get; set; }

    /// <summary>True once an upload has finished successfully.</summary>
    bool IsUploadComplete { set; }

    /// <summary>True when the most recent upload failed.</summary>
    bool HasErrorOccured { set; }

    /// <summary>PIC32 flash progress, 0–100.</summary>
    int UploadFirmwareProgress { set; }

    /// <summary>WiFi-module flash progress, 0–100.</summary>
    int UploadWiFiProgress { set; }

    /// <summary>Status line shown beneath the firmware progress bars.</summary>
    string FirmwareUpdateStatusText { set; }
    #endregion

    #region Collaborators
    /// <summary>The shared, bound notification list. The coordinator adds/removes firmware notifications.</summary>
    ObservableCollection<Notifications> Notifications { get; }

    /// <summary>
    /// The device being flashed, surfaced so the connection manager can suppress reconnect churn
    /// while an update runs. Set to the device at start and back to <c>null</c> when finished.
    /// </summary>
    IStreamingDevice? DeviceBeingUpdated { set; }

    /// <summary>
    /// While the SD card pane lists, reads or deletes files, says so to the user and returns true. The
    /// pane starts nothing while <see cref="DeviceBeingUpdated"/> is set.
    /// </summary>
    bool RefusedDuringSdCardTransfer();

    /// <summary>
    /// During a run or a transfer from the SD card, says to the user that the calibration cannot be
    /// restored now, and returns true.
    /// </summary>
    bool RefusedCalibrationRestore() => false;

    /// <summary>
    /// Presents a firmware error dialog. Dialog presentation (and its UI-thread marshalling) is a
    /// view concern, so the coordinator delegates it here rather than touching WPF directly.
    /// </summary>
    /// <param name="message">The error message to display.</param>
    void ShowFirmwareError(string message);

    /// <summary>
    /// Presents the firmware-update success dialog and closes the firmware flyout. Kept on the host
    /// so the coordinator stays free of WPF dependencies.
    /// </summary>
    /// <param name="message">
    /// The dialog text. The coordinator writes it because only the coordinator knows the device,
    /// the version it had and the version it has now (issue #570), and so it can carry what the
    /// user must do next, such as set the WiFi settings again (issue #564).
    /// </param>
    void ShowFirmwareUpdateSucceeded(string message);

    /// <summary>
    /// Asks the user to confirm a firmware update before anything touches the device (issue #564).
    /// Resolves to <c>true</c> only when the user confirms; a cancel, or a host reset that closes
    /// the prompt, resolves to <c>false</c>. Presentation is a view concern, so the coordinator
    /// supplies the text and the host decides how to show it.
    /// </summary>
    /// <param name="title">The title of the prompt.</param>
    /// <param name="message">The body of the prompt: device, versions, duration and the risks.</param>
    /// <param name="cancellationToken">
    /// The preparation's token. When it is cancelled the host closes the prompt and resolves
    /// <c>false</c>; a token that is already cancelled opens nothing.
    /// </param>
    Task<bool> ConfirmFirmwareUpdateAsync(string title, string message, CancellationToken cancellationToken);

    /// <summary>
    /// Cancels any in-flight connect-time WiFi firmware probe and awaits its full unwind. Called by the
    /// coordinator before a PIC32 flash so the probe's SCPI exchange
    /// (<c>POWer:STATe 1</c> / <c>GETChipInfo?</c>) can never still be on the wire when the device
    /// is sent to its bootloader. A WiFi-only flash does not call it: Core 2.1.0 holds the device's
    /// exclusive operation through its WiFi prep, so a probe query cannot reach a bridging WINC
    /// (daqifi-core#1114).
    /// </summary>
    Task QuiesceWifiFirmwareProbeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the user to the firmware update control of <paramref name="device"/>: the Devices pane,
    /// with the device's drawer open at its FIRMWARE section. Run by the <b>Update</b> button of the
    /// outdated-firmware notification (issue #569).
    /// </summary>
    /// <remarks>
    /// A default no-op so that a host with no screen to navigate (the test doubles) needs no change.
    /// <c>FirmwareUpdateViewModel</c> is the only host that ships, and it implements this.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    void ShowFirmwareSection(IStreamingDevice device) { }

    /// <summary>
    /// Takes the user to the WiFi settings of <paramref name="device"/>: the Devices pane, with the
    /// device's drawer open at its NETWORK section. Run by the button of the notification that a
    /// successful update leaves about the WiFi settings (issue #644).
    /// </summary>
    /// <remarks>A default no-op for the same reason as <see cref="ShowFirmwareSection"/>.</remarks>
    // Downstream-only: no upstream counterpart.
    void ShowNetworkSection(IStreamingDevice device) { }

    /// <summary>
    /// Records the result of the version check for one device: <paramref name="isOutdated"/> when
    /// its <paramref name="installedVersion"/> was compared with <paramref name="latestVersion"/>.
    /// Both are the values the comparison used, not values read again afterwards. The Devices drawer says "up to date" or
    /// "available" only for a device with a recorded result (review of PR #576); a device whose
    /// comparison did not run, or failed, shows only its installed version.
    /// </summary>
    /// <remarks>A default no-op for the same reason as <see cref="ShowFirmwareSection"/>.</remarks>
    // Downstream-only: no upstream counterpart.
    void RecordFirmwareComparison(
        IStreamingDevice device, string installedVersion, string latestVersion, bool isOutdated) { }

    /// <summary>
    /// Publishes the newest release that a version check found (<paramref name="version"/> and its
    /// release <paramref name="tag"/>; both empty when none was found), after the check recorded
    /// each device's comparison. Called at the end of every check, so a check started by any caller
    /// reaches the Devices drawer (issue #569).
    /// </summary>
    /// <remarks>A default no-op for the same reason as <see cref="ShowFirmwareSection"/>.</remarks>
    // Downstream-only: no upstream counterpart.
    void SetLatestFirmwareRelease(string version, string tag) { }
    #endregion
}
