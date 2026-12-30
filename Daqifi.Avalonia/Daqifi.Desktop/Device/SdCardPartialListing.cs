using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The files in a listing that the board itself ended with <c>__END_OF_LIST__ INCOMPLETE</c>: it read
/// the card to the end, but had to skip a part of it. One damaged folder entry does that, and it does
/// it on each listing, so without this no recording on such a card can be reached.
/// </summary>
/// <remarks>
/// A workaround: Core throws <see cref="SdCardListIncompleteException"/> for this and for a reply that
/// was cut off, and gives only the raw lines (daqifi-core#1435). A reply that was cut off has no marker, or no answer to
/// the question after the listing, and is refused here too.
/// </remarks>
internal static partial class SdCardPartialListing
{
    private const string LOG_FOLDER = "DAQiFi/";

    /// <summary>
    /// The files that <paramref name="reply"/> names, or <c>null</c> when it is not a listing that the
    /// board finished and called incomplete, or when it names no file.
    /// </summary>
    internal static IReadOnlyList<SdCardFile>? Read(IEnumerable<string> reply)
    {
        var lines = reply.Select(line => line.Trim()).Where(line => line.Length > 0).ToList();

        // The board answers the error question after the listing, so this answer proves that the reply
        // arrived to its end. An earlier one is left over from another command. The marker must be the
        // last line of the listing.
        var end = lines.FindLastIndex(ErrorAnswer().IsMatch);
        var listing = lines.Take(Math.Max(end, 0)).Where(line => !ErrorAnswer().IsMatch(line)).ToList();
        if (listing.Count == 0 || !IncompleteMarker().IsMatch(listing[^1]))
        {
            return null;
        }

        var logs = AbstractStreamingDevice.MapSdCardFiles(listing.Select(ReadFile).OfType<SdCardFileInfo>());
        return logs.Count > 0 ? logs : null;
    }

    /// <summary>Whether two readings of the card gave the same files, so nothing was lost on the way.</summary>
    internal static bool IsSame(IReadOnlyList<SdCardFile> first, IReadOnlyList<SdCardFile> second) =>
        first.Select(Key).SequenceEqual(second.Select(Key));

    /// <summary>
    /// Refuses, and deletes, a download that is shorter than the listing says. Core does this check only for a
    /// listing that it accepted.
    /// </summary>
    /// <exception cref="SdCardTruncatedTransferException">The file did not arrive in full.</exception>
    internal static void EnsureComplete(IEnumerable<SdCardFile> files, string relativePath, SdCardDownloadResult download)
    {
        var listed = files.FirstOrDefault(file =>
            string.Equals(file.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))?.SizeInBytes;
        if (listed > download.SizeInBytes)
        {
            // The caller gets no result, so nothing else deletes the temporary file.
            if (download.FilePath is { } path)
            {
                File.Delete(path);
            }

            throw new SdCardTruncatedTransferException(relativePath, listed.Value, download.SizeInBytes);
        }
    }

    private static (string Path, long? Size) Key(SdCardFile file) => (file.RelativePath, file.SizeInBytes);

    /// <summary>The start of the recording, which is in the name that the board gives, as Core reads it.</summary>
    private static DateTime? CreatedDateOf(string fileName) =>
        DateTime.TryParseExact(Path.GetFileNameWithoutExtension(fileName), "'log_'yyyyMMdd_HHmmss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static SdCardFileInfo? ReadFile(string line)
    {
        // "DAQiFi/P001/log_20261230_101500.bin 48128". Unlike Core, only a line with a size counts.
        if (FileLine().Match(line) is not { Success: true } match
            || !long.TryParse(match.Groups["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var size))
        {
            return null;
        }

        // The board opens a file by its path in the log folder. Without that folder in front, only
        // the name is known. Core reads the path in the same way.
        var path = match.Groups["path"].Value;
        var relativePath = path.StartsWith(LOG_FOLDER, StringComparison.OrdinalIgnoreCase)
            ? path[LOG_FOLDER.Length..].TrimStart('/')
            : Path.GetFileName(path);
        var fileName = Path.GetFileName(relativePath);

        // A damaged name: a FAT name has no control character and no '?', and U+FFFD is a byte that
        // is no text.
        return fileName.Length == 0 || relativePath.Any(c => char.IsControl(c) || c is '?' or '\uFFFD')
            ? null
            : new SdCardFileInfo(fileName, CreatedDateOf(fileName), size) { RelativePath = relativePath };
    }

    [GeneratedRegex(@"^__END_OF_LIST__\s+INCOMPLETE$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IncompleteMarker();

    [GeneratedRegex("""^[+-]?[0-9]+\s*,\s*".*"$""", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorAnswer();

    [GeneratedRegex(@"^(?<path>.+)\s(?<size>[0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex FileLine();
}
