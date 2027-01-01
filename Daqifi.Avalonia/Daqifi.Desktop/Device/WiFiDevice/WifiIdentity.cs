using System.Globalization;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;

namespace Daqifi.Desktop.Device.WiFiDevice;

/// <summary>Identity shared by WiFi discovery passes and the connection check (#1097, #1098).</summary>
internal static class WifiIdentity
{
    // Core's UDP and mDNS finders both expose the firmware serial as decimal. Zero means
    // the protobuf status did not report one. A default MAC must not join unrelated boards.
    internal static ulong? Serial(string? value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var serial) && serial != 0
            ? serial : null;

    private static string? Mac(string? value)
    {
        var digits = value?.Replace(":", "").Replace("-", "");
        return digits is { Length: 12 } && digits.All(Uri.IsHexDigit) && digits != "000000000000"
            && !digits.Equals("FFFFFFFFFFFF", StringComparison.OrdinalIgnoreCase) ? digits : null;
    }

    /// <summary>Null when the replies have no reliable discriminator in common.</summary>
    internal static bool? SameBoard(IDeviceInfo a, IDeviceInfo b) =>
        SameBoard(a.SerialNumber, a.MacAddress, b.SerialNumber, b.MacAddress);

    /// <inheritdoc cref="SameBoard(IDeviceInfo, IDeviceInfo)"/>
    internal static bool? SameBoard(AbstractStreamingDevice a, AbstractStreamingDevice b) =>
        SameBoard(a.DeviceSerialNo, a.MacAddress, b.DeviceSerialNo, b.MacAddress);

    private static bool? SameBoard(string? serialA, string? macA, string? serialB, string? macB)
    {
        if (Serial(serialA) is { } left && Serial(serialB) is { } right) { return left == right; }
        if (Mac(macA) is { } x && Mac(macB) is { } y)
        {
            return x.Equals(y, StringComparison.OrdinalIgnoreCase);
        }
        return null;
    }

    /// <summary>
    /// The key that the desktop lists a board by: its serial number, which a broadcast reply and an mDNS
    /// record both carry (#333), then its MAC address, then its address and port. <c>null</c> when the
    /// reply has none of them. A serial number of 0 and a placeholder MAC address are not a key, because
    /// two boards can send the same one.
    /// </summary>
    internal static string? Key(string? serialNumber, string? macAddress, string? address, int? port) =>
        Serial(serialNumber) is { } serial ? $"sn:{serial}"
        : Mac(macAddress) is { } mac ? "mac:" + mac.ToUpperInvariant()
        : !string.IsNullOrWhiteSpace(address) ? $"ep:{address}:{port}"
        : null;

    // Compare only connect and identity fields. UDP and mDNS can report different names,
    // host casing, local interfaces and power state on every pass. Do not replace the
    // control under a user's finger when none of the connection details changed.
    internal static bool SameTarget(IDeviceInfo a, IDeviceInfo b) =>
        Equals(a.IpAddress, b.IpAddress) && a.Port == b.Port
        && Serial(a.SerialNumber) == Serial(b.SerialNumber)
        && string.Equals(Mac(a.MacAddress), Mac(b.MacAddress), StringComparison.OrdinalIgnoreCase);

    // A partial mDNS reply can supply a new endpoint without all the UDP identity fields.
    // Only fill blanks after ruling out an identity conflict.
    internal static DeviceInfo Refresh(IDeviceInfo previous, IDeviceInfo reply) => new()
    {
        Name = !string.IsNullOrWhiteSpace(reply.Name) && (Mac(reply.MacAddress) != null || string.IsNullOrWhiteSpace(previous.Name))
            ? reply.Name : previous.Name,
        FriendlyName = string.IsNullOrWhiteSpace(previous.FriendlyName) ? reply.FriendlyName : previous.FriendlyName,
        HostName = previous.HostName ?? reply.HostName,
        PartNumber = previous.PartNumber ?? reply.PartNumber,
        SerialNumber = Serial(reply.SerialNumber) != null ? reply.SerialNumber : previous.SerialNumber,
        MacAddress = Mac(reply.MacAddress) != null ? reply.MacAddress : previous.MacAddress,
        Type = reply.Type == DeviceType.Unknown ? previous.Type : reply.Type,
        FirmwareVersion = string.IsNullOrWhiteSpace(previous.FirmwareVersion) ? reply.FirmwareVersion : previous.FirmwareVersion,
        IpAddress = reply.IpAddress,
        Port = reply.Port,
        LocalInterfaceAddress = reply.LocalInterfaceAddress,
        ConnectionType = reply.ConnectionType,
        IsPowerOn = reply.IsPowerOn
    };
}

/// <summary>
/// The board that answered at a discovered address did not confirm the serial number from discovery.
/// Its message is for the user: the desktop and the phone each add how to select the device again.
/// </summary>
internal sealed class WifiIdentityException : InvalidOperationException
{
    internal WifiIdentityException(ulong expected, ulong? actual) : this(expected, actual == null
        ? "The device did not confirm its serial number." : "A different device answered at this address.")
    {
    }

    private WifiIdentityException(ulong expected, string message) : base(message) => Expected = expected;

    internal ulong Expected { get; }

    /// <summary>
    /// The board accepted the connection and sent no status. It can be a different board, so the
    /// message does not tell the user to switch it off until a new scan found the selected one. That
    /// step is still necessary for the selected board when its WiFi console stopped answering (#1262).
    /// </summary>
    internal static WifiIdentityException NoStatus(ulong expected) => new(expected,
        "The device accepted the connection but did not confirm its serial number. If a new scan finds " +
        "your device and this occurs again, switch your device off and then on, and wait 30 s.");
}
