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

    // The lone relaunch: no other DAQiFi desktop process. Explicit, so that a DAQiFi app that runs on
    // the test machine does not change the result.
    private static readonly Func<bool> NoOtherApp = () => false;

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

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            contexts, DatabasePath, otherDesktopAppIsRunning: NoOtherApp)).WaitAsync(MustFinishWithin);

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
            otherProcessWaitLimit: MustFinishWithin,
            otherDesktopAppIsRunning: NoOtherApp)).WaitAsync(MustFinishWithin);

        Assert.False(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));
        Assert.Equal(0, LockRowCount());
    }

    /// <summary>
    /// A writer in another process keeps the database busy for longer than the limit, so the row
    /// cannot be deleted. The migration must stop with an error and not go into EF, which would wait
    /// for the row for ever (review of #852).
    /// </summary>
    [Fact]
    public async Task A_lock_row_that_a_busy_database_keeps_stops_the_migration_before_it_waits_for_ever()
    {
        var contexts = DatabaseWithAPendingMigrationAndALockRow();
        using var writer = BeginWriting();

        var migrate = Task.Run(() => DatabaseMigrator.ApplyMigrations(
            contexts, DatabasePath, otherProcessWaitLimit: TimeSpan.FromSeconds(1), otherDesktopAppIsRunning: NoOtherApp));

        // 20 s is far above the 1 s limit, and below SQLite's own 30 s default, so it also checks
        // that the limit reaches SQLite's retries.
        await Assert.ThrowsAsync<IOException>(() => migrate.WaitAsync(TimeSpan.FromSeconds(20)));
        writer.Dispose();
        Assert.Equal(1, LockRowCount());
        Assert.True(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));
    }

    /// <summary>The same writer, but it lets go while the deletion still tries again.</summary>
    [Fact]
    public async Task A_lock_row_is_deleted_when_the_busy_writer_lets_go_in_time()
    {
        var contexts = DatabaseWithAPendingMigrationAndALockRow();
        var writer = BeginWriting();

        var migrate = Task.Run(() => DatabaseMigrator.ApplyMigrations(
            contexts, DatabasePath, otherProcessWaitLimit: MustFinishWithin, otherDesktopAppIsRunning: NoOtherApp));
        await Task.Delay(TimeSpan.FromSeconds(1));
        writer.Dispose();
        await migrate.WaitAsync(MustFinishWithin);

        Assert.False(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));
        Assert.Equal(0, LockRowCount());
    }

    /// <summary>
    /// A build from before #849 migrates without the file lock, so a row can be live although no
    /// process holds the file lock (review of #852: an older build paused inside <c>Migrate()</c>).
    /// While another DAQiFi process runs, the row stays, and the wait ends with a message that tells
    /// the user to close the other windows.
    /// </summary>
    [Fact]
    public async Task A_lock_row_stays_while_another_DAQiFi_process_runs_and_the_wait_is_bounded()
    {
        var contexts = DatabaseWithAPendingMigrationAndALockRow();
        var waitingCalls = 0;

        var migrate = Task.Run(() => DatabaseMigrator.ApplyMigrations(
            contexts,
            DatabasePath,
            waitingForOtherProcess: () => Interlocked.Increment(ref waitingCalls),
            otherProcessWaitLimit: TimeSpan.FromSeconds(1),
            otherDesktopAppIsRunning: () => true));

        await Assert.ThrowsAsync<TimeoutException>(() => migrate.WaitAsync(MustFinishWithin));
        Assert.Equal(1, waitingCalls);
        Assert.Equal(1, LockRowCount());
        Assert.True(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));
    }

    /// <summary>The older build's migration ends and deletes its own row: this one goes on.</summary>
    [Fact]
    public async Task The_migration_goes_on_when_the_other_DAQiFi_process_deletes_its_own_lock_row()
    {
        var contexts = DatabaseWithAPendingMigrationAndALockRow();

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            contexts,
            DatabasePath,
            waitingForOtherProcess: () => Execute("DELETE FROM \"__EFMigrationsLock\";"),
            otherProcessWaitLimit: MustFinishWithin,
            otherDesktopAppIsRunning: () => true)).WaitAsync(MustFinishWithin);

        Assert.False(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));
    }

    /// <summary>The other DAQiFi process ends and leaves its row: the row is stale now and goes.</summary>
    [Fact]
    public async Task A_lock_row_is_deleted_once_no_other_DAQiFi_process_runs()
    {
        var contexts = DatabaseWithAPendingMigrationAndALockRow();
        var otherAppRuns = true;

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            contexts,
            DatabasePath,
            waitingForOtherProcess: () => otherAppRuns = false,
            otherProcessWaitLimit: MustFinishWithin,
            otherDesktopAppIsRunning: () => otherAppRuns)).WaitAsync(MustFinishWithin);

        Assert.False(DatabaseMigrator.PrepareMigration(contexts, DatabasePath));
        Assert.Equal(0, LockRowCount());
    }

    /// <summary>
    /// A lock file that cannot be made for a reason other than another holder (here a name longer
    /// than the file system allows; a full disk is the same case) fails at once with its cause. It
    /// must not say that another DAQiFi window updates the database, and must not wait (review of #852).
    /// </summary>
    [Fact]
    public async Task A_lock_file_that_cannot_be_made_fails_at_once_without_waiting_for_another_window()
    {
        // 250 characters is a valid file name; with ".migrate.lock" the lock file name is not.
        var databasePath = Path.Combine(_directory, new string('d', 247) + ".db");
        var waitingCalls = 0;

        var migrate = Task.Run(() => DatabaseMigrator.ApplyMigrations(
            TestDatabase.Contexts(databasePath),
            databasePath,
            waitingForOtherProcess: () => Interlocked.Increment(ref waitingCalls),
            otherProcessWaitLimit: MustFinishWithin));

        await Assert.ThrowsAnyAsync<IOException>(() => migrate.WaitAsync(MustFinishWithin));
        Assert.Equal(0, waitingCalls);
    }

    /// <summary>
    /// Delete All Sessions migrates a new, empty database, so it holds the same file lock. While a
    /// desktop launch holds it, the deletion does nothing and says so at once (review of #852).
    /// </summary>
    [Fact]
    public void Delete_all_sessions_changes_nothing_while_a_launch_holds_the_file_lock()
    {
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
        Execute("INSERT INTO Sessions (ID, SessionStart, Name, Status) VALUES (1, '2026-01-01 00:00:00', 'Kept', 0);");
        using var launch = HoldTheMigrationFileLock();

        var refused = Assert.Throws<DatabaseReplacementException>(
            () => DatabaseMigrator.ReplaceWithEmptyDatabase(TestDatabase.Contexts(DatabasePath), DatabasePath));

        Assert.Null(refused.RelocatedDatabasePath);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM Sessions;"));
    }

    /// <summary>
    /// The other half: while Delete All Sessions migrates its replacement, it holds the file lock, so
    /// a launch in that time waits and does not delete the replacement's live EF lock row.
    /// </summary>
    [Fact]
    public void Delete_all_sessions_holds_the_file_lock_while_it_migrates_the_replacement()
    {
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
        var contexts = new LockProbingContexts(DatabasePath);

        DatabaseMigrator.ReplaceWithEmptyDatabase(contexts, DatabasePath);

        Assert.True(contexts.Probed);
        Assert.True(contexts.LockWasHeld);
        using var afterwards = HoldTheMigrationFileLock();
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

    private long LockRowCount() => Scalar("SELECT COUNT(*) FROM \"__EFMigrationsLock\";");

    private long Scalar(string sql)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// A writer in another process: an open write transaction, which keeps every other writer out
    /// until it is disposed.
    /// </summary>
    private SqliteConnection BeginWriting()
    {
        var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "BEGIN IMMEDIATE;";
        command.ExecuteNonQuery();
        return connection;
    }

    /// <summary>
    /// The test contexts, which also record whether the migration file lock is held when a context
    /// is made — that is, while the caller migrates.
    /// </summary>
    private sealed class LockProbingContexts(string databasePath) : IDbContextFactory<LoggingContext>
    {
        private readonly IDbContextFactory<LoggingContext> _contexts = TestDatabase.Contexts(databasePath);

        public bool Probed { get; private set; }

        public bool LockWasHeld { get; private set; }

        public LoggingContext CreateDbContext()
        {
            if (!Probed)
            {
                Probed = true;
                try
                {
                    new FileStream(DatabaseMigrator.MigrationFileLockPath(databasePath),
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None).Dispose();
                }
                catch (IOException)
                {
                    LockWasHeld = true;
                }
            }

            return _contexts.CreateDbContext();
        }
    }
}
