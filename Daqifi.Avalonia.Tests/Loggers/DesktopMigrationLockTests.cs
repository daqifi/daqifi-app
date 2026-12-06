using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The desktop stale migration lock (#849). EF Core writes a row to <c>__EFMigrationsLock</c> at
/// the start of <c>Migrate()</c>, and on SQLite nothing expires it. A desktop launch that stopped
/// during a migration left the row, and every later launch waited for it for ever with the
/// "upgrading database" window open. Two desktop instances can open one database, so
/// <see cref="DatabaseMigrator.ApplyMigrations"/> deletes the row only while it holds an OS file
/// lock that every desktop migration holds: a row with no holder is stale, a row with a holder is
/// live.
/// </summary>
/// <remarks>
/// "Another process" is a second <see cref="FileStream"/> with <see cref="FileShare.None"/> in this
/// process. The OS refuses it the same way it refuses a second process: a sharing violation on
/// Windows, a <c>flock</c> conflict on macOS and Linux (each open file has its own <c>flock</c>).
/// </remarks>
public sealed class DesktopMigrationLockTests : IDisposable
{
    // Each wait for a migration that must finish. Far above the 1-2 s it takes; it only stops a
    // regression (a migration that waits for ever) from hanging the test run.
    private static readonly TimeSpan MustFinishWithin = TimeSpan.FromSeconds(60);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "desktop-migration-lock-" + Guid.NewGuid().ToString("N"));

    public DesktopMigrationLockTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task A_lock_row_with_no_holder_is_deleted_and_the_migration_finishes()
    {
        var contexts = DatabaseWithAPendingMigrationAndALockRow();

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(contexts, DatabasePath)).WaitAsync(MustFinishWithin);

        Assert.False(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));
        Assert.Equal(0, LockRowCount());
    }

    [Fact]
    public async Task A_lock_row_while_another_process_holds_the_file_lock_is_kept_and_the_wait_is_bounded()
    {
        var contexts = DatabaseWithAPendingMigrationAndALockRow();
        using var otherProcess = HoldTheMigrationFileLock();
        var waitingCalls = 0;

        var migrate = Task.Run(() => DatabaseMigrator.ApplyMigrations(
            contexts,
            DatabasePath,
            waitingForOtherProcess: () => Interlocked.Increment(ref waitingCalls),
            otherProcessWaitLimit: TimeSpan.FromSeconds(1)));

        await Assert.ThrowsAsync<TimeoutException>(() => migrate.WaitAsync(MustFinishWithin));
        Assert.Equal(1, waitingCalls);
        Assert.Equal(1, LockRowCount());
        Assert.True(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));
    }

    [Fact]
    public async Task The_migration_waits_for_the_other_process_and_then_finishes()
    {
        var contexts = DatabaseWithAPendingMigrationAndALockRow();
        var otherProcess = HoldTheMigrationFileLock();

        // The other process ends while this one waits. A real one deletes its own lock row as it
        // ends; this one does not, so the row is also a check that the waiter deletes it after.
        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            contexts,
            DatabasePath,
            waitingForOtherProcess: otherProcess.Dispose,
            otherProcessWaitLimit: MustFinishWithin)).WaitAsync(MustFinishWithin);

        Assert.False(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));
        Assert.Equal(0, LockRowCount());
    }

    /// <summary>
    /// What a desktop launch that stopped during a migration leaves: a database with a migration
    /// still pending, and EF's lock row.
    /// </summary>
    private IDbContextFactory<LoggingContext> DatabaseWithAPendingMigrationAndALockRow()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        using (var context = contexts.CreateDbContext())
        {
            var all = context.Database.GetMigrations().ToList();
            context.GetInfrastructure().GetRequiredService<IMigrator>().Migrate(all[^2]);
        }

        Assert.True(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));

        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO \"__EFMigrationsLock\"(\"Id\", \"Timestamp\") VALUES(1, '2026-12-05 12:00:00+00:00');";
        Assert.Equal(1, command.ExecuteNonQuery());
        return contexts;
    }

    private FileStream HoldTheMigrationFileLock() => new(
        DatabaseMigrator.MigrationFileLockPath(DatabasePath), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private long LockRowCount()
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM \"__EFMigrationsLock\";";
        return (long)command.ExecuteScalar()!;
    }
}
