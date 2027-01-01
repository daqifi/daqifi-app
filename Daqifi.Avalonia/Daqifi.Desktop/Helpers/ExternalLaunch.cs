using System.Diagnostics;
using System.Runtime.CompilerServices;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;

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

    /// <summary>
    /// Opens <paramref name="uri"/> with its default program, normally the browser, and returns
    /// whether it did. Call <see cref="WebLink.OpenAsync"/> for a link: it also tells the user.
    /// </summary>
    /// <remarks>
    /// Windows gives an error itself. macOS and Linux start a small program (<c>open</c>,
    /// <c>xdg-open</c>) that ends with an error code when there is no browser. On Linux it can also stay
    /// open as long as the browser does, so the wait is short, and no end is not a failure.
    /// </remarks>
    internal static async Task<bool> OpenUriAsync(string uri)
    {
        using var opener = Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        return OperatingSystem.IsWindows() || opener is null || await EndedWellAsync(opener, TimeSpan.FromSeconds(3));
    }

    /// <summary>
    /// Opens the file <paramref name="path"/> with the program that the system has for its type, and returns whether
    /// it did. A failure is logged, not thrown: a computer can have no program for a type.
    /// </summary>
    public static async Task<bool> OpenFileAsync(string path)
    {
        try
        {
            return await OpenUriAsync(path);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"No program opened '{path}'.");
            return false;
        }
    }

    /// <summary>False when <paramref name="process"/> ends with an error code in <paramref name="wait"/>.</summary>
    internal static async Task<bool> EndedWellAsync(Process process, TimeSpan wait)
    {
        using var timeout = new CancellationTokenSource(wait);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    /// <summary>
    /// Shows <paramref name="path"/> in the host's file manager: a folder itself, or a file selected
    /// in its folder. When the file is gone, its folder. A failure is logged, not thrown.
    /// </summary>
    public static void ShowInFileManager(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) { return; }

            if (Directory.Exists(path))
            {
                RevealInFileManager(path, selectTarget: false);
            }
            else if (File.Exists(path))
            {
                RevealInFileManager(path, selectTarget: true);
            }
            else
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    RevealInFileManager(directory, selectTarget: false);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not open export location '{path}'.");
        }
    }

    /// <summary>
    /// Shows <paramref name="path"/> in the host's file manager. Upstream hard-codes
    /// <c>explorer.exe</c>, which is inert on the non-Windows desktops this port exists to serve,
    /// so the launcher is chosen per OS: Explorer on Windows, Finder (<c>open</c>) on macOS, and
    /// the desktop-portal handler (<c>xdg-open</c>) on Linux.
    /// </summary>
    /// <param name="path">Absolute path to a file or a directory.</param>
    /// <param name="selectTarget">When true, <paramref name="path"/> is a file that should be
    /// revealed inside its folder rather than opened. <c>xdg-open</c> has no reveal verb, so on
    /// Linux this degrades to opening the containing folder.</param>
    private static void RevealInFileManager(string path, bool selectTarget)
    {
        if (OperatingSystem.IsWindows())
        {
            // Explorer's /select takes one comma-joined argument and rejects the escaping
            // ArgumentList would apply, so this one keeps the raw argument string.
            var arguments = selectTarget ? $"/select,\"{path}\"" : $"\"{path}\"";
            Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true })?.Dispose();
            return;
        }

        var startInfo = new ProcessStartInfo { UseShellExecute = false };

        if (OperatingSystem.IsMacOS())
        {
            // Absolute path on purpose: a .app launched from Finder inherits a minimal PATH, and
            // /usr/bin/open is a fixed location on macOS. "-R" is Finder's reveal-and-select verb,
            // the direct analogue of Explorer's "/select,".
            startInfo.FileName = "/usr/bin/open";
            if (selectTarget) { startInfo.ArgumentList.Add("-R"); }
            startInfo.ArgumentList.Add(path);
        }
        else
        {
            // Resolved from PATH: xdg-open's location varies by distribution.
            startInfo.FileName = "xdg-open";
            startInfo.ArgumentList.Add(selectTarget ? Path.GetDirectoryName(path) ?? path : path);
        }

        Start(startInfo)?.Dispose();
    }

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
