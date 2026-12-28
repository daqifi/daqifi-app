using Daqifi.Core.Device.SdCard;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The device refused to start a log, and its own log says that it could not read the file system of an
/// SD card (#1653). It reads FAT32 only, and many large cards are sold as exFAT. This is a hint and not a
/// proof: the entries have no time, so the last one can be about an earlier card.
/// </summary>
/// <remarks>
/// Core's refusal has no reason: the device gives an error code that is the same for each one. The type
/// derives from Core's, so what catches a refused start catches this too.
/// </remarks>
internal sealed class SdCardNotReadableException(SdCardLogStartRefusedException refusal)
    : SdCardLogStartRefusedException(refusal.FileName, refusal.RawDeviceResponse)
{
    /// <summary>
    /// Whether <paramref name="deviceLog"/>, read after a refused start, ends with this reason. Only the last entry counts: an
    /// earlier one is about something that happened before the last one (#1439).
    /// </summary>
    internal static bool IsReasonIn(IReadOnlyList<string> deviceLog) =>
        deviceLog.Count > 0 && deviceLog[^1].Contains("[SD] Unsupported filesystem", StringComparison.OrdinalIgnoreCase);
}
