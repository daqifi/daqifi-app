using System.Diagnostics;
using System.Runtime.CompilerServices;
using Daqifi.Desktop.Common;

namespace Daqifi.Desktop.Helpers;

/// <summary>
/// Starts programs outside DAQiFi (the browser, the file manager) with a working directory outside
/// the install folder (#1165). A process keeps its working directory open. Windows cannot move a
/// folder that is open like this, so a browser that Help started from
/// <c>%LOCALAPPDATA%\Daqifi.App\current</c> stopped every update until the user closed the browser.
/// </summary>
public static class ExternalLaunch
{
    /// <summary>
    /// The working directory for a program that DAQiFi starts: the user's profile folder, which no
    /// install, update or uninstall moves. The temporary folder when the profile folder is not there.
    /// </summary>
    public static string NeutralDirectory
    {
        get
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Directory.Exists(profile) ? profile : Path.GetTempPath();
        }
    }

    /// <summary>
    /// Starts <paramref name="startInfo"/> in <see cref="NeutralDirectory"/>, whatever its
    /// <see cref="ProcessStartInfo.WorkingDirectory"/> was.
    /// </summary>
    /// <returns>The started process, or <c>null</c> when the shell gave the start to a running one.</returns>
    public static Process? Start(ProcessStartInfo startInfo)
    {
        startInfo.WorkingDirectory = NeutralDirectory;
        return Process.Start(startInfo);
    }

    /// <summary>Opens <paramref name="uri"/> with its default program, normally the browser.</summary>
    public static void OpenUri(string uri) =>
        Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();

    /// <summary>
    /// Changes this process's working directory to <see cref="NeutralDirectory"/> when it is in
    /// <paramref name="installRoot"/>; see <see cref="WorkingDirectoryOutside"/>. First it resolves
    /// the paths that a relative <c>DAQIFI_DATA_DIR</c> or <c>DAQIFI_TEST_EXPORT_PATH</c> names,
    /// against the folder the app started in, so that an override keeps its meaning.
    /// </summary>
    /// <param name="installRoot">The folder that an update or an uninstall moves or deletes, or <c>null</c> when it is not known.</param>
    public static void LeaveInstallFolder(string? installRoot)
    {
        // Runs every AppDataPaths initializer now. A read of one property could be optimised away.
        RuntimeHelpers.RunClassConstructor(typeof(AppDataPaths).TypeHandle);

        if (WorkingDirectoryOutside(Environment.CurrentDirectory, installRoot) is { } outside)
        {
            Environment.CurrentDirectory = outside;
        }
    }

    /// <summary>
    /// The directory this process must change to at start, or <c>null</c> when
    /// <paramref name="currentDirectory"/> is already outside <paramref name="installRoot"/>. Every
    /// program that this process or a library starts without its own working directory (a link in a
    /// <c>HyperlinkButton</c>, for example) gets this process's working directory. The Start menu
    /// shortcut starts DAQiFi in the install folder.
    /// </summary>
    /// <param name="currentDirectory">This process's working directory.</param>
    /// <param name="installRoot">The folder that an update or an uninstall moves or deletes, or <c>null</c> when it is not known.</param>
    public static string? WorkingDirectoryOutside(string currentDirectory, string? installRoot)
    {
        if (string.IsNullOrEmpty(installRoot)) { return null; }

        // Windows paths are case-insensitive. The separator stops "Daqifi.App2" matching "Daqifi.App".
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot)) + Path.DirectorySeparatorChar;
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentDirectory)) + Path.DirectorySeparatorChar;
        return current.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? NeutralDirectory : null;
    }
}
