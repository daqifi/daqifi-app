namespace Daqifi.Desktop.UpdateVersion;

/// <summary>
/// Velopack's log for this app, <c>%LOCALAPPDATA%\velopack\velopack_&lt;app ID&gt;.log</c>. Velopack's
/// library opens it at every start of the app and never removes it, so it stayed after an
/// uninstall (#948). The uninstall removes it. While the app is installed it stays, because
/// support reads it.
/// </summary>
public static class VelopackLogFile
{
    private const string FOLDER = "velopack";

    /// <summary>
    /// Deletes the log, then the <c>velopack</c> folder if it is empty. Other Velopack apps share
    /// that folder, so a folder with any other file stays. Never throws: an uninstall must not
    /// fail because of a log. Velopack opens the log with <c>FileShare.Delete</c>, so the delete
    /// works while the hook's own logger has the file open.
    /// </summary>
    /// <param name="localAppData">This user's <c>%LOCALAPPDATA%</c>.</param>
    /// <param name="appId">The Velopack pack ID, part of the log's name.</param>
    public static void Remove(string? localAppData, string? appId)
    {
        if (string.IsNullOrEmpty(localAppData) || string.IsNullOrEmpty(appId)) { return; }

        // The ID is part of a file name. Anything else must not lead the delete somewhere else.
        if (Path.GetFileName(appId) != appId) { return; }

        var folder = Path.Combine(localAppData, FOLDER);
        try
        {
            File.Delete(Path.Combine(folder, $"velopack_{appId}.log"));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Velopack log not removed: {ex.Message}");
            return;
        }

        try
        {
            // Not recursive: fails, and keeps the folder, when anything else is in it.
            Directory.Delete(folder);
        }
        catch (Exception)
        {
            // Not empty, or not there.
        }
    }
}
