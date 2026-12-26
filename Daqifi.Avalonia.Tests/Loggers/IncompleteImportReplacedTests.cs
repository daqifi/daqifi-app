using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// A complete import of a log from the SD card removes the incomplete imports of the same log (#1209), and
/// no other session: a session that goes by mistake is lost.
/// </summary>
public sealed class IncompleteImportReplacedTests : IDisposable
{
    private const string Serial = "4615";
    private const string Path1 = "P001/log_20261218_073052.bin";
    private static readonly DateTime Start = new(2026, 12, 18, 7, 30, 52);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "replace-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private bool _inChunks;

    public IncompleteImportReplacedTests()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(_contexts, path);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task A_complete_import_removes_the_incomplete_import_of_the_same_log()
    {
        var fragment = await ImportThatStops(Path1);
        Assert.Equal(SessionStatus.ImportFailed, fragment.Status);
        Assert.Equal((Serial, Path1), (fragment.SourceDeviceSerial, fragment.SourceLogPath));

        var result = await Import(Path1);

        var left = Assert.Single(Sessions());
        Assert.Equal((result.Session.ID, SessionStatus.Complete), (left.ID, left.Status));
        Assert.Equal([fragment.ID], result.ReplacedSessions.Select(s => s.ID));
        Assert.Contains(SdCardImportGuidance.IncompleteImportReplaced, result.OutcomeGuidance, StringComparison.Ordinal);

        // The samples go in the background.
        await WaitFor(() => SamplesOf(fragment.ID) == 0);
        Assert.Equal(result.SamplesImported, SamplesOf(result.Session.ID));
    }

    /// <summary>The setting can change between the import that stopped and the next one.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_format_of_the_samples_does_not_matter(bool fragmentInChunks, bool completeInChunks)
    {
        _inChunks = fragmentInChunks;
        var fragment = await ImportThatStops(Path1);
        Assert.Equal((fragmentInChunks, SdCardSessionImporter.BatchSize), (InChunks(fragment.ID), StoredReadings(fragment.ID)));

        _inChunks = completeInChunks;
        var result = await Import(Path1);

        Assert.Equal(result.Session.ID, Assert.Single(Sessions()).ID);
        Assert.Equal([fragment.ID], result.ReplacedSessions.Select(s => s.ID));
        await WaitFor(() => StoredReadings(fragment.ID) == 0);
        Assert.Equal((completeInChunks, result.SamplesImported), (InChunks(result.Session.ID), StoredReadings(result.Session.ID)));
    }

    /// <summary>The same rules as for rows: a reading that only the fragment has, or a count that is not its own, keeps it.</summary>
    [Theory]
    [InlineData(true, true, "value")]
    [InlineData(true, false, "value")]
    [InlineData(false, true, "value")]
    [InlineData(true, true, "count")]
    [InlineData(true, false, "count")]
    [InlineData(false, true, "count")]
    public async Task A_fragment_in_any_format_that_the_new_import_may_not_contain_stays(
        bool fragmentInChunks, bool completeInChunks, string different)
    {
        _inChunks = fragmentInChunks;
        var fragment = await ImportThatStops(Path1);
        if (different == "count") { Change(fragment.ID, s => s.SampleCount++); }

        _inChunks = completeInChunks;
        var result = await Import(Path1, change: (i, entry) =>
            different == "value" && i == 42 ? entry with { AnalogValues = [Math.BitIncrement(42.0)] } : entry);

        Assert.True(result.SessionPersisted);
        Assert.Equal([fragment.ID, result.Session.ID], Sessions().Select(s => s.ID));
        Assert.Empty(result.ReplacedSessions);
        Assert.Equal(SdCardSessionImporter.BatchSize, StoredReadings(fragment.ID));
    }

    /// <summary>The app ended during the import, so the row has no sample count.</summary>
    [Fact]
    public async Task A_fragment_with_no_stored_count_is_removed_too()
    {
        var fragment = await ImportThatStops(Path1);
        Change(fragment.ID, s => s.SampleCount = null);

        await Import(Path1);

        Assert.DoesNotContain(Sessions(), s => s.ID == fragment.ID);
    }

