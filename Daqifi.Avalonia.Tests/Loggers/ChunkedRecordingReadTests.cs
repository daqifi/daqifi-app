using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using Key = (string deviceSerial, string channelName);

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The same recording in both stores: session 1 as rows of <c>Samples</c>, as each recording was, and session 2
/// as chunks (<see cref="SampleChunkStore"/>). Every part of the app that reads a recording must give the
/// same for both.
/// </summary>
public sealed class ChunkedRecordingReadTests : IDisposable
{
    private const int Rows = 1, Chunks = 2;
    private static readonly long Start = new DateTime(2026, 12, 23, 9, 0, 0).Ticks;

    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-chunked-read-").FullName;
    private readonly string _path;
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly SessionDataRepository _repository;

    public ChunkedRecordingReadTests()
    {
        _path = Path.Combine(_directory, "test.db");
        _contexts = TestDatabase.Contexts(_path);
        DatabaseMigrator.ApplyMigrations(_contexts, _path);
        _repository = new SessionDataRepository(_contexts, new RecordingAppLogger());
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort: a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>One device; two with their own clocks; a colour that changed; a clock that went back; gaps.</summary>
    public static TheoryData<string> Recordings => [.. Makers.Keys];

    private static readonly Dictionary<string, Func<IEnumerable<DataSample>>> Makers = new()
    {
        ["one device"] = () => Device("S1", 10_000, 3000, 4),
        ["one sample"] = () => Device("S1", 10_000, 1, 1),
        ["one time for all"] = () => Device("S1", 0, 50, 2),
        ["no serial"] = () => Device("", 10_000, 500, 2, "Nq1"),
        ["two devices"] = () => Device("S1", 10_000, 3000, 3).Zip(Device("S2", 7_000, 3000, 3)).SelectMany(p => new[] { p.First, p.Second }),
        ["two devices, the second with an earlier clock"] = () => Device("S1", 10_000, 3000, 3).Zip(Device("S2", 10_000, 3000, 3)).SelectMany(p => new[] { p.First, Copy(p.Second, later: -5000) }),
        ["a gap"] = () => Device("S1", 10_000, 3000, 2).Select((s, i) => i > 2500 ? Copy(s, later: 30_000_000) : s),
        ["a new color"] = () => Device("S1", 10_000, 3000, 2).Select((s, i) => i > 2500 ? Copy(s, color: "#FF00FF00") : s),
        ["a clock that goes back"] = () => Device("S1", 10_000, 3000, 2).Select((s, i) => i > 2500 ? Copy(s, later: -9_000_000) : s),
        // The first sample of each chunk and the peak have one time.
        ["a peak at a time that comes two times"] = () => Device("S1", 10_000, 3000, 1).SelectMany((s, i) => i == 0 ? new[] { s, Copy(s, higher: 50), Copy(s, higher: -50) } : [s]),
        ["one time two times"] = () => Device("S1", 10_000, 3000, 2).SelectMany((s, i) => i % 700 < 2 ? new[] { s, Copy(s, higher: 0.25) } : [s]),
    };

    /// <summary>SQLite stores -0 as 0 in a row. An export of a chunk must not say "-0".</summary>
    [Fact]
    public void Minus_zero_is_zero_in_the_two_formats()
    {
        Store([new() { TimestampTicks = Start, ChannelName = "AI0", DeviceSerialNo = "S1", DeviceName = "", Color = "#FF000000", Value = -0.0 }]);

        foreach (var id in new[] { Rows, Chunks })
        {
            var point = Assert.Single(Assert.Single(_repository.LoadInitialSession(id).Points).Value);
            Assert.False(double.IsNegative(point.Y));
        }
    }

    [Theory]
    [MemberData(nameof(Recordings))]
    public void Every_picture_of_the_plot_is_the_same(string recording)
    {
        var samples = Store(Makers[recording]());

        InitialSessionLoad rows = _repository.LoadInitialSession(Rows), chunks = _repository.LoadInitialSession(Chunks);
        Assert.Equal(rows.Channels, chunks.Channels);
        Assert.Equal(rows.FirstTime, chunks.FirstTime);
        Assert.True(chunks.ReadWholeSession);
        AssertSame(rows.Points, chunks.Points);
        Assert.Equal(_repository.CountReadableSamples(Rows), _repository.CountReadableSamples(Chunks));

        var held = rows.Points.Keys.ToDictionary(key => key, key => key.channelName == "AI1");
        foreach (var parts in new[] { 1, 7, 400 })
        {
            using var context = _contexts.CreateDbContext();
            var first = context.Sessions.AsNoTracking().ToDictionary(s => s.ID);
            var all = (_repository.LoadEnvelope(first[Rows], rows.FirstTime!.Value, held, parts, default),
                _repository.LoadEnvelope(first[Chunks], rows.FirstTime.Value, held, parts, default));
            AssertSame(all.Item1!, all.Item2!);
        }

        // A zoom, with some samples next to the visible range.
        var random = new Random(3);
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(_path));
        connection.Open();
        for (var n = 0; n < 20; n++)
        {
            long from = samples[random.Next(samples.Count)].TimestampTicks, to = from + random.Next(20_000_000), origin = samples.Min(s => s.TimestampTicks);
            double visibleFrom = (from - origin) / 10_000.0 + 5, visibleTo = (to - origin) / 10_000.0 - 5;
            SessionDataRepository.SampleEnvelope Read(int id) => SessionDataRepository.ReadEnvelope(
                connection, id, from, to, origin, held, new Dictionary<string, int> { ["S1"] = 1000 }, 1 + n * 20, default, visibleFrom, visibleTo);
            AssertSame(Read(Rows), Read(Chunks));
        }

        AssertSame(
            SessionDataRepository.LoadSingleTickValueSpread(_contexts, Rows, [.. rows.Points.Keys]),
            SessionDataRepository.LoadSingleTickValueSpread(_contexts, Chunks, [.. rows.Points.Keys]));
    }

