using System.Data.Common;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>One channel in one time range, read from a real database (<see cref="ChannelRangeReader"/>).</summary>
public sealed class ChannelRangeReaderTests : IDisposable
{
    private const long Start = 638_000_000_000_000_000;
    private readonly string _directory = Directory.CreateTempSubdirectory("channel-range").FullName;
    private readonly string _path;
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly ChannelRangeReader _reader;
    private readonly LoggingSession _session = new(1, "Recording");

    public ChannelRangeReaderTests()
    {
        _path = Path.Combine(_directory, "test.db");
        _contexts = TestDatabase.Contexts(_path);
        _reader = new ChannelRangeReader(_contexts);
        using var context = _contexts.CreateDbContext();
        context.Database.Migrate();
        context.Sessions.Add(_session);
        context.SaveChanges();
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, true); }
        catch (IOException) { /* a file that is still open on Windows; the system removes it */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    [Theory]
    [InlineData("A", "AI0")]
    [InlineData("A", "AI2")]
    [InlineData("B", "AI0")]
    public void A_range_has_each_sample_of_the_channel_in_time_order(string device, string channel)
    {
        var all = Store(TwoDevices());
        long[] edges = [long.MinValue, 0, Start - 1, Start, Start + 1, Start + 10_000, Start + 777_777, Start + 5_000_000, long.MaxValue];
        foreach (var from in edges)
        {
            foreach (var to in edges)
            {
                foreach (var most in new[] { 1, 7, 100_000 }) { AssertRead(all, device, channel, from, to, most); }
            }
        }
    }

    [Fact]
    public void The_limit_that_is_equal_to_the_count_cuts_nothing()
    {
        Store(TwoDevices());
        Assert.Equal((500, false), Count(500));
        Assert.Equal((499, true), Count(499));

        (int, bool) Count(int most)
        {
            var read = _reader.Read(_session, "A", "AI0", long.MinValue, long.MaxValue, most, default)!;
            return (read.Ticks.Length, read.IsCut);
        }
    }

    [Fact]
    public void Samples_of_one_time_keep_the_order_in_which_they_were_stored()
    {
        Store(Enumerable.Range(0, 200).Select(i => Sample("A", "AI0", Start + i / 50, i % 50 == 0 ? double.PositiveInfinity : 200 - i)));
        var read = _reader.Read(_session, "A", "AI0", Start + 1, Start + 2, 1000, default)!;
        Assert.Equal(Enumerable.Range(50, 100).Select(i => i % 50 == 0 ? double.PositiveInfinity : 200 - i), read.Values);
    }

    [Fact]
    public void A_channel_or_a_range_with_no_sample_gives_none()
    {
        Store(TwoDevices());
        foreach (var read in new[]
        {
            _reader.Read(_session, "A", "AI9", long.MinValue, long.MaxValue, 10, default),
            _reader.Read(_session, "C", "AI0", long.MinValue, long.MaxValue, 10, default),
            _reader.Read(_session, "A", "AI0", Start - 100, Start - 1, 10, default),
            _reader.Read(_session, "A", "AI0", Start + 10, Start, 10, default),
        })
        {
            Assert.NotNull(read);
            Assert.Empty(read.Ticks);
            Assert.Empty(read.Values);
            Assert.False(read.IsCut);
        }
    }

    /// <summary>The number of a deleted recording is used again, and its samples go later than its row.</summary>
    [Fact]
    public void A_deleted_recording_gives_null()
    {
        Store(TwoDevices());
        using (var context = _contexts.CreateDbContext()) { context.Database.ExecuteSqlRaw("DELETE FROM Sessions"); }
        Assert.Null(_reader.Read(_session, "A", "AI0", long.MinValue, long.MaxValue, 10, default));

        using (var context = _contexts.CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession(1, "The next one"));
            context.SaveChanges();
        }

        Assert.Null(_reader.Read(_session, "A", "AI0", long.MinValue, long.MaxValue, 10, default));
    }

    [Fact]
    public void A_cancelled_read_throws_and_does_not_stop_the_next_one()
    {
        Store(TwoDevices());
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => _reader.Read(_session, "A", "AI0", long.MinValue, long.MaxValue, 10, cancel.Token));
        Assert.Equal(10, _reader.Read(_session, "A", "AI0", long.MinValue, long.MaxValue, 10, default)!.Ticks.Length);
    }

    /// <summary>A search for a channel with no sample gives no row at which to look at the token.</summary>
    [Fact]
    public void A_cancel_stops_a_search_that_finds_nothing()
    {
        using (var context = _contexts.CreateDbContext())
        {
            context.Database.ExecuteSqlRaw(
                "WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 49999) INSERT INTO Samples " +
                "(LoggingSessionID, Value, TimestampTicks, Type, DeviceName, ChannelName, DeviceSerialNo, Color) " +
                "SELECT 1, 0.0, i, 0, '', 'AI0', 'A', '' FROM n");
        }

        Assert.Empty(_reader.Read(_session, "A", "AI1", long.MinValue, long.MaxValue, 10, default)!.Ticks);
        using var cancel = new CancellationTokenSource();
        var reader = new ChannelRangeReader(new CancelAtTheSearch(_path, cancel));
        Assert.Throws<OperationCanceledException>(() => reader.Read(_session, "A", "AI1", long.MinValue, long.MaxValue, 10, cancel.Token));
        Assert.True(cancel.IsCancellationRequested);
    }

    /// <summary>Its connections cancel when SQLite starts to look for the samples, after the last look at the token before that.</summary>
    private sealed class CancelAtTheSearch(string path, CancellationTokenSource cancel) : DbConnectionInterceptor, IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<LoggingContext>(TestDatabase.Options(path)).AddInterceptors(this).Options);

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
            SQLitePCL.raw.sqlite3_trace(
                ((SqliteConnection)connection).Handle!,
                (_, sql) => { if (sql.Contains("SELECT TimestampTicks, Value", StringComparison.Ordinal)) { cancel.Cancel(); } },
                null);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_limit_below_one_is_refused(int most) => Assert.Throws<ArgumentOutOfRangeException>(
        () => _reader.Read(_session, "A", "AI0", long.MinValue, long.MaxValue, most, default));

    private void AssertRead(List<DataSample> all, string device, string channel, long from, long to, int most)
    {
        var expected = all
            .Where(s => s.DeviceSerialNo == device && s.ChannelName == channel && s.TimestampTicks >= from && s.TimestampTicks <= to)
            .OrderBy(s => s.TimestampTicks).ToList();
        var read = _reader.Read(_session, device, channel, from, to, most, default);
        Assert.NotNull(read);
        Assert.Equal(expected.Take(most).Select(s => s.TimestampTicks), read.Ticks);
        Assert.Equal(expected.Take(most).Select(s => s.Value), read.Values);
        Assert.Equal(expected.Count > most, read.IsCut);
    }

    /// <summary>Two devices with their own clocks and the same channel names. AI2 of A comes in one frame of three.</summary>
    private static IEnumerable<DataSample> TwoDevices()
    {
        for (var i = 0; i < 500; i++)
        {
            yield return Sample("A", "AI0", Start + i * 10_000, i / 7.0);
            yield return Sample("B", "AI0", Start + i * 7_000, -i / 3.0);
            if (i % 3 == 0) { yield return Sample("A", "AI2", Start + i * 10_000, i * 1e-3); }
        }
    }

    private static DataSample Sample(string device, string channel, long ticks, double value) => new()
    {
        LoggingSessionID = 1, DeviceSerialNo = device, DeviceName = "Nyquist", ChannelName = channel, TimestampTicks = ticks,
        Value = value, Type = ChannelType.Analog, Color = "#FF000000",
    };

    private List<DataSample> Store(IEnumerable<DataSample> samples)
    {
        var list = samples.ToList();
        using var context = _contexts.CreateDbContext();
        using var transaction = context.Database.BeginTransaction();
        context.InsertSamples(list);
        transaction.Commit();
        return list;
    }
}
