using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// Whether a stopped session still has samples that are not in the database. An export reads the
/// database, so its file would miss them.
/// </summary>
internal static class SessionSaveState
{
    /// <summary>
    /// True while the writer holds samples and nothing confirms that <paramref name="session"/> has
    /// all of its own. The stored <see cref="LoggingSession.SampleCount"/> is that confirmation: the
    /// save writes it after the last sample. So a session that was saved before stays free to export
    /// while another one records. The session that records now is not a stopped one, and reads false.
    /// </summary>
    internal static bool IsStillSaving(LoggingSession session) =>
        session.SampleCount is null
        && App.ServiceProvider is not null // LoggingManager needs the app host, and without it nothing records
        && LoggingManager.Instance is { HasUnsavedSamples: true } manager
        && !(manager.IsRecording && manager.Session?.ID == session.ID);
}
