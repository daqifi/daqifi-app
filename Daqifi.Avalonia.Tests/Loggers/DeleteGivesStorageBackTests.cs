using System.Diagnostics;
using System.Collections.ObjectModel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// #1039: a delete must give its storage back. On a phone, Delete all of 31 sessions left a 1.25 GB
/// database and an 831 MB WAL with no session in them, because SQLite puts deleted pages on a free
/// list and never makes the file smaller without <c>VACUUM</c> or incremental auto-vacuum, and nothing
/// cut the WAL.
/// </summary>
/// <remarks>
/// Each size is the main file plus its WAL, read while another connection holds the database open, as
/// the app's connection pool does. (When the last connection closes, SQLite deletes the WAL itself,
/// which a phone that kills the app never does.)
/// </remarks>
public sealed class DeleteGivesStorageBackTests : IDisposable
{
    /// <summary>About 13 MB of samples: enough that a kept file is clearly bigger than a reclaimed one.</summary>
    private const int LargeSession = 150_000;

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

    private readonly RecordingAppLogger _logger = new();

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "storage-back-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public DeleteGivesStorageBackTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
        DatabaseMigrator.EnableWriteAheadLog(DatabasePath);
    }

    public void Dispose()
    {
        DeletedSamplePurge.Stop(DatabasePath);
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>The background purge gives the pages back when it has removed the samples, and it cuts the WAL.</summary>
    [Fact]
    public async Task ADelete_FromADatabaseWithIncrementalAutoVacuum_GivesItsSpaceBack()
    {
        StorageTestData.Execute(DatabasePath, "PRAGMA auto_vacuum = INCREMENTAL; VACUUM;");
        var (withLarge, largeBytes) = StoreSmallAndLargeSession();

        using (StorageTestData.KeepOpen(DatabasePath))
        {
            Repository().DeleteSession(StorageTestData.LoadListed(DatabasePath, 2));
            await PurgeEnds();

            AssertGaveBack(withLarge, largeBytes);
        }

        Assert.Equal(1_000L, StorageTestData.Scalar(DatabasePath, "SELECT COUNT(*) FROM Samples"));
    }

    /// <summary>
    /// The desktop's single delete, on a database from before #1039. The pane is free at once: the
    /// samples, and the rewrite that gives their space back, go in the background.
    /// </summary>
    [Fact]
    public async Task ASingleDeleteOnTheDesktop_FromAnOlderDatabase_GivesItsSpaceBackInTheBackground()
    {
        var (withLarge, largeBytes) = StoreSmallAndLargeSession();
        Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));
        var host = new Host(DatabasePath, StorageTestData.LoadListed(DatabasePath, 1), StorageTestData.LoadListed(DatabasePath, 2));

        using (StorageTestData.KeepOpen(DatabasePath))
        {
            await ListViewModel(host).DeleteSessionAsync(host.LoggingSessions.Single(s => s.ID == 2));
            Assert.True((long)StorageTestData.Scalar(DatabasePath, "SELECT COUNT(*) FROM Samples")! > 1_000,
                "The delete waited for the background purge.");
            await PurgeEnds();

            AssertGaveBack(withLarge, largeBytes);
        }

        Assert.Equal(2L, StorageTestData.AutoVacuum(DatabasePath));
        Assert.Equal([1], host.LoggingSessions.Select(s => s.ID));
        Assert.Empty(host.MessagesShown);
    }

    /// <summary>The rewrite never runs beside a recording, or beside the save after a stop.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ASingleDeleteOnTheDesktop_WhileLoggingWrites_DoesNotRewriteTheFile(bool recording, bool saving)
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 1_000);
        StorageTestData.StoreSession(DatabasePath, id: 2, samples: 1_000);
        var host = new Host(DatabasePath, StorageTestData.LoadListed(DatabasePath, 1), StorageTestData.LoadListed(DatabasePath, 2))
        {
            IsLoggingActive = recording,
            IsSavingSession = saving,
        };

        await ListViewModel(host).DeleteSessionAsync(host.LoggingSessions.Single(s => s.ID == 2));
        await PurgeEnds();

        Assert.Equal([1], host.LoggingSessions.Select(s => s.ID));
        Assert.Equal(1_000L, StorageTestData.Scalar(DatabasePath, "SELECT COUNT(*) FROM Samples"));
        Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));
    }

    /// <summary>The rewrite does not run while an import holds the store either.</summary>
    [Fact]
    public async Task ASingleDeleteOnTheDesktop_WhileAnImportWrites_DoesNotRewriteTheFile()
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 1_000);
        var host = new Host(DatabasePath, StorageTestData.LoadListed(DatabasePath, 1));
        using var import = host.SessionStore.TryBeginImport();

        await ListViewModel(host).DeleteSessionAsync(host.LoggingSessions.Single());
        await PurgeEnds();

        Assert.Empty(host.LoggingSessions);
        Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));
    }

    /// <summary>A small delete does not rewrite a large database. The start of the app asks with no delete at all.</summary>
    [Theory]
    [InlineData(0L, false)]
    [InlineData(DeletedSamplePurge.RewriteThresholdBytes, true)]
    public async Task ALargeOlderDatabase_IsRewrittenOnlyWhenMuchOfItIsFree(long freeBytes, bool rewritten)
    {
        StorageTestData.Execute(DatabasePath, "CREATE TABLE Kept (Data BLOB); CREATE TABLE Gone (Data BLOB);"
            + $"INSERT INTO Kept VALUES (zeroblob({DeletedSamplePurge.RewriteThresholdBytes})); INSERT INTO Gone VALUES (zeroblob({freeBytes})); DROP TABLE Gone;");

        await DeletedSamplePurge.Request(TestDatabase.Contexts(DatabasePath), _logger, Idle(new SessionStoreGate())).WaitAsync(Timeout);

        Assert.Equal(rewritten ? 2L : 0L, StorageTestData.AutoVacuum(DatabasePath));
    }

    /// <summary>
    /// A quit can stop the pass after it removed the last sample. The next start gives the rest back:
    /// it looks at the free pages of the file, whatever table they come from, not at the deletes.
    /// </summary>
    [Fact]
    public async Task TheStartUpRequest_GivesBackThePagesThatAQuitLeft_OfAnyTable()
    {
        StorageTestData.Execute(DatabasePath, "PRAGMA auto_vacuum = INCREMENTAL; VACUUM; CREATE TABLE Other (Data BLOB);");
        var empty = StorageTestData.CheckpointedBytes(DatabasePath);
        StorageTestData.Execute(DatabasePath, "INSERT INTO Other VALUES (zeroblob(20000000)); DROP TABLE Other;");
        Assert.True(StorageTestData.CheckpointedBytes(DatabasePath) > 20_000_000);

        using (StorageTestData.KeepOpen(DatabasePath))
        {
            await PurgeEnds();
            Assert.InRange(StorageTestData.FileBytes(DatabasePath), 1, empty);
        }
    }

    /// <summary>One step is one write transaction, so it must be small, and DELETE ALL can stop between two.</summary>
    [Fact]
    public void ThePagesGoBackInSteps()
    {
        StorageTestData.Execute(DatabasePath, "PRAGMA auto_vacuum = INCREMENTAL; VACUUM; CREATE TABLE Other (Data BLOB);"
            + "INSERT INTO Other VALUES (zeroblob(20000000)); DROP TABLE Other;");
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        var before = FreePages.Read(connection).FreeBytes;

        FreePages.GiveBack(connection, () => false);

        Assert.Equal(FreePages.PagesPerStep * 4096L, before - FreePages.Read(connection).FreeBytes);
    }

    /// <summary>
    /// An export that reads while the samples go keeps its snapshot, and the WAL that it needs. The
    /// rewrite would make that WAL much larger, so it waits until the export has ended.
    /// </summary>
    [Fact]
    public async Task AReader_KeepsItsSnapshot_AndTheSpaceComesBackWhenItEnds()
    {
        var (withLarge, largeBytes) = StoreSmallAndLargeSession();
        using var keepOpen = StorageTestData.KeepOpen(DatabasePath);
        var export = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        export.Open();
        using var read = export.CreateCommand();
        read.CommandText = "BEGIN; SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 2;";
        Assert.Equal((long)LargeSession, read.ExecuteScalar());

        Repository().DeleteSession(StorageTestData.LoadListed(DatabasePath, 2));
        var pass = Repository().WhenDeletedSamplesRemoved(Idle(new SessionStoreGate()));
        await WaitUntil(() => Equals(StorageTestData.Scalar(DatabasePath, $"SELECT COUNT(*) FROM {DeletedSamplePurge.PendingTable}"), 0L));
        await Task.Delay(300);
        read.CommandText = "SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 2;";
        Assert.Equal((long)LargeSession, read.ExecuteScalar());
        Assert.False(pass.IsCompleted);
        Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));

        export.Dispose();
        await pass.WaitAsync(Timeout);
        AssertGaveBack(withLarge, largeBytes);
    }

    /// <summary>
    /// An export that starts between two steps keeps in the WAL all that comes after its snapshot. On a full disk
    /// that is the space that a recording needs, so the next steps wait for the end of the export.
    /// </summary>
    [Fact]
    public async Task AReaderThatStartsBetweenTwoSteps_HoldsUpTheNextOnes()
    {
        const long step = FreePages.PagesPerStep * 4096L;
        StorageTestData.Execute(DatabasePath, "PRAGMA auto_vacuum = INCREMENTAL; VACUUM; CREATE TABLE Other (Data BLOB);"
            + "INSERT INTO Other VALUES (zeroblob(60000000)); DROP TABLE Other;");
        using var export = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        export.Open();
        var atStart = FreePages.Read(export).FreeBytes;

        var pass = PurgeEnds();
        using var read = export.CreateCommand();
        // The first snapshot after a step stays open. On this thread and with no await: all steps take about 3 s, and
        // on a busy build machine the next turn of an await came after the last step.
        var started = Stopwatch.StartNew();
        long free;
        while (true)
        {
            read.CommandText = "BEGIN; SELECT COUNT(*) FROM Sessions;";
            read.ExecuteScalar();
            free = FreePages.Read(export).FreeBytes; // of the snapshot
            if (free < atStart) { break; }
            read.CommandText = "ROLLBACK";
            read.ExecuteNonQuery();
            Assert.True(started.Elapsed < Timeout, "The pass gave no space back.");
            Thread.Sleep(1);
        }

        var files = StorageTestData.FileBytes(DatabasePath);
        await Task.Delay(DeletedSamplePurge.PauseBetweenBatches * 10);

        Assert.InRange(free, 2 * step, atStart);
        Assert.InRange(StorageTestData.FileBytes(DatabasePath), 1, files + (2 * step));
        Assert.False(pass.IsCompleted);
        export.Close();
        using (var now = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath)))
        {
            now.Open();
            Assert.InRange(FreePages.Read(now).FreeBytes, free - (2 * step), free);
        }

        await pass;
        Assert.InRange(StorageTestData.FileBytes(DatabasePath), 1, 2_000_000);
    }

    /// <summary>
    /// Delete all on the phone deletes one session after the other. The rewrite copies what is still
    /// there, so it waits until the samples of all of them are gone.
    /// </summary>
    [Fact]
    public async Task TheRewrite_WaitsForThePurgeOfALaterDelete()
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: LargeSession);
        StorageTestData.StoreSession(DatabasePath, id: 2, samples: 1_000);
        object? samplesAtTheRewrite = null;

        Repository().DeleteSession(StorageTestData.LoadListed(DatabasePath, 1));
        var pass = Repository().WhenDeletedSamplesRemoved(new DeletedSamplePurge.IdleStore(new SessionStoreGate(), () =>
        {
            samplesAtTheRewrite ??= StorageTestData.Scalar(DatabasePath, "SELECT COUNT(*) FROM Samples");
            return false;
        }));
        Repository().DeleteSession(StorageTestData.LoadListed(DatabasePath, 2));
        await pass.WaitAsync(Timeout);

        Assert.Equal(0L, samplesAtTheRewrite);
        Assert.Equal(2L, StorageTestData.AutoVacuum(DatabasePath));
    }

    /// <summary>The app's pool keeps connections from before the rewrite. The next delete can get one of them.</summary>
    [Fact]
    public void AConnectionFromBeforeTheRewrite_SeesTheNewMode()
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 1_000);
        using var pooled = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        pooled.Open();
        Assert.False(FreePages.Read(pooled).CanGiveBack);

        Assert.True(DatabaseMigrator.EnableIncrementalVacuum(DatabasePath));

        Assert.True(FreePages.Read(pooled).CanGiveBack);
    }

    /// <summary>
    /// A delete, a new name and DELETE ALL do not claim the store as an import does. They tell the
    /// rewrite to stop, and the new name does not hold the UI thread until it has.
    /// </summary>
    [Fact]
    public async Task ARewrite_StopsForADelete_ANewName_AndDeleteAll()
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 1_000);
        StorageTestData.StoreSession(DatabasePath, id: 2, samples: 1_000);
        var manager = new LoggingManager(TestDatabase.Contexts(DatabasePath), Path.Combine(_directory, "profiles.xml"));

        var (pass, mayEnd) = StartRewrite();
        var rename = manager.PersistSessionNameAsync(StorageTestData.LoadListed(DatabasePath, 1), "Named");
        Assert.False(rename.IsCompleted, "The new name did not wait for the end of the rewrite.");
        mayEnd.Set();
        await rename.WaitAsync(Timeout);
        await pass.WaitAsync(Timeout);
        Assert.Equal("Named", StorageTestData.Scalar(DatabasePath, "SELECT Name FROM Sessions WHERE ID = 1"));
        Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));

        (pass, mayEnd) = StartRewrite();
        var stop = Task.Run(() => DeletedSamplePurge.Stop(DatabasePath));
        await WaitUntil(_rewriteStopped);
        Assert.False(stop.IsCompleted, "DELETE ALL must not move the file before the rewrite has ended.");
        mayEnd.Set();
        await stop.WaitAsync(Timeout);
        Assert.True(pass.IsCompleted);
        Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));

        // The delete asks for a new pass, so the rewrite that it stopped runs after its purge.
        (pass, mayEnd) = StartRewrite();
        Repository().DeleteSession(StorageTestData.LoadListed(DatabasePath, 2));
        Assert.True(_rewriteStopped(), "The delete did not stop the rewrite.");
        mayEnd.Set();
        await pass.WaitAsync(Timeout);
        Assert.Equal(2L, StorageTestData.AutoVacuum(DatabasePath));
    }

    /// <summary>
    /// The desktop's DELETE ALL puts an empty database in place. It must use incremental auto-vacuum
    /// from the start, so that its later deletes give their space back without a rewrite.
    /// </summary>
    [Fact]
    public void TheEmptyDatabaseOfDeleteAll_UsesIncrementalAutoVacuum()
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 1_000);

        Assert.Null(DatabaseMigrator.ReplaceWithEmptyDatabase(TestDatabase.Contexts(DatabasePath), DatabasePath));

        Assert.Equal(2L, StorageTestData.AutoVacuum(DatabasePath));
        Assert.Equal("wal", StorageTestData.Scalar(DatabasePath, "PRAGMA journal_mode"));
    }

    /// <summary>The rewrite needs two times the data in use. Without that space it would fill the disk (review of #1042).</summary>
    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    public void TheRewrite_NeedsSpaceForTwoCopies(int difference, bool rewritten)
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 5_000);
        StorageTestData.Execute(DatabasePath, "DELETE FROM Samples WHERE ID > 1000");
        var pages = (long)StorageTestData.Scalar(DatabasePath, "PRAGMA page_count")! - (long)StorageTestData.Scalar(DatabasePath, "PRAGMA freelist_count")!;
        var needed = (2 * pages * 4096) + DatabaseMigrator.SpaceLeftByRewrite;

        Assert.Equal(rewritten, DatabaseMigrator.EnableIncrementalVacuum(DatabasePath, freeSpace: _ => needed + difference));

        Assert.Equal(rewritten ? 2L : 0L, StorageTestData.AutoVacuum(DatabasePath));
    }

    /// <summary>Another DAQiFi window can record into the same file, and this window cannot see that.</summary>
    [Fact]
    public void TheRewrite_RefusesBesideAnotherWindow()
    {
        using (TestDatabase.RegisterAsAnotherWindow(DatabasePath))
        {
            Assert.False(DatabaseMigrator.EnableIncrementalVacuum(DatabasePath));
            Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));
        }

        Assert.True(DatabaseMigrator.EnableIncrementalVacuum(DatabasePath));
    }

    /// <summary>A stop in the middle of the rewrite leaves the database as it was, and no WAL.</summary>
    [Fact]
    public void ARewriteThatStops_ChangesNothing()
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: LargeSession);
        var before = StorageTestData.CheckpointedBytes(DatabasePath);
        using var keepOpen = StorageTestData.KeepOpen(DatabasePath);
        using var stopping = new CancellationTokenSource();

        // The space check comes after the first look at the token, so only SQLite sees this stop.
        Assert.False(DatabaseMigrator.EnableIncrementalVacuum(DatabasePath, stopping.Token,
            _ => { stopping.Cancel(); return long.MaxValue; }));

        Assert.Equal(before, StorageTestData.FileBytes(DatabasePath));
        Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));
        Assert.Equal((long)LargeSession, StorageTestData.Scalar(DatabasePath, "SELECT COUNT(*) FROM Samples"));
    }

    /// <summary>
    /// A crash while SQLite writes the new content into the WAL: the copied files are what the killed
    /// app leaves. With a part of the WAL the database is the old one, with all of it the new one, and
    /// each sample is there in both.
    /// </summary>
    [Theory]
    [InlineData(0.5, 0L)]
    [InlineData(1.0, 2L)]
    public void ACrashDuringTheRewrite_LosesNothing(double writtenPart, long mode)
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 20_000);
        StorageTestData.Execute(DatabasePath, "DELETE FROM Samples WHERE ID <= 5000");
        StorageTestData.CheckpointedBytes(DatabasePath);
        var crashed = Path.Combine(_directory, "crashed.db");
        using (StorageTestData.KeepOpen(DatabasePath))
        {
            Assert.True(DatabaseMigrator.EnableIncrementalVacuum(DatabasePath));
            File.Copy(DatabasePath, crashed);
            File.Copy(DatabasePath + "-wal", crashed + "-wal");
        }

        using (var wal = File.OpenWrite(crashed + "-wal"))
        {
            Assert.True(wal.Length > 1_000_000, "Arrangement: the rewrite is not in the WAL.");
            wal.SetLength((long)(wal.Length * writtenPart));
        }

        Assert.Equal("ok", StorageTestData.Scalar(crashed, "PRAGMA integrity_check"));
        Assert.Equal(mode, StorageTestData.AutoVacuum(crashed));
        Assert.Equal(15_000L, StorageTestData.Scalar(crashed, "SELECT COUNT(*) FROM Samples"));
    }

    /// <summary>
    /// The rewrite keeps every sample ID and the next one. The gap guard stores sample IDs
    /// (<c>PreviousLastSampleId</c>), so a renumbered row would break it.
    /// </summary>
    [Fact]
    public void TheRewrite_KeepsEverySampleIdAndTheNextOne()
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 5_000);
        StorageTestData.StoreSession(DatabasePath, id: 2, samples: 5_000);
        StorageTestData.Execute(DatabasePath, "DELETE FROM Samples WHERE LoggingSessionID = 1");
        const string Ids = "SELECT COUNT(*) || ':' || MIN(ID) || ':' || MAX(ID) || ':' || SUM(ID) FROM Samples";
        const string Next = "SELECT seq FROM sqlite_sequence WHERE name = 'Samples'";
        var idsBefore = StorageTestData.Scalar(DatabasePath, Ids);
        var nextBefore = StorageTestData.Scalar(DatabasePath, Next);

        Assert.True(DatabaseMigrator.EnableIncrementalVacuum(DatabasePath));

        Assert.Equal(idsBefore, StorageTestData.Scalar(DatabasePath, Ids));
        Assert.Equal(nextBefore, StorageTestData.Scalar(DatabasePath, Next));
    }

    private (long WithLarge, long LargeBytes) StoreSmallAndLargeSession()
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 1_000);
        var withoutLarge = StorageTestData.CheckpointedBytes(DatabasePath);
        StorageTestData.StoreSession(DatabasePath, id: 2, samples: LargeSession);
        var withLarge = StorageTestData.CheckpointedBytes(DatabasePath);
        return (withLarge, withLarge - withoutLarge);
    }

    /// <summary>
    /// The main file and the WAL together end at most 20% of the deleted session above the size
    /// without it: most of the deleted data is given back.
    /// </summary>
    private void AssertGaveBack(long withLarge, long largeBytes)
    {
        Assert.True(largeBytes > 8 * 1024 * 1024, $"Arrangement: the large session took only {largeBytes} bytes.");
        var after = StorageTestData.FileBytes(DatabasePath);
        Assert.True(after <= withLarge - (largeBytes * 8 / 10),
            $"After the delete the database and its WAL hold {after:N0} bytes. With the session they held "
            + $"{withLarge:N0}, and the session took {largeBytes:N0}, so at least 80% of that must be given back.");
    }

    /// <summary>Waits for the pass that the delete started, and for one more as the start-up asks for it.</summary>
    private Task PurgeEnds() => Repository().WhenDeletedSamplesRemoved().WaitAsync(Timeout);

    private static DeletedSamplePurge.IdleStore Idle(SessionStoreGate gate) => new(gate, () => false);

    /// <summary>Starts a pass, and holds it where its rewrite has the store and can be told to stop.</summary>
    private (Task Pass, ManualResetEventSlim MayEnd) StartRewrite()
    {
        var gate = new SessionStoreGate();
        var started = new ManualResetEventSlim();
        var mayEnd = new ManualResetEventSlim();
        var pass = Repository().WhenDeletedSamplesRemoved(new DeletedSamplePurge.IdleStore(gate, () =>
        {
            started.Set();
            Assert.True(mayEnd.Wait(Timeout));
            return false;
        }));
        Assert.True(started.Wait(Timeout), "The rewrite never started.");
        _rewriteStopped = () => gate.RunningRewrite?.Stopping.IsCancellationRequested == true;
        return (pass, mayEnd);
    }

    private Func<bool> _rewriteStopped = () => false;

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition never held.");
            await Task.Delay(10);
        }
    }

    private SessionDataRepository Repository() => new(TestDatabase.Contexts(DatabasePath), _logger);

    private static LoggingSessionListViewModel ListViewModel(Host host) =>
        new(host,
            () => TestDatabase.Contexts(host.DatabasePath),
            host.DatabasePath,
            new RecordingAppLogger());

    /// <summary>The list host, with a real delete through <see cref="SessionDataRepository"/>.</summary>
    private sealed class Host(string databasePath, params LoggingSession[] sessions) : ILoggingSessionListHost
    {
        internal string DatabasePath { get; } = databasePath;

        internal List<string> MessagesShown { get; } = [];

        public ObservableCollection<LoggingSession> LoggingSessions { get; } = new(sessions);

        public LoggingSession SelectedLoggingSession { set { } }

        public bool IsLoggedDataBusy { set { } }

        public string LoggedDataBusyReason { set { } }

        public bool IsLoggingSessionSettingsOpen { set { } }

        public LoggingSession? DisplayedSession => null;

        public bool IsLoggingActive { get; init; }

        public bool IsSavingSession { get; init; }

        public SessionStoreGate SessionStore { get; } = new();

        public void NotifyLoggingSessionsChanged() { }

        public void DisplaySessionOnPlot(LoggingSession session) { }

        public void DeleteSessionFromDatabase(LoggingSession session) =>
            new SessionDataRepository(TestDatabase.Contexts(DatabasePath), new RecordingAppLogger()).DeleteSession(session);

        public void ClearPlot() { }

        public void SuspendConsumer() { }

        public void ResumeConsumer() { }

        public void ClearBuffer() { }

        public void DiscardPendingBatch() { }

        public Task ShowExportDialogForSessionAsync(int sessionId) => Task.CompletedTask;

        public Task ShowExportDialogForSessionsAsync(IReadOnlyList<LoggingSession> sessions) => Task.CompletedTask;

        public Task<bool> ShowConfirmAsync(string title, string message, string affirmativeLabel, bool isDestructive) =>
            Task.FromResult(true);

        public Task ShowMessageAsync(string title, string message)
        {
            MessagesShown.Add($"{title}: {message}");
            return Task.CompletedTask;
        }
    }
}

