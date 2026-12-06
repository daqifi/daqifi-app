using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// A failed migration restores its backup over the live database. A second DAQiFi window that wrote
/// samples to the same database after the backup lost them, and nothing told the user (#740).
/// </summary>
/// <remarks>
/// Two parts. (1) Every desktop window holds a shared lock on the migration lock file while it runs
/// (<see cref="DatabaseMigrator.HoldDatabaseInUse"/>), and a migration needs that file exclusively,
/// so a migration waits while another window of this build runs. (2) A build from before #740 holds
/// no lock, so a failed migration does not roll back if another DAQiFi process ran during it.
/// <para>
/// "Another window" is a second <see cref="FileStream"/> on the lock file in this process. The OS
/// treats it as it treats a second process: each open file has its own lock (a share mode on
/// Windows, a <c>flock</c> on macOS and Linux).
/// </para>
/// </remarks>
public sealed class MigrationWhileAnotherWindowWritesTests : IDisposable
{
    private const int SessionId = 1;
    private const int SamplesInTheBackup = 75;

    // Each wait for a migration that must finish. Far above the 1-2 s it takes; it only stops a
    // regression (a migration that waits for ever) from hanging the test run.
    private static readonly TimeSpan MustFinishWithin = TimeSpan.FromSeconds(60);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "migration-other-window-" + Guid.NewGuid().ToString("N"));

    private long _nextTick = DateTime.UtcNow.Ticks;

    public MigrationWhileAnotherWindowWritesTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    private string OtherDataDirectoryDatabasePath => Path.Combine(_directory, "other", "DAQiFiDatabase.db");

    public void Dispose()
    {
        DatabaseMigrator.ReleaseDatabaseInUse(DatabasePath);
        DatabaseMigrator.ReleaseDatabaseInUse(OtherDataDirectoryDatabasePath);
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>
    /// The defect as the issue reports it: an older DAQiFi window (no lock file) commits a sample
    /// after the backup, then the migration fails. The rollback must not delete that sample.
    /// </summary>
    [Fact]
    public void A_failed_migration_keeps_a_sample_that_an_older_window_wrote_after_the_backup()
    {
        StartUpWithSamples();
        var migration = new WriteThenFailContexts(this);

        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(
            migration, DatabasePath, otherDesktopAppIsRunning: () => true));

        Assert.True(migration.Wrote);
        Assert.Equal(SamplesInTheBackup + 1, SampleCount());
        Assert.True(File.Exists(DatabasePath + ".migration-backup"), "The backup must stay for manual recovery.");
    }

    /// <summary>
    /// The older window wrote and then closed before the migration failed. It ran when the backup
    /// was made, so the rollback must not occur either.
    /// </summary>
    [Fact]
    public void A_failed_migration_keeps_the_sample_when_the_older_window_closed_before_the_failure()
    {
        StartUpWithSamples();
        var migration = new WriteThenFailContexts(this);
        var otherAppRuns = true;

        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(
            migration,
            DatabasePath,
            otherDesktopAppIsRunning: () =>
            {
                var runs = otherAppRuns;
                otherAppRuns = false;
                return runs;
            }));

        Assert.True(migration.Wrote);
        Assert.Equal(SamplesInTheBackup + 1, SampleCount());
    }

    /// <summary>
    /// The rollback itself must still work when no other DAQiFi window is open. Here the write
    /// stands for a part of the failed migration, so it must go.
    /// </summary>
    [Fact]
    public void A_failed_migration_still_rolls_back_when_no_other_window_is_open()
    {
        StartUpWithSamples();
        var migration = new WriteThenFailContexts(this);

        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(
            migration, DatabasePath, otherDesktopAppIsRunning: () => false));

        Assert.True(migration.Wrote);
        Assert.Equal(SamplesInTheBackup, SampleCount());
    }

    /// <summary>
    /// A window of this build holds the database in use. Another window's migration waits, tells
    /// its caller, and stops at the limit before it makes a backup or migrates anything.
    /// </summary>
    [Fact]
    public async Task A_window_that_uses_the_database_stops_a_migration_before_its_backup()
    {
        StartUpWithSamples();
        using var otherWindow = HoldInUseAsAnotherWindow(DatabasePath);
        var migration = new WriteThenFailContexts(this);
        var waitingCalls = 0;

        var migrate = Task.Run(() => DatabaseMigrator.ApplyMigrations(
            migration,
            DatabasePath,
            waitingForOtherProcess: () => Interlocked.Increment(ref waitingCalls),
            otherProcessWaitLimit: TimeSpan.FromSeconds(1),
            otherDesktopAppIsRunning: () => false));

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => migrate.WaitAsync(MustFinishWithin));
        Assert.Contains("Close the other DAQiFi window", timeout.Message);
        Assert.Equal(1, waitingCalls);
        Assert.False(migration.Wrote);
        Assert.False(File.Exists(DatabasePath + ".migration-backup"));
        Assert.Equal(SamplesInTheBackup, SampleCount());
    }

    /// <summary>The other window closes while the migration waits: the migration goes on.</summary>
    [Fact]
    public async Task The_migration_goes_on_when_the_other_window_closes()
    {
        StartUpWithSamples();
        var otherWindow = HoldInUseAsAnotherWindow(DatabasePath);

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            TestDatabase.Contexts(DatabasePath),
            DatabasePath,
            waitingForOtherProcess: otherWindow.Dispose,
            otherProcessWaitLimit: MustFinishWithin,
            otherDesktopAppIsRunning: () => false)).WaitAsync(MustFinishWithin);

        Assert.Equal(SamplesInTheBackup, SampleCount());
    }

    /// <summary>
    /// The lock that the app takes is shared: a second window gets it too, and a migration in a
    /// third process (an exclusive open, as <c>ApplyMigrations</c> does it) cannot.
    /// </summary>
    [Fact]
    public void Two_windows_can_hold_one_database_in_use_and_a_migration_then_cannot_lock_it()
    {
        using var otherWindow = HoldInUseAsAnotherWindow(DatabasePath);

        Assert.True(DatabaseMigrator.HoldDatabaseInUse(DatabasePath));

        otherWindow.Dispose();
        Assert.Throws<IOException>(() => MigrateAsAnotherProcess(DatabasePath).Dispose());
    }

    /// <summary>A released hold (the OS releases it when the process ends) blocks nothing.</summary>
    [Fact]
    public void A_released_hold_does_not_block_the_next_migration()
    {
        Assert.True(DatabaseMigrator.HoldDatabaseInUse(DatabasePath));
        Assert.True(DatabaseMigrator.ReleaseDatabaseInUse(DatabasePath));

        MigrateAsAnotherProcess(DatabasePath).Dispose();
    }

    /// <summary>
    /// The hold does not wait: while another process migrates, the app starts without it, and the
    /// rollback check for running DAQiFi processes covers it.
    /// </summary>
    [Fact]
    public void The_hold_does_not_wait_while_another_process_migrates()
    {
        using var migrating = MigrateAsAnotherProcess(DatabasePath);

        Assert.False(DatabaseMigrator.HoldDatabaseInUse(DatabasePath));
    }

    /// <summary>
    /// Two windows on different data directories (<c>DAQIFI_DATA_DIR</c>) lock different files, so
    /// neither waits for the other.
    /// </summary>
    [Fact]
    public async Task A_window_on_another_data_directory_does_not_stop_the_migration()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OtherDataDirectoryDatabasePath)!);
        using var otherWindow = HoldInUseAsAnotherWindow(OtherDataDirectoryDatabasePath);
        Assert.True(DatabaseMigrator.HoldDatabaseInUse(OtherDataDirectoryDatabasePath));

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            TestDatabase.Contexts(DatabasePath),
            DatabasePath,
            otherProcessWaitLimit: TimeSpan.FromSeconds(1),
            otherDesktopAppIsRunning: () => false)).WaitAsync(MustFinishWithin);

        Assert.True(DatabaseMigrator.HoldDatabaseInUse(DatabasePath));
    }

    /// <summary>Delete All Sessions changes nothing while another window uses the database.</summary>
    [Fact]
    public void Delete_all_sessions_changes_nothing_while_another_window_uses_the_database()
    {
        StartUpWithSamples();
        Assert.True(DatabaseMigrator.HoldDatabaseInUse(DatabasePath));
        var otherWindow = HoldInUseAsAnotherWindow(DatabasePath);

        var refused = Assert.Throws<DatabaseReplacementException>(
            () => DatabaseMigrator.ReplaceWithEmptyDatabase(TestDatabase.Contexts(DatabasePath), DatabasePath));

        Assert.Null(refused.RelocatedDatabasePath);
        Assert.Equal(SamplesInTheBackup, SampleCount());

        // This window holds the database in use again after the refusal.
        otherWindow.Dispose();
        Assert.Throws<IOException>(() => MigrateAsAnotherProcess(DatabasePath).Dispose());
    }

    /// <summary>
    /// The window's own hold does not block its own Delete All Sessions, and the window holds the
    /// database in use again after it.
    /// </summary>
    [Fact]
    public void Delete_all_sessions_in_the_only_window_works_and_the_window_holds_the_database_again()
    {
        StartUpWithSamples();
        Assert.True(DatabaseMigrator.HoldDatabaseInUse(DatabasePath));

        DatabaseMigrator.ReplaceWithEmptyDatabase(TestDatabase.Contexts(DatabasePath), DatabasePath);

        Assert.Equal(0, SampleCount());
        Assert.Throws<IOException>(() => MigrateAsAnotherProcess(DatabasePath).Dispose());
    }

    /// <summary>The desktop startup sequence, then one session with the samples the backup gets.</summary>
    private void StartUpWithSamples()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        DatabaseMigrator.ApplyMigrations(contexts, DatabasePath, otherDesktopAppIsRunning: () => false);
        DatabaseMigrator.EnableWriteAheadLog(DatabasePath);

        using var context = contexts.CreateDbContext();
        context.Sessions.Add(new LoggingSession { ID = SessionId, Name = "Logging", SessionStart = DateTime.UtcNow });
        context.Samples.AddRange(Enumerable.Range(0, SamplesInTheBackup).Select(i => Sample(i)));
        context.SaveChanges();
    }

    private void WriteOneSample()
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        context.Samples.Add(Sample(SamplesInTheBackup));
        context.SaveChanges();
    }

    private int SampleCount()
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return context.Samples.Count();
    }

    private DataSample Sample(double value) => new()
    {
        LoggingSessionID = SessionId,
        Value = value,
        TimestampTicks = Interlocked.Increment(ref _nextTick),
        DeviceName = "Test Device",
        ChannelName = "AI0",
        DeviceSerialNo = "SN0001",
        Color = "#FF2196F3"
    };

    /// <summary>The shared lock that a running window of this build holds, from another process.</summary>
    private static FileStream HoldInUseAsAnotherWindow(string databasePath) => new(
        DatabaseMigrator.MigrationFileLockPath(databasePath), FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite);

    /// <summary>The exclusive lock that a migration holds, from another process.</summary>
    private static FileStream MigrateAsAnotherProcess(string databasePath) => new(
        DatabaseMigrator.MigrationFileLockPath(databasePath), FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);

    /// <summary>
    /// A migration that fails after the backup. Before it fails, one sample is committed: by another
    /// window, or as the part of the migration that a rollback must undo, as the test says.
    /// </summary>
    private sealed class WriteThenFailContexts(MigrationWhileAnotherWindowWritesTests test) : IDbContextFactory<LoggingContext>
    {
        public bool Wrote { get; private set; }

        public LoggingContext CreateDbContext()
        {
            test.WriteOneSample();
            Wrote = true;
            throw new IOException("The migration failed.");
        }
    }
}
