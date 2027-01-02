using Daqifi.Desktop.Assistant;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using Daqifi.Desktop.Common.Loggers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Handles database migration at application startup, including upgrade path
/// for existing databases created by <c>EnsureCreated()</c>.
/// </summary>
public static partial class DatabaseMigrator
{
    #region Constants
    private const string INITIAL_MIGRATION_ID = "20250812090000_InitialSQLiteMigration";
    private const string EF_PRODUCT_VERSION = "10.0.7";

    // SQLite primary result codes that mean the FILE'S CONTENT is unusable as a database.
    // These two, and only these two, justify moving the file aside:
    //   SQLITE_CORRUPT (11) "database disk image is malformed" — a valid header, damaged pages.
    //   SQLITE_NOTADB  (26) "file is not a database" — the header itself is wrong or truncated.
    // Deliberately NOT included, because each describes the ENVIRONMENT rather than the file, and
    // quarantining on one would move a perfectly healthy database aside over a transient fault:
    //   SQLITE_BUSY (5) / SQLITE_LOCKED (6) — a second instance holds it.
    //   SQLITE_CANTOPEN (14) — permission denied, missing directory, or the path is a directory.
    //   SQLITE_READONLY (8) — the file or its directory is not writable.
    // Codes verified against Microsoft.Data.Sqlite 10.0.10 by damaging real database files: a
    // text file, a truncated header and a clobbered magic string all report 26; a database whose
    // pages past the header are overwritten reports 11; a directory in the file's place reports 14.
    // A ZERO-BYTE file reports nothing at all — SQLite treats it as a valid empty database, which
    // is why "the file exists but has no content" is not a corruption case and is not one here.
    private const int SQLITE_CORRUPT = 11;
    private const int SQLITE_NOTADB = 26;

    // The database and its journal sidecars are ONE artefact and move together. All three of
    // SQLite's auxiliary files are covered. The app runs the database in WAL mode (see
    // EnableWriteAheadLog), whose sidecars are "-wal" and "-shm"; a "-wal" can hold the newest
    // committed samples, so it must stay with its database, and a stale one beside a replacement is
    // replayed into the new file. "-journal" is still covered: a database that was last written by
    // an older version, or that could not be switched to WAL, runs in SQLite's default DELETE mode,
    // and a hot "-journal" beside a replacement is rolled back into it the same way.
    //
    // Ordered so the database itself goes last: it is the file whose absence lets a replacement be
    // created, so it is the last thing to leave and (when a quarantine is undone) the first thing
    // to come back.
    private static readonly string[] DatabaseFileSuffixes = ["-journal", "-wal", "-shm", ""];

    // How often AcquireMigrationFileLock tries again while another process holds the lock.
    private static readonly TimeSpan MigrationFileLockRetryInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The longest <see cref="ApplyMigrations"/> waits for another DAQiFi process that is migrating
    /// the same database. Long, because a migration of a large database can take minutes.
    /// </summary>
    public static readonly TimeSpan OtherProcessWaitLimit = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The process name of the DAQiFi desktop app: the default assembly name of
    /// <c>Daqifi.Avalonia.Desktop</c>, the same in every build so far.
    /// </summary>
    internal const string DesktopProcessName = "Daqifi.Avalonia.Desktop";

    /// <summary>The file that <see cref="ApplyMigrations"/> locks while it migrates (#849).</summary>
    internal static string MigrationFileLockPath(string databasePath) => databasePath + ".migrate.lock";

    /// <summary>
    /// The folder of window lock files: one file per running desktop window on the database, each
    /// locked by its window for as long as it runs (see <see cref="RegisterWindow"/>, #740).
    /// </summary>
    internal static string WindowLocksDirectory(string databasePath) => databasePath + ".windows";

    // The window lock file of this process, by full database path (see RegisterWindow).
    private static readonly Dictionary<string, FileStream> RegisteredWindows = new(StringComparer.Ordinal);

    // The migration file locks this process holds, by full database path, with their holder count
    // (see AcquireMigrationFileLock).
    private static readonly Dictionary<string, (FileStream Lock, int Holders)> HeldMigrationLocks =
        new(StringComparer.Ordinal);
    #endregion

    #region Public Properties
    /// <summary>
    /// Where an unreadable <c>DAQiFiDatabase.db</c> was moved to on this run, or <c>null</c> when
    /// the database opened normally (the overwhelmingly common case). Parked as static state so the
    /// UI can tell the user their logged sessions were left behind — <see cref="PrepareMigration"/>
    /// runs before any window exists, so there is nothing to show a dialog on at the time.
    /// </summary>
    public static string? QuarantinedDatabasePath { get; private set; }

    /// <summary>
    /// Whether a migration has since completed against the database now at that path. Tracked apart
    /// from <see cref="QuarantinedDatabasePath"/> because moving the damaged file aside and building
    /// a working replacement are separate outcomes, and the mobile head reaches its UI even when the
    /// second one failed (<c>App.InitializeMobile</c> catches a migration failure and carries on).
    /// </summary>
    private static bool _replacementDatabaseIsLive;
    #endregion

    #region Public Methods
    /// <summary>
    /// Seeds migration history for existing databases and checks whether
    /// there are pending migrations. Call this before <see cref="ApplyMigrations"/>
    /// to determine if a status UI should be shown.
    /// </summary>
    /// <remarks>
    /// Every read here assumed the file at <paramref name="databasePath"/>, if it exists, IS a
    /// SQLite database. Nothing had ever checked. A damaged <c>DAQiFiDatabase.db</c> therefore threw
    /// <see cref="SqliteException"/> out of <c>SeedMigrationHistoryIfNeeded</c>'s first
    /// <c>sqlite_master</c> query, straight out of <c>App.Initialize</c> and
    /// <c>OnFrameworkInitializationCompleted</c>, killing the process before a window existed — and
    /// the next launch found the same file and did the same thing. It now recovers instead.
    /// </remarks>
    /// <param name="contextFactory">The DbContext factory registered in DI.</param>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    /// <returns><c>true</c> if there are pending migrations to apply.</returns>
    public static bool PrepareMigration(IDbContextFactory<LoggingContext> contextFactory, string databasePath)
    {
        try
        {
            return SeedHistoryAndCheckPending(contextFactory, databasePath);
        }
        catch (Exception ex) when (FindContentCorruption(ex) is not null)
        {
            AppLogger.Instance.Error(ex, "Reading the database to check for pending migrations failed: the file is corrupt");
            return QuarantineAndCheckPending(contextFactory, databasePath, ex);
        }
    }

    /// <summary>
    /// The corruption recovery of <see cref="PrepareMigration"/>: it moves the file aside only while
    /// it holds the migration file lock and no other window is registered on the database (#740).
    /// </summary>
    /// <remarks>
    /// Under the lock it reads the file again first, so a file that another process changed in the
    /// meantime is not moved because of an earlier read. If the lock is not available or another
    /// window is open, nothing moves and <paramref name="fault"/> is thrown again.
    /// </remarks>
    private static bool QuarantineAndCheckPending(
        IDbContextFactory<LoggingContext> contextFactory, string databasePath, Exception fault)
    {
        IDisposable migrationFileLock;
        try
        {
            migrationFileLock = AcquireMigrationFileLock(databasePath, waitingForOtherProcess: null, TimeSpan.Zero);
        }
        catch (Exception lockFault) when (lockFault is IOException or TimeoutException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(lockFault,
                "The corrupt database was not moved aside: another DAQiFi process updates it, or its lock file "
                + "could not be opened.");
            ExceptionDispatchInfo.Throw(fault);
            throw;
        }

        using (migrationFileLock)
        {
            if (AnotherWindowIsOpen(databasePath))
            {
                AppLogger.Instance.Warning("The corrupt database was not moved aside: another DAQiFi window uses it.");
                ExceptionDispatchInfo.Throw(fault);
            }

            Exception corruption;
            try
            {
                return SeedHistoryAndCheckPending(contextFactory, databasePath);
            }
            catch (Exception again) when (FindContentCorruption(again) is { } found)
            {
                fault = again;
                corruption = found;
            }

            if (QuarantineDatabase(databasePath, corruption) is null)
            {
                ExceptionDispatchInfo.Throw(fault);
            }

            // Against the file that was just created in its place. A second corruption here would
            // mean the fresh database is damaged too, which is a real bug, so it is left to throw.
            return SeedHistoryAndCheckPending(contextFactory, databasePath);
        }
    }