    /// <summary>Two folders can hold logs of one name (#1085), and two boards can have logs of one path.</summary>
    [Theory]
    [InlineData("P002/log_20261218_073052.bin", Serial)]
    [InlineData(Path1, "335")]
    public async Task The_fragment_of_another_log_stays(string path, string serial)
    {
        var fragment = await ImportThatStops(Path1);

        var result = await Import(path, serial);

        Assert.Equal([fragment.ID, result.Session.ID], Sessions().Select(s => s.ID));
        Assert.Empty(result.ReplacedSessions);
        Assert.DoesNotContain(SdCardImportGuidance.IncompleteImportReplaced, result.OutcomeGuidance, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("importing")] // Another window can write to it.
    [InlineData("old")] // From before the app kept the log of a session.
    [InlineData("other count")] // The rows found are not all of its data.
    [InlineData("no rows")]
    [InlineData("other start")]
    [InlineData("volts")] // The new import has raw counts only.
    public async Task A_session_that_the_new_import_may_not_contain_stays(string kind)
    {
        var fragment = await ImportThatStops(Path1);
        Change(fragment.ID, s =>
        {
            switch (kind)
            {
                case "complete": s.Status = SessionStatus.Complete; break;
                case "importing": s.Status = SessionStatus.Importing; break;
                case "old": s.SourceDeviceSerial = s.SourceLogPath = null; break;
                case "other count": s.SampleCount++; break;
                case "no rows": s.SampleCount = null; break;
                case "other start": s.SessionStart = Start.AddSeconds(1); break;
            }
        });
        if (kind == "no rows") { Execute($"DELETE FROM Samples WHERE LoggingSessionID = {fragment.ID}"); }

        var result = await Import(Path1, unit: kind == "volts" ? SdCardAnalogValueUnit.RawAdcCodes : SdCardAnalogValueUnit.Volts);

        Assert.True(result.SessionPersisted);
        Assert.Contains(Sessions(), s => s.ID == fragment.ID);
        Assert.Empty(result.ReplacedSessions);
        Assert.Equal(kind == "no rows" ? 0 : SdCardSessionImporter.BatchSize, SamplesOf(fragment.ID));
    }

    /// <summary>
    /// The start comes from the name of the file, so it does not show that the file is the same, and an import can
    /// leave out readings (review of PR #1526). The incomplete import then has the only copy of a reading.
    /// </summary>
    [Theory]
    [InlineData("one reading is NaN")]
    [InlineData("one value is different")]
    [InlineData("one time is different")]
    [InlineData("the last reading of the fragment is missing")]
    [InlineData("every value is different")]
    public async Task A_fragment_with_a_reading_that_the_new_import_has_not_stays(string kind)
    {
        var fragment = await ImportThatStops(Path1);
        const int last = SdCardSessionImporter.BatchSize - 1;

        var result = await Import(Path1, change: (i, entry) => (kind, i) switch
        {
            ("one reading is NaN", 42) => entry with { AnalogValues = [double.NaN] },
            ("one value is different", 42) => entry with { AnalogValues = [Math.BitIncrement(42.0)] },
            ("one time is different", 42) => entry with { Timestamp = entry.Timestamp.AddTicks(1) },
            ("the last reading of the fragment is missing", last) => entry with { AnalogValues = [double.NaN] },
            ("every value is different", _) => entry with { AnalogValues = [i + 100] },
            _ => entry,
        });

        Assert.True(result.SessionPersisted);
        Assert.Equal([fragment.ID, result.Session.ID], Sessions().Select(s => s.ID));
        Assert.Empty(result.ReplacedSessions);
        Assert.Equal(SdCardSessionImporter.BatchSize, SamplesOf(fragment.ID));
    }

    /// <summary>Entries with no time of their own are all at the start of the log, so only their order tells them apart.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_fragment_with_equal_times_is_removed(bool fragmentInChunks, bool completeInChunks)
    {
        _inChunks = fragmentInChunks;
        SdCardLogEntry AtStart(int i, SdCardLogEntry entry) => entry with { Timestamp = Start, AnalogValues = [i % 7] };
        await Assert.ThrowsAsync<InvalidDataException>(() => Import(Path1, Start, Serial, stops: true, SdCardAnalogValueUnit.Volts, AtStart));

        _inChunks = completeInChunks;
        var result = await Import(Path1, change: AtStart);

        Assert.Single(result.ReplacedSessions);
    }

    /// <summary>An import that also stops has not the complete log, so it replaces nothing.</summary>
    [Fact]
    public async Task A_second_import_that_stops_too_removes_nothing()
    {
        await ImportThatStops(Path1);
        await ImportThatStops(Path1);

        Assert.Equal(2, Sessions().Count);
    }

    /// <summary>With no time in its name, a later log can have the same name, so the app can not know that it is the same.</summary>
    [Fact]
    public async Task A_log_with_no_time_in_its_name_is_not_a_known_log()
    {
        var fragment = await ImportThatStops("data.bin", created: null);
        Assert.Null(fragment.SourceLogPath);

        await Import("data.bin", created: null);

        Assert.Equal(2, Sessions().Count);
    }

    [Fact]
    public async Task The_replaced_session_leaves_the_list()
    {
        var fragment = await ImportThatStops(Path1);
        var manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"));
        manager.ReloadPersistedLoggingSessions();
        Assert.Equal(fragment.ID, Assert.Single(manager.LoggingSessions).ID);
        var replaced = new List<int>();
        manager.RecordingReplaced += s => replaced.Add(s.ID);

        var result = await Import(Path1);
        manager.AddImportedSession(result.Session, result.ReplacedSessions);

        Assert.Equal(result.Session.ID, Assert.Single(manager.LoggingSessions).ID);
        Assert.Equal([fragment.ID], replaced);
    }

    private Task<SdCardImportResult> Import(string path, string serial = Serial, SdCardAnalogValueUnit unit = SdCardAnalogValueUnit.Volts,
        Func<int, SdCardLogEntry, SdCardLogEntry>? change = null) =>
        Import(path, Start, serial, stops: false, unit, change);

    private Task<SdCardImportResult> Import(string path, DateTime? created) =>
        Import(path, created, Serial, stops: false, SdCardAnalogValueUnit.Volts);

    /// <summary>The stored row of an import that ends after its first batch.</summary>
    private Task<LoggingSession> ImportThatStops(string path) => ImportThatStops(path, Start);

    private async Task<LoggingSession> ImportThatStops(string path, DateTime? created)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Import(path, created, Serial, stops: true, SdCardAnalogValueUnit.Volts));
        return Sessions()[^1];
    }

    private Task<SdCardImportResult> Import(string path, DateTime? created, string serial, bool stops, SdCardAnalogValueUnit unit,
        Func<int, SdCardLogEntry, SdCardLogEntry>? change = null) =>
        new SdCardSessionImporter(_contexts, SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, newRecordingsInChunks: () => _inChunks).ImportSessionAsync(
            new SdCardLogSession(Path.GetFileName(path), created, deviceConfig: null, Entries(stops, unit, change ?? ((_, entry) => entry))), progress: null, CancellationToken.None,
            new SdCardSessionImporter.ImportChannelHints(Source: new SdCardLogSource(serial, path, Bytes: 1)));

    private static async IAsyncEnumerable<SdCardLogEntry> Entries(
        bool stops, SdCardAnalogValueUnit unit, Func<int, SdCardLogEntry, SdCardLogEntry> change)
    {
        await Task.Yield();
        for (var i = 0; i < SdCardSessionImporter.BatchSize + 10; i++)
        {
            if (stops && i == SdCardSessionImporter.BatchSize) { throw new InvalidDataException("The device went away."); }
            yield return change(i, new SdCardLogEntry
            {
                Timestamp = Start.AddMilliseconds(i), AnalogValues = [i], DigitalData = 0u, AnalogTimestamps = null, SourceAnalogValueUnit = unit,
            });
        }
    }

    private List<LoggingSession> Sessions()
    {
        using var context = _contexts.CreateDbContext();
        return [.. context.Sessions.AsNoTracking().OrderBy(s => s.ID)];
    }

    private void Change(int id, Action<LoggingSession> change)
    {
        using var context = _contexts.CreateDbContext();
        change(context.Sessions.Single(s => s.ID == id));
        context.SaveChanges();
    }

    private void Execute(string sql)
    {
        using var context = _contexts.CreateDbContext();
        context.Database.ExecuteSqlRaw(sql);
    }

    private long SamplesOf(int id)
    {
        using var context = _contexts.CreateDbContext();
        return context.Samples.LongCount(s => s.LoggingSessionID == id);
    }

    private bool InChunks(int id)
    {
        using var context = _contexts.CreateDbContext();
        context.Database.OpenConnection();
        return SampleChunkStore.Holds(context.Database.GetDbConnection(), id);
    }

    /// <summary>The samples of a recording in the two formats.</summary>
    private long StoredReadings(int id)
    {
        using var context = _contexts.CreateDbContext();
        return SamplesOf(id) + SampleChunkStore.ReadTotals(context.Database.GetDbConnection(), id).GetValueOrDefault(id).Rows;
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 600 && !done(); i++) { await Task.Delay(50); }
        Assert.True(done());
    }
}
