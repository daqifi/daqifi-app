using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// #1138: deleting a 10-minute 16-channel 1 kHz session (9.6 million samples) held the Logged Data
/// pane for 18 s, because the delete removed every sample in its transaction. Now the delete removes
/// the session row at once, and <see cref="DeletedSamplePurge"/> removes the samples in the background,
/// in batches.
/// </summary>
/// <remarks>
/// A session is seeded with more than four batches of samples, so the background purge pauses at
/// least four times (<see cref="DeletedSamplePurge.PauseBetweenBatches"/>, 800 ms in all) before the
/// last sample goes. A check made just after the delete returns therefore sees samples that the
/// delete did not remove itself.
/// </remarks>
public sealed class DeleteSessionInBackgroundTests : IDisposable
{
    private const int LargeSession = (DeletedSamplePurge.BatchSize * 4) + 1_000;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "delete-background-" + Guid.NewGuid().ToString("N"));

    private readonly RecordingAppLogger _logger = new();

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    private IDbContextFactory<LoggingContext> Contexts => TestDatabase.Contexts(DatabasePath);

    public DeleteSessionInBackgroundTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(Contexts, DatabasePath);
        DatabaseMigrator.EnableWriteAheadLog(DatabasePath);
    }

    public void Dispose()
    {
        // No purge may still have the file open when the folder goes.
        DeletedSamplePurge.Stop(DatabasePath);
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// The defect: when the delete returns, the session row and its metadata are gone (so no list
    /// shows it), but the samples are not removed in the delete. The background purge then removes
    /// them all, and only them.
    /// </summary>
    [Fact]
    public async Task ADelete_RemovesTheRowAtOnce_AndTheSamplesInTheBackground()
    {
        StoreSession(1, samples: 1_000);
        StoreSession(2, samples: LargeSession);
        var repository = new SessionDataRepository(Contexts, _logger);

        repository.DeleteSession(LoadListed(2));

        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM Sessions WHERE ID = 2"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM SessionDeviceMetadata WHERE LoggingSessionID = 2"));
        Assert.True((long)Scalar("SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 2")! > 0,
            "The delete removed the samples in its own transaction: that is the 18 s wait of #1138.");
        Assert.Equal(1L, Scalar($"SELECT COUNT(*) FROM {DeletedSamplePurge.PendingTable} WHERE LoggingSessionID = 2"));

        await repository.WhenDeletedSamplesRemoved().WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 2"));
        Assert.Equal(1_000L, Scalar("SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 1"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM Sessions WHERE ID = 1"));
        Assert.Equal(0L, Scalar($"SELECT COUNT(*) FROM {DeletedSamplePurge.PendingTable}"));
        Assert.Null(Scalar("PRAGMA foreign_key_check"));
        Assert.Empty(_logger.Errors);
        Assert.Empty(_logger.Warnings);
    }

    /// <summary>
    /// While the samples wait for the purge, a new session does not get their ID: it would show them
    /// as its own, and the purge would not remove them.
    /// </summary>
    [Fact]
    public void ANewSession_DoesNotTakeTheIdOfSamplesThatWaitForThePurge()
    {
        StoreSession(1, samples: 1_000);
        StoreSession(2, samples: LargeSession);

        new SessionDataRepository(Contexts, _logger).DeleteSession(LoadListed(2));

        using var context = Contexts.CreateDbContext();
        Assert.Equal(3, SessionIdAllocator.NextSessionId(context));
    }

    /// <summary>
    /// A quit during the purge: the row is gone, the record stays, and samples stay. The start-up
    /// request (<c>App</c> calls <see cref="DeletedSamplePurge.Request"/>) removes them, so the space
    /// is not kept for ever. Samples with no row and no record are not the user's delete (a crash
    /// before #1138, say), so they stay (Codex review of #1138).
    /// </summary>
    [Fact]
    public async Task TheStartUpRequest_RemovesTheSamplesOfARecordedDelete_AndKeepsOtherOrphans()
    {
        StoreSession(1, samples: 1_000);
        StoreSession(2, samples: 3_000);
        StoreSession(3, samples: 2_000);
        StoreSession(4, samples: 1_500);
        LeaveAsAQuitDuringThePurgeLeavesIt(1, 3);
        Execute("PRAGMA foreign_keys = OFF; DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID = 4; DELETE FROM Sessions WHERE ID = 4;");

        await DeletedSamplePurge.Request(Contexts, _logger).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM Samples WHERE LoggingSessionID IN (1, 3)"));
        Assert.Equal(3_000L, Scalar("SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 2"));
        Assert.Equal(1_500L, Scalar("SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 4"));
        Assert.Equal(0L, Scalar($"SELECT COUNT(*) FROM {DeletedSamplePurge.PendingTable}"));
    }

    /// <summary>
    /// The purge on a database where no delete ever ran (no record table): nothing to do, and the
    /// samples of a session with no row stay.
    /// </summary>
    [Fact]
    public async Task ThePurge_WithNoRecordedDelete_RemovesNothing()
    {
        StoreSession(1, samples: 1_000);
        Execute("PRAGMA foreign_keys = OFF; DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID = 1; DELETE FROM Sessions WHERE ID = 1;");

        await DeletedSamplePurge.Request(Contexts, _logger).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(1_000L, Scalar("SELECT COUNT(*) FROM Samples"));
        Assert.Empty(_logger.Warnings);
    }

    /// <summary>The purge never removes the samples of a session that has its row.</summary>
    [Fact]
    public async Task ThePurge_KeepsTheSamplesOfEverySessionWithARow()
    {
        StoreSession(1, samples: 1_000);
        StoreSession(2, samples: 2_000);

        await DeletedSamplePurge.Request(Contexts, _logger).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(3_000L, Scalar("SELECT COUNT(*) FROM Samples"));
    }

    /// <summary>
    /// The guard in the batch itself: a new session can take the ID between the purge's check and its
    /// batch. With a row at the ID, a batch deletes nothing.
    /// </summary>
    [Fact]
    public void ABatch_DeletesNothingWhileASessionRowHasTheId()
    {
        StoreSession(2, samples: 2_000);
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();

        Assert.Equal(0, DeletedSamplePurge.DeleteBatch(connection, 2));
        Assert.Equal(2_000L, Scalar("SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 2"));

        Execute("PRAGMA foreign_keys = OFF; DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID = 2; DELETE FROM Sessions WHERE ID = 2;");

        Assert.Equal(2_000, DeletedSamplePurge.DeleteBatch(connection, 2));
    }

    /// <summary>
    /// DELETE ALL stops the purge before it moves the file: <see cref="DeletedSamplePurge.Stop"/>
    /// returns with the pass ended part of the way. A later request removes the rest.
    /// </summary>
    [Fact]
    public async Task Stop_EndsThePass_AndALaterRequestRemovesTheRest()
    {
        StoreSession(2, samples: LargeSession);
        LeaveAsAQuitDuringThePurgeLeavesIt(2);

        var pass = DeletedSamplePurge.Request(Contexts, _logger);
        DeletedSamplePurge.Stop(DatabasePath);

        Assert.True(pass.IsCompleted);
        Assert.True((long)Scalar("SELECT COUNT(*) FROM Samples")! > 0, "Stop let the pass run to its end.");

        await DeletedSamplePurge.Request(Contexts, _logger).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM Samples"));
    }

    /// <summary>
    /// Codex review of #1138: an export that reads a session after its delete, while the purge has
    /// removed part of the samples, saved the rest as a complete CSV. It must fail that session
    /// instead, and still export the others.
    /// </summary>
    [Fact]
    public async Task AnExport_OfASessionThatADeleteRemoves_FailsInsteadOfSavingAPart()
    {
        StoreSession(1, samples: 1_000);
        StoreSession(2, samples: 3_000);
        LeaveAsAQuitDuringThePurgeLeavesIt(2);
        Execute("DELETE FROM Samples WHERE ID IN (SELECT ID FROM Samples WHERE LoggingSessionID = 2 LIMIT 1000)");

        var deleted = new Daqifi.Desktop.Exporter.LoggingSessionSampleSource(new LoggingSession { ID = 2 }, Contexts);
        await Assert.ThrowsAsync<SessionDeletedException>(async () =>
        {
            await foreach (var _ in deleted.StreamSamplesAsync()) { }
        });

        var kept = 0;
        await foreach (var _ in new Daqifi.Desktop.Exporter.LoggingSessionSampleSource(new LoggingSession { ID = 1 }, Contexts).StreamSamplesAsync())
        {
            kept++;
        }
        Assert.Equal(1_000, kept);
    }

    /// <summary>The same for the plot: a removed session loads as empty, not as a part of itself.</summary>
    [Fact]
    public void ThePlotLoads_OfASessionThatADeleteRemoves_LoadNothing()
    {
        StoreSession(1, samples: 1_000);
        StoreSession(2, samples: 3_000);
        LeaveAsAQuitDuringThePurgeLeavesIt(2);
        Execute("DELETE FROM Samples WHERE ID IN (SELECT ID FROM Samples WHERE LoggingSessionID = 2 LIMIT 1000)");
        var repository = new SessionDataRepository(Contexts, _logger);

        Assert.True(repository.LoadInitialSession(2).IsEmpty);
        Assert.Null(repository.LoadSampledData(2, 16, new()));

        var live = repository.LoadInitialSession(1);
        Assert.Equal(16, live.Channels.Count);
    }

    /// <summary>
    /// The mechanism: a read that found the row keeps its snapshot, so a delete and a whole purge
    /// that run during it do not take samples away from it.
    /// </summary>
    [Fact]
    public async Task AReadThatFoundTheRow_SeesEverySample_WhileTheDeleteAndThePurgeRun()
    {
        StoreSession(2, samples: 3_000);
        using var reader = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        reader.Open();

        using (var snapshot = SessionDataRepository.TryBeginSessionSnapshot(reader, 2))
        {
            Assert.NotNull(snapshot);

            var repository = new SessionDataRepository(Contexts, _logger);
            repository.DeleteSession(LoadListed(2));

            // Not the end of the pass: that waits for this reader, to cut the WAL (#1039).
            var deadline = DateTime.UtcNow.AddMinutes(1);
            while (!Equals(Scalar("SELECT COUNT(*) FROM Samples"), 0L))
            {
                Assert.True(DateTime.UtcNow < deadline, "The purge did not end.");
                await Task.Delay(20);
            }

            using var count = reader.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 2";
            Assert.Equal(3_000L, count.ExecuteScalar());
        }

        Assert.Null(SessionDataRepository.TryBeginSessionSnapshot(reader, 2));
    }

    /// <summary>
    /// What a delete commits before its purge (row, metadata, the record), with the samples left:
    /// the state a quit during the purge leaves.
    /// </summary>
    private void LeaveAsAQuitDuringThePurgeLeavesIt(params int[] ids)
    {
        var list = string.Join(", ", ids);
        Execute($"PRAGMA foreign_keys = OFF; DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID IN ({list}); "
                + $"DELETE FROM Sessions WHERE ID IN ({list}); "
                + $"CREATE TABLE IF NOT EXISTS {DeletedSamplePurge.PendingTable} (LoggingSessionID INTEGER NOT NULL PRIMARY KEY); "
                + $"INSERT INTO {DeletedSamplePurge.PendingTable} (LoggingSessionID) VALUES ({string.Join("), (", ids)});");
    }

    /// <summary>A session with its row, metadata and <paramref name="samples"/> rows, in one statement.</summary>
    private void StoreSession(int id, int samples)
    {
        using (var context = Contexts.CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession(id, $"Session {id}")
            {
                SessionStart = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Local).AddHours(id),
                SampleCount = samples,
            });
            context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
            {
                LoggingSessionID = id,
                DeviceSerialNo = "SERIAL-A",
                DeviceName = "Nq1",
                SamplingFrequencyHz = 1000,
            });
            context.SaveChanges();
        }

        Execute("WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < " + (samples - 1) + ") "
                + "INSERT INTO Samples (LoggingSessionID, Value, TimestampTicks, DeviceName, ChannelName, DeviceSerialNo, Color, Type) "
                + $"SELECT {id}, i * 0.001, 639000000000000000 + (i / 16) * 10000, 'Nq1', 'AI' || (i % 16), 'SERIAL-A', '#FF0288D1', 1 FROM n;");
    }

    /// <summary>The session as a list holds it after a load: read through EF, untracked.</summary>
    private LoggingSession LoadListed(int id)
    {
        using var context = Contexts.CreateDbContext();
        return context.Sessions.AsNoTracking().Single(s => s.ID == id);
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
