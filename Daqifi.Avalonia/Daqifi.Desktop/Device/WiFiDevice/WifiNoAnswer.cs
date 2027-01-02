using System.Net.Sockets;
using Daqifi.Core.Communication.Transport;
using ChannelPopulationTimeoutException = Daqifi.Core.Device.ChannelPopulationTimeoutException;
using DeviceNotConnectedException = Daqifi.Core.Device.DeviceNotConnectedException;
using ScpiInitializationErrorException = Daqifi.Core.Device.ScpiInitializationErrorException;

namespace Daqifi.Desktop.Device.WiFiDevice;

/// <summary>
/// A board that accepts the WiFi connection and then does not answer, and the words the desktop
/// and the phone use for it (#1262).
/// </summary>
/// <remarks>
/// On firmware 3.9.1 the board's WiFi console can stop answering at a stream start
/// (daqifi-nyquist-firmware#1572). The board still accepts TCP connections, so the next connect
/// times out after the link opened. Only switching the board off and on brings the console back.
/// "Make sure that the device is on and on the same network" and "press STOP and START" do not help
/// then. A board that is off or on another network does not accept the TCP connection, so that is
/// not this case.
/// <para>
/// The mute board has two forms. It can accept and send nothing, so the connect times out
/// (<see cref="IsConnectFailure"/>). Or it can accept and close the connection at once. A board
/// whose one client slot is taken does that too (firmware #452), and the app cannot tell the two
/// apart, so that message gives both steps in order (<see cref="ClosedAtOnce"/>).
/// </para>
/// </remarks>
// Downstream-only: no upstream counterpart.
public static class WifiNoAnswer
{
    /// <summary>What happened, for a connect that failed this way.</summary>
    public const string Problem = "The device accepted the connection but did not answer.";

    /// <summary>The step that brings the board's WiFi console back.</summary>
    public const string Recovery = "Switch the device off and then on, wait 30 s, and connect again.";

    /// <summary>
    /// The steps for a board that accepted the connection and closed it at once: another app holds
    /// its one connection, its WiFi console stopped answering, or it just came back to the network. After a
    /// program that streamed over USB was killed, a board on firmware 3.10.0 was off the network for about
    /// 19 s, and closed each connection for up to about a minute after that. So the wait comes ahead of the restart.
    /// A restart ends the recording of another app, which can hold the connection for hours.
    /// </summary>
    public const string ClosedRecovery =
        "Close other apps that use it, wait 1 minute, and connect again. If nobody uses it or records with it, " +
        "connect over USB or switch it off and on.";

    /// <summary>
    /// The steps for a board that answered but did not complete the setup (<see cref="AnsweredProblem"/>).
    /// </summary>
    public const string AnsweredRecovery =
        "Connect again. If this occurs again, switch the device off and then on, wait 30 s, and connect again.";

    /// <summary>
    /// What happened and what to do, for an address that refused the connection. A board whose one connection
    /// is taken accepts and closes (<see cref="ClosedRecovery"/>), so a refusal says that no board listens there:
    /// its WiFi still starts, or the address or the port is of something else now. Other apps and the WiFi
    /// network of this device are not the cause.
    /// </summary>
    public const string Refused =
        "The network works, but the address refused the connection. The device can still be starting, or it has " +
        "a different address now. Wait 1 minute, scan again, and connect.";

    /// <summary>
    /// What happened, when <paramref name="error"/> says that the board answered and the setup failed
    /// after that; null for any other error. The network is good then, so no network advice.
    /// </summary>
    internal static string? AnsweredProblem(Exception? error) => error switch
    {
        ChannelPopulationTimeoutException { IsDeviceResponding: true } or
        ChannelPopulationTimeoutException { UnreadableResponseLines: > 0 } =>
            "The device answered but did not send a status that the app can read.",
        ScpiInitializationErrorException => "The device returned an error during setup.",
        _ => null,
    };

    /// <summary>
    /// What happened and what to do, for a connect that reached the address and then failed. Null when nothing
    /// answered there (the network advice of each screen fits then) and for a board that is not
    /// the one of the list (<see cref="WifiIdentityException"/>: each screen has its own list to refresh).
    /// </summary>
    internal static string? Explain(IStreamingDevice device) =>
        device is AbstractStreamingDevice { LastConnectError: BoardNotTakenException notTaken } ? notTaken.Message
        : IsConnectFailure(device) ? $"{Problem} {Recovery}"
        : ClosedAtOnce(device) ? ClosedRecovery
        : device is DaqifiStreamingDevice { LastConnectError: { } error } && IsRefused(error) ? Refused
        : device is DaqifiStreamingDevice wifi && AnsweredProblem(wifi.LastConnectError) is { } problem
            ? $"{problem} {AnsweredRecovery}"
        : null;

    /// <summary>
    /// Whether the last connect of <paramref name="device"/> ended because the board closed the
    /// connection during setup.
    /// </summary>
    public static bool ClosedAtOnce(IStreamingDevice? device) =>
        device is DaqifiStreamingDevice { LastConnectError: { } error } && IsClosedDuringSetup(error);

    /// <summary>
    /// Whether <paramref name="error"/>, or an exception inside it, says that the connection closed
    /// during setup. The phone says "the connection closed during setup" for the same exceptions.
    /// </summary>
    internal static bool IsClosedDuringSetup(Exception error)
    {
        for (var ex = error; ex != null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case TransportNotConnectedException or DeviceNotConnectedException:
                case SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown }:
                    return true;
                case SocketException or TimeoutException:
                    return false;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="error"/>, or an exception inside it, is a refused connection.</summary>
    private static bool IsRefused(Exception error)
    {
        for (var ex = error; ex != null; ex = ex.InnerException)
        {
            if (ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused }) { return true; }
        }

        return false;
    }

    /// <summary>
    /// Whether the last connect of <paramref name="device"/> opened the TCP connection and then
    /// timed out waiting for the board.
    /// </summary>
    /// <remarks>
    /// A timeout that Core raises with what the board sent (it answered <c>*IDN?</c>, or it sent
    /// lines that could not be read) is not this case: that board is not silent. See
    /// <see cref="AnsweredProblem"/>.
    /// </remarks>
    public static bool IsConnectFailure(IStreamingDevice? device) =>
        device is DaqifiStreamingDevice { LastConnectOpenedLink: true, LastConnectError: TimeoutException error }
        && AnsweredProblem(error) is null;
}
