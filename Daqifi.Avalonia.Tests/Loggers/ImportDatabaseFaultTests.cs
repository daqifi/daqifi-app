using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// What an import leaves in the database, and what it tells the user, when the database refuses one
/// of its writes. A SQLite trigger refuses the write. The SD import and the import of a CSV export
/// use the same writes (<see cref="ImportedSessionStore"/>), so each rule that both have is tested for both.
/// </summary>
public sealed class ImportDatabaseFaultTests : IDisposable
{
    private const string Refuse = "BEGIN SELECT RAISE(ABORT, 'refused by the test'); END;";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "import-fault-" + Guid.NewGuid().ToString("N"));

    private readonly RecordingAppLogger _log = new();

    public ImportDatabaseFaultTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    /// <summary>
    /// The last update is refused: the rows stay, the session still says that it is not finished, on
    /// the row and on the session object, and the user is told.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_last_update_leaves_the_session_unfinished(bool csv)
    {
        Execute($"CREATE TRIGGER t BEFORE UPDATE OF Status ON Sessions {Refuse}");

        var result = await Import(csv, readings: 3);

        Assert.False(result.SessionPersisted);
        Assert.Equal(3, result.SamplesImported);
        Assert.Contains(SdCardImportGuidance.SessionNotFinished, result.OutcomeGuidance, StringComparison.Ordinal);
        Assert.Equal(SessionStatus.Importing, result.Session.Status);
        Assert.Equal(SessionStatus.Importing, Assert.Single(Sessions()).Status);
        Assert.Equal(3, SampleCount());
        Assert.Equal([$"Failed to record the outcome of the import into session {result.Session.ID}"], _log.Errors);
    }

    /// <summary>Another process removed the session while its samples were written.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_that_is_gone_is_not_reported_as_stored(bool csv)
    {
        Execute(
            $"CREATE TRIGGER t AFTER INSERT ON Samples BEGIN DELETE FROM {SampleChunkStore.ChannelTable}; " +
            $"DELETE FROM {SampleChunkStore.ChunkTable}; DELETE FROM Sessions; END;");

        var result = await Import(csv, readings: 1);

        Assert.False(result.SessionPersisted);
        Assert.Contains(SdCardImportGuidance.SessionNotFinished, result.OutcomeGuidance, StringComparison.Ordinal);
        Assert.Empty(Sessions());
        // The user can delete a session, so this is a warning, with no exception to report.
        Assert.Contains(
            $"Session {result.Session.ID} was gone by the time its import finished; 1 sample(s) may be left without a session.",
            _log.Warnings);
        Assert.Empty(_log.Errors);
    }

    /// <summary>An import with no samples cannot remove its row: the user is told that an entry can show.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_removal_is_told_to_the_user(bool csv)
    {
        Execute($"CREATE TRIGGER t BEFORE DELETE ON Sessions {Refuse}");

        var result = await Import(csv, readings: 0);

        Assert.False(result.SessionPersisted);
        Assert.Equal(
            SdCardImportGuidance.NothingStored(
                csv ? "The file contained no samples" : "The log contained no samples", entryRemoved: false),
            result.OutcomeGuidance);
        Assert.Single(Sessions());
        // The device row of a CSV import goes in the same transaction as its session, so it stays too.
        Assert.Equal(csv ? 1 : 0, DeviceRows().Count);
        Assert.Equal([$"Failed to remove session(s) {result.Session.ID} left behind by an import"], _log.Errors);
    }

    /// <summary>
    /// The database refuses a reading of a CSV export. With a batch before it the session keeps that batch and
    /// says that it is incomplete. Without one nothing is left.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(SdCardSessionImporter.BatchSize)]
    public async Task A_refused_batch_of_a_csv_keeps_the_batches_before_it(int refusedReading)
    {
        RefuseSamples(after: refusedReading);
        var path = Path.Combine(_directory, "export.csv");
        var start = new DateTimeOffset(2026, 12, 22, 10, 15, 0, TimeSpan.Zero);
        File.WriteAllLines(path, ["Time,AI0 (V)", .. Enumerable.Range(0, refusedReading + 5).Select(i => $"{start.AddSeconds(i):O},{i}")]);

        await Assert.ThrowsAnyAsync<Exception>(() => Importer().ImportFromFileAsync(path));

        Assert.Equal(refusedReading, SampleCount());
        Assert.Equal(
            refusedReading == 0 ? [] : [(SessionStatus.ImportFailed, (long?)refusedReading)],
            Sessions().Select(session => (session.Status, session.SampleCount)));
        Assert.DoesNotContain(_log.Warnings, warning => warning.Contains("could not be stored", StringComparison.Ordinal));
    }

    /// <summary>Without its channel list a session only opens more slowly, so the import still completes.</summary>
    [Fact]
    public async Task A_refused_channel_list_does_not_stop_the_import()
    {
        Execute($"CREATE TRIGGER t BEFORE INSERT ON SessionDeviceMetadata {Refuse}");

        var result = await Import(csv: false, readings: 3);

        Assert.True(result.SessionPersisted);
        Assert.Equal(SessionStatus.Complete, Assert.Single(Sessions()).Status);
        Assert.Equal(3, SampleCount());
        Assert.Empty(result.Session.DeviceMetadata);
        Assert.Empty(_log.Errors);
        Assert.Single(_log.Warnings, w => w.StartsWith(
            $"Could not store the channel list of imported session {result.Session.ID}: ", StringComparison.Ordinal));
    }

    /// <summary>
    /// The marks of a batch commit with it or not at all (#801, #1345). The database refuses the
    /// samples, and then the removal of the session, so what the batch left of its marks can be read.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_batch_takes_its_marks_with_it(bool rawCounts)
    {
        RefuseSamples();
        Execute($"CREATE TRIGGER u BEFORE DELETE ON Sessions {Refuse}");

        await Assert.ThrowsAnyAsync<Exception>(() => ImportLog(
            readings: 3, rawCounts, new SdCardSessionImporter.ImportChannelHints(Scales: new Dictionary<int, string> { [0] = "x * 2" })));

        var session = Assert.Single(Sessions());
        Assert.Equal(SessionStatus.Importing, session.Status);
        Assert.False(session.AnalogValuesAreRawCounts);
        Assert.Empty(DeviceRows());
        Assert.Equal(0, SampleCount());
    }

    /// <summary>
    /// The other side of the same rule: when the import cannot do its last writes, the committed batch
    /// already says what its values are.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_committed_batch_has_its_marks(bool rawCounts)
    {
        // The list of the batch is the first row of its table; the one at the end is refused.
        Execute($"CREATE TRIGGER t BEFORE UPDATE OF Status ON Sessions {Refuse}");
        Execute($"CREATE TRIGGER u BEFORE DELETE ON SessionDeviceMetadata {Refuse}");

        await ImportLog(
            readings: 3, rawCounts, new SdCardSessionImporter.ImportChannelHints(Scales: new Dictionary<int, string> { [0] = "x * 2" }));

        Assert.Equal(rawCounts, Assert.Single(Sessions()).AnalogValuesAreRawCounts);
        var channel = Assert.Single(Assert.Single(DeviceRows()).ReadChannels());
        Assert.Equal(!rawCounts, channel.Scaled);
        Assert.Equal(3, SampleCount());
    }

    /// <summary>The user stopped the import while a full batch waited: that batch is not written.</summary>
    [Fact]
    public void A_cancelled_import_commits_no_batch()
    {
        var store = new ImportedSessionStore(TestDatabase.Contexts(DatabasePath), _log);
        var session = store.Create("SD Import - log", new DateTime(2026, 12, 22));
        var batch = new List<DataSample>
        {
            new() { LoggingSessionID = session.ID, ChannelName = "AI0", DeviceName = "Nq1", DeviceSerialNo = "S1", Color = "#FFFFFFFF" },
        };

        Assert.Throws<OperationCanceledException>(
            () => store.CommitBatch(session, batch, new CancellationToken(canceled: true), rawCounts: true));

        Assert.Equal(0, SampleCount());
        Assert.False(Assert.Single(Sessions()).AnalogValuesAreRawCounts);
    }

    /// <summary>
    /// A view shows the session object, so its changes are on the UI thread. The import does not wait
    /// for them, and the database has the result first.
    /// </summary>
    [Fact]
    public void The_end_of_an_import_changes_the_session_object_on_the_ui_thread()
    {
        var ui = new TestUiThread();
        var store = new ImportedSessionStore(TestDatabase.Contexts(DatabasePath), _log) { UiThread = ui };
        var session = store.Create("SD Import - log", new DateTime(2026, 12, 22));
        var changesOnUiThread = new List<bool>();
        session.PropertyChanged += (_, _) => changesOnUiThread.Add(ui.IsCurrent);

        Assert.True(store.Finish(session, samples: 3, SessionStatus.Complete, "Kiln", rawCounts: true));

        Assert.Equal((SessionStatus.Complete, "Kiln"), Sessions().Select(row => (row.Status, row.Name)).Single());
        Assert.Equal(SessionStatus.Importing, session.Status);

        ui.RunPosted();

        Assert.Equal((SessionStatus.Complete, "Kiln", 3L, true),
            (session.Status, session.Name, session.SampleCount, session.AnalogValuesAreRawCounts));
        Assert.NotEmpty(changesOnUiThread);
        Assert.DoesNotContain(false, changesOnUiThread);
        Assert.Empty(_log.Warnings);
    }

    private Task<SdCardImportResult> Import(bool csv, int readings)
    {
        if (!csv)
        {
            return ImportLog(readings, rawCounts: false);
        }

        var path = Path.Combine(_directory, "export.csv");
        File.WriteAllLines(path,
            ["Time,AI0 (V)", .. Enumerable.Range(0, readings).Select(i => $"2026-12-22T10:15:0{i}.0000000+00:00,{i}")]);
        return Importer().ImportFromFileAsync(path);
    }

    private Task<SdCardImportResult> ImportLog(
        int readings, bool rawCounts, SdCardSessionImporter.ImportChannelHints? hints = null) =>
        Importer().ImportSessionAsync(
            new SdCardLogSession("log_20261222_101500.bin", new DateTime(2026, 12, 22), null, Entries(readings, rawCounts)),
            progress: null, CancellationToken.None, hints);

    private SdCardSessionImporter Importer() => new(
        TestDatabase.Contexts(DatabasePath), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log,
        new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME)));

    private static async IAsyncEnumerable<SdCardLogEntry> Entries(int readings, bool rawCounts)
    {
        for (var i = 0; i < readings; i++)
        {
            yield return new SdCardLogEntry
            {
                Timestamp = new DateTime(2026, 12, 22).AddMilliseconds(i * 10),
                AnalogValues = [i],
                DigitalData = 0,
                AnalogTimestamps = null,
                SourceAnalogValueUnit = rawCounts ? SdCardAnalogValueUnit.RawAdcCodes : SdCardAnalogValueUnit.Volts,
            };
        }

        await Task.CompletedTask;
    }

    private void Execute(string sql)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        context.Database.ExecuteSqlRaw(sql);
    }

    private void RefuseSamples(int after = 0)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        context.RefuseSamples(after);
    }

    private List<LoggingSession> Sessions()
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return [.. context.Sessions.AsNoTracking()];
    }

    private List<SessionDeviceMetadata> DeviceRows()
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return [.. context.SessionDeviceMetadata.AsNoTracking()];
    }

    private int SampleCount()
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return context.AllSamples().Count;
    }
}
