using System.Net.Sockets;

namespace Daqifi.Desktop.Device.WiFiDevice;

/// <summary>
/// What to say when a Mac, an iPhone or an iPad possibly does not let the app into the local network.
/// </summary>
/// <remarks>
/// These systems ask the user once, and block each connection to a local address without that access. The
/// blocked connect ends with "No route to host", the same error as for an address that nobody has. An app
/// cannot ask which of the two it is (Apple TN3179), so the text names the setting and no cause. In an endurance
/// test, one process on a Mac got this error for an hour while other programs on that Mac connected. A restart
/// of the process ended it.
/// </remarks>
// Downstream-only: no upstream counterpart.
internal static class LocalNetworkAccess
{
    /// <summary>macOS 15 is the first one with the setting.</summary>
    internal static bool IsOnMac { get; } = OperatingSystem.IsMacOSVersionAtLeast(15);

    internal static bool IsOnIos { get; } = OperatingSystem.IsIOS();

    /// <summary>
    /// The step to add after the other advice, with a space before it. Empty for another system or another error.
    /// </summary>
    /// <param name="error">Why the connect failed. The socket error can be inside another exception.</param>
    /// <param name="isOnMac">Whether this is a Mac with the setting.</param>
    /// <param name="isOnIos">Whether this is an iPhone or an iPad.</param>
    internal static string AdviceAfter(Exception? error, bool isOnMac, bool isOnIos)
    {
        if (!isOnMac && !isOnIos) { return string.Empty; }

        for (var ex = error; ex != null; ex = ex.InnerException)
        {
            if (ex is SocketException { SocketErrorCode: SocketError.HostUnreachable })
            {
                return $" Also open {(isOnMac ? "System Settings" : "Settings")}, Privacy & Security, Local Network, " +
                       "and check that DAQiFi is on. If it is on already, restarting the app can help.";
            }
        }

        return string.Empty;
    }
}
