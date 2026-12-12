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

    // A partial mDNS reply can supply a new endpoint without all the UDP identity fields.
    // Only fill blanks after ruling out an identity conflict.
    internal static DeviceInfo Refresh(IDeviceInfo previous, IDeviceInfo reply) => new()
    {
        Name = string.IsNullOrWhiteSpace(reply.Name) ? previous.Name : reply.Name,
        FriendlyName = string.IsNullOrWhiteSpace(reply.FriendlyName) ? previous.FriendlyName : reply.FriendlyName,
        HostName = reply.HostName ?? previous.HostName,
        PartNumber = reply.PartNumber ?? previous.PartNumber,
        SerialNumber = Serial(reply.SerialNumber) != null ? reply.SerialNumber : previous.SerialNumber,
        MacAddress = Mac(reply.MacAddress) != null ? reply.MacAddress : previous.MacAddress,
        Type = reply.Type == DeviceType.Unknown ? previous.Type : reply.Type,
        FirmwareVersion = string.IsNullOrWhiteSpace(reply.FirmwareVersion) ? previous.FirmwareVersion : reply.FirmwareVersion,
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
