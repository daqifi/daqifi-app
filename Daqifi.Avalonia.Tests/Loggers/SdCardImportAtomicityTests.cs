using System.Runtime.CompilerServices;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// What an SD card import leaves in the database when it does not finish.
///
/// <para>The import was never atomic: <c>ImportedSessionStore.Create</c> commits the <c>Sessions</c> row before
/// a single sample is parsed, and every 1,000-sample batch commits in its own transaction. Nothing
/// recorded that an import had started, so a parser that threw part way through a truncated file
/// left a committed session plus however many batches had landed — and because
/// <c>LoggingManager.LoadPersistedLoggingSessions</c> reloads whatever has samples, that fragment
/// came back at the next launch as an ordinary, complete-looking session. Neither half of that
/// crashed; the database simply said something untrue.</para>
///
/// <para>The other half of the same question is the zero-sample session. The importer deliberately
/// treated an empty log as a legitimate empty session and reported success, while the startup
/// purge deleted zero-sample rows without a word — two components disagreeing about whether such
/// a session exists. These tests pin the single answer: a persisted row always either has samples
/// or is being written right now.</para>
///
/// <para>Everything runs against a real SQLite file, migrated by the app's own migrator, because
/// the behaviour under test IS what is committed to that file.</para>
///
/// <para>Each test runs with both formats of the stored samples.</para>
/// </summary>
public abstract class SdCardImportAtomicityTests : IDisposable
{
    public sealed class InRows() : SdCardImportAtomicityTests(compact: false);

    public sealed class InChunks() : SdCardImportAtomicityTests(compact: true);

    private readonly bool _compact;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "sd-import-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    /// <summary>Fixed so nothing in a test depends on the wall clock.</summary>
    private static readonly DateTime SampleBase = new(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);

    private SdCardImportAtomicityTests(bool compact)
    {
        _compact = compact;
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(Factory(), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    #region A failed import

    [Fact]
    public async Task An_import_that_throws_after_committing_samples_keeps_them_and_flags_the_session()
    {
        var importer = NewImporter();

        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportSessionAsync(
            Log("log_truncated.bin", ThrowAfter(SdCardSessionImporter.BatchSize)),
            progress: null,
            ct: CancellationToken.None));

        var persisted = Assert.Single(AllSessions());

        // The samples that did land are kept. The source file is truncated, so re-importing it
        // cannot produce them again — discarding them is the one outcome the user cannot undo.
        Assert.Equal(SdCardSessionImporter.BatchSize, SampleCountFor(persisted.ID));

        // And the session says so, which is the whole fix: before this, the row was
        // indistinguishable from a finished import on the next launch.
        Assert.Equal(SessionStatus.ImportFailed, persisted.Status);
        Assert.True(persisted.IsIncompleteImport);
        Assert.Equal(SdCardSessionImporter.BatchSize, persisted.SampleCount);
    }

    /// <summary>
    /// The batches grow with a long import, because the commits are most of its time. A log that
    /// stops still keeps all but a tenth, or all but one small batch.
    /// </summary>
    [Theory]
    [InlineData(2_500)]
    [InlineData(29_999)]
    [InlineData(150_000)]
    public async Task An_import_that_throws_late_keeps_nearly_all(int readings)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => NewImporter().ImportSessionAsync(
            Log("log_truncated.bin", ThrowAfter(readings)),
            progress: null,
            ct: CancellationToken.None));

