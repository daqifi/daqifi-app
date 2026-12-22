using System.Net.Sockets;
using Daqifi.Core.Communication.Transport;
using Daqifi.Desktop.Device;

namespace Daqifi.Avalonia.Views;

/// <summary>What the mobile shell says about an exception, in plain words (#593, #1177).</summary>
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
                        // The code is for a developer; the breadcrumb has it (review of PR #1191).
                        _ => "a network error occurred",
                    };
                // Core's DeviceNotConnectedException: the TCP connect was accepted and the peer
                // closed it at once, for example a port forward with nothing behind it (A16 check
                // of PR #1191, through adb reverse).
                case TransportNotConnectedException or Daqifi.Core.Device.DeviceNotConnectedException:
                    return "the connection closed during setup";
                case Daqifi.Core.Device.ScpiInitializationErrorException:
                    return "the device returned an error during setup";
            }
        }

        return error == null ? "no connection was made" : "an unexpected error occurred";
    }

    /// <summary>The reason <see cref="DescribeFailure"/> gives for an exception it does not know.</summary>
    internal const string UnexpectedFailure =
        "An unexpected error occurred. Try again. If the problem continues, restart the app.";

    /// <summary>
    /// What went wrong and what the user can do, in plain words, for the status line after an
    /// operation threw (#1177). The caller says which operation failed, before this text.
    /// </summary>
    /// <remarks>
    /// Never the exception's own message for an exception it does not know: that text is written
    /// for a developer ("A task was canceled.") and gives no next step. The exceptions that the app
    /// writes for a person (<see cref="DeviceBusyException"/>,
    /// <see cref="SdOperationBlockedException"/>, <see cref="CaptureStartBlockedException"/>) keep
    /// their message. Looks through the inner
    /// exceptions too, as <see cref="DescribeConnectFailure"/> does.
    /// </remarks>
    internal static string DescribeFailure(Exception error)
    {
        for (var ex = error; ex != null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case DeviceBusyException or SdOperationBlockedException or CaptureStartBlockedException:
                    return ex.Message;
                // The board's WiFi console can stop answering with the connection open, and only
                // switching the board off and on brings it back (#1262).
                case TimeoutException or OperationCanceledException:
                    return "The device did not answer. If it is on and in range, switch it off and " +
                           "then on, wait 30 s, and connect again.";
                case SocketException:
                    return "A network error occurred. Check the WiFi connection and try again.";
                case TransportNotConnectedException or Daqifi.Core.Device.DeviceNotConnectedException or IOException:
                    return "The connection to the device closed. Connect to the device again.";
                case Daqifi.Core.Device.SdCard.SdCardNotPresentException:
                    return "No SD card is installed in the device. Insert a card and try again.";
                case Daqifi.Core.Device.SdCard.SdCardLogStartRefusedException:
                    return "The device refused to start the log. Make sure that the SD card is " +
                           "installed and has free space, and try again.";
                case Daqifi.Core.Device.ScpiInitializationErrorException or Daqifi.Core.Device.DeviceCommandFailedException:
                    return "The device refused the command. Try again.";
            }
        }

        return UnexpectedFailure;
    }
}
