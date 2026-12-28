using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// A recording that starts while an import begins must not get the ID of the import. One of the two then
/// failed: the recording did not start, and the app said that the database could not be written to.
/// </summary>
public sealed class SessionIdRaceTests : IDisposable
{
    private const int Rounds = 30;

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "session-id-race-" + Guid.NewGuid().ToString("N"));

    public SessionIdRaceTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task Recordings_and_imports_that_begin_together_all_get_a_session()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);
        var manager = new LoggingManager(contexts, Path.Combine(_directory, "profiles.xml"));
        var imports = new ImportedSessionStore(contexts, new RecordingAppLogger());

        for (var round = 0; round < Rounds; round++)
        {
            using var together = new Barrier(2);
            await Task.WhenAll(
                Task.Run(() => { together.SignalAndWait(); manager.PrepareApplicationSession(); }),
                Task.Run(() => { together.SignalAndWait(); imports.Create("SD Import - log", new DateTime(2026, 12, 28)); }));
        }

        using var context = contexts.CreateDbContext();
        Assert.Equal(Rounds, context.Sessions.Count(s => s.Status == SessionStatus.Importing));
        Assert.Equal(2 * Rounds, context.Sessions.Count());
    }
}
