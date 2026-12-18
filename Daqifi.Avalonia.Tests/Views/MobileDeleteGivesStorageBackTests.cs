using System.Reflection;
using Daqifi.Avalonia.Tests.Loggers;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1039, on the phone: after DELETE ALL, the app gave nothing back. The list said "NO LOGGED
/// SESSIONS" and the database and its WAL still took 2.1 GB, because SQLite does not make its file
/// smaller after a delete. The database here is one from before the fix (no incremental auto-vacuum),
/// as on every phone that has the app now.
/// </summary>
/// <remarks>
/// The real APP LOGS view model and the real <see cref="SessionDataRepository"/> over a real SQLite
/// file, set up as <c>MobileDeleteAfterRefreshTests</c> does. A second connection stays open, as the
/// app's pool keeps one, so that SQLite does not delete the WAL when the delete's connection closes.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileDeleteGivesStorageBackTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-storage-back-" + Guid.NewGuid().ToString("N"));

    private readonly SerialTestUi _ui = new();

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public MobileDeleteGivesStorageBackTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
        DatabaseMigrator.EnableWriteAheadLog(DatabasePath);
        Daqifi.Desktop.App.InitializeMobile();
    }

    public void Dispose()
    {
        _ui.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// The issue's case: DELETE ALL of three long sessions. Without an app restart, the database and
    /// its WAL must end near the size of an empty database, and later deletes give back their own pages.
    /// </summary>
    [Fact]
    public async Task DeleteAll_GivesTheSpaceBackToThePhone()
    {
        var empty = StorageTestData.CheckpointedBytes(DatabasePath);
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 100_000);
        StorageTestData.StoreSession(DatabasePath, id: 2, samples: 100_000);
        StorageTestData.StoreSession(DatabasePath, id: 3, samples: 100_000);
        var full = StorageTestData.CheckpointedBytes(DatabasePath);
        Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));

        using (StorageTestData.KeepOpen(DatabasePath))
        {
            var appLogs = await OpenAsync();
            var deleteAll = await _ui.Get(() => appLogs.DeleteAllCommand.ExecuteAsync(null));
            await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the confirm never opened");
            await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
            await deleteAll.WaitAsync(Timeout);
            await WaitUntilAsync(() => !appLogs.IsBusy, "the list never went idle");

            Assert.Equal("Deleted 3 sessions.", await _ui.Get(() => appLogs.StatusMessage));
            var after = StorageTestData.FileBytes(DatabasePath);
            Assert.True(after <= empty + ((full - empty) / 10),
                $"After DELETE ALL the database and its WAL hold {after:N0} bytes; empty it held {empty:N0}, "
                + $"and with the sessions {full:N0}.");
        }

        Assert.Equal(0L, StorageTestData.Scalar(DatabasePath, "SELECT COUNT(*) FROM Sessions"));
        Assert.Equal(2L, StorageTestData.AutoVacuum(DatabasePath));
    }

    /// <summary>
    /// A single delete switches an older database too, which gives back the space of the deleted
    /// session; but not while a stopped session is still saved, because the switch rewrites the file
    /// beside that writer. The delete itself goes through in both cases.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_SwitchesAnOlderDatabase_ButNotWhileAStoppedSessionIsSaved(bool saving)
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 1_000);
        StorageTestData.StoreSession(DatabasePath, id: 2, samples: 100_000);
        var appLogs = await OpenAsync();
        var target = await _ui.Get(() => appLogs.Sessions.Single(s => s.ID == 2));
        var counter = typeof(LoggingManager).GetField("_sessionsBeingSaved", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = (int)counter.GetValue(LoggingManager.Instance)!;
        try
        {
            counter.SetValue(LoggingManager.Instance, before + (saving ? 1 : 0));
            var delete = await _ui.Get(() => appLogs.DeleteSessionCommand.ExecuteAsync(target));
            await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the confirm never opened");
            await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
            await delete.WaitAsync(Timeout);
        }
        finally
        {
            counter.SetValue(LoggingManager.Instance, before);
        }

        Assert.Equal("Session deleted.", await _ui.Get(() => appLogs.StatusMessage));
        Assert.Equal(1L, StorageTestData.Scalar(DatabasePath, "SELECT COUNT(*) FROM Sessions"));
        Assert.Equal(saving ? 0L : 2L, StorageTestData.AutoVacuum(DatabasePath));
    }

    /// <summary>
    /// Codex review of #1042: a save that begins while the delete runs (the user stops a recording on
    /// Live Graph while "Deleting…" is up) must stop the rewrite. The gate was read before the delete,
    /// so the rewrite ran beside the save. Another connection holds the write lock, so the delete waits
    /// until the save has begun. The delete still counts as done.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveThatBeginsDuringTheDelete_StopsTheRewrite(bool deleteAll)
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 1_000);
        StorageTestData.StoreSession(DatabasePath, id: 2, samples: 1_000);
        var appLogs = await OpenAsync();
        var target = await _ui.Get(() => appLogs.Sessions.Single(s => s.ID == 2));
        var counter = typeof(LoggingManager).GetField("_sessionsBeingSaved", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = (int)counter.GetValue(LoggingManager.Instance)!;
        try
        {
            var writer = new SqliteConnection(TestDatabase.ConnectionString(DatabasePath));
            writer.Open();
            using (var begin = writer.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;";
                begin.ExecuteNonQuery();
            }

            var delete = await _ui.Get(() => deleteAll
                ? appLogs.DeleteAllCommand.ExecuteAsync(null)
                : appLogs.DeleteSessionCommand.ExecuteAsync(target));
            await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the confirm never opened");
            await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
            await WaitUntilAsync(() => appLogs.IsBusy, "the delete never started");

            // The save of a stopped recording begins now, while the delete waits for the lock.
            counter.SetValue(LoggingManager.Instance, before + 1);
            writer.Dispose();
            await delete.WaitAsync(Timeout);
        }
        finally
        {
            counter.SetValue(LoggingManager.Instance, before);
        }

        Assert.Equal(deleteAll ? "Deleted 2 sessions." : "Session deleted.", await _ui.Get(() => appLogs.StatusMessage));
        Assert.Equal(deleteAll ? 0L : 1L, StorageTestData.Scalar(DatabasePath, "SELECT COUNT(*) FROM Sessions"));
        Assert.Equal(0L, StorageTestData.AutoVacuum(DatabasePath));
    }

    /// <summary>
    /// Codex review of #1042: while the rewrite runs, a recording request must not start a writer. The
    /// phone's recorder claims the same gate, and it refuses with a sentence that says why. After the
    /// rewrite, the gate is free again.
    /// </summary>
    [Fact]
    public async Task ARecordingRequestDuringTheRewrite_IsRefusedAndSaysWhy()
    {
        StorageTestData.StoreSession(DatabasePath, id: 1, samples: 1_000);
        StorageTestData.StoreSession(DatabasePath, id: 2, samples: 1_000);
        var gate = new SessionStoreGate();
        var appLogs = await OpenAsync(gate);
        var target = await _ui.Get(() => appLogs.Sessions.Single(s => s.ID == 2));

        // The recorder refuses before it touches the manager or the database, so these never run.
        var recorder = new LoggingManagerStreamRecorder(
            () => throw new InvalidOperationException("the refused start reached the manager"),
            () => throw new InvalidOperationException("the refused start reached the database"),
            _ => throw new InvalidOperationException("the refused start made a writer"),
            TimeSpan.Zero,
            gate);
        string? duringRewrite = "the rewrite never ran";
        appLogs.SwitchToIncrementalVacuum = repo =>
        {
            duringRewrite = recorder.Start([]);
            return repo.EnableIncrementalVacuum();
        };

        var delete = await _ui.Get(() => appLogs.DeleteSessionCommand.ExecuteAsync(target));
        await WaitUntilAsync(() => appLogs.ConfirmOverlay.IsOpen, "the confirm never opened");
        await _ui.Run(() => appLogs.ConfirmOverlay.AffirmativeCommand.Execute(null));
        await delete.WaitAsync(Timeout);

        Assert.Equal(LoggingManagerStreamRecorder.WaitsForDeleteMessage, duringRewrite);
        Assert.Equal(2L, StorageTestData.AutoVacuum(DatabasePath));
        using var afterwards = gate.TryBeginImport();
        Assert.NotNull(afterwards);
    }

    /// <summary>The real APP LOGS view model over the test's SQLite file, with its first load finished.</summary>
    private async Task<LoggedSessionsMobileViewModel> OpenAsync(SessionStoreGate? gate = null)
    {
        var appLogs = await _ui.Get(() => new LoggedSessionsMobileViewModel(ReadStored, _ui.Run, gate));
        typeof(LoggedSessionsMobileViewModel)
            .GetField("_repository", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(appLogs, new SessionDataRepository(TestDatabase.Contexts(DatabasePath), new RecordingAppLogger()));
        await WaitUntilAsync(() => appLogs.Loaded && !appLogs.IsBusy && appLogs.Sessions.Count > 0,
                             "the first APP LOGS load never finished");
        return appLogs;
    }

    /// <summary>Polls <paramref name="condition"/> on the UI thread until it holds.</summary>
    private async Task WaitUntilAsync(Func<bool> condition, string failure)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await _ui.Get(condition))
        {
            Assert.True(DateTime.UtcNow < deadline, failure);
            await Task.Delay(10);
        }
    }

    private IReadOnlyList<LoggingSession> ReadStored()
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return context.Sessions.AsNoTracking().OrderBy(s => s.ID).ToList();
    }
}
