// Downstream addition — no upstream counterpart, so no `// @port:` marker.

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// Thrown by the SD card importer when the user cancels while the file downloads (#1252). It is a
/// cancel, so a caller that catches <see cref="OperationCanceledException"/> still sees one. It is
/// its own type because Core 2.2.0 does not put the board back after a cancelled download: the SD
/// bus can stay on, the LAN off and a paused stream stopped until a reconnect (daqifi-core#1215).
/// The caller tells the user so. A cancel after the download (while the log is parsed) leaves the
/// board as it was, and stays a plain <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class SdCardDownloadCancelledException : OperationCanceledException
{
    public SdCardDownloadCancelledException(string fileName, Exception? innerException, CancellationToken token)
        : base($"The download of '{fileName}' was cancelled.", innerException, token)
    {
    }

    /// <summary>What to tell the user after a cancelled download, until daqifi-core#1215 is fixed.</summary>
    public const string ReconnectAdvice =
        "The device can stay in SD card mode after a cancelled download: its WiFi and its live stream can stay off. " +
        "Disconnect the device and connect it again before you use them.";
}
