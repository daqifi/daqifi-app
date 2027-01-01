using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// A failed migration restored its backup over the live database. A second DAQiFi window that wrote
/// samples to the same database after the backup lost them, and nothing told the user (#740).
/// </summary>
/// <remarks>
/// Two parts. (1) A failed migration no longer restores over the live database, because nothing can
/// prove that a build from before #740 did not write after the backup. (2) Every desktop window
/// registers on the database (<see cref="DatabaseMigrator.RegisterWindow"/>), and a migration, Delete
/// All Sessions and the corruption quarantine wait for, or refuse because of, another registered
/// window.
/// <para>
/// "Another window" or "another process" is a second <see cref="FileStream"/> in this process. The
/// OS treats it as it treats a second process: each open file has its own lock (a share mode on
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

    // A DAQiFi app that runs on the test machine must not change the result.
    private static readonly Func<bool> NoOtherApp = () => false;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "migration-other-window-" + Guid.NewGuid().ToString("N"));

    private long _nextTick = DateTime.UtcNow.Ticks;

    public MigrationWhileAnotherWindowWritesTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    private string OtherDataDirectoryDatabasePath => Path.Combine(_directory, "other", "DAQiFiDatabase.db");

    public void Dispose()
    {
        DatabaseMigrator.UnregisterWindow(DatabasePath);
        DatabaseMigrator.UnregisterWindow(OtherDataDirectoryDatabasePath);
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>
    /// The defect as the issue reports it: an older DAQiFi window (it does not register) commits a
    /// sample after the backup, then the migration fails. The sample must stay, and so must the backup.
    /// </summary>
    [Fact]
    public void A_failed_migration_keeps_a_sample_that_an_older_window_wrote_after_the_backup()
    {
        StartUpWithSamples();
        var migration = new WriteThenFailContexts(this);

        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(
            migration, DatabasePath, otherDesktopAppIsRunning: NoOtherApp));

        Assert.True(migration.Wrote);
        Assert.Equal(SamplesInTheBackup + 1, SampleCount());
        var backup = Assert.Single(Backups());
        Assert.Equal(SamplesInTheBackup, SampleCount(backup));
    }

    /// <summary>
    /// A real migration that fails part-way (its column already exists). EF Core applies each
    /// migration in a transaction, so the database stays at the last migration that completed and
    /// keeps every row, and the failed migration stays pending for the next start.
    /// </summary>
    [Fact]
    public void A_real_failed_migration_leaves_a_consistent_database_with_all_rows()
    {
        StartUpWithSamples();
        string failing;
        using (var context = TestDatabase.Contexts(DatabasePath).CreateDbContext())
        {
            var all = context.Database.GetMigrations().ToList();
            failing = Assert.Single(all, m => m.EndsWith("_AddSessionDeviceLabel", StringComparison.Ordinal));
            context.GetInfrastructure().GetRequiredService<IMigrator>().Migrate(all[all.IndexOf(failing) - 1]);
        }

        // The migration adds SessionDeviceMetadata.DeviceLabel: a column that exists makes it fail.
        Execute("ALTER TABLE SessionDeviceMetadata ADD COLUMN DeviceLabel TEXT;");
        Assert.True(DatabaseMigrator.PrepareMigration(TestDatabase.Contexts(DatabasePath), DatabasePath));

        Assert.ThrowsAny<Exception>(() => DatabaseMigrator.ApplyMigrations(
            TestDatabase.Contexts(DatabasePath), DatabasePath, otherDesktopAppIsRunning: NoOtherApp));

        Assert.Equal(SamplesInTheBackup, SampleCount());
        Assert.Equal(0L, Scalar($"SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '{failing}';"));
        Assert.True(DatabaseMigrator.PrepareMigration(TestDatabase.Contexts(DatabasePath), DatabasePath));
        Assert.Single(Backups());
    }

    /// <summary>
    /// Another window is registered. The migration waits, tells its caller, and stops at the limit
    /// before it makes a backup or migrates anything.
    /// </summary>
    [Fact]
    public async Task A_registered_window_stops_a_migration_before_its_backup()
    {
        StartUpWithSamples();
        using var otherWindow = TestDatabase.RegisterAsAnotherWindow(DatabasePath);
        var migration = new WriteThenFailContexts(this);
        var waitingCalls = 0;

        var migrate = Task.Run(() => DatabaseMigrator.ApplyMigrations(
            migration,
            DatabasePath,
            waitingForOtherProcess: () => Interlocked.Increment(ref waitingCalls),
            otherProcessWaitLimit: TimeSpan.FromSeconds(1),
            otherDesktopAppIsRunning: NoOtherApp));

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => migrate.WaitAsync(MustFinishWithin));
        Assert.Contains("Close the other DAQiFi window", timeout.Message);
        Assert.Equal(1, waitingCalls);
        Assert.False(migration.Wrote);
        Assert.Empty(Backups());
        Assert.Equal(SamplesInTheBackup, SampleCount());
    }

    /// <summary>The other window closes while the migration waits: the migration goes on.</summary>
    [Fact]
    public async Task The_migration_goes_on_when_the_other_window_closes()
    {
        StartUpWithSamples();
        var otherWindow = TestDatabase.RegisterAsAnotherWindow(DatabasePath);

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            TestDatabase.Contexts(DatabasePath),
            DatabasePath,
            waitingForOtherProcess: otherWindow.Dispose,
            otherProcessWaitLimit: MustFinishWithin,
            otherDesktopAppIsRunning: NoOtherApp)).WaitAsync(MustFinishWithin);

        Assert.Equal(SamplesInTheBackup, SampleCount());
    }

    /// <summary>
    /// A window that crashed leaves its file but not its lock (the OS releases it). The file must not
    /// stop the next migration, and is deleted.
    /// </summary>
    [Fact]
    public async Task A_file_that_a_crashed_window_left_does_not_stop_the_migration()
    {
        StartUpWithSamples();
        var leftBehind = Path.Combine(DatabaseMigrator.WindowLocksDirectory(DatabasePath), "crashed.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(leftBehind)!);
        File.WriteAllText(leftBehind, "");

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            TestDatabase.Contexts(DatabasePath),
            DatabasePath,
            otherProcessWaitLimit: TimeSpan.FromSeconds(1),
            otherDesktopAppIsRunning: NoOtherApp)).WaitAsync(MustFinishWithin);

        Assert.False(File.Exists(leftBehind));
    }

    /// <summary>This process's own registration does not stop its own migration.</summary>
    [Fact]
    public async Task The_own_registration_does_not_stop_the_own_migration()
    {
        DatabaseMigrator.RegisterWindow(DatabasePath).Dispose();

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            TestDatabase.Contexts(DatabasePath),
            DatabasePath,
            otherProcessWaitLimit: TimeSpan.FromSeconds(1),
            otherDesktopAppIsRunning: NoOtherApp)).WaitAsync(MustFinishWithin);

        Assert.False(DatabaseMigrator.PrepareMigration(TestDatabase.Contexts(DatabasePath), DatabasePath));
    }

    /// <summary>
    /// The registration keeps its file locked, so another process's check sees an open window, and
    /// the file goes when the registration ends.
    /// </summary>
    [Fact]
    public void A_registration_holds_its_file_until_it_ends()
    {
        DatabaseMigrator.RegisterWindow(DatabasePath).Dispose();
        var own = Assert.Single(Directory.GetFiles(DatabaseMigrator.WindowLocksDirectory(DatabasePath)));

        Assert.ThrowsAny<IOException>(() => new FileStream(own, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());

        DatabaseMigrator.UnregisterWindow(DatabasePath);
        Assert.False(File.Exists(own));
    }

    /// <summary>
    /// A window does not register while another process migrates or replaces the database: it waits
    /// for it, and with no wait it stops with a <see cref="TimeoutException"/> (startup then shows the
    /// status window and waits).
    /// </summary>
    [Fact]
    public async Task Registration_waits_while_another_process_migrates()
    {
        var migrating = MigrateAsAnotherProcess(DatabasePath);

        Assert.Throws<TimeoutException>(() => DatabaseMigrator.RegisterWindow(DatabasePath, otherProcessWaitLimit: TimeSpan.Zero));
        Assert.False(Directory.Exists(DatabaseMigrator.WindowLocksDirectory(DatabasePath))
            && Directory.GetFiles(DatabaseMigrator.WindowLocksDirectory(DatabasePath)).Length > 0);

        var startupLock = await Task.Run(() => DatabaseMigrator.RegisterWindow(
            DatabasePath, waitingForOtherProcess: migrating.Dispose, otherProcessWaitLimit: MustFinishWithin))
            .WaitAsync(MustFinishWithin);
        startupLock.Dispose();
        Assert.Single(Directory.GetFiles(DatabaseMigrator.WindowLocksDirectory(DatabasePath)));
    }

    /// <summary>
    /// Two windows on different data directories (<c>DAQIFI_DATA_DIR</c>) register in different
    /// folders, so neither waits for the other.
    /// </summary>
    [Fact]
    public async Task A_window_on_another_data_directory_does_not_stop_the_migration()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OtherDataDirectoryDatabasePath)!);
        using var otherWindow = TestDatabase.RegisterAsAnotherWindow(OtherDataDirectoryDatabasePath);
        DatabaseMigrator.RegisterWindow(OtherDataDirectoryDatabasePath).Dispose();

        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            TestDatabase.Contexts(DatabasePath),
            DatabasePath,
            otherProcessWaitLimit: TimeSpan.FromSeconds(1),
            otherDesktopAppIsRunning: NoOtherApp)).WaitAsync(MustFinishWithin);

        DatabaseMigrator.RegisterWindow(DatabasePath).Dispose();
    }

    /// <summary>Delete All Sessions changes nothing while another window is registered.</summary>
    [Fact]
    public void Delete_all_sessions_changes_nothing_while_another_window_is_registered()
    {
        StartUpWithSamples();
        DatabaseMigrator.RegisterWindow(DatabasePath).Dispose();
        using var otherWindow = TestDatabase.RegisterAsAnotherWindow(DatabasePath);

        var refused = Assert.Throws<DatabaseReplacementException>(
            () => DatabaseMigrator.ReplaceWithEmptyDatabase(TestDatabase.Contexts(DatabasePath), DatabasePath));

        Assert.Null(refused.RelocatedDatabasePath);
        Assert.Contains("Close the other DAQiFi window", refused.Message);
        Assert.Equal(SamplesInTheBackup, SampleCount());
    }

    /// <summary>The own registration does not stop the own Delete All Sessions.</summary>
    [Fact]
    public void Delete_all_sessions_in_the_only_window_works()
    {
        StartUpWithSamples();
        DatabaseMigrator.RegisterWindow(DatabasePath).Dispose();

        DatabaseMigrator.ReplaceWithEmptyDatabase(TestDatabase.Contexts(DatabasePath), DatabasePath);

        Assert.Equal(0, SampleCount());
    }

    /// <summary>
    /// A corrupt database is not moved aside while another window is registered: that window has the
    /// file open. The read error goes to the caller and the file stays where it is.
    /// </summary>
    [Fact]
    public void A_corrupt_database_is_not_quarantined_while_another_window_is_registered()
    {
        File.WriteAllText(DatabasePath, "this is not a SQLite database, and it is long enough to have a header");
        using var otherWindow = TestDatabase.RegisterAsAnotherWindow(DatabasePath);

        Assert.Throws<SqliteException>(() => DatabaseMigrator.PrepareMigration(TestDatabase.Contexts(DatabasePath), DatabasePath));

        Assert.True(File.Exists(DatabasePath));
        Assert.Empty(Directory.GetFiles(_directory, "DAQiFiDatabase.db.corrupt-*"));
    }

    /// <summary>
    /// A retry after a failed attempt must keep the copy that the first attempt kept: it can be the
    /// only copy from before the update.
    /// </summary>
    [Fact]
    public void A_second_failed_attempt_keeps_the_backup_of_the_first()
    {
        StartUpWithSamples();

        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(
            new WriteThenFailContexts(this), DatabasePath, otherDesktopAppIsRunning: NoOtherApp));
        var first = Assert.Single(Backups());
        Thread.Sleep(5); // the backup name has millisecond precision
        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(
            new WriteThenFailContexts(this), DatabasePath, otherDesktopAppIsRunning: NoOtherApp));

        Assert.Equal(SamplesInTheBackup + 2, SampleCount());
        Assert.Equal(2, Backups().Length);
        Assert.Equal(SamplesInTheBackup, SampleCount(first));
    }

    /// <summary>A backup takes as much space as the database. It must not take the space that the migration needs.</summary>
    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 1)]
    public void A_backup_is_made_only_when_the_disk_has_space_for_it_and_the_migration(int difference, int backups)
    {
        StartUpWithSamples();
        var log = new FileInfo(DatabasePath + "-wal");
        var needed = new FileInfo(DatabasePath).Length + (log.Exists ? log.Length : 0) + DatabaseMigrator.SpaceForTheMigration;

        var backup = DatabaseMigrator.BackupDatabase(DatabasePath, _ => needed + difference);

        Assert.Equal(backups, Directory.GetFiles(_directory, "*.migration-backup-*").Length);
        Assert.Equal(backups == 1, backup is not null);
        if (backup is not null) { Assert.Equal(SamplesInTheBackup, SampleCount(backup)); }
    }

    /// <summary>A disk that gets full during the backup left a part of it for ever. Here a lock of the database stops the backup.</summary>
    [Fact]
    public void A_backup_that_fails_leaves_no_file()
    {
        StartUpWithSamples();
        Execute("PRAGMA journal_mode = DELETE;");
        using var other = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        other.Open();
        using var command = other.CreateCommand();
        command.CommandText = "BEGIN EXCLUSIVE;";
        command.ExecuteNonQuery();

        Assert.Null(DatabaseMigrator.BackupDatabase(DatabasePath, _ => long.MaxValue));

        Assert.Empty(Directory.GetFiles(_directory, "*-backup-*"));
    }

    /// <summary>
    /// An app that was ended while it made the backup left a file as large as the database, for ever. Only a file with the
    /// name of an unfinished backup goes. One with the name of a backup can be the only copy from before an update, also when it
    /// has a journal: a program that looked into it can leave one.
    /// </summary>
    [Fact]
    public void An_unfinished_backup_goes_at_the_next_migration_and_every_other_file_stays()
    {
        StartUpWithSamples();
        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(
            new WriteThenFailContexts(this), DatabasePath, otherDesktopAppIsRunning: NoOtherApp));
        var backup = Assert.Single(Directory.GetFiles(_directory, "*.migration-backup-*"));
        using (var connection = new SqliteConnection($"Data Source={backup};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=PERSIST; CREATE TABLE Looked (ID INTEGER)";
            command.ExecuteNonQuery();
        }

        var unfinished = DatabasePath + ".unfinished-backup-20270101-130000000";
        string[] kept = [backup, backup + "-journal", unfinished + ".txt", DatabasePath + ".unfinished-backup-mine"];
        foreach (var path in new[] { unfinished, unfinished + "-journal", kept[2], kept[3] }) { File.WriteAllText(path, "a part"); }

        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath, otherDesktopAppIsRunning: NoOtherApp);

        Assert.Equal(kept.Order(), Directory.GetFiles(_directory, "*-backup-*").Order());
    }

    /// <summary>
    /// A registration that cannot be made (here a file where the folder must be) stops startup with
    /// an error that names the path. It must not let the window run unregistered, and it releases
    /// the migration file lock.
    /// </summary>
    [Fact]
    public void A_registration_that_cannot_be_made_stops_startup_and_names_the_path()
    {
        File.WriteAllText(DatabaseMigrator.WindowLocksDirectory(DatabasePath), "not a folder");

        var failure = Assert.Throws<IOException>(() => DatabaseMigrator.RegisterWindow(DatabasePath));

        Assert.Contains(DatabaseMigrator.WindowLocksDirectory(DatabasePath), failure.Message);
        MigrateAsAnotherProcess(DatabasePath).Dispose();
    }

    /// <summary>
    /// A launch holds the migration file lock from its registration to the end of its migration, so
    /// a second launch cannot register before the first has migrated. If both registered first,
    /// each would wait for the other until the limit. The migration takes the lock again at once.
    /// </summary>
    [Fact]
    public async Task A_launch_holds_the_lock_from_its_registration_to_the_end_of_its_migration()
    {
        var startupLock = DatabaseMigrator.RegisterWindow(DatabasePath);

        Assert.Throws<IOException>(() => MigrateAsAnotherProcess(DatabasePath).Dispose());
        Assert.True(DatabaseMigrator.PrepareMigration(TestDatabase.Contexts(DatabasePath), DatabasePath));
        await Task.Run(() => DatabaseMigrator.ApplyMigrations(
            TestDatabase.Contexts(DatabasePath),
            DatabasePath,
            otherProcessWaitLimit: TimeSpan.FromSeconds(1),
            otherDesktopAppIsRunning: NoOtherApp)).WaitAsync(MustFinishWithin);
        Assert.Throws<IOException>(() => MigrateAsAnotherProcess(DatabasePath).Dispose());

        startupLock.Dispose();
        MigrateAsAnotherProcess(DatabasePath).Dispose();
        Assert.False(DatabaseMigrator.PrepareMigration(TestDatabase.Contexts(DatabasePath), DatabasePath));
    }

    /// <summary>The desktop startup sequence, then one session with the samples the backup gets.</summary>
    private void StartUpWithSamples()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        DatabaseMigrator.ApplyMigrations(contexts, DatabasePath, otherDesktopAppIsRunning: NoOtherApp);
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

    private int SampleCount() => SampleCount(DatabasePath);

    private string[] Backups() => Directory.GetFiles(_directory, "DAQiFiDatabase.db.migration-backup-*")
        .Where(path => !path.EndsWith("-wal") && !path.EndsWith("-shm") && !path.EndsWith("-journal"))
        .ToArray();

    private static int SampleCount(string databasePath)
    {
        using var context = TestDatabase.Contexts(databasePath).CreateDbContext();
        return context.Samples.Count();
    }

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

    /// <summary>The exclusive lock that a migration holds, from another process.</summary>
    private static FileStream MigrateAsAnotherProcess(string databasePath) => new(
        DatabaseMigrator.MigrationFileLockPath(databasePath), FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);

    /// <summary>
    /// A migration that fails after the backup. Before it fails, one sample is committed, as an older
    /// DAQiFi window that does not register would commit it.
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