        var persisted = Assert.Single(AllSessions());
        var lost = readings - SampleCountFor(persisted.ID);
        Assert.InRange(lost, 0, Math.Max(SdCardSessionImporter.BatchSize, readings / 10));
        Assert.Equal(readings - lost, persisted.SampleCount);
    }

    [Theory]
    [InlineData(0, 1_000)]
    [InlineData(10_000, 1_000)]
    [InlineData(50_000, 5_000)]
    [InlineData(50_000_000_000, 10_000)]
    public void A_batch_grows_with_the_import(long written, int next) =>
        Assert.Equal(next, SdCardSessionImporter.NextBatchSize(written));

    [Fact]
    public async Task An_import_that_throws_before_committing_anything_leaves_no_session_behind()
    {
        var importer = NewImporter();

        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportSessionAsync(
            Log("log_garbage.bin", ThrowAfter(0)),
            progress: null,
            ct: CancellationToken.None));

        // Nothing was written, so there is nothing to preserve and no marker worth showing: the
        // failure dialog is the report, and the database goes back to exactly how it was.
        Assert.Empty(AllSessions());
        Assert.Equal(0, TotalSampleRows());
    }

    /// <summary>
    /// A cancelled import is one the user stopped (#1252), and the log it came from is not
    /// changed, so a new import gets all of it. The batches it committed are removed with its
    /// session: a fragment the user did not ask for is only a row to delete.
    /// </summary>
    [Fact]
    public async Task A_cancelled_import_leaves_no_session_behind_even_after_a_committed_batch()
    {
        var importer = NewImporter();
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importer.ImportSessionAsync(
            Log("log_cancelled.bin", CancelAfter(SdCardSessionImporter.BatchSize, cts)),
            progress: null,
            ct: cts.Token));

        Assert.Empty(AllSessions());
        Assert.Equal(0, TotalSampleRows());
    }

    #endregion

    /// <summary>
    /// While an import runs, no copy of the app's startup cleanup may flag its row as abandoned
    /// (#510): the import holds the lease the cleanup needs alone, and lets go when it ends.
    /// </summary>
    [Fact]
    public async Task An_import_holds_the_import_lease_until_it_ends()
    {
        var importer = NewImporter();
        var reclaimableDuringImport = new List<bool>();

        async IAsyncEnumerable<SdCardLogEntry> Watched()
        {
            await foreach (var entry in Entries(3))
            {
                using (var reclaim = ImportLease.TryReclaim(DatabasePath))
                {
                    reclaimableDuringImport.Add(reclaim is not null);
                }

                yield return entry;
            }
        }

        await importer.ImportSessionAsync(Log("log_watched.bin", Watched()), progress: null, ct: CancellationToken.None);

        // Every read during the import, including the one that measures the log's width (#800).
        Assert.NotEmpty(reclaimableDuringImport);
        Assert.All(reclaimableDuringImport, Assert.False);
        using var after = ImportLease.TryReclaim(DatabasePath);
        Assert.NotNull(after);
    }

    #region A successful import

    [Fact]
    public async Task A_completed_import_leaves_a_session_that_is_marked_complete()
    {
        var importer = NewImporter();

        var result = await importer.ImportSessionAsync(
            Log("log_good.bin", Entries(12)),
            progress: null,
            ct: CancellationToken.None);

        Assert.True(result.SessionPersisted);
        Assert.Equal(12, result.SamplesImported);

        var persisted = Assert.Single(AllSessions());
        Assert.Equal(SessionStatus.Complete, persisted.Status);
        Assert.False(persisted.IsIncompleteImport);
        Assert.Equal(12, persisted.SampleCount);
        Assert.Equal(12, SampleCountFor(persisted.ID));

        using var context = Factory().CreateDbContext();
        Assert.Equal([_compact], context.AreCompact());
        Assert.Equal(Enumerable.Range(0, 12).Select(i => i * 0.5), context.AllSamples().Select(sample => sample.Value));
    }

    #endregion

    #region A log with nothing in it

    /// <summary>
    /// The second half of the ticket. A 0-byte log is what an interrupted logging session leaves
    /// on a FAT card, and the importer treats it as a legitimate empty file on purpose — but every
    /// reader of the Sessions table filters zero-sample rows out and the startup purge deletes
    /// them, so persisting one meant reporting a successful import of a session that silently
    /// vanished at the next launch. Now nothing is persisted and the caller is told the count.
    /// </summary>
    [Fact]
    public async Task An_empty_log_persists_no_session_and_reports_no_samples()
    {
        var importer = NewImporter();

        var result = await importer.ImportSessionAsync(
            Log("log_empty.bin", Entries(0)),
            progress: null,
            ct: CancellationToken.None);

        Assert.Equal(0, result.SamplesImported);
        Assert.False(result.SessionPersisted);
        Assert.Empty(AllSessions());
    }

    #endregion

    #region Other sessions

    /// <summary>
    /// The import touches exactly one <c>Sessions</c> row: its own. Two imports of one file share
    /// a session name, so anything that selected rows by name — which is what the removed
    /// overwrite option did — could reach a concurrent import's row and destroy the batches it had
    /// already committed. Nothing selects by name any more, and this says so from the outside.
    /// </summary>
    [Fact]
    public async Task An_import_leaves_a_session_another_import_is_writing_alone()
    {
        var importer = NewImporter();

        // A concurrent import of the same file: its row exists, marked Importing, with samples
        // already committed against it.
        var inFlight = InsertSession(Factory(), id: 900, status: SessionStatus.Importing,
            name: "SD Import - log_good");
        InsertSampleRow(loggingSessionId: 900);

        var result = await importer.ImportSessionAsync(
            Log("log_good.bin", Entries(3)), progress: null, ct: CancellationToken.None);

        Assert.NotEqual(inFlight, result.Session.ID);

        var survivors = AllSessions().Select(s => s.ID).ToList();
        Assert.Contains(inFlight, survivors);
        Assert.Contains(result.Session.ID, survivors);
        Assert.Equal(1, SampleCountFor(inFlight));
    }

    /// <summary>
    /// And the same for an import that ends badly: the row it removes, or flags, is its own. An
    /// earlier session of the same name keeps its samples either way.
    /// </summary>
    [Fact]
    public async Task An_import_that_fails_leaves_an_earlier_session_of_the_same_name_alone()
    {
        var importer = NewImporter();

        var original = await importer.ImportSessionAsync(
            Log("log_good.bin", Entries(4)), progress: null, ct: CancellationToken.None);

        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportSessionAsync(
            Log("log_good.bin", ThrowAfter(0)), progress: null, ct: CancellationToken.None));

        var survivor = Assert.Single(AllSessions());
        Assert.Equal(original.Session.ID, survivor.ID);
        Assert.Equal(SessionStatus.Complete, survivor.Status);
        Assert.Equal(4, SampleCountFor(survivor.ID));
    }

    /// <summary>
    /// Re-importing a file adds a second session rather than replacing the first complete one. That is what the
    /// app has always done — the UI offers no overwrite, and the option that could have asked for
    /// one was never set by any caller — and it is stated here so a future change to
    /// <c>ImportedSessionStore.Create</c> cannot make it silently destructive.
    /// </summary>
    [Fact]
    public async Task Importing_the_same_file_twice_keeps_both_sessions()
    {
        var importer = NewImporter();

        var first = await importer.ImportSessionAsync(
            Log("log_good.bin", Entries(4)), progress: null, ct: CancellationToken.None);

        var second = await importer.ImportSessionAsync(
            Log("log_good.bin", Entries(7)), progress: null, ct: CancellationToken.None);

        Assert.NotEqual(first.Session.ID, second.Session.ID);
        // Only #777's note that nothing names the channels of a log with no record and no device.
        Assert.Equal(SdCardImportGuidance.AnalogNamesByPosition, second.OutcomeGuidance);

        // The names are read from the saved rows, not from the in-memory sessions: the importer
        // updates those through a dispatcher post, which this host may or may not have run yet
        // (review of PR #792). Both rows carry the same name, with #777's mark.
        var saved = AllSessions();
        Assert.Equal([first.Session.ID, second.Session.ID], saved.Select(s => s.ID));
        Assert.All(saved, s => Assert.Equal(
            "SD Import - log_good" + SdCardSessionImporter.NamesByPositionSuffix, s.Name));
        Assert.Equal(4, SampleCountFor(first.Session.ID));
        Assert.Equal(7, SampleCountFor(second.Session.ID));
        Assert.Equal(11, TotalSampleRows());
    }

    #endregion

    #region What a reload does with the result

    /// <summary>
    /// The trap the two halves set for each other: flagging a failed import is pointless if the
    /// startup purge then deletes the flag. It does not, because the row it flags has samples —
    /// and the row it would delete is the one no import kept.
    /// </summary>
    [Fact]
    public async Task A_reload_lists_the_flagged_fragment_instead_of_deleting_or_normalising_it()
    {
        var factory = Factory();
        var importer = NewImporter();

        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportSessionAsync(
            Log("log_truncated.bin", ThrowAfter(SdCardSessionImporter.BatchSize)),
            progress: null,
            ct: CancellationToken.None));

        var loaded = NewManager(factory).LoadPersistedLoggingSessions();

        var session = Assert.Single(loaded);
        Assert.Equal(SessionStatus.ImportFailed, session.Status);
        Assert.True(session.IsIncompleteImport);
    }

    /// <summary>
    /// The purge's own job, unchanged: a session row with no samples and no import behind it is
    /// litter from a logging session that was started and abandoned, and it still goes.
    /// </summary>
    [Fact]
    public void A_reload_still_purges_an_abandoned_empty_logging_session()
    {
        var factory = Factory();
        InsertSession(factory, id: 7, status: SessionStatus.Complete);

        var loaded = NewManager(factory).LoadPersistedLoggingSessions();

        Assert.Empty(loaded);
        Assert.Empty(AllSessions());
    }

    /// <summary>
    /// An import commits its row before the first sample, so for a moment it is a zero-sample row
    /// — exactly what the purge deletes. That hazard is why the mobile pane got a read-only
    /// snapshot variant; the status test makes it impossible rather than merely avoided by which
    /// method a caller happens to pick.
    /// </summary>
    [Fact]
    public void A_reload_does_not_purge_a_row_an_import_is_still_writing()
    {
        var factory = Factory();
        InsertSession(factory, id: 3, status: SessionStatus.Importing);

        NewManager(factory).LoadPersistedLoggingSessions();

        Assert.Single(AllSessions());
    }

    /// <summary>
    /// The case no catch block can cover: the process was killed mid-import, so nothing ran to
    /// record the failure. A row still marked as importing when the app starts is that, and the
    /// samples it did land must not come back looking like a finished session.
    /// </summary>
    [Fact]
    public void A_reload_flags_a_session_left_mid_import_by_a_process_that_died()
    {
        var factory = Factory();
        InsertSession(factory, id: 4, status: SessionStatus.Importing);
        InsertSampleRow(loggingSessionId: 4);

        var loaded = NewManager(factory).LoadPersistedLoggingSessions();

        Assert.Equal(SessionStatus.ImportFailed, Assert.Single(loaded).Status);
        Assert.Equal(SessionStatus.ImportFailed, Assert.Single(AllSessions()).Status);
    }

    #endregion

    #region Session IDs

    /// <summary>
    /// The importer used to allocate <c>MAX(Sessions.ID) + 1</c>, the narrow version
    /// <c>LoggingManager</c>'s own comment warns against: an ID orphan rows still reference, whose
    /// reuse makes the composite primary key on <c>SessionDeviceMetadata</c> reject the insert.
    /// Both now go through <see cref="SessionIdAllocator"/>.
    /// </summary>
    [Fact]
    public async Task An_import_does_not_reuse_an_id_that_orphan_sample_rows_still_reference()
    {
        // No Sessions row anywhere, so MAX(Sessions.ID) + 1 would hand out 0 and collide.
        InsertSampleRow(loggingSessionId: 41);

        var importer = NewImporter();
        var result = await importer.ImportSessionAsync(
            Log("log_good.bin", Entries(3)),
            progress: null,
            ct: CancellationToken.None);

        Assert.Equal(42, result.Session.ID);
    }

    #endregion

    #region Fixtures

    /// <summary>
    /// A parsed log with no device configuration, so the importer discovers one analog channel
    /// from the first entry and each entry becomes exactly one <c>Samples</c> row — which is what
    /// lets a test say "fail after one committed batch" in units of entries.
    /// </summary>
    private static SdCardLogSession Log(string fileName, IAsyncEnumerable<SdCardLogEntry> samples) =>
        new(fileName, SampleBase, deviceConfig: null, samples);

    private static SdCardLogEntry Entry(int index) =>
        new SdCardLogEntry { Timestamp = SampleBase.AddMilliseconds(index), AnalogValues = [index * 0.5], DigitalData = 0u, AnalogTimestamps = null, SourceAnalogValueUnit = SdCardAnalogValueUnit.Volts };

    private static async IAsyncEnumerable<SdCardLogEntry> Entries(
        int count,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            yield return Entry(i);
            await Task.Yield();
        }
    }

    /// <summary>What a truncated or garbage log does: entries, and then the parser gives up.</summary>
    private static async IAsyncEnumerable<SdCardLogEntry> ThrowAfter(
        int count,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var entry in Entries(count, ct))
        {
            yield return entry;
        }

        await Task.Yield();
        throw new InvalidDataException("The log ends part way through a message.");
    }

    /// <summary>The user pressing cancel once some of the file has been read.</summary>
    private static async IAsyncEnumerable<SdCardLogEntry> CancelAfter(
        int count,
        CancellationTokenSource cts,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var entry in Entries(count, ct))
        {
            yield return entry;
        }

        await cts.CancelAsync();
        ct.ThrowIfCancellationRequested();
    }

    #endregion

    #region Database helpers

    private IDbContextFactory<LoggingContext> Factory() => TestDatabase.Contexts(DatabasePath);

    private SdCardSessionImporter NewImporter() =>
        new(Factory(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, newRecordingsInChunks: () => _compact);

    private LoggingManager NewManager(IDbContextFactory<LoggingContext> factory) =>
        new(factory, Path.Combine(_directory, "DAQifiProfilesConfiguration.xml"));

    private List<LoggingSession> AllSessions()
    {
        using var context = Factory().CreateDbContext();
        return context.Sessions.AsNoTracking().OrderBy(s => s.ID).ToList();
    }

    private long SampleCountFor(int sessionId)
    {
        using var context = Factory().CreateDbContext();
        return context.AllSamples().LongCount(s => s.LoggingSessionID == sessionId);
    }

    private long TotalSampleRows()
    {
        using var context = Factory().CreateDbContext();
        return context.AllSamples().LongCount();
    }

    private static int InsertSession(
        IDbContextFactory<LoggingContext> factory,
        int id,
        SessionStatus status,
        string? name = null)
    {
        using var context = factory.CreateDbContext();
        context.Sessions.Add(new LoggingSession(id, name ?? $"Session_{id}") { Status = status });
        context.SaveChanges();
        return id;
    }

    /// <summary>
    /// One <c>Samples</c> row against the given session id, with foreign keys off for the
    /// duration. That is what lets a test write an ORPHAN — a sample whose session does not exist,
    /// which is what a crash, or a delete that ran without SQLite foreign keys enabled, leaves
    /// behind and the schema would normally forbid. It is also used to give an existing session
    /// some data without going through an import.
    /// </summary>
    private void InsertSampleRow(int loggingSessionId)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();

        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=OFF";
        pragma.ExecuteNonQuery();

        using var insert = connection.CreateCommand();
        insert.CommandText =
            "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) " +
            "VALUES ($id, 'AI0', 'Nq1', 'SERIAL-A', '#FFD32F2F', 0, 1.0, 0)";
        insert.Parameters.AddWithValue("$id", loggingSessionId);
        insert.ExecuteNonQuery();
    }

    #endregion
}
