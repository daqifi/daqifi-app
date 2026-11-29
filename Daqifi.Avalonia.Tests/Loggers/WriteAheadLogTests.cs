using System.Diagnostics;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The database runs in WAL journal mode, so a reader does not block the logger's commits.
///
/// <para>In SQLite's default rollback (DELETE) mode a commit needs every reader to finish first. A CSV
/// export (<see cref="LoggingSessionSampleSource.StreamSamplesAsync"/>) keeps one read cursor open for
/// the whole export, so while a user exported a session during a logging run, every commit of
/// <see cref="SessionSampleWriter"/> waited out the busy timeout, failed, and kept the live samples in
/// memory. The Logged Data pane's reads did the same, for a shorter time.</para>
/// </summary>
public sealed class WriteAheadLogTests : IDisposable
{
    private const int SessionId = 1;

    /// <summary>About one second of a 16-channel device at 100 Hz.</summary>
    private const int LiveSampleCount = 1600;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "wal-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _output;
    private long _nextTick = DateTime.UtcNow.Ticks;

    public WriteAheadLogTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_directory);
    }

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_directory))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException) { /* best effort — a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>
    /// The user-visible defect: logging while an export of an earlier session is still reading.
    /// The export's cursor is open mid-result, and the real writer must still commit a second of
    /// live samples promptly. In DELETE mode the commit waits for the export to finish, so the
    /// samples stay in memory past the wait below.
    /// </summary>
    [Fact]
    public async Task Live_samples_commit_while_an_export_holds_its_read_cursor()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        StartUpDatabase(contexts);
        var session = SeedSession(contexts, rows: 2000);

        var source = new LoggingSessionSampleSource(session, contexts);
        await using var export = source.StreamSamplesAsync().GetAsyncEnumerator();
        Assert.True(await export.MoveNextAsync());

        using var writer = new SessionSampleWriter(contexts, new RecordingAppLogger());
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < LiveSampleCount; i++)
        {
            writer.Add(Sample(i));
        }

        writer.WaitForIdle(TimeSpan.FromSeconds(10));
        stopwatch.Stop();
        _output.WriteLine($"{LiveSampleCount} samples drained in {stopwatch.ElapsedMilliseconds} ms with the export cursor open.");

        Assert.False(writer.HasUnsavedSamples,
            $"The writer still held unsaved samples {stopwatch.ElapsedMilliseconds} ms after they were offered.");

        // The export is still mid-result and can carry on reading its own snapshot.
        Assert.True(await export.MoveNextAsync());

        using var context = contexts.CreateDbContext();
        Assert.Equal(2000 + LiveSampleCount, context.Samples.Count());
    }

    /// <summary>
    /// The mode is stored in the file, so every later connection and launch uses it. Each sample
    /// commit keeps SQLite's FULL setting: a commit the writer reports as done survives a power cut.
    /// WAL alone removes the reader/writer block; NORMAL would trade that durability for speed.
    /// </summary>
    [Fact]
    public void Wal_mode_persists_in_the_file_and_commits_stay_fully_synchronous()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        StartUpDatabase(contexts);

        Assert.Equal("wal", RawPragma("journal_mode"));
        Assert.Equal(2L, ContextPragma(contexts, "synchronous"));
    }

    /// <summary>
    /// Startup must never fail because WAL could not be enabled (a network drive, a read-only file).
    /// The database stays in its old mode and still reads.
    /// </summary>
    [Fact]
    public void A_database_that_cannot_switch_to_wal_does_not_fail_and_still_reads()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        DatabaseMigrator.ApplyMigrations(contexts, DatabasePath);
        File.SetAttributes(DatabasePath, FileAttributes.ReadOnly);

        DatabaseMigrator.EnableWriteAheadLog(DatabasePath);

        Assert.Equal("delete", RawPragma("journal_mode"));
        using var context = contexts.CreateDbContext();
        Assert.Empty(context.Sessions);
    }

    /// <summary>
    /// After a crash in WAL mode the newest commits are still in <c>-wal</c>. A migration backup that
    /// copied only the main file before the checkpoint missed them, and the rollback of a failed
    /// migration then put that older file back over them.
    /// </summary>
    [Fact]
    public void A_failed_migration_keeps_the_commits_a_crash_left_in_the_wal()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        StartUpDatabase(contexts);

        // A crash leaves the main file and a "-wal" with committed frames, and no connection. Copy
        // both while a connection holds them open (closing the last connection checkpoints the WAL).
        var crashed = Path.Combine(_directory, "Crashed.db");
        using (var holder = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath)))
        {
            holder.Open();

            // SQLite opens the WAL on a connection's first read, not on Open.
            using (var read = holder.CreateCommand())
            {
                read.CommandText = "SELECT COUNT(*) FROM Sessions;";
                read.ExecuteScalar();
            }

            SeedSession(contexts, rows: 50);
            Assert.True(new FileInfo(DatabasePath + "-wal").Length > 0, "The seeded rows should still be in the WAL.");
            File.Copy(DatabasePath, crashed);
            File.Copy(DatabasePath + "-wal", crashed + "-wal");
        }

        var failing = new FailingContexts();
        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(failing, crashed));

        using var context = TestDatabase.Contexts(crashed).CreateDbContext();
        Assert.Equal(50, context.Samples.Count());
    }

    /// <summary>
    /// A checkpoint does not always finish: another connection's older read snapshot stops it, and
    /// the newer commits stay in <c>-wal</c>. A backup that copied the main file missed them, and the
    /// rollback of a failed migration then deleted the <c>-wal</c> that held them. The backup now reads
    /// through the WAL (SQLite's backup API), so it holds them.
    /// </summary>
    [Fact]
    public void A_failed_migration_keeps_commits_a_blocked_checkpoint_left_in_the_wal()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        StartUpDatabase(contexts);
        SeedSession(contexts, rows: 50);

        // Another connection's read snapshot, taken before the next 25 rows are committed.
        using var reader = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        reader.Open();
        using (var begin = reader.CreateCommand())
        {
            begin.CommandText = "BEGIN; SELECT COUNT(*) FROM Samples;";
            begin.ExecuteScalar();
        }

        using (var context = contexts.CreateDbContext())
        {
            context.Samples.AddRange(Enumerable.Range(0, 25).Select(i => Sample(i)));
            context.SaveChanges();
        }

        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(new FailingContexts(), DatabasePath));

        using (var rollback = reader.CreateCommand())
        {
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
        }

        reader.Close();

        using var check = contexts.CreateDbContext();
        Assert.Equal(75, check.Samples.Count());
    }

    /// <summary>
    /// The rollback must keep the database usable for a connection that was open during it (a second
    /// app instance, or a connection the pool could not take back). A restore that unlinked
    /// <c>-wal</c>/<c>-shm</c> and copied a file over the open database left that connection writing a
    /// WAL nobody else could see, and the next new connection's read failed with SQLite error 10 (disk
    /// I/O error). The restore now writes through SQLite, under its locks.
    /// </summary>
    [Fact]
    public void A_connection_open_during_a_rollback_and_a_new_one_agree_on_the_data_after_it()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        StartUpDatabase(contexts);
        SeedSession(contexts, rows: 75);

        using var other = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        other.Open();
        using (var begin = other.CreateCommand())
        {
            begin.CommandText = "BEGIN; SELECT COUNT(*) FROM Samples;";
            begin.ExecuteScalar();
        }

        Assert.Throws<IOException>(() => DatabaseMigrator.ApplyMigrations(new FailingContexts(), DatabasePath));

        using (var write = other.CreateCommand())
        {
            write.CommandText = "ROLLBACK; UPDATE Samples SET Value = -1;";
            write.ExecuteNonQuery();
        }

        using (var fresh = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath)))
        {
            fresh.Open();
            using var count = fresh.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM Samples WHERE Value = -1;";
            Assert.Equal(75L, count.ExecuteScalar());
        }
    }

    /// <summary>The startup sequence of <c>App</c>: migrate, then switch to WAL.</summary>
    private void StartUpDatabase(IDbContextFactory<LoggingContext> contexts)
    {
        DatabaseMigrator.ApplyMigrations(contexts, DatabasePath);
        DatabaseMigrator.EnableWriteAheadLog(DatabasePath);
    }

    private LoggingSession SeedSession(IDbContextFactory<LoggingContext> contexts, int rows)
    {
        var session = new LoggingSession { ID = SessionId, Name = "Exported session", SessionStart = DateTime.UtcNow };
        using var context = contexts.CreateDbContext();
        context.Sessions.Add(session);
        context.Samples.AddRange(Enumerable.Range(0, rows).Select(i => Sample(i)));
        context.SaveChanges();
        return session;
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

    private object? RawPragma(string name)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {name};";
        return command.ExecuteScalar();
    }

    private static object? ContextPragma(IDbContextFactory<LoggingContext> contexts, string name)
    {
        using var context = contexts.CreateDbContext();
        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"PRAGMA {name};";
        return command.ExecuteScalar();
    }

    /// <summary>A factory that fails the way a locked data directory does, so the migration fails.</summary>
    private sealed class FailingContexts : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() =>
            throw new IOException("The process cannot access the file because it is being used by another process.");
    }
}
