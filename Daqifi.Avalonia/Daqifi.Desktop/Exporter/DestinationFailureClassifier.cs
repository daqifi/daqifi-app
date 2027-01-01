using System.IO;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Exporter;

/// <summary>The exported file reached the longest length that its drive allows. The message is for the user.</summary>
internal sealed class FileTooLongForDriveException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Decides whether a failed write is the destination's fault, and turns it into a sentence that
/// tells the user what to do about it. The single place either question is answered, for every
/// path in the app that writes a user-chosen file.
/// </summary>
/// <remarks>
/// <para>
/// Extracted from <see cref="Daqifi.Desktop.ViewModels.ExportDialogViewModel"/>, which had the only
/// copy. The CSV export classified its destination failures properly while the two PNG graph-save
/// commands had no <c>try</c> at all and killed the process on an unwritable destination
/// (issue #182) — one behaviour, in one place, is what stops the two drifting apart again.
/// </para>
/// <para>
/// The split matters beyond wording: a destination failure is a user/environmental condition and is
/// logged at Warning (no Sentry issue), the same way the device layer classifies an unreachable
/// device. Everything else keeps the Error/Sentry path so real defects stay visible.
/// </para>
/// </remarks>
internal static class DestinationFailureClassifier
{
    /// <summary>
    /// True when a failure is the destination's fault — denied, gone, held by another program, or a
    /// path too long for the file system. Deliberately narrow: a generic <see cref="IOException"/>
    /// (a full disk, a failing drive, an EF/SQLite read error) keeps the default Error/Sentry
    /// treatment so real problems stay visible.
    /// </summary>
    /// <remarks>
    /// A path that is too long is the user's data, not an app fault: a session name has no length
    /// limit, and a folder can be nested as deep as the user likes. It went to Sentry as an Error,
    /// twice for each attempt (issue #683). The export now shortens a long session name, so what is
    /// left of this case is a long folder path, or a long name typed into the save picker.
    /// </remarks>
    internal static bool IsBlocked(Exception ex) => ex switch
    {
        UnauthorizedAccessException => true,
        DirectoryNotFoundException => true,
        PathTooLongException => true,
        IOException io => IsSharingViolation(io) || IsInvalidName(io),
        _ => false,
    };

    /// <summary>
    /// True when the write failed because the disk is full. This does NOT make it the destination's
    /// fault — <see cref="IsBlocked"/> stays false, so a full disk keeps its Error/Sentry treatment.
    /// It only lets <see cref="Describe"/> say what occurred, instead of a message that holds the
    /// staging file's name, or "Please try again", which is wrong advice for a full disk.
    /// </summary>
    /// <remarks>
    /// .NET puts the operating system's own code in <see cref="Exception.HResult"/>: the raw errno on
    /// macOS and Linux (<c>ENOSPC</c> is 28 on both), and a FACILITY_WIN32 HResult on Windows. Gated
    /// by OS for the reason <see cref="IsSharingViolation"/> is: one number means different things on
    /// each. The macOS value was measured on a full 3 MB disk image (issue #683); the Windows values
    /// are from the Win32 documentation and are not measured.
    /// </remarks>
    internal static bool IsDiskFull(Exception ex)
    {
        const int ENOSPC = 28;
        const int FACILITY_WIN32 = unchecked((int)0x80070000);
        const int ERROR_HANDLE_DISK_FULL = 39;
        const int ERROR_DISK_FULL = 112;

        if (ex is not IOException io) { return false; }

        if (!OperatingSystem.IsWindows()) { return io.HResult == ENOSPC; }

        return io.HResult is FACILITY_WIN32 + ERROR_DISK_FULL or FACILITY_WIN32 + ERROR_HANDLE_DISK_FULL;
    }