/// <summary>Sessions with many samples, and the size of the files that hold them (#1039).</summary>
internal static class StorageTestData
{
    /// <summary>
    /// Stores a session through EF (so the database gives it its identity) and <paramref name="samples"/>
    /// rows of 16 channels in one statement, which is much faster than EF for 100,000 rows.
    /// </summary>
    internal static void StoreSession(string databasePath, int id, int samples)
    {
        using (var context = TestDatabase.Contexts(databasePath).CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession(id, $"Session_{id}")
            {
                SessionStart = new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Local).AddHours(id),
                SampleCount = samples,
            });
            context.SaveChanges();
        }

        Execute(databasePath,
            "WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < " + (samples - 1) + ") "
            + "INSERT INTO Samples (LoggingSessionID, Value, TimestampTicks, DeviceName, ChannelName, DeviceSerialNo, Color, Type) "
            + $"SELECT {id}, i * 0.001, 639000000000000000 + i * 10000, '', 'AI' || (i % 16), 'SERIAL-A', '#FF0288D1', 0 FROM n;");
    }

    /// <summary>The session as a list holds it after a load: read through EF, untracked.</summary>
    internal static LoggingSession LoadListed(string databasePath, int id)
    {
        using var context = TestDatabase.Contexts(databasePath).CreateDbContext();
        return context.Sessions.AsNoTracking().Single(s => s.ID == id);
    }

    /// <summary>The main file plus its WAL, in bytes.</summary>
    internal static long FileBytes(string databasePath) =>
        new FileInfo(databasePath).Length
        + (File.Exists(databasePath + "-wal") ? new FileInfo(databasePath + "-wal").Length : 0);

    /// <summary>The size after the WAL is copied into the main file and cut to zero bytes.</summary>
    internal static long CheckpointedBytes(string databasePath)
    {
        Execute(databasePath, "PRAGMA wal_checkpoint(TRUNCATE);");
        return FileBytes(databasePath);
    }

    /// <summary>0 for no auto-vacuum (every database before #1039), 2 for incremental.</summary>
    internal static long AutoVacuum(string databasePath) => (long)Scalar(databasePath, "PRAGMA auto_vacuum")!;

    /// <summary>
    /// A connection that stays open, as the app's pool keeps one: while it is open, SQLite does not
    /// delete the WAL when the other connections close.
    /// </summary>
    internal static IDisposable KeepOpen(string databasePath)
    {
        var connection = new SqliteConnection(TestDatabase.ConnectionString(databasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Sessions";
        command.ExecuteScalar();
        return connection;
    }

    internal static void Execute(string databasePath, string sql)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(databasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    internal static object? Scalar(string databasePath, string sql)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(databasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
