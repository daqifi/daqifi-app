// Downstream-only: no upstream counterpart. Issue #570.

using Daqifi.Core.Device.Network;
using Daqifi.Core.Firmware;

namespace Daqifi.Desktop.Device.Firmware;

/// <summary>
/// The words the user reads during and after a firmware update. Kept apart from
/// <see cref="FirmwareUpdateCoordinator"/> so the text is one place and testable on its own.
/// </summary>
/// <remarks>
/// Before issue #570 the status line copied <see cref="FirmwareUpdateProgress.CurrentOperation"/>
/// from Daqifi.Core, which is Core's own engineering text ("Programming record 4587 of 54957",
/// "Jumping to application firmware."). A user does not know what a record is, and the progress
/// bar already shows how far the write has gone. The report also carries
/// <see cref="FirmwareUpdateProgress.State"/>, which this class turns into user words instead.
/// </remarks>
public static class FirmwareUpdateMessages
{
    /// <summary>
    /// The text for a state that this class does not know — a value a later Core release adds.
    /// The update still shows a sensible line rather than a blank or a Core string.
    /// </summary>
    internal const string UnknownStateText = "Updating firmware...";

    /// <summary>
    /// The status line for one <see cref="FirmwareUpdateState"/>. Every value gives a text, and no
    /// text contains a record count: the progress bar shows the amount.
    /// </summary>
    public static string DescribeState(FirmwareUpdateState state) => state switch
    {
        FirmwareUpdateState.Idle => "Preparing firmware update...",
        FirmwareUpdateState.PreparingDevice => "Preparing the device...",
        FirmwareUpdateState.WaitingForBootloader => "Restarting the device in update mode...",
        FirmwareUpdateState.Connecting => "Connecting to the device...",
        FirmwareUpdateState.ErasingFlash => "Erasing the old firmware...",
        FirmwareUpdateState.Programming => "Writing firmware...",
        FirmwareUpdateState.Verifying => "Making sure that the firmware is correct...",
        FirmwareUpdateState.JumpingToApplication => "Restarting the device...",
        FirmwareUpdateState.ReconnectingAfterFlash => "Connecting to the device again...",
        FirmwareUpdateState.Complete => "Firmware update complete.",
        FirmwareUpdateState.CleaningUp => "The update did not complete. Making the device safe...",
        FirmwareUpdateState.Recovered => "The update did not complete. The device is safe to update again.",
        FirmwareUpdateState.Failed => "The update did not complete.",
        _ => UnknownStateText,
    };

    /// <summary>
    /// What the user is told after a canceled update that Core had already started on the device. The
    /// drawer's update and the bootloader dialog both show it.
    /// </summary>
    /// <param name="condition">
    /// What the flash holds, from the last state event of the run
    /// (<see cref="FirmwareUpdateStateChangedEventArgs.FlashCondition"/>). A canceled run throws
    /// <see cref="OperationCanceledException"/>, which has no condition and no recovery guidance, so
    /// Core gives no text for the user here.
    /// </param>
    public static string UpdateCanceled(Pic32FlashCondition condition) => condition switch
    {
        Pic32FlashCondition.ProgrammedNotConfirmed =>
            "The new firmware was already installed when you canceled the update. If the device is not in " +
            "the list of devices, power-cycle it (unplug and replug its USB cable), then connect it again.",
        Pic32FlashCondition.NotChanged =>
            "The firmware update was canceled. The firmware on the device did not change, but the device can " +
            "still be in firmware mode. To use it again, power-cycle it (unplug and replug its USB cable), " +
            "then connect it again.",
        Pic32FlashCondition.CleanBootloader =>
            "The firmware update was canceled after the old firmware was erased, so the device has no " +
            "firmware now. It stays in firmware mode. Install the firmware again from the Firmware tab of " +
            "the connection window.",
        _ =>
            "The firmware update was canceled, and the firmware on the device can be incomplete. Install the " +
            "firmware again from the Firmware tab of the connection window.",
    };

    /// <summary>What the drawer adds to Core's guidance after a failed update that erased the firmware.</summary>
    internal const string InstallAgainFromFirmwareTab =
        "The device is no longer in the list of devices, because it has no complete firmware. Install the " +
        "firmware again from the Firmware tab of the connection window.";

