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
    /// What the device logs after the reason, because the card did not mount. Neither says why. Firmware 3.10.0 logs the
    /// second one at each such refusal, and after it entries that are not about the card, such as the SCPI error of the start.
    /// </summary>
    private static readonly string[] ConsequencesOfTheReason =
    [
        "SD unavailable - streaming interface was",
        "[SD] STR:START refused: the write arm was torn down before the file opened"
    ];

    /// <summary>
    /// Whether this is the reason in <paramref name="deviceLog"/>, read after a refused start. Only the newest entry about the
    /// card that is not a consequence counts: an earlier one is about something that happened before it (#1439).
    /// </summary>
    internal static bool IsReasonIn(IReadOnlyList<string> deviceLog) =>
        deviceLog.LastOrDefault(entry => IsAboutCard(entry)
                && !ConsequencesOfTheReason.Any(start => entry.StartsWith(start, StringComparison.OrdinalIgnoreCase)))
            ?.StartsWith("[SD] Unsupported filesystem", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Whether an entry of the log of the device is about its SD card. Most start with "[SD]", some with "SD" only.</summary>
    internal static bool IsAboutCard(string entry) =>
        entry.StartsWith("[SD]", StringComparison.OrdinalIgnoreCase)
        || entry.StartsWith("SD ", StringComparison.Ordinal)
        || entry.StartsWith("SD:", StringComparison.Ordinal);
}
