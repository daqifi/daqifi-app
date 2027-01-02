using System.Globalization;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The writer and the import with the compact format on (<see cref="SampleStorage"/>): each sample is stored one
/// time, in one store, also after a failed commit, a full disk, or the end of the process at any moment.
/// </summary>
public sealed class ChunkedRecordingWriteTests : IDisposable
{
    private static readonly long Start = new DateTime(2026, 12, 23, 9, 0, 0).Ticks;

    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-chunked-write-").FullName;
    private readonly string _path;
    private readonly LimitedContexts _contexts;
    private readonly RecordingAppLogger _logger = new();
    private int _added;

    public ChunkedRecordingWriteTests()
    {
        _path = Path.Combine(_directory, "test.db");
        _contexts = new LimitedContexts(_path);
        DatabaseMigrator.ApplyMigrations(_contexts, _path);
        using var context = _contexts.CreateDbContext();
        context.Sessions.Add(new LoggingSession(1, "Recording"));
        context.Sessions.Add(new LoggingSession(2, "Next recording"));
        context.SaveChanges();
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort: a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    [Fact]
    public void With_the_setting_off_nothing_changes()
    {
        using var writer = new SessionSampleWriter(_contexts, _logger, () => false);
        Add(writer, 1, 100);
        AssertStored(1, 100, inChunks: false);
        using var context = _contexts.CreateDbContext();
        context.Database.OpenConnection();
        Assert.False(SampleChunkStore.Exists(context.Database.GetDbConnection()));
    }

    /// <summary>A change of the setting is for the next recording. A recording is never in two stores.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_recording_stays_in_the_store_of_its_first_samples(bool chunksFirst)
    {
        var inChunks = chunksFirst;
        using var writer = new SessionSampleWriter(_contexts, _logger, () => inChunks);
        Add(writer, 1, 100);
        inChunks = !chunksFirst;
        Add(writer, 1, 100);
        AssertStored(1, 200, chunksFirst);

        _added = 0;
        Add(writer, 2, 50);
        AssertStored(2, 50, !chunksFirst);
        AssertStored(1, 200, chunksFirst);
    }

    [Fact]
    public void Two_recordings_in_one_commit_stay_apart()
    {
        using var writer = new SessionSampleWriter(_contexts, _logger, () => true);
        writer.SuspendConsumer();
        for (var i = 0; i < 200; i++) { writer.Add(Sample(1 + i / 100, i % 100)); }
        writer.ResumeConsumer();
        Assert.True(writer.WaitForIdle(TimeSpan.FromSeconds(10)));
        AssertStored(1, 100, inChunks: true);
        AssertStored(2, 100, inChunks: true);
    }

    /// <summary>Without it, each commit of a recording would stay a chunk of its own, large and slow to read.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_small_chunks_of_the_commits_become_large_ones(bool import)
    {
        if (import)
        {
            var store = new ImportedSessionStore(_contexts, _logger) { NewRecordingsInChunks = () => true };
            var session = new LoggingSession(1, "Recording");
            for (var i = 0; i < 40; i++) { store.CommitBatch(session, [.. Enumerable.Range(i * 5000, 5000).Select(n => Sample(1, n))], default); }
        }
        else
        {
            using var writer = new SessionSampleWriter(_contexts, _logger, () => true);
            for (var i = 0; i < 20; i++) { Add(writer, 1, 10_000); }
        }

        AssertStored(1, 200_000, inChunks: true);
        Assert.Empty(_logger.Warnings);
        using var context = _contexts.CreateDbContext();
        var rows = context.Database.SqlQueryRaw<long>("SELECT Rows AS Value FROM SampleChunks ORDER BY ID").ToList();
        Assert.Equal(2, rows.Count(r => r >= SampleChunkStore.FullChunkRows));
        Assert.True(rows.Count < 2 + SampleChunkStore.MaxSmallChunks, $"{rows.Count} chunks");
    }

    [Fact]
    public async Task A_full_disk_costs_no_sample_and_stores_none_two_times()
    {
        using var writer = new SessionSampleWriter(_contexts, _logger, () => true);
        Add(writer, 1, 1000);
        _contexts.MaxPages = 1; // SQLite takes the size of the file when the limit is lower
        for (var i = 0; i < 30_000; i++) { writer.Add(Sample(1, _added++)); }
        await Eventually.True(() => writer.PendingRetryCount > 0 && _logger.Warnings.Count > 0, "the full disk was not noticed");
        Assert.True(writer.HasUnsavedSamples);
        // A file can have some free pages, so a commit after the first one can still fit.
        var stored = ReadChunks(1).Count;
        Assert.InRange(stored, 1000, 30_999);
        AssertStored(1, stored, inChunks: true);

        _contexts.MaxPages = null;
        Assert.True(writer.WaitForIdle(TimeSpan.FromSeconds(10)));
        AssertStored(1, 31_000, inChunks: true);
        Assert.Empty(_logger.Errors); // no fault of the app, so no error report
    }

    /// <summary>
    /// The recording goes on, with one warning. The small chunks are not packed while the damaged one is among the newest,
    /// and then they are again.
    /// </summary>
    [Fact]
    public void A_chunk_that_gets_damaged_during_a_recording_costs_only_its_samples()
    {
        using var writer = new SessionSampleWriter(_contexts, _logger, () => true, pollMilliseconds: 10);
        Add(writer, 1, 100);
        using var context = _contexts.CreateDbContext();
        context.Database.ExecuteSqlRaw("UPDATE SampleChunks SET Data = zeroblob(length(Data))");
        for (var i = 1; i < 200; i++) { Add(writer, 1, 100); }

        Assert.Empty(_logger.Errors);
        Assert.Contains("were not packed", Assert.Single(_logger.Warnings), StringComparison.Ordinal);
        Assert.InRange(context.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM SampleChunks").Single(), 2, 5 * SampleChunkStore.MaxSmallChunks);
        Assert.Throws<InvalidDataException>(() => ReadChunks(1));
        context.Database.ExecuteSqlRaw("DELETE FROM SampleChunks WHERE ID = (SELECT MIN(ID) FROM SampleChunks)");
        Assert.Equal(Enumerable.Range(100, 19_900).Select(i => (double)i), ReadChunks(1));
    }

    /// <summary>
    /// The process ends at a random moment of a recording. Then each sample that the writer reported as stored is
    /// there, no sample is missing before the last one, and the next process adds more.
    /// </summary>
    [Fact]
    public void The_end_of_the_process_costs_no_sample_that_was_stored()
    {
        var random = new Random();
        var mostReported = 0;
        // A busy computer can need more than five tries, and longer ones, before the first sample is stored.
        for (var kill = 0; kill < 5 || (mostReported == 0 && kill < 15); kill++)
        {
            var delay = TimeSpan.FromMilliseconds(random.Next(1200) * Math.Max(1, kill - 3));
            var lines = ChildProcess.RunAndKill([ChildProcess.RecordInChunks, _path], _directory, delay);

            // The kill can cut the last line.
            var reported = lines.Length < 2 ? 0 : int.Parse(lines[^2], CultureInfo.InvariantCulture);
            mostReported = Math.Max(mostReported, reported);
            var stored = ReadChunks(1);
            Assert.True(stored.Count >= reported, $"{stored.Count} samples after {reported} were reported");
            Assert.Equal(Enumerable.Range(0, stored.Count).Select(i => (double)i), stored);

            using var context = _contexts.CreateDbContext();
            Assert.Equal("ok", context.Database.SqlQueryRaw<string>("PRAGMA integrity_check").AsEnumerable().Single());
        }

        // The start of the app after it.
        var manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"));
        var session = Assert.Single(manager.LoadPersistedLoggingSessions());
        Assert.Equal(ReadChunks(1).Count, session.SampleCount);
    }

    /// <summary>The probe of the test above. It goes on where the last one stopped.</summary>
    internal static void RecordWithoutEnd(string path)
    {
        var contexts = TestDatabase.Contexts(path);
        var next = 0L;
        using (var context = contexts.CreateDbContext()) { next = SampleChunkStore.CountSamples(context, 1); }
        using var writer = new SessionSampleWriter(contexts, new RecordingAppLogger(), () => true);
        Console.WriteLine(next);
        while (true)
        {
            for (var i = 0; i < 20_000; i++) { writer.Add(Sample(1, next++)); }
            if (writer.WaitForIdle(TimeSpan.FromSeconds(30))) { Console.WriteLine(next); }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_import_is_stored_in_the_format_of_the_setting_and_can_be_removed(bool inChunks)
    {
        var store = new ImportedSessionStore(_contexts, _logger) { NewRecordingsInChunks = () => inChunks };
        var session = store.Create("Import", new DateTime(Start));
        for (var batch = 0; batch < 5; batch++)
        {
            store.CommitBatch(session, [.. Enumerable.Range(batch * 30_000, 30_000).Select(i => Sample(session.ID, i))], default);
        }

        AssertStored(session.ID, 150_000, inChunks);
        Assert.True(store.Remove(session));
        using var context = _contexts.CreateDbContext();
        Assert.Equal(0, SampleChunkStore.CountSamples(context, session.ID));
        Assert.Equal([1, 2], context.Sessions.Select(s => s.ID).Order());
    }

    private void Add(SessionSampleWriter writer, int sessionId, int samples)
    {
        for (var i = 0; i < samples; i++) { writer.Add(Sample(sessionId, _added++)); }
        Assert.True(writer.WaitForIdle(TimeSpan.FromSeconds(10)), "the writer did not drain");
    }

    private static DataSample Sample(int sessionId, long number) => new()
    {
        LoggingSessionID = sessionId, TimestampTicks = Start + number / 4 * 10_000, ChannelName = $"AI{number % 4}", Value = number,
        DeviceSerialNo = "S1", DeviceName = "", Type = ChannelType.Analog, Color = "#FFFF0000",
    };

    private void AssertStored(int sessionId, int samples, bool inChunks)
    {
        using var context = _contexts.CreateDbContext();
        var all = context.Samples.Where(s => s.LoggingSessionID == sessionId).OrderBy(s => s.ID).ToList();
        var rows = all.Where(s => s.ChannelName != SampleChunkStore.MarkerChannel).Select(s => s.Value).ToList();
        var chunks = ReadChunks(sessionId);
        Assert.Equal(Enumerable.Range(0, samples).Select(i => (double)i), inChunks ? chunks : rows);
        Assert.Empty(inChunks ? rows : chunks);
        Assert.Equal(chunks.Count > 0 ? 1 : 0, all.Count - rows.Count);
    }

    private List<double> ReadChunks(int sessionId)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(_path));
        connection.Open();
        using var session = ChunkedSession.TryOpen(connection, sessionId);
        var values = new List<double>();
        for (var rows = session?.ReadRows(); rows?.Read() == true;) { values.Add(rows.Value); }
        return values;
    }

    /// <summary>The suite's factory, with a limit for the size of the database: SQLite then reports a full disk.</summary>
    private sealed class LimitedContexts(string path) : IDbContextFactory<LoggingContext>
    {
        private volatile object? _maxPages;

        public int? MaxPages { set => _maxPages = value; }

        public LoggingContext CreateDbContext()
        {
            var context = new LoggingContext(TestDatabase.Options(path));
            if (_maxPages is int pages)
            {
                context.Database.OpenConnection();
                using var command = context.Database.GetDbConnection().CreateCommand();
                command.CommandText = $"PRAGMA max_page_count = {pages}";
                command.ExecuteNonQuery();
            }

            return context;
        }
    }
}
