using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// EF Core takes a lock row at the start of every <c>Migrate()</c>. A process killed while it holds
/// the row leaves it in the file, and every later <c>Migrate()</c> waits for it for ever. On the
/// phone that wait ran on the UI thread at every launch (#844, Sentry DAQIFI-AVALONIA-W).
/// </summary>
public sealed class StaleMigrationLockTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "stale-lock-" + Guid.NewGuid().ToString("N"));

    public StaleMigrationLockTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>The defect itself: with a row left behind, the migration does not finish.</summary>
    [Fact]
    public async Task Migrate_WaitsForALeftBehindLock()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, DatabasePath);
        LeaveLockBehind();

        var migrate = Task.Run(() => DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, DatabasePath));
        try
        {
            // A migration with nothing pending takes milliseconds. EF retries the lock at 0, 1 and 3 s.
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            Assert.False(migrate.IsCompleted, "Migrate() finished although a lock row was left behind.");
        }
        finally
        {
            // Without the row the worker takes the lock at its next retry and finishes, so no thread
            // and no open connection outlive the test and its directory (review of #847).
            DatabaseMigrator.ReleaseStaleMigrationLock(DatabasePath);
            await migrate.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task ReleaseStaleMigrationLock_LetsTheMigrationFinish()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, DatabasePath);
        LeaveLockBehind();

        Assert.True(DatabaseMigrator.ReleaseStaleMigrationLock(DatabasePath));
        var migrate = Task.Run(() => DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, DatabasePath));

        await migrate.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ReleaseStaleMigrationLock_RemovesNothing_WhenNoLockWasLeft()
    {
        DatabaseMigrator.MigrateWithCorruptionRecovery(TestDatabase.Contexts(DatabasePath), DatabasePath);

        Assert.False(DatabaseMigrator.ReleaseStaleMigrationLock(DatabasePath));
    }

    [Fact]
    public void ReleaseStaleMigrationLock_DoesNotCreateTheDatabase()
    {
        Assert.False(DatabaseMigrator.ReleaseStaleMigrationLock(DatabasePath));
        Assert.False(File.Exists(DatabasePath));
    }

    /// <summary>What a process killed inside <c>Migrate()</c> leaves: EF's own lock row.</summary>
    private void LeaveLockBehind()
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO \"__EFMigrationsLock\"(\"Id\", \"Timestamp\") VALUES(1, '2026-12-06 01:20:00+00:00');";
        Assert.Equal(1, command.ExecuteNonQuery());
    }
}