    /// <summary>
    /// The text of the success dialog: it names the device, the version the device reports after
    /// its restart, and the version it had before.
    /// </summary>
    /// <param name="deviceName">The name the user knows the device by.</param>
    /// <param name="oldVersion">The firmware the device had before the update; empty if unknown.</param>
    /// <param name="reportedVersion">
    /// The version the device reported after its restart. Empty when the device did not report
    /// one: the text then says that the new version is unknown. It never names a release that the
    /// app looked up, because that release can differ from the one that was written.
    /// </param>
    public static string UpdateSucceeded(string deviceName, string? oldVersion, string? reportedVersion)
    {
        var device = string.IsNullOrWhiteSpace(deviceName) ? "The device" : deviceName.Trim();
        var old = oldVersion?.Trim() ?? string.Empty;
        var reported = reportedVersion?.Trim() ?? string.Empty;
        var oldSentence = old.Length > 0 ? $" The old version was {old}." : string.Empty;

        if (reported.Length == 0)
        {
            return $"{device} has new firmware. The new version is unknown, because the device did not report it.{oldSentence}";
        }

        if (string.Equals(old, reported, StringComparison.OrdinalIgnoreCase))
        {
            return $"{device} now has firmware {reported}. This is the same version as before.";
        }

        return $"{device} now has firmware {reported}.{oldSentence}";
    }

    /// <summary>
    /// The paragraph after <see cref="UpdateSucceeded"/> when the WiFi step of an automatic update
    /// failed. The WiFi-only update is in debug mode only, so it names the update that each user has.
    /// </summary>
    internal const string WifiModuleStepFailed =
        "The WiFi module firmware was not updated, because the app could not get its firmware package or " +
        "could not reach the device. To update the WiFi module too, make sure that the computer is " +
        "connected to the internet and the device is connected, then start the update again.";

    /// <summary>
    /// The paragraph after <see cref="UpdateSucceeded"/> when the user canceled the WiFi step of an
    /// automatic update: what the WiFi module has now.
    /// </summary>
    /// <param name="reached">
    /// The last step that the flash of the module reached; <c>null</c> when it had not started to write.
    /// </param>
    internal static string WifiModuleStepCanceled(FirmwareUpdateState? reached) => reached switch
    {
        FirmwareUpdateState.ReconnectingAfterFlash =>
            "The firmware of the WiFi module was already installed when you canceled the update. If the device " +
            "does not connect, power-cycle it (unplug and replug its USB cable).",
        FirmwareUpdateState.Programming =>
            "You canceled the update while the app wrote the firmware of the WiFi module, so that firmware can " +
            "be incomplete. Power-cycle the device (unplug and replug its USB cable), connect it again, then " +
            "start the update again.",
        _ =>
            "You canceled the update before the app wrote the firmware of the WiFi module, so that firmware did " +
            "not change.",
    };

    /// <summary>
    /// What the user is told about the WiFi settings after an update when the app does not know
    /// whether they changed: the device did not report its settings before or after the update.
    /// </summary>
    /// <param name="device">The name of the device, from <see cref="DeviceLabels.For"/>.</param>
    /// <param name="isCalibrationKnown">Whether the app knows that the calibration is as before.</param>
    public static string WifiSettingsMayBeErased(string device, bool isCalibrationKnown = false) =>
        (isCalibrationKnown
            ? $"The firmware update can erase the WiFi settings of {device}. "
            : $"The firmware update can erase the WiFi settings and the calibration of {device}. ") +
        "Set the WiFi settings again.";

    /// <summary>The question when the app could not save the calibration before a write.</summary>
    internal static string CalibrationNotSaved(string device) =>
        $"The app could not save the calibration of {device}. The update can erase the calibration, and then the " +
        "device must be calibrated again before you use its readings. If you do not know that the device has " +
        "no calibration, cancel, connect the device again and try again.\n\nUpdate the firmware anyway?";

    /// <summary>What a restore of the calibration did.</summary>
    internal static string CalibrationResult(string device, CalibrationRestore restore) => restore switch
    {
        CalibrationRestore.Restored =>
            $"The update erased the calibration of {device}. The app restored it and made sure that it is correct.",
        CalibrationRestore.KeptOther =>
            $"{device} now has another calibration than before the update. The app did not change it.",
        _ => $"{device} still has its calibration.",
    };

