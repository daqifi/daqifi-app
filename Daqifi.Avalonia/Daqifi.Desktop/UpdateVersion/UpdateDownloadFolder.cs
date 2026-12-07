namespace Daqifi.Desktop.UpdateVersion;

/// <summary>
/// The folder where Velopack keeps update downloads and a copy of <c>Update.exe</c> when this user
/// cannot write the install folder: <c>%LOCALAPPDATA%\&lt;app ID&gt;</c>, for an install for all
/// users (#747). Velopack makes the folder at every start and never removes it, and the uninstall
/// does not know about it, so about 83 MB stayed after an uninstall that followed an update.
/// </summary>
/// <remarks>
/// The same path is the install folder of an install for one user. This class never touches that
/// folder: <see cref="Find"/> returns <c>null</c> for it.
/// </remarks>
public static class UpdateDownloadFolder
{
    private const string PACKAGES = "packages";
    private const string UPDATER = "Update.exe";

    // Velopack holds this file open without sharing while it downloads or installs an update.
    private const string VELOPACK_LOCK = ".velopack_lock";

    // Velopack's staged-rollout identity. A new one could move this user to another rollout group,
    // so it stays, and with it the (otherwise empty) packages folder.
    private const string ROLLOUT_ID = ".betaId";

    /// <summary>
    /// The download folder of the install at <paramref name="installRoot"/>, or <c>null</c> when
    /// there is none to remove: a value is missing, or the folder is an install folder.
    /// </summary>
    /// <param name="localAppData">This user's <c>%LOCALAPPDATA%</c>.</param>
    /// <param name="appId">The Velopack pack ID, the name of the folder.</param>
    /// <param name="installRoot">The folder of the running install, which holds <c>current</c>.</param>
    public static string? Find(string? localAppData, string? appId, string? installRoot)
    {
        if (string.IsNullOrEmpty(localAppData) || string.IsNullOrEmpty(appId) || string.IsNullOrEmpty(installRoot)) { return null; }

        // The ID is a folder name. Anything else must not lead the delete somewhere else.
        if (Path.GetFileName(appId) != appId || appId is "." or "..") { return null; }

        var folder = Path.GetFullPath(Path.Combine(localAppData, appId));
        var root = Path.GetFullPath(installRoot);

        // An install for this user only: the folder is the install.
        if (IsSameOrUnder(folder, root) || IsSameOrUnder(root, folder)) { return null; }

        // The install for this user only of another copy, next to an install for all users.
        if (Directory.Exists(Path.Combine(folder, "current"))) { return null; }

        return folder;
    }

    /// <summary>
    /// Deletes the downloads and <c>Update.exe</c> in <paramref name="folder"/>, then each folder
    /// that is empty. Keeps <c>packages\.betaId</c>. Does nothing while another copy downloads or
    /// installs an update, or when <paramref name="updateWaiting"/> says that a download waits to
    /// be installed. Velopack makes the folder again when it needs it, and a download puts a new
    /// <c>Update.exe</c> in it. Can wait up to 750 ms for <c>Update.exe</c>, so call it off the UI thread.
    /// </summary>
    /// <param name="folder">A folder from <see cref="Find"/>.</param>
    /// <param name="updateWaiting">Read while this holds Velopack's lock, so no download can end between the check and the delete.</param>
    public static void Remove(string folder, Func<bool> updateWaiting)
    {
        if (!Directory.Exists(folder)) { return; }

        var packages = Path.Combine(folder, PACKAGES);
        var lockPath = Path.Combine(packages, VELOPACK_LOCK);
        var rolloutId = Path.Combine(packages, ROLLOUT_ID);
        FileStream held;
        try
        {
            Directory.CreateDirectory(packages);
            held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception)
        {
            // Another copy downloads or installs an update now.
            return;
        }

        using (held)
        {
            if (updateWaiting()) { return; }

            foreach (var file in Directory.EnumerateFiles(packages, "*", SearchOption.AllDirectories))
            {
                if (!string.Equals(file, lockPath, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(file, rolloutId, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(file);
                }
            }

            DeleteUpdater(Path.Combine(folder, UPDATER));
        }

        // Deepest first; a folder that is not empty stays.
        foreach (var directory in Directory.EnumerateDirectories(packages, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length)
                     .Append(packages)
                     .Append(folder))
        {
            try
            {
                Directory.Delete(directory);
            }
            catch (Exception)
            {
                // Not empty, or in use.
            }
        }
    }

    // Right after an update, the updater that started this copy can still be running from this
    // file for a moment, so it gets a few tries.
    private static void DeleteUpdater(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception) when (attempt < 4)
            {
                Thread.Sleep(250);
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception)
        {
            // In use: the next start tries again.
        }
    }

    private static bool IsSameOrUnder(string path, string folder)
    {
        var withSeparator = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        return string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase)
               || path.StartsWith(withSeparator, StringComparison.OrdinalIgnoreCase);
    }
}
