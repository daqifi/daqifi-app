using System.Net.Sockets;
using Daqifi.Core.Communication.Transport;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.WiFiDevice;

namespace Daqifi.Avalonia.Views;

/// <summary>What the mobile shell says about a connect that failed, in plain words (#593). For any other
/// failure, see <see cref="Daqifi.Desktop.Helpers.FailureText"/>.</summary>
internal static class MobileFailureText
{
    /// <summary>
    /// A short reason for a failed connect, for the status line (#593).
    /// </summary>
    /// <remarks>
    /// Looks through the inner exceptions too, because the socket error can arrive wrapped.
    /// Anything not recognised is "an unexpected error occurred", never the exception's own
    /// message, which is written for a developer (#1177). The log has the exception.
    /// </remarks>
    /// <param name="error">
    /// <see cref="AbstractStreamingDevice.LastConnectError"/>; <c>null</c> when the connect failed
    /// without an exception.
    /// </param>
    internal static string DescribeConnectFailure(Exception? error)
    {
        for (var ex = error; ex != null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case TimeoutException:
                    return "no reply (timeout)";
                case SocketException socket:
                    return socket.SocketErrorCode switch
                    {
                        SocketError.TimedOut => "no reply (timeout)",
                        SocketError.ConnectionRefused => "connection refused",
                        SocketError.HostUnreachable or SocketError.HostDown => "the address cannot be reached",
                        SocketError.NetworkUnreachable or SocketError.NetworkDown => "the network cannot be reached",
                        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown =>
                            "the connection closed during setup",
                        // The code is for a developer; the breadcrumb has it.
                        _ => "a network error occurred",
                    };
                // Core's DeviceNotConnectedException: the TCP connect was accepted and the peer
                // closed it at once, for example a port forward with nothing behind it.
                case TransportNotConnectedException or Daqifi.Core.Device.DeviceNotConnectedException:
                    return "the connection closed during setup";
                case Daqifi.Core.Device.ScpiInitializationErrorException:
                    return "the device returned an error during setup";
            }
        }

        return error == null ? "no connection was made" : "an unexpected error occurred";
    }

    /// <summary>
    /// The status line and the log entry for a WiFi connect of <paramref name="device"/> that failed.
    /// </summary>
    /// <remarks>
    /// A board that took the connection or answered is on a good network, so only the last text gives
    /// network advice (#1262).
    /// </remarks>
    /// <param name="device">The device after its failed connect.</param>
    /// <param name="label">What the user tapped.</param>
    internal static (string Status, string LogEntry) ExplainFailedConnect(DaqifiStreamingDevice device, string label)
    {
        var error = device.LastConnectError;
        if (WifiNoAnswer.IsConnectFailure(device))
        {
            // Only switching the board off and on helps.
            return ($"Could not connect to {label}. {WifiNoAnswer.Problem} {WifiNoAnswer.Recovery}",
                $"Connect to {label}: accepted, no answer");
        }

        if (WifiNoAnswer.ClosedAtOnce(device))
        {
            // Another app holds the board's one connection, or its console stopped answering.
            return ($"Could not connect to {label}. {WifiNoAnswer.ClosedRecovery}",
                $"Connect to {label}: accepted, closed at once");
        }

        if (WifiNoAnswer.AnsweredProblem(error) is { } problem)
        {
            return ($"Could not connect to {label}. {problem} {WifiNoAnswer.AnsweredRecovery}",
                $"Connect to {label}: answered, setup failed ({error?.GetType().Name})");
        }

        var detail = error is SocketException socket
            ? $"SocketException {socket.SocketErrorCode}"
            : error?.GetType().Name ?? "no exception";
        return (NoConnection(label, error),
            $"Connect refused by {label}: {DescribeConnectFailure(error)} ({detail})");
    }

    /// <summary>The status line for a board that did not take the connection.</summary>
    /// <remarks>It has the reason, not "see device log": the phone has no log screen, and DEVICE LOGS lists the SD card (#593).</remarks>
    internal static string NoConnection(string label, Exception? error) =>
        $"Could not connect to {label} — {DescribeConnectFailure(error)}. " +
        "Make sure that both devices are on the same WiFi network.";
}
