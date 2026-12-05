using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// <c>Sessions.AnalogValuesAreRawCounts</c> (issue #801). Its migration, <c>20261205120000</c>, sorts
/// before #805's <c>20261205200000</c>, which reached main first. EF applies every migration a
/// database has not applied, in ID order, so each database this build can meet ends with both
/// columns and keeps its sessions: a new one, one from main (it has the later migration and not
/// this one), and one from the field-test build of this PR (it has this migration, with or without
/// the later one). The ID stays as it is, because a field-test database records it (review of #812).
/// </summary>
public sealed class AddSessionAnalogValuesAreRawCountsMigrationTests : IDisposable
{
    private const string ThisMigration = "20261205120000_AddSessionAnalogValuesAreRawCounts";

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
        Migrate();

        AssertBothColumns();
    }

    /// <summary>
    /// A database of main before this PR: #805's migration applied, this one not. Made by migrating
    /// fully and then taking this migration out again (its column and its history row).
    /// </summary>
    [Fact]
    public void A_database_from_main_gets_the_column_and_its_session_reads_as_volts()
    {
        Migrate();
        Execute(
            "ALTER TABLE Sessions DROP COLUMN AnalogValuesAreRawCounts; " +
            $"DELETE FROM __EFMigrationsHistory WHERE MigrationId = '{ThisMigration}'; " +
            "INSERT INTO Sessions (ID, SessionStart, Name, Status) VALUES (1, '2026-01-01 00:00:00', 'S', 0);");
        Assert.DoesNotContain("AnalogValuesAreRawCounts", Columns("Sessions"));

        Migrate();

        AssertBothColumns();
        using var context = CreateContext();
        Assert.False(context.Sessions.AsNoTracking().Single().AnalogValuesAreRawCounts);
    }

    /// <summary>
    /// A database of the field-test build of this PR: this migration applied, with #805's migration
    /// (the combined QA build) or without it. A raw-counts session keeps its flag.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_database_from_the_field_test_build_migrates_and_keeps_its_sessions(bool withTheLaterMigration)
    {
        if (withTheLaterMigration)
        {
            Migrate();
        }
        else
        {
            using var context = CreateContext();
            context.GetInfrastructure().GetRequiredService<IMigrator>().Migrate(ThisMigration);
        }

        Execute(
            "INSERT INTO Sessions (ID, SessionStart, Name, Status, AnalogValuesAreRawCounts) " +
            "VALUES (1, '2026-01-01 00:00:00', 'S', 0, 1);");

        Migrate();

        AssertBothColumns();
        using var after = CreateContext();
        Assert.True(after.Sessions.AsNoTracking().Single().AnalogValuesAreRawCounts);
    }

    private void Migrate() => DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);

    private void AssertBothColumns()
    {
        Assert.Contains("AnalogValuesAreRawCounts", Columns("Sessions"));
        Assert.Contains("Channels", Columns("SessionDeviceMetadata"));
        using var context = CreateContext();
        Assert.Empty(context.Database.GetPendingMigrations());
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
