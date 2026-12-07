using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// <c>SessionDeviceMetadata.Channels</c> (issue #805): the migration adds it to an existing database
/// and keeps its rows, and the stored text reads back as written.
/// </summary>
public sealed class AddSessionDeviceChannelsMigrationTests : IDisposable
{
    private const string BeforeTheColumn = "20261129120000_DropRedundantSamplesSessionIndex";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "devicechannels-" + Guid.NewGuid().ToString("N"));

    public AddSessionDeviceChannelsMigrationTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void An_existing_session_keeps_its_metadata_and_reads_as_having_no_channels()
    {
        using (var context = CreateContext())
        {
            context.GetInfrastructure().GetRequiredService<IMigrator>().Migrate(BeforeTheColumn);
        }

        using (var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath)))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO Sessions (ID, SessionStart, Name, Status) VALUES (1, '2026-01-01 00:00:00', 'S', 0); " +
                "INSERT INTO SessionDeviceMetadata (LoggingSessionID, DeviceSerialNo, DeviceName, SamplingFrequencyHz) " +
                "VALUES (1, '59544', 'Nq1', 100);";
            command.ExecuteNonQuery();
        }

        using (var context = CreateContext())
        {
            context.Database.Migrate();
            Assert.Empty(context.Database.GetPendingMigrations());

            var row = Assert.Single(context.SessionDeviceMetadata.AsNoTracking());
            Assert.Equal(100, row.SamplingFrequencyHz);
            Assert.Null(row.Channels);
            Assert.Empty(row.ReadChannels());
            // Issue #836: the later DeviceLabel column reads as no stored label, so the label is made
            // from the stored name and serial.
            Assert.Null(row.DeviceLabel);
            Assert.Equal("Nyquist 1 E898", new SessionDeviceMetadata
            {
                DeviceName = row.DeviceName, DeviceSerialNo = "9090539562006014104", DeviceLabel = row.DeviceLabel,
            }.ShownLabel);
        }
    }

    [Fact]
    public void Stored_channels_read_back_as_written()
    {
        RecordedChannel[] channels = [new("Light sensor", "AI5", false), new("Temp, \"°C\"", "AI3", true), new("DIO0", "DIO0", false)];
        using (var context = CreateContext())
        {
            context.Database.Migrate();
            context.Sessions.Add(new LoggingSession { ID = 1, Name = "S" });
            context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
            {
                LoggingSessionID = 1, DeviceSerialNo = "59544", DeviceName = "Nq1", SamplingFrequencyHz = 100,
                Channels = SessionDeviceMetadata.SerializeChannels(channels),
            });
            context.SaveChanges();
        }

        using (var context = CreateContext())
        {
            Assert.Equal(channels, context.SessionDeviceMetadata.AsNoTracking().Single().ReadChannels());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"Name\":\"AI0\"}")]
    public void Unreadable_channels_read_as_none(string stored)
    {
        Assert.Empty(new SessionDeviceMetadata { Channels = stored }.ReadChannels());
    }

    /// <summary>
    /// The bare list that the first #805 builds stored still reads, and it does not claim to list
    /// every device; a list written now does (#938).
    /// </summary>
    [Fact]
    public void An_earlier_builds_bare_list_still_reads_but_does_not_list_every_device()
    {
        var earlier = new SessionDeviceMetadata { Channels = "[{\"Name\":\"Temp\",\"Input\":\"AI5\",\"Scaled\":true}]" };
        Assert.Equal([new RecordedChannel("Temp", "AI5", true)], earlier.ReadChannels());
        Assert.False(earlier.ListsEveryDevice());

        var current = new SessionDeviceMetadata
        {
            Channels = SessionDeviceMetadata.SerializeChannels([new RecordedChannel("Temp", "AI5", true)])
        };
        Assert.Equal([new RecordedChannel("Temp", "AI5", true)], current.ReadChannels());
        Assert.True(current.ListsEveryDevice());
    }

    private LoggingContext CreateContext() => TestDatabase.Contexts(DatabasePath).CreateDbContext();
}
