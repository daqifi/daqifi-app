using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// <c>Sessions.AnalogValuesAreRawCounts</c> (issue #801): a new database and a database migrated by
/// the build before it both end with this column and with <c>SessionDeviceMetadata.Channels</c>
/// (#805), an existing session reads as volts, and the flag reads back as written.
/// </summary>
public sealed class AddSessionAnalogValuesAreRawCountsMigrationTests : IDisposable
{
    /// <summary>The last migration before this one: what a database of the build before has.</summary>
    private const string BeforeTheColumn = "20261205200000_AddSessionDeviceChannels";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "rawcounts-" + Guid.NewGuid().ToString("N"));

    public AddSessionAnalogValuesAreRawCountsMigrationTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void A_new_database_has_both_columns()
    {
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);

        Assert.Contains("AnalogValuesAreRawCounts", Columns("Sessions"));
        Assert.Contains("Channels", Columns("SessionDeviceMetadata"));
    }

    [Fact]
    public void An_upgraded_database_has_both_columns_and_an_existing_session_reads_as_volts()
    {
        using (var context = CreateContext())
        {
            context.GetInfrastructure().GetRequiredService<IMigrator>().Migrate(BeforeTheColumn);
        }

        Execute("INSERT INTO Sessions (ID, SessionStart, Name, Status) VALUES (1, '2026-01-01 00:00:00', 'S', 0);");

        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);

        Assert.Contains("AnalogValuesAreRawCounts", Columns("Sessions"));
        Assert.Contains("Channels", Columns("SessionDeviceMetadata"));
        using var after = CreateContext();
        Assert.Empty(after.Database.GetPendingMigrations());
        Assert.False(after.Sessions.AsNoTracking().Single().AnalogValuesAreRawCounts);
    }

    [Fact]
    public void The_flag_reads_back_as_written()
    {
        using (var context = CreateContext())
        {
            context.Database.Migrate();
            context.Sessions.Add(new LoggingSession { ID = 1, Name = "S", AnalogValuesAreRawCounts = true });
            context.SaveChanges();
        }

        using var reread = CreateContext();
        Assert.True(reread.Sessions.AsNoTracking().Single().AnalogValuesAreRawCounts);
    }

    private List<string> Columns(string table)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private LoggingContext CreateContext() => TestDatabase.Contexts(DatabasePath).CreateDbContext();
}