    /// <summary>
    /// The failure to report when the file became longer than its drive allows, or null for every other failure. Most USB
    /// sticks and memory cards are FAT32, which takes no file over 4 GB. A recording of a few hours can be longer as a file.
    /// </summary>
    /// <remarks>
    /// On macOS and Linux .NET raises an <see cref="ArgumentOutOfRangeException"/> for this (measured with a limit on the file
    /// size). Windows calls it a full disk, also when much space is free; that is from its documentation and is not measured.
    /// So the exception alone says nothing. The unfinished file does: a write failed when it was as long as the drive allows.
    /// </remarks>
    /// <param name="staging">The unfinished file, closed and not yet deleted.</param>
    /// <param name="filepath">The file that the user chose.</param>
    /// <param name="stateOf">Gives the format and the free bytes of the drive, and the length of the unfinished file. A test gives its own.</param>
    internal static FileTooLongForDriveException? TooLongForDrive(
        Exception ex, string staging, string filepath, Func<string, (string Format, long FreeBytes, long Length)>? stateOf = null)
    {
        const long longestFile = (1L << 32) - 1;
        const long longestWrite = 64L << 20; // longer than each write of an export, so the failed one began this near to the limit
        const int ERROR_FILE_TOO_LARGE = unchecked((int)0x800700DF);
        var isFull = IsDiskFull(ex);
        if (!isFull && ex is not ArgumentOutOfRangeException && !(OperatingSystem.IsWindows() && ex.HResult == ERROR_FILE_TOO_LARGE)) { return null; }

        try
        {
            var (format, free, length) = (stateOf ?? StateOf)(staging);
            if (format.ToUpperInvariant() is not ("FAT" or "FAT32" or "VFAT" or "MSDOS")
                || length < longestFile - longestWrite
                || (isFull && free < longestWrite)) { return null; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        return new FileTooLongForDriveException(
            $"Could not write '{Path.GetFileName(filepath)}' — this drive takes no file over 4 GB, because its format is FAT32. "
            + "Choose another drive, or export averages to make the file smaller.", ex);
    }

    private static (string Format, long FreeBytes, long Length) StateOf(string staging)
    {
        var drive = new DriveInfo(Path.GetDirectoryName(Path.GetFullPath(staging))!);
        return (drive.DriveFormat, drive.AvailableFreeSpace, new FileInfo(staging).Length);
    }

    /// <summary>
    /// Turns a file-access failure into a message that tells the user what to do about it.
    /// </summary>
    /// <param name="ex">The failure to describe.</param>
    /// <param name="filepath">The destination that could not be written.</param>
    /// <param name="fallbackName">
    /// What to call the file when <paramref name="filepath"/> is blank, phrased to drop into
    /// "Could not write {name}". Each caller names its own artefact so the message never says
    /// "export file" about a graph image.
    /// </param>
    internal static string Describe(Exception ex, string filepath, string fallbackName)
    {
        var name = string.IsNullOrWhiteSpace(filepath) ? fallbackName : $"'{Path.GetFileName(filepath)}'";

        return ex switch
        {
            UnauthorizedAccessException =>
                $"Could not write {name} — access was denied. Choose a different folder, or check that the file is not read-only.",
            DirectoryNotFoundException =>
                $"Could not write {name} — that folder no longer exists. Choose a different location and try again.",
            PathTooLongException =>
                $"Could not write {name} — its name or its folder path is too long. Choose a folder with a shorter path.",
            IOException io when IsInvalidName(io) =>
                $"Could not write {name} — Windows rejected the file or folder name. Choose another name and try again.",
            IOException io when IsSharingViolation(io) =>
                $"Could not write {name} — it is open in another program. Close it and try again.",
            _ when IsDiskFull(ex) =>
                $"Could not write {name} — the disk is full. Make space on the disk, or choose a different location.",
            _ =>
                FailureText.WithDetails(
                    $"Could not write {name}. Choose a different location and try again.", ex.Message),
        };
    }

    // ERROR_INVALID_NAME may also come from the destination after the dialog has validated it.
    private static bool IsInvalidName(IOException ex) =>
        OperatingSystem.IsWindows() && ex.HResult == unchecked((int)0x8007007B);

    /// <summary>
    /// True when Windows refused the handle because someone else already holds the file
    /// (ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION) — the "it's still open in Excel" case, as
    /// opposed to a full disk or an I/O error, which deserve a different message.
    /// </summary>
    /// <remarks>
    /// Gated to Windows on purpose. .NET on macOS also raises file exceptions carrying FACILITY_WIN32
    /// HResults built from the Unix errno (a missing directory measured as 0x80070003 there), so the
    /// low word is an errno, not a Win32 status code, and 32/33 would mean something else entirely.
    /// The genuine "held by another program" case on macOS arrives as an <see cref="IOException"/>
    /// with no facility at all, and is caught by the export path's pre-flight probe rather than by
    /// this check.
    /// </remarks>
    private static bool IsSharingViolation(IOException ex)
    {
        const int FACILITY_WIN32 = unchecked((int)0x80070000);
        const int ERROR_SHARING_VIOLATION = 32;
        const int ERROR_LOCK_VIOLATION = 33;

        if (!OperatingSystem.IsWindows()) { return false; }

        if ((ex.HResult & unchecked((int)0xFFFF0000)) != FACILITY_WIN32) { return false; }

        var win32Error = ex.HResult & 0xFFFF;
        return win32Error is ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION;
    }
}
