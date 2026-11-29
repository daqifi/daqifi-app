using System.Text.RegularExpressions;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The <c>DropRedundantSamplesSessionIndex</c> migration, applied to real SQLite files.
///
/// <para>Two things must be true. The index must go on every database shape a user can have
/// (with the index, without it, and after a retry). And no query that finds samples by session may
/// lose its index: each one must still use the composite
/// <c>IX_Samples_LoggingSessionID_TimestampTicks</c>, not scan the whole table. SQLite says which
/// index it uses in <c>EXPLAIN QUERY PLAN</c>, so the second half asks it.</para>
/// </summary>
public class DropRedundantSamplesSessionIndexMigrationTests : IDisposable
{
    private const string BeforeTheDrop = "20261121060000_AddSessionRecordingId";
    private const string TheDrop = "20261129120000_DropRedundantSamplesSessionIndex";
    private const string CompositeIndex = "IX_Samples_LoggingSessionID_TimestampTicks";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "dropsessionindex-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public DropRedundantSamplesSessionIndexMigrationTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
        GC.SuppressFinalize(this);
    }

    /// <summary>The usual upgrade: the index is there, and the migration removes it. The data stays.</summary>
    [Fact]
    public void OnADatabaseThatHasTheIndex_TheIndexIsDroppedAndTheCompositeAndDataStay()
    {
        MigrateTo(BeforeTheDrop);
        Assert.Contains(DropRedundantSamplesSessionIndex.IndexName, SamplesIndexNames());
        SeedASessionWithSamples();

        using (var context = CreateContext())
        {
            context.Database.Migrate();
            Assert.Empty(context.Database.GetPendingMigrations());
        }

        Assert.Equal(new[] { CompositeIndex }, SamplesIndexNames());
        Assert.Equal(3L, ScalarLong("SELECT COUNT(*) FROM \"Samples\" WHERE \"LoggingSessionID\" = 1"));
    }

    /// <summary>
    /// A database without the index (made by <c>EnsureCreated()</c>, or changed by hand) at the
    /// migration before the drop. An unguarded <c>DROP INDEX</c> fails here and stops startup.
    /// </summary>
    [Fact]
    public void OnADatabaseThatNeverHadTheIndex_TheMigrationIsANoOpRatherThanAFailure()
    {
        MigrateTo(BeforeTheDrop);
        Execute($"DROP INDEX \"{DropRedundantSamplesSessionIndex.IndexName}\"");

        using var context = CreateContext();
        context.Database.Migrate();

        Assert.Equal(new[] { CompositeIndex }, SamplesIndexNames());
        Assert.Contains(TheDrop, context.Database.GetAppliedMigrations());
    }

    /// <summary>Up, down and up again: each step works, and Down gives back the original index.</summary>
    [Fact]
    public void MigratingTwice_IsIdempotentAndRollingBackRestoresTheIndex()
    {
        MigrateTo(TheDrop);
        MigrateTo(TheDrop);
        Assert.Equal(new[] { CompositeIndex }, SamplesIndexNames());

        MigrateTo(BeforeTheDrop);
        Assert.Equal(new[] { DropRedundantSamplesSessionIndex.IndexName, CompositeIndex }, SamplesIndexNames());
        Assert.Equal(new[] { "LoggingSessionID" }, Query($"SELECT name FROM pragma_index_info('{DropRedundantSamplesSessionIndex.IndexName}')"));

        MigrateTo(TheDrop);
        Assert.Equal(new[] { CompositeIndex }, SamplesIndexNames());
    }

    /// <summary>
    /// Every query in the app that finds samples by session, as the app sends it. After the drop
    /// each one must still use the composite index. The raw SQL is copied from the source files
    /// named; the LINQ queries are the same shapes, turned into SQL by EF.
    /// </summary>
    public static TheoryData<string> SessionQueries() => new(SessionQueryShapes.Keys);

    [Theory]
    [MemberData(nameof(SessionQueries))]
    public void AfterTheDrop_EverySessionQueryStillUsesTheCompositeIndex(string name)
    {
        using var context = CreateContext();
        context.Database.Migrate();

        var sql = SessionQueryShapes[name](context);
        var plan = QueryPlan(sql);
        var shown = string.Join(" | ", plan);

        Assert.True(plan.Any(line => line.Contains($"INDEX {CompositeIndex} (LoggingSessionID=")), shown);
        // And no full pass over Samples. Sessions, the outer table of the list queries, may be scanned.
        var samples = SamplesNameIn(sql);
        Assert.False(plan.Any(line => line == $"SCAN {samples}" || line.StartsWith($"SCAN {samples} ")), shown);
    }

    /// <summary>
    /// Deleting a session deletes its samples through the foreign key's <c>ON DELETE CASCADE</c>
    /// (<c>LoggingManager.DeleteEmptySessions</c>, and every delete of a <c>Sessions</c> row). SQLite
    /// finds the child rows with an index whose first column is the child key, or else reads the
    /// whole table for each deleted session. <c>EXPLAIN QUERY PLAN</c> does not show that lookup, so
    /// this reads the compiled statement: the cascade must open the composite index.
    /// </summary>
    [Fact]
    public void AfterTheDrop_TheSessionDeleteCascadeOpensTheCompositeIndex()
    {
        using (var context = CreateContext())
        {
            context.Database.Migrate();
        }

        using var connection = OpenConnection();
        Execute(connection, "PRAGMA foreign_keys = ON");
        var compositeRoot = ScalarLong(connection, $"SELECT rootpage FROM sqlite_master WHERE name = '{CompositeIndex}'");

        var opened = new List<long>();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN DELETE FROM \"Sessions\" WHERE \"ID\" = 1";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(1) is "OpenRead" or "OpenWrite") { opened.Add(reader.GetInt64(3)); }
        }

        Assert.Contains(compositeRoot, opened);
    }

    #region Query shapes

    private static readonly Dictionary<string, Func<LoggingContext, string>> SessionQueryShapes = new()
    {
        // Daqifi.Desktop/Loggers/DatabaseLogger.cs — the main plot's sampled seek.
        ["DatabaseLogger viewport seek"] = _ => """
            SELECT ChannelName, DeviceSerialNo, TimestampTicks, Value FROM Samples
            WHERE LoggingSessionID = @id AND TimestampTicks >= @t AND TimestampTicks <= @maxT
            ORDER BY TimestampTicks LIMIT @limit
            """,
        // Daqifi.Desktop/Loggers/SessionDataRepository.cs — the minimap time bounds.
        ["SessionDataRepository time bounds"] = _ => """
            SELECT MIN(TimestampTicks), MAX(TimestampTicks) FROM Samples
            WHERE LoggingSessionID = @id AND TimestampTicks BETWEEN @minReadable AND @maxReadable
            """,
        // Daqifi.Desktop/Loggers/SessionDataRepository.cs — the minimap seek.
        ["SessionDataRepository minimap seek"] = _ => """
            SELECT ChannelName, DeviceSerialNo, TimestampTicks, Value FROM Samples
            WHERE LoggingSessionID = @id AND TimestampTicks >= @t AND TimestampTicks <= @maxReadable
            ORDER BY TimestampTicks LIMIT @limit
            """,
        // LoggingManager.DeleteLoggingSession and SessionDataRepository — the session delete.
        ["Session sample delete"] = _ => "DELETE FROM Samples WHERE LoggingSessionID = @id",
        // SessionDataRepository.LoadInitialSession — first and last timestamp.
        ["Initial load first timestamp"] = c => c.Samples.AsNoTracking()
            .Where(s => s.LoggingSessionID == 1)
            .OrderBy(s => s.TimestampTicks).Select(s => s.TimestampTicks).Take(1).ToQueryString(),
        // SessionDataRepository — per-channel value spread.
        ["Channel value spreads"] = c => c.Samples.AsNoTracking()
            .Where(s => s.LoggingSessionID == 1)
            .Where(s => s.TimestampTicks >= 0 && s.TimestampTicks <= long.MaxValue)
            .GroupBy(s => new { s.DeviceSerialNo, s.ChannelName })
            .Select(g => new { g.Key.DeviceSerialNo, g.Key.ChannelName, Min = g.Min(s => s.Value), Max = g.Max(s => s.Value) })
            .ToQueryString(),
        // LoggingManager — the persisted sample count of a session.
        // (LongCount runs the query, so EF cannot print it; this is the SQL it sends.)
        ["Session sample count"] = _ => "SELECT COUNT(*) FROM \"Samples\" AS \"s\" WHERE \"s\".\"LoggingSessionID\" = @id",
        // LoggingManager — counts for the sessions that have none stored.
        ["Missing counts by session"] = c =>
        {
            var ids = new List<int> { 1, 2 };
            return c.Samples
                .Where(s => ids.Contains(s.LoggingSessionID))
                .GroupBy(s => s.LoggingSessionID)
                .Select(g => new { g.Key, Count = g.LongCount() }).ToQueryString();
        },
        // LoggingManager — the session list hides sessions with no samples.
        ["Sessions that have samples"] = c => c.Sessions.AsNoTracking()
            .Where(session => c.Samples.Any(sample => sample.LoggingSessionID == session.ID))
            .OrderBy(session => session.ID).ToQueryString(),
        // LoggingManager.DeleteEmptySessions — find sessions with no samples.
        ["Sessions that have no samples"] = c => c.Sessions
            .Where(session => !c.Samples.Any(sample => sample.LoggingSessionID == session.ID))
            .ToQueryString(),
        // Exporter/LoggingSessionSampleSource.cs — the export's channel list.
        ["Export channel list"] = c => c.Samples.AsNoTracking()
            .Where(s => s.LoggingSessionID == 1)
            .Select(s => new { s.DeviceName, s.DeviceSerialNo, s.ChannelName, s.Type })
            .Distinct().ToQueryString(),
        // Exporter/LoggingSessionSampleSource.cs — the export's ordered sample read.
        ["Export sample read"] = c => c.Samples.AsNoTracking()
            .Where(s => s.LoggingSessionID == 1)
            .OrderBy(s => s.TimestampTicks)
            .Select(s => new { s.TimestampTicks, s.DeviceName, s.DeviceSerialNo, s.ChannelName, s.Value })
            .ToQueryString(),
        // SdCardSessionImporter — the rollback of a failed import (an ExecuteDelete of this filter).
        ["SD import rollback filter"] = c =>
        {
            var ids = new List<int> { 1, 2 };
            return c.Samples.Where(s => ids.Contains(s.LoggingSessionID)).ToQueryString();
        },
    };

    #endregion

    #region Fixtures

    private LoggingContext CreateContext() => TestDatabase.Contexts(DatabasePath).CreateDbContext();

    private void MigrateTo(string migrationId)
    {
        using var context = CreateContext();
        context.GetInfrastructure().GetRequiredService<IMigrator>().Migrate(migrationId);
    }

    private void SeedASessionWithSamples()
    {
        Execute(
            "INSERT INTO \"Sessions\" (\"ID\", \"SessionStart\", \"Name\", \"SampleCount\", \"Status\") " +
            "VALUES (1, '2026-01-01 00:00:00', 'Session', 3, 0)");
        for (var i = 1; i <= 3; i++)
        {
            Execute(
                "INSERT INTO \"Samples\" (\"LoggingSessionID\", \"Value\", \"TimestampTicks\", \"DeviceName\", " +
                "\"ChannelName\", \"DeviceSerialNo\", \"Color\", \"Type\") " +
                $"VALUES (1, {i}.5, {637000000000000000 + i}, 'Nq1', 'AI0', 'SERIAL', '#FF0000', 0)");
        }
    }

    /// <summary>
    /// The plan's detail lines. Parameter lines that EF's <c>ToQueryString</c> puts first are
    /// dropped; SQLite plans a statement with unbound parameters the same way.
    /// </summary>
    private List<string> QueryPlan(string sql)
    {
        var statement = string.Join('\n', sql.Split('\n').Where(line => !line.StartsWith(".param")));
        return Query("EXPLAIN QUERY PLAN " + statement, column: 3);
    }

    /// <summary>The name the plan uses for Samples: the alias EF gives it, or the table name.</summary>
    private static string SamplesNameIn(string sql) =>
        Regex.Match(sql, "\"Samples\" AS \"(\\w+)\"") is { Success: true } alias ? alias.Groups[1].Value : "Samples";

    private List<string> SamplesIndexNames() =>
        Query("SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='Samples' AND name NOT LIKE 'sqlite_%' ORDER BY name");

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        return connection;
    }

    private void Execute(string sql)
    {
        using var connection = OpenConnection();
        Execute(connection, sql);
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private long ScalarLong(string sql)
    {
        using var connection = OpenConnection();
        return ScalarLong(connection, sql);
    }

    private static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Assert.IsType<long>(command.ExecuteScalar());
    }

    private List<string> Query(string sql, int column = 0)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();

        var values = new List<string>();
        while (reader.Read()) { values.Add(reader.GetString(column)); }
        return values;
    }

    #endregion
}
