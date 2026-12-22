using System.Data.Common;
using System.Reflection;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SQLitePCL;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Opening a finished session in Logged Data must not read the whole session (#1136). Phase 1 reads a
/// fixed batch and Phase 2 a fixed number of index seeks, so a longer session must cost the same.
/// Two queries broke this: a COUNT of every row, and a bounds query that put MIN() and MAX() in one
/// SELECT, which SQLite answers with a scan of the session and not with two index lookups. On a
/// 10-minute 16-channel session (9.6 million rows) the two took about 3 s of a 4 to 6 s open.
/// <para>
/// A time limit would be flaky, so the test counts SQLite virtual-machine instructions with a
/// progress handler on every connection the loader opens. The count does not depend on the machine
/// or its load.
/// </para>
/// </summary>
public sealed class SessionOpenCostTests : IDisposable
{
    private const int SessionId = 1;
    private const int Channels = 4;
    private const int ShortFrames = 50_000;
    private const int LongFrames = 100_000;
    private static readonly long StartTicks = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "session-open-cost-" + Guid.NewGuid().ToString("N"));

    public SessionOpenCostTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// Both sessions are larger than the Phase-1 batch and than the rows the Phase-2 seeks read, so
    /// a correct load reads the same number of rows from each. The longer session has 200,000 more
    /// rows. The difference in cost must be a small part of what one pass over those rows costs.
    /// </summary>
    [Fact]
    public void A_longer_finished_session_does_not_cost_more_to_open()
    {
        var shortPath = Seed("short", ShortFrames);
        var longPath = Seed("long", LongFrames);
        var shortSession = Open(shortPath, ShortFrames);
        var longSession = Open(longPath, LongFrames);
        var passOverExtraRows = CountPass(longPath) - CountPass(shortPath);

        Assert.True(passOverExtraRows > 0, $"premise: a COUNT pass over more rows costs more ({passOverExtraRows})");
        Assert.True(
            longSession - shortSession < passOverExtraRows / 10,
            $"opening {LongFrames * Channels} rows cost {longSession} instructions and {ShortFrames * Channels} rows " +
            $"cost {shortSession}; one pass over the extra rows costs {passOverExtraRows}");
    }

    /// <summary>
    /// A session that has no stored count (one that is still recording, or that did not stop cleanly)
    /// still shows the number of its rows that can be drawn. A finished session shows its stored count.
    /// </summary>
    [Theory]
    [InlineData(null, ShortFrames * Channels)]
    [InlineData(123L, 123)]
    public void The_header_count_is_the_stored_count_or_else_a_count_of_the_rows(long? stored, long expected)
    {
        var path = Seed("header", ShortFrames);
        using var logger = Logger(TestDatabase.Contexts(path));

        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session") { SampleCount = stored }.AsStored(path));

        Assert.Equal(expected, logger.CurrentSessionSampleCount);
        Assert.Equal(Channels, logger.PlotModel.Series.Count);
    }

    /// <summary>The instructions SQLite runs to open the session in the desktop Logged Data pane.</summary>
    private static long Open(string path, int frames)
    {
        var contexts = new CountingContexts(path);
        using var logger = Logger(contexts);
        logger.DisplayLoggingSession(new LoggingSession(SessionId, "Session") { SampleCount = frames * Channels }.AsStored(path));
        Assert.Equal(Channels, logger.PlotModel.Series.Count);
        return contexts.Instructions;
    }

    /// <summary>The instructions of one COUNT pass over the session's index range.</summary>
    private static long CountPass(string path)
    {
        var contexts = new CountingContexts(path);
        using var context = contexts.CreateDbContext();
        Assert.True(context.Samples.Count(s => s.LoggingSessionID == SessionId && s.TimestampTicks >= 0) > 0);
        return contexts.Instructions;
    }

    private static DatabaseLogger Logger(IDbContextFactory<LoggingContext> contexts)
    {
        var logger = new DatabaseLogger(contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));
        return logger;
    }

    /// <summary>
    /// A database with one session of <paramref name="frames"/> frames of <see cref="Channels"/>
    /// analog channels at 1 kHz, and the channel list a session start writes (#805), so channel
    /// discovery needs no pass over the rows.
    /// </summary>
    private string Seed(string name, int frames)
    {
        var path = Path.Combine(_directory, name + ".db");
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(path), path);

        using var connection = new SqliteConnection(TestDatabase.ConnectionString(path));
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText =
            "INSERT INTO Sessions (ID, SessionStart, Name, SampleCount) VALUES ($session, '2026-01-01 00:00:00', 'Session', $rows);" +
            "INSERT INTO SessionDeviceMetadata (LoggingSessionID, DeviceSerialNo, DeviceName, SamplingFrequencyHz, Channels) " +
            "VALUES ($session, 'S1', 'Nq1', 1000, $channels);" +
            "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) " +
            "SELECT $session, 'AI' || (i % $channelCount), 'Nq1', 'S1', '#FFD32F2F', 1, i % 97, $start + (i / $channelCount) * 10000 " +
            "FROM (WITH RECURSIVE rows(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM rows WHERE i + 1 < $rows) SELECT i FROM rows)";
        insert.Parameters.AddWithValue("$session", SessionId);
        insert.Parameters.AddWithValue("$rows", frames * Channels);
        insert.Parameters.AddWithValue("$channelCount", Channels);
        insert.Parameters.AddWithValue("$start", StartTicks);
        insert.Parameters.AddWithValue("$channels", SessionDeviceMetadata.SerializeChannels(
            Enumerable.Range(0, Channels).Select(i => new RecordedChannel($"AI{i}", $"AI{i}", false))));
        insert.ExecuteNonQuery();
        return path;
    }

    /// <summary>
    /// The test context factory, with a SQLite progress handler on each connection that counts the
    /// virtual-machine instructions it runs. The handler goes on when the connection opens, so it
    /// also counts the ADO.NET commands the loader runs on the context's connection.
    /// </summary>
    private sealed class CountingContexts(string path) : IDbContextFactory<LoggingContext>
    {
        private const int InstructionsPerCall = 100;
        private readonly Counter _counter = new();

        public long Instructions => Interlocked.Read(ref _counter.Calls) * InstructionsPerCall;

        public LoggingContext CreateDbContext() => new(
            new DbContextOptionsBuilder<LoggingContext>(TestDatabase.Options(path)).AddInterceptors(_counter).Options);

        private sealed class Counter : DbConnectionInterceptor
        {
            public long Calls;

            public override DbConnection ConnectionCreated(ConnectionCreatedEventData eventData, DbConnection result)
            {
                result.StateChange += (_, change) =>
                {
                    if (change.CurrentState == System.Data.ConnectionState.Open)
                    {
                        raw.sqlite3_progress_handler(((SqliteConnection)result).Handle, InstructionsPerCall, Count, null);
                    }
                };
                return result;
            }

            private int Count(object user)
            {
                Interlocked.Increment(ref Calls);
                return 0;
            }
        }
    }
}
