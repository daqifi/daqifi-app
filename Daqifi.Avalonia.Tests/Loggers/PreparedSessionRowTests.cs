using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Review of #882 (#871): a recording start from START or REC saves its session row on another
/// thread before the run starts. The first row in a process held the UI thread for approximately
/// 90 ms on the bench board. The start must record into that row, save no second one, and report a
/// row that could not be saved as before.
/// </summary>
public sealed class PreparedSessionRowTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "prepared-" + Guid.NewGuid().ToString("N"));

    public PreparedSessionRowTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    private (IDbContextFactory<LoggingContext> Contexts, LoggingManager Manager) Migrated()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        DatabaseMigrator.ApplyMigrations(contexts, DatabasePath);
        var manager = new LoggingManager(contexts, Path.Combine(_directory, "profiles.xml"))
        {
            CurrentMode = LoggingMode.Stream
        };
        return (contexts, manager);
    }

    private static int SessionRows(IDbContextFactory<LoggingContext> contexts)
    {
        using var context = contexts.CreateDbContext();
        return context.Sessions.Count();
    }

    [Fact]
    public async Task The_start_records_into_the_row_saved_on_another_thread()
    {
        var (contexts, manager) = Migrated();

        await Task.Run(manager.PrepareApplicationSession);
        Assert.Equal(1, SessionRows(contexts));
        using (var context = contexts.CreateDbContext())
        {
            Assert.Equal("Session 1", context.Sessions.Single().Name);
        }

        manager.Active = true;

        Assert.True(manager.IsRecording);
        Assert.Null(manager.SessionStartFailure);
        Assert.Equal(1, SessionRows(contexts));
        Assert.Equal("Session 1", manager.Session.Name);

        // Taken, so nothing is left to discard.
        manager.DiscardPreparedApplicationSession();
        Assert.Equal(1, SessionRows(contexts));
        manager.Active = false;
    }

    [Fact]
    public async Task A_row_no_start_took_is_deleted()
    {
        var (contexts, manager) = Migrated();
        await Task.Run(manager.PrepareApplicationSession);

        // A preview opens no session, so it does not take the row.
        manager.IsPreview = true;
        manager.Active = true;
        Assert.False(manager.IsRecording);
        manager.DiscardPreparedApplicationSession();

        Assert.Equal(0, SessionRows(contexts));
        manager.Active = false;

        // And the next recording start saves a row of its own.
        manager.Active = true;
        Assert.True(manager.IsRecording);
        Assert.Equal(1, SessionRows(contexts));
        manager.Active = false;
    }

    [Fact]
    public async Task A_row_that_could_not_be_saved_on_another_thread_is_reported_by_the_start()
    {
        // A zero-byte file is an empty SQLite database with no Sessions table (#183).
        File.WriteAllBytes(DatabasePath, []);
        var manager = new LoggingManager(TestDatabase.Contexts(DatabasePath), Path.Combine(_directory, "profiles.xml")) { CurrentMode = LoggingMode.Stream };

        await Task.Run(manager.PrepareApplicationSession);
        Assert.Null(manager.SessionStartFailure);

        manager.Active = true;

        // The caller reads this, ends the run and says why (DaqifiViewModel.OpenRun).
        Assert.NotNull(manager.SessionStartFailure);
        manager.Active = false;
    }
}
