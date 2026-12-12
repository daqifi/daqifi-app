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
    /// The folder a file to share must be in. The platform can give other apps read access to the
    /// files in it (the Android <c>FileProvider</c> paths name it), and the OS can clear it.
    /// </summary>
    string ShareDirectory { get; }

    /// <summary>
    /// Opens the share sheet for <paramref name="path"/> and returns when the sheet is on screen,
    /// not when the user has picked a target.
    /// </summary>
    /// <param name="path">A file in <see cref="ShareDirectory"/>.</param>
    /// <param name="mimeType">The file's MIME type, for example <c>text/csv</c>.</param>
    /// <param name="anchor">Where the user tapped, in the coordinates of the app's top-level view,
    /// or null. An iPad shows the sheet as a popover, which must point at something; with no
    /// anchor it shows in the centre of the screen.</param>
    Task ShareAsync(string path, string mimeType, Rect? anchor);
}

/// <summary>
/// Static registration point: a phone head calls <see cref="Register"/> at startup, before it
/// builds the views, because the Share button's visibility is read once when the view binds.
/// </summary>
public static class FileSharer
{
    public static IFileSharer? Current { get; private set; }

    /// <summary>
    /// Sets <see cref="Current"/> and deletes the files that earlier runs left to share, off the
    /// calling thread. A share also deletes them before it writes its own file
    /// (<see cref="DeleteEarlierFiles"/>), so this only stops a file staying until the next share.
    /// </summary>
    public static void Register(IFileSharer sharer)
    {
        Current = sharer;
        _ = Task.Run(() => DeleteEarlierFiles(sharer.ShareDirectory));
    }

    /// <summary>
    /// Deletes <paramref name="directory"/> and every file in it. A file that cannot be deleted is
    /// left; it costs cache space only, and the OS can clear the cache.
    /// </summary>
    /// <returns>True when the folder is gone.</returns>
    public static bool DeleteEarlierFiles(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) { Directory.Delete(directory, recursive: true); }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
