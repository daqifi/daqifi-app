using Daqifi.Desktop.Common.Loggers;
using Daqifi.Demo;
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
    /// <remarks>
    /// Next to a connected device with an equal label it has a part of the serial after it
    /// (<see cref="Together"/>), which <c>ConnectionManager</c> gives the device.
    /// </remarks>
    public static string For(IStreamingDevice device) =>
        device is AbstractStreamingDevice connected ? connected.ShortLabel : Alone(device);

    /// <summary>
    /// <see cref="IStreamingDevice.DeviceDisplayName"/> for a message of the log. An error report then leaves the
    /// name out, however short it is.
    /// </summary>
    internal static string LogName(this IStreamingDevice device) => PrivateDetails.InMessage(device.DeviceDisplayName);

    /// <summary><see cref="For(IStreamingDevice)"/> in its two pieces.</summary>
    public static DeviceLabel InPieces(IStreamingDevice device) =>
        new(Alone(device), (device as AbstractStreamingDevice)?.LabelSuffix ?? "");

    /// <summary>
    /// <see cref="For(IStreamingDevice)"/> for a text that names <paramref name="device"/> while
    /// <paramref name="connected"/> are connected.
    /// </summary>
    public static string For(IStreamingDevice device, IReadOnlyList<IStreamingDevice> connected)
    {
        var others = connected.Where(other =>
            !ReferenceEquals(other, device) && !DeviceSerials.SameDevice(other.DeviceSerialNo, device.DeviceSerialNo));
        return Together([.. others.Prepend(device).Select(d => (Alone(d), (string?)d.DeviceSerialNo))])[0];
    }

    /// <summary>
    /// The labels of devices that show together, in their order: the legend, the tiles, a saved
    /// picture, the headers of a CSV file. Two owners can give two devices one name, so a label that
    /// is not the only one gets the last four characters of the serial ("Kiln rig (E898)"), and the
    /// full serial when that is not enough.
    /// </summary>
    /// <param name="devices">The label each device has alone, and its serial.</param>
    /// <param name="asRead">What the reader sees of a label, when that is not the label itself.</param>
    public static IReadOnlyList<string> Together(
        IReadOnlyList<(string Label, string? Serial)> devices, Func<string, string>? asRead = null) =>
        [.. TogetherInPieces(devices, asRead).Select(label => label.Text)];

    /// <summary><see cref="Together"/> in two pieces: the label each device has alone, and the serial after it.</summary>
    public static IReadOnlyList<DeviceLabel> TogetherInPieces(
        IReadOnlyList<(string Label, string? Serial)> devices, Func<string, string>? asRead = null)
    {
        asRead ??= static label => label;
        var labels = devices.Select(d => new DeviceLabel(d.Label)).ToArray();
        AddSerialWhereEqual(SerialTail);
        // Again while it changes a label: a friendly name can look like a label made here. Each time at
        // least one more device gets its full serial, so it ends.
        while (AddSerialWhereEqual(SerialText)) { }
        AddShortSerials();
        return labels;

        void AddShortSerials()
        {
            var full = Enumerable.Range(0, labels.Length)
                .Where(i => labels[i].Serial.Length > SerialTailLength + 2)
                .GroupBy(i => labels[i].Name, StringComparer.OrdinalIgnoreCase);
            foreach (var group in full)
            {
                var serials = group.Select(i => SerialText(devices[i].Serial)).ToList();
                var different = serials.Distinct(StringComparer.OrdinalIgnoreCase).Count();
                if (different < 2) { continue; }
                var start = Enumerable.Range(0, serials.Min(s => s.Length) - SerialTailLength + 1).FirstOrDefault(at => serials
                    .Select(s => s.Substring(at, SerialTailLength)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == different, -1);
                if (start < 0) { continue; }
                foreach (var (i, serial) in group.Zip(serials))
                {
                    var (before, after) = (start > 0 ? "…" : "", start + SerialTailLength < serial.Length ? "…" : "");
                    labels[i] = labels[i] with { ShortSerial = $"({before}{serial.Substring(start, SerialTailLength)}{after})" };
                }
            }
        }

        bool AddSerialWhereEqual(Func<string?, string> serialPart)
        {
            var before = labels.ToArray();
            // Two serials, not two entries: one device can be there twice while it changes from USB to WiFi.
            var equal = labels.Zip(devices, (label, device) => (Label: asRead(label.Text), device.Serial))
                .GroupBy(d => d.Label, d => d.Serial, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < labels.Length; i++)
            {
                if (equal.Contains(asRead(labels[i].Text)) && serialPart(devices[i].Serial) is { Length: > 0 } serial)
                {
                    labels[i] = new DeviceLabel(devices[i].Label, $"({serial})");
                }
            }

            return !labels.SequenceEqual(before);
        }
    }

    /// <summary>
    /// The label of each device of a logged session, by its serial (<see cref="Together"/>):
    /// <paramref name="stored"/>, the label the session stored, else <see cref="ForStored"/>.
    /// </summary>
    public static Dictionary<string, DeviceLabel> ForSession(
        IEnumerable<(string? Name, string Serial)> devices, IReadOnlyDictionary<string, string> stored)
    {
        var known = devices.GroupBy(d => d.Serial)
            .Select(g => (g.Key, Name: g.Select(d => d.Name).FirstOrDefault(name => !string.IsNullOrEmpty(name)))).ToList();
        var labels = TogetherInPieces([.. known.Select(d =>
            (stored.GetValueOrDefault(d.Key) ?? ForStored(d.Name, d.Key), (string?)d.Key))]);
        return known.Zip(labels).ToDictionary(pair => pair.First.Key, pair => pair.Second);
    }

    /// <summary>The label of a device that has no other device next to it.</summary>
    internal static string Alone(IStreamingDevice device)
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
        $"{For(device)} · {(device is DemoDevice ? DemoBoard.Signals : device.ConnectionType == ConnectionType.Usb ? "USB" : "WiFi")}";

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
        if (SerialText(serial).Length == 0)
        {
            return hasType ? typeName! : string.Empty;
        }

        return $"{(hasType ? typeName : "Device")} {SerialTail(serial)}";
    }

    private static string SerialTail(string? serial)
    {
        var display = SerialText(serial);
        return display.Length > SerialTailLength ? display[^SerialTailLength..] : display;
    }

    /// <summary>The serial in its display form, or empty when it names no device.</summary>
    private static string SerialText(string? serial) =>
        DeviceSerials.NamesADevice(serial) ? DeviceSerials.ToDisplay(serial).Trim() : string.Empty;
}