    /// <summary>
    /// Applies pending EF Core migrations, with a backup that a failed migration keeps.
    /// Call <see cref="PrepareMigration"/> first to seed history and check
    /// whether migrations are needed.
    /// </summary>
    /// <remarks>
    /// The migration runs while this process holds the migration file lock (see
    /// <see cref="AcquireMigrationFileLock"/>). That lock is what makes a left-behind EF lock row
    /// safe to delete on desktop, where two instances can open the same database (#849).
    /// <para>
    /// While it holds that lock, it also waits until no other desktop window is registered on the
    /// database (<see cref="RegisterWindow"/>), so no window of this build writes during the backup
    /// and the migration (#740).
    /// </para>
    /// <para>
    /// <b>A failed migration is not rolled back over the live database.</b> A restore of the backup
    /// deletes every row that was written after the backup, and nothing can prove that no one wrote:
    /// a DAQiFi build from before #740 neither registers nor takes the lock, and can write, close and
    /// exit between any two checks (#740). EF Core applies each migration in a transaction, so a
    /// failed migration leaves the database at the last migration that completed. The backup stays
    /// beside it at <c>&lt;database&gt;.migration-backup-&lt;time&gt;</c>, and the log names it. Each
    /// attempt makes a new backup, so a retry keeps the copy from an earlier failed attempt.
    /// </para>
    /// </remarks>
    /// <param name="contextFactory">The DbContext factory registered in DI.</param>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    /// <param name="waitingForOtherProcess">
    /// Called on the calling thread when this call must wait for another process: once if another
    /// process holds the migration file lock, once if another window is registered on the database,
    /// and once if a lock row must stay while another DAQiFi process runs.
    /// </param>
    /// <param name="otherProcessWaitLimit">
    /// How long to wait for that other process, for other registered windows to close, and for a
    /// writer that keeps the database busy while
    /// a left-behind lock row is deleted, and for other DAQiFi windows to close while a lock row
    /// exists. The default is <see cref="OtherProcessWaitLimit"/>.
    /// </param>
    /// <param name="otherDesktopAppIsRunning">
    /// Whether another DAQiFi desktop process runs. Tests replace it; the default lists the
    /// processes named <see cref="DesktopProcessName"/>.
    /// </param>
    /// <exception cref="TimeoutException">The other process did not finish within the limit.</exception>
    /// <exception cref="IOException">
    /// The lock file could not be opened for a reason other than another holder, or a left-behind
    /// lock row could not be deleted. Nothing was migrated.
    /// </exception>
    public static void ApplyMigrations(
        IDbContextFactory<LoggingContext> contextFactory,
        string databasePath,
        Action? waitingForOtherProcess = null,
        TimeSpan? otherProcessWaitLimit = null,
        Func<bool>? otherDesktopAppIsRunning = null)
    {
        var waitLimit = otherProcessWaitLimit ?? OtherProcessWaitLimit;
        using var migrationFileLock = AcquireMigrationFileLock(databasePath, waitingForOtherProcess, waitLimit);
        WaitForOtherWindowsToClose(databasePath, waitingForOtherProcess, waitLimit);

        // No other process of this build is migrating this file now. One of an older build can be.
        DeleteLeftBehindMigrationLockRow(
            databasePath, waitLimit, otherDesktopAppIsRunning ?? AnotherDesktopAppIsRunning, waitingForOtherProcess);

        // The backup reads through the WAL, so it is complete whether or not this checkpoint finishes.
        CheckpointWal(databasePath);
        var backupPath = BackupDatabase(databasePath);
        string? quarantinePath = null;

        try
        {
            MigrateWithCorruptionRecovery(contextFactory, databasePath, ref quarantinePath);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Database migration failed");

            // No restore over the live database: it would delete what another process wrote after
            // the backup (#740, see the remarks). If the file was quarantined during the call above,
            // the backup is a copy of THAT damaged file, and the quarantined original is the copy
            // worth keeping, so the redundant backup goes. The call reports its own quarantine:
            // QuarantinedDatabasePath is one value for the process, and a quarantine of a different
            // database changes it too (#947).
            if (quarantinePath is null)
            {
                if (backupPath is not null)
                {
                    AppLogger.Instance.Error(
                        $"The database was not rolled back. The backup from before the migration is at '{backupPath}'.");
                }
            }
            else
            {
                CleanupBackup(backupPath);
            }

            throw;
        }

        CleanupBackup(backupPath);
        AppLogger.Instance.AddBreadcrumb("database", "Database migration completed successfully");
    }

    /// <summary>
    /// Migrates, and if the database file's content turns out to be corrupt, quarantines it and
    /// migrates once more against the fresh one that takes its place.
    /// </summary>
    /// <remarks>
    /// Public because the mobile heads call it directly: they cannot show
    /// <c>MigrationStatusWindow</c>, so they never call <see cref="PrepareMigration"/> /
    /// <see cref="ApplyMigrations"/> and would otherwise get no recovery at all.
    /// </remarks>
    /// <param name="contextFactory">The DbContext factory registered in DI.</param>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    public static void MigrateWithCorruptionRecovery(IDbContextFactory<LoggingContext> contextFactory, string databasePath)
    {
        string? quarantinePath = null;
        MigrateWithCorruptionRecovery(contextFactory, databasePath, ref quarantinePath);
    }

    /// <summary>
    /// <see cref="MigrateWithCorruptionRecovery(IDbContextFactory{LoggingContext}, string)"/>, and it
    /// tells the caller where it moved THIS database, also when the migration after the move fails.
    /// </summary>
    /// <param name="contextFactory">The DbContext factory registered in DI.</param>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    /// <param name="quarantinePath">
    /// Set to the quarantine path as soon as the file is moved aside, before the second migration.
    /// It stays <c>null</c> when nothing was moved.
    /// </param>
    private static void MigrateWithCorruptionRecovery(
        IDbContextFactory<LoggingContext> contextFactory, string databasePath, ref string? quarantinePath)
    {
        try
        {
            RunMigrations(contextFactory);
        }
        catch (Exception ex) when (FindContentCorruption(ex) is { } corruption)
        {
            // Corruption the pending-migration read did not reach — that read only touches the
            // schema catalog and __EFMigrationsHistory, so damage confined to pages the migration
            // itself rewrites surfaces here for the first time.
            AppLogger.Instance.Error(ex, "Database migration failed: the database file is corrupt");
            quarantinePath = QuarantineDatabase(databasePath, corruption);
            if (quarantinePath is null)
            {
                throw;
            }

            RunMigrations(contextFactory);
        }

        // Reached only when a migration completed, so whatever is at databasePath now works.
        _replacementDatabaseIsLive = true;
    }

    /// <summary>
    /// Switches the database to write-ahead logging (WAL). Call it once after migration; the mode is
    /// stored in the file, so it stays on for every later connection and launch.
    /// </summary>
    /// <remarks>
    /// In SQLite's default rollback (DELETE) mode a writer cannot commit while any reader is open. A
    /// CSV export holds one read cursor for the whole export, and the Logged Data pane reads while the
    /// logger writes, so each of them blocked the logger's commits: the sample writer waited up to the
    /// busy timeout, failed, and kept the live samples in memory. In WAL mode readers and the writer
    /// do not block each other.
    /// <para>
    /// This never throws. WAL needs shared memory, which some network file systems do not give (a
    /// <c>DAQIFI_DATA_DIR</c> on a network drive, for example). There SQLite stays in its old mode, and
    /// the app continues in that mode as before, with a warning in the log.
    /// </para>
    /// </remarks>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    public static void EnableWriteAheadLog(string databasePath)
    {
        if (!File.Exists(databasePath))
        {
            return;
        }

        try
        {
            using var connection = new SqliteConnection(UnpooledConnectionString(databasePath));
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL;";
            var mode = command.ExecuteScalar() as string;
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Instance.Warning(
                    $"The database at '{databasePath}' stays in '{mode}' journal mode because SQLite could not "
                    + "switch it to WAL. Logging still works, but an export or the Logged Data pane can delay it.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex,
                $"Could not switch the database at '{databasePath}' to WAL journal mode; it stays in its current mode.");
        }
    }

    /// <summary>What the rewrite of <see cref="EnableIncrementalVacuum"/> must leave free on the disk.</summary>
    internal const long SpaceLeftByRewrite = 64L << 20;

