namespace Daqifi.Desktop.Models;

/// <summary>
/// A WiFi device that this app connected to, or a USB device whose WiFi address answered the
/// drawer's discovery probe, as <see cref="DaqifiSettings"/> remembers it (issues #837, #1132). A
/// WiFi scan sends the discovery query to <see cref="IpAddress"/> by unicast, so a board on a
/// network that drops broadcast is still found.
/// </summary>
/// <param name="SerialNumber">The serial number the device reported.</param>
/// <param name="Label">The label the app showed for the device.</param>
/// <param name="IpAddress">The IP address of the last successful connect or confirmed probe.</param>
/// <param name="Port">The TCP data port of that connect, or the one the probe reply gave.</param>
/// <param name="LastConnectedUtc">When that connect or probe completed, in UTC.</param>
/// <remarks>Downstream-only: no upstream counterpart.</remarks>
public sealed record RecentWifiDevice(
    string SerialNumber,
    string Label,
    string IpAddress,
    int Port,
    DateTime LastConnectedUtc);
