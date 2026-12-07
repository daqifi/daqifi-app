// Downstream addition — no upstream counterpart, so no `// @port:` marker.

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// Thrown by the SD card importer when the user disconnects the device while it downloads a file
/// (#890). The import stopped because the user chose to disconnect, so the user is told that, not
/// that the connection was lost. Nothing was saved. An expected condition, not a fault.
/// </summary>
public sealed class SdCardImportDisconnectedException : Exception
{
    public SdCardImportDisconnectedException(string fileName, Exception? innerException = null)
        : base($"The device was disconnected while '{fileName}' was downloading, so the import stopped.", innerException)
    {
        FileName = fileName;
    }

    /// <summary>The file that was downloading.</summary>
    public string FileName { get; }
}
