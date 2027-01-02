using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Packs the app's own log for the share sheet of a phone (#1176) and for a file on a computer: the current <c>DAQifiAppLog.log</c> and the
/// newest archive that NLog rolled out of it, in one zip, so support gets the lines from before a
/// roll-over too.
/// </summary>
/// <remarks>
/// Only the files that the app's logger writes (<c>AppLogger</c>: <c>DAQifiAppLog.log</c> and
/// its archives in the log folder) go in, byte for byte. Nothing is added to them.
/// One zip, not two files, because <see cref="IFileSharer"/> shares one file, and the log compresses
/// well: an archive rolls at 10 MB, which is too large for some mail servers as text.
/// </remarks>
public static partial class AppLogShare
{
    /// <summary>The current log's name, as <c>AppLogger</c> sets it.</summary>
    internal const string CurrentLogName = "DAQifiAppLog.log";

    /// <summary>The names of the archives: <c>DAQifiAppLog_08.log</c>, and <c>DAQifiAppLog.1.log</c> as older versions wrote it.</summary>
    [GeneratedRegex(@"^DAQifiAppLog[._][0-9]+\.log\z", RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveName();

    /// <summary>The MIME type of the file that <see cref="WriteShareFile"/> writes.</summary>
    public const string MimeType = "application/zip";

    /// <summary>
    /// The logs to share: the current log and the newest archive, the oldest first. A file that is
    /// not there is left out.
    /// </summary>
    /// <remarks>
    /// Only these names, and no links: the user sends the zip to support and believes that it holds the log of the app
    /// and nothing else.
    /// </remarks>
    internal static IReadOnlyList<FileInfo> PickLogs(string logDirectory)
    {
        if (!Directory.Exists(logDirectory)) { return []; }

        var logs = new DirectoryInfo(logDirectory).EnumerateFiles()
            .Where(file => (file.Name == CurrentLogName || ArchiveName().IsMatch(file.Name))
                           && (file.Attributes & FileAttributes.ReparsePoint) == 0)
            .ToList();
        var current = logs.FirstOrDefault(file => file.Name == CurrentLogName);
        var previous = logs.Where(file => file.Name != CurrentLogName)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault();

        return new[] { previous, current }.OfType<FileInfo>().ToList();
    }

    /// <summary>
    /// Writes the zip of <see cref="PickLogs"/> into a new folder of its own under
    /// <paramref name="shareRoot"/>, after it deletes the shares that have expired, as the session
    /// share does (<see cref="FileSharer.DeleteExpiredShares"/>).
    /// </summary>
    /// <returns>The zip's path, or null when there is no log to share.</returns>
    internal static string? WriteShareFile(string logDirectory, string shareRoot, DateTime now)
    {
        FileSharer.DeleteExpiredShares(shareRoot, DateTime.UtcNow);

        var logs = PickLogs(logDirectory);
        if (logs.Count == 0) { return null; }

        var directory = Path.Combine(shareRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName(now) + ".zip");
        int added;
        using (var file = File.Create(path))
        {
            added = Pack(logs, file);
        }

        if (added > 0) { return path; }

        // Nothing to share: do not leave an empty zip until it expires.
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the expiry deletes it */ }
        return null;
    }

    /// <summary>The name of the zip, without its extension.</summary>
    internal static string FileName(DateTime now) =>
        "DAQiFi-app-log-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    /// <summary>
    /// Writes <paramref name="logs"/> into a zip on <paramref name="target"/>, which stays open. Returns how many it holds.
    /// </summary>
    /// <remarks>
    /// The logger can write while this reads: each log is opened for shared read and write, and the
    /// zip gets the bytes that are there at that time. A log that goes before it is read (a roll-over)
    /// is left out.
    /// </remarks>
    internal static int Pack(IReadOnlyList<FileInfo> logs, Stream target)
    {
        var added = 0;
        using var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var log in logs)
        {
            FileStream source;
            try
            {
                source = new FileStream(log.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
            }
            catch (FileNotFoundException) { continue; }

            using (source)
            {
                var entry = zip.CreateEntry(log.Name, CompressionLevel.Optimal);
                entry.LastWriteTime = log.LastWriteTime;
                using var packed = entry.Open();
                source.CopyTo(packed);
            }
            added++;
        }
        return added;
    }
}
