using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The phone migrates its database on a pool thread, after the first frame is on its way (#844).
/// The factory it registers must not hand out a context before that migration is done: a pane or
/// a recording that opened the database early would find no tables on a first launch.
/// </summary>
public sealed class MigratedContextFactoryTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "migrated-" + Guid.NewGuid().ToString("N"));

    public MigratedContextFactoryTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task CreateDbContext_WaitsForTheMigration()
    {
        var databasePath = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(databasePath);
        var migration = new TaskCompletionSource();
        var factory = new Daqifi.Desktop.App.MigratedContextFactory(contexts, migration.Task);

        var open = Task.Run(() =>
        {
            using var context = factory.CreateDbContext();
            // Fails with "no such table" if the context came before the migration.
            return context.Sessions.Count();
        });

        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.False(open.IsCompleted, "A context was handed out before the migration finished.");

        DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, databasePath);
        migration.SetResult();

        Assert.Equal(0, await open.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    /// <summary>
    /// The phone holds the migration back until the first frame is drawn. A request that comes
    /// earlier must release it, or the request waits for a frame (or the time limit) as well.
    /// </summary>
    [Fact]
    public async Task CreateDbContext_ReleasesTheHeldMigration_BeforeItWaits()
    {
        var databasePath = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(databasePath);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The migration starts only when it is released, as the app's does.
        var migration = release.Task.ContinueWith(
            _ => DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, databasePath),
            TaskScheduler.Default);
        var factory = new Daqifi.Desktop.App.MigratedContextFactory(
            contexts, migration, () => release.TrySetResult());

        var open = Task.Run(() =>
        {
            using var context = factory.CreateDbContext();
            return context.Sessions.Count();
        });

        Assert.Equal(0, await open.WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
