using System.Text;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The plain text that the device drawer's "Copy device info" button puts on the clipboard, for a
/// bug report or a support ticket.
/// </summary>
/// <remarks>
/// The serial is the hex form the drawer shows (<see cref="DeviceSerials.ToDisplay"/>), so the
/// text a user pastes matches the text they see. A value the device did not report shows as
/// "unknown"; the optional lines (name, hardware revision) are left out when they are empty.
/// </remarks>
public static class DeviceInfoText
{
    private const string Unknown = "unknown";

    /// <summary>Builds the text, one "Label: value" line per item.</summary>
    /// <param name="partNumber">The device model, for example <c>Nq1</c>.</param>
    /// <param name="friendlyName">The user-defined device name, or empty when none is set.</param>
    /// <param name="serialNumber">The stored serial, normally decimal.</param>
    /// <param name="firmwareVersion">The device firmware version.</param>
    /// <param name="hardwareRevision">The board hardware revision, or empty when not reported.</param>
    /// <param name="connectionType">How the app is connected to the device.</param>
    /// <param name="connectionIdentifier">The serial port (USB) or IP address (WiFi).</param>
    /// <param name="appVersion">The app version, for example <c>4.0.0</c>.</param>
    /// <param name="appBuild">The short commit of the app build, or null when it has none.</param>
    public static string Build(
        string? partNumber,
        string? friendlyName,
        string? serialNumber,
        string? firmwareVersion,
        string? hardwareRevision,
        ConnectionType connectionType,
        string? connectionIdentifier,
        string? appVersion,
        string? appBuild)
    {
        var text = new StringBuilder();
        text.AppendLine($"Device: {OrUnknown(partNumber)}");
        if (!string.IsNullOrWhiteSpace(friendlyName))
        {
            text.AppendLine($"Name: {friendlyName.Trim()}");
        }
        text.AppendLine($"Serial: {OrUnknown(DeviceSerials.ToDisplay(serialNumber))}");
        text.AppendLine($"Firmware: {OrUnknown(firmwareVersion)}");
        if (!string.IsNullOrWhiteSpace(hardwareRevision))
        {
            text.AppendLine($"Hardware: {hardwareRevision.Trim()}");
        }
        var connection = connectionType == ConnectionType.Usb ? "USB" : "WiFi";
        text.AppendLine($"Connection: {connection} {OrUnknown(connectionIdentifier)}");
        var app = string.IsNullOrWhiteSpace(appBuild) ? OrUnknown(appVersion) : $"{OrUnknown(appVersion)} ({appBuild})";
        text.Append($"App: DAQiFi {app}");
        return text.ToString();
    }

    private static string OrUnknown(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Unknown : value.Trim();
}
