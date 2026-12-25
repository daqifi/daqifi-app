using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The phone prepares its database at start-up in <c>App.PrepareMobileDatabase</c>, and never loads
/// the session list through <c>LoggingManager.LoadPersistedLoggingSessions</c>. So the repair that
/// the desktop does in that load must also be in the phone's start-up.
/// </summary>
public sealed class MobileDatabasePreparationTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-prepare-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public MobileDatabasePreparationTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        // The preparation starts the removal of deleted sessions' samples in the background.
        DeletedSamplePurge.Stop(DatabasePath);
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>
    /// An SD import that a force-stop or a crash ended part way leaves its row as Importing. On the
    /// next start the phone must mark it as a failed import, as the desktop does. Otherwise the row
    /// says for ever that an import still writes it.
    /// </summary>
    [Fact]
    public void Start_up_marks_a_session_that_an_ended_import_left_as_failed()
    {
        var contexts = MigratedContexts();
        InsertSessionWithOneSample(contexts, id: 7, SessionStatus.Importing);

        Daqifi.Desktop.App.PrepareMobileDatabase(contexts, DatabasePath);

        Assert.Equal(SessionStatus.ImportFailed, StatusOf(contexts, 7));
    }

    /// <summary>
    /// Guard: an import that holds its lease is running, so start-up must not mark its row.
    /// </summary>
    [Fact]
    public void Start_up_leaves_the_session_of_an_import_that_holds_its_lease()
    {
        var contexts = MigratedContexts();
        InsertSessionWithOneSample(contexts, id: 8, SessionStatus.Importing);

        using (ImportLease.HoldLive(DatabasePath))
        {
            Daqifi.Desktop.App.PrepareMobileDatabase(contexts, DatabasePath);
        }

        Assert.Equal(SessionStatus.Importing, StatusOf(contexts, 8));
    }

    /// <summary>
    /// A phone that deleted its sessions before #1039 has a large file with free pages, and no delete to
    /// come. The start-up gives them back in the background.
    /// </summary>
    [Fact]
    public async Task Start_up_makes_the_file_of_an_earlier_version_smaller()
    {
        var contexts = MigratedContexts();
        StorageTestData.Execute(DatabasePath, "CREATE TABLE Gone (Data BLOB); INSERT INTO Gone VALUES (zeroblob(20000000)); DROP TABLE Gone;");

        Daqifi.Desktop.App.PrepareMobileDatabase(contexts, DatabasePath);
        await DeletedSamplePurge.Request(contexts, new RecordingAppLogger()).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(2L, StorageTestData.AutoVacuum(DatabasePath));
        Assert.InRange(StorageTestData.FileBytes(DatabasePath), 1, 1_000_000);
    }

    private IDbContextFactory<LoggingContext> MigratedContexts()
    {
        var contexts = TestDatabase.Contexts(DatabasePath);
        DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, DatabasePath);
        return contexts;
    }

    private void InsertSessionWithOneSample(IDbContextFactory<LoggingContext> contexts, int id, SessionStatus status)
    {
        using (var context = contexts.CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession(id, $"SD Import - log_{id}") { Status = status });
            context.SaveChanges();
        }

        using var connection = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText =
            "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) " +
            "VALUES ($id, 'AI0', 'Nq1', 'SERIAL-A', '#FFD32F2F', 0, 1.0, 0)";
        insert.Parameters.AddWithValue("$id", id);
        insert.ExecuteNonQuery();
    }

    private static SessionStatus StatusOf(IDbContextFactory<LoggingContext> contexts, int id)
    {
        using var context = contexts.CreateDbContext();
        return context.Sessions.AsNoTracking().Single(s => s.ID == id).Status;
    }
}
