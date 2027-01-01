using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// <see cref="SampleChunkStore"/> and its reader <see cref="ChunkedSession"/>: a recording reads as it
/// would from the rows of <c>Samples</c>, in time order and then in the order that the samples came.
/// </summary>
public sealed class SampleChunkStoreTests : IDisposable
{
    private static readonly long Start = new DateTime(2026, 12, 23, 9, 0, 0).Ticks;

    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-sample-chunks-").FullName;
    private readonly LoggingContext _context;
    private readonly SqliteConnection _connection;

    public SampleChunkStoreTests()
    {
        _context = TestDatabase.Contexts(Path.Combine(_directory, "test.db")).CreateDbContext();
        _context.Database.EnsureCreated();
        for (var id = 1; id <= 3; id++) { _context.Sessions.Add(new LoggingSession(id, $"Session {id}")); }
        _context.SaveChanges();
        _connection = (SqliteConnection)_context.Database.GetDbConnection();
        _connection.Open();
    }

    public void Dispose()
    {
        _context.Dispose();
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort: a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>
    /// Random recordings: one or two devices with their own clocks and rates, commits of any size, clocks
    /// that stop or go back. Every read, of all or of a part, is the same as a sort of what was written.
    /// </summary>
    [Fact]
    public void A_recording_reads_back_in_time_order_and_then_in_the_order_it_was_written()
    {
        for (var seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            var written = RandomRecording(random, sessionId: 1);
            Write(1, written, random);

            var expected = written.OrderBy(sample => sample.TimestampTicks).ToList();
            using (var session = Open(1))
            {
                Assert.Equal(expected.Count, session.Rows);
                Assert.Equal(expected[0].TimestampTicks, session.FirstTicks);
                Assert.Equal(expected[^1].TimestampTicks, session.LastTicks);
                AssertSameRows(expected, ReadRows(session), seed);

                var from = expected[random.Next(expected.Count)].TimestampTicks;
                var to = from + random.Next(3_000_000);
                AssertSameRows(
                    expected.Where(s => s.TimestampTicks >= from && s.TimestampTicks <= to).ToList(), ReadRows(session, from, to), seed);
                AssertColumns(session, expected, from, to);
                AssertColumns(session, expected, long.MinValue, long.MaxValue);
            }

            Assert.Equal(expected.Count, SampleChunkStore.ReadTotals(_connection, 1)[1].Rows);
            Delete(1);
        }
    }

    /// <summary>Three chunks with a sample at one time, after a device clock that went back two times.</summary>
    [Fact]
    public void A_range_that_starts_inside_chunks_keeps_the_order_of_equal_times()
    {
        long[] firsts = [20, 5, 10];
        for (var i = 0; i < firsts.Length; i++)
        {
            Commit(1, [Sample(1, Start + firsts[i], "AI0", 0), Sample(1, Start + 30, "AI0", i + 1)]);
        }

        using var session = Open(1);
        Assert.Equal([1.0, 2.0, 3.0], ReadRows(session).Where(row => row.Ticks == Start + 30).Select(row => row.Value));
        Assert.Equal([1.0, 2.0, 3.0], ReadRows(session, Start + 30, Start + 30).Select(row => row.Value));
        Assert.Equal([0.0, 1.0, 2.0, 3.0], ReadRows(session, Start + 15, Start + 40).Select(row => row.Value));
    }

    /// <summary>Each device has chunks of its own, also one that joins while the recording runs.</summary>
    [Fact]
    public void Four_devices_do_not_share_a_chunk()
    {
        string[] serials = ["A", "B", "C", "D"];
        for (var count = 1; count <= serials.Length; count++)
        {
            Commit(1, [.. serials.Take(count).Select((serial, i) => new DataSample
            {
                LoggingSessionID = 1, TimestampTicks = Start + count, ChannelName = "AI0", Value = i,
                DeviceSerialNo = serial, DeviceName = "", Type = ChannelType.Analog, Color = "#FFFF0000",
            })]);
        }

        using var session = Open(1);
        Assert.Equal([0, 1, 2, 3], session.Channels.Select(channel => channel.Stream));
        Assert.Equal(serials, session.Channels.Select(channel => channel.Label.DeviceSerialNo));
        Assert.All(ReadRows(session), row => Assert.Equal(serials[(int)row.Value], row.Label.DeviceSerialNo));
    }

    [Fact]
    public void Small_chunks_become_large_ones_while_a_recording_runs()
    {
        // 100 s of 16 channels at 1 kHz, 100 ms for each commit.
        var samples = Enumerable.Range(0, 100_000).SelectMany(f => Enumerable.Range(0, 16).Select(c =>
            Sample(1, Start + f * 10_000L, $"AI{c}", f % 50))).ToList();
        for (var from = 0; from < samples.Count; from += 1600) { Commit(1, samples.GetRange(from, 1600)); }

        var rows = ChunkRows(1);
        Assert.Equal(samples.Count, rows.Sum());
        Assert.InRange(rows.Count(r => r < SampleChunkStore.FullChunkRows), 0, SampleChunkStore.MaxSmallChunks);
        Assert.InRange(rows.Count, 20, 24 + SampleChunkStore.MaxSmallChunks);
    }

    [Fact]
    public void A_slow_recording_keeps_few_chunks_too()
    {
        // One sample in each commit, as at 1 Hz.
        for (var i = 0; i < 1000; i++)
        {
            Commit(1, [Sample(1, Start + i * 10_000_000L, "AI0", i)]);
            Assert.InRange(ChunkRows(1).Count, 1, SampleChunkStore.MaxSmallChunks);
        }

        using var session = Open(1);
        Assert.Equal(Enumerable.Range(0, 1000).Select(i => (double)i), ReadRows(session).Select(row => row.Value));
    }

    [Fact]
    public void A_commit_that_is_rolled_back_leaves_nothing()
    {
        Commit(1, [Sample(1, Start, "AI0", 1)]);
        using (_connection.BeginTransaction())
        {
            SampleChunkStore.Append(_connection, 1, [Sample(1, Start + 1, "AI0", 2), Sample(1, Start + 1, "AI1", 2)]);
        }

        using (var session = Open(1)) { Assert.Equal([1.0], ReadRows(session).Select(row => row.Value)); }

        // The same samples again, as the writer does.
        Commit(1, [Sample(1, Start + 1, "AI0", 2), Sample(1, Start + 1, "AI1", 2)]);
        using (var session = Open(1)) { Assert.Equal([1.0, 2.0, 2.0], ReadRows(session).Select(row => row.Value)); }
    }

    [Fact]
    public void A_reader_is_one_snapshot_while_the_recording_goes_on()
    {
        for (var i = 0; i < 10; i++) { Commit(1, [Sample(1, Start + i, "AI0", i)]); }
        using var other = new SqliteConnection(TestDatabase.ConnectionString(Path.Combine(_directory, "test.db")));
        other.Open();
        using var session = ChunkedSession.TryOpen(other, 1);
        Assert.NotNull(session);

        // These merge the chunks that the reader has not read yet, and then delete all.
        for (var i = 10; i < 40; i++) { Commit(1, [Sample(1, Start + i, "AI0", i)]); }
        Delete(1);

        Assert.Equal(Enumerable.Range(0, 10).Select(i => (double)i), ReadRows(session).Select(row => row.Value));
    }

    [Fact]
    public void A_delete_takes_one_recording_and_leaves_the_others()
    {
        for (var id = 1; id <= 3; id++) { Commit(id, [Sample(id, Start, "AI0", id), Sample(id, Start, "AI1", id)]); }
        Delete(2);

        Assert.False(SampleChunkStore.Holds(_connection, 2));
        Assert.Equal([1, 3], SampleChunkStore.ReadTotals(_connection).Keys.Order());
        Assert.Equal([1, 3], _context.Sessions.AsNoTracking().Select(s => s.ID).OrderBy(id => id));
        using var session = Open(3);
        Assert.Equal([3.0, 3.0], ReadRows(session).Select(row => row.Value));
    }

    [Fact]
    public void Samples_that_come_after_the_delete_are_not_in_the_next_recording_with_that_ID()
    {
        Commit(3, [Sample(3, Start, "AI0", 1)]);
        Delete(3);
        Assert.Throws<InvalidOperationException>(() => Commit(3, [Sample(3, Start, "AI0", 2)]));

        _context.ChangeTracker.Clear();
        _context.Sessions.Add(new LoggingSession(3, "Another one"));
        _context.SaveChanges();
        Assert.False(SampleChunkStore.Holds(_connection, 3));
        Commit(3, [Sample(3, Start, "AI0", 3)]);
        using var session = Open(3);
        Assert.Equal([3.0], ReadRows(session).Select(row => row.Value));
    }

    /// <summary>
    /// What version 4.0.2 does at its start and at a delete. It lists the recording, and nothing of it can go away.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_older_build_lists_a_recording_and_cannot_delete_it(bool foreignKeys)
    {
        Commit(1, [Sample(1, Start, "AI0", 5)]);
        Commit(1, [Sample(1, Start + 1, "AI0", 6)]);
        foreach (var id in new[] { 1, 2 })
        {
            _context.SessionDeviceMetadata.Add(new SessionDeviceMetadata { LoggingSessionID = id, DeviceSerialNo = "S1", DeviceName = "Nyquist" });
        }

        _context.SaveChanges();
        _context.ChangeTracker.Clear();
        Run($"PRAGMA foreign_keys = {(foreignKeys ? "ON" : "OFF")}");

        for (var i = 0; i < 2; i++)
        {
            // Its start removes each session with no row, one by one: an exception when a row does not go. 2 and 3 are really empty.
            var empty = _context.Sessions.Where(s => !_context.Samples.Any(sample => sample.LoggingSessionID == s.ID)).ToList();
            Assert.Equal(i == 0 ? [2, 3] : [], empty.Select(s => s.ID));
            _context.Sessions.RemoveRange(empty);
            _context.SaveChanges();

            var marker = Assert.Single(_context.Samples.AsNoTracking());
            Assert.Equal((1, Start, SampleChunkStore.MarkerChannel), (marker.LoggingSessionID, marker.TimestampTicks, marker.ChannelName));
            using (var session = Open(1)) { Assert.Equal([5.0, 6.0], ReadRows(session).Select(row => row.Value)); }

            // Its user deletes the recording.
            using var transaction = _connection.BeginTransaction();
            Run("DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID IN (1, 2)");
            Run("DELETE FROM Samples WHERE LoggingSessionID = 1; DELETE FROM Sessions WHERE ID = 1");
            transaction.Commit();
            Assert.Equal(1, Assert.Single(_context.SessionDeviceMetadata.AsNoTracking()).LoggingSessionID);
        }
    }

    /// <summary>
    /// The list of its channels is damaged. If its row went, a new recording could get its ID and its chunks.
    /// This build can delete it.
    /// </summary>
    [Fact]
    public void An_older_build_cannot_delete_a_recording_without_its_channels()
    {
        Commit(1, [Sample(1, Start, "AI0", 5)]);
        _context.SessionDeviceMetadata.Add(new SessionDeviceMetadata { LoggingSessionID = 1, DeviceSerialNo = "S1", DeviceName = "Nyquist" });
        _context.SaveChanges();
        Run($"DELETE FROM {SampleChunkStore.ChannelTable}");

        Run("DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID = 1; DELETE FROM Samples WHERE LoggingSessionID = 1; DELETE FROM Sessions WHERE ID = 1");
        Assert.True(_context.Sessions.Any(s => s.ID == 1));
        Assert.Single(_context.SessionDeviceMetadata.AsNoTracking());
        Assert.Equal(SampleChunkStore.MarkerChannel, Assert.Single(_context.Samples.AsNoTracking()).ChannelName);

        SampleChunkStore.Delete(_connection, 1);
        Run("DELETE FROM Sessions WHERE ID = 1");
        Assert.False(_context.Sessions.Any(s => s.ID == 1));
        Assert.Empty(SampleChunkStore.ReadTotals(_connection));
    }

    [Fact]
    public void A_database_with_no_such_recording_has_none_of_the_tables()
    {
        Assert.False(SampleChunkStore.Exists(_connection));
        Assert.False(SampleChunkStore.Holds(_connection, 1));
        Assert.Empty(SampleChunkStore.ReadTotals(_connection));
        Assert.Null(ChunkedSession.TryOpen(_connection, 1));
        SampleChunkStore.Merge(_connection, 1);
        SampleChunkStore.Delete(_connection, 1);
        Assert.False(SampleChunkStore.Exists(_connection));
    }

    /// <summary>A summary is a copy of some samples, so the chunk gives it again.</summary>
    [Theory]
    [InlineData("zeroblob(length(Summary))")]
    [InlineData("zeroblob(0)")]
    public void A_damaged_summary_is_made_again_from_the_samples(string damaged)
    {
        Commit(1, [.. Enumerable.Range(0, 3000).Select(i => Sample(1, Start + i * 10, $"AI{i % 3}", i * 7 % 1000))]);
        using (var session = Open(1)) { _summaries = [.. session.ReadSummaries()]; }
        Assert.Equal(3, _summaries.Count);

        Run($"UPDATE SampleChunks SET Summary = {damaged}");
        using (var session = Open(1)) { Assert.Equal(_summaries, session.ReadSummaries()); }

        Run("UPDATE SampleChunks SET Data = zeroblob(length(Data))");
        using (var session = Open(1)) { Assert.Throws<InvalidDataException>(() => session.ReadSummaries().Count()); }
    }

    private List<(int Channel, SampleChunkSummary Summary)> _summaries = [];

    [Fact]
    public void A_damaged_chunk_is_an_error_and_not_a_shorter_recording()
    {
        Commit(1, [Sample(1, Start, "AI0", 5), Sample(1, Start + 1, "AI0", 6)]);
        Run("UPDATE SampleChunks SET Data = zeroblob(length(Data))");
        using var session = Open(1);
        Assert.Throws<InvalidDataException>(() => ReadRows(session));
        Assert.Throws<InvalidDataException>(() => AssertColumns(session, [], long.MinValue, long.MaxValue));
    }

    private ChunkedSession Open(int sessionId) =>
        ChunkedSession.TryOpen(_connection, sessionId) ?? throw new InvalidOperationException("The recording is not there.");

    private void Commit(int sessionId, List<DataSample> samples)
    {
        using (var transaction = _connection.BeginTransaction())
        {
            SampleChunkStore.Append(_connection, sessionId, samples);
            transaction.Commit();
        }

        SampleChunkStore.Merge(_connection, sessionId);
    }

    private void Delete(int sessionId)
    {
        using var transaction = _connection.BeginTransaction();
        SampleChunkStore.Delete(_connection, sessionId);
        if (sessionId != 1) { Run($"DELETE FROM Sessions WHERE ID = {sessionId}"); }
        transaction.Commit();
    }

    private void Run(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private List<long> ChunkRows(int sessionId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT Rows FROM SampleChunks WHERE LoggingSessionID = {sessionId} ORDER BY ID";
        using var reader = command.ExecuteReader();
        var rows = new List<long>();
        while (reader.Read()) { rows.Add(reader.GetInt64(0)); }
        return rows;
    }

    private void Write(int sessionId, List<DataSample> samples, Random random)
    {
        var usual = random.Next(1, 4000);
        for (var from = 0; from < samples.Count;)
        {
            var count = Math.Min(samples.Count - from, random.Next(10) == 0 ? 90_000 : random.Next(1, usual + 1));
            Commit(sessionId, samples.GetRange(from, count));
            from += count;
        }
    }

    private static List<DataSample> RandomRecording(Random random, int sessionId)
    {
        var devices = Enumerable.Range(0, random.Next(1, 3)).Select(d => (
            Serial: random.Next(5) == 0 ? "" : $"S{d}", Name: $"Nq{d}", Channels: random.Next(1, 9), Step: random.Next(1, 40) * 1000L)).ToArray();
        var clocks = devices.Select(d => Start + random.Next(1_000_000)).ToArray();
        var clockIsBad = random.Next(3) == 0;
        var samples = new List<DataSample>();
        var frames = random.Next(1, 4000);
        for (var f = 0; f < frames; f++)
        {
            for (var d = 0; d < devices.Length; d++)
            {
                var device = devices[d];
                clocks[d] += !clockIsBad || random.Next(300) > 0 ? device.Step : random.Next(3) switch
                {
                    0 => 0, 1 => -random.Next(20_000_000), _ => random.Next(20_000_000),
                };
                for (var c = 0; c < device.Channels; c++)
                {
                    if (random.Next(500) == 0) { continue; }
                    // Two devices can have the same number of one time, and a colour can change.
                    samples.Add(Sample(sessionId, clocks[d], $"AI{c}", samples.Count, device.Serial, device.Name,
                        color: c == 0 && f > frames / 2 ? "#FF00FF00" : "#FFFF0000"));
                }
            }
        }

        if (samples.Count == 0) { samples.Add(Sample(sessionId, Start, "AI0", 1)); }
        return samples;
    }

    private static DataSample Sample(
        int session, long ticks, string channel, double value, string serial = "S1", string device = "", string color = "#FFFF0000") => new()
    {
        LoggingSessionID = session, TimestampTicks = ticks, ChannelName = channel, Value = value,
        DeviceSerialNo = serial, DeviceName = device, Type = ChannelType.Analog, Color = color,
    };

    private static List<(ChunkedChannel.Labels Label, long Ticks, double Value)> ReadRows(
        ChunkedSession session, long from = long.MinValue, long to = long.MaxValue)
    {
        var rows = new List<(ChunkedChannel.Labels, long, double)>();
        var reader = session.ReadRows(from, to);
        while (reader.Read()) { rows.Add((session.Channels[reader.Channel].Label, reader.Ticks, reader.Value)); }
        return rows;
    }

    private static ChunkedChannel.Labels LabelOf(DataSample s) => new(s.DeviceSerialNo, s.DeviceName, s.ChannelName, s.Type, s.Color);

    private static void AssertSameRows(
        List<DataSample> expected, List<(ChunkedChannel.Labels Label, long Ticks, double Value)> read, int seed)
    {
        // Between two devices, rows of one time have no order that a reader can depend on.
        static IEnumerable<(ChunkedChannel.Labels, long, double)> Sorted(IEnumerable<(ChunkedChannel.Labels Label, long Ticks, double Value)> rows) =>
            rows.OrderBy(row => row.Ticks).ThenBy(row => row.Label.DeviceName, StringComparer.Ordinal);

        Assert.Equal(expected.Count, read.Count);
        Assert.True(read.Zip(read.Skip(1)).All(pair => pair.First.Ticks <= pair.Second.Ticks), $"seed {seed}: not in time order");
        Assert.True(Sorted(expected.Select(s => (LabelOf(s), s.TimestampTicks, s.Value))).SequenceEqual(Sorted(read)), $"seed {seed}: other rows");
    }

    private static void AssertColumns(ChunkedSession session, List<DataSample> expected, long from, long to)
    {
        if (!session.HasColumnsInOrder()) { return; }
        var columns = session.Channels.Select(_ => new List<(long, double)>()).ToArray();
        session.ReadColumns(from, to, (channel, ticks, values) =>
        {
            for (var i = 0; i < ticks.Length; i++) { columns[channel].Add((ticks[i], values[i])); }
        }, CancellationToken.None);

        var wanted = expected.Where(s => s.TimestampTicks >= from && s.TimestampTicks <= to).ToLookup(LabelOf);
        for (var c = 0; c < columns.Length; c++)
        {
            Assert.Equal(wanted[session.Channels[c].Label].Select(s => (s.TimestampTicks, s.Value)), columns[c]);
        }
    }
}