    /// <summary>
    /// Switches the database to incremental auto-vacuum, so that a delete can give its pages back to
    /// the disk in small steps (<see cref="FreePages"/>, #1039). SQLite never makes its file smaller by
    /// itself. The switch also gives back every page that is free now. Never throws.
    /// </summary>
    /// <remarks>
    /// <para>The mode of a database with tables changes only with a <c>VACUUM</c>. That rewrites all the
    /// data in use, and another writer waits for it (1.2 GB on a Mac: 6 s). So the caller holds the
    /// store (<see cref="SessionStoreGate.TryBeginRewrite"/>), and this refuses beside another window,
    /// as <see cref="ReplaceWithEmptyDatabase"/> does. In WAL mode a reader (an export, the plot) goes
    /// on in its snapshot; in the old journal mode it would wait, so there is no switch then.</para>
    /// <para><b>Space.</b> <c>VACUUM</c> writes the data in use two times before it ends: into a
    /// temporary file, then into the WAL. On a disk without that space it would fill the disk, so it
    /// does not start (review of #1042).</para>
    /// <para><b>A crash.</b> It is one SQLite transaction: after a crash the file has the old content
    /// and mode, or the new ones. <c>VACUUM</c> keeps each <c>INTEGER PRIMARY KEY</c>, so the sample IDs
    /// that the gap guard stores (<c>PreviousLastSampleId</c>) stay valid.</para>
    /// <para>The new content is in the WAL when this returns. The caller copies it into the file
    /// (<see cref="FreePages.CutWriteAheadLog"/>), which does not hold up a writer.</para>
    /// </remarks>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    /// <param name="stopping">Stops the rewrite in some 20 ms while SQLite builds the temporary file.
    /// After that it writes the WAL to the end (1.2 GB on a Mac: 2 to 9 s).</param>
    /// <param name="freeSpace">Free bytes on the drive holding a path. Replaceable in tests.</param>
    /// <returns><c>true</c> when the database uses incremental auto-vacuum after the call.</returns>
    internal static bool EnableIncrementalVacuum(
        string databasePath, CancellationToken stopping = default, Func<string, long>? freeSpace = null)
    {
        try
        {
            using var migrationFileLock = AcquireMigrationFileLock(databasePath, waitingForOtherProcess: null, TimeSpan.Zero);
            if (stopping.IsCancellationRequested || AnotherWindowIsOpen(databasePath)) { return false; }

            using var connection = new SqliteConnection(UnpooledConnectionString(databasePath));
            connection.Open();
            var pages = FreePages.Read(connection);
            if (pages.CanGiveBack) { return true; }
            if (!pages.IsWriteAheadLog) { return false; }

            var needed = (2 * pages.BytesInUse) + SpaceLeftByRewrite;
            var free = (freeSpace ?? DiskSpace.DiskSpaceMonitor.GetAvailableFreeSpaceForPath)(databasePath);
            if (free < needed)
            {
                AppLogger.Instance.Warning(
                    $"The space of deleted sessions stays in '{databasePath}': the rewrite that gives it back needs "
                    + $"{needed} bytes and the disk has {free} free.");
                return false;
            }

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            using var command = connection.CreateCommand();
            try
            {
                SQLitePCL.raw.sqlite3_progress_handler(
                    connection.Handle!, 10_000, _ => stopping.IsCancellationRequested ? 1 : 0, null);

                // No checkpoint at its end: that takes longer than the rewrite, and the store is held.
                // The timeout is only the wait for another writer.
                command.CommandTimeout = 1;
                command.CommandText = "PRAGMA wal_autocheckpoint = 0; PRAGMA auto_vacuum = INCREMENTAL;";
                command.ExecuteNonQuery();

                // A command of its own: after a statement that returns a row, as the first one above does,
                // the library drops an error of the statements that follow it.
                command.CommandText = "VACUUM;";
                command.ExecuteNonQuery();
            }
            catch (SqliteException ex)
            {
                // A failed rewrite changes nothing, but SQLite keeps the part of it in the WAL, which on
                // a full disk is all the space that was left (review of #1042).
                SQLitePCL.raw.sqlite3_progress_handler(connection.Handle!, 0, null, null);
                FreePages.CutWriteAheadLog(connection);
                if (stopping.IsCancellationRequested)
                {
                    AppLogger.Instance.Information("The rewrite of the database stopped for another writer.");
                }
                else
                {
                    AppLogger.Instance.Warning(ex, $"Could not rewrite '{databasePath}'. Nothing changed; a later delete tries again.");
                }

                return false;
            }

            AppLogger.Instance.Information(
                $"Rewrote the database ({pages.BytesInUse >> 20} MB in use, {pages.FreeBytes >> 20} MB free) in "
                + $"{stopwatch.ElapsedMilliseconds}ms, so that deletes give their space back.");
            return true;
        }
        catch (Exception ex)
        {
            // Another window migrates the database, or the file cannot be opened.
            AppLogger.Instance.Warning(ex, $"Could not switch the database at '{databasePath}' to incremental auto-vacuum.");
            return false;
        }
    }

    /// <summary>
    /// Removes a migration lock that a killed process left behind. Call it only where no other
    /// process can be migrating the same file, and before migrating.
    /// </summary>
    /// <remarks>
    /// EF Core (9 and later) takes a lock row in <c>__EFMigrationsLock</c> at the start of EVERY
    /// <c>Migrate()</c>, also when no migration is pending, and SQLite's lock is released only when
    /// EF disposes it (<c>LockReleaseBehavior.Explicit</c>). A process that is killed while it holds
    /// the lock (an ANR kill, a swipe from the app switcher, a crash) leaves the row in the file.
    /// Nothing expires it. Every later <c>Migrate()</c> then loops in <c>Thread.Sleep</c> (1 s, 2 s,
    /// 4 s, up to 1 min) for ever (verified in EF Core 10.0.15, <c>SqliteHistoryRepository</c>). On
    /// a phone the migration ran on the UI thread, so the app would hang at every launch until
    /// Android killed it. That matches Sentry DAQIFI-AVALONIA-W: an ANR at startup, repeated on
    /// one phone, whose main thread waits in <c>SystemNative_LowLevelMonitor_TimedWait</c>.
    /// <para>
    /// This never throws. It returns <c>true</c> when it removed a row.
    /// </para>
    /// </remarks>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    public static bool ReleaseStaleMigrationLock(string databasePath)
    {
        if (!File.Exists(databasePath))
        {
            return false;
        }

        try
        {
            using var connection = new SqliteConnection(UnpooledConnectionString(databasePath));
            connection.Open();

            using var exists = connection.CreateCommand();
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsLock';";
            if ((long)exists.ExecuteScalar()! == 0)
            {
                return false;
            }

            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM \"__EFMigrationsLock\";";
            if (delete.ExecuteNonQuery() == 0)
            {
                return false;
            }

            AppLogger.Instance.Warning(
                "Removed a database migration lock that an earlier run left behind. Without this, the "
                + "migration would wait for it for ever (#844).");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not check the database at '{databasePath}' for a stale migration lock.");
            return false;
        }
    }

    /// <summary>
    /// The one user-facing sentence describing this run's quarantine, or <c>null</c> when there was
    /// none. Lives here so the desktop notification list and the mobile notifications overlay say
    /// the same thing.
    /// </summary>
    public static string? DescribeQuarantineForUser()
    {
        if (QuarantinedDatabasePath is not { } path)
        {
            return null;
        }

        var preserved = $"The logged-data database could not be read and was moved to '{path}'. ";

        // Never claim a working replacement that does not exist. The desktop dies before any window
        // when the rebuild fails, but the mobile head carries on to its UI, so this branch is what
        // stops that user being told everything is fine while every data-backed pane is broken.
        return _replacementDatabaseIsLive
            ? preserved + "A new, empty one is in use — previously logged sessions are not in it, "
              + "and the old file has not been deleted."
            : preserved + "Building a replacement also failed, so logged data is unavailable in this "
              + "session. The old file has not been deleted.";
    }

