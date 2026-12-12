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
    internal static bool? SameBoard(IDeviceInfo a, IDeviceInfo b)
    {
        if (Serial(a.SerialNumber) is { } left && Serial(b.SerialNumber) is { } right) { return left == right; }
        if (Mac(a.MacAddress) is { } x && Mac(b.MacAddress) is { } y)
        {
            return x.Equals(y, StringComparison.OrdinalIgnoreCase);
        }
        return null;
    }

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

internal sealed class WifiIdentityException(ulong expected, ulong? actual) : InvalidOperationException(
    actual == null ? "The device did not confirm its serial number." : "A different device answered at this address.")
{
    internal ulong Expected { get; } = expected;
}