    /// <summary>When a restore failed. The notification with the button is there then.</summary>
    internal static string CalibrationNotRestored(string device) =>
        $"The app could not restore the calibration of {device}. Do not use its readings before it is restored. " +
        $"The app still has the calibration: open the notifications and click {RestoreCalibrationActionText}. If that " +
        "does not work, connect the device again and try again.";

    /// <summary>The notification that offers to restore a saved calibration.</summary>
    internal static string CalibrationWaits(string device) =>
        $"The app saved the calibration of {device} before a firmware update and has not restored it yet. " +
        "The readings of the device can be wrong until it is restored.";

    /// <summary>The label of the button of <see cref="CalibrationWaits"/>.</summary>
    internal const string RestoreCalibrationActionText = "Restore calibration";

    /// <summary>
    /// The label of the notification button that opens the NETWORK section of the device drawer
    /// (issue #644).
    /// </summary>
    public const string OpenWifiSettingsActionText = "WiFi settings";

    /// <summary>
    /// What the user is told about the WiFi settings after a successful update, from the settings
    /// the device reported before the update and after it (issue #644). Null when the settings did
    /// not change: there is then nothing to tell.
    /// </summary>
    /// <param name="deviceName">
    /// The name from <see cref="DeviceLabels.For"/>. Every text names the device, so the notification
    /// can show the text as it is.
    /// </param>
    /// <param name="before">
    /// The settings the device reported before the update, or null when they are not known. Only the
    /// mode and the SSID are compared.
    /// </param>
    /// <param name="after">
    /// The settings the device reported after its restart (issue #642), or null when it did not
    /// report them.
    /// </param>
    /// <param name="calibrationErased">
    /// True when the device used a calibration before the update and uses none after it, false when it
    /// still uses one or the app took care of it. Null when it used none before: there was nothing to see.
    /// </param>
    /// <param name="erasedName">The name that the device had before the update and does not have after it.</param>
    /// <remarks>
    /// When the mode or the SSID is not known on one side, the text is
    /// <see cref="WifiSettingsMayBeErased"/>: the app cannot say that nothing changed. When they did
    /// not change, there is no WiFi text. That does not show that nothing was erased: a device on its
    /// factory WiFi settings has the same ones after the erase. So the calibration and the name are
    /// compared too, and an erase that can be seen in them is said.
    /// </remarks>
    public static string? WifiSettingsAfterUpdate(
        string deviceName,
        ReportedNetworkSettings? before,
        ReportedNetworkSettings? after,
        bool? calibrationErased = null,
        string? erasedName = null)
    {
        var named = !string.IsNullOrWhiteSpace(deviceName);
        var device = named ? deviceName.Trim() : "the device";
        var subject = named ? device : "The device";

        var erased = new List<string>();
        if (calibrationErased == true)
        {
            erased.Add($"The update erased the calibration of {device}. Calibrate it again before you use its readings.");
        }

        if (!string.IsNullOrWhiteSpace(erasedName))
        {
            erased.Add($"The update erased the name \"{erasedName.Trim()}\". {subject} has no name now.");
        }

        if (before?.Mode is not { } oldMode || before.Ssid is not { } oldSsid
            || after?.Mode is not { } newMode || after.Ssid is not { } newSsid)
        {
            return string.Join(" ", erased.Prepend(WifiSettingsMayBeErased(device, isCalibrationKnown: calibrationErased == false)));
        }

        if (oldMode == newMode && string.Equals(oldSsid, newSsid, StringComparison.Ordinal))
        {
            return erased.Count == 0 ? null : string.Join(" ", erased);
        }

        if (calibrationErased is null)
        {
            erased.Insert(0, "The update can also have erased the calibration of the device.");
        }

        if (newMode == WifiMode.SelfHosted)
        {
            return string.Join(" ", erased.Prepend(
                $"The WiFi settings were erased. {subject} is now its own access point, {newSsid}. " +
                "To connect it to your network again, open the WiFi settings of the device."));
        }

        return string.Join(" ", erased.Prepend(
            $"The WiFi settings changed during the update. {subject} now uses the network {newSsid}. " +
            "Open the WiFi settings of the device and make sure that they are correct."));
    }
}