    /// <summary>
    /// Replaces the logged-data database with a freshly migrated, empty one — the storage half of
    /// "Delete All Sessions" — in an order that cannot leave the app without a schema.
    /// </summary>
    /// <remarks>
    /// The purge used to delete <c>DAQiFiDatabase.db</c> and its sidecars and only then ask EF to
    /// rebuild the schema, so anything that failed after the first delete — a second process, a
    /// scanner or a file browser holding a sidecar, a full disk, a folder gone read-only — left a
    /// STRUCTURALLY VALID BUT TABLE-LESS database behind, with the failure swallowed to the log. The
    /// next thing to query <c>Sessions</c> or <c>Samples</c> then threw <c>no such table</c>, and on
    /// the logging toggle that is a crash, not a glitch (#183).
    /// <para>
    /// So the old set is MOVED aside first, the replacement is built, and only a replacement that
    /// actually migrated lets the old set be deleted. A failure at any point puts the user's
    /// database back where it was — and where even that could not be done, the exception carries the
    /// path the data is preserved under, so the caller never claims a rollback that did not happen.
    /// </para>
    /// <para>
    /// This is a different fault from the corruption recovery above and is deliberately kept
    /// distinct: that one preserves a <c>.corrupt-</c> file for ever because the user's data may
    /// still be recoverable from it, while this one is the user asking for that data to be
    /// destroyed, so a successful purge deletes what it moved.
    /// </para>
    /// <para>
    /// <b>Concurrency, honestly.</b> The relocation is exact within this process. Against another
    /// window of this build it is exact too: it runs only while it holds the migration file lock
    /// and no other window is registered on the database (<see cref="RegisterWindow"/>, #740). It is
    /// NOT proof against a DAQiFi build from before #740, which does not register and writes to this
    /// file for every write path there is (sample inserts, single-session deletes, migration).
    /// Note the difference from the quarantine: that only ever runs on a file SQLite has just
    /// refused to read, which bounds the race; this one runs on a HEALTHY database, so a second
    /// instance could in principle write a journal after that suffix was checked. What bounds it
    /// here instead is narrower and worth stating: the purge is reachable only from "Delete All
    /// Sessions", which this process gates on its own logging being stopped and runs only while it
    /// holds the app's <see cref="SessionStoreGate"/>, which every import of its own claims too (#682),
    /// and the replacement is
    /// migrated (not merely created), so a journal that did appear would be rolled into an empty
    /// schema rather than resurrecting sessions.
    /// </para>
    /// </remarks>
    /// <param name="contextFactory">The DbContext factory registered in DI.</param>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    /// <returns>
    /// <c>null</c> when the purge completed and nothing was left behind (the ordinary case), or a
    /// sentence for the user when the empty database IS in place but one or more of the files moved
    /// aside could not be removed — the destructive request the user made is then not finished, and
    /// the paths that still hold their sessions are named.
    /// </returns>
    /// <exception cref="DatabaseReplacementException">
    /// The database was not replaced. Its message says what happened to the old data, and
    /// <see cref="DatabaseReplacementException.RelocatedDatabasePath"/> is set whenever it was not
    /// put back where it started.
    /// </exception>
    public static string? ReplaceWithEmptyDatabase(IDbContextFactory<LoggingContext> contextFactory, string databasePath)
    {
        // The replacement migrates too, so it holds the migration file lock from the first move to
        // the last rollback, as ApplyMigrations does. Otherwise a desktop launch in that time takes
        // the replacement's live EF lock row for a left-behind one and deletes it (#849). It does not
        // wait: a launch holds the lock only while it migrates, and the user can try again. Another
        // registered window stops it too (#740): that window writes to the file this moves.
        IDisposable migrationFileLock;
        try
        {
            migrationFileLock = AcquireMigrationFileLock(databasePath, waitingForOtherProcess: null, TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            throw new DatabaseReplacementException(
                "The logged data could not be deleted because another DAQiFi window is updating the database, "
                + "or its lock file could not be opened. Nothing was deleted — your logging sessions are exactly "
                + "as they were. Try again in a moment.",
                relocatedDatabasePath: null,
                innerException: ex) { IsInUseElsewhere = ex is TimeoutException };
        }

        using (migrationFileLock)
        {
            if (AnotherWindowIsOpen(databasePath))
            {
                throw new DatabaseReplacementException(
                    "The logged data could not be deleted because another DAQiFi window uses the same data. "
                    + "Nothing was deleted — your logging sessions are exactly as they were. Close the other "
                    + "DAQiFi window and try again.",
                    relocatedDatabasePath: null,
                    innerException: null) { IsInUseElsewhere = true };
            }

            return ReplaceWithEmptyDatabaseWhileLocked(contextFactory, databasePath);
        }
    }

    /// <summary>The body of <see cref="ReplaceWithEmptyDatabase"/>, run under the migration file lock.</summary>
    private static string? ReplaceWithEmptyDatabaseWhileLocked(IDbContextFactory<LoggingContext> contextFactory, string databasePath)
    {
        // Drop any pooled handle on the file first, or the move fails on Windows.
        SqliteConnection.ClearAllPools();

        // Millisecond precision and overwrite:false throughout, exactly as the quarantine does, so a
        // purge can never land on top of a set an earlier one left behind.
        var relocatedPath = $"{databasePath}.deleted-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}";

        if (MoveDatabaseSet(databasePath, relocatedPath, out var strandedByFailedMove) is not { } moved)
        {
            // The undo is best-effort — there is nothing left to try when putting a file back also
            // fails — so what it managed is reported rather than assumed. Claiming "nothing moved"
            // over a partial undo would send the user looking in the wrong place for their sessions.
            throw strandedByFailedMove.Count == 0
                ? new DatabaseReplacementException(
                    "The logged data could not be deleted because its database file is in use. Nothing was "
                    + "deleted — your logging sessions are exactly as they were. Close any other copy of "
                    + "DAQiFi and try again.",
                    relocatedDatabasePath: null,
                    innerException: null)
                : new DatabaseReplacementException(
                    "The logged data could not be deleted, and part of the database could not be put back "
                    + $"where it was. Nothing was destroyed — it is preserved as: {Join(strandedByFailedMove)}. "
                    + "Close any other copy of DAQiFi and restart; if the Logged Data pane is empty, those "
                    + "files hold your sessions.",
                    relocatedPath,
                    innerException: null);
        }

        try
        {
            RunMigrations(contextFactory);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex,
                $"Rebuilding an empty database at '{databasePath}' failed after the old one was moved to "
                + $"'{relocatedPath}'; putting the old one back.");

            throw RestoreAfterFailedReplacement(databasePath, relocatedPath, moved, ex);
        }

        // The replacement is a new file, so it starts in SQLite's default DELETE mode, and without
        // incremental auto-vacuum. It is empty, so the switch of that costs nothing now (#1039).
        EnableWriteAheadLog(databasePath);
        EnableIncrementalVacuum(databasePath);

        // Only now is the old set redundant: a working, migrated database is in its place.
        var undeleted = DeleteRelocatedSet(moved);
        if (undeleted.Count == 0)
        {
            return null;
        }

        // The live database IS empty, so the caller is right to clear the session list — but the
        // user asked for this data to be DESTROYED and it is still on disk, which is not a log line's
        // worth of news. Naming every remaining path is the only way they can finish the job.
        return "The logging sessions were removed from the app, but the old database file could not be "
            + $"deleted. Your logged data is still on disk in: {Join(undeleted)}. Delete it by hand if "
            + "you need it gone.";
    }
    #endregion

    #region Private Methods
    /// <summary>The pre-migration read, factored out so the recovery path can repeat it verbatim.</summary>
    private static bool SeedHistoryAndCheckPending(IDbContextFactory<LoggingContext> contextFactory, string databasePath)
    {
        SeedMigrationHistoryIfNeeded(databasePath);
        SqliteConnection.ClearAllPools();
        return HasPendingMigrations(contextFactory);
    }

    /// <summary>The migration itself, factored out for the same reason.</summary>
    private static void RunMigrations(IDbContextFactory<LoggingContext> contextFactory)
    {
        using var context = contextFactory.CreateDbContext();
        context.Database.Migrate();
    }

    /// <summary>
    /// Takes an exclusive OS lock on a file next to the database, and waits with a limit while
    /// another process holds it. Dispose the result to release the lock.
    /// </summary>
    /// <remarks>
    /// EF Core writes a row to <c>__EFMigrationsLock</c> at the start of <c>Migrate()</c> and
    /// deletes it at the end. On SQLite nothing expires that row, so a process that stops part-way
    /// leaves it, and every later <c>Migrate()</c> waits for it for ever (#849). The row alone
    /// cannot tell a dead migration from a live one in a second desktop instance. This lock can:
    /// the OS releases it when its process ends, also after a crash or a force quit. So while this
    /// process holds it, a lock row belongs to no running migration and is safe to delete.
    /// <para>
    /// The file stays on disk. Deleting it would let two processes lock two different files with
    /// the same name. It is opened for reading only, so a lock file that another user created (an
    /// elevated run, for example) does not stop the next run.
    /// </para>
    /// <para>
    /// The lock belongs to the process, not to a thread, and a process that holds it gets it again
    /// at once. The desktop startup holds it from <see cref="RegisterWindow"/> to the end of its
    /// migration, which runs on a pool thread, and the quarantine and the migration in that time
    /// take it again (#740). The file is released when the last holder disposes it.
    /// </para>
    /// </remarks>
    private static IDisposable AcquireMigrationFileLock(
        string databasePath, Action? waitingForOtherProcess, TimeSpan waitLimit)
    {
        var key = Path.GetFullPath(databasePath);
        lock (HeldMigrationLocks)
        {
            if (HeldMigrationLocks.TryGetValue(key, out var held))
            {
                HeldMigrationLocks[key] = (held.Lock, held.Holders + 1);
                return new MigrationLockHolder(key);
            }
        }

        var migrationFileLock = OpenMigrationFileLock(databasePath, waitingForOtherProcess, waitLimit);
        lock (HeldMigrationLocks)
        {
            HeldMigrationLocks[key] = (migrationFileLock, 1);
        }

        return new MigrationLockHolder(key);
    }

