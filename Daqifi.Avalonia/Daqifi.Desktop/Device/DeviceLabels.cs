// Avalonia-only: no upstream counterpart, so no @port marker.

using DeviceType = Daqifi.Core.Device.DeviceType;
using DeviceTypeDetector = Daqifi.Core.Device.DeviceTypeDetector;
using static Daqifi.Core.Device.DeviceTypeExtensions;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The short name a device is shown by: the Live Graph legend and the Device Logs picker (issue
/// #776), the Devices tile, the device drawer title and the Channels pane (issue #816).
/// </summary>
/// <remarks>
/// The rule is the friendly name when the owner set one, otherwise the device type and the last four
/// characters of the serial ("Nyquist 1 E898"). The full serial stays available in a tooltip; it is
/// 16 characters, and repeating it in each row was noise. The serial text comes from
/// <see cref="DeviceSerials.ToDisplay"/>, so this changes no serial format.
/// </remarks>
public static class DeviceLabels
{
    /// <summary>The number of trailing serial characters a label keeps.</summary>
    private const int SerialTailLength = 4;

    /// <summary>
    /// The short label of a connected device. A device that has no friendly name, type or serial yet
    /// falls back to <see cref="IStreamingDevice.DeviceDisplayName"/> (its port or IP address). The
    /// type's name is Core's <see cref="Daqifi.Core.Device.DeviceTypeExtensions.GetProductName"/> ("Nyquist 1").
    /// </summary>
    public static string For(IStreamingDevice device)
    {
        var label = Compose(
            device.FriendlyName, device.DeviceType.GetProductName() ?? device.DevicePartNumber, device.DeviceSerialNo);
        return label.Length > 0 ? label : device.DeviceDisplayName;
    }

    /// <summary>
    /// The label the connect dialog lists a found device by (issue #816): <see cref="For"/> when it
    /// can give the full rule's answer (a friendly name, or a known type and a serial), so the row
    /// shows the name the device has everywhere after it connects. Otherwise the name discovery
    /// reported, as before: the part number over USB, the host name over WiFi. Discovery gives no
    /// part number, so a type it did not recognize would make "Device E898", which tells the user
    /// less than the reported name.
    /// </summary>
    public static string ForDiscovery(IStreamingDevice device) =>
        ForDiscovery(device.FriendlyName, device.DeviceType, device.DeviceSerialNo, device.Name);

    /// <summary>
    /// <see cref="ForDiscovery(IStreamingDevice)"/> from its parts, for a list that holds Core's
    /// discovery result rather than a device (the mobile connect list), which passes the result's
    /// friendly name (daqifi-core#1092).
    /// </summary>
    public static string ForDiscovery(string? friendlyName, DeviceType type, string? serial, string reportedName)
    {
        var typeName = type.GetProductName();
        return !string.IsNullOrWhiteSpace(friendlyName) || (typeName is not null && !string.IsNullOrWhiteSpace(serial))
            ? Compose(friendlyName, typeName, serial)
            : reportedName;
    }

    /// <summary>
    /// The name a screen reader reads for a found device's row in the connect dialog (#1253):
    /// "Nyquist 1 E898, USB, COM5, firmware 3.9.1". These are the parts that the row shows. Without
    /// it, the row's automation peer used the device's <c>ToString()</c>, and Narrator read the CLR
    /// type name. A part that is not known yet is left out, and so is an address that the label
    /// already says (a device that reported no name is listed by its port).
    /// </summary>
    public static string ForDiscoveryRow(IStreamingDevice device)
    {
        var label = ForDiscovery(device);
        var connection = device.ConnectionType == ConnectionType.Usb ? "USB" : "WiFi";
        var address = device.DisplayIdentifier;
        string?[] parts =
        [
            label,
            connection,
            address == connection || address == label ? null : address,
            string.IsNullOrWhiteSpace(device.DeviceVersion) ? null : $"firmware {device.DeviceVersion}",
        ];
        return string.Join(", ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    /// <summary>
    /// The short label of a device a logged session names, from the name and serial the session
    /// stored (issue #836): the Logged Data legend, its statistics row, the session list's rate line
    /// and the CSV export's column headers. A stored part number ("Nq1") gives its family name, so a
    /// session of the bench board reads "Nyquist 1 E898", as the live screens do. Any other stored
    /// name (an SD log's device name, a WiFi host name) stands in for the type. This is for a session
    /// that stored no label of its own: <see cref="Logger.SessionDeviceMetadata.ShownLabel"/> has the
    /// friendly name of a renamed board.
    /// </summary>
    public static string ForStored(string? deviceName, string? serial)
    {
        var typeName = DeviceTypeDetector.DetectFromPartNumber(deviceName).GetProductName();
        var label = Compose(null, typeName ?? deviceName, serial);
        return label.Length > 0 ? label : "Device";
    }

    /// <summary>
    /// The short label and the connection, as the Device Logs picker shows it: "Nyquist 1 E898 · USB".
    /// </summary>
    public static string WithConnection(IStreamingDevice device) =>
        $"{For(device)} · {(device.ConnectionType == ConnectionType.Usb ? "USB" : "WiFi")}";

    /// <summary>
    /// The label from its parts: <paramref name="friendlyName"/> when it is set, otherwise
    /// <paramref name="typeName"/> and the last four characters of the serial's display form. With no
    /// type name the word "Device" stands in, so a bare "0400" never shows; with no serial the type
    /// name is the whole label, and with neither the label is empty.
    /// </summary>
    public static string Compose(string? friendlyName, string? typeName, string? serial)
    {
        if (!string.IsNullOrWhiteSpace(friendlyName))
        {
            return friendlyName;
        }

        var hasType = !string.IsNullOrWhiteSpace(typeName);
        var display = DeviceSerials.ToDisplay(serial).Trim();
        if (display.Length == 0)
        {
            return hasType ? typeName! : string.Empty;
        }

        var tail = display.Length > SerialTailLength ? display[^SerialTailLength..] : display;
        return $"{(hasType ? typeName : "Device")} {tail}";
    }
}
