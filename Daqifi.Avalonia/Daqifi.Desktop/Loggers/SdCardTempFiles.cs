using System.Text.RegularExpressions;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.DiskSpace;

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// The temporary files of SD card logs and exports. Each of them is deleted by the code that made it. An app
/// that is killed in the middle can't do that, and Windows never empties its temporary folder, so a file of up
/// to 4 GB stayed there for ever.
/// </summary>
internal static partial class SdCardTempFiles
{
    /// <summary>The start of the name of a downloaded log. Core's own name is the same in every program that uses Core.</summary>
    internal const string LogPrefix = "daqifi-sd-log-";

    /// <summary>On a computer, another copy of the app can use a file that is younger than this.</summary>
    private static readonly TimeSpan UnusedFor = TimeSpan.FromDays(1);

    /// <summary>A new path in the temporary folder for a log of the card.</summary>
    internal static string NewLogPath(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return Path.Combine(Path.GetTempPath(),
            $"{LogPrefix}{Guid.NewGuid():N}{(string.IsNullOrEmpty(extension) ? ".bin" : extension)}");
    }

    /// <summary>
    /// Refuses a log that is larger than the free space, before the download: over WiFi a large one takes more
    /// than an hour. Only a size that the board gave counts, and only the space of the log itself. The
    /// recording needs some more, but how much is not known yet.
    /// </summary>
    /// <param name="bytes">The size of the log in the listing, or null when the board gave none.</param>
    /// <param name="freeSpace">Gives the free bytes at a path. A test gives its own.</param>
    /// <exception cref="NoSpaceForSdCardLogException">The log is larger than the free space.</exception>
    internal static void EnsureSpaceFor(long? bytes, Func<string, long>? freeSpace = null)
    {
        if (bytes is not { } needed) { return; }

        long free;
        try
        {
            free = (freeSpace ?? DiskSpaceMonitor.GetAvailableFreeSpaceForPath)(Path.GetTempPath());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return; // Not known. The download says it when the disk is full.
        }

        if (needed > free) { throw new NoSpaceForSdCardLogException(needed, free); }
    }

    /// <summary>
    /// Deletes what a killed app left in its temporary folder. Never throws. Call it at the start of the app,
    /// on a phone before an import can begin.
    /// </summary>
    internal static void DeleteLeftovers(IAppLogger logger)
    {
        // The temporary folder of a phone belongs to this app, and the phone runs it once.
        var isOwnFolder = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();
        DeleteLeftovers(Path.GetTempPath(), isOwnFolder, DateTime.UtcNow, logger);
    }

    /// <param name="folder">The temporary folder.</param>
    /// <param name="isOwnFolder">True when no other program uses the folder and no other copy of the app runs.</param>
    /// <param name="nowUtc">The time now.</param>
    /// <param name="logger">Gets one line when something was deleted.</param>
    internal static void DeleteLeftovers(string folder, bool isOwnFolder, DateTime nowUtc, IAppLogger logger)
    {
        var (count, bytes) = (0, 0L);
        try
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("daqifi*"))
            {
                var isLeftover = entry is DirectoryInfo ? ExportFolder().IsMatch(entry.Name)
                    : AppFile().IsMatch(entry.Name) || (isOwnFolder && CoreFile().IsMatch(entry.Name));
                if (!isLeftover) { continue; }

                try
                {
                    FileInfo[] files = entry is DirectoryInfo exportFolder ? exportFolder.GetFiles() : [(FileInfo)entry];
                    var lastWrite = files.Select(f => f.LastWriteTimeUtc).Append(entry.LastWriteTimeUtc).Max();
                    if (!isOwnFolder && nowUtc - lastWrite < UnusedFor) { continue; }

                    var size = files.Sum(f => f.Length);
                    if (entry is DirectoryInfo old) { old.Delete(recursive: true); } else { entry.Delete(); }
                    (count, bytes) = (count + 1, bytes + size);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use, or not ours to delete.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Warning($"Could not look for temporary files that an earlier run left: {ex.Message}");
        }

        if (count > 0)
        {
            logger.Information($"Deleted {count} temporary file(s) that an earlier run left ({bytes / (1024 * 1024)} MB)");
        }
    }

    // A backup of a file that an export replaced (StorageExportWriter.BackupPrefix) fits none of these: it can
    // be the only copy of the user's data.
    [GeneratedRegex(@"^(daqifi-sd-log-[0-9a-f]{32}\.\w+|daqifi-export-[0-9a-z]{8}\.[0-9a-z]{3})\z")]
    private static partial Regex AppFile();

    [GeneratedRegex(@"^daqifi-sd-csv-[0-9a-f]{32}\z")]
    private static partial Regex ExportFolder();

    /// <summary>A download of Core, and of this app before 4.4.0. Another program can want to keep one.</summary>
    [GeneratedRegex(@"^daqifi_[0-9a-f]{32}\.\w+\z")]
    private static partial Regex CoreFile();
}

/// <summary>The log on the card is larger than the free space on this computer or phone. Nothing was downloaded.</summary>
internal sealed class NoSpaceForSdCardLogException(long bytesNeeded, long bytesFree)
    : IOException($"The SD card log needs {bytesNeeded:N0} bytes, and {bytesFree:N0} bytes are free.")
{
    public long BytesNeeded { get; } = bytesNeeded;

    public long BytesFree { get; } = bytesFree;
}
