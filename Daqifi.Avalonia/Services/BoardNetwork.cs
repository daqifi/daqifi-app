using System.Net;
using System.Net.Sockets;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Platform hook that sends the connections of the app through WiFi while it talks to a board.
/// </summary>
/// <remarks>
/// A new board makes its own WiFi network, which has no internet. An Android phone with mobile data
/// on then keeps mobile data as the network for its apps, so a connection to the board goes out
/// through mobile data and never arrives (#1281). A socket stays on the network it was opened on.
/// </remarks>
public interface IBoardNetwork
{
    /// <summary>Prefers WiFi for the sockets that the app opens until the result is disposed.</summary>
    IDisposable Hold();

    /// <summary>False only when the phone knows that it is not in a WiFi network.</summary>
    bool IsOnWifi => true;
}

/// <summary>
/// Static registration point, as <see cref="NetworkDiscoveryScope"/> is. A head that sets nothing
/// leaves the choice to the system.
/// </summary>
public static class BoardNetwork
{
    public static IBoardNetwork? Current { get; set; }

    /// <summary>
    /// Prefers WiFi while the app connects to <paramref name="address"/>. Does nothing for an address
    /// of the internet: a board behind a router with an open port can be reached through mobile data.
    /// </summary>
    public static IDisposable? HoldFor(string? address) => IsLocalAddress(address) ? Current?.Hold() : null;

    /// <summary>Whether the address can only belong to the network the phone has joined.</summary>
    public static bool IsLocalAddress(string? address)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var octets = ip.GetAddressBytes();
        return octets[0] switch
        {
            10 => true,
            172 => octets[1] is >= 16 and <= 31,
            192 => octets[1] == 168,
            169 => octets[1] == 254,
            _ => false,
        };
    }
}
