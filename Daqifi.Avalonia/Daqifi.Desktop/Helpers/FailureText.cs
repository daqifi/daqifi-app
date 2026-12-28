using System.IO;
using System.Net.Sockets;
using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Device;

namespace Daqifi.Desktop.Helpers;

/// <summary>
/// What the user reads when an operation on a device throws, on the desktop and on the phone (#1177,
/// #1439): what occurred and what to do next, in the words of the app. The caller logs the exception.
/// </summary>
internal static class FailureText
{
    /// <summary>The text for an exception that <see cref="Describe"/> does not know.</summary>
    internal const string Unexpected =
        "An unexpected error occurred. Try again. If the problem continues, restart the app.";

    /// <summary>
    /// The text for an operation on the SD card that Core refused, because the card can be used only
    /// after the stream or the recording of the other program is stopped.
    /// </summary>
    internal const string SdCardInUseByAnotherProgram =
        "Another program streams or records on the device, so the app did not use the SD card. Let that end, or " +
        "stop it in that program, then try again.";

    /// <summary>
    /// The log of the device says that it could not read the file system of a card (#1653). The entry has no time, so it
    /// can be about an earlier card. Formatting erases a card, so the user looks at the format first. In a computer:
    /// the device may not be able to format such a card itself.
    /// </summary>
    internal const string SdCardNotReadable =
        "The device refused to start the log, so it does not record. The SD card possibly has a format that the device " +
        "cannot read: it needs FAT32, and many large cards are sold as exFAT. Put the card in a computer and look at " +
        "its format. If it is not FAT32, copy the recordings to the computer, then format the card as FAT32. Formatting " +
        "erases the card. If it is FAT32 already, make sure that it has free space, or try a different card.";

    /// <summary>
    /// What went wrong and what the user can do. The caller says which operation failed, before this text.
    /// </summary>
    /// <remarks>
    /// Never the exception's own message for an exception it does not know: that text is written
    /// for a developer ("A task was canceled.") and gives no next step. The exceptions that the app
    /// writes for a person (<see cref="DeviceBusyException"/>,
    /// <see cref="SdOperationBlockedException"/>, <see cref="CaptureStartBlockedException"/>) keep
    /// their message. Looks through the inner exceptions too, because the cause can arrive wrapped.
    /// </remarks>
    internal static string Describe(Exception error)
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
                case TransportNotConnectedException or DeviceNotConnectedException or IOException:
                    return "The connection to the device closed. Connect to the device again.";
                // A read or a write of an earlier operation has not returned yet, for example after a
                // cancelled SD card download. It can end by itself, and then the next try works.
                case ConsumerThreadNotExitedException or ProducerThreadNotExitedException:
                    return "The device is still busy with an earlier operation, so the app did not send the " +
                           "command. Wait a few seconds and try again. If that does not help, disconnect the " +
                           "device and connect it again.";
                case SdCardNotPresentException:
                    return "No SD card is installed in the device. Insert a card and try again.";
                // Another program streams or records on the device. The texts of the base types below say
                // to switch the device off or to connect again at once, and that ends its recording.
                case DeviceInUseByOtherClientException:
                    return AbstractStreamingDevice.StartRefusedForAnotherProgram;
                case SdCardInUseByOtherClientException:
                    return SdCardInUseByAnotherProgram;
                // A log that starts or stops, a format, or a download. A download that was given up
                // holds the card until a new connect.
                case SdCardBusyException:
                    return "The SD card in the device can still be busy. Wait a few seconds and try again. If " +
                           "that does not help, disconnect the device and connect it again.";
                case SdCardRequiresUsbException:
                    return "Logging to the SD card works only when the device is connected by USB.";
                case SdCardNotReadableException:
                    return SdCardNotReadable;
                case SdCardLogStartRefusedException:
                    return "The device refused to start the log, so it does not record. Make sure that the SD " +
                           "card is installed and has free space, and try again. If that does not help, try a " +
                           "lower sample rate.";
                // After the types of an SD card error that have their own text.
                case SdCardOperationException:
                    return "The device could not complete the operation on its SD card. Try again. If that does " +
                           "not help, switch the device off and then on, and connect to it again.";
                // Only DeviceCommandFailedException.NotSent has an inner exception: the reason that the
                // command did not go out. For any other state without a code, the command went out, and
                // the device gave no answer or an answer that is not a refusal.
                case DeviceCommandFailedException { InnerException: not null }:
                    return "The app could not send the command. Check the device connection and try again.";
                case DeviceCommandFailedException { ErrorCode: null }:
                    return "The device did not confirm the command, so the app does not know if the command took " +
                           "effect. Try again. If that does not help, switch the device off and then on, and " +
                           "connect to it again.";
                case ScpiInitializationErrorException or DeviceCommandFailedException:
                    return "The device refused the command, so the command had no effect. Try again. If that does " +
                           "not help, switch the device off and then on, and connect to it again.";
            }
        }

        return Unexpected;
    }

    /// <summary>
    /// <see cref="Describe"/> for a message box. For an exception it does not know, the technical text
    /// is the only information there is, so it follows as the details.
    /// </summary>
    internal static string DescribeWithDetails(Exception error)
    {
        var text = Describe(error);
        return text == Unexpected ? WithDetails(text, error.GetBaseException().Message) : text;
    }

    /// <summary>
    /// <paramref name="text"/>, and then the technical text for support. Only for a technical text that
    /// says something <paramref name="text"/> does not.
    /// </summary>
    internal static string WithDetails(string text, string? details) =>
        string.IsNullOrWhiteSpace(details) ? text : $"{text} Details: {details.Trim()}";
}
