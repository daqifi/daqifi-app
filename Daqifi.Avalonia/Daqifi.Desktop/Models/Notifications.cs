namespace Daqifi.Desktop.Models;

public class Notifications
{
    public bool IsFirmwareUpdate { get; init; }

    /// <summary>
    /// True when this notification is the "WiFi module firmware is out of date / unreadable" prompt
    /// (distinct from the device firmware update flagged by <see cref="IsFirmwareUpdate"/>). Used to
    /// de-duplicate and clear WiFi-specific notifications per device.
    /// </summary>
    public bool IsWifiFirmwareUpdate { get; init; }

    /// <summary>
    /// True when this notification says what a firmware update did to the settings of the device. A
    /// later update of the same device replaces it.
    /// </summary>
    public bool IsSettingsAfterUpdate { get; init; }

    /// <summary>True when this notification offers to restore a calibration that a firmware update erased.</summary>
    public bool IsCalibrationToRestore { get; init; }

    public string? DeviceSerialNo { get; init; }

    public string Message { get; init; }

    public string Link { get; set; }

    /// <summary>
    /// Label of a button that does the work the notification offers, or <c>null</c> for none.
    /// Downstream addition, as are <see cref="Action"/> and <see cref="Dismiss"/>.
    /// </summary>
    public string? ActionText { get; init; }

    /// <summary>What the <see cref="ActionText"/> button runs.</summary>
    public System.Windows.Input.ICommand? Action { get; init; }

    /// <summary>Runs when the user dismisses the notification, or <c>null</c> when it cannot be dismissed.</summary>
    public System.Windows.Input.ICommand? Dismiss { get; init; }

    /// <summary>
    /// A notice owned by the device with <paramref name="deviceSerialNo"/>, so the desktop's
    /// per-device pruning removes it when that device disconnects. Downstream addition.
    /// </summary>
    /// <remarks>
    /// An empty serial is stored as null: the pruning would match an empty serial to no device and
    /// remove the notice on the same pass that added it.
    /// </remarks>
    public static Notifications ForDevice(string? deviceSerialNo, string message) => new()
    {
        DeviceSerialNo = string.IsNullOrEmpty(deviceSerialNo) ? null : deviceSerialNo,
        Message = message
    };
}