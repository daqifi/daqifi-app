using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Platform hook that opens the system share sheet for a file (#1019): Android
/// <c>ACTION_SEND</c> through a <c>FileProvider</c>, iOS <c>UIActivityViewController</c>.
/// </summary>
/// <remarks>
/// Avalonia 12 has no share API: <c>TopLevel.Launcher</c> opens a file or a URI in another app,
/// and the storage provider only saves to a picked place. So each phone head registers its own
/// implementation on <see cref="FileSharer.Current"/>. Desktop registers none, and the phone
/// Logged Data pane then shows no Share button.
/// </remarks>
public interface IFileSharer
{
    /// <summary>
    /// The folder that the files to share go under, one folder per share. The platform can give
    /// other apps read access to the files under it (the Android <c>FileProvider</c> paths name
    /// it), and the OS can clear it.
    /// </summary>
    string ShareDirectory { get; }

    /// <summary>
    /// Opens the share sheet for <paramref name="path"/> and returns when the sheet is on screen,
    /// not when the user has picked a target.
    /// </summary>
    /// <param name="path">A file under <see cref="ShareDirectory"/>.</param>
    /// <param name="mimeType">The file's MIME type, for example <c>text/csv</c>.</param>
    /// <param name="anchor">Where the user tapped, in the coordinates of the app's top-level view,
    /// or null. An iPad shows the sheet as a popover, which must point at something; with no
    /// anchor it shows in the centre of the screen.</param>
    Task ShareAsync(string path, string mimeType, Rect? anchor);

    /// <summary>
    /// True when <see cref="Open"/> can open a file in another app. iOS cannot: there the share sheet does that, and
    /// it saves the file too.
    /// </summary>
    bool CanOpen => false;

    /// <summary>
    /// Gives <paramref name="path"/> to an app for its type. False when the phone has none. True does not say that
    /// the app shows the file: some phones come with an app that only asks the user to update it.
    /// </summary>
    bool Open(string path, string mimeType) => false;
}

/// <summary>
/// Static registration point: a phone head calls <see cref="Register"/> at startup, before it
/// builds the views, because the Share button's visibility is read once when the view binds.
/// </summary>
public static class FileSharer
{
    public static IFileSharer? Current { get; private set; }

    /// <summary>
    /// How long a shared file stays. The share sheet returns before the receiving app reads the
    /// file, and an app can read it late (an upload that waits for the network). An hour is long
    /// for that, and short enough that large CSVs do not fill the cache.
    /// </summary>
    public static readonly TimeSpan ShareLifetime = TimeSpan.FromHours(1);

    /// <summary>
    /// Sets <see cref="Current"/> and deletes the expired shares that earlier runs left, off the
    /// calling thread. Every share also does this before it writes its own file.
    /// </summary>
    public static void Register(IFileSharer sharer)
    {
        Current = sharer;
        _ = Task.Run(() => DeleteExpiredShares(sharer.ShareDirectory, DateTime.UtcNow));
    }

    /// <summary>
    /// Another app gets the file now, so its hour begins now: the file can have waited for the user's choice. It also
    /// goes when its time is over and the app still runs, because a day of recording can be over 1 GB.
    /// </summary>
    /// <param name="path">A file in the folder of its own share.</param>
    public static void BeginLifetime(string path)
    {
        var share = Path.GetDirectoryName(path)!;
        try { Directory.SetLastWriteTimeUtc(share, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The hand-over tells of a file that is gone. */ }
        _ = Task.Run(async () =>
        {
            await Task.Delay(ShareLifetime + TimeSpan.FromMinutes(1));
            DeleteExpiredShares(Path.GetDirectoryName(share)!, DateTime.UtcNow);
        });
    }

    /// <summary>
    /// Deletes each share in <paramref name="shareRoot"/> (a folder per share) that was last written
    /// more than <see cref="ShareLifetime"/> before <paramref name="nowUtc"/>. A newer share stays,
    /// because its receiver can still be reading it. A share that cannot be deleted is left; it
    /// costs cache space only, and the OS can clear the cache.
    /// </summary>
    /// <returns>True when every expired share is gone.</returns>
    public static bool DeleteExpiredShares(string shareRoot, DateTime nowUtc)
    {
        try
        {
            if (!Directory.Exists(shareRoot)) { return true; }

            var allGone = true;
            foreach (var entry in new DirectoryInfo(shareRoot).EnumerateFileSystemInfos())
            {
                if (nowUtc - entry.LastWriteTimeUtc <= ShareLifetime) { continue; }
                try
                {
                    if (entry is DirectoryInfo folder) { folder.Delete(recursive: true); }
                    else { entry.Delete(); }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    allGone = false;
                }
            }

            return allGone;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
