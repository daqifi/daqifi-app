using System.Xml.Linq;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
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
        // The preparation starts these in the background.
        OldRecordings.Stop(DatabasePath);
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

    /// <summary>
    /// The start-up asks for both: the space of an earlier version (#1039), and the conversion of the old
    /// recordings, which is off until the settings file has both settings. Also in a beta, where the compact format is on
    /// without a word in the file.
    /// </summary>
    [Theory]
    [InlineData("4.2.0", "true", "true", true)]
    [InlineData("4.2.0", "false", "false", false)]
    [InlineData("4.2.0-beta.1", "true", "true", true)]
    [InlineData("4.2.0-beta.1", null, "true", false)]
    [InlineData("4.2.0-beta.1", "on", "true", false)] // not an answer
    [InlineData("4.2.0-beta.1", "false", "true", false)]
    [InlineData("4.2.0-beta.1", "true", null, false)]
    public async Task Start_up_gives_the_space_back_and_starts_the_conversion_only_when_it_is_on(
        string version, string? compact, string? convert, bool isOn)
    {
        var contexts = MigratedContexts();
        InsertSessionWithOneSample(contexts, id: 9, SessionStatus.Complete);
        StorageTestData.Execute(DatabasePath, "UPDATE Sessions SET SampleCount = 1; CREATE TABLE Gone (Data BLOB); INSERT INTO Gone VALUES (zeroblob(20000000)); DROP TABLE Gone;");
        var settingsPath = Path.Combine(_directory, "DAQifiConfiguration.xml");
        _ = new DaqifiSettings(settingsPath) { CsvDelimiter = ";" }; // writes the file
        var xml = XElement.Load(settingsPath);
        if (compact != null) { xml.Add(new XElement("CompactRecordings", compact)); }
        if (convert != null) { xml.Add(new XElement("ConvertOldRecordings", convert)); }
        xml.Save(settingsPath);

        Daqifi.Desktop.App.PrepareMobileDatabase(contexts, DatabasePath, new DaqifiSettings(settingsPath, version));
        await DeletedSamplePurge.Request(contexts, new RecordingAppLogger()).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(2L, StorageTestData.AutoVacuum(DatabasePath));
        Assert.InRange(StorageTestData.FileBytes(DatabasePath), 1, 1_000_000);

        // A second start changes nothing while the first one runs, so it asks only when the start-up did not start it.
        var asked = new TaskCompletionSource();
        _ = OldRecordings.Start(contexts, new RecordingAppLogger(), () => { asked.TrySetResult(); return true; }, TimeSpan.Zero);
        var first = await Task.WhenAny(asked.Task, Task.Delay(isOn ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1)));
        Assert.Equal(!isOn, first == asked.Task);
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
