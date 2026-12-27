using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// Whether a stopped session still has samples that are not in the database. An export reads the
/// database, so its file would miss them.
/// </summary>
internal static class SessionSaveState
{
    /// <summary>
    /// True while the writer of this process holds samples and nothing confirms that <paramref name="session"/> has
    /// all of its own. The stored <see cref="LoggingSession.SampleCount"/> is that confirmation: the
    /// save writes it after the last sample. So a session that was saved before stays free to export
    /// while another one records. The session that records now is not a stopped one, and reads false.
    /// </summary>
    internal static bool IsStillSaving(LoggingSession session) =>
        session.SampleCount is null
        && App.ServiceProvider is not null // LoggingManager needs the app host, and without it nothing records
        && LoggingManager.Instance is { HasUnsavedSamples: true } manager
        && !(manager.IsRecording && manager.Session?.ID == session.ID);

    /// <summary>
    /// True while another window can still save samples of <paramref name="session"/>, by the rule that
    /// refuses to delete it (<see cref="SessionNotFinishedException"/>): it has no stored count, and
    /// another window is open. This process cannot see what the writer of that window holds. Read the
    /// session first, and ask this second. A phone has one window, so its export does not ask.
    /// </summary>
    internal static bool AnotherWindowCanSave(LoggingSession session, string databasePath) =>
        session.SampleCount is null && DatabaseMigrator.AnotherWindowCanWrite(databasePath);
}