    /// <summary>One holder of a migration file lock that this process holds.</summary>
    private sealed class MigrationLockHolder(string key) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (HeldMigrationLocks)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                var held = HeldMigrationLocks[key];
                if (held.Holders > 1)
                {
                    HeldMigrationLocks[key] = (held.Lock, held.Holders - 1);
                }
                else
                {
                    HeldMigrationLocks.Remove(key);
                    held.Lock.Dispose();
                }
            }
        }
    }

    /// <summary>The wait loop of <see cref="AcquireMigrationFileLock"/>.</summary>
    private static FileStream OpenMigrationFileLock(
        string databasePath, Action? waitingForOtherProcess, TimeSpan waitLimit)
    {
        var lockPath = MigrationFileLockPath(databasePath);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var toldCaller = false;

        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);
            }
            catch (IOException ex) when (IsLockConflict(ex))
            {
                // Another process holds the lock, so it is migrating this database now. Any other
                // failure (a full disk, a read-only folder) propagates at once with its own cause.
                if (waited.Elapsed >= waitLimit)
                {
                    throw new TimeoutException(
                        $"Another DAQiFi window has been updating the database at '{databasePath}' for more "
                        + $"than {waitLimit.TotalMinutes:0.#} minutes. Close the other DAQiFi window and start "
                        + "DAQiFi again.",
                        ex);
                }

                if (!toldCaller)
                {
                    toldCaller = true;
                    AppLogger.Instance.Warning(
                        $"Another process holds '{lockPath}', so it is migrating the database. Waiting for it "
                        + $"for up to {waitLimit.TotalMinutes:0.#} minutes.");
                    waitingForOtherProcess?.Invoke();
                }

                Thread.Sleep(MigrationFileLockRetryInterval);
            }
        }
    }

    /// <summary>
    /// Registers this process as a window that uses the database, until the process ends (#740).
    /// Call it once at desktop startup, before any other access to the database, and keep the
    /// result until the startup migration is done.
    /// </summary>
    /// <remarks>
    /// The registration is a file in <see cref="WindowLocksDirectory"/> that this process keeps open
    /// with an exclusive lock. While it exists, another window's <see cref="ApplyMigrations"/> waits,
    /// and its <see cref="ReplaceWithEmptyDatabase"/> and corruption quarantine refuse. Each window has
    /// its own file, so no window ever releases its registration to let another operation run.
    /// <para>
    /// It registers while it holds the migration file lock, and returns that lock. The caller keeps
    /// it through <see cref="PrepareMigration"/> and <see cref="ApplyMigrations"/>, which take it
    /// again at once. So two launches do not both register and then wait for each other's migration:
    /// the second one waits for the lock until the first has migrated, and then finds nothing to do.
    /// An operation that holds the lock from its check to its end cannot miss a window that starts
    /// during it.
    /// </para>
    /// <para>
    /// The OS releases the locks when the process ends, also after a crash or a force quit. A file
    /// whose lock is gone belongs to no running window, and the next check deletes it. Windows on
    /// different data directories use different folders and do not wait for each other.
    /// </para>
    /// </remarks>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    /// <param name="waitingForOtherProcess">
    /// Called once on the calling thread if another process holds the migration file lock.
    /// </param>
    /// <param name="otherProcessWaitLimit">
    /// How long to wait for that process. The default is <see cref="OtherProcessWaitLimit"/>.
    /// </param>
    /// <returns>The migration file lock. Dispose it when the startup migration is done.</returns>
    /// <exception cref="TimeoutException">The other process did not finish within the limit.</exception>
    /// <exception cref="IOException">
    /// The registration could not be made (a read-only folder, or a file where the folder must be).
    /// A window that is not registered must not open the database, because another window could
    /// then replace it, so startup stops; the message names the path.
    /// </exception>
    public static IDisposable RegisterWindow(
        string databasePath, Action? waitingForOtherProcess = null, TimeSpan? otherProcessWaitLimit = null)
    {
        var migrationFileLock = AcquireMigrationFileLock(
            databasePath, waitingForOtherProcess, otherProcessWaitLimit ?? OtherProcessWaitLimit);

        var key = Path.GetFullPath(databasePath);
        var directory = WindowLocksDirectory(databasePath);
        try
        {
            lock (RegisteredWindows)
            {
                if (!RegisteredWindows.ContainsKey(key))
                {
                    Directory.CreateDirectory(directory);
                    RegisteredWindows[key] = new FileStream(
                        Path.Combine(directory, Guid.NewGuid().ToString("N") + ".lock"),
                        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
                }
            }

            return migrationFileLock;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            migrationFileLock.Dispose();
            throw new IOException(
                $"DAQiFi cannot start, because it could not make its lock file in '{directory}'. Make sure that "
                + "this is a folder that you can write to, and start DAQiFi again.",
                ex);
        }
    }

    /// <summary>Ends the registration that <see cref="RegisterWindow"/> made in this process.</summary>
    internal static void UnregisterWindow(string databasePath)
    {
        lock (RegisteredWindows)
        {
            if (RegisteredWindows.Remove(Path.GetFullPath(databasePath), out var window))
            {
                window.Dispose();
            }
        }
    }

    /// <summary>
    /// Whether another desktop window can write to the database now. No means that every row that the
    /// caller read before this call has no writer left, apart from this process: a window registers
    /// before it opens the database (<see cref="RegisterWindow"/>), and a window that starts after the
    /// call writes only its own new rows. Also yes when that cannot be found out, and while another
    /// window starts. Does not wait and does not throw.
    /// </summary>
    /// <remarks>
    /// A phone or a database in memory has no registration, so the answer is no. A window of a build
    /// from before #740 is not seen.
    /// </remarks>
    internal static bool AnotherWindowCanWrite(string databasePath)
    {
        if (!Directory.Exists(WindowLocksDirectory(databasePath)))
        {
            return false;
        }

        try
        {
            using var noWindowRegistersNow = AcquireMigrationFileLock(databasePath, waitingForOtherProcess: null, TimeSpan.Zero);
            return AnotherWindowIsOpen(databasePath);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Information($"Could not check for other DAQiFi windows, so one is assumed: {ex.Message}");
            return true;
        }
    }

    /// <summary>
    /// Whether a desktop window other than this process is registered on the database (see
    /// <see cref="RegisterWindow"/>). Call it only while this process holds the migration file lock,
    /// so that no window can register during the check.
    /// </summary>
    /// <remarks>
    /// A file whose lock is gone was left by a window that stopped, and is deleted. A file that
    /// cannot be opened for another reason (another user's file, for example) counts as an open
    /// window: a wrong "no" here could delete data, a wrong "yes" only makes the user close windows.
    /// </remarks>
    private static bool AnotherWindowIsOpen(string databasePath)
    {
        var directory = WindowLocksDirectory(databasePath);
        if (!Directory.Exists(directory))
        {
            return false;
        }

        string? ownWindow;
        lock (RegisteredWindows)
        {
            ownWindow = RegisteredWindows.TryGetValue(Path.GetFullPath(databasePath), out var own) ? own.Name : null;
        }

        foreach (var window in Directory.EnumerateFiles(directory, "*.lock"))
        {
            if (ownWindow is not null && Path.GetFullPath(window) == Path.GetFullPath(ownWindow))
            {
                continue;
            }

            try
            {
                // The lock is free, so the window that made this file stopped. DeleteOnClose removes it.
                new FileStream(window, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 1,
                    FileOptions.DeleteOnClose).Dispose();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // The window closed during the check.
            }
            catch (IOException ex) when (IsLockConflict(ex))
            {
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.Instance.Warning(ex, $"Could not check the window lock file '{window}'; treating it as an open window.");
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Waits, with a limit, until no other window is registered on the database. Call it only while
    /// this process holds the migration file lock.
    /// </summary>
    /// <exception cref="TimeoutException">Another window was still open after the limit.</exception>
    private static void WaitForOtherWindowsToClose(string databasePath, Action? waitingForOtherProcess, TimeSpan waitLimit)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var toldCaller = false;

        while (AnotherWindowIsOpen(databasePath))
        {
            if (waited.Elapsed >= waitLimit)
            {
                throw new TimeoutException(
                    $"Another DAQiFi window uses the database at '{databasePath}', so DAQiFi cannot update it. "
                    + "Close the other DAQiFi window and start DAQiFi again.");
            }

            if (!toldCaller)
            {
                toldCaller = true;
                AppLogger.Instance.Warning(
                    $"Another DAQiFi window uses '{databasePath}'. Waiting for it to close for up to "
                    + $"{waitLimit.TotalMinutes:0.#} minutes before the migration.");
                waitingForOtherProcess?.Invoke();
            }

            Thread.Sleep(MigrationFileLockRetryInterval);
        }
    }

    /// <summary>
    /// Deletes the EF Core migration lock row that a stopped migration left behind. Call it only
    /// while this process holds <see cref="AcquireMigrationFileLock"/>'s lock, and before migrating.
    /// </summary>
    /// <remarks>
    /// Desktop counterpart of PR #847's mobile <c>ReleaseStaleMigrationLock</c>, which deletes the
    /// row with no file lock because a phone runs one process.
    /// <para>
    /// A row that stays makes <c>Migrate()</c> wait for ever, so a failure here stops the migration
    /// before EF starts. A writer in another process (a second DAQiFi window that logs) can keep the
    /// database busy for a moment, so SQLite tries again for up to <paramref name="waitLimit"/>
    /// first. One failure is left to the migration: a corrupt file, which its recovery quarantines.
    /// </para>
    /// <para>
    /// <b>Older builds.</b> A DAQiFi build from before #849 migrates without the file lock, so the
    /// file lock cannot show that its row is stale. So the row is deleted at once only when no other
    /// DAQiFi desktop process runs (the usual relaunch after a crash or a force quit). While one
    /// runs, the row stays: the wait ends when that process deletes its row (its migration ended), or
    /// when no other DAQiFi process runs any more, or with a <see cref="TimeoutException"/> that tells
    /// the user to close the other DAQiFi windows (review of #852).
    /// </para>
    /// </remarks>
    /// <exception cref="IOException">The row could not be deleted.</exception>
    /// <exception cref="TimeoutException">Another DAQiFi process still ran after the limit.</exception>
    private static void DeleteLeftBehindMigrationLockRow(
        string databasePath, TimeSpan waitLimit, Func<bool> otherDesktopAppIsRunning, Action? waitingForOtherProcess)
    {
        // Microsoft.Data.Sqlite retries a busy or locked database until the command timeout.
        var busyWaitSeconds = Math.Max(1, (int)Math.Ceiling(waitLimit.TotalSeconds));

        try
        {
            using var connection = new SqliteConnection(UnpooledConnectionString(databasePath));
            connection.Open();

            using var exists = connection.CreateCommand();
            exists.CommandTimeout = busyWaitSeconds;
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsLock';";
            if (exists.ExecuteScalar() is not long tables || tables == 0)
            {
                return;
            }

            using var rows = connection.CreateCommand();
            rows.CommandTimeout = busyWaitSeconds;
            rows.CommandText = "SELECT COUNT(*) FROM \"__EFMigrationsLock\";";

            var waited = System.Diagnostics.Stopwatch.StartNew();
            var toldCaller = false;
            while (rows.ExecuteScalar() is long count && count > 0)
            {
                if (!otherDesktopAppIsRunning())
                {
                    using var delete = connection.CreateCommand();
                    delete.CommandTimeout = busyWaitSeconds;
                    delete.CommandText = "DELETE FROM \"__EFMigrationsLock\";";
                    if (delete.ExecuteNonQuery() > 0)
                    {
                        AppLogger.Instance.Warning(
                            "Removed a database migration lock that an earlier run left behind when it stopped during a "
                            + "migration. Without this, the migration would wait for it for ever (#849).");
                    }

                    return;
                }

                if (waited.Elapsed >= waitLimit)
                {
                    throw new TimeoutException(
                        $"The database at '{databasePath}' has a migration lock, and another DAQiFi window is still open "
                        + $"after {waitLimit.TotalMinutes:0.#} minutes. Close all other DAQiFi windows and start DAQiFi again.");
                }

                if (!toldCaller)
                {
                    toldCaller = true;
                    AppLogger.Instance.Warning(
                        "The database has a migration lock and another DAQiFi process runs, which can be an older build "
                        + "that migrates without the lock file. Keeping the lock until that process ends or deletes it.");
                    waitingForOtherProcess?.Invoke();
                }

                Thread.Sleep(MigrationFileLockRetryInterval);
            }
        }
        catch (TimeoutException)
        {
            throw;
        }
        catch (Exception ex) when (FindContentCorruption(ex) is not null)
        {
            AppLogger.Instance.Warning(ex,
                $"Could not check the database at '{databasePath}' for a left-behind migration lock: the file is corrupt.");
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"Could not remove the database migration lock that an earlier run left in '{databasePath}'. "
                + "If another DAQiFi window or another program uses the database, close it and start DAQiFi again.",
                ex);
        }
    }

    /// <summary>
    /// Whether opening the migration lock file failed only because another process holds the lock.
    /// </summary>
    /// <remarks>
    /// On Windows, a share-mode conflict: ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33).
    /// On macOS, iOS, Linux and Android, .NET reports a <c>flock</c> conflict as an
    /// <see cref="IOException"/> whose HResult is errno <c>EWOULDBLOCK</c>: 35 on Apple systems, 11
    /// on Linux and Android (measured on macOS with .NET 10: HResult 35).
    /// </remarks>
    private static bool IsLockConflict(IOException ex) =>
        OperatingSystem.IsWindows()
            ? (ex.HResult & 0xFFFF) is 32 or 33
            : ex.HResult == (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 11 : 35);

    /// <summary>
    /// Whether a DAQiFi desktop process other than this one runs, apart from the program of an AI assistant, which opens no
    /// database. It can be an older build that
    /// migrates without the lock file. If the processes cannot be listed, the answer is yes: the row
    /// then stays, and the user gets the close-and-start-again path, not a race.
    /// </summary>
    private static bool AnotherDesktopAppIsRunning()
    {
        try
        {
            var processes = System.Diagnostics.Process.GetProcessesByName(DesktopProcessName);
            try
            {
                return processes.Any(process => process.Id != Environment.ProcessId && !AssistantProcess.Is(process.Id));
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not list the running processes; treating another DAQiFi window as open.");
            return true;
        }
    }

    /// <summary>
    /// Searches an exception and its inner chain for SQLite saying the database FILE'S CONTENT is
    /// unusable, which is the only kind of failure a quarantine is a valid answer to.
    /// </summary>
    /// <remarks>
    /// Asking the operation that actually failed, rather than probing up front, is deliberate. A
    /// cheap pre-flight query (<c>SELECT COUNT(*) FROM sqlite_master</c>) validates the header and
    /// the schema catalog and nothing else — measured: a database whose pages past page 1 are
    /// overwritten passes it and then throws <c>SQLITE_CORRUPT</c> on the very next table read, so
    /// a probe-first design would have left that file in place and crashed startup anyway. The
    /// thorough pre-flight, <c>PRAGMA integrity_check</c>, walks the whole file, and this runs on
    /// every launch of an app whose database routinely holds millions of samples. Catching the real
    /// failure costs nothing on a healthy launch and covers exactly the reads that happen.
    /// <para>
    /// The chain walk matters because EF Core wraps provider exceptions; the corruption is often the
    /// inner one.
    /// </para>
    /// </remarks>
    private static SqliteException? FindContentCorruption(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite && sqlite.SqliteErrorCode is SQLITE_CORRUPT or SQLITE_NOTADB)
            {
                return sqlite;
            }
        }

        return null;
    }

    /// <summary>
    /// Moves a proven-unreadable database file aside so the caller can create a fresh one, and
    /// records where it went.
    /// </summary>
    /// <remarks>
    /// The damaged file is RENAMED, never deleted: it is the user's logged data, and a corrupt
    /// SQLite file is frequently still partly recoverable with <c>sqlite3 .recover</c>.
    /// </remarks>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    /// <param name="fault">The exception proving the file is unreadable, for the log.</param>
    /// <returns>The path the file was moved to, or <c>null</c> if nothing was moved.</returns>
    private static string? QuarantineDatabase(string databasePath, Exception fault)
    {
        if (!File.Exists(databasePath))
        {
            // Corruption reported for a path with no file at it: nothing to move, and creating a
            // quarantine name for it would say something untrue.
            return null;
        }

        // Drop any pooled handle on the file first, or the move fails on Windows.
        SqliteConnection.ClearAllPools();

        // Millisecond precision, and every move below uses overwrite:false, so an earlier quarantine
        // can never be clobbered — the whole point is that nothing the user might still recover gets
        // destroyed. A same-millisecond collision fails the move instead, which the loop treats like
        // any other failure and undoes.
        var quarantinePath = $"{databasePath}.corrupt-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}";

        // Within one process the move below is exact. Every caller holds the migration file lock and
        // has seen no other registered window (#740), so a window of this build does not use the
        // file either. A DAQiFi build from before #740 does not register, and ClearAllPools only
        // releases this process's handles. What bounds it
        // is that a quarantine only ever runs on a file SQLite has just refused to read, so a second
        // instance reaches the same failure rather than writing a journal next to it.
        // The stranded list is deliberately not consumed here, and that is not the same omission the
        // purge above was corrected for. A quarantine that fails to move produces no user-facing
        // claim at all: DescribeQuarantineForUser is driven by QuarantinedDatabasePath, which is only
        // set below on success, and the caller rethrows the original fault. UndoMoves has already
        // logged every file it could not put back, with both paths, which is what a support log needs.
        if (MoveDatabaseSet(databasePath, quarantinePath, out _) is null)
        {
            return null;
        }

        QuarantinedDatabasePath = quarantinePath;
        AppLogger.Instance.Error(fault,
            $"Database at '{databasePath}' could not be read and was moved to '{quarantinePath}'. " +
            "A new, empty database will be created; previously logged sessions are not in it.");

        return quarantinePath;
    }

    /// <summary>
    /// Moves the database and every journal sidecar from <paramref name="databasePath"/> to
    /// <paramref name="destinationPathPrefix"/> plus the same suffix — all of it or none of it.
    /// </summary>
    /// <remarks>
    /// Three reasons this has to be atomic rather than best-effort:
    /// <list type="bullet">
    ///   <item>a journal can hold the only committed copy of the user's last samples, so it must
    ///   stay with the database it belongs to;</item>
    ///   <item>one left beside a REPLACEMENT database is not inert — SQLite rolls back a hot
    ///   <c>-journal</c>, and replays a <c>-wal</c> whose header still checksums, either way writing
    ///   the old file's pages into the new one;</item>
    ///   <item>every caller picks a fresh timestamped destination, so a half-moved set could never
    ///   be reunited by a later attempt.</item>
    /// </list>
    /// Nothing is ever deleted here: a file that cannot be moved is put back, not removed. Every
    /// move uses <c>overwrite: false</c>, so an existing destination fails the move rather than
    /// clobbering something the user might still want.
    /// <para>
    /// Shared by the two callers that need the database out of the way — the corruption quarantine
    /// and the "Delete All Sessions" purge — so there is one implementation of "relocate the whole
    /// artefact" rather than two that drift on which sidecars exist and what happens half way.
    /// </para>
    /// </remarks>
    /// <returns>
    /// The moves that were made (empty when there was no database to move), or <c>null</c> when the
    /// set could not be moved.
    /// </returns>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    /// <param name="destinationPathPrefix">The path to move it (and each sidecar) to.</param>
    /// <param name="strandedPaths">
    /// On failure, the destinations the undo could NOT put back — empty when the undo was complete
    /// and the directory is exactly as it was found. Callers must not claim a rollback without
    /// checking this: the undo is best-effort by necessity, and a caller that assumes it worked sends
    /// the user looking for their sessions in the wrong place.
    /// </param>
    private static List<(string From, string To)>? MoveDatabaseSet(
        string databasePath,
        string destinationPathPrefix,
        out IReadOnlyList<string> strandedPaths)
    {
        var moved = new List<(string From, string To)>();
        strandedPaths = [];

        foreach (var suffix in DatabaseFileSuffixes)
        {
            var source = databasePath + suffix;
            if (!File.Exists(source))
            {
                continue;
            }

            var destination = destinationPathPrefix + suffix;
            try
            {
                File.Move(source, destination, overwrite: false);
                moved.Add((source, destination));
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex,
                    $"Could not move '{source}' to '{destination}', so the relocation of '{databasePath}' is being undone. " +
                    "A half-moved set of database files is never left behind.");
                strandedPaths = UndoMoves(moved).Select(move => move.To).ToList();
                return null;
            }
        }

        return moved;
    }

    /// <summary>
    /// Undoes a purge whose replacement could not be built: clears away whatever the failed
    /// migration left at the live path and puts the user's database back.
    /// </summary>
    /// <remarks>
    /// The half-built replacement has to go first, because <see cref="UndoMoves"/> moves with
    /// <c>overwrite: false</c> and would otherwise refuse. It is safe to delete precisely because it
    /// is seconds old and holds nothing: it was created by the migration that just failed. If even
    /// that cannot be deleted, the old data stays under its relocated name rather than being put
    /// back — which the returned exception says out loud, with the path, so it is never lost
    /// silently.
    /// </remarks>
    /// <returns>The exception to throw, describing what the user's data is now doing.</returns>
    private static DatabaseReplacementException RestoreAfterFailedReplacement(
        string databasePath,
        string relocatedPath,
        List<(string From, string To)> moved,
        Exception fault)
    {
        // The failed migration may still hold a pooled handle on the file it created.
        SqliteConnection.ClearAllPools();

        foreach (var suffix in DatabaseFileSuffixes)
        {
            var leftover = databasePath + suffix;
            if (!File.Exists(leftover))
            {
                continue;
            }

            try
            {
                File.Delete(leftover);
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex,
                    $"Could not remove '{leftover}', left by a failed rebuild, so the original database "
                    + $"cannot be put back and stays at '{relocatedPath}'.");

                return new DatabaseReplacementException(
                    "The logged data could not be deleted, and the original database could not be put "
                    + $"back either. It has been preserved at '{relocatedPath}' — nothing was destroyed. "
                    + "Close any other copy of DAQiFi, restart, and contact support if the Logged Data "
                    + "pane is still empty.",
                    relocatedPath,
                    fault);
            }
        }

        // Checked, not assumed. A partial undo leaves the user's data under the relocated names, and
        // saying "exactly as they were" over that is precisely the misdirection this method exists
        // to prevent.
        var stranded = UndoMoves(moved);
        if (stranded.Count > 0)
        {
            return new DatabaseReplacementException(
                "The logged data could not be deleted, and part of the database could not be put back "
                + $"where it was. Nothing was destroyed — it is preserved as: {Join(stranded.Select(move => move.To))}. "
                + "Close any other copy of DAQiFi and restart; if the Logged Data pane is empty, those "
                + "files hold your sessions.",
                relocatedPath,
                fault);
        }

        return new DatabaseReplacementException(
            "The logged data could not be deleted because an empty database could not be created in "
            + "its place. Nothing was deleted — your logging sessions are exactly as they were. Check "
            + "that there is free disk space and that the DAQiFi data folder is writable, then try again.",
            relocatedDatabasePath: null,
            fault);
    }

    /// <summary>
    /// Deletes the set a successful purge moved aside, and reports what would not go.
    /// </summary>
    /// <remarks>
    /// The live database is already empty at this point, so a leftover is not a reason to fail the
    /// operation and re-show sessions that are gone from it. It is still not a success: the user
    /// asked for this data to be DESTROYED, and it is on disk. The caller turns the returned paths
    /// into something they can act on.
    /// </remarks>
    /// <returns>The paths that could not be deleted, empty when everything went.</returns>
    private static List<string> DeleteRelocatedSet(List<(string From, string To)> moved)
    {
        var undeleted = new List<string>();

        foreach (var (_, to) in moved)
        {
            try
            {
                File.Delete(to);
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex,
                    $"Deleted all logging sessions, but the old database file '{to}' could not be removed. "
                    + "Delete it by hand; it holds the sessions that were just deleted.");
                undeleted.Add(to);
            }
        }

        return undeleted;
    }

    /// <summary>
    /// Puts every file an abandoned relocation had already moved back where it came from, newest
    /// move first. Best-effort by necessity — there is nothing left to try if this fails — so each
    /// failure is logged with both paths, which is what a support log needs to say.
    /// </summary>
    /// <returns>
    /// The moves it could NOT undo, so the caller can say where the data actually is. Every caller
    /// has to check: an all-or-none guarantee that is only asserted, never verified, is how a user
    /// gets told their sessions are untouched while half of them sit under a relocated name.
    /// </returns>
    private static List<(string From, string To)> UndoMoves(List<(string From, string To)> moved)
    {
        var stranded = new List<(string From, string To)>();

        for (var i = moved.Count - 1; i >= 0; i--)
        {
            var (from, to) = moved[i];
            try
            {
                File.Move(to, from, overwrite: false);
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex,
                    $"Could not put '{to}' back as '{from}' while undoing an abandoned relocation. Move it back by hand.");
                stranded.Add((from, to));
            }
        }

        return stranded;
    }

    /// <summary>Renders paths for a sentence the user reads, so the wording is not repeated.</summary>
    private static string Join(IEnumerable<string> paths) => string.Join(", ", paths.Select(path => $"'{path}'"));

    /// <summary>
    /// Checks whether there are any pending migrations to apply.
    /// </summary>
    private static bool HasPendingMigrations(IDbContextFactory<LoggingContext> contextFactory)
    {
        using var context = contextFactory.CreateDbContext();
        var pending = context.Database.GetPendingMigrations();
        return pending.Any();
    }

    /// <summary>What a backup must leave free, for the migration and the start of the app after it.</summary>
    internal const long SpaceForTheMigration = 64L << 20;

    /// <summary>
    /// Creates a backup copy of the SQLite database before applying migrations.
    /// </summary>
    /// <remarks>
    /// Made with SQLite's online backup API, not a file copy. In WAL mode the newest commits can be
    /// in "-wal" rather than the main file, and a checkpoint cannot always move them (another
    /// connection's read snapshot stops it). The backup API reads through the WAL, so the backup
    /// always holds every committed row.
    /// <para>
    /// The backup is as large as the database. On a disk without that space it would take what is left,
    /// and then the migration has none and the app cannot start. So there is no backup then, and a backup that fails
    /// leaves no part of itself.
    /// </para>
    /// </remarks>
    /// <param name="databasePath">Full path to the SQLite database file.</param>
    /// <param name="freeSpace">Free bytes on the drive holding a path. Replaceable in tests.</param>
    /// <returns>The backup file path, or null if no backup was created.</returns>
    internal static string? BackupDatabase(string databasePath, Func<string, long>? freeSpace = null)
    {
        string? unfinishedPath = null;
        try
        {
            if (!File.Exists(databasePath))
            {
                return null;
            }

            DeleteUnfinishedBackups(databasePath);
            var log = new FileInfo(databasePath + "-wal");
            var needed = new FileInfo(databasePath).Length + (log.Exists ? log.Length : 0) + SpaceForTheMigration;
            var free = (freeSpace ?? DiskSpace.DiskSpaceMonitor.GetAvailableFreeSpaceForPath)(databasePath);
            if (free < needed)
            {
                AppLogger.Instance.Warning(
                    $"No backup of '{databasePath}' before the migration: it needs {needed} bytes and the disk has {free} free.");
                return null;
            }

            // A new name for each attempt, so a retry never replaces the copy that an earlier failed
            // attempt kept: that one can be the only copy from before the update (#740).
            var time = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
            unfinishedPath = databasePath + UnfinishedBackupMark + time;
            using (var source = new SqliteConnection(UnpooledConnectionString(databasePath)))
            using (var destination = new SqliteConnection(UnpooledConnectionString(unfinishedPath)))
            {
                source.Open();
                destination.Open();
                source.BackupDatabase(destination);
            }

            // It gets the name of a backup only when it is one.
            var backupPath = $"{databasePath}.migration-backup-{time}";
            File.Move(unfinishedPath, backupPath);
            return backupPath;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, $"Failed to back up '{databasePath}' before migration");

            // This attempt made both, and no other one uses the name.
            CleanupBackup(unfinishedPath);
            CleanupBackup(unfinishedPath is null ? null : unfinishedPath + "-journal");
            return null;
        }
    }

    private const string UnfinishedBackupMark = ".unfinished-backup-";

    /// <summary>
    /// Deletes each backup that was not finished, because the app was ended while it made it. Such a file can be as large
    /// as the database, and nobody can use it. Call it only with the migration file lock: no other app makes a backup then.
    /// A half-made one of an older version has the name of a finished backup. It stays, because nothing tells for sure
    /// that it is not the only copy from before an update.
    /// </summary>
    private static void DeleteUnfinishedBackups(string databasePath)
    {
        var start = Path.GetFileName(databasePath) + UnfinishedBackupMark;
        foreach (var path in Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(databasePath))!))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith(start, StringComparison.Ordinal) && TimeOfUnfinishedBackup().IsMatch(name[start.Length..])) { CleanupBackup(path); }
        }
    }

    [GeneratedRegex(@"^\d{8}-\d{9}(-journal)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimeOfUnfinishedBackup();

    /// <summary>
    /// Removes the backup file after a successful migration.
    /// </summary>
    private static void CleanupBackup(string? backupPath)
    {
        try
        {
            if (!string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, $"Failed to delete migration backup file '{backupPath}'");
        }
    }

    /// <summary>
    /// The connection string for this class's own short-lived raw connections, with pooling OFF.
    /// </summary>
    /// <remarks>
    /// Every raw connection here is opened, used once and disposed inside a single method. Pooling
    /// one of those buys nothing and costs twice: the pooled handle keeps the database file open
    /// after the <c>using</c> block ends — which is half of why this class has to call
    /// <see cref="SqliteConnection.ClearAllPools"/> before it can move a file aside — and it enters
    /// the connection into the process-global pool, whose <c>Clear()</c> is what
    /// <c>ClearAllPools</c> drives. Unpooled, the handle is gone the moment the connection is, and
    /// a pool clear on another thread cannot reach it (issue #210). The EF contexts this class
    /// migrates through are still pooled, which is what the remaining ClearAllPools calls are for.
    /// </remarks>
    private static string UnpooledConnectionString(string databasePath) =>
        new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();

    /// <summary>
    /// Flushes the WAL journal into the main database file using PRAGMA wal_checkpoint.
    /// This is safer than deleting WAL/SHM files directly, which could cause data loss
    /// if uncommitted transactions exist.
    /// </summary>
    private static void CheckpointWal(string databasePath)
    {
        try
        {
            using var connection = new SqliteConnection(UnpooledConnectionString(databasePath));
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();

            connection.Close();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Failed to checkpoint WAL — migration will proceed anyway");
        }
    }

    /// <summary>
    /// For databases created by <c>EnsureCreated()</c>, the <c>__EFMigrationsHistory</c>
    /// table does not exist. This method creates it and seeds the initial migration entry
    /// so that <c>Migrate()</c> only applies subsequent migrations.
    /// Uses a raw <see cref="SqliteConnection"/> to avoid EF connection pooling locks.
    /// </summary>
    private static void SeedMigrationHistoryIfNeeded(string databasePath)
    {
        if (!File.Exists(databasePath))
        {
            return;
        }

        using var connection = new SqliteConnection(UnpooledConnectionString(databasePath));
        connection.Open();

        if (HasMigrationHistoryTable(connection))
        {
            connection.Close();
            return;
        }

        if (!HasExistingTables(connection))
        {
            connection.Close();
            return;
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            "CREATE TABLE IF NOT EXISTS \"__EFMigrationsHistory\" " +
            "(\"MigrationId\" TEXT NOT NULL PRIMARY KEY, \"ProductVersion\" TEXT NOT NULL); " +
            "INSERT OR IGNORE INTO \"__EFMigrationsHistory\" " +
            $"VALUES ('{INITIAL_MIGRATION_ID}', '{EF_PRODUCT_VERSION}');";
        command.ExecuteNonQuery();

        connection.Close();
    }

    /// <summary>
    /// Checks whether the <c>__EFMigrationsHistory</c> table exists in the database.
    /// </summary>
    private static bool HasMigrationHistoryTable(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master " +
            "WHERE type='table' AND name='__EFMigrationsHistory'";
        var result = command.ExecuteScalar();
        return result is long count && count > 0;
    }

    /// <summary>
    /// Checks whether the database has existing application tables (created by <c>EnsureCreated()</c>).
    /// </summary>
    private static bool HasExistingTables(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master " +
            "WHERE type='table' AND name='Samples'";
        var result = command.ExecuteScalar();
        return result is long count && count > 0;
    }
    #endregion
}

/// <summary>
/// Thrown when <see cref="DatabaseMigrator.ReplaceWithEmptyDatabase"/> did not replace the database.
/// </summary>
/// <remarks>
/// The <see cref="Exception.Message"/> is deliberately written for a user, not a developer: the
/// caller shows it verbatim, because "Delete All Sessions" quietly failing while the pane went on
/// listing the sessions is half of what #183 reported. What the user needs to know is whether their
/// data is still there, and it always is — either back at the database path, or, in the one case
/// where it could not be put back, under <see cref="RelocatedDatabasePath"/>.
/// </remarks>
/// <param name="message">The sentence to show the user.</param>
/// <param name="relocatedDatabasePath">
/// The relocation prefix the original database (or part of it) is preserved under, when it could NOT
/// be put back; <c>null</c> only when the rollback was verified complete, so the caller can say
/// nothing moved. Never assumed — see <c>UndoMoves</c>, which reports what it failed to restore.
/// </param>
/// <param name="innerException">The failure that stopped the replacement, for the log.</param>
public sealed class DatabaseReplacementException(string message, string? relocatedDatabasePath, Exception? innerException)
    : IOException(message, innerException)
{
    /// <summary>
    /// Where the user's original database was left when it could not be put back, or <c>null</c>
    /// when it is exactly where it always was.
    /// </summary>
    public string? RelocatedDatabasePath { get; } = relocatedDatabasePath;

    /// <summary>Another window uses the data, so nothing was tried. The user can correct that; the app has no fault.</summary>
    public bool IsInUseElsewhere { get; init; }
}
