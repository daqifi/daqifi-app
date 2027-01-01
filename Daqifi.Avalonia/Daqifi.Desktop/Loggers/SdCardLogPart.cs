using System.Globalization;
using System.Text.RegularExpressions;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// A later part of a recording on the SD card (#1638, #1643). After a write error or at the size limit
/// the board goes on in <c>log_20261226_231500-1.bin</c>, <c>log_20261226_231500-2.bin</c>, and so on.
/// </summary>
/// <param name="RecordingName">The name of the first file, without the extension.</param>
/// <param name="RecordingStart">The time in the name: the start of the recording, not of this part.</param>
/// <param name="Position">2 for <c>-1</c>: the first file is part 1.</param>
internal sealed partial record SdCardLogPart(string RecordingName, DateTime RecordingStart, int Position)
{
    /// <summary>
    /// What the name of <paramref name="fileName"/> says, or <c>null</c> when it is not the name of a later part. Only
    /// for a name with the time that the board writes: <c>pump-1.bin</c> can be a name that a user gave.
    /// </summary>
    internal static SdCardLogPart? Of(string? fileName) =>
        PartName().Match(Path.GetFileName(fileName) ?? string.Empty) is { Success: true } name
        && DateTime.TryParseExact(name.Groups["start"].Value, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            ? new SdCardLogPart(name.Groups["recording"].Value, start, int.Parse(name.Groups["number"].Value, CultureInfo.InvariantCulture) + 1)
            : null;

    /// <summary>
    /// The other logs in <paramref name="listed"/> that are parts of the recording of <paramref name="log"/>, in their
    /// order. Without empty logs, and without a log of the same name in another folder: that can be another recording.
    /// </summary>
    internal static IReadOnlyList<SdCardFile> OthersOf(SdCardFile log, IEnumerable<SdCardFile> listed)
    {
        var (recording, position) = Place(log);
        return [.. listed
            .Where(file => !file.IsEmpty)
            .Select(file => (File: file, Place: Place(file)))
            .Where(other => other.Place.Position != position
                && string.Equals(other.Place.Recording, recording, StringComparison.OrdinalIgnoreCase))
            .OrderBy(other => other.Place.Position)
            .Select(other => other.File)];

        // With the extension: the same recording name in another format is not a part.
        static (string Recording, int Position) Place(SdCardFile file) => Of(file.FileName) is { } part
            ? (part.RecordingName + Path.GetExtension(file.FileName), part.Position)
            : (file.FileName, 1);
    }

    [GeneratedRegex(@"^(?<recording>log_(?<start>[0-9]{8}_[0-9]{6}))-(?<number>[1-9][0-9]{0,3})(\.[^.]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartName();
}