    /// <summary>
    /// The first picture of a recording with many samples. It is not the one of the row store, which looks at some places
    /// only. Each point must be a sample, and the first, last, lowest and highest must be there.
    /// </summary>
    [Theory]
    [InlineData("one device", long.MaxValue)]
    [InlineData("one device", 0)]
    [InlineData("two devices", long.MaxValue)]
    [InlineData("two devices", 0)]
    [InlineData("a new color", 0)]
    [InlineData("a clock that goes back", long.MaxValue)]
    [InlineData("a clock that goes back", 0)]
    [InlineData("a peak at a time that comes two times", 0)]
    [InlineData("a peak at a time that comes two times", long.MaxValue)]
    public void The_first_picture_of_a_long_recording_has_its_extremes(string recording, long maxDecoded)
    {
        var samples = Store(Makers[recording]());
        var origin = samples.Min(s => s.TimestampTicks);
        var points = samples.Select(s => (s.DeviceSerialNo, s.ChannelName)).Distinct().ToDictionary(key => key, _ => new List<DataPoint>());
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(_path));
        connection.Open();
        using var session = ChunkedSession.TryOpen(connection, Chunks);

        var first = SessionDataRepository.LoadSampledData(session!, points, out var coverage, maxDecoded);

        Assert.Equal(origin, first!.Value.Ticks);
        Assert.NotNull(coverage);
        foreach (var (key, drawn) in points)
        {
            var real = samples.Where(s => (s.DeviceSerialNo, s.ChannelName) == key)
                .Select(s => new DataPoint((s.TimestampTicks - origin) / 10_000.0, s.Value)).ToHashSet();
            Assert.All(drawn, point => Assert.Contains(point, real));
            Assert.True(drawn.Zip(drawn.Skip(1)).All(pair => pair.First.X <= pair.Second.X));
            Assert.Equal(real.Min(p => p.X), drawn[0].X);
            Assert.Equal(real.Max(p => p.X), drawn[^1].X);
            Assert.Equal(real.Min(p => p.Y), drawn.Min(p => p.Y));
            Assert.Equal(real.Max(p => p.Y), drawn.Max(p => p.Y));
        }
    }

    [Theory]
    [MemberData(nameof(Recordings))]
    public void An_exported_file_is_the_same_byte_for_byte(string recording)
    {
        Store(Makers[recording]());
        foreach (var relative in new[] { false, true })
        {
            foreach (var average in new[] { 1, 7 })
            {
                Assert.Equal(Export(Rows, relative, average), Export(Chunks, relative, average));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Recordings))]
    public void One_channel_in_a_range_is_the_same(string recording)
    {
        var samples = Store(Makers[recording]());
        var reader = new ChannelRangeReader(_contexts);
        using var context = _contexts.CreateDbContext();
        var sessions = context.Sessions.AsNoTracking().ToDictionary(s => s.ID);
        var random = new Random(5);
        foreach (var (device, channel) in samples.Select(s => (s.DeviceSerialNo, s.ChannelName)).Distinct().Append(("none", "AI0")).ToList())
        {
            for (var n = 0; n < 12; n++)
            {
                var from = n < 3 ? long.MinValue : samples[random.Next(samples.Count)].TimestampTicks + random.Next(-1, 2);
                var to = n % 3 == 0 ? long.MaxValue : samples[random.Next(samples.Count)].TimestampTicks + random.Next(-1, 2);
                var most = n % 4 == 0 ? int.MaxValue : 1 + random.Next(samples.Count);
                var rows = reader.Read(sessions[Rows], device, channel, from, to, most, default)!;
                var chunks = reader.Read(sessions[Chunks], device, channel, from, to, most, default)!;
                Assert.Equal(rows.Ticks, chunks.Ticks);
                Assert.Equal(rows.Values, chunks.Values);
                Assert.Equal(rows.IsCut, chunks.IsCut);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Recordings))]
    public void The_pages_of_one_channel_have_each_sample_once(string recording)
    {
        var samples = Store(Makers[recording]());
        var reader = new ChannelRangeReader(_contexts);
        using var context = _contexts.CreateDbContext();
        var sessions = context.Sessions.AsNoTracking().ToDictionary(s => s.ID);
        foreach (var (device, channel) in samples.Select(s => (s.DeviceSerialNo, s.ChannelName)).Distinct().ToList())
        {
            foreach (var session in new[] { Rows, Chunks })
            {
                var all = reader.Read(sessions[session], device, channel, long.MinValue, long.MaxValue, int.MaxValue, default)!;
                var pages = new List<ChannelSamples>();
                Assert.True(reader.ReadPages(
                    sessions[session], device, channel, long.MinValue, long.MaxValue, 3, 1_000, page => { pages.Add(page); return true; }, default));
                Assert.Equal(all.Ticks, pages.SelectMany(p => p.Ticks));
                Assert.Equal(all.Values, pages.SelectMany(p => p.Values));
                Assert.Equal(Math.Min(3, all.Ticks.Length), pages[0].Ticks.Length);
                Assert.All(pages.Skip(1).SkipLast(1), p => Assert.Equal(1_000, p.Ticks.Length));
                Assert.Equal([.. Enumerable.Repeat(true, pages.Count - 1), false], pages.Select(p => p.IsCut));
            }
        }
    }

    [Fact]
    public void One_channel_of_a_recording_that_is_deleted_or_damaged_or_cancelled()
    {
        Store(Makers["one device"]());
        var reader = new ChannelRangeReader(_contexts);
        LoggingSession session;
        using (var context = _contexts.CreateDbContext()) { session = context.Sessions.AsNoTracking().Single(s => s.ID == Chunks); }
        Assert.Throws<OperationCanceledException>(
            () => reader.Read(session, "S1", "AI0", long.MinValue, long.MaxValue, 10, new CancellationToken(true)));
        Run("UPDATE SampleChunks SET Data = zeroblob(length(Data)) WHERE ID = (SELECT MAX(ID) FROM SampleChunks)");
        Assert.Equal(10, reader.Read(session, "S1", "AI0", long.MinValue, long.MaxValue, 10, default)!.Ticks.Length);
        Assert.Throws<InvalidDataException>(() => reader.Read(session, "S1", "AI0", long.MinValue, long.MaxValue, 100_000, default));
        _repository.DeleteSession(session);
        Assert.Null(reader.Read(session, "S1", "AI0", long.MinValue, long.MaxValue, 10, default));
    }

    /// <summary>A file has the UTC offset of the start of its recording, also after a daylight-saving change (#1488).</summary>
    [Theory]
    [InlineData(3, 8)]
    [InlineData(11, 1)]
    public void An_exported_file_across_a_change_of_the_clock_is_the_same(int month, int day)
    {
        var midnight = new DateTime(2026, month, day).Ticks;
        Store(Device("S1", 0, 8, 2).Select((s, i) => Copy(s, later: midnight + i / 2 * TimeSpan.TicksPerHour - s.TimestampTicks)));
        var denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");
        foreach (var average in new[] { 1, 2 })
        {
            var rows = Export(Rows, false, average, denver);
            Assert.Equal(rows, Export(Chunks, false, average, denver));
            Assert.NotEqual(rows, Export(Rows, false, average));
        }
    }

    [Fact]
    public async Task The_export_counts_and_cancels()
    {
        Store(Makers["one device"]());
        var source = new LoggingSessionSampleSource(new LoggingSession { ID = Chunks }, _contexts);
        Assert.Equal(12_000, await source.GetSampleCountAsync());

        using var cancel = new CancellationTokenSource();
        var read = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in source.StreamSamplesAsync(cancel.Token))
            {
                if (++read == 100) { cancel.Cancel(); }
            }
        });
        Assert.Equal(100, read);
    }

    /// <summary>What a damaged index does: chunks that are not found. The recording must not look complete and be shorter.</summary>
    [Theory]
    [InlineData("SampleChunks WHERE LoggingSessionID = 2", true)]
    [InlineData("SampleChunks WHERE LoggingSessionID = 2", false)]
    [InlineData("SampleChunks WHERE ID = (SELECT MAX(ID) FROM SampleChunks)", true)]
    [InlineData("ChunkedChannels WHERE LoggingSessionID = 2", true)]
    public void A_recording_with_a_chunk_that_is_not_found_is_an_error(string lost, bool hasCount)
    {
        Store(Makers["one device"]());
        Run($"UPDATE Sessions SET SampleCount = {(hasCount ? 12_000 : "NULL")} WHERE ID = {Chunks}");
        Assert.NotEmpty(Export(Chunks, false, 1));
        Run($"DELETE FROM {lost}");
        Assert.Throws<InvalidDataException>(() => Export(Chunks, false, 1));
        Assert.Throws<InvalidDataException>(() => _repository.LoadInitialSession(Chunks));
        Assert.Empty(Directory.GetFiles(_directory, "*.csv"));
    }

    /// <summary>
    /// A conversion leaves the rows to a purge, which goes in batches. When the list of the channels is damaged meanwhile,
    /// the rows that are left are not the recording.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_rows_that_a_purge_did_not_remove_yet_are_not_the_recording(bool hasCount)
    {
        var samples = Store(Device("S1", 10_000, 12_800, 4));
        Run($"UPDATE Sessions SET SampleCount = {(hasCount ? samples.Count : "NULL")} WHERE ID = {Chunks}");
        using (var context = _contexts.CreateDbContext())
        {
            context.Database.OpenConnection();
            using (var transaction = context.Database.BeginTransaction())
            {
                context.InsertSamples(samples);
                transaction.Commit();
            }

            Assert.Equal(DeletedSamplePurge.BatchSize, DeletedSamplePurge.DeleteBatch(context.Database.GetDbConnection(), Chunks));
        }

        var rows = Export(Rows, false, 1);
        Assert.Equal(rows, Export(Chunks, false, 1));

        Run($"DELETE FROM ChunkedChannels WHERE LoggingSessionID = {Chunks}");

        Assert.Throws<InvalidDataException>(() => Export(Chunks, false, 1));
        Assert.Empty(Directory.GetFiles(_directory, "*.csv"));
        Assert.Throws<InvalidDataException>(() => _repository.LoadInitialSession(Chunks));
        Assert.Equal(rows, Export(Rows, false, 1));
    }

    /// <summary>The start of the app deletes empty recordings. One whose list of channels is damaged is not empty.</summary>
    [Fact]
    public void A_recording_without_its_channels_stays_in_the_list()
    {
        Store(Makers["one device"]());
        Run($"UPDATE Sessions SET SampleCount = 12000 WHERE ID = {Chunks}");
        Run($"DELETE FROM ChunkedChannels WHERE LoggingSessionID = {Chunks}");

        var manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"));
        Assert.Equal([Rows, Chunks], manager.LoadPersistedLoggingSessions().Select(s => s.ID));
        Assert.Equal([Rows, Chunks], manager.GetLoggingSessionsSnapshot().Select(s => s.ID));
    }

    [Fact]
    public void An_export_of_a_damaged_recording_fails_and_leaves_no_file()
    {
        Store(Makers["one device"]());
        Run("UPDATE SampleChunks SET Data = zeroblob(length(Data)) WHERE ID = (SELECT MAX(ID) FROM SampleChunks)");
        Assert.Throws<InvalidDataException>(() => Export(Chunks, false, 1));
        Assert.Empty(Directory.GetFiles(_directory, "*.csv"));
    }

    /// <summary>The start of the app: the clean-up of empty sessions, the missing counts, the list with its durations.</summary>
    [Fact]
    public void The_list_shows_it_with_its_duration_and_count()
    {
        Store(Makers["one device"]());
        using (var context = _contexts.CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession(3, "Empty"));
            // A crash left it with no count, and then an older build saved the count of its rows: 1.
            context.Sessions.Add(new LoggingSession(4, "Counted by an older build") { SampleCount = 1 });
            context.SaveChanges();
        }

        Append(4, [.. Device("S1", 10_000, 10, 1)]);

        var manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"));
        foreach (var list in new[] { manager.LoadPersistedLoggingSessions(), manager.GetLoggingSessionsSnapshot() })
        {
            Assert.Equal([Rows, Chunks, 4], list.Select(s => s.ID));
            Assert.Equal([12_000, 12_000, 10], list.Select(s => s.SampleCount));
            Assert.Equal(TimeSpan.FromMilliseconds(2999), list[0].Duration);
            Assert.Equal(TimeSpan.FromMilliseconds(2999), list[1].Duration);
            Assert.Equal(TimeSpan.FromMilliseconds(9), list[2].Duration);
        }
    }

    [Fact]
    public void A_delete_removes_the_recording_and_its_samples()
    {
        Store(Makers["one device"]());
        using var context = _contexts.CreateDbContext();
        _repository.DeleteSession(new LoggingSession(Chunks, "Chunks").AsStored(_path));

        Assert.Equal([Rows], context.Sessions.AsNoTracking().Select(s => s.ID));
        Assert.Equal(0, context.SessionDeviceMetadata.Count(m => m.LoggingSessionID == Chunks));
        Assert.Equal(12_000, context.Samples.Count(s => s.LoggingSessionID == Rows)); // the marker of the other one goes later
        Assert.Empty(SampleChunkStore.ReadSessionIds(context));
        Assert.Empty(SampleChunkStore.ReadTotals(context.Database.GetDbConnection()));
    }

    /// <summary>A delete of a session that another recording replaced must not take the new one away.</summary>
    [Fact]
    public void A_delete_of_a_replaced_session_leaves_the_samples()
    {
        Store(Makers["one device"]());
        Assert.ThrowsAny<Exception>(() => _repository.DeleteSession(new LoggingSession(Chunks, "Old") { RecordingId = Guid.NewGuid() }));
        Assert.Equal(12_000, _repository.CountReadableSamples(Chunks));
    }

    private List<DataSample> Store(IEnumerable<DataSample> samples)
    {
        var list = samples.ToList();
        using (var context = _contexts.CreateDbContext())
        {
            foreach (var id in new[] { Rows, Chunks })
            {
                context.Sessions.Add(new LoggingSession(id, "Recording"));
                foreach (var serial in list.Select(s => s.DeviceSerialNo).Distinct())
                {
                    context.SessionDeviceMetadata.Add(new()
                    {
                        LoggingSessionID = id, DeviceSerialNo = serial, DeviceName = "Nq " + serial, SamplingFrequencyHz = 1000,
                    });
                }
            }

            context.SaveChanges();
            using var transaction = context.Database.BeginTransaction();
            foreach (var sample in list) { sample.LoggingSessionID = Rows; }
            context.InsertSamples(list);
            transaction.Commit();
        }

        foreach (var sample in list) { sample.LoggingSessionID = Chunks; }
        Append(Chunks, list);
        return list;
    }

    private void Append(int sessionId, List<DataSample> samples)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(_path));
        connection.Open();
        for (var from = 0; from < samples.Count; from += 777)
        {
            using (var transaction = connection.BeginTransaction())
            {
                SampleChunkStore.Append(connection, sessionId, samples.GetRange(from, Math.Min(777, samples.Count - from)));
                transaction.Commit();
            }

            // Some chunks stay small, as at the end of a recording.
            if (from < 8000) { SampleChunkStore.Merge(connection, sessionId); }
        }
    }

    private void Run(string sql)
    {
        using var context = _contexts.CreateDbContext();
        context.Database.ExecuteSqlRaw(sql);
    }

    private byte[] Export(int sessionId, bool relative, int average, TimeZoneInfo? zone = null)
    {
        var exporter = new OptimizedLoggingSessionExporter(_contexts) { LocalZone = zone ?? TimeZoneInfo.Utc };
        var session = new LoggingSession { ID = sessionId };
        var file = Path.Combine(_directory, $"{sessionId}.csv");
        Assert.True(average == 1
            ? exporter.ExportLoggingSession(session, file, relative, null!, CancellationToken.None, 0, 1)
            : exporter.ExportAverageSamples(session, file, average, relative, null!, CancellationToken.None, 0, 1));
        var bytes = File.ReadAllBytes(file);
        File.Delete(file);
        return bytes;
    }

    private static IEnumerable<DataSample> Device(string serial, long step, int frames, int channels, string device = "")
    {
        for (var f = 0; f < frames; f++)
        {
            for (var c = 0; c < channels; c++)
            {
                yield return new DataSample
                {
                    TimestampTicks = Start + f * step, ChannelName = $"AI{c}", DeviceSerialNo = serial, DeviceName = device,
                    Type = c == 3 ? ChannelType.Digital : ChannelType.Analog, Color = $"#FF{c:X2}0000", Value = c == 3 ? f / 50 % 2 : Math.Round(f * 7919.0 % 4096) / 4095 * (c + 1),
                };
            }
        }
    }

    private static DataSample Copy(DataSample s, long later = 0, string? color = null, double higher = 0) => new()
    {
        TimestampTicks = s.TimestampTicks + later, ChannelName = s.ChannelName, DeviceSerialNo = s.DeviceSerialNo, DeviceName = s.DeviceName,
        Type = s.Type, Color = color ?? s.Color, Value = s.Value + higher,
    };

    private static void AssertSame(Dictionary<Key, List<DataPoint>> rows, Dictionary<Key, List<DataPoint>> chunks)
    {
        Assert.Equal(rows.Keys.Order(), chunks.Keys.Order());
        foreach (var (key, points) in rows) { Assert.Equal(points, chunks[key]); }
    }

    private static void AssertSame(SessionDataRepository.SampleEnvelope rows, SessionDataRepository.SampleEnvelope chunks)
    {
        AssertSame(rows.Points, chunks.Points);
        foreach (var (key, points) in rows.Points)
        {
            // Apply shows the breaks that the read found.
            Assert.Equal(
                rows.Gaps.Apply(key, points).Select(p => (BitConverter.DoubleToInt64Bits(p.X), BitConverter.DoubleToInt64Bits(p.Y))),
                chunks.Gaps.Apply(key, chunks.Points[key]).Select(p => (BitConverter.DoubleToInt64Bits(p.X), BitConverter.DoubleToInt64Bits(p.Y))));
            Assert.Equal(rows.Means[key], chunks.Means[key]);
        }
    }
}
