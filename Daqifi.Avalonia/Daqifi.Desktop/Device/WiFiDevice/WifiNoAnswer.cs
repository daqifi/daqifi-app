using ChannelPopulationTimeoutException = Daqifi.Core.Device.ChannelPopulationTimeoutException;

namespace Daqifi.Desktop.Device.WiFiDevice;

/// <summary>
/// A board that accepts the WiFi connection and then does not answer, and the words the desktop
/// and the phone use for it (#1262).
/// </summary>
/// <remarks>
/// On firmware 3.9.1 the board's WiFi console can stop answering at a stream start
/// (daqifi-nyquist-firmware#1572). The board still accepts TCP connections, so the next connect
/// times out after the link opened. Only switching the board off and on brings the console back.
/// "Make sure that the device is on and on the same network", "press STOP and START" and "close
/// other apps" do not help then. A board that is off or on another network does not accept the TCP
/// connection, and a board whose one client slot is taken accepts and closes at once (a reset),
/// so neither of them is this case.
/// </remarks>
// Downstream-only: no upstream counterpart.
public static class WifiNoAnswer
{
    /// <summary>What happened, for a connect that failed this way.</summary>
    public const string Problem = "The device accepted the connection but did not answer.";

    /// <summary>The step that brings the board's WiFi console back.</summary>
    public const string Recovery = "Switch the device off and then on, wait 30 s, and connect again.";

    /// <summary>
    /// Whether the last connect of <paramref name="device"/> opened the TCP connection and then
    /// timed out waiting for the board.
    /// </summary>
    /// <remarks>
    /// A timeout that Core raises with what the board sent (it answered <c>*IDN?</c>, or it sent
    /// lines that could not be read) is not this case: that board is not silent.
    /// </remarks>
    public static bool IsConnectFailure(IStreamingDevice? device) =>
        device is DaqifiStreamingDevice { LastConnectOpenedLink: true, LastConnectError: TimeoutException error }
        && error is not ChannelPopulationTimeoutException { IsDeviceResponding: true }
        && error is not ChannelPopulationTimeoutException { UnreadableResponseLines: > 0 };
}
